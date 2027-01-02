using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.UI;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CampusLink.App;

/// <summary>One locally authorized desktop session across both paired devices and mesh rooms.</summary>
internal sealed partial class RemoteDesktop : IDisposable
{
    internal sealed record FileTarget(Func<WorkspaceFiles> Workspace,Func<bool> Connected,Func<IReadOnlyList<Source>,Task> Send,Guid? Peer=null);

    internal sealed class Peer(DesktopTransport wire,string name,BrowserClipboard? clipboard,Action<bool>? wakeChanged,Func<string,Task>? offerFile,KnownDevice? automaticIdentity,Func<DesktopTransport,bool>? repair,FileTarget? files=null)
    {
        public readonly DesktopTransport Wire = wire;
        public readonly string Name = name;
        public readonly BrowserClipboard? Clipboard = clipboard?.SupportsDesktop == true ? clipboard : null;
        public readonly Action<bool>? WakeChanged = wakeChanged;
        public bool? WakeOffered;
        public readonly Func<string,Task>? OfferFile=offerFile;
        public readonly FileTarget? Files=files;
        public KnownDevice? AutomaticIdentity=automaticIdentity;
        internal string? ShortcutMailbox=automaticIdentity?.Mailbox;
        internal RemoteDeviceShortcut? Shortcut => RemoteDeviceShortcut.For(ShortcutMailbox,Name);
        public readonly Func<DesktopTransport,bool>? Repair=repair;
        public bool CanRepair => Wire.SupportsRequestReceipt && Repair is not null;
        public bool NeedsFreshChannel;
        public long LastRequest;
        public long NextLinkReply,LastLinkProbe;
    }

    internal enum Mode { Screen, Streaming, App }
    private enum Phase { Requesting, WaitingUnlock, Approval, AppPicking, AppOpening, Viewing, Hosting }
    private sealed class Session(Peer peer, Guid id, Phase phase, long started,Mode mode=Mode.Screen,Session? parent=null)
    {
        public readonly Peer Peer = peer;
        public readonly Guid Id = id;
        public readonly CancellationTokenSource Life = CancellationTokenSource.CreateLinkedTokenSource(peer.Wire.Closed);
        public readonly long Started = started;
        public readonly Mode SessionMode=mode;
        public bool Streaming => SessionMode==Mode.Streaming;
        public bool App => SessionMode==Mode.App;
        public readonly Session? Parent=parent;
        public bool AppGroup => App && Parent is null && Peer.Wire.SupportsRemoteAppWindows;
        public ManagedDesktopHost? StreamHost;
        public ManagedDesktopProcess? StreamProcess;
        public Task<string>? PreparedClient;
        public volatile StreamPreview? PreviewHost;
        public volatile bool PreviewAllowed;
        public int PreviewSequence;
        public StreamRecovery? Recovery;
        public StreamProfiles FirewallIssue;
        public MoonlightViewer? StreamViewer;
        public bool ViewerMinimized=>StreamViewer is { StreamClosed:false, Minimized:true } ||
            Viewer is { WindowState:WindowState.Minimized };
        public bool SupportsLivePause;
        public volatile bool MediaPaused;
        public StreamVideoGate? HostVideoGate;
        public Task<bool>? StreamPairConfirmation;
        public string? StreamVideo;
        public StreamSourceSize? StreamSource;
        public RemoteStreamPreset? StreamPreset;
        public volatile bool AwaitingPin;
        public bool LaunchingStream, StreamPeerApproved;
        public long LastHeard = started;
        public volatile Phase Phase = phase;
        public bool AppInitiator, AppAutoRead, AppUsesStreamGrant;
        public nint AppForeground;
        public RemoteAppWindows.Target[]? AppTargets;
        public RemoteAppWindows.Entry? AppChoice;
        public QuickAccessItem? AppShortcut, PinnedApp;
        public RemoteAppPicker? AppPicker;
        public RemoteAppTaskbar? AppTaskbar;
        public bool AppRestoring;
        public Guid AppCatalogId;
        public List<RemoteAppWindows.Entry>? AppEntries;
        public long AppPickerStarted;
        public Rect AppWorkArea;
        public System.Drawing.Rectangle? SharedArea;
        public RemoteAppWindows.Target? AppTarget;
        public volatile Session? ActiveApp;
        public Window? Window;
        public DesktopViewer? Viewer;
        public WidgetWindow? TransferWidget;
        public DesktopInputTarget? Input;
        public DesktopStream? Stream;
        public readonly DesktopFrameReader Frames = new();
        public readonly DesktopVideoDecoder Video = new();
        public readonly DesktopVideoBounds VideoBounds = new();
        public bool RequestSent, RequestReceived, Retried, TargetLocked;
        public long RequestSentAt;
        public int UndrawnVideo;
        public DesktopRegion LastVideoRegion;
        public DesktopPixels LastVideoFormat;
        public DesktopVideoFormats VideoRejected;
        public HwndSource? Source;
        public bool Hotkey, Control;
        public volatile bool DesktopPaused;
        public bool StreamInputBlocked;
        public bool? StreamPointerLocked;
        public volatile bool AdminInputAvailable;
        public readonly AdminPromptGate AdminPrompt=new();
        public readonly TrustedInputRecovery InputRecovery=new();
        public bool AutoInputStopped, SignedInputAvailable, PreferNormalInput, InputVideoInactive, RestartTrustedInput;
        public System.Security.Cryptography.ECDsa? InputSigner;
        public volatile Action<DesktopInput?>? SignInput;
        public readonly object InputSendLock=new();
        public Guid ViewerGrant;
        public bool RetryTrustedInput;
        public HungTaskOffer? HungTask;
        public volatile StreamInputHelper? InputHelper;
        public Action? RefreshInputMenu;
        public string? VerifiedKey, AutomaticMailbox;
        public long LastWorkspaceRequest;
        public volatile DesktopLinkMonitor? Link;
        public DesktopSessionMetrics? Metrics;
        public bool PeerReportsQueue, PeerSupportsClipboardPause;
        public bool Workspace, Clipboard, FeaturesReceived;
    }

    private readonly Window main;
    private readonly TimeProvider clock;
    private MainWindow? WorkspaceOwner => main as MainWindow;
    private readonly Action<string> notify;
    private readonly DeviceRequestAlerts requests;
    private readonly Func<KnownDevice,bool>? allowAutomatic;
    private readonly Func<KnownDevice,bool>? allowTrustedApps;
    private readonly RelayState? preferences;
    internal bool ForwardStreamSystemShortcuts => preferences?.Options.ForwardStreamSystemShortcuts ?? true;
    internal bool TrySetStreamSystemShortcuts(bool enabled) => preferences?.TrySetStreamSystemShortcuts(enabled)==true;
    internal DesktopTrustedDevices? Trusted { get; }
    internal event Action<Peer,bool>? ClipboardSessionChanged;
    private volatile Session? session;
    private readonly ConcurrentDictionary<Guid,Session> appWindows=new();
    private sealed record PendingRepair(Peer Peer,long At,Mode Mode,RemoteStreamPreset? Preset,QuickAccessItem? AppShortcut,bool AdminMode);
    private PendingRepair? pendingRepair;
    internal DesktopViewer? Viewer => session?.Viewer ?? appWindows.Values.FirstOrDefault(s=>s.Viewer is not null)?.Viewer;
    internal bool SessionActive => session is not null;

    internal bool RestoreMinimizedDesktop(Peer peer)
    {
        return session is { App:false, ViewerMinimized:true } current && current.Peer==peer &&
            !EndIfExpired(current) && ActivateDesktop(current);
    }

    internal bool ActivateSavedDesktop(string mailbox)
    {
        if (session is not { App:false } current || current.Peer.ShortcutMailbox!=mailbox || EndIfExpired(current)) return false;
        return ActivateDesktop(current);
    }
    internal bool ActivateSavedApp(QuickAccessItem entry)
    {
        if (session is not { Phase:Phase.Viewing } root || root.Peer.ShortcutMailbox!=entry.Mailbox || EndIfExpired(root)) return false;
        var windows=appWindows.Values.Append(root).Where(app=>app.Viewer is not null && app.AppChoice is not null).ToArray();
        var selected=entry.FindApp(windows.Select(app=>app.AppChoice!),restore:true);
        if (selected is null) return false;
        DesktopActivation.Show(windows.First(app=>ReferenceEquals(app.AppChoice,selected)).Viewer!);
        return true;
    }

