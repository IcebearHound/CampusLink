using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;

namespace CampusLink.App;

internal sealed record StreamComponent(string Archive,string Executable);

internal sealed class BundledStreaming(string profileRoot,string? appRoot=null)
{
    internal static readonly StreamComponent Client=new("Moonlight-VPlus-Portable-x64-6.5.11.zip","Moonlight.exe");
    internal static readonly StreamComponent Host=new("Sunshine.v2026.1202.Portable-x64.zip",Path.Combine("Sunshine","sunshine.exe"));
    internal static bool Present => File.Exists(Path.Combine(AppContext.BaseDirectory,"StreamComponents",Client.Archive)) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory,"StreamComponents",Host.Archive));
    private static readonly SemaphoreSlim installGate=new(1);
    private readonly string root=Path.GetFullPath(Path.Combine(profileRoot,"stream-components"));
    private readonly string packages=Path.Combine(appRoot ?? AppContext.BaseDirectory,"StreamComponents");

    internal bool Available(StreamComponent component) => File.Exists(Path.Combine(packages,component.Archive));

    internal async Task<string> PrepareAsync(StreamComponent component,CancellationToken token,bool managedClient=false)
    {
        string archive=Path.Combine(packages,component.Archive);
        string standalone=Path.Combine(root,Path.GetFileNameWithoutExtension(component.Archive));
        string install=managedClient ? Path.Combine(root,"managed-"+Path.GetFileName(standalone)) : standalone;
        string executable=Path.Combine(install,component.Executable);
        await installGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (File.Exists(executable)) return executable;
            if (!Available(component)) throw new IOException("安装包缺少串流组件。请用完整的 CampusLink 安装包更新。");
            if (Directory.Exists(install)) throw new IOException("串流组件不完整。请先备份该版本的串流配置，再移走损坏的组件目录后重试。");
            return await Task.Run(() =>
            {
                // Keep the stage on the same volume as the profile so publication is a directory rename.
                string stage=Path.Combine(root,"extract-"+Guid.NewGuid().ToString("N"));
                try
                {
                    ZipFile.ExtractToDirectory(archive,stage);
                    string stagedExecutable=Path.Combine(stage,component.Executable);
                    if (!File.Exists(stagedExecutable)) throw new InvalidDataException("安装包中的串流组件不完整。");
                    string folder=Path.GetDirectoryName(stagedExecutable)!;
                    if (component==Client)
                    {
                        if (!File.Exists(Path.Combine(folder,"portable.dat"))) throw new InvalidDataException("内置 Moonlight 缺少便携配置。");
                        const string organization="Moonlight Game Streaming Project";
                        string config=Path.Combine(folder,organization);
                        Directory.CreateDirectory(config);
                        string preferences=Path.Combine(config,"Moonlight.ini");
                        File.WriteAllText(preferences,"[General]\nsunshineabr=true\n");
                        if (managedClient)
                        {
                            // The managed session uses the CampusLink clipboard, even with an older Sunshine host.
                            File.Delete(Path.Combine(folder,"moonlight-clipboard-helper.exe"));
                            string existing=Path.Combine(standalone,organization,"Moonlight.ini");
                            if (File.Exists(existing)) File.Copy(existing,preferences,overwrite:true);
                        }
                    }
                    else
                    {
                        string config=Path.Combine(folder,"config");
                        Directory.CreateDirectory(config);
                        File.WriteAllText(Path.Combine(config,"sunshine.conf"),HostDefaults);
                    }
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
    internal const int ManagementPort=47990;
    internal static bool Running => process is { HasExited:false };

    internal static async Task StartAsync(string path,CancellationToken token)
    {
        if (Running) return;
        foreach (int port in new[] { SunshineTarget.DefaultPort,ManagementPort })
            if (await ListeningAsync(port,token))
                throw new InvalidOperationException($"本机 TCP {port} 已被使用。请先停止已有 Sunshine，或继续使用已有主机。");
        token.ThrowIfCancellationRequested();
        process?.Dispose();
        process=Process.Start(new ProcessStartInfo(path)
        { UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(path)!,CreateNoWindow=true })
            ?? throw new InvalidOperationException("无法启动内置 Sunshine。");
        try
        {
            for (int attempt=0;attempt<30;attempt++)
            {
                if (!Running) throw new InvalidOperationException("内置 Sunshine 已退出。请检查显卡和活动显示器，再重试。");
                if (await ListeningAsync(ManagementPort,token)) return;
                await Task.Delay(250,token);
            }
            throw new InvalidOperationException("内置 Sunshine 管理页未能启动。请检查显卡、显示器和本机端口。");
        }
        catch
        {
            Stop();
            throw;
        }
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
