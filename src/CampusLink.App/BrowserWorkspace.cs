using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media.Imaging;
using System.Windows.Automation;
using Microsoft.Win32;
using QRCoder;
using CampusLink.UI;

namespace CampusLink.App;

/// <summary>Native WPF workspace for the browser-compatible WebRTC protocol.</summary>
internal sealed partial class BrowserWorkspace : IDisposable
{
    private readonly BrowserTransfers transfers;
    private readonly Uri service;
    private readonly BrowserPairing signaling;
    private readonly CacheLocations cache;
    private readonly List<SendJob> sendQueue = [];
    private sealed record SendJob(Guid Peer,string Name,Func<CancellationToken,Task<BrowserOutgoing>> Prepare,BrowserFolder? Group = null,string? Binding = null,string? SourcePath=null)
    {
        public BrowserOutgoing? Item { get; set; }
        public bool Attempted { get; set; }
        public TransferActivity.Item? Activity { get; set; }
    }
    private readonly Dictionary<BrowserIncoming,DeviceRequestAlerts.Offer> receiveRequests = [];
    private readonly MainWindow main;
    private Attempt? attempt;
    private CancellationTokenSource? sending, pausing;
    private SendJob? outgoing;
    private string sendStage = "";
    private bool resumeRequested;
    private bool closed;
    public bool CacheInUse => sending is not null || saving || clipboardWrites != 0 || rooms.Any(r=>r.Starting || r.Ticket is not null || r.Members.Count>0);
    private int clipboardWrites;
    private bool saving;
    private string peerName = "", channel = "", detail = "";
    public FrameworkElement PairingPanel { get; }
    internal BrowserClipboard? ClipboardBinding => ClipboardRoomPeer is not null || desktopClipboardDirect || SinglePeer?.Engine==transfers ? ClipboardEngine.Clipboard : null;
    internal string ClipboardPeerName => ClipboardRoomPeer?.Member.Name ?? peerName;
    public object? FileConnection => SinglePeer?.Engine.Connection;
    public bool Connected => room is null ? transfers.Peer is not null : RoomConnected;
    public bool Pairing => attempt is not null || room is { Starting:true } or { Active:false,Ticket:not null };
    internal bool HasConnectedDevice => transfers.Peer is not null && !transfers.ConnectionClosed.IsCancellationRequested || AllRoomPeers.Any(Ready);
    internal bool PairingAnyDevice => attempt is not null || rooms.Any(r=>r is { Starting:true } or { Active:false,Ticket:not null }) ||
        AllRoomPeers.Any(p=>p.Started && !p.Ended && p.Engine.Peer is null);
    public string PeerName => room?.Name ?? peerName;
    public string Channel => SinglePeer?.State ?? "设备直连 · " + ReadyRoomPeers.Count() + " 台";
    public string Detail => attempt is not null || knownNotice.Text.Length>0 ? detail : room?.Notice ?? detail;

    private sealed class Attempt(bool host,bool nearby)
    {
        private BrowserRtc? rtc;
        public BrowserRtc Rtc => rtc ??= new BrowserRtc(host,useStun:!nearby,desktopEnabled:true,desktopVideo:DesktopVideoCodec.ReceiveFormats,
            desktopScroll:true,desktopStreaming:BundledStreaming.Present);
        public bool Nearby => nearby;
        public Room? Target;
        public void DisposeRtc() { rtc?.Dispose(); rtc=null; }
        public CancellationTokenSource Lifetime { get; } = new(TimeSpan.FromMinutes(5));
        public BrowserInvitation? Manual;
        public CancellationTokenSource? DirectReceive;
        public BrowserPairTicket? Ticket;
        public KnownDevice? SavedDevice;
        public Guid SavedRequest;
        public long KnownExpires;
        public TaskCompletionSource<KnownSignal>? KnownReply;
        public TaskCompletionSource? KnownReached;
        public bool OwnsTicket, Attached, Canceled, Offline, SwitchOffline, KnownIncoming, KnownAutomatic;
    }
    private bool PairBusy => attempt is not null || transfers.Peer is not null || sending is not null;
    private bool KnownBusy => attempt is not null || nearbyDiscovery is not null;
    public bool SessionBusy => PairBusy || nearbyDiscovery is not null || rooms.Any(r=>r.Starting || r.Ticket is not null || r.Members.Count>0);

