using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace CampusLink.App;

/// <summary>Runs a single, separately paired Sunshine host only for a CampusLink desktop session.</summary>
internal sealed class ManagedDesktopHost : IDisposable
{
    private readonly ManagedDesktopProcess process;
    private readonly HttpClient http;
    private readonly StreamStartupProbe probe;
    private ManagedDesktopHost(ManagedDesktopProcess process,HttpClient http,StreamStartupProbe probe)
    { this.process=process; this.http=http; this.probe=probe; }

    internal bool Running => !process.Process.HasExited;
    internal StreamVideoGate VideoGate=>process.VideoGate;
    private bool hasStreamed;
    internal int InitialClientCount { get; private set; }
    internal StreamSourceSize? SourceSize { get; private set; }
    private Task<StreamSourceSize?>? pairingMeasurement;

    internal async Task FinishPairingMeasurementAsync()
    {
        if (pairingMeasurement is { } measurement) SourceSize=await measurement;
    }

    internal static async Task<ManagedDesktopHost> StartAsync(string root,string executable,string verifiedKey,CancellationToken token,
        bool loopbackOnly=false)
    {
        await BundledStreamHost.StartupGate.WaitAsync(token);
        // The port table, profile I/O, process creation and local TLS handshake
        // shouldn't queue behind WPF (or block the sharing bar's Stop action).
        try { return await Task.Run(()=>StartExclusiveAsync(root,executable,verifiedKey,token,loopbackOnly),token); }
        finally { BundledStreamHost.StartupGate.Release(); }
    }

