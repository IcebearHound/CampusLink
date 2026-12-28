using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;

namespace CampusLink.App;

internal sealed record StreamComponent(string Folder,string Executable)
{
    // Keep existing profiles, pairing keys and path-specific firewall rules.
    internal const string Revision="cl1";
    internal string Archive=>Folder+"-"+Revision+".zip";
}

internal sealed class BundledStreaming(string profileRoot,string? appRoot=null)
{
    internal static readonly StreamComponent Client=new("Moonlight-VPlus-Portable-x64-6.5.11","Moonlight.exe");
    internal static readonly StreamComponent Host=new("Sunshine.v2026.1202.Portable-x64",Path.Combine("Sunshine","sunshine.exe"));
    internal const string RevisionFile=".campuslink-"+StreamComponent.Revision;
    private const string ClientPreferences=@"Moonlight Game Streaming Project\Moonlight.ini";
    internal static bool Present => File.Exists(Path.Combine(AppContext.BaseDirectory,"StreamComponents",Client.Archive)) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory,"StreamComponents",Host.Archive));
    private static readonly SemaphoreSlim installGate=new(1);
    private readonly string root=Path.GetFullPath(Path.Combine(profileRoot,"stream-components"));
    private readonly string packages=Path.Combine(appRoot ?? AppContext.BaseDirectory,"StreamComponents");

    internal bool Available(StreamComponent component) => File.Exists(Path.Combine(packages,component.Archive));

    internal string HostPath => Path.Combine(InstallFolder(Host,false),Host.Executable);

    internal async Task WarmManagedClientAsync()
    {
        // Local files only. PrepareAsync's installation gate also covers a
        // request arriving while the first extraction is still in progress.
        if (!Available(Client) || File.Exists(Path.Combine(InstallFolder(Client,true),RevisionFile))) return;
        try { await PrepareAsync(Client,CancellationToken.None,managedClient:true).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        { /* A subsequent desktop request will surface any install error. */ }
    }

    private string InstallFolder(StreamComponent component,bool managed) =>
        Path.Combine(root,(managed ? "managed-" : "")+component.Folder);

    internal async Task<string> PrepareAsync(StreamComponent component,CancellationToken token,bool managedClient=false)
    {
        string archive=Path.Combine(packages,component.Archive);
        string standalone=InstallFolder(component,false);
        string install=InstallFolder(component,managedClient);
        string executable=Path.Combine(install,component.Executable);
        await installGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (File.Exists(executable))
            {
                if (!File.Exists(Path.Combine(install,RevisionFile)))
                {
                    if (!Available(component)) throw new IOException("缺少新版串流组件，请用完整的 CampusLink 安装包更新。");
                    await Task.Run(()=>UpgradeExecutable(archive,component,install,executable,token),token).ConfigureAwait(false);
                }
                if (managedClient)
                    await Task.Run(()=>ConfigureManagedClient(Path.Combine(install,ClientPreferences)),token).ConfigureAwait(false);
                return executable;
            }
            if (!Available(component)) throw new IOException("安装包缺少串流组件。请用完整的 CampusLink 安装包更新。");
            if (Directory.Exists(install)) throw new IOException("串流组件不完整。请先备份该版本的串流配置，再移走损坏的组件目录后重试。");
            return await Task.Run(async () =>
            {
                // Keep the stage on the same volume as the profile so publication is a directory rename.
                string stage=Path.Combine(root,"extract-"+Guid.NewGuid().ToString("N"));
                try
                {
                    await ExtractAsync(archive,stage,token).ConfigureAwait(false);
                    string stagedExecutable=Path.Combine(stage,component.Executable);
                    if (!File.Exists(stagedExecutable)) throw new InvalidDataException("安装包中的串流组件不完整。");
                    string folder=Path.GetDirectoryName(stagedExecutable)!;
                    if (component==Client)
                    {
                        if (!File.Exists(Path.Combine(folder,"portable.dat"))) throw new InvalidDataException("内置 Moonlight 缺少便携配置。");
                        string preferences=Path.Combine(folder,ClientPreferences);
                        Directory.CreateDirectory(Path.GetDirectoryName(preferences)!);
                        File.WriteAllText(preferences,"[General]\nsunshineabr=true\n");
                        if (managedClient)
                        {
                            // The managed session uses the CampusLink clipboard, even with an older Sunshine host.
                            File.Delete(Path.Combine(folder,"moonlight-clipboard-helper.exe"));
                            string existing=Path.Combine(standalone,ClientPreferences);
                            if (File.Exists(existing)) File.Copy(existing,preferences,overwrite:true);
                            ConfigureManagedClient(preferences);
                        }
                    }
                    else
                    {
                        string config=Path.Combine(folder,"config");
                        Directory.CreateDirectory(config);
                        File.WriteAllText(Path.Combine(config,"sunshine.conf"),HostDefaults);
                    }
                    File.WriteAllText(Path.Combine(stage,RevisionFile),"");
                    token.ThrowIfCancellationRequested();
                    Directory.Move(stage,install);
                    return executable;
                }
                finally
                {
                    if (Path.GetDirectoryName(Path.GetFullPath(stage))==root && Directory.Exists(stage))
                        Directory.Delete(stage,true);
                }
            },token).ConfigureAwait(false);
        }
        finally { installGate.Release(); }
    }

    // Only the executable differs from the upstream portable build. A locked
    // executable must fail the upgrade, not silently negotiate live pause.
    private static void UpgradeExecutable(string archive,StreamComponent component,string install,string executable,CancellationToken token)
    {
        using var zip=ZipFile.OpenRead(archive);
        var entry=zip.GetEntry(component.Executable.Replace('\\','/'))
            ?? throw new InvalidDataException("安装包中的串流组件不完整。");
        string temp=executable+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            entry.ExtractToFile(temp);
            token.ThrowIfCancellationRequested();
            try { File.Move(temp,executable,overwrite:true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new IOException("串流组件无法更新，请关闭正在运行的 Moonlight 或 Sunshine 后重试。",ex); }
            File.WriteAllText(Path.Combine(install,RevisionFile),"");
        }
        finally { File.Delete(temp); }
    }

    private static Task ExtractAsync(string archive,string stage,CancellationToken token)
    {
        // Moonlight contains over 1,300 files. Give each worker its own ZIP
        // reader (ZipArchive shares a seek position), never its own staging tree.
        string root=Directory.CreateDirectory(stage).FullName+Path.DirectorySeparatorChar;
        int next=-1;
        int workers=Math.Min(4,Environment.ProcessorCount);
        return Task.WhenAll(Enumerable.Range(0,workers).Select(_=>Task.Run(()=>
        {
            using var zip=ZipFile.OpenRead(archive);
            var directories=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries=zip.Entries;
            int index;
            while ((index=Interlocked.Increment(ref next))<entries.Count)
            {
                token.ThrowIfCancellationRequested();
                var entry=entries[index];
                string path=Path.GetFullPath(Path.Combine(root,entry.FullName));
                if (Path.IsPathRooted(entry.FullName) || entry.FullName.Contains(':') ||
                    !path.StartsWith(root,StringComparison.Ordinal))
                    throw new InvalidDataException("串流组件包含无效路径。");
                string folder=Path.GetDirectoryName(path)!;
                if (directories.Add(folder)) Directory.CreateDirectory(folder);
                if (Path.GetFileName(path).Length>0) entry.ExtractToFile(path,overwrite:false);
                else if (entry.Length!=0) throw new InvalidDataException("串流组件目录无效。");
            }
        },token)));
    }

    private static void ConfigureManagedClient(string preferences)
    {
        var lines=File.Exists(preferences) ? File.ReadAllLines(preferences).ToList() : [];
        int general=lines.FindIndex(line=>line.Trim().Equals("[General]",StringComparison.OrdinalIgnoreCase));
        if (general<0)
        {
            lines.InsertRange(0,["[General]",""]);
            general=0;
        }
        // V+ applies these saved overrides in addition to the CLI's resolution and the host's topology policy.
        // A copied or older portable profile can disable ABR (V+ also defaults it off if absent).
        bool changed=Set("sunshineabr","true");
        changed|=Set("screencombinationmode","-1");
        changed|=Set("streamresolutionscale","false");
        // V+ can substitute a saved host FPS after processing --fps.
        changed|=Set("remotefps","false");
        // V+ defaults to a native floating menu. The managed window uses DesktopHud instead.
        changed|=Set("overlaymenuplacement","0");
        // V+ 6.5.11: PRL_OFF=1. Absolute mouse mode does not disable
        // pointer-region locking. Do not inherit a saved fullscreen/always
        // confinement from the standalone client into the managed window.
        changed|=Set("pointerregionlock","1");
        changed|=Set("connwarnings","false");
        // Desktop mode intentionally uses an absolute mouse. V+ otherwise holds
        // every launch for a 3.5 s game warning in its hidden StreamSegue window.
        changed|=Set("confwarnings","false");
        // The managed CLI already has an endpoint and is updated with CampusLink.
        changed|=Set("mdns","false");
        changed|=Set("autoupdatecheck","false");
        if (!changed) return;

        bool Set(string key,string value)
        {
            string setting=key+"="+value;
            int end=lines.FindIndex(general+1,line=>line.TrimStart().StartsWith('['));
            if (end<0) end=lines.Count;
            int index=lines.FindIndex(general+1,end-general-1,line=>
                line.Split('=',2)[0].Trim().Equals(key,StringComparison.OrdinalIgnoreCase));
            if (index<0) lines.Insert(general+1,setting);
            else if (lines[index]==setting) return false;
            else lines[index]=setting;
            return true;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(preferences)!);
        string stage=preferences+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllLines(stage,lines);
            File.Move(stage,preferences,overwrite:true);
        }
        finally { File.Delete(stage); }
    }

    private const string HostDefaults="""
        address_family = both
        upnp = disabled
        origin_web_ui_allowed = pc
        lan_encryption_mode = 2
        wan_encryption_mode = 2
        install_steam_audio_drivers = disabled
        """;
}