    public BrowserWorkspace(MainWindow main, CacheLocations cache, Uri service,RelayState preferences)
    {
        this.main = main;
        known=new(main.LocalProfilePath);
        desktop = new(main,main.ToastMessage,new DesktopTrustedDevices(main.LocalProfilePath),known.AllowsAutomaticDesktop,
            allowTrustedApps:known.AllowsTrustedApps,preferences:preferences);
        desktop.ClipboardSessionChanged += DesktopClipboardChanged;
        this.cache = cache;
        this.service = service;
        signaling=new(service);
        CloudStatus=new(main,signaling.CheckServiceAsync);
        CloudStatus.AvailabilityChanged+=RefreshCloudPairing;
        meshApi=new(service);
        transfers = new(cache.LegacyWebRoot, kind => TransferCache.NewPayload(cache.Root(kind != "file"), TransferCache.PartialName), main.SharedFiles,rememberDevices:true,clipboardFiles:true);
        transfers.UsageSettled += main.Usage.RecordTransfer;
        activity.RecordsCleared+=cleared=>
        {
            foreach (var row in incoming.Where(p=>cleared.Contains(p.Value)).Select(p=>p.Key).ToArray())
            {
                incoming.Remove(row);
                roomOffers.Remove(row);
                clipboardFileCopies.Remove(row);
            }
        };
        transfers.IncomingChanged += row => main.Dispatcher.InvokeAsync(() => { if (!closed) PaintIncoming(row); });
        transfers.Preparing += (row,n) => main.Dispatcher.InvokeAsync(() =>
        {
            if (closed || sending is null || outgoing?.Item?.Id != row.Id) return;
            ReportSend(outgoing,"preparing",bytes:n);
        });
        transfers.SentProgress += (row,n) => main.Dispatcher.InvokeAsync(() =>
        {
            if (closed || sending is null || outgoing?.Item?.Id != row.Id) return;
            ReportSend(outgoing,"sending",bytes:n);
        });
        transfers.SentStage += (row,stage) => main.Dispatcher.InvokeAsync(() =>
        {
            if (closed || sending is null || outgoing?.Item?.Id != row.Id) return;
            outgoing.Item=row;
            ReportSend(outgoing,stage);
        });
        transfers.ResumeRequested += id => main.Dispatcher.InvokeAsync(async () =>
        {
            if (outgoing?.Item?.Id != id) return;
            if (sending is null) await RunSending();
            else resumeRequested = true;
        });
        transfers.OutgoingCanceled += id => main.Dispatcher.InvokeAsync(() =>
        {
            if (sending is not null || outgoing?.Item?.Id != id) return;
            ReportSend(outgoing,"canceled","对方取消了接收。");
        });
        transfers.Disconnected += () => main.Dispatcher.InvokeAsync(() =>
        {
            if (!closed && transfers.Connection is null)
            {
                RemovePrimaryPeer();
                desktopPeer=null;
                desktopClipboardDirect=false;
                peerName = channel = "";
                Status("连接已断开。保留双方工作台，重新配对后可继续传输。");
                Refresh();
            }
        });

        transfers.DesktopReplaced += (link,wire) => main.Dispatcher.InvokeAsync(() =>
        {
            if (closed || !ReferenceEquals(transfers.Connection,link) || transfers.Desktop!=wire) return;
            var previous=desktopPeer;
            TrackDirectDesktop(previous?.AutomaticIdentity);
            if (desktopPeer is { } remote) remote.ShortcutMailbox=previous?.ShortcutMailbox;
            if (primaryRoom?.Members.FirstOrDefault(p=>p.Engine==transfers) is { } primary) primary.Desktop=desktopPeer;
            desktop.ResumeAfterRepair(previous,desktopPeer);
            Refresh();
        });
        transfers.LinkEnded += (link,reconnect) => main.Dispatcher.InvokeAsync(() =>
        {
            if (closed) return;
            if (transfers.WasClosedByChoice(link) && rememberedLink is { } saved && ReferenceEquals(saved.Link,link))
                PauseSavedMember(saved.Row);
            KnownLinkEnded(link,reconnect);
        });

        RestoreGroups();
        PairingPanel=BuildPairingPanel(preferences);

        Status("连接另一台设备后即可开始传输。");
        Refresh(notify:false);
    }

    private static StackPanel Card(Panel root,string title,string? icon = null)
    {
        var border=new Border { Margin=new(0,0,0,13) };
        border.SetResourceReference(FrameworkElement.StyleProperty,"Card");
        var panel=new StackPanel();
        border.Child=panel; root.Children.Add(border);
        panel.Children.Add(MainWindow.CardHeading(title,icon));
        return panel;
    }
    private static void Caption(Panel root,string text)
    {
        var line=new TextBlock { Text=text, TextWrapping=TextWrapping.Wrap, Margin=new(0,6,0,3) };
        line.SetResourceReference(FrameworkElement.StyleProperty,"Low"); root.Children.Add(line);
    }
    private static WrapPanel Actions(Panel root)
    {
        var row=new WrapPanel { Margin=new(0,6,0,0) }; root.Children.Add(row); return row;
    }
    private static Button Button(Panel row,string name,Action action,string? icon = null)
    {
        var item=new Button { Content=name, Margin=new(0,0,6,4) };
        if (icon is not null) Glyph.SetIcon(item,icon);
        item.Click+=(_,_)=>action(); row.Children.Add(item); return item;
    }
    private static Button Button(Panel row,string name,Func<Task> work,string? icon = null) => Button(row,name,(Action)(async () => await work()),icon);
    private static void Show(UIElement element,bool value) => element.Visibility=value ? Visibility.Visible : Visibility.Collapsed;
    private void Status(string text) => detail=text;

    internal void Refresh(bool notify = true)
    {
        RefreshGroups();
        RefreshKnownControls();
        UpdateSendControls();
        foreach (var row in incoming.Keys) if (row.Status is "paused" or "interrupted" or "canceled" or "failed") PaintIncoming(row);
        if (notify) main.RefreshConnectionView();
    }

    private static BitmapImage RenderQr(string value)
    {
        using var data=QRCodeGenerator.GenerateQrCode(value,QRCodeGenerator.ECCLevel.M);
        using var render=new PngByteQRCode(data);
        using var stream=new MemoryStream(render.GetGraphic(4));
        var image=new BitmapImage();
        image.BeginInit(); image.CacheOption=BitmapCacheOption.OnLoad; image.StreamSource=stream; image.EndInit(); image.Freeze();
        return image;
    }

