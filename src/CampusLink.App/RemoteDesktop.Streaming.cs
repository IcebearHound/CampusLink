using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Globalization;
using System.Text;

namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    internal static string? StreamingBlocker(Peer peer)
    {
        var wire=peer.Wire;
        if (!wire.LocalStreaming)
            return "本机没有启用串流组件。请使用完整的 CampusLink 安装包，或解压完整便携包后重新连接。";
        if (!wire.RemoteStreaming)
            return "对方未报告串流能力。请确认对方运行的是含串流组件的完整 Windows 版，再重新连接；也可使用备用远程桌面。";
        if (!wire.SupportsTrust)
            return "当前连接无法验证设备身份。请断开后重新连接，再发起远程桌面。";
        if (wire.Closed.IsCancellationRequested)
            return peer.CanRepair ? null : "远程桌面通道已断开。请重新连接设备，无需重新配对。";
        return StreamAddress(wire.SelectedAddresses().Remote) is not null ? null :
            "当前网络路径不能用于串流。请通过可互通的局域网或 IPv6 直连后再试，也可改用备用远程桌面。";
    }

    internal static string? StreamAddress(IPAddress? address)
    {
        if (address is null || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Any)) return null;
        if (address.AddressFamily==AddressFamily.InterNetworkV6)
            return address.ScopeId==0 && !address.IsIPv4MappedToIPv6 && !address.IsIPv6LinkLocal && !address.IsIPv6Multicast
                ? FormattableString.Invariant($"[{address}]:{SunshineTarget.DefaultPort}") : null;
        if (address.AddressFamily!=AddressFamily.InterNetwork) return null;
        byte[] bytes=address.GetAddressBytes();
        bool local=IPAddress.IsLoopback(address) || bytes[0]==10 || bytes[0]==172 && bytes[1] is >=16 and <=31 ||
            bytes[0]==192 && bytes[1]==168;
        return local ? FormattableString.Invariant($"{address}:{SunshineTarget.DefaultPort}") : null;
    }

    private void ShowStreamRequest(Session s,string? status=null,bool minimized=false)
    {
        var window=new DesktopViewer(s.Peer.Name,input=>SendInput(s,input),_=>false,()=>End(s),_=>{},_=>{},_=>{},streaming:true,
            shortcut:s.Peer.Shortcut,reconnecting:status is not null)
        { ShowActivated=status is null };
        window.UseNativeFrame();
        if (minimized) window.WindowState=WindowState.Minimized;
        if (status is not null) window.SetPending(status);
        s.Window=s.Viewer=window;
        window.StateChanged+=(_,_) =>
        {
            if (session==s && s.Viewer==window && window.WindowState==WindowState.Minimized)
                FinishPreview(s);
        };
        ConfirmViewerClose(s,window);
        window.DisplayPowerChanged+=awake=>
        {
            if (!awake && session==s) End(s,"本机显示器已关闭，远程桌面已结束。");
        };
        window.Show();
    }

    private void OfferStream(Peer peer,Guid id,string key)
    {
        if (disposed || peer.Wire.Closed.IsCancellationRequested) return;
        if (session is { } active && active.Id==id && active.Peer==peer) return;
        if (StreamingBlocker(peer) is not null || WorkspaceOwner is null || !DesktopInputTarget.IsInteractiveDesktop() ||
            !DesktopInputTarget.CanControl || (session is { } current && !EndIfExpired(current)) ||
            (peer.LastRequest!=0 && System.Diagnostics.Stopwatch.GetElapsedTime(peer.LastRequest)<TimeSpan.FromSeconds(8)))
        { TrySend(peer,id,DesktopMessage.Decline); return; }
        peer.LastRequest=System.Diagnostics.Stopwatch.GetTimestamp();
        var s=session=new(peer,id,Phase.Approval,clock.GetTimestamp(),Mode.Streaming) {VerifiedKey=key};
        TrySend(peer,id,DesktopMessage.RequestReceived);
        _=Watch(s);
        bool supportsClipboard=CanShareStreamingClipboard(peer);
        StreamGrant? grant=null;
        try
        {
            grant=Trusted?.FindStream(key);
            if (grant is not null && (grant.Clipboard.HasValue || !supportsClipboard))
            { _=StartStreamHost(s,remember:false,grant.Clipboard==true,trustedReconnect:true); return; }
        }
        catch (IOException ex) { notify(ex.Message); }
        var prompt=requests.Create("远程桌面请求",out var panel,448);
        s.Window=prompt;
        Caption(panel,grant is null
            ? "「"+peer.Name+"」请求观看屏幕并操作鼠标和键盘。只允许你认识的设备。仅观看请改用备用远程桌面。"
            : "「"+peer.Name+"」已获远程控制信任。请确认是否也同步剪贴板，此选择会用于以后的连接。");
        if (grant is null && peer.Wire.SupportsRemoteAppWindows)
            Caption(panel,"对方也可从共享屏幕中选取应用窗口单独查看。");
        var clipboard=new CheckBox { Content=peer.Clipboard?.SupportsFiles==true ? "同步剪贴板（文件需确认接收）" : "同步新复制的文本和图片",
            IsChecked=true,Margin=new(0,8,0,0),
            Visibility=supportsClipboard ? Visibility.Visible : Visibility.Collapsed };
        panel.Children.Add(clipboard);
        var remember=new CheckBox {Content="信任此设备：免确认远程桌面和查看主屏应用",Margin=new(0,8,0,0),
            IsEnabled=Trusted is not null,Visibility=grant is null ? Visibility.Visible : Visibility.Collapsed };
        panel.Children.Add(remember);
        var admin=AddAdminTrustOption(panel,remember,WorkspaceOwner.LocalProfilePath);
        var actions=Buttons(panel);
        ActionButton(actions,"拒绝",()=>End(s,decline:true));
        ActionButton(actions,"允许控制",()=>
        {
            if (remember.IsChecked==true && admin is not null)
            {
                s.AdminPrompt.AskOnConnect=admin.IsChecked==true;
                s.AutoInputStopped=admin.IsChecked!=true;
            }
            _=StartStreamHost(s,grant is not null || remember.IsChecked==true,clipboard.IsChecked==true);
        },primary:true);
        panel.Children.Add(new StreamFirewallPanel(WorkspaceOwner.LocalProfilePath,hideWhenReady:true));
        prompt.Closed+=(_,_)=> { if (session==s && s.Window==prompt) End(s,decline:true,close:false); };
        requests.Show(prompt);
    }

    private static bool CanShareStreamingClipboard(Peer peer) => peer.Wire.SupportsStreamingClipboard && peer.Clipboard is not null;

    private async Task StartStreamHost(Session s,bool remember,bool clipboard,bool trustedReconnect=false)
    {
        if (session!=s || s.LaunchingStream || WorkspaceOwner is not { } workspace || s.VerifiedKey is not { } key) return;
        if (!DesktopInputTarget.IsInteractiveDesktop() || !DesktopInputTarget.CanControl)
        { End(s,"当前 Windows 桌面不可控制。",decline:true); return; }
        // Throttle unanswered prompts, not an approved cold start that may need another attempt.
        s.Peer.LastRequest=0;
        s.LaunchingStream=true;
        s.RequestReceived=true;
        Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
        bool supportsClipboard=CanShareStreamingClipboard(s.Peer);
        s.Clipboard=supportsClipboard && clipboard;
        if (!ShowSharingStatus(s,null,s.Clipboard,"正在共享屏幕 · 远程桌面")) return;
        if (!Send(s,DesktopMessage.RequestReceived,[1])) return;
        var token=s.Life.Token;
        try
        {
            // This path is only for a verified, previously granted desktop,
            // after showing the local stop UI. Never guess which screen to share.
            if (trustedReconnect && s.Peer.Wire.SupportsStreamPreview && !SessionLocked() &&
                System.Windows.Forms.Screen.AllScreens is [var screen] && screen.Primary)
                _=RunPreview(s,screen.Bounds,token);
            string executable=await new BundledStreaming(workspace.LocalProfilePath).PrepareAsync(BundledStreaming.Host,token);
            var starting=ManagedDesktopHost.StartAsync(workspace.LocalProfilePath,executable,key,token);
            var firewall=StreamFirewall.InspectAsync(workspace.LocalProfilePath);
            var host=await starting;
            if (session!=s) {host.Dispose(); return;}
            s.StreamHost=host;
            s.HostVideoGate=host.VideoGate;
            int count=host.InitialClientCount;
            if (count>1) throw new IOException("此设备的串流配置有多个客户端，请改用备用远程桌面。");
            if (remember)
                try
                {
                    Trusted?.TrustStream(new(key,s.Peer.Name,supportsClipboard ? clipboard : null));
                }
                catch (IOException ex) { notify(ex.Message); }
            s.AwaitingPin=count==0;
            s.Phase=Phase.Hosting;
            s.SharedArea=System.Windows.Forms.Screen.PrimaryScreen?.Bounds;
            // A diagnostic only. Never hold an unattended trusted connection for a local prompt.
            _=ReportFirewallAsync(s,firewall);
            if (session!=s || token.IsCancellationRequested) return;
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            if (s.AwaitingPin)
            {
                s.PreviewHost?.Stop();
                _=ExpireInitialPairing(s,token);
                Send(s,DesktopMessage.StreamReady,[1]);
            }
            else ReadyToStream(s);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (StreamFailure(ex))
        { if (session==s) End(s,ex is IOException ? ex.Message : "无法启动内置 Sunshine。",decline:s.Phase==Phase.Approval); }
    }

    private async Task RunPreview(Session s,System.Drawing.Rectangle screen,CancellationToken token)
    {
        var preview=s.PreviewHost=new StreamPreview(screen);
        try
        {
            await Task.Factory.StartNew(()=>preview.Run(s.Peer.Wire,s.Id,token),token,
                TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }
        catch (Exception ex) when (StreamFailure(ex) || ex is ArgumentException or System.Runtime.InteropServices.ExternalException)
        { /* GDI is optional. A failed preview must not interrupt Sunshine. */ }
        finally
        {
            preview.Stop();
            s.PreviewHost=null;
            if (session==s) TrySend(s.Peer,s.Id,DesktopMessage.StreamPreview);
        }
    }

    private static void FinishPreview(Session s,bool notifyHost=true)
    {
        if (!s.PreviewAllowed && s.Viewer?.Previewing!=true) return;
        s.PreviewAllowed=false;
        s.Viewer?.EndPreview();
        if (notifyHost) TrySend(s.Peer,s.Id,DesktopMessage.StreamPreview);
    }

    private async Task ReportFirewallAsync(Session s,Task<StreamFirewallState?> inspection)
    {
        if (await inspection is not { Missing:not 0 } state || session!=s || s.Metrics is not null) return;
        s.FirewallIssue=state.Missing;
        TrySend(s.Peer,s.Id,DesktopMessage.StreamFirewall,[(byte)state.Missing]);
    }

    private void ReadyToStream(Session s)
    {
        byte features=(byte)(DesktopLinkMonitor.QueueFeature | ClipboardPauseFeature | StreamPauseFeature | LivePauseFeature |
            (s.Clipboard ? ClipboardFeature : 0));
        if (!Send(s,DesktopMessage.Features,[features])) return;
        // Older viewers ignore this optional message and still accept the original one-byte StreamReady.
        if (s.StreamHost?.SourceSize is { } source && !Send(s,DesktopMessage.StreamSourceSize,source.Encode())) return;
        if (!Send(s,DesktopMessage.StreamReady,[0])) return;
        if (s.Clipboard) SetClipboardSession(s,true);
        if (s.StreamHost is { } host)
        {
            _=WatchStreamPerformance(s,host);
            if (s.SharedArea is { } screen) _=WatchPointerLock(s,screen);
        }
    }

    private async Task WatchPointerLock(Session s,System.Drawing.Rectangle screen)
    {
        var token=s.Life.Token;
        var detector=new StreamPointerLock();
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(125));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (session!=s) return;
                if (s.MediaPaused) continue;
                var foreground=RemoteAppWindows.Foreground;
                if (!s.DesktopPaused && detector.Observe(StreamPointerLock.Sample(screen,foreground),foreground) is { } locked)
                    TrySend(s.Peer,s.Id,DesktopMessage.StreamPointerLock,[(byte)(locked ? 1 : 0)]);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task WatchStreamPerformance(Session s,ManagedDesktopHost host)
    {
        var token=s.Life.Token;
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                try
                {
                    // Only the legacy pause expects the native connection to vanish.
                    if (s.MediaPaused && !host.VideoGate.Paused) continue;
                    var resumed=s.MediaResumed;
                    var (sample,inactive)=await host.PerformanceAsync(token);
                    if (session!=s) return;
                    if (resumed!=s.MediaResumed || s.MediaPaused && (!host.VideoGate.Paused || !inactive)) continue;
                    // A disconnect from the old SDL window can outlive its replacement.
                    if (inactive && resumed is { } since && clock.GetElapsedTime(since)<TimeSpan.FromSeconds(8)) continue;
                    if (sample is not null || inactive) s.MediaResumed=null;
                    if (inactive)
                    {
                        s.InputVideoInactive=true;
                        s.InputHelper?.Stop();
                        TrySend(s.Peer,s.Id,DesktopMessage.StreamInactive);
                    }
                    if (sample is not { } active) continue;
                    if (s.InputVideoInactive)
                    {
                        s.InputVideoInactive=false;
                        StartTrustedInput(s);
                    }
                    BeginMetrics(s).UpdateStream(active);
                    TrySend(s.Peer,s.Id,DesktopMessage.StreamMetrics,active.Encode());
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) { return; }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
                {
                    if (token.IsCancellationRequested) return;
                    // A missing sample does not interrupt desktop sharing.
                }
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task ExpireInitialPairing(Session s,CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(2),token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        if (session==s && s.AwaitingPin) End(s,"首次串流配对已超时，请重新发起。");
    }

    private void StreamSignal(Session s,DesktopMessage kind,ReadOnlyMemory<byte> body)
    {
        if (session!=s) return;
        if (kind==DesktopMessage.ViewerDisplay) { StreamDisplay(s,body.Span); return; }
        if (kind==DesktopMessage.StreamPreview && body.IsEmpty)
        {
            s.PreviewHost?.Stop();
            FinishPreview(s,notifyHost:false);
            return;
        }
        if (s.PreviewHost is { } preview)
        {
            if (s.Peer.Wire.Closed.IsCancellationRequested) { preview.Stop(); return; }
            if (kind==DesktopMessage.Presented && body.Length==4)
            {
                preview.Presented(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(body.Span));
                return;
            }
            if (kind==DesktopMessage.Input)
            {
                if (DesktopInput.TryRead(body.Span,out var input)) preview.Apply(input);
                return;
            }
            if (kind==DesktopMessage.StreamAdminInput) preview.Stop();
        }
        if (kind==DesktopMessage.StreamAdminInput) { AdminInputSignal(s,body.Span); return; }
        if (kind==DesktopMessage.RequestReceived && s.Phase==Phase.Requesting && !s.RequestReceived && body.IsEmpty)
        {
            s.RequestReceived=true;
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            s.Viewer?.SetPending("对方已收到请求，等待授权…");
        }
        else if (kind==DesktopMessage.RequestReceived && s.Phase==Phase.Requesting && !s.StreamPeerApproved &&
            body.Length==1 && body.Span[0]==1)
        {
            s.RequestReceived=s.StreamPeerApproved=true;
            s.PreviewAllowed=s.Peer.Wire.SupportsStreamPreview;
            if (s.Viewer?.WindowState==WindowState.Minimized) FinishPreview(s);
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            s.Viewer?.SetPending("对方已允许控制，正在准备两端的串流组件…");
        }
        // The host sends only a profile mask. The viewer can report a failed launch,
        // but only a local user action can start the administrator helper.
        else if (kind==DesktopMessage.StreamFirewall && s.Phase is Phase.Requesting or Phase.Viewing && s.StreamPeerApproved &&
            body.Length==1 && (StreamProfiles)body.Span[0] is StreamProfiles.Private or StreamProfiles.Public or StreamProfiles.Both)
            s.FirewallIssue=(StreamProfiles)body.Span[0];
        else if (kind==DesktopMessage.StreamFirewall && s.Phase==Phase.Hosting && s.FirewallIssue!=0 &&
            body.IsEmpty && s.Metrics is null && WorkspaceOwner is { } owner)
        {
            s.FirewallIssue=0;
            ShowFirewallRepair(owner.LocalProfilePath);
        }
        else if (kind==DesktopMessage.Features && (s.Phase==Phase.Requesting || s.Phase==Phase.Viewing && s.AwaitingPin) &&
            s.StreamPeerApproved && body.Length==1 && !s.FeaturesReceived)
        {
            s.FeaturesReceived=true;
            s.SupportsStreamPause=(body.Span[0]&StreamPauseFeature)!=0;
            s.SupportsLivePause=(body.Span[0]&LivePauseFeature)!=0;
            s.PeerReportsQueue=(body.Span[0]&DesktopLinkMonitor.QueueFeature)!=0;
            s.PeerSupportsClipboardPause=(body.Span[0]&ClipboardPauseFeature)!=0;
            s.Clipboard=CanShareStreamingClipboard(s.Peer) && s.PeerSupportsClipboardPause &&
                (body.Span[0]&ClipboardFeature)!=0;
        }
        else if (kind==DesktopMessage.StreamSourceSize && s.StreamPeerApproved &&
            (s.Phase==Phase.Requesting || s.Phase==Phase.Viewing && s.AwaitingPin) &&
            StreamSourceSize.Decode(body.Span) is { } size)
            s.StreamSource=size;
        else if (kind==DesktopMessage.StreamReady && (s.Phase==Phase.Requesting || s.Phase==Phase.Viewing && s.AwaitingPin) &&
            !s.LaunchingStream && body.Length==1 && body.Span[0]<=1)
        {
            if (s.Phase==Phase.Viewing && body.Span[0]!=0) return;
            s.Phase=Phase.Viewing;
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            bool pairing=body.Span[0]==1;
            if (pairing) FinishPreview(s);
            if (!pairing && s.Clipboard) SetClipboardSession(s,true);
            _=LaunchStreamClient(s,pairing);
        }
        else if (kind==DesktopMessage.StreamPin && s.Phase==Phase.Hosting && s.AwaitingPin &&
            s.StreamPairConfirmation is null && ManagedDesktopHost.DecodePin(body.Span) is { } pin)
            s.StreamPairConfirmation=ConfirmStreamPin(s,pin);
        else if (kind==DesktopMessage.StreamPaired && s.Phase==Phase.Hosting && s.AwaitingPin &&
            s.StreamPairConfirmation is not null && body.IsEmpty)
            _=CompleteStreamPairing(s);
        else if (kind==DesktopMessage.StreamInactive && s.Phase==Phase.Viewing && (!s.MediaPaused || s.SupportsLivePause) &&
            !s.AwaitingPin && body.IsEmpty)
            s.Recovery?.Inactive();
        else if (kind==DesktopMessage.StreamMetrics && s.Phase==Phase.Viewing && !s.MediaPaused && !s.AwaitingPin &&
            StreamPerformance.Decode(body.Span) is { } sample)
        {
            s.Recovery?.Active();
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            BeginMetrics(s).UpdateStream(sample);
            s.StreamViewer?.SetPerformance(sample);
        }
        else if (kind==DesktopMessage.DesktopPaused && s.Peer.Wire.SupportsRemoteAppWindows &&
            s.Phase==Phase.Viewing && body.Length==1 && body.Span[0]<=1)
        {
            s.DesktopPaused=body.Span[0]==1;
            if (s.DesktopPaused) FinishPreview(s);
            s.StreamViewer?.SetDesktopState(s.DesktopPaused,s.StreamInputBlocked);
        }
        else if (kind==DesktopMessage.StreamPointerLock && s.Phase==Phase.Viewing && !s.AwaitingPin &&
            body.Length==1 && body.Span[0]<=1)
        {
            s.StreamPointerLocked=body.Span[0]==1;
            s.StreamViewer?.SetPointerLock(s.StreamPointerLocked);
        }
        else if (kind==DesktopMessage.StreamInputBlocked && s.Phase==Phase.Viewing && !s.AwaitingPin &&
            body.Length==1 && body.Span[0]<=1)
        {
            s.StreamInputBlocked=body.Span[0]==1;
            s.StreamViewer?.SetDesktopState(s.DesktopPaused,s.StreamInputBlocked);
        }
        else if (AppSignal(s,kind,body)) return;
        else if (kind==DesktopMessage.Decline && s.Phase==Phase.Requesting)
            End(s,"对方拒绝了请求，或当前无法共享桌面。请确认对方电脑已解锁且没有其他远程桌面会话，再试一次。",send:false);
        else if (kind==DesktopMessage.End && body.IsEmpty)
            End(s,"对方已结束远程桌面。",send:false);
    }

    private PopupWindow? firewallWindow;

    private void ShowFirewallRepair(string root)
    {
        if (firewallWindow is not null || disposed) return;
        var window=firewallWindow=requests.Create("远程画面未连接",out var panel);
        Caption(panel,"请检查本机串流规则，完成后让对方重新连接。备用远程桌面不受影响。");
        panel.Children.Add(new StreamFirewallPanel(root));
        ActionButton(Buttons(panel),"关闭",window.Close);
        window.Closed+=(_,_)=>firewallWindow=null;
        requests.Show(window);
    }

    private static string StreamStartError(Session s,string fallback)
    {
        if (s.FirewallIssue==0) return fallback;
        TrySend(s.Peer,s.Id,DesktopMessage.StreamFirewall);
        return "串流未连接。被控端的"+StreamFirewallState.Label(s.FirewallIssue)+
            "防火墙规则可能不完整，请在被控端打开「远程访问 → 串流防火墙」检查。也可使用备用远程桌面。";
    }

    private void UpdateStreamDesktopState(Session s)
    {
        bool paused=!DesktopInputTarget.IsInteractiveDesktop();
        if (s.Peer.Wire.SupportsRemoteAppWindows && paused!=s.DesktopPaused)
        {
            s.DesktopPaused=paused;
            if (paused) s.ActiveApp?.Input?.Release();
            if (!Send(s,DesktopMessage.DesktopPaused,[(byte)(paused ? 1 : 0)])) return;
            if (!paused) StartTrustedInput(s);
        }
        if (s.AwaitingPin) return;
        if (s.InputHelper is { Active:true } helper)
        {
            if (PeerSilence(s)>SilenceTime) helper.Stop();
            else helper.Post(paused ? new DesktopInput(DesktopInputKind.ReleaseAll) : null);
        }
        nint elevated=!paused && s.InputHelper?.Active!=true ? DesktopInputTarget.ElevatedForeground(s.SharedArea) : 0;
        if (!paused) CheckAdminPrompt(s,elevated);
        bool blocked=elevated!=0;
        if (blocked==s.StreamInputBlocked) return;
        s.StreamInputBlocked=blocked;
        // On the same authenticated control lane as the pause state. Older viewers ignore this message.
        Send(s,DesktopMessage.StreamInputBlocked,[(byte)(blocked ? 1 : 0)]);
    }

    private async Task<bool> ConfirmStreamPin(Session s,string pin)
    {
        var token=s.Life.Token;
        try
        {
            if (s.StreamHost is { } host && await host.ConfirmPinAsync(pin,s.Peer.Name,token)) return true;
            if (session==s)
            {
                if (s.FirewallIssue!=0 && WorkspaceOwner is { } owner) ShowFirewallRepair(owner.LocalProfilePath);
                End(s,"未能确认唯一的 Moonlight 配对请求，请重试。");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (StreamFailure(ex))
        { if (session==s) End(s,"首次 Moonlight 配对未完成，请重试。"); }
        return false;
    }

    private async Task CompleteStreamPairing(Session s)
    {
        if (s.StreamHost is not { } host) return;
        var token=s.Life.Token;
        try
        {
            if (s.StreamPairConfirmation is not { } confirmation || !await confirmation || session!=s) return;
            // Moonlight may exit successfully just before Sunshine publishes the new client.
            int clients=await WaitForPairedClient(host.ClientCountAsync,token);
            if (session!=s || !s.AwaitingPin) return;
            if (clients!=1)
            { End(s,"Sunshine 未完成此设备的配对，请重新发起。"); return; }
            await host.FinishPairingMeasurementAsync();
            if (session!=s || !s.AwaitingPin || token.IsCancellationRequested) return;
            s.AwaitingPin=false;
            ReadyToStream(s);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (StreamFailure(ex))
        { if (session==s) End(s,"未能确认首次串流配对，请重新发起。"); }
    }

    internal static async Task<int> WaitForPairedClient(Func<CancellationToken,Task<int>> count,CancellationToken token)
    {
        int clients=await count(token);
        for (int i=0;clients==0 && i<8;i++)
        {
            await Task.Delay(150,token);
            clients=await count(token);
        }
        return clients;
    }

    private static Task<string> PrepareClient(MainWindow workspace,CancellationToken token) =>
        new BundledStreaming(workspace.LocalProfilePath).PrepareAsync(BundledStreaming.Client,token,managedClient:true);

    private async Task LaunchStreamClient(Session s,bool firstPair)
    {
        s.LaunchingStream=true;
        var token=s.Life.Token;
        try
        {
            if (WorkspaceOwner is not { } workspace || StreamAddress(s.Peer.Wire.SelectedAddresses().Remote) is not { } endpoint)
                throw new IOException("当前路由不适合远程桌面串流。请使用 IPv6 或局域网直连。");
            s.Viewer?.SetPending(firstPair ? "首次配对：请在 Moonlight 中确认…" : "正在打开串流…");
            string path=await (s.PreparedClient ?? PrepareClient(workspace,token));
            s.PreparedClient=null; // The pairing CLI may rewrite its profile before the first stream.
            token.ThrowIfCancellationRequested();
            if (!firstPair)
            {
                await RunManagedStream(s,path,endpoint,token,ManagedDesktopProcess.Start,MoonlightViewer.FindStreamWindow);
                return;
            }

            var command=MoonlightStream.Command(path,endpoint,pair:true,MoonlightQuality.Adaptive,statistics:false);
            command.Environment.Remove("MOONLIGHT_CLIPBOARD_HELPER");
            string pin=RandomNumberGenerator.GetInt32(10000).ToString("D4",CultureInfo.InvariantCulture);
            command.ArgumentList.Add("--pin");
            command.ArgumentList.Add(pin);
            using var process=ManagedDesktopProcess.Start(command);
            s.StreamProcess=process;
            s.AwaitingPin=true;
            if (!Send(s,DesktopMessage.StreamPin,Encoding.ASCII.GetBytes(pin))) return;
            await process.Process.WaitForExitAsync(token);
            if (session!=s) return;
            s.StreamProcess=null;
            s.LaunchingStream=false;
            if (process.Process.ExitCode==0) Send(s,DesktopMessage.StreamPaired);
            else End(s,StreamStartError(s,"首次 Moonlight 配对未完成，请重试。"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (StreamFailure(ex))
        { if (session==s) End(s,ex is IOException ? ex.Message : "无法启动内置 Moonlight。"); }
    }

    private async Task RunManagedStream(Session s,string path,string endpoint,CancellationToken token,
        Func<System.Diagnostics.ProcessStartInfo,ManagedDesktopProcess> startProcess,Func<int,nint> findWindow)
    {
        var display=MoonlightStream.DisplayMode(s.Window);
        var preset=s.StreamPreset ?? RemoteStreamPreset.Recommend(null); // Shortcuts skip the preflight dialog.
        var resolutions=MoonlightStream.ManagedResolutions(display,s.StreamSource,preset);
        var quality=new MoonlightQualityPolicy(display.RefreshHz,clock,resolutions.Length-1,preset.MaxFps,preset.StartMaxFps);
        var recovery=s.Recovery=new StreamRecovery(clock);
        MoonlightViewer.ViewState? viewState=null;
        bool clipboardEnabled=true;
        bool gameMouse=false;
        s.AwaitingPin=false;
        TimeSpan? retry=null;
        while (session==s)
        {
            if (retry is { } delay)
            {
                string status=$"画面已断开，正在重连（{recovery.Attempts}/{StreamRecovery.Limit}）…";
                s.Viewer?.SetPending(status);
                await Task.Delay(delay,token);
                while (PeerSilence(s)>SilenceTime || s.DesktopPaused)
                {
                    s.Viewer?.SetPending(s.DesktopPaused ? "正在等待对方桌面恢复…" : "正在等待控制通道恢复…");
                    await Task.Delay(250,token);
                }
                if (session!=s || EndIfExpired(s)) return;
                s.Viewer?.SetPending(status);
            }
            if (s.Viewer is { WindowState:WindowState.Minimized } minimized)
            {
                FinishPreview(s);
                await WaitForRestoreAsync(minimized,token);
            }
            token.ThrowIfCancellationRequested();
            // A real failure while minimized may need a replacement decoder.
            // Release the old host gate before the replacement waits for its first frame.
            if (s.SupportsLivePause && s.MediaPaused)
            {
                s.MediaPaused=false;
                if (!Send(s,DesktopMessage.ViewerDisplay,[1])) return;
            }
            bool forwardSystemShortcuts=ForwardStreamSystemShortcuts;
            var command=MoonlightStream.ManagedCommand(path,endpoint,resolutions[quality.Resolution],quality.Current,
                quality.Bitrate(preset,resolutions),forwardSystemShortcuts,gameMouse);
            using var process=await Task.Run(()=>startProcess(command),token);
            token.ThrowIfCancellationRequested();
            process.BeginStartup();
            quality.Started();
            recovery.Started();
            s.StreamVideo=null;
            bool streamPoor=false;
            var moonlightExit=new MoonlightExit(clock);
            s.StreamProcess=process;
            process.Process.ErrorDataReceived+=(_,e)=>
            {
                if (e.Data is not { } line) return;
                var video=MoonlightViewer.VideoDescription(line);
                moonlightExit.Observe(line,video is not null);
                var poor=MoonlightQualityPolicy.PoorConnection(line);
                // V+ handles Ctrl+Alt+Shift+M itself. Follow its confirmed mode switch, not
                // Ctrl+Alt+Shift+Z (temporary release), without restarting a live stream.
                bool mouseToggled=line.EndsWith(" - SDL Info (0): Detected mouse mode toggle combo",StringComparison.Ordinal);
                bool captureToggled=line.EndsWith(" - SDL Info (0): Detected mouse capture toggle combo",StringComparison.Ordinal);
                if (video is null && poor is null && !mouseToggled && !captureToggled) return;
                _=main.Dispatcher.InvokeAsync(()=>
                {
                    if (session!=s || s.StreamProcess!=process) return;
                    if (captureToggled) s.StreamViewer?.PauseAutoMouse();
                    if (mouseToggled)
                    {
                        gameMouse=!gameMouse;
                        s.StreamViewer?.SetNativeMouseMode(gameMouse);
                        if (s.StreamViewer is not null) AdvertiseInput(s,!gameMouse);
                    }
                    if (poor is { } state)
                    {
                        quality.ConnectionChanged(state);
                        streamPoor=state;
                        s.StreamViewer?.SetStreamHealth(state);
                    }
                    if (video is not null)
                    {
                        s.StreamVideo=video;
                        s.StreamViewer?.SetVideo(video);
                    }
                });
            };
            process.Process.BeginErrorReadLine();
            var start=System.Diagnostics.Stopwatch.GetTimestamp();
            nint stream=0;
            var timeout=TimeSpan.FromSeconds(retry.HasValue ? 10 : 30);
            while (!process.Process.HasExited && System.Diagnostics.Stopwatch.GetElapsedTime(start)<timeout)
            {
                stream=findWindow(process.Process.Id);
                if (stream!=0) break;
                await Task.Delay(60,token);
            }
            process.EndStartup();
            if (stream==0)
            {
                if (process.Process.HasExited) await process.Process.WaitForExitAsync(token);
                if (moonlightExit.LocalQuit) { End(s); return; }
                if (viewState is null) throw new IOException(StreamStartError(s,
                    "Moonlight 未能打开串流画面。请检查被控端的显示器、网络和「远程访问 → 串流防火墙」。"));
                s.StreamProcess=null;
                retry=recovery.NextRetry();
                continue;
            }
            retry=null;
            if (s.Viewer is { Previewing:true } preview)
                viewState=preview.PreviewPlacement();
            FinishPreview(s);
            var viewer=new MoonlightViewer(stream,"远程桌面 · "+s.Peer.Name,s.Clipboard,enabled=>
            {
                clipboardEnabled=enabled;
                SetClipboard(s,enabled);
            }, focused=>WorkspaceOwner?.SetRemoteViewFocus(focused),()=>End(s),
                ()=>End(s,"本机显示器已关闭，远程桌面已结束。"),
                ()=>ForwardStreamSystemShortcuts,TrySetStreamSystemShortcuts,
                s.Viewer?.WindowState ?? WindowState.Normal,viewState,clipboardEnabled,
                s.Peer.Wire.SupportsRemoteAppWindows ? ()=>OpenAppPicker(s) : null,openTransfer:TransferAction(s),
                initialGameMouse:gameMouse,shortcut:s.Peer.Shortcut);
            if (session!=s) { viewer.Dismiss(); return; }
            s.StreamViewer=viewer;
            viewer.SetPointerLock(s.StreamPointerLocked);
            if (s.PreferNormalInput) ShowInputChoice(s,viewer);
            viewer.Closed+=(_,_)=> { if (session==s && (!s.MediaPaused || s.SupportsLivePause)) AdvertiseInput(s,false); };
            if (s.MediaPaused)
            {
                s.MediaPaused=false;
                if (!Send(s,DesktopMessage.ViewerDisplay,[1])) return;
            }
            if (!gameMouse && s.RestoreAdminInput is { } restore) restore(viewer);
            else if (!gameMouse) AdvertiseInput(s,true);
            viewer.SetDesktopState(s.DesktopPaused,s.StreamInputBlocked);
            viewer.SetStreamHealth(streamPoor);
            viewer.SetPerformance(BeginMetrics(s).LiveStream);
            if (s.StreamVideo is { } video) viewer.SetVideo(video);
            var request=s.Viewer;
            if (request is { IsActive:true,WindowState:not WindowState.Minimized }) viewer.ActivateStream();
            s.Window=s.Viewer=null;
            request?.Close();
            var exit=process.Process.WaitForExitAsync(token);
            viewState=viewer.CaptureView();
            if (s.SupportsLivePause)
            {
                // Follow the 60 ms native window tracker, not the one-second quality timer.
                viewer.MinimizedChanged+=minimized=>UpdateLiveVideo(s,viewer,quality,minimized);
                UpdateLiveVideo(s,viewer,quality,viewState.Value.Minimized);
            }
            using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
            string? restartFailure=null;
            while (await Task.WhenAny(exit,timer.WaitForNextTickAsync(token).AsTask())!=exit)
            {
                token.ThrowIfCancellationRequested();
                if (moonlightExit.LocalQuit || viewer.StreamClosed)
                {
                    // Allow native cleanup to finish without scheduling a new stream.
                    await Task.WhenAny(exit,Task.Delay(2500,token));
                    break;
                }
                viewState=viewer.CaptureView();
                if (s.SupportsLivePause) UpdateLiveVideo(s,viewer,quality,viewState.Value.Minimized);
                else if (viewState.Value.Minimized && s.SupportsStreamPause)
                {
                    if (!await PauseMediaAsync(s,viewer,token)) continue;
                    viewState=viewState.Value.Restored();
                    break;
                }
                if (recovery.Disconnected && !s.DesktopPaused && PeerSilence(s)<=SilenceTime)
                {
                    retry=recovery.NextRetry();
                    viewer.RequestStreamClose();
                    break;
                }
                if (s.MediaPaused) continue;
                quality.ObserveLink(s.Link?.Snapshot() ?? default,s.Metrics?.LiveStream is { Kbps:>0 } media ? media.Fps : null);
                bool shortcutsChanged=forwardSystemShortcuts!=ForwardStreamSystemShortcuts;
                bool mouseChanged=gameMouse!=viewer.GameMouse;
                if (exit.IsCompleted || PeerSilence(s)>SilenceTime) continue;
                if (!mouseChanged && !shortcutsChanged &&
                    (!viewer.CanChangeRate || !quality.TryChange(viewer.AllowUpshift,viewer.AllowDownshift))) continue;
                if (!viewer.RequestStreamClose()) break;
                restartFailure=mouseChanged ? "未能结束原串流，无法切换鼠标模式。" :
                    shortcutsChanged ? "未能结束原串流，快捷键设置将在下次连接时生效。" : "未能结束原串流，无法切换画质。";
                s.StreamViewer=null;
                viewer.Dismiss();
                var size=resolutions[quality.Resolution].Size;
                ShowStreamRequest(s,mouseChanged ? (viewer.GameMouse ? "正在切换至游戏鼠标…" : "正在切换至桌面鼠标…") :
                    shortcutsChanged ? "正在应用快捷键设置，重新连接画面…" :
                    size.IsEmpty ? $"正在切换至 {quality.Current} FPS…" :
                    $"正在切换至 {size.Width} × {size.Height} · {quality.Current} FPS…");
                break;
            }

            token.ThrowIfCancellationRequested();
            gameMouse=viewer.GameMouse;
            viewState=viewState.Value with { AutoMouse=viewer.AutoMouse };
            if ((!s.MediaPaused || s.SupportsLivePause) && restartFailure is null && !retry.HasValue)
            {
                // A caption close can outlive the window or return a nonzero code.
                // CampusLink-initiated closes already have a retry or restart above.
                if (moonlightExit.LocalQuit || (exit.IsCompleted ? process.Process.ExitCode==0 : !recovery.Disconnected))
                {
                    End(s);
                    return;
                }
                retry=recovery.NextRetry();
            }
            // Release input and restart only the media connection; keep the approved CampusLink session.
            if (retry.HasValue)
            {
                // The video is already down. Use sustained loss evidence to lighten
                // this retry, but never raise the rate or restart just to change it.
                quality.TryChange(allowUpshift:false,allowDownshift:true);
                s.StreamViewer=null;
                viewer.Dismiss();
                bool waitForRestore=s.MediaPaused || viewState.Value.Minimized;
                if (waitForRestore) viewState=viewState.Value.Restored();
                ShowStreamRequest(s,"画面已断开，正在恢复连接…",waitForRestore);
            }
            try { await exit.WaitAsync(TimeSpan.FromSeconds(s.MediaPaused || retry.HasValue ? 1 : 8),token); }
            catch (TimeoutException)
            {
                if (restartFailure is not null) throw new IOException(restartFailure);
                // Dispose closes only our job, including a hung Moonlight child.
            }
            s.StreamProcess=null;
        }
    }

    internal void SetTrustedStreamClipboard(string key,bool enabled)
    {
        if (Trusted?.FindStream(key) is { } grant)
            Trusted.TrustStream(grant with { Clipboard=enabled });
    }

    internal async Task RevokeStreamTrustAsync(StreamGrant grant)
    {
        // Never let a broken or busy Windows task prevent local revocation.
        var active=session;
        bool matching=active?.VerifiedKey==grant.Key && (active.Streaming || active.AppUsesStreamGrant);
        var stopped=matching && active!.InputHelper is { Automatic:true } worker ? worker.Finished.Task : Task.CompletedTask;
        if (matching) End(active!,"已结束共享。");
        Trusted?.RevokeStream(grant.Key);
        if (WorkspaceOwner?.LocalProfilePath!=Profile.DefaultRoot || !TrustedInputSetup.Allows(grant.Key)) return;
        await stopped.WaitAsync(TimeSpan.FromSeconds(6));
        await RevokeTrustedInputAsync(grant);
    }

    private static bool StreamFailure(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or Win32Exception or InvalidOperationException or HttpRequestException or
        System.Text.Json.JsonException or CryptographicException or OperationCanceledException;

}