    private static async Task<ManagedDesktopHost> StartExclusiveAsync(string root,string executable,string verifiedKey,CancellationToken token,bool loopbackOnly)
    {
        if (await PortsOccupiedAsync(SunshineTarget.DefaultPort,BundledStreamHost.ManagementPort,token))
            throw new IOException("已有 Sunshine 正在使用串流端口。请先停止它，再开启远程桌面。");
        string id=Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(verifiedKey)));
        string folder=Path.GetFullPath(Path.Combine(root,"remote-stream-hosts",id));
        Directory.CreateDirectory(folder);
        string config=Path.Combine(folder,"sunshine.conf");
        string cert=Path.Combine(folder,"host.pem");
        string auth=Path.Combine(folder,"local-auth.token");
        await WriteConfigurationAsync(folder,token);
        token.ThrowIfCancellationRequested();
        BundledStreamHost.PrepareDisplayRecovery(executable,managed:true);
        var command=MoonlightStream.OpenClient(executable);
        command.CreateNoWindow=true;
        command.RedirectStandardOutput=true;
        command.ArgumentList.Add(config);
        if (loopbackOnly)
        {
            // Isolated native component probe, no remote access or input.
            foreach (string option in new[] { "address_family=ipv4","bind_address=127.0.0.1",
                "mouse=disabled","keyboard=disabled","controller=disabled","encoder=software" })
                command.ArgumentList.Add(option);
        }
        var hint=await StreamEncoderHint.ReadAsync(Path.Combine(folder,"sunshine.log"),executable,token);
        if (hint is not null)
        {
            command.ArgumentList.Add("encoder="+hint.Backend); // Foundation validates it and retains fallback.
            // A working HEVC stream doesn't need AV1's two extra encoder startups.
            if (hint.SkipAv1) command.ArgumentList.Add("av1_mode=1");
        }
        token.ThrowIfCancellationRequested();
        var process=ManagedDesktopProcess.Start(command);
        process.BeginStartup();
        string pending="启动管理服务（TCP 47990）";
        try
        {
            // Use only this owned process's startup probe, never a size left behind in a log from a prior connection.
            var screens=System.Windows.Forms.Screen.AllScreens;
            var capture=new StreamStartupProbe(screens is [var screen]
                ? new StreamSourceSize(screen.Bounds.Width,screen.Bounds.Height) : null,preferredEncoder:hint?.Backend);
            process.Process.OutputDataReceived+=(_,e)=>capture.Observe(e.Data);
            process.Process.BeginOutputReadLine();
            using var startup=CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(BundledStreamHost.StartupTimeout);
            while (!process.Process.HasExited)
            {
                // Credentials from the previous run may still be on disk. Don't spend a
                // Windows loopback connect timeout on a listener that hasn't started yet.
                if (File.Exists(cert) && File.Exists(auth) &&
                    await PortsOccupiedAsync(null,BundledStreamHost.ManagementPort,startup.Token))
                {
                    pending="验证本机管理接口";
                    byte[] publicCert;
                    using (var x509=X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(cert,startup.Token)))
                        publicCert=x509.RawData;
                    string localToken=(await File.ReadAllTextAsync(auth,startup.Token)).Trim();
                    if (localToken.Length==64 && localToken.All(Uri.IsHexDigit))
                    {
                        var handler=new HttpClientHandler {UseProxy=false,AllowAutoRedirect=false,
                            ServerCertificateCustomValidationCallback=(_,remote,_,_) => remote is not null &&
                                remote.RawData.AsSpan().SequenceEqual(publicCert)};
                        var http=new HttpClient(handler)
                        {
                            // An IPv4-only loopback test has no ::1 listener. Waiting for
                            // that socket to fail can exceed the entire API timeout.
                            BaseAddress=new(loopbackOnly ? "https://127.0.0.1:47990/" : "https://localhost:47990/"),
                            Timeout=TimeSpan.FromSeconds(2),
                            // Performance snapshots include the current stream and recent FPS switches.
                            MaxResponseContentBufferSize=384*1024
                        };
                        http.DefaultRequestHeaders.Add("X-Sunshine-Local-Token",localToken);
                        var host=new ManagedDesktopHost(process,http,capture);
                        try
                        {
                            host.InitialClientCount=await host.ClientCountAsync(startup.Token);
                            pending="启动串流控制端口（TCP 47989）";
                            // Management can be ready while the GameStream control listener is still starting.
                            // Do not spend the first PIN (or launch Moonlight) before it can receive a request.
                            while (!await PortsOccupiedAsync(null,SunshineTarget.DefaultPort,startup.Token))
                            {
                                if (process.Process.HasExited) throw new IOException("内置 Sunshine 启动时已退出。");
                                await Task.Delay(100,startup.Token);
                            }
                            // PIN exchange only needs the authenticated API and control port.
                            // Keep measuring in parallel; only the actual stream needs the size.
                            if (host.InitialClientCount==0)
                                host.pairingMeasurement=capture.WaitForSizeAsync(token,token);
                            else
                            {
                                pending="完成显卡编码器检测";
                                host.SourceSize=await capture.WaitForSizeAsync(startup.Token,token);
                            }
                            token.ThrowIfCancellationRequested();
                            if (!host.Running) throw new IOException("内置 Sunshine 启动时已退出。");
                            process.EndStartup();
                            return host;
                        }
                        catch (Exception ex) when ((ex is HttpRequestException or OperationCanceledException) &&
                            !startup.IsCancellationRequested)
                        {
                            http.Dispose();
                            if (loopbackOnly && ex is HttpRequestException failure)
                                pending=$"验证本机管理接口（{failure.HttpRequestError} {failure.StatusCode}）";
                        }
                        catch { http.Dispose(); throw; }
                    }
                }
                await Task.Delay(100,startup.Token);
            }
            throw new IOException("内置 Sunshine 已退出。请检查显示器和显卡，再试一次。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { process.Dispose(); throw new IOException($"内置 Sunshine 超时，未能{pending}。请重试或使用备用远程桌面。"); }
        catch { process.Dispose(); throw; }
    }

    internal static async Task<bool> PortsOccupiedAsync(int? control,int management,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            // Starting an idle host should not incur four loopback connect timeouts on Windows.
            var listeners=System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            return listeners.Any(ep=>ep.Port==control || ep.Port==management);
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            return control is { } port && await BundledStreamHost.ListeningAsync(port,token) ||
                await BundledStreamHost.ListeningAsync(management,token);
        }
    }

    internal static async Task WriteConfigurationAsync(string folder,CancellationToken token)
    {
        // Foundation requires an env node even with no overrides. Suppress its Big Screen
        // migration: this isolated host should offer only the desktop, with no launch commands.
        await File.WriteAllTextAsync(Path.Combine(folder,"apps.json"),
            $$"""{"env":{},"apps":[{"name":"{{MoonlightStream.DesktopAppName}}"}],"default-apps-seen":["big-screen"]}""",token);
        await File.WriteAllTextAsync(Path.Combine(folder,"sunshine.conf"),Configuration(folder),token);
    }

    private static string Configuration(string folder)
    {
        string FileIn(string name)=>Path.Combine(folder,name).Replace('\\','/');
        // Foundation manages display modes independently of video encoding and does not
        // recognize dd_configuration_option. Keep the current desktop mode at any stream size.
        // Driver profile changes can block both startup and RTSP ANNOUNCE in NvAPI.
        // Disable only that integration; keep automatic hardware encoder selection.
        // Only repeat idle frames at 10 FPS. New frames wake the encoder immediately;
        // Foundation caps the temporary input boost at the negotiated stream FPS.
        return $"""
            address_family = both
            port = 47989
            upnp = disabled
            origin_web_ui_allowed = pc
            lan_encryption_mode = 2
            wan_encryption_mode = 2
            install_steam_audio_drivers = disabled
            nvenc_manage_driver_settings = disabled
            system_tray = disabled
            launch_splash = disabled
            clipboard_sync = disabled
            telemetry_consent = off
            telemetry_errors = off
            display_device_prep = no_operation
            resolution_change = no_operation
            refresh_rate_change = no_operation
            hdr_prep = no_operation
            variable_refresh_rate = enabled
            minimum_fps_target = 10
            input_activity_boost = enabled
            input_activity_boost_fps = 240
            input_activity_boost_window_ms = 150
            file_apps = {FileIn("apps.json")}
            file_state = {FileIn("clients.json")}
            credentials_file = {FileIn("clients.json")}
            pkey = {FileIn("host-key.pem")}
            cert = {FileIn("host.pem")}
            log_path = {FileIn("sunshine.log")}
            """;
    }

    internal async Task<int> ClientCountAsync(CancellationToken token)
    {
        var body=await ReadAsync("api/clients/list",token);
        if (!body.TryGetProperty("named_certs",out var clients) || clients.ValueKind!=JsonValueKind.Array)
            throw new IOException("Sunshine 没有返回配对状态。");
        return clients.GetArrayLength();
    }

    internal Task<JsonElement> PerformanceSnapshotAsync(CancellationToken token)=>ReadAsync("api/perf/current",token);

    internal async Task<(StreamPerformance? Sample,bool Inactive)> PerformanceAsync(CancellationToken token)
    {
        if (probe.ClientDisconnected) return (null,true);
        var snapshot=await PerformanceSnapshotAsync(token).ConfigureAwait(false);
        var sample=StreamPerformance.FromSunshine(snapshot);
        if (sample is not null) hasStreamed=true;
        return (sample,hasStreamed && sample is null && StreamPerformance.NoVideoSession(snapshot));
    }

    internal static string? DecodePin(ReadOnlySpan<byte> bytes) =>
        bytes.Length==4 && bytes.IndexOfAnyExceptInRange((byte)'0',(byte)'9')<0 ? System.Text.Encoding.ASCII.GetString(bytes) : null;

    internal async Task<bool> ConfirmPinAsync(string pin,string name,CancellationToken token)
    {
        // Wait for Moonlight to reach the host; never submit to a second or ambiguous pending request.
        for (int attempt=0;attempt<36;attempt++)
        {
            var body=await ReadAsync("api/pairing/pending",token);
            if (!body.TryGetProperty("requests",out var queue) || queue.ValueKind!=JsonValueKind.Array) return false;
            if (queue.GetArrayLength()==0) {await Task.Delay(250,token); continue;}
            if (queue.GetArrayLength()!=1 || queue[0].ValueKind!=JsonValueKind.Object ||
                !queue[0].TryGetProperty("id",out var request) || request.ValueKind!=JsonValueKind.String) return false;
            string? id=request.GetString();
            if (id is not { Length:>0 and <=64 } || id.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')) return false;
            using var response=await http.PostAsJsonAsync("api/pairing/pin",new { id,pin,name },token);
            response.EnsureSuccessStatusCode();
            var result=await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken:token);
            return result.TryGetProperty("status",out var status) &&
                (status.ValueKind==JsonValueKind.True || status.ValueKind==JsonValueKind.String && status.GetString()=="true");
        }
        return false;
    }

    private async Task<JsonElement> ReadAsync(string path,CancellationToken token) =>
        await http.GetFromJsonAsync<JsonElement>(path,token);

    public void Dispose()
    {
        http.Dispose();
        process.Dispose();
    }
}