    private async Task JoinTarget(string value,Room? group=null)
    {
        try
        {
            var target=PairingTarget.Parse(value);
            if (target.Link?.Fragment.StartsWith("#room=",StringComparison.Ordinal)==true)
            {
                DismissDialog();
                await StartRoom(target.Link.Fragment[6..]);
            }
            else if(target.Link is { } link && link.Fragment.StartsWith("#invite=",StringComparison.Ordinal))
            {
                var invite=BrowserInvitation.Parse(link);
                if(invite.Type!="offer") throw new FormatException("请把应答粘贴到发起方的离线配对弹窗。");
                await JoinOffline(invite,group);
            }
            else await Cloud(false,target.Code ?? target.Link!.Fragment[6..],tryRoom:target.Code is not null,group:group);
        }
        catch(FormatException ex) { Feedback(ex.Message,true); }
    }

    private const string CloudNetworkHint = "在线配对需要访问 Cloudflare。请使用中国大陆以外的网络，或在中国大陆开启代理。\n仅配对阶段可能需要代理，设备直连和文件传输无需代理。没有代理时推荐离线配对。";

    private static string CloudFailure(string reason) =>
        reason + "请开启代理或切换到中国大陆以外的网络后重试。也可改用「离线配对」。";

    private Attempt Begin(bool host,bool cloud=false,bool knownConnection=false,bool nearby=false)
    {
        if (attempt is not null || knownConnection && KnownBusy)
            throw new InvalidOperationException("请先完成或取消当前配对。");
        if (!knownConnection) { CancelRecovery(); knownNotice.Text=""; }
        var current=new Attempt(host,nearby);
        attempt=current;
        if (!knownConnection) Progress(cloud?CloudNetworkHint:"正在准备连接…",cloud);
        return current;
    }

    private async Task Cloud(bool host,string? shortCode=null,bool tryRoom=false,Room? group=null)
    {
        Attempt? current=null;
        string? failure=null;
        Task<string>? offerTask=null;
        bool fallbackRoom=false;
        try
        {
            current=Begin(host, cloud:true);
            current.Target=group;
            var ct=current.Lifetime.Token;
            string name=BrowserInvitation.NameFor(device.Text);
            if(host) offerTask=current.Rtc.LocalDescriptionAsync(true,ct);
            current.Ticket=host
                ? await signaling.ReserveAsync(name,ct)
                : await signaling.JoinAsync(name,shortCode!,ct);
            CloudStatus.Report(true);
            current.OwnsTicket=true;
            ct.ThrowIfCancellationRequested();
            current.Lifetime.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0,current.Ticket.Expires-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
            if(host) ShowTicket(current.Ticket);
            else Progress("等待对方允许连接…");
            int after=current.Ticket.Revision ?? -1;
            while(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()<current.Ticket.Expires)
            {
                var reply=await signaling.StatusAsync(current.Ticket,after,ct);
                ct.ThrowIfCancellationRequested();
                if(reply.Phase=="denied")
                {
                    current.OwnsTicket=false;
                    throw new IOException("对方拒绝了配对。");
                }
                if(host && reply.Phase=="requested")
                {
                    Progress("收到设备连接请求，请在请求弹窗中处理。");
                    bool accept=await AskConnection(reply.Name,ct);
                    Progress(accept?"正在建立加密直连…":"正在拒绝连接…");
                    if(accept) await signaling.ApproveAsync(current.Ticket,await offerTask!,ct);
                    else
                    {
                        await signaling.DecideAsync(current.Ticket,false,ct);
                        current.OwnsTicket=false;
                        failure="已拒绝连接。";
                        return;
                    }
                }
                if(!host && reply.Phase=="approved" && reply.Sdp is { } offer)
                {
                    Progress("正在建立加密直连…");
                    current.Rtc.RemoteDescription(offer,true);
                    await signaling.AnswerAsync(current.Ticket,await current.Rtc.LocalDescriptionAsync(false,ct),ct);
                    current.OwnsTicket=false;
                    await Connect(current,reply.Name);
                    return;
                }
                if(host && reply.Phase=="answered" && reply.Sdp is { } answer)
                {
                    Progress("正在建立加密直连…");
                    current.Rtc.RemoteDescription(answer,false);
                    await Connect(current,reply.Name);
                    return;
                }
                if(reply.Revision is { } revision) after=revision;
                else await Task.Delay(1400,ct);
            }
            failure="配对已过期，请重新创建。";
        }
        catch(BrowserCodeNotFound) when (tryRoom && current is { Ticket:null,Canceled:false }) { fallbackRoom=true; }
        catch(Exception ex) when(Expected(ex))
        {
            if (host && (ex is HttpRequestException ||
                ex is OperationCanceledException { InnerException:TimeoutException } && current?.Lifetime.IsCancellationRequested==false))
                CloudStatus.Report(false);
            if(current?.SwitchOffline!=true)
                failure=ex switch
                {
                    HttpRequestException => CloudFailure("无法访问 Cloudflare 配对服务。"),
                    OperationCanceledException { InnerException: TimeoutException } when current?.Lifetime.IsCancellationRequested==false =>
                        CloudFailure("Cloudflare 配对服务响应超时。"),
                    _ => Message(ex)
                };
        }
        finally
        {
            if(current is not null)
            {
                await Finish(current,failure);
                if(offerTask is not null)
                {
                    try { await offerTask; }
                    catch(Exception ex) when(Expected(ex)) { /* The attempt has already ended. */ }
                }
                if(current.SwitchOffline && !current.Canceled && !closed && attempt is null && dialog is not null)
                    await ManualOffer(current.Target);
            }
            else if(!closed && failure is not null) Feedback(failure,true);
        }
        if (fallbackRoom && !closed && attempt is null)
        {
            DismissDialog();
            await StartRoom(shortCode);
        }
    }