    internal void RequestSavedApp(Peer peer,QuickAccessItem app) => Request(peer,Mode.App,retried:false,null,app);

    private bool IsCurrent(Session s) => s.Parent is null ? session==s :
        session==s.Parent && appWindows.TryGetValue(s.Id,out var current) && current==s;
    private bool disposed;
    private static readonly TimeSpan ConsentTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DeliveryTime = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RepairTime = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan SilenceTime = TimeSpan.FromSeconds(6);
    // Moonlight's video and input can still be live while the ordered desktop lane catches up.
    // This grace is for silence only; a closed lane or an explicit End always wins.
    private static readonly TimeSpan StreamSilenceTime = TimeSpan.FromSeconds(20);
    private const int StopHotkey = 0x3a19;

    internal RemoteDesktop(Window main,Action<string> notify,DesktopTrustedDevices? trusted=null,Func<KnownDevice,bool>? allowAutomatic=null,TimeProvider? clock=null,
        Func<KnownDevice,bool>? allowTrustedApps=null,RelayState? preferences=null)
    {
        this.main = main;
        this.clock = clock ?? TimeProvider.System;
        this.notify = notify;
        requests = (main as MainWindow)?.Requests ?? new(main);
        Trusted=trusted;
        this.allowAutomatic=allowAutomatic;
        this.allowTrustedApps=allowTrustedApps;
        this.preferences=preferences;
        SystemEvents.SessionSwitch += SessionSwitch;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
    }

    internal Peer? Track(DesktopTransport? wire,string name,BrowserClipboard? clipboard=null,KnownDevice? automaticIdentity=null,Action<bool>? wakeChanged=null,Func<string,Task>? offerFile=null,Func<DesktopTransport,bool>? repair=null,FileTarget? files=null)
    {
        if (wire is null) return null;
        var peer = new Peer(wire,name,clipboard,wakeChanged,offerFile,automaticIdentity,repair,files);
        _ = Task.Run(() => ReadAsync(peer));
        return peer;
    }

    internal void Request(Peer peer,bool streaming=false) => Request(peer,streaming ? Mode.Streaming : Mode.Screen);
    internal void Request(Peer peer,Mode mode,RemoteStreamPreset? preset=null,DesktopLinkQuality? preflight=null,bool adminMode=true) =>
        Request(peer,mode,retried:false,preset,preflight:preflight,adminMode:adminMode);

    internal void ResumeAfterRepair(Peer? previous,Peer? repaired)
    {
        if (pendingRepair is not { } pending || pending.Peer!=previous) return;
        pendingRepair=null;
        if (!disposed && repaired is not null && session is null && clock.GetElapsedTime(pending.At)<RepairTime)
            Request(repaired,pending.Mode,retried:true,pending.Preset,pending.AppShortcut,adminMode:pending.AdminMode);
    }

    private void Request(Peer peer,Mode mode,bool retried,RemoteStreamPreset? preset,QuickAccessItem? appShortcut=null,
        DesktopLinkQuality? preflight=null,bool adminMode=true)
    {
        bool app=mode==Mode.App, streaming=mode==Mode.Streaming;
        if (app && !peer.Wire.SupportsRemoteApp) { notify("对方的 Windows 版 CampusLink 不支持远程应用。"); return; }
        if (session is { } current && !EndIfExpired(current))
        {
            if (!app && current.Peer==peer && current.SessionMode==mode && current.ViewerMinimized && ActivateDesktop(current)) return;
            if (app && current.Peer==peer && current.Peer.Wire.SupportsRemoteAppWindows &&
                (!current.App || current.AppGroup && current.Peer.Wire.SupportsRemoteAppTaskbar) && current.Phase==Phase.Viewing)
            {
                OpenAppPicker(current,appShortcut);
                return;
            }
            if (current.StreamViewer is { } stream) stream.ActivateStream();
            else if (current.AppGroup && Viewer is { } appViewer)
            { if (appViewer.WindowState==WindowState.Minimized) appViewer.WindowState=WindowState.Normal; appViewer.Activate(); }
            else if (current.Window is { } window) { if (window.WindowState == WindowState.Minimized) window.WindowState=WindowState.Normal; window.Activate(); }
            notify("请先结束当前的远程桌面会话。");
            return;
        }
        if (pendingRepair is { } pending && pending.Peer==peer && clock.GetElapsedTime(pending.At)<RepairTime) return;
        pendingRepair=null;
        if (streaming && StreamingBlocker(peer) is { } blocker)
        { notify(blocker); return; }
        if (peer.Wire.Closed.IsCancellationRequested || peer.NeedsFreshChannel)
        {
            if (retried || !TryRepair(peer,mode,preset,appShortcut,adminMode)) notify("远程桌面通道未恢复。请重新连接设备后再试，无需重新配对。");
            return;
        }
        // Two unanswered probes on this very lane: don't queue a request behind
        // them and wait another delivery timeout. Only repair on an explicit
        // connect, and still try the open lane if replacement is unavailable.
        if (preflight is { LatencyMs:null,TimeoutCount:>=2 } && TryRepair(peer,mode,preset,appShortcut,adminMode)) return;
        if (!app) peer.WakeOffered=null;
        var s=session=new(peer,Guid.NewGuid(),Phase.Requesting,clock.GetTimestamp(),mode)
        { Retried=retried,AppInitiator=app,StreamPreset=streaming ? preset : null,PreferNormalInput=streaming && !adminMode };
        if (streaming)
        {
            // Let the host start while WPF builds the first viewer. Replies
            // re-enter through this dispatcher, after the window is assigned.
            _=BeginRequest(s);
            if (session!=s) return;
            ShowStreamRequest(s);
            if (session!=s) return;
            if (s.RequestSent && !s.Peer.Wire.SupportsRequestReceipt) s.Viewer?.WaitingForPeer(received:false);
            _=Watch(s);
            return;
        }
        if (app)
        {
            OpenAppPicker(s,appShortcut);
            _=Watch(s);
            _=BeginRequest(s);
            return;
        }
        var viewer=new DesktopViewer(peer.Name,input=>SendInput(s,input),text=>SendText(s,text),()=>End(s),
            page=>_=SendWorkspaceRequest(s,DesktopMessage.WorkspaceList,page.Encode()),
            path=>_=SendWorkspaceRequest(s,DesktopMessage.WorkspaceGet,WorkspacePathEncoding.GetBytes(path)),
            enabled=>SetClipboard(s,enabled),
            openApps:peer.Wire.SupportsRemoteAppWindows ? ()=>OpenAppPicker(s) : null,shortcut:peer.Shortcut,openTransfer:TransferAction(s));
        s.Window=s.Viewer=viewer;
        viewer.DisplayPowerChanged+=_=>UpdateViewerDisplay(s);
        viewer.StateChanged+=(_,_)=>UpdateViewerDisplay(s);
        viewer.Activated+=(_,_)=>WorkspaceOwner?.SetRemoteViewFocus(true);
        viewer.Deactivated+=(_,_)=>WorkspaceOwner?.SetRemoteViewFocus(false);
        viewer.Closed+=(_,_)=>WorkspaceOwner?.SetRemoteViewFocus(false);
        ConfirmViewerClose(s,viewer);
        // Leave the workbench's taskbar button available while the viewer has focus.
        viewer.Show();
        _=Watch(s);
        _=BeginRequest(s);
    }