/// <summary>Closing CampusLink, including an unexpected exit, terminates its own streaming children.</summary>
internal sealed class ManagedDesktopProcess : IDisposable
{
    private readonly SafeFileHandle job;
    internal Process Process { get; }
    internal StreamVideoGate VideoGate { get; }
    private bool boosted;
    private ManagedDesktopProcess(SafeFileHandle job,Process process,StreamVideoGate gate)
    { this.job=job; Process=process; VideoGate=gate; }

    internal static ManagedDesktopProcess Start(ProcessStartInfo command)
    {
        SafeFileHandle handle=CreateJobObject(IntPtr.Zero,null);
        Process? process=null;
        StreamVideoGate? gate=null;
        try
        {
            if (handle.IsInvalid) throw new Win32Exception();
            var limits=new ExtendedLimits {Basic=new() {Flags=0x2000}}; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(handle,9,ref limits,(uint)Marshal.SizeOf<ExtendedLimits>())) throw new Win32Exception();
            gate=new(command);
            process=Process.Start(command) ?? throw new IOException("无法启动内置串流程序。");
            if (!AssignProcessToJobObject(handle,process.SafeHandle)) throw new Win32Exception();
            return new(handle,process,gate);
        }
        catch
        {
            handle.Dispose();
            gate?.Dispose();
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
                finally { process.Dispose(); }
            }
            throw;
        }
    }

    // Both the headless host and the hidden Qt launcher compete as background
    // windows. Give their initialization work a short boost, not the live stream.
    internal void BeginStartup()
    {
        try
        {
            if (Process.PriorityClass!=ProcessPriorityClass.Normal) return;
            Process.PriorityClass=ProcessPriorityClass.AboveNormal;
            boosted=true;
            SetStartupQos(true);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    }

    internal void EndStartup()
    {
        if (!boosted) return;
        boosted=false;
        try
        {
            SetStartupQos(false);
            Process.Refresh();
            if (Process.PriorityClass==ProcessPriorityClass.AboveNormal)
                Process.PriorityClass=ProcessPriorityClass.Normal;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    }

    private void SetStartupQos(bool starting)
    {
        // ProcessPowerThrottling: opt out of execution-speed throttling only
        // during startup, then return scheduling to Windows. Optional on old builds.
        const uint executionSpeed=1;
        uint[] policy=[1,starting ? executionSpeed : 0,0];
        SetProcessInformation(Process.SafeHandle,4,policy,12);
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(SafeProcessHandle process,int infoClass,[In] uint[] policy,int size);

    public void Dispose()
    {
        job.Dispose();
        VideoGate.Dispose();
        Process.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime,JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet,MaximumWorkingSet;
        public uint ProcessLimit;
        public nuint Affinity;
        public uint Priority,Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps,WriteOps,OtherOps,ReadBytes,WriteBytes,OtherBytes;
        public nuint ProcessMemory,JobMemory,PeakProcessMemory,PeakJobMemory;
    }

    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes,string? name);
    [DllImport("kernel32",SetLastError=true)]
    private static extern bool SetInformationJobObject(SafeFileHandle handle,int info,ref ExtendedLimits limits,uint size);
    [DllImport("kernel32",SetLastError=true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job,SafeProcessHandle process);
}
