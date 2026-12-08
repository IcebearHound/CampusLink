using System.Net;
using System.Net.Http;
using Microsoft.Win32;
using System.Windows.Automation;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private readonly MeshPairing meshApi = new(new Uri(BrowserPairing.DefaultService));
    private readonly TextBox roomInput = new() { MaxLength=512,MinWidth=180 };
    private readonly StackPanel roomPanel = new(), roomMembers = new(), roomInvite = new();
    private readonly TextBlock roomNotice = new() { TextWrapping=TextWrapping.Wrap };
    private readonly Dictionary<BrowserIncoming,(BrowserTransfers Engine,string Name)> roomOffers = [];
    private Room? room;
    private CancellationTokenSource? roomSendCancellation;
    private bool roomSending => roomSendCancellation is not null;
    private sealed class Room
    {
        public readonly CancellationTokenSource Lifetime = new();
        public readonly Dictionary<string,RoomPeer> Peers = [];
        public MeshTicket? Ticket;
        public bool Active, InviteShown;
        public string? Signature;
    }
    private sealed class RoomPeer(MeshMember member, BrowserTransfers engine)
    {
        public readonly MeshMember Member = member;
        public readonly BrowserTransfers Engine = engine;
        public readonly TaskCompletionSource<string> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Lifetime = new();
        public bool Started, Ended;
        public BrowserRtc? Rtc;
        public string State = "正在直连";
    }
    private bool RoomConnected => room?.Peers.Values.Any(p=>!p.Ended && p.Engine.Peer is not null)==true;
    internal bool InRoom => room is not null;
    internal object? RoomIdentity => room;
    private IEnumerable<RoomPeer> ReadyRoomPeers => room?.Peers.Values.Where(p=>!p.Ended && p.Engine.Peer is not null) ?? [];

    private void AddRoomControls(Panel choicesPanel,Panel pairCard)
    {
        Caption(choicesPanel,"多设备房间 · 任意两台设备可直接互传");
        var bar=Actions(choicesPanel);
        AutomationProperties.SetName(roomInput,"房间码或房间链接");
        roomInput.Margin=new(0,0,6,4);
        bar.Children.Add(roomInput);
        Button(bar,"加入房间",JoinRoom,"enter");
        Button(bar,"创建房间",()=>StartRoom(null),"qr");
        pairCard.Children.Add(roomPanel);
        roomPanel.Children.Add(MainWindow.CardHeading("多设备房间","link"));
        roomPanel.Children.Add(roomNotice);
        roomPanel.Children.Add(roomInvite);
        roomPanel.Children.Add(roomMembers);
        var buttons=Actions(roomPanel);
        Button(buttons,"发送文件…",PickRoomFiles,"file");
        Button(buttons,"离开房间",LeaveRoom,"close");
        Show(roomPanel,false);
    }

    private async Task JoinRoom()
    {
        var value=roomInput.Text.Trim();
        if (Uri.TryCreate(value,UriKind.Absolute,out var link) && link.Fragment.StartsWith("#room=",StringComparison.Ordinal)) value=link.Fragment[6..];
        try { await StartRoom(PairingTarget.NormalizeCode(value)); }
        catch (FormatException) { main.ToastMessage("请输入 8 位房间码，或粘贴房间邀请链接。"); }
    }

    private async Task StartRoom(string? code)
    {
        if (SessionBusy) return;
        var current=room=new Room();
        var ct=current.Lifetime.Token;
        roomNotice.Text="正在连接房间服务…";
        roomMembers.Children.Clear();
        roomInvite.Children.Clear();
        Refresh();
        try
        {
            current.Ticket=await meshApi.StartAsync(BrowserInvitation.NameFor(device.Text),code,ct);
            if (room!=current) { await ReleaseRoom(current); return; }
            var ticket=current.Ticket;
            int revision=-1;
            while (room==current)
            {
                MeshSnapshot snapshot;
                try { snapshot=await meshApi.StatusAsync(ticket,revision,ct); }
                catch (MeshRequestException ex) when (ex.Status==HttpStatusCode.NotFound)
                {
                    if (!current.Active) throw new IOException("房主拒绝了请求，或邀请已失效。");
                    roomNotice.Text="邀请服务已结束，已建立的直连仍可传输。";
                    roomInvite.Children.Clear();
                    return;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is HttpRequestException or OperationCanceledException ||
                     ex is MeshRequestException {Status:HttpStatusCode.TooManyRequests or >=HttpStatusCode.InternalServerError}))
                {
                    roomNotice.Text="暂时无法更新房间，仍可使用已建立的直连。";
                    await Task.Delay(2000,ct);
                    continue;
                }
                if (room!=current) return;
                revision=snapshot.Revision;
                current.Active=snapshot.State=="active";
                roomNotice.Text=!current.Active ? "等待房主允许…" :
                    snapshot.Peers.Length==0 ? "等待其他设备加入。" : "设备间直传；可单发或发给全部已直连设备。";
                if (ticket.Owner && snapshot.Inviting && !current.InviteShown) ShowRoomInvite(current);
                if (!snapshot.Inviting) roomInvite.Children.Clear();
                var ids=snapshot.Peers.Select(p=>p.Id).ToHashSet();
                foreach (var p in current.Peers.Values.Where(p=>!ids.Contains(p.Member.Id)).ToArray())
                {
                    current.Peers.Remove(p.Member.Id);
                    FinishPeer(p,"已离开");
                }
                foreach (var member in snapshot.Peers)
                {
                    bool dial=string.CompareOrdinal(ticket.Id,member.Id)<0;
                    if (!current.Peers.TryGetValue(member.Id,out var p))
                    {
                        // Room transfers are opt-in, even when the one-to-one workspace auto-receives.
                        var engine=new BrowserTransfers(cache.LegacyWebRoot,
                            kind=>TransferCache.NewPayload(cache.Root(kind!="file"),TransferCache.PartialName),
                            main.SharedFiles,autoAccept:false,clipboardEnabled:false);
                        p=new RoomPeer(member,engine);
                        var owner=p;
                        engine.IncomingChanged+=row=>main.Dispatcher.InvokeAsync(()=>{
                            if (closed) return;
                            roomOffers[row]=(engine,member.Name);
                            PaintIncoming(row);
                            Refresh();
                        });
                        engine.Disconnected+=()=>main.Dispatcher.InvokeAsync(()=>{
                            if (room==current && !closed) { FinishPeer(owner,"连接已断开"); RenderRoomMembers(current); }
                        });
                        current.Peers.Add(member.Id,p);
                    }
                    if (member.Answer is { } answer) p.Answer.TrySetResult(answer);
                    if (!p.Started && (dial || member.Offer is not null))
                    {
                        p.Started=true;
                        _=LinkRoomPeer(current,p,dial,member.Offer);
                    }
                }
                if (current.Signature!=string.Join(",",snapshot.Pending.Select(p=>p.Id)))
                {
                    current.Signature=string.Join(",",snapshot.Pending.Select(p=>p.Id));
                    roomPending=snapshot.Pending;
                }
                RenderRoomMembers(current);
            }
        }
        catch (Exception ex) when (Expected(ex))
        {
            if (room==current) { LeaveRoom(); main.ToastMessage(Message(ex)); }
        }
    }

    private MeshMember[] roomPending=[];
    private string? paintedRoom;
    private void RenderRoomMembers(Room current)
    {
        var signature=string.Join("|",roomPending.Select(p=>p.Id).Concat(current.Peers.Values.Select(p=>p.Member.Id+p.State)));
        if (signature!=paintedRoom)
        {
            paintedRoom=signature;
            roomMembers.Children.Clear();
            foreach (var request in roomPending)
            {
                Caption(roomMembers,request.Name+" · 请求加入");
                var actions=Actions(roomMembers);
                Button(actions,"允许加入",()=>DecideRoom(current,request.Id,true),"check");
                Button(actions,"拒绝",()=>DecideRoom(current,request.Id,false));
            }
            foreach (var p in current.Peers.Values) Caption(roomMembers,p.Member.Name+" · "+p.State);
        }
        Refresh();
    }
    private async Task DecideRoom(Room current,string id,bool allow)
    {
        try { await meshApi.DecideAsync(current.Ticket!,id,allow,current.Lifetime.Token); }
        catch (Exception ex) when (Expected(ex)) { if (!closed && room==current) main.ToastMessage(Message(ex)); }
    }

    private void ShowRoomInvite(Room current)
    {
        current.InviteShown=true;
        var code=current.Ticket!.Code;
        var link=WebInvitationLink.Workspace+"#room="+code;
        var bar=Actions(roomInvite);
        var qr=new Image { Width=112,Height=112,Source=RenderQr(link),Margin=new(0,0,12,0) };
        AutomationProperties.SetName(qr,"房间邀请二维码");
        bar.Children.Add(qr);
        var details=new StackPanel();
        bar.Children.Add(details);
        Caption(details,"房间码 · 10 分钟内可加入");
        details.Children.Add(new TextBlock { Text=code,FontSize=22,FontWeight=FontWeights.SemiBold });
        Button(Actions(details),"复制房间链接",()=>main.CopyPrivate(link,"已复制房间链接。"),"copy");
    }

    private async Task LinkRoomPeer(Room current,RoomPeer p,bool dial,string? offer)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(current.Lifetime.Token,p.Lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(42));
        var ct=timeout.Token;
        try
        {
            var rtc=p.Rtc=new BrowserRtc(dial);
            await meshApi.ConnectPeerAsync(current.Ticket!,p.Member.Id,rtc,offer,p.Answer.Task,ct);
            await p.Engine.AttachAsync(rtc,ct);
            if (p.Ended || room!=current) return;
            var family=rtc.AddressFamilyLabel();
            p.State=family is null ? "已直连" : family+" 直连";
        }
        catch (Exception ex) when (Expected(ex) || ex is TimeoutException)
        { FinishPeer(p,"无法直连"); }
        if (room==current && !closed) RenderRoomMembers(current);
    }
    private static void FinishPeer(RoomPeer p,string state)
    {
        if (p.Ended) return;
        p.Ended=true;
        p.State=state;
        p.Lifetime.Cancel();
        p.Rtc?.Dispose();
        p.Engine.Dispose();
        p.Lifetime.Dispose();
    }
    private void LeaveRoom()
    {
        if (room is not { } current) return;
        room=null;
        current.Lifetime.Cancel();
        foreach (var p in current.Peers.Values) FinishPeer(p,"已离开");
        current.Lifetime.Dispose();
        roomPending=[];
        paintedRoom=null;
        _=ReleaseRoom(current);
        if (!closed) Refresh();
    }
    private async Task ReleaseRoom(Room current)
    {
        if (current.Ticket is not { } ticket) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await meshApi.LeaveAsync(ticket,timeout.Token); }
        catch (Exception ex) when (Expected(ex)) { }
    }

    private async Task PickRoomFiles()
    {
        if (!RoomConnected) { main.ToastMessage("还没有可发送的直连设备。"); return; }
        var dialog=new OpenFileDialog { Title="选择要发送到房间的文件",Multiselect=true };
        if (dialog.ShowDialog(main)==true) await SendToRoom(dialog.FileNames.Select(p=>new Source(p,Path.GetFileName(p))).ToArray());
    }

    internal async Task SendToRoom(IReadOnlyList<Source> sources,Window? owner=null)
    {
        if (room is not { } current || roomSending || !RoomConnected) return;
        // Snapshot device identities before the modal is shown. Never broaden a
        // chosen recipient if a new device joins while the dialog is open.
        var peers=ReadyRoomPeers.ToArray();
        var recipients=new ComboBox { Margin=new(0,12,0,8), MinWidth=250 };
        AutomationProperties.SetName(recipients,"发送给");
        recipients.Items.Add("选择接收设备");
        recipients.Items.Add($"发给全部已直连设备（{peers.Length} 台）");
        foreach (var p in peers) recipients.Items.Add(p.Member.Name);
        recipients.SelectedIndex=0;
        var body=new StackPanel { Margin=new(20) };
        Caption(body,sources.Count==1 ? sources[0].Relative : $"{sources.Count} 个文件");
        body.Children.Add(recipients);
        var picker=new Window { Owner=owner ?? main, Title="发送文件", Content=body, Width=390, SizeToContent=SizeToContent.Height,
            ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.CenterOwner, ResizeMode=ResizeMode.NoResize };
        picker.SetResourceReference(Window.BackgroundProperty,"Panel");
        picker.SetResourceReference(Window.ForegroundProperty,"Ink");
        var actions=Actions(body);
        Button(actions,"取消",()=>picker.DialogResult=false);
        var send=Button(actions,"发送",()=>picker.DialogResult=true,"transfer");
        send.IsDefault=true;
        send.IsEnabled=false;
        recipients.SelectionChanged+=(_,_)=>send.IsEnabled=recipients.SelectedIndex>0;
        if (picker.ShowDialog()!=true || room!=current) return;
        var targets=recipients.SelectedIndex==1 ? peers : [peers[recipients.SelectedIndex-2]];
        if (main.CacheCleaning || roomSending) { main.ToastMessage("文件尚未发送，请稍后重试。"); return; }
        using var cancelRoomSend=CancellationTokenSource.CreateLinkedTokenSource(current.Lifetime.Token);
        var ct=cancelRoomSend.Token;
        roomSendCancellation=cancelRoomSend;
        var results=new Dictionary<RoomPeer,string>();
        void Record(RoomPeer p,string value) {
            results[p]=value;
            sent.Text=string.Join(Environment.NewLine,targets.Where(results.ContainsKey).Select(t=>t.Member.Name+" · "+results[t]));
        }
        Refresh();
        try
        {
            await Task.WhenAll(targets.Select(async peer=>{
                Record(peer,"正在发送");
                try
                {
                    int accepted=0, skipped=0;
                    foreach (var source in sources)
                    {
                        ReceivePaths.CheckChain(source.Local);
                        var item=await peer.Engine.PrepareAsync(source.Local,"file",Path.GetFileName(source.Local),ct,source.Relative);
                        try { await peer.Engine.SendAsync(item,false,ct); accepted++; }
                        catch (BrowserTransferDeclined) { skipped++; }
                    }
                    Record(peer,skipped==0 ? "已发送" : $"已发送 {accepted} 项 · 跳过 {skipped} 项");
                }
                catch (Exception ex) when (Expected(ex)) { Record(peer,ct.IsCancellationRequested ? "发送已取消" : Message(ex)); }
            }));
        }
        finally { roomSendCancellation=null; if (!closed) Refresh(); }
    }
}