    private async Task BeginRequest(Session s)
    {
        try
        {
            await s.Peer.Wire.WaitReadyAsync(s.Life.Token);
            if (session!=s) return;
            byte[]? proof=null;
            try { proof=Trusted?.Proof(s.Peer.Wire,s.Id,s.Streaming,s.App); }
            catch (Exception ex) when (ex is IOException or System.Security.Cryptography.CryptographicException)
            { notify("无法验证本机的远程设备身份，可能需要对方重新同意。"); }
            s.RequestSent=true;
            s.RequestSentAt=clock.GetTimestamp();
            if (s.Streaming && proof is null)
            { End(s,"无法验证本机的设备身份，未发起远程桌面。",send:false); return; }
            if (!TrySend(s.Peer,s.Id,s.Streaming ? DesktopMessage.StreamRequest : s.App ? DesktopMessage.AppRequest : DesktopMessage.Request,proof ?? []))
                RequestFailed(s,"请求无法发送。");
            else if (s.Streaming && WorkspaceOwner is { } workspace)
            {
                // Local extraction only. Neither pairing nor launching is allowed before StreamReady.
                s.PreparedClient=PrepareClient(workspace,s.Life.Token);
            }
            if (session==s && !s.Peer.Wire.SupportsRequestReceipt)
            {
                s.Viewer?.WaitingForPeer(received:false);
                s.AppPicker?.SetStatus("请求已发送，等待对方同意…");
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException)
        { if (session==s) RequestFailed(s,"未能打开远程桌面通道。"); }
    }

    private async Task Watch(Session s)
    {
        var ct=s.Life.Token;
        if (s.Streaming) _=WatchInputPipe(s,ct);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!IsCurrent(s) || EndIfExpired(s)) return;
                if (s.Viewer is { PreviewStale:true }) FinishPreview(s);
                if (s.Phase==Phase.WaitingUnlock)
                {
                    ResumeUnlockedRequest(s);
                    continue;
                }
                if (s.AppPicker is not null && s.Phase==Phase.Viewing && clock.GetElapsedTime(s.AppPickerStarted)>TimeSpan.FromMinutes(1))
                { CloseAppPicker(s); notify("选择远程应用已超时。"); }
                if (s.AppTaskbar is { } bar && s.AppEntries is not null && clock.GetElapsedTime(s.AppPickerStarted)>TimeSpan.FromSeconds(12))
                {
                    s.AppEntries=null;
                    bar.SetItems([],"读取应用超时，请刷新。");
                }
                if (s.Streaming && s.StreamHost is { Running:false })
                { End(s,"串流主机已退出，远程桌面已结束。"); return; }
                if (s.Phase is not (Phase.Viewing or Phase.Hosting)) continue;
                if (s.Parent is null && s.Phase==Phase.Hosting && s.Streaming)
                    UpdateStreamDesktopState(s);
                int queued=s.Peer.Wire.BufferedBytes;
                const int pauseAt=384*1024;
                if (queued<pauseAt && !Send(s,DesktopMessage.Pulse)) return;
                if (s.Link is { } link) UpdateLink(s,link,queued,queued<pauseAt);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void UpdateLink(Session s,DesktopLinkMonitor link,int queued,bool canProbe)
    {
        link.Tick(queued);
        if (canProbe)
        {
            Span<byte> body=stackalloc byte[sizeof(long)+1];
            int size=link.StartProbe(body,s.PeerReportsQueue);
            if (size>0 && !TrySend(s.Peer,s.Id,DesktopMessage.Probe,body[..size])) link.CancelProbe();
        }
        var quality=link.Snapshot();
        s.Metrics?.Sample(quality);
        ShowLink(s,quality);
    }

    private TimeSpan PeerSilence(Session s) => clock.GetElapsedTime(Interlocked.Read(ref s.LastHeard));

    private void ShowLink(Session s,DesktopLinkQuality quality)
    {
        if (s.Streaming) s.StreamViewer?.UpdateMonitor(quality,s.Metrics?.LiveStream,PeerSilence(s)>SilenceTime);
        else s.Viewer?.UpdateLink(quality);
    }

    // A retry or incoming request can run before the watchdog's next dispatcher tick.
    private bool EndIfExpired(Session s)
    {
        if (s.Peer.Wire.Closed.IsCancellationRequested)
        {
            if (s.Phase==Phase.Requesting) RequestFailed(s,"远程桌面通道已断开。");
            else End(s,"远程桌面通道已断开，已结束共享。",send:false);
        }
        else if (s.Phase==Phase.WaitingUnlock || s.TargetLocked)
        {
            if (clock.GetElapsedTime(s.LastHeard)<TimeSpan.FromMinutes(1)) return false;
            End(s,s.TargetLocked ? "等待解锁已超时。目标电脑解锁后，可直接再次连接。" : null);
        }
        else if (s.Phase==Phase.Requesting && s.RequestSent && s.Peer.Wire.SupportsRequestReceipt && !s.RequestReceived)
        {
            if (clock.GetElapsedTime(s.RequestSentAt)<DeliveryTime) return false;
            RequestFailed(s,"未收到对方的远程请求回执。");
        }
        else if (s.Phase is Phase.Approval or Phase.Requesting)
        {
            if (clock.GetElapsedTime(s.RequestReceived ? s.LastHeard : s.Started)<ConsentTime) return false;
            End(s,s.App ? "远程应用请求已超时。" : "远程桌面请求已超时。");
        }
        else if (s.Phase is Phase.AppPicking or Phase.AppOpening)
        {
            if (clock.GetElapsedTime(s.LastHeard).TotalSeconds < (s.Phase==Phase.AppPicking ? 60 : 12)) return false;
            End(s,s.Phase==Phase.AppPicking ? "选择应用超时，请重新发起请求。" : "打开远程应用超时，请重试。");
        }
        else
        {
            var limit=s.Streaming && !s.AwaitingPin ? StreamSilenceTime : SilenceTime;
            if (PeerSilence(s)<=limit) return false;
            // Do not send the next request behind the old stream's queued pixels.
            if (s.Parent is null) s.Peer.NeedsFreshChannel=s.Peer.CanRepair;
            End(s,$"远程桌面连接超时（超过 {limit.TotalSeconds:0} 秒未收到对方响应），已结束。");
        }
        return true;
    }

    private void RequestFailed(Session s,string reason)
    {
        End(s);
        if (!s.Retried && TryRepair(s.Peer,s.SessionMode,s.StreamPreset,s.AppShortcut,!s.PreferNormalInput)) return;
        notify(reason+"请重新连接设备后再试。");
    }

    private bool TryRepair(Peer peer,Mode mode,RemoteStreamPreset? preset,QuickAccessItem? appShortcut,bool adminMode)
    {
        if (!peer.CanRepair) return false;
        var pending=new PendingRepair(peer,clock.GetTimestamp(),mode,preset,appShortcut,adminMode);
        pendingRepair=pending;
        if (peer.Repair!(peer.Wire))
        {
            notify("正在重建远程桌面通道，恢复后会重试…");
            _=WatchRepair(pending);
            return true;
        }
        pendingRepair=null;
        return false;
    }

    private async Task WatchRepair(PendingRepair pending)
    {
        await Task.Delay(RepairTime);
        if (disposed || pendingRepair!=pending) return;
        pendingRepair=null;
        notify("未能恢复远程桌面通道。请重新连接设备后再试，无需重新配对。");
    }

    private async Task ReadAsync(Peer peer)
    {
        try
        {
            await foreach (var packet in peer.Wire.ReadAsync(peer.Wire.Closed).ConfigureAwait(false))
            {
                if (!DesktopProtocol.TryRead(packet,out var kind,out var id)) continue;
                var body=packet.AsMemory(DesktopProtocol.HeaderSize);
                if (kind is DesktopMessage.LinkCheck or DesktopMessage.LinkCheckReply)
                {
                    HandleLinkCheck(peer,id,kind,body.Span);
                    continue;
                }
                var s=session;
                if (kind is DesktopMessage.Request or DesktopMessage.StreamRequest or DesktopMessage.AppRequest)
                {
                    bool streaming=kind==DesktopMessage.StreamRequest;
                    bool app=kind==DesktopMessage.AppRequest;
                    if ((!app || peer.Wire.SupportsRemoteApp) &&
                        ((!streaming && body.IsEmpty) || (body.Length==155 && (!app || peer.Wire.SupportsRemoteAppTrust))))
                    {
                        string? key=body.IsEmpty ? null : peer.Wire.VerifyTrustProof(id,body.Span,streaming,app);
                        await main.Dispatcher.InvokeAsync(()=>
                        {
                            try
                            {
                                if (!app && key is not null && WaitForUnlock(peer,id,key,streaming)) return;
                                if (streaming && key is not null) OfferStream(peer,id,key);
                                else if (!streaming && (body.IsEmpty || key is not null)) Offer(peer,id,key,app);
                                else if (peer.Wire.SupportsRequestReceipt) TrySend(peer,id,DesktopMessage.Decline,[1]);
                                else TrySend(peer,id,DesktopMessage.Decline);
                            }
                            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or ExternalException)
                            {
                                if (session is { } failed && failed.Peer==peer && failed.Id==id)
                                    End(failed,"无法处理这次远程请求。",decline:true);
                                else TrySend(peer,id,DesktopMessage.Decline);
                            }
                        });
                    }
                    continue;
                }
                if (s?.Id!=id && !appWindows.TryGetValue(id,out s)) continue;
                if (s is null || s.Peer!=peer) continue;
                try
                {
                    if (kind==DesktopMessage.Pulse)
                    {
                        if (body.IsEmpty && s.Phase is Phase.Hosting or Phase.Viewing)
                            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
                    }
                    else if (kind is DesktopMessage.Probe or DesktopMessage.ProbeReply)
                        ProbeSignal(s,kind,body.Span);
                    else if (kind==DesktopMessage.RequestReceived && !s.App && s.Peer.Wire.SupportsLockWait)
                        await main.Dispatcher.InvokeAsync(()=>RequestReceipt(s,body),DispatcherPriority.Input);
                    else if (s.TargetLocked && kind is not (DesktopMessage.End or DesktopMessage.Decline)) continue;
                    else if (s.Streaming && kind==DesktopMessage.StreamPreview && !body.IsEmpty)
                    {
                        if (s.PreviewAllowed && StreamPreview.Read(body.Span) is { } frame &&
                            frame.Sequence==s.PreviewSequence+1)
                        {
                            s.PreviewSequence=frame.Sequence;
                            await Display(s,frame).ConfigureAwait(false);
                        }
                    }
                    // Keep grants, pause/resume, preview handoff and revocation
                    // ordered on WPF. Data can go straight to the worker queue.
                    else if (s.Streaming && kind==DesktopMessage.StreamAdminInput && s.Phase==Phase.Hosting &&
                        s.PreviewHost is null && body.Length is OneTimeInputSize or TrustedInputProtocol.PacketSize)
                        ForwardAdminInput(s,body.Span);
                    else if (s.Streaming)
                        await main.Dispatcher.InvokeAsync(()=>StreamSignal(s,kind,body),DispatcherPriority.Input);
                    else if (kind==DesktopMessage.Presented && body.Length==4 && s.Phase==Phase.Hosting)
                    {
                        s.Stream?.Presented(BinaryPrimitives.ReadInt32LittleEndian(body.Span));
                        Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
                    }
                    else if (kind==DesktopMessage.VideoFallback && s.Phase==Phase.Hosting && body.Length==1 &&
                        body.Span[0] is (byte)DesktopVideoFormats.H264 or (byte)DesktopVideoFormats.Av1 or (byte)DesktopVideoFormats.Hevc)
                        s.Stream?.RefuseVideo((DesktopVideoFormats)body.Span[0]);
                    else if (kind is DesktopMessage.Frame or DesktopMessage.Pixels)
                    {
                        if (s.Phase!=Phase.Viewing) continue; // no display is decoded before local consent exchange
                        DesktopFrame? frame=null;
                        if (kind==DesktopMessage.Frame) s.Frames.Start(body.Span);
                        else frame=s.Frames.Read(body.Span);
                        // A valid fragment is progress even if congestion delays the rest of the frame.
                        Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
                        if (frame is not null) await Display(s,frame).ConfigureAwait(false);
                    }
                    else if (kind==DesktopMessage.Cursor && body.Length==5 && body.Span[0]<=1 && s.Phase==Phase.Viewing)
                    {
                        bool shown=body.Span[0]==1;
                        ushort x=BinaryPrimitives.ReadUInt16LittleEndian(body.Span[1..]), y=BinaryPrimitives.ReadUInt16LittleEndian(body.Span[3..]);
                        await main.Dispatcher.InvokeAsync(()=> { if (session==s) s.Viewer?.MoveRemotePointer(shown,x,y); },DispatcherPriority.Background);
                    }
                    else if (kind==DesktopMessage.Input)
                    {
                        if (s.Phase!=Phase.Hosting || !s.Control || !DesktopInput.TryRead(body.Span,out var input)) continue;
                        await main.Dispatcher.InvokeAsync(() => ApplyInput(s,input),DispatcherPriority.Input);
                    }
                    else if (kind==DesktopMessage.InputText)
                    {
                        if (s.Phase!=Phase.Hosting || !s.Control || DesktopText.Read(body.Span) is not { } text) continue;
                        await main.Dispatcher.InvokeAsync(() =>
                        {
                            if (!s.App && CanApplyInput(s)) s.Input?.TypeText(text);
                        },DispatcherPriority.Input);
                    }
                    else await main.Dispatcher.InvokeAsync(()=>Signal(s,kind,body),DispatcherPriority.Input);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException or InvalidOperationException or ExternalException)
                {
                    await main.Dispatcher.InvokeAsync(()=>End(s,"远程桌面数据异常，已结束。"));
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!main.Dispatcher.HasShutdownStarted)
                await main.Dispatcher.InvokeAsync(() =>
                {
                    if (session is { } s && s.Peer==peer)
                    {
                        if (s.Phase==Phase.Requesting) RequestFailed(s,"远程桌面通道已断开。");
                        else End(s,"远程桌面通道已断开，已结束共享。",send:false);
                    }
                });
        }
    }

    private async Task Display(Session s, DesktopFrame frame)
    {
        if (!s.Streaming) (s.Metrics ?? (s.Parent?.AppGroup==true ? s.Parent.Metrics : null))?.NativeFrame(frame,sent:false);
        if (frame.Format==DesktopPixels.Scroll)
        {
            if (!s.Peer.Wire.LocalScroll) throw new IOException("对方发送了未经协商的滚动区域。");
            var update=DesktopScroll.Decode(frame);
            await Present(s,frame.Sequence,view=>view.ShowScroll(update)).ConfigureAwait(false);
            return;
        }
        var region=frame.Region;
        int length=region.RegionWidth*region.RegionHeight*4;
        var pixels=ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var video=DesktopVideoEncoder.Flag(frame.Format);
            if (video!=DesktopVideoFormats.None)
            {
                if (s.App || (s.Peer.Wire.LocalVideo&video)==0) throw new IOException("对方发送了未经协商的视频格式。");
                s.VideoBounds.Check(frame);
                if (s.LastVideoFormat!=frame.Format || s.LastVideoRegion!=region)
                {
                    s.UndrawnVideo=0;
                    s.LastVideoFormat=frame.Format;
                    s.LastVideoRegion=region;
                }
                bool decoded=false,failed=false;
                if ((s.VideoRejected&video)==0)
                    try { decoded=s.Video.Decode(frame,pixels.AsSpan(0,length)); }
                    catch (Exception ex) when (DesktopVideoCodec.Unavailable(ex)) { failed=true; }
                if (!decoded)
                {
                    if ((s.VideoRejected&video)==0 && (failed || ++s.UndrawnVideo>=3))
                    {
                        s.VideoRejected|=video;
                        DesktopProtocol.Send(s.Peer.Wire,DesktopMessage.VideoFallback,s.Id,[(byte)video]);
                    }
                    DesktopPresentation.Acknowledge(s.Peer.Wire,s.Id,frame.Sequence);
                    return;
                }
                s.UndrawnVideo=0;
            }
            else if (frame.Format==DesktopPixels.LosslessBgr32) frame.DecodeLossless(pixels.AsSpan(0,length));
            else
            {
                using var source=new MemoryStream(frame.Image,writable:false);
                var decoded=BitmapDecoder.Create(source,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
                if (decoded.PixelWidth!=region.RegionWidth || decoded.PixelHeight!=region.RegionHeight) throw new IOException("画面尺寸不匹配。");
                BitmapSource bgr=decoded.Format==PixelFormats.Bgr32 ? decoded : new FormatConvertedBitmap(decoded,PixelFormats.Bgr32,null,0);
                bgr.CopyPixels(pixels,region.RegionWidth*4,0);
            }
            await Present(s,frame.Sequence,view=>view.ShowFrame(region,pixels,frame.Format)).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(pixels); }
    }

    private async Task Present(Session s,int sequence,Action<DesktopViewer> paint)
    {
        // A startup picture must not extend the consent or startup deadline.
        if (!s.Streaming) Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
        bool drawn=await main.Dispatcher.InvokeAsync(() =>
        {
            if (!IsCurrent(s) || s.Peer.Wire.Closed.IsCancellationRequested || s.Viewer is null) return false;
            if (s.Streaming)
            {
                if (!s.PreviewAllowed || s.DesktopPaused || s.AwaitingPin) return false;
                s.Viewer.BeginPreview(ForwardStreamSystemShortcuts);
                paint(s.Viewer);
                return true;
            }
            paint(s.Viewer);
            (s.Metrics ?? (s.Parent?.AppGroup==true ? s.Parent.Metrics : null))?.Presented();
            return true;
        },DispatcherPriority.Input);
        if (drawn) DesktopPresentation.Acknowledge(s.Peer.Wire,s.Id,sequence);
    }

    private void ApplyInput(Session s,DesktopInput input)
    {
        if (!IsCurrent(s) || input.Kind==DesktopInputKind.ReleaseAll) { s.Input?.Release(); return; }
        if (!CanApplyInput(s)) return;
        if (s.Parent is { } parent)
        {
            if (parent.ActiveApp==s && s.Stream?.AppSurface is { } surface && surface.Target.OnScreen(s.SharedArea))
                s.Input?.Apply(input,surface.Target,surface.Size);
            else s.Input?.Release();
        }
        else
        {
            if (input.Kind is DesktopInputKind.KeyDown or DesktopInputKind.MouseDown)
            {
                s.ActiveApp?.Input?.Release();
                s.ActiveApp=null;
            }
            s.Input?.Apply(input);
        }
    }

    private bool CanApplyInput(Session s)
    {
        if (!IsCurrent(s) || s.Phase!=Phase.Hosting || !s.Control || s.Peer.Wire.Closed.IsCancellationRequested) return false;
        if (DesktopInputTarget.IsInteractiveDesktop()) return s.Stream?.ViewerAwake==true;
        s.Input?.Release();
        if (s.Peer.Wire.SupportsRemoteAppWindows) return false;
        End(s,"Windows 已锁定或切换到安全桌面，共享已停止。");
        return false;
    }

    private void Signal(Session s, DesktopMessage kind, ReadOnlyMemory<byte> body)
    {
        if (!IsCurrent(s)) return;
        if (kind==DesktopMessage.RequestReceived && s.Phase==Phase.Requesting && !s.RequestReceived &&
            s.Peer.Wire.SupportsRequestReceipt && body.IsEmpty)
        {
            s.RequestReceived=true;
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            s.Viewer?.WaitingForPeer(received:true);
            s.AppPicker?.SetStatus("对方已收到，正在等候应用列表…");
        }
        else if (kind==DesktopMessage.Accept && !s.App && s.Phase==Phase.Requesting && body.Length==1 && body.Span[0]<=1)
        {
            s.Control=body.Span[0]==1;
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            s.Phase=Phase.Viewing;
            BeginMetrics(s);
            s.Clipboard=s.Peer.Clipboard is not null;
            if (s.Clipboard) SetClipboardSession(s,true);
            s.Viewer?.Accepted(s.Control,s.Peer.Wire.SupportsTextInput);
            UpdateViewerDisplay(s);
        }
        else if (kind==DesktopMessage.ViewerDisplay && s.Phase==Phase.Hosting && body.Length==1 && body.Span[0]<=1)
        {
            bool awake=body.Span[0]==1;
            s.Stream?.SetViewerAwake(awake);
            if (!awake) s.Input?.Release();
        }
        else if (kind==DesktopMessage.DesktopPaused && s.Peer.Wire.SupportsRemoteAppWindows && !s.App &&
            s.Phase==Phase.Viewing && body.Length==1 && body.Span[0]<=1)
            s.Viewer?.DesktopPaused(body.Span[0]==1);
        else if (AppSignal(s,kind,body) || !s.App && FeatureSignal(s,kind,body)) return;
        else if (kind==DesktopMessage.Decline && s.Phase==Phase.Requesting)
        {
            if (body.IsEmpty)
                End(s,"对方未同意或暂时无法共享。请确认对方已登录、未锁屏，稍后再试。",send:false);
            else if (s.Peer.Wire.SupportsRequestReceipt && body.Length==1 && body.Span[0]==1)
                End(s,"接收端未能验证远程信任凭据。请重新连接设备后再试。",send:false);
        }
        else if (kind==DesktopMessage.End && body.IsEmpty) End(s,s.App ? "对方已结束远程应用共享。" : "对方已结束远程桌面。",send:false);
    }

    // Keep control messages ordered, but don't put either half of the timed
    // exchange behind a dispatcher round trip. Only the HUD belongs on WPF.
    private void ProbeSignal(Session s,DesktopMessage kind,ReadOnlySpan<byte> body)
    {
        if (!IsCurrent(s)) return;
        if (kind==DesktopMessage.Probe && (s.Phase==Phase.Hosting || s.Phase==Phase.Viewing && s.Link is not null))
        {
            Span<byte> reply=stackalloc byte[sizeof(long)+sizeof(int)];
            int size=DesktopLinkMonitor.WriteReply(body,s.Peer.Wire.BufferedBytes,reply);
            if (size==0) return;
            if (s.Streaming) Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            TrySend(s.Peer,s.Id,DesktopMessage.ProbeReply,reply[..size]);
        }
        else if (kind==DesktopMessage.ProbeReply && s.Link is { } link && link.ReceiveReply(body))
        {
            if (s.Streaming) Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            _=main.Dispatcher.InvokeAsync(()=>
            {
                if (IsCurrent(s)) ShowLink(s,link.Snapshot());
            },DispatcherPriority.Input);
        }
    }

    private void Offer(Peer peer,Guid id,string? key,bool app)
    {
        if (disposed || peer.Wire.Closed.IsCancellationRequested) return;
        if (session is { Peer: var existing,Id: var activeId } && existing==peer && activeId==id) return;
        if ((session is { } current && !EndIfExpired(current)) ||
            (peer.LastRequest!=0 && Stopwatch.GetElapsedTime(peer.LastRequest)<TimeSpan.FromSeconds(8)))
        { TrySend(peer,id,DesktopMessage.Decline); return; }
        peer.LastRequest=Stopwatch.GetTimestamp();
        if (!DesktopInputTarget.IsInteractiveDesktop()) { TrySend(peer,id,DesktopMessage.Decline); return; }
        peer.NeedsFreshChannel=false; // A new request arrived on this lane, so it is usable.
        var s=session=new(peer,id,Phase.Approval,clock.GetTimestamp(),app ? Mode.App : Mode.Screen) { VerifiedKey=key };
        if (app) { OfferApp(s); return; }
        var monitors=Forms.Screen.AllScreens;
        DesktopGrant? grant=null;
        Forms.Screen? automaticScreen=null;
        try
        {
            grant=Trusted?.Find(key);
            if (grant is null && peer.AutomaticIdentity is { } identity && allowAutomatic?.Invoke(identity)==true)
                automaticScreen=monitors.FirstOrDefault(m=>m.Primary);
        }
        catch (IOException ex) { notify(ex.Message); }
        var remembered=grant is not null && (!grant.Control || DesktopInputTarget.CanControl)
            ? monitors.FirstOrDefault(m=>DesktopInputTarget.MonitorIdentity(m)==grant.Display) : null;
        if ((remembered ?? automaticScreen) is { } display)
        {
            if (automaticScreen is not null) s.AutomaticMailbox=peer.AutomaticIdentity?.Mailbox;
            _=Watch(s);
            Accept(s,display,grant?.Control==true,remember:false,grant?.Clipboard==true,grant?.Workspace==true,grant?.WakeLogin==true);
            return;
        }
        var window = requests.Create("远程协助请求",out var body,444);
        s.Window = window;
        Caption(body,"「"+peer.Name+"」想查看你的屏幕。只同意你信任的设备，开始前先关闭敏感内容。");
        if (peer.Wire.SupportsRemoteAppWindows) Caption(body,"对方也可从共享屏幕中选取应用窗口单独查看。");
        var picker=new ComboBox { Margin=new(0,12,0,10) };
        AutomationProperties.SetName(picker,"要共享的显示器");
        for (int i=0;i<monitors.Length;i++)
        {
            var monitor=monitors[i];
            picker.Items.Add($"显示器 {i+1} · {monitor.Bounds.Width} × {monitor.Bounds.Height}"+(monitor.Primary ? "（主屏幕）" : ""));
        }
        picker.SelectedIndex=Array.FindIndex(monitors,m=>m.Primary);
        if (picker.SelectedIndex<0 && monitors.Length!=0) picker.SelectedIndex=0;
        body.Children.Add(picker);
        var allow=new CheckBox { Content="同时允许操作鼠标和键盘",Margin=new(0,0,0,8),IsEnabled=DesktopInputTarget.CanControl };
        allow.SetResourceReference(Control.ForegroundProperty,"Ink");
        body.Children.Add(allow);
        if (!allow.IsEnabled) Caption(body,"管理员模式仅支持观看。");
        var clipboard=new CheckBox { Content=peer.Clipboard?.SupportsFiles==true ? "同步剪贴板（文件需确认接收）" : "同步新复制的文本和图片",IsChecked=true,
            Visibility=peer.Clipboard is not null ? Visibility.Visible : Visibility.Collapsed };
        var workspace=new CheckBox { Content="允许浏览和接收本机共享文件",IsChecked=true,
            Visibility=WorkspaceOwner is null ? Visibility.Collapsed : Visibility.Visible };
        body.Children.Add(clipboard);
        body.Children.Add(workspace);
        var remember=new CheckBox { Content="信任此设备：免确认共享同一屏幕及其应用",
            Margin=new(0,0,0,8),Visibility=Trusted is not null && key is not null ? Visibility.Visible : Visibility.Collapsed };
        remember.SetResourceReference(Control.ForegroundProperty,"Ink");
        body.Children.Add(remember);
        var wake=new CheckBox {Content="保留此设备的 Windows 登录入口",Margin=new(24,0,0,4),Visibility=Visibility.Collapsed};
        remember.Checked+=(_,_)=> { wake.IsChecked=true; wake.Visibility=Visibility.Visible; };
        remember.Unchecked+=(_,_)=> { wake.IsChecked=false; wake.Visibility=Visibility.Collapsed; };
        body.Children.Add(wake);
        Caption(body,"未登录时需先在目标电脑开启 Windows 远程桌面。首次登录通常由 Windows 弹窗要求输入凭据。");
        var buttons=Buttons(body);
        ActionButton(buttons,"拒绝",()=>End(s,decline:true));
        var accept=ActionButton(buttons,"开始共享",()=>
        {
            if (picker.SelectedIndex>=0) Accept(s,monitors[picker.SelectedIndex],allow.IsChecked==true,remember.IsChecked==true,
                clipboard.Visibility==Visibility.Visible && clipboard.IsChecked==true,workspace.Visibility==Visibility.Visible && workspace.IsChecked==true,wake.IsChecked==true);
        },primary:true);
        accept.IsEnabled=monitors.Length!=0;
        window.Closed+=(_,_)=> { if (session==s && s.Window==window) End(s,decline:true,close:false); };
        requests.Show(window);
        if (peer.Wire.SupportsRequestReceipt) TrySend(peer,id,DesktopMessage.RequestReceived);
        _=Watch(s);
    }

    private void Accept(Session s,Forms.Screen monitor,bool allow,bool remember,bool clipboard,bool workspace,bool wakeLogin)
    {
        if (session!=s || s.Phase!=Phase.Approval) return;
        if (!DesktopInputTarget.IsInteractiveDesktop()) { End(s,"当前桌面不可共享。",decline:true); return; }
        if (!ShowSharingStatus(s,allow ? monitor.Bounds : null,clipboard,"正在共享屏幕")) return;

        s.Control=allow;
        s.SharedArea=monitor.Bounds;
        Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
        s.Phase=Phase.Hosting;
        // Throttle repeated unanswered or rejected prompts, not a new request after sharing.
        s.Peer.LastRequest=0;
        var ct=s.Life.Token;
        if (!Send(s,DesktopMessage.Accept,[(byte)(allow ? 1 : 0)])) return;
        s.Stream=new DesktopStream(s.Peer.Wire.RemoteVideo,BeginMetrics(s));
        s.Workspace=workspace && WorkspaceOwner is not null && s.Peer.OfferFile is not null;
        s.Clipboard=clipboard && s.Peer.Clipboard is not null;
        if (s.Clipboard || s.AutomaticMailbox is not null) SetClipboardSession(s,true);
        TrySend(s.Peer,s.Id,DesktopMessage.Features,[(byte)((s.Clipboard ? ClipboardFeature : 0) | (s.Workspace ? 2 : 0) |
            (wakeLogin ? 4 : 0) | (s.AutomaticMailbox is null ? 8 : 0) | DesktopLinkMonitor.QueueFeature | ClipboardPauseFeature)]);
        if (remember && s.VerifiedKey is { } trustedKey)
        {
            try
            {
                if (DesktopInputTarget.MonitorIdentity(monitor) is not { } display)
                    throw new IOException("无法识别此显示器。本次共享已开始，但未保存信任。");
                Trusted?.Trust(new(trustedKey,s.Peer.Name,display,allow,clipboard,workspace,wakeLogin));
            }
            catch (IOException ex) { notify(ex.Message); }
        }
        var area=monitor.Bounds;
        _=CaptureAsync(s,area,ct);
    }

    private Action<Window>? TransferAction(Session s) => !s.App && s.Peer.Files is { } files && WorkspaceOwner is { } workspace
        ? anchor=>
        {
            bool Available() => IsCurrent(s) && !s.Peer.Wire.Closed.IsCancellationRequested &&
                s.Phase is Phase.Hosting or Phase.Viewing && files.Connected();
            if (!Available()) { notify("文件传输尚未就绪，或远程桌面已断开。"); return; }
            if (s.TransferWidget is null)
            {
                s.TransferWidget=workspace.CreateRemoteTransferWidget(new(s.Peer.Name,s.Phase==Phase.Hosting,files,Available));
                var app=Application.Current as App;
                app?.RemoteTransferVisibilityChanged(open:true);
                s.TransferWidget.Closed+=(_,_) =>
                {
                    s.TransferWidget=null;
                    app?.RemoteTransferVisibilityChanged(open:false);
                };
            }
            if (!s.TransferWidget.IsVisible) s.TransferWidget.PresentAtCorner(dragging:false,anchor);
            s.TransferWidget.Activate();
        }
        : null;

    private bool ShowSharingStatus(Session s,System.Drawing.Rectangle? controlArea,bool clipboard,string sharing,bool appControl=false)
    {
        var approval=s.Window;
        var openTransfer=TransferAction(s);
        double panelWidth=openTransfer is null && !s.Streaming ? 232 : 262;
        const double iconSize=44;
        var window=s.Window=NewHostWindow(s.App ? "正在共享应用 · CampusLink" : "正在共享 · CampusLink",panelWidth);
        window.SetResourceReference(FrameworkElement.StyleProperty,"SharingStatusWindow");
        window.WindowStartupLocation=WindowStartupLocation.Manual;
        window.ShowActivated=false;
        window.ShowInTaskbar=true;
        window.ResizeMode=ResizeMode.CanMinimize;
        window.Left=SystemParameters.WorkArea.Right-window.Width-16;
        window.Top=SystemParameters.WorkArea.Top+40;
        MinimizeOnClose(s,window);
        WindowTaskbar.Separate(window);
        window.Closing+=(_,e)=> { if (!e.Cancel) WindowTaskbar.Clear(window); };
        approval?.Close();

        string? shortcut=null;
        bool control=s.Streaming || controlArea.HasValue || appControl;
        if (control)
        {
            s.Source=HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle());
            if (s.Source is not null)
            {
                foreach ((uint modifiers,uint key,string name) in new (uint,uint,string)[]
                    { (0x4003,0x1b,"Ctrl+Alt+Esc"), (0x4003,0x7b,"Ctrl+Alt+F12"), (0x4006,0x7a,"Ctrl+Shift+F11") })
                    if (RegisterHotKey(s.Source.Handle,StopHotkey,modifiers,key)) { shortcut=name; break; }
            }
            if (s.Source is null || shortcut is null)
            { End(s,"无法注册停止快捷键，未开启共享。请关闭占用快捷键的程序后重试。",decline:true); return false; }
            s.Hotkey=true;
            s.Source.AddHook((IntPtr _,int msg,IntPtr wp,IntPtr lp,ref bool handled)=>
            {
                if (msg==0x0312 && wp.ToInt64()==StopHotkey) { handled=true; End(s,"你已结束远程协助。"); }
                return IntPtr.Zero;
            });
            if (controlArea is { } area) s.Input=new DesktopInputTarget(area);
        }
        string status=sharing+" · "+(control ? "键鼠已授权" : "仅观看");
        string details=status+"\n对方："+s.Peer.Name;
        if (clipboard && s.Peer.Clipboard is not null && s.AutomaticMailbox is null)
            details+="\n剪贴板默认随会话同步";
        var tile=new Border { Width=28,Height=28,Margin=new(0,0,8,0),VerticalAlignment=VerticalAlignment.Center,
            Child=new Glyph { Kind=s.App ? "window" : "monitor",Width=16,Height=16 },ToolTip=details };
        tile.SetResourceReference(FrameworkElement.StyleProperty,"IconTile");
        var info=new TextBlock { Text=s.Peer.Name,FontSize=13,FontWeight=FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis,
            VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,6,0),Background=Brushes.Transparent,ToolTip=details };
        AutomationProperties.SetName(info,status+"，对方："+s.Peer.Name);
        info.MouseLeftButtonDown+=(_,e)=> { e.Handled=true; window.DragMove(); };
        var minimize=StatusButton("最小化到任务栏","minimize");
        minimize.Click+=(_,_)=>window.WindowState=WindowState.Minimized;
        var collapse=StatusButton("收起为小图标","widget");
        var stop=StatusButton("结束共享");
        var stopMark=new Border { Width=10,Height=10,CornerRadius=new(2),IsHitTestVisible=false };
        stopMark.SetResourceReference(Border.BackgroundProperty,"Warn");
        stop.Content=stopMark;
        stop.SetResourceReference(Control.BackgroundProperty,"WarnFill");
        if (shortcut is not null) stop.ToolTip="结束共享 · "+shortcut;
        stop.Click+=(_,_)=>End(s);