/// <summary>Tracks only the local host process explicitly started from CampusLink.</summary>
internal static class BundledStreamHost
{
    private static Process? process;
    internal static SemaphoreSlim StartupGate { get; }=new(1);
    internal const int ManagementPort=47990;
    // Allow slow GPU initialization, leaving time for extraction and signaling
    // within the 30 s approval window used by existing viewers.
    internal static readonly TimeSpan StartupTimeout=TimeSpan.FromSeconds(24);
    internal static bool Running => process is { HasExited:false };

    internal static async Task StartAsync(string path,CancellationToken token)
    {
        await StartupGate.WaitAsync(token);
        try { await StartExclusiveAsync(path,token); }
        finally { StartupGate.Release(); }
    }

    private static async Task StartExclusiveAsync(string path,CancellationToken token)
    {
        if (Running) return;
        foreach (int port in new[] { SunshineTarget.DefaultPort,ManagementPort })
            if (await ListeningAsync(port,token))
                throw new InvalidOperationException($"本机 TCP {port} 已被使用。请先停止已有 Sunshine，或继续使用已有主机。");
        token.ThrowIfCancellationRequested();
        PrepareDisplayRecovery(path,managed:false);
        process?.Dispose();
        process=Process.Start(new ProcessStartInfo(path)
        { UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(path)!,CreateNoWindow=true })
            ?? throw new InvalidOperationException("无法启动内置 Sunshine。");
        using var startup=CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(StartupTimeout);
        try
        {
            while (true)
            {
                if (!Running) throw new InvalidOperationException("内置 Sunshine 已退出。请检查显卡和活动显示器，再重试。");
                if (await ListeningAsync(ManagementPort,startup.Token)) return;
                await Task.Delay(250,startup.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Stop();
            throw new InvalidOperationException("内置 Sunshine 管理页未能启动。请检查显卡、显示器和本机端口。");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    internal static void PrepareDisplayRecovery(string executable,bool managed)
    {
        // Foundation reads its recovery state beside the executable, even with a separate
        // session config. Keep the shared executable path so existing firewall rules still work.
        string snapshot=Path.Combine(Path.GetDirectoryName(executable)!,"config","original_display_settings.json");
        string held=snapshot+".campuslink-backup";
        if (File.Exists(snapshot) && File.Exists(held))
            File.Move(held,held+"."+Guid.NewGuid().ToString("N"));
        if (managed && File.Exists(snapshot))
            File.Move(snapshot,held);
        else if (!managed && File.Exists(held))
            File.Move(held,snapshot);
    }

    internal static void Stop()
    {
        if (process is not { } owned) return;
        try
        {
            if (!owned.HasExited)
            {
                owned.Kill();
                if (!owned.WaitForExit(1500)) throw new InvalidOperationException("内置 Sunshine 仍在退出，请稍后再试。");
            }
        }
        catch (InvalidOperationException) when (owned.HasExited) { }
        owned.Dispose();
        process=null;
    }

    internal static async Task<bool> ListeningAsync(int port,CancellationToken token)
    {
        foreach (IPAddress loopback in new[] { IPAddress.IPv6Loopback,IPAddress.Loopback })
        {
            using var socket=new Socket(loopback.AddressFamily,SocketType.Stream,ProtocolType.Tcp);
            using var probe=CancellationTokenSource.CreateLinkedTokenSource(token);
            probe.CancelAfter(TimeSpan.FromMilliseconds(300));
            try { await socket.ConnectAsync(loopback,port,probe.Token); return true; }
            catch (SocketException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        return false;
    }
}