    private void SwitchToOffline()
    {
        if(attempt is not { Ticket:null } current || current.Lifetime.IsCancellationRequested) return;
        current.SwitchOffline=true;
        Progress("正在切换到离线配对…");
        current.Lifetime.Cancel();
    }

    private async Task ManualOffer(Room? target=null)
    {
        Attempt? current=null;
        try
        {
            current=Begin(true);
            current.Target=target;
            current.Offline=true;
            var ct=current.Lifetime.Token;
            var sdp=await current.Rtc.LocalDescriptionAsync(true,ct);
            ct.ThrowIfCancellationRequested();
            current.Manual=new(1,"offer",Guid.NewGuid(),BrowserInvitation.NameFor(device.Text),
                DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),sdp);
            current.Lifetime.CancelAfter(TimeSpan.FromMinutes(5));
            var listener=await Task.Run(OfflineAnswerListener.TryStart,ct);
            if(ct.IsCancellationRequested)
            {
                listener?.Dispose();
                ct.ThrowIfCancellationRequested();
            }
            if (listener is not null)
            {
                current.Manual=current.Manual with { Direct=listener.Route };
                var receive=CancellationTokenSource.CreateLinkedTokenSource(ct);
                current.DirectReceive=receive;
                _=WatchOfflineAnswer(current,current.Manual,listener,receive);
            }
            ShowOffline(current.Manual,true);
            _=ExpireManual(current);
        }
        catch(Exception ex) when(Expected(ex))
        {
            if(current is not null) await Finish(current,Message(ex));
            else if(!closed) Feedback(Message(ex),true);
        }
    }

    private async Task ExpireManual(Attempt current)
    {
        try { await Task.Delay(Timeout.InfiniteTimeSpan,current.Lifetime.Token); }
        catch(OperationCanceledException)
        {
            if(attempt==current && current.Manual is not null)
                await Finish(current,"离线邀请已过期，请重新创建。");
        }
    }

    private async Task ApplyAnswer(string value)
    {
        var current=attempt;
        if(current?.Manual is not { } offer) return;
        BrowserInvitation answer;
        try
        {
            var parsed=PairingTarget.Parse(value);
            if(parsed.Link is not { } link) throw new FormatException("请粘贴对方发回的应答链接。");
            answer=BrowserInvitation.Parse(link);
            if(answer.Type!="answer" || offer.Id!=answer.Id)
                throw new FormatException("这不是当前邀请的应答。请对方重新复制应答链接。");
        }
        catch(FormatException ex) { Feedback(ex.Message,true); return; }

        string? failure=null;
        try
        {
            current.Manual=null;
            current.DirectReceive?.Cancel();
            await ConnectOfflineHost(current,answer);
        }
        catch(Exception ex) when(Expected(ex)) { failure=Message(ex); }
        finally { await Finish(current,failure); }
    }

    private async Task WatchOfflineAnswer(Attempt current,BrowserInvitation offer,OfflineAnswerListener listener,
        CancellationTokenSource receive)
    {
        using (listener)
        using (receive)
        {
            OfflineAnswerListener.OfflineAnswerRequest request;
            try { request=await listener.ReceiveAsync(offer,receive.Token); }
            catch(Exception ex) when(Expected(ex) || ex is SocketException) { return; }
            finally { current.DirectReceive=null; }
            using (request)
            {
                if(attempt!=current || current.Manual!=offer || receive.IsCancellationRequested) return;
                current.Manual=null; // The dispatcher gives either the manual or automatic answer the only slot.
                string? failure=null;
                try
                {
                    var token=current.Lifetime.Token;
                    Progress("收到设备连接请求，请在请求弹窗中处理。");
                    bool allow=await AskConnection(request.Answer.Name,token);
                    await request.RespondAsync(allow,token);
                    if(allow) await ConnectOfflineHost(current,request.Answer);
                    else failure="已拒绝连接。";
                }
                catch(Exception ex) when(Expected(ex)) { failure=Message(ex); }
                finally { await Finish(current,failure); }
            }
        }
    }

    private async Task ConnectOfflineHost(Attempt current,BrowserInvitation answer)
    {
        current.Lifetime.Token.ThrowIfCancellationRequested();
        Progress("正在建立加密直连…");
        current.Rtc.RemoteDescription(answer.Sdp,false);
        await Connect(current,answer.Name);
    }

    private async Task JoinOffline(BrowserInvitation invite,Room? group=null)
    {
        Attempt? current=null;
        string? failure=null;
        try
        {
            current=Begin(false);
            current.Target=group;
            current.Offline=true;
            var left=TimeSpan.FromMilliseconds(Math.Max(0,invite.Expires-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            current.Lifetime.CancelAfter(left);
            var token=current.Lifetime.Token;
            current.Rtc.RemoteDescription(invite.Sdp,true);
            var sdp=await current.Rtc.LocalDescriptionAsync(false,token);
            token.ThrowIfCancellationRequested();
            var answer=invite with { Type="answer",Name=BrowserInvitation.NameFor(device.Text),Sdp=sdp,Direct=null };
            OfflineAnswerResult result=OfflineAnswerResult.Unavailable;
            if(invite.Direct is not null)
            {
                Progress("正在尝试通过 IPv6 自动回传应答…");
                bool replying=true;
                try
                {
                    result=await OfflineAnswerListener.TrySendAsync(invite,answer,
                        () => _=main.Dispatcher.InvokeAsync(() =>
                        {
                            if(replying && attempt==current && !token.IsCancellationRequested)
                                Progress("应答已通过 IPv6 发回，等待邀请方允许连接…");
                        }),token);
                }
                finally { replying=false; }
            }
            token.ThrowIfCancellationRequested();
            if(result==OfflineAnswerResult.Rejected) throw new IOException("邀请方拒绝了连接。");
            if(result==OfflineAnswerResult.Accepted) Progress("正在建立加密直连…");
            else ShowOffline(answer,false,invite.Name, invite.Direct is not null);
            await Connect(current,invite.Name,result==OfflineAnswerResult.Accepted ? null : left);
        }
        catch(Exception ex) when(Expected(ex)) { failure=Message(ex); }
        finally
        {
            if(current is not null) await Finish(current,failure);
            else if(!closed && failure is not null) Feedback(failure,true);
        }
    }

    private async Task Connect(Attempt current,string? name,TimeSpan? wait=null,WorkspaceStreamTransport? bluetooth=null)
    {
        var token=current.Lifetime.Token;
        name=string.IsNullOrWhiteSpace(name) ? "对方设备" : name;
        var target=current.Target ?? CreateGroup();
        if (transfers.Connection is not null || sending is not null)
        {
            var member=new MeshMember(Guid.NewGuid().ToString("N"),name);
            var peer=MakeRoomPeer(target,member,cloud:false);
            peer.Rtc=bluetooth is null ? current.Rtc : null;
            try
            {
                if (bluetooth is null) await peer.Engine.AttachAsync(current.Rtc,token,wait);
                else await peer.Engine.AttachAsync(bluetooth,token);
                token.ThrowIfCancellationRequested();
                peer.Authenticated=current.SavedDevice;
                peer.State=bluetooth is not null ? "蓝牙传输" :
                    current.Rtc.AddressFamilyLabel() is { } route ? route+" 直连" : "已直连";
                if (!rooms.Contains(target)) rooms.Add(target);
                AddMember(target,peer);
                current.Attached=true;
                TrackGroupPeer(peer);
                room=target;
                RecordPairing(peer,current.SavedDevice?.Mailbox);
                _=LearnDeviceAsync(peer,current.SavedDevice);
                DismissDialog();
                Refresh();
                main.ShowWorkspaceAfterPairing();
                return;
            }
            catch { FinishPeer(peer,"连接未建立"); bluetooth?.Dispose(); throw; }
        }
        transfers.SetReceiveWorkspace(target.Files);
        try
        {
            if (bluetooth is null) await transfers.AttachAsync(current.Rtc,token,wait);
            else await transfers.AttachAsync(bluetooth,token);
            token.ThrowIfCancellationRequested();
        }
        catch { bluetooth?.Dispose(); throw; }
        current.Attached=true;
        knownNotice.Text="";
        string? family=bluetooth is null ? current.Rtc.AddressFamilyLabel() : null;
        peerName = name;
        // Saved-device signaling authenticates this WebRTC link against the saved key.
        TrackDirectDesktop(current.SavedDevice);
        if (transfers.Clipboard is { } live)
        {
            string source = peerName;
            live.Changed += () => main.Dispatcher.InvokeAsync(async () =>
            {
                if (closed) return;
                main.RefreshClipboardBinding();
                sendQueue.RemoveAll(job => job.Binding is not null && !transfers.CanSendClipboard(job.Binding));
                if (outgoing is { Binding: not null } job && !transfers.CanSendClipboard(job.Binding))
                {
                    if (sending is not null) sending.Cancel();
                    else
                    {
                        outgoing = null;
                        ReportSend(job,"abandoned","剪贴板绑定已解除，剪贴板内容未发送。");
                        Refresh();
                        await RunSending();
                    }
                }
            });
            live.Received += (revision,kind,bytes) => main.Dispatcher.InvokeAsync(
                () => main.ApplyBoundClipboard(live,revision,kind,bytes,source));
        }
        channel = bluetooth is not null ? "蓝牙 · 文件与剪贴板" :
            current.Nearby ? (family=="IPv6" ? "IPv6" : "局域网") + " · 加密直连" :
            family is null ? "WebRTC · 加密直连" : family + " · WebRTC 加密直连";
        if (!rooms.Contains(target)) rooms.Add(target);
        var primary=AddPrimaryPeer(peerName,target);
        primary.Desktop=desktopPeer;
        RecordPairing(primary,current.SavedDevice?.Mailbox);
        _=LearnDeviceAsync(primary,current.SavedDevice);
        Status($"已与「{peerName}」建立加密直连。");
        DismissDialog();
        Refresh();
        if (!current.KnownIncoming && !current.KnownAutomatic &&
            (current.SavedDevice is not null || !transfers.SupportsKnownDevices)) main.ShowWorkspaceAfterPairing();
    }

    private async Task Finish(Attempt current,string? failure)
    {
        if(attempt!=current) return;
        attempt=null;
        current.Lifetime.Cancel();
        current.Lifetime.Dispose();
        if(!current.Attached) current.DisposeRtc();
        if(!closed)
        {
            if (current.SavedDevice is not null && dialog is null && (current.Canceled || failure is not null))
                KnownStatus(current.Canceled?"已取消重连。":failure!);
            else if(current.Canceled || (failure is not null && dialog is null)) Status(current.Canceled?"配对已取消。":failure!);
            else if(failure is not null)
            {
                Status(failure);
                if (current.Nearby) ShowNearbyFailure(failure,current.Target);
                else ShowFailure(failure,current.Offline?"offline":dialogScene,current.Target);
            }
            Refresh();
        }
        if(current.OwnsTicket && current.Ticket is not null)
        {
            using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await signaling.CancelAsync(current.Ticket,ct.Token); }
            catch(Exception ex) when(Expected(ex)) { }
        }
    }

    internal void Stop()
    {
        if(attempt is { } current)
        {
            current.Canceled=true;
            current.Lifetime.Cancel();
        }
        else if(SinglePeer is { } peer) _=peer.Engine.DisconnectByChoiceAsync();
        else if(transfers.Peer is not null || sending is not null) _=transfers.DisconnectByChoiceAsync();
    }

    internal async Task ShareAsync(IReadOnlyList<Source> sources,object? expectedLink=null)
    {
        if (transfers.Peer is not { } peer || expectedLink is not null && !FileLinkLive(transfers,expectedLink)) return;
        try
        {
            var jobs = BuildShareJobs(sources,transfers,peer);
            if (sendQueue.Count + jobs.Count > 5000) throw new IOException("发送队列最多 5000 项。");
            if (sending is null && outgoing?.Activity is {Stage:"canceled"} previous && sendQueue.Count==0)
            {
                previous.Forget=null;
                previous.Controls(null);
                outgoing=null;
            }
            sendQueue.AddRange(jobs);
            ListQueued(jobs,sendQueue,peerName);
            UpdatePendingCount();
            if (outgoing is null) await RunSending();
        }
        catch (Exception ex) when (Expected(ex)) { if (!closed) main.ToastMessage(Message(ex)); }
    }

    private List<SendJob> BuildShareJobs(IReadOnlyList<Source> sources,BrowserTransfers engine,Guid peer)
    {
        bool supportsPaths = engine.SupportsPaths;
        var jobs = new List<SendJob>();
        foreach (var group in sources.GroupBy(source => source.Relative.Split('/')[0]))
        {
            bool folder = group.First().Relative.Contains('/');
            long total = group.Sum(source =>
            {
                ReceivePaths.CheckChain(source.Local);
                return new FileInfo(source.Local).Length;
            });
            bool large = BrowserTransfers.NeedsConsent(total);
            if (large && (!engine.SupportsControls || folder && !supportsPaths))
                throw new IOException("对方版本不支持大内容接收确认。文件已保存在本机工作区。");
            if (!supportsPaths && folder)
            {
                jobs.Add(new(peer,group.Key,async token =>
                {
                    var staged = cache.NewOutgoing(false,"文件夹.zip");
                    await Task.Run(() => ZipFolder(group,staged,token),token);
                    return await engine.PrepareAsync(staged,"file",group.Key + ".zip",token);
                }));
                continue;
            }
            BrowserFolder? batch = large && folder ? new(Guid.NewGuid(),total) : null;
            foreach (var source in group)
            {
                jobs.Add(new(peer,source.Relative,token =>
                {
                    ReceivePaths.CheckChain(source.Local);
                    return Task.FromResult(engine.Describe(source.Local,"file",Path.GetFileName(source.Local),token,source.Relative,batch));
                },batch,SourcePath:source.Local));
            }
        }
        return jobs;
    }

    internal Task ShareClipboardAsync(string kind, byte[] bytes, int consent) =>
        QueueClipboardAsync("clipboard-"+kind,kind == "text" ? "剪贴板文本.txt" : "剪贴板图片.png",consent,
            (path,token) => File.WriteAllBytesAsync(path,bytes,token));

    private async Task QueueClipboardAsync(string kind,string name,int consent,Func<string,CancellationToken,Task> stage,
        Action? onReady = null)
    {
        string label = kind == BrowserTransfers.ClipboardFilesKind ? "剪贴板文件" : "大剪贴板";
        var target = ClipboardRoomPeer;
        var engine = ClipboardEngine;
        if (engine.Peer is not { } peer || engine.ClipboardTransferToken(consent) is not { } binding ||
            !engine.CanSendClipboard(binding))
        { main.ToastMessage($"未能发送{label}，请检查剪贴板绑定和两端版本。"); return; }
        if (main.CacheCleaning) { main.ToastMessage($"正在清理缓存，请重新复制{label}。"); return; }
        if (target?.Upload is not null) { main.ToastMessage($"请先处理发给此设备的传输，再重新复制{label}。"); return; }
        if (sendQueue.Count >= 5000) { main.ToastMessage("发送队列已满，请稍后重新复制。"); return; }
        clipboardWrites++;
        try
        {
            var path = cache.NewOutgoing(true,kind == BrowserTransfers.ClipboardFilesKind ? "文件.clip" : name);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(engine.ConnectionClosed);
            try { await stage(path,stop.Token); }
            catch
            {
                try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            if (closed || engine != ClipboardEngine || engine.Clipboard?.CaptureConsent() != consent || !engine.CanSendClipboard(binding))
            { File.Delete(path); return; }
            if (target?.Upload is not null)
            {
                File.Delete(path);
                main.ToastMessage($"请先处理发给此设备的传输，再重新复制{label}。");
                return;
            }
            var job = new SendJob(peer,name,token => Task.FromResult(engine.Describe(path,kind,name,token,binding:binding)),Binding:binding);
            onReady?.Invoke();
            if (target is not null) { await StartRoomUpload(target,[job]); return; }
            sendQueue.Add(job);
            UpdatePendingCount();
            main.ToastMessage($"{label}已加入传输队列，等待对方接收。");
            if (outgoing is null) _ = RunSending();
        }
        catch (OperationCanceledException) { if (!closed) main.ToastMessage($"{label}发送已取消。"); }
        catch (Exception ex) when (Expected(ex)) { if (!closed) main.ToastMessage($"{label}未发送：{Message(ex)}"); }
        finally { clipboardWrites--; }
    }

    private static void ZipFolder(IEnumerable<Source> sources,string staged,CancellationToken token)
    {
        using var archive=ZipFile.Open(staged,ZipArchiveMode.Create);
        foreach(var source in sources)
        {
            token.ThrowIfCancellationRequested();
            ReceivePaths.CheckChain(source.Local);
            archive.CreateEntryFromFile(source.Local,source.Relative,CompressionLevel.Fastest);
        }
    }

    private void CancelOutgoing()
    {
        if (sending is not null) { sending.Cancel(); return; }
        if (outgoing is not { } job) return;
        if (job.Item is { } item && job.Attempted) transfers.CancelOutgoing(item);
        ReportSend(job,"canceled");
        Refresh();
    }

    private void SkipFolder(BrowserFolder? folder)
    {
        if (folder is null) return;
        RemoveQueued(sendQueue,folder);
    }

    private async Task RunSending()
    {
        if (closed || sending is not null || transfers.Peer is not { } peer || outgoing is { } held && held.Peer != peer) return;
        if (main.CacheCleaning)
        {
            main.ToastMessage("正在清理缓存。文件已保留在工作区，可重试发送。");
            return;
        }
        var disconnected = transfers.ConnectionClosed;
        while (!closed && !disconnected.IsCancellationRequested)
        {
            if (outgoing is null)
            {
                int next = sendQueue.FindIndex(job => job.Peer == peer);
                if (next < 0) break;
                outgoing = sendQueue[next];
                sendQueue.RemoveAt(next);
            }
            var job = outgoing;
            if (job.Binding is not null && !transfers.CanSendClipboard(job.Binding)) { outgoing = null; continue; }
            using var cancelToken = new CancellationTokenSource();
            using var pauseToken = new CancellationTokenSource();
            using var prep = CancellationTokenSource.CreateLinkedTokenSource(cancelToken.Token,pauseToken.Token,disconnected);
            sending=cancelToken;
            pausing=pauseToken;
            ReportSend(job,"preparing");
            try
            {
                job.Item ??= await job.Prepare(prep.Token);
                var retrying = job.Attempted;
                job.Attempted=true;
                await transfers.SendAsync(job.Item,retrying,cancelToken.Token,pauseToken.Token);
                outgoing=null;
                ReportSend(job,"done");
            }
            catch (BrowserTransferDeclined ex)
            {
                SkipFolder(job.Group);
                outgoing=null;
                ReportSend(job,"skipped",ex.Message);
            }
            catch (Exception ex) when (Expected(ex))
            {
                sendStage=ex is BrowserTransferStopped stopped ? stopped.Status :
                    disconnected.IsCancellationRequested ? "interrupted" : cancelToken.IsCancellationRequested ? "canceled" :
                    pauseToken.IsCancellationRequested ? "paused" : "interrupted";
                if (job.Binding is not null && !transfers.CanSendClipboard(job.Binding)) outgoing = null;
                ReportSend(job,outgoing is null ? "abandoned" : sendStage,
                    ex is OperationCanceledException ? (sendStage=="interrupted" ? "连接已断开。" : "") : Message(ex));
            }
            finally
            {
                sending=pausing=null;
                if (!closed) UpdateSendControls();
            }
            bool resume = resumeRequested && sendStage is "paused" or "interrupted" or "canceled";
            resumeRequested=false;
            if (outgoing is not null && !resume) break;
        }
    }

    private BrowserTransfers Receiver(BrowserIncoming row) => roomOffers.TryGetValue(row,out var source) ? source.Engine : transfers;
    private void PaintIncoming(BrowserIncoming row)
    {
        var engine = Receiver(row);
        if (row.Status == "waiting" && engine.Peer == row.Peer)
        {
            if (!receiveRequests.ContainsKey(row))
            {
                string peer = roomOffers.TryGetValue(row,out var roomSource) ? roomSource.Name : peerName;
                bool folder = row.Group is not null;
                string name = folder ? row.Relative!.Split('/')[0] : row.Relative ?? row.Name;
                string sender = string.IsNullOrWhiteSpace(peer) ? "对方设备" : peer;
                string payload = row.Kind switch
                { "file" => folder ? "文件夹" : "文件", BrowserTransfers.ClipboardFilesKind => "剪贴板文件", _ => "剪贴板内容" };
                string size = FileSize.Format(row.Group?.Size ?? row.Size);
                bool fileClipboard = row.Kind == BrowserTransfers.ClipboardFilesKind;
                receiveRequests[row] = main.Requests.ShowOffer($"接收{payload}请求",
                    $"「{sender}」发来{payload}：{name} · {size}。" +
                        (fileClipboard ? " 接收后到目标文件夹按 Ctrl+V 粘贴。" : ""),
                    folder ? "接收文件夹" : fileClipboard ? "接收并复制" : "接收",
                    allow => RespondToTransfer(row,allow));
            }
        }
        else if (receiveRequests.Remove(row,out var request)) request.Dispose();
        if (row.Kind == BrowserTransfers.ClipboardFilesKind) TrackClipboardFileOffer(row);
        ReportIncoming(row,engine);
    }
    private Task Decide(BrowserIncoming row,bool accept) => RunReceiveAction(() => Receiver(row).DecideAsync(row,accept));
    private Task RespondToTransfer(BrowserIncoming row,bool accept)
    {
        var engine = Receiver(row);
        if (accept && row.Status == "waiting" && row.Kind == BrowserTransfers.ClipboardFilesKind &&
            engine.Clipboard is { } live && live == ClipboardBinding && live.CaptureConsent() is { } consent)
            filePasteOnArrival[row] = (live,consent,ClipboardBridge.Sequence);
        return RunReceiveAction(() => engine.DecideAsync(row,accept,onlyWaiting:true));
    }
    private async Task RunReceiveAction(Func<Task> action)
    {
        try { await action(); }
        catch(Exception ex) when(Expected(ex)) { main.ToastMessage(Message(ex)); }
    }
    private void Save(BrowserIncoming row)
    {
        if(main.CacheCleaning) { main.ToastMessage("正在清理缓存，请稍后再保存。"); return; }
        var picker=new SaveFileDialog { FileName=row.Kind=="text" ? row.Name+".txt" : row.Name, OverwritePrompt=true,
            InitialDirectory = main.ReceiveDirectory };
        saving=true;
        try
        {
            if(picker.ShowDialog(main)==true)
            {
                if(cache.Contains(picker.FileName)) throw new IOException("请将文件保存到 CampusLink 缓存区以外。");
                File.Copy(row.Path,picker.FileName,true);
                main.RecordReceived(row.Id,picker.FileName,row.Size);
                main.ToastMessage("文件已保存。");
            }
        }
        catch(Exception ex) when(Expected(ex)) { main.ToastMessage(Message(ex)); }
        finally { saving=false; }
    }
    private void Copy(BrowserIncoming row)
    {
        if(main.CacheCleaning) { main.ToastMessage("正在清理缓存，请稍后再复制。"); return; }
        try
        {
            var data=new DataObject();
            if(row.Kind=="text")
            {
                string value=File.ReadAllText(row.Path);
                if(value.Length==0) return;
                // Explicit transfers can still contain a pairing link or short code.
                if(WebInvitationLink.MayContainInvite(value) || ClipboardBridge.IsShortCode(value))
                {
                    main.CopyPrivate(value,"已复制跨平台剪贴板文本。");
                    return;
                }
                data.SetText(value);
            }
            else
            {
                using var image=File.OpenRead(row.Path);
                Span<byte> header=stackalloc byte[24];
                image.ReadExactly(header);
                if(!header[..8].SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
                    !header[12..16].SequenceEqual("IHDR"u8) ||
                    (long)BinaryPrimitives.ReadInt32BigEndian(header[16..20])*BinaryPrimitives.ReadInt32BigEndian(header[20..24]) is <=0 or >16_000_000)
                    throw new IOException("这不是可复制的 PNG 图片，或其尺寸超限。");
                image.Position=0;
                var frame=new PngBitmapDecoder(image,BitmapCreateOptions.None,BitmapCacheOption.OnLoad).Frames[0];
                if((long)frame.PixelWidth*frame.PixelHeight>16_000_000) throw new IOException("图片超过可复制的像素限制。可保存文件。");
                data.SetImage(frame);
            }
            Clipboard.SetDataObject(ClipboardBridge.MarkLocalCopy(data,includeInHistory:true),true);
            main.ToastMessage(row.Kind=="text" ? "已复制跨平台剪贴板文本。" : "已复制图片。");
        }
        catch(Exception ex) when(Expected(ex)) { main.ToastMessage(Message(ex)); }
    }

    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidOperationException or OperationCanceledException or ArgumentException or FormatException or JsonException or
        HttpRequestException or ExternalException or DllNotFoundException or NotSupportedException or TypeInitializationException;
    private static string Message(Exception ex) => ex is OperationCanceledException ? "连接超时，请确认两台设备都在线，或让它们接入同一个 Wi-Fi。" :
        ex is HttpRequestException ? "无法访问云配对服务，可改用离线配对。" :
        ex is DllNotFoundException or TypeInitializationException ? "无法启动原生 WebRTC。请重新安装当前版本。" : ex.Message;

    public void Dispose()
    {
        if (closed) return;
        closed=true; knownLifetime.Cancel(); directSignal?.Dispose(); nearbyDiscovery?.Cancel(); desktop.Dispose();
        CloudStatus.Dispose();
        foreach (var group in rooms.ToArray()) LeaveRoom(group);
        foreach (var group in retiredRooms.ToArray()) ReleaseRetiredIfEmpty(group);
        DismissDialog(); sending?.Cancel(); attempt?.Lifetime.Cancel();
        foreach (var request in receiveRequests.Values) request.Dispose();
        receiveRequests.Clear();
        transfers.Dispose();
    }

    internal async Task<TransferCache.Cleanup> CleanCacheAsync(DateTime? cutoff)
    {
        var roots = cache.Roots();
        var result = await Task.Run(() => transfers.CleanCacheAsync(active =>
        {
            var current = TransferCache.Clean(roots, cutoff, active);
            var legacy = TransferCache.Clean([cache.LegacyWebRoot], cutoff, null, legacy:true);
            current.Deleted.UnionWith(legacy.Deleted);
            return new TransferCache.Cleanup(current.Deleted, current.Failed + legacy.Failed);
        }));
        if (outgoing?.Item is { } retained && result.Deleted.Contains(retained.Path))
        {
            ReportSend(outgoing,"abandoned","发送缓存已清理。需要重试时，请重新选择源内容。");
            outgoing=null;
        }
        if (!closed) Refresh();
        return result;
    }
}