        var actions=new StackPanel { Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center };
        actions.Children.Add(minimize);
        actions.Children.Add(collapse);
        actions.Children.Add(stop);
        DockPanel.SetDock(actions,Dock.Right);
        var body=new DockPanel();
        body.Children.Add(actions);
        body.Children.Add(tile);
        body.Children.Add(info);
        var panel=new Border { Width=panelWidth,Height=iconSize,Padding=new(7,0,6,0),CornerRadius=new(8),
            BorderThickness=new(1),Child=body };
        panel.SetResourceReference(Border.BackgroundProperty,"Panel");
        panel.SetResourceReference(Border.BorderBrushProperty,"Line");
        var icon=new Button { Width=iconSize,Height=iconSize,Padding=new(0),ToolTip=status+" · 点击展开，拖动移动" };
        icon.SetResourceReference(FrameworkElement.StyleProperty,"Primary");
        Glyph.SetIcon(icon,s.App ? "window" : "monitor");
        AutomationProperties.SetName(icon,status+"，展开共享提示");
        if (openTransfer is not null || s.Streaming)
        {
            var menu=new ContextMenu();
            if (openTransfer is not null) DesktopHud.AddAction(menu,"文件传输","transfer",()=>openTransfer(window));
            var more=StatusButton("共享快捷菜单");
            more.Content="⋯";
            more.FontSize=18;
            actions.Children.Insert(0,more);
            DesktopHud.AttachMenu(panel,more,menu,"共享快捷菜单",PlacementMode.Bottom);
            DesktopHud.AttachRightClick(icon,menu,PlacementMode.Bottom);
            icon.ToolTip=status+" · 点击展开，右键打开快捷菜单";
            if (s.Streaming) AddAdminStopAction(s,menu,info,icon,more);
        }
        Point? dragOrigin=null;
        icon.PreviewMouseLeftButtonDown+=(_,e)=>dragOrigin=e.GetPosition(icon);
        icon.PreviewMouseLeftButtonUp+=(_,_)=>dragOrigin=null;
        icon.LostMouseCapture+=(_,_)=>dragOrigin=null;
        icon.PreviewMouseMove+=(_,e)=>
        {
            if (dragOrigin is not { } start || e.LeftButton!=MouseButtonState.Pressed) return;
            var delta=e.GetPosition(icon)-start;
            if (Math.Abs(delta.X)<SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y)<SystemParameters.MinimumVerticalDragDistance) return;
            e.Handled=true;
            dragOrigin=null;
            icon.ReleaseMouseCapture();
            window.DragMove();
            PlaceStatus(iconSize,window.Left,snap:true);
        };
        // Use the same window (and HWND) so the stop shortcut and taskbar entry stay registered.
        collapse.Click+=(_,_)=>ShowStatus(compact:true);
        icon.Click+=(_,_)=>ShowStatus(compact:false);
        void ShowStatus(bool compact)
        {
            double width=compact ? iconSize : panelWidth;
            double right=window.Left+(compact ? panelWidth : iconSize);
            window.SetResourceReference(Control.BackgroundProperty,compact ? "Accent" : "Line");
            window.Content=compact ? icon : panel;
            PlaceStatus(width,right-width,snap:compact);
            (compact ? icon : collapse).Focus();
        }
        void PlaceStatus(double width,double left,bool snap)
        {
            var area=SystemParameters.WorkArea;
            if (PresentationSource.FromVisual(window) is HwndSource { CompositionTarget: { } target } source)
            {
                var work=Forms.Screen.FromHandle(source.Handle).WorkingArea;
                var transform=target.TransformFromDevice;
                area=new(transform.Transform(new Point(work.Left,work.Top)),transform.Transform(new Point(work.Right,work.Bottom)));
            }
            var position=SharingPosition(new Rect(left,window.Top,width,iconSize),area,snap);
            window.Left=position.X;
            window.Top=position.Y;
        }
        window.SetResourceReference(Control.BackgroundProperty,"Line");
        window.ClearValue(FrameworkElement.WidthProperty);
        window.SizeToContent=SizeToContent.WidthAndHeight;
        window.Content=panel;
        window.Show();  // Remains available from the taskbar, even if the main window is hidden.

        return true;
    }

    internal static Point SharingPosition(Rect window,Rect workArea,bool snap)
    {
        double maxX=Math.Max(workArea.Left,workArea.Right-window.Width);
        double maxY=Math.Max(workArea.Top,workArea.Bottom-window.Height);
        double x=Math.Clamp(window.Left,workArea.Left,maxX), y=Math.Clamp(window.Top,workArea.Top,maxY);
        if (!snap) return new(x,y);

        double left=x-workArea.Left, right=maxX-x, top=y-workArea.Top, bottom=maxY-y;
        if (Math.Min(left,right)<=Math.Min(top,bottom))
            return new(left<=right ? workArea.Left : maxX,y);
        return new(x,top<=bottom ? workArea.Top : maxY);
    }

    private static Button StatusButton(string label,string? glyph=null)
    {
        var button=new Button { Width=29,Height=30,MinHeight=0,Padding=new(0),Margin=new(2,0,0,0),ToolTip=label };
        button.SetResourceReference(FrameworkElement.StyleProperty,"Chrome");
        if (glyph is not null) Glyph.SetIcon(button,glyph);
        AutomationProperties.SetName(button,label);
        return button;
    }

    private async Task CaptureAsync(Session s,System.Drawing.Rectangle area,CancellationToken ct)
    {
        try
        {
            await Task.Factory.StartNew(()=>s.Stream!.Run(area,s.Peer.Wire,s.Id,ct),CancellationToken.None,
                TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ExternalException or ArgumentException or InvalidOperationException)
        { End(s,ex is IOException ? ex.Message : "屏幕采集已中断。"); }
    }

    private Window NewHostWindow(string title,double width) => new PopupWindow(title,width)
    { Icon=main.Icon, Topmost=true, CloseOnEscape=false };

    private void ConfirmViewerClose(Session s,DesktopViewer viewer)
    {
        bool confirming=false;
        viewer.Closing+=(_,e)=>
        {
            if (session!=s || s.Window!=viewer || Application.Current is App { Quitting:true }) return;
            e.Cancel=true;
            if (confirming) return;
            confirming=true;
            // Unwind WPF's close command first so a peer disconnect can still close the viewer
            // while the confirmation is open.
            _=viewer.Dispatcher.InvokeAsync(()=>
            {
                try
                {
                    if (session!=s || Application.Current is App { Quitting:true }) return;
                    if (PopupWindow.Confirm(viewer,"关闭远程桌面？",
                        "远程桌面将关闭，你将返回 CampusLink 主界面。","关闭远程桌面"))
                        End(s);
                }
                finally { confirming=false; }
            });
        };
    }

    private void MinimizeOnClose(Session s,Window window)
    {
        window.Closing+=(_,e)=>
        {
            if (session!=s || s.Window!=window) return;
            e.Cancel=true;
            // Minimize after WPF finishes processing the native close command.
            _=window.Dispatcher.InvokeAsync(()=>
            {
                if (session==s && s.Window==window) window.WindowState=WindowState.Minimized;
            });
        };
    }

    private static void Caption(Panel panel,string text)
    {
        var label=new TextBlock { Text=text,TextWrapping=TextWrapping.Wrap,Margin=new(0,7,0,4) };
        label.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        panel.Children.Add(label);
    }
    private static StackPanel Buttons(Panel panel)
    {
        var row=new StackPanel { Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new(0,8,0,0) };
        panel.Children.Add(row);
        return row;
    }
    private static Button ActionButton(Panel panel,string text,Action action,bool primary=false)
    {
        var b=new Button { Content=text,Margin=new(8,0,0,0) };
        if (primary) b.SetResourceReference(FrameworkElement.StyleProperty,"Primary");
        b.Click+=(_,_)=>action();
        panel.Children.Add(b);
        return b;
    }

    private void SendInput(Session s,DesktopInput input)
    {
        bool allowed=s.Streaming ? s.PreviewAllowed && s.Viewer?.Previewing==true : s.Phase==Phase.Viewing && s.Control;
        if (!IsCurrent(s) || !allowed ||
            input.Kind!=DesktopInputKind.ReleaseAll && s.Viewer?.CanForwardInput!=true) return;
        if (input.Kind!=DesktopInputKind.ReleaseAll && s.Peer.Wire.BufferedBytes>96*1024)
        {
            if (input.Kind==DesktopInputKind.Move) return;
            End(s,"网络积压过多，已停止键鼠协助。");
            return;
        }
        Send(s,DesktopMessage.Input,input.Encode());
    }

    private bool SendText(Session s,string text) =>
        session==s && s.Phase==Phase.Viewing && s.Control && s.Viewer?.CanForwardInput==true && s.Peer.Wire.SupportsTextInput &&
        s.Peer.Wire.BufferedBytes<=96*1024 && DesktopText.Encode(text) is { } payload &&
        Send(s,DesktopMessage.InputText,payload);

    private bool Send(Session s,DesktopMessage kind,ReadOnlySpan<byte> data=default)
    {
        if (TrySend(s.Peer,s.Id,kind,data)) return true;
        End(s,"远程桌面通道已断开。",send:false);
        return false;
    }

    private static bool TrySend(Peer peer,Guid id,DesktopMessage kind,ReadOnlySpan<byte> data=default)
    {
        try { DesktopProtocol.Send(peer.Wire,kind,id,data); return true; }
        catch (IOException) { return false; }
    }

    private void SetClipboardSession(Session s, bool active)
    {
        if (s.Peer.Clipboard is not { } clipboard) return;
        if (s.AutomaticMailbox is not null)
        {
            // This grant covers screen viewing only; keep any independently approved clipboard binding.
            if (active)
                try { clipboard.DeclineDesktopSession(s.Id); }
                catch (IOException) { }
            return;
        }
        try { clipboard.SetDesktopSession(active ? s.Id : null); }
        catch (IOException) { } // Desktop cleanup must still run if the file channel has already closed.
        ClipboardSessionChanged?.Invoke(s.Peer, active);
    }

    private void End(Session s,string? notice=null,bool decline=false,bool send=true,bool close=true,bool showReport=true)
    {
        if (!IsCurrent(s)) return;
        if (s.Parent is { } parent)
        {
            appWindows.TryRemove(s.Id,out _);
            if (parent.ActiveApp==s) parent.ActiveApp=null;
            CloseAppWindow(s,send,close);
            if (parent.AppGroup && appWindows.IsEmpty) End(parent,notice,send:false);
            else
            {
                TileAppWindows(parent);
                parent.AppTaskbar?.Refresh();
                if (!disposed && notice is not null) notify(notice);
            }
            return;
        }
        session=null;
        s.PreviewAllowed=false;
        s.PreviewHost?.Stop();
        s.InputHelper?.Stop();
        ClearInputSigner(s);
        s.TransferWidget?.Close();
        CloseAppPicker(s);
        foreach (var app in appWindows.Values)
        {
            appWindows.TryRemove(app.Id,out _);
            CloseAppWindow(app,send:false,close:true);
        }
        var report=s.Metrics?.Finish(s.Peer.Name,s.SessionMode,s.Phase==Phase.Hosting,notice ?? "会话已结束。",
            s.Link?.Snapshot() ?? default);
        bool returnToWorkspace=!s.App && (s.Viewer is not null || s.StreamViewer is not null);
        if ((s.SessionMode==Mode.Screen && s.Phase is (Phase.Hosting or Phase.Viewing)) || (s.Streaming && s.Clipboard))
            SetClipboardSession(s,false);
        s.Life.Cancel();
        s.StreamViewer?.Dismiss();
        s.StreamProcess?.Dispose();
        s.StreamHost?.Dispose();
        s.Video.Dispose();
        s.Input?.Release();
        if (s.Hotkey && s.Source is { IsDisposed:false } source) UnregisterHotKey(source.Handle,StopHotkey);
        if (send) TrySend(s.Peer,s.Id,decline ? DesktopMessage.Decline : DesktopMessage.End);
        if (close) s.Window?.Close();
        s.Life.Dispose();
        if (returnToWorkspace && !disposed && Application.Current is not App { Quitting:true })
            DesktopActivation.Show(main);
        if (!disposed && notice is not null) notify(notice);
        if (report is not null)
        {
            preferences?.Usage.RecordRemote(report,s.Streaming);
            PublishReport(report,showReport);
        }
    }

    private void SessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff or
            SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            _=main.Dispatcher.InvokeAsync(() => { if (session is { } s) End(s,"Windows 会话已锁定或断开，远程桌面已结束。"); });
    }

    private void DisplayChanged(object? sender, EventArgs e) =>
        _=main.Dispatcher.InvokeAsync(() =>
        {
            if (session is { Phase:Phase.Hosting or Phase.Approval } s)
                End(s,"显示器配置已改变，请重新发起协助。");
            else if (session is { App:true, AppInitiator:false, Phase:Phase.AppPicking or Phase.AppOpening } app)
                End(app,"显示器配置已改变，请重新发起协助。");
        });

    internal void RevokeTrust(string key)
    {
        Trusted?.Revoke(key);
        if (session is { Streaming:false,VerifiedKey: var active } s && active==key &&
            (!s.App || (s.AppAutoRead && s.AutomaticMailbox is null && !s.AppUsesStreamGrant)))
            End(s,"已取消此设备的信任并结束共享。");
    }

    internal void RevokeAutomatic(string mailbox)
    {
        if (session is { AutomaticMailbox: var active } s && active==mailbox && !s.App)
            End(s,"已关闭自动同意并结束共享。");
    }

    internal void RevokeDeviceTrust(string mailbox)
    {
        if (session is { AutomaticMailbox: var active } s && active==mailbox)
            End(s,"已关闭设备信任并结束共享。");
    }

    public void Dispose()
    {
        disposed=true;
        reportWindow?.Close();
        firewallWindow?.Close();
        pendingRepair=null;
        SystemEvents.SessionSwitch-=SessionSwitch;
        SystemEvents.DisplaySettingsChanged-=DisplayChanged;
        if (session is { } s) End(s);
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window,int id,uint modifiers,uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window,int id);
}
