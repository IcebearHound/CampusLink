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
    private readonly StackPanel roomOutgoingList = new();
    private bool roomSending => room?.Peers.Values.Any(p => p.Upload?.Cancel is not null) == true;
    private sealed class RoomUpload(List<SendJob> jobs,TextBlock status,WrapPanel actions)
    {
        public readonly List<SendJob> Jobs = jobs;
        public readonly TextBlock Status = status;
        public readonly WrapPanel Actions = actions;
        public CancellationTokenSource? Cancel, Pause;
        public string Stage = "preparing";
        public bool ResumeRequested;
    }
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
        public RoomUpload? Upload;
        public RemoteDesktop.Peer? Desktop;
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
                            main.SharedFiles,autoAccept:false,clipboardEnabled:false,desktopClipboardOnly:true);
                        p=new RoomPeer(member,engine);
                        var owner=p;
                        engine.IncomingChanged+=row=>main.Dispatcher.InvokeAsync(()=>{
                            if (closed) return;
                            roomOffers[row]=(engine,member.Name);
                            PaintIncoming(row);
                            Refresh();
                        });
                        engine.SentStage+=(row,stage)=>main.Dispatcher.InvokeAsync(()=>{
                            if (closed || owner.Upload is not { Cancel:not null } upload || upload.Jobs.FirstOrDefault()?.Item?.Id!=row.Id) return;
                            PaintRoomUpload(owner,upload,stage,(stage=="offered" ? "等待对方接收" : "等待对方校验")+" · "+(row.Relative ?? row.Name));
                        });
                        engine.SentProgress+=(row,count)=>main.Dispatcher.InvokeAsync(()=>{
                            if (closed || owner.Upload is not { Cancel:not null } upload || upload.Jobs.FirstOrDefault()?.Item?.Id!=row.Id) return;
                            PaintRoomUpload(owner,upload,"sending",$"发送中 · {row.Relative ?? row.Name} · {FileSize.Format(count)} / {FileSize.Format(row.Size)}");
                        });
                        engine.ResumeRequested+=id=>main.Dispatcher.InvokeAsync(async ()=>{
                            if (closed || owner.Ended || owner.Upload is not { } upload || upload.Jobs.FirstOrDefault()?.Item?.Id!=id) return;
                            if (upload.Cancel is null) await RunRoomUpload(owner,upload);
                            else upload.ResumeRequested=true;
                        });
                        engine.OutgoingCanceled+=id=>main.Dispatcher.InvokeAsync(()=>{
                            if (closed || owner.Upload is not { Cancel:null } upload || upload.Jobs.FirstOrDefault()?.Item?.Id!=id) return;
                            PaintRoomUpload(owner,upload,"canceled","对方取消了接收。");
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
            var rtc=p.Rtc=new BrowserRtc(dial,desktopEnabled:true);
            await meshApi.ConnectPeerAsync(current.Ticket!,p.Member.Id,rtc,offer,p.Answer.Task,ct);
            await p.Engine.AttachAsync(rtc,ct);
            if (p.Ended || room!=current) return;
            if (p.Engine.Clipboard is { } live)
            {
                live.Changed += () => main.Dispatcher.InvokeAsync(() =>
                {
                    if (closed) return;
                    if (p.Upload is { } upload && upload.Jobs.FirstOrDefault()?.Binding is { } binding &&
                        !p.Engine.CanSendClipboard(binding))
                    {
                        upload.Cancel?.Cancel();
                        CancelRoomUpload(p,upload);
                        p.Upload = null;
                        PaintRoomUpload(p,upload,"abandoned","剪贴板绑定已解除，大剪贴板未发送。");
                    }
                    main.RefreshClipboardBinding();
                });
                live.Received += (revision,kind,bytes) => main.Dispatcher.InvokeAsync(
                    () => main.ApplyBoundClipboard(live,revision,kind,bytes,p.Member.Name));
            }
            p.Desktop=desktop.Track(p.Engine.Desktop,p.Member.Name,p.Engine.Clipboard);
            var family=rtc.AddressFamilyLabel();
            p.State=family is null ? "已直连" : family+" 直连";
        }
        catch (Exception ex) when (Expected(ex) || ex is TimeoutException)
        { FinishPeer(p,"无法直连"); }
        if (room==current && !closed) RenderRoomMembers(current);
    }
    private void FinishPeer(RoomPeer p,string state)
    {
        if (p.Ended) return;
        p.Ended=true;
        p.State=state;
        if (p.Upload is { Cancel:null } upload)
        {
            PaintRoomUpload(p,upload,"interrupted",state);
            p.Upload=null;
        }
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
        if (room is not { } current || !RoomConnected) return;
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
        if (main.CacheCleaning) { main.ToastMessage("文件尚未发送，请稍后重试。"); return; }
        var errors = new List<string>();
        await Task.WhenAll(targets.Select(async peer =>
        {
            if (peer.Upload is not null) { errors.Add(peer.Member.Name+"：请先处理原来的发送。"); return; }
            if (peer.Ended || peer.Engine.Peer is not { } peerId) { errors.Add(peer.Member.Name+"：设备已断开。"); return; }
            List<SendJob> jobs;
            try { jobs=BuildShareJobs(sources,peer.Engine,peerId); }
            catch (Exception ex) when (Expected(ex)) { errors.Add(peer.Member.Name+"："+Message(ex)); return; }
            if (jobs.Count > 5000) { errors.Add(peer.Member.Name+"：一次最多发送 5000 项。"); return; }
            await StartRoomUpload(peer,jobs);
        }));
        if (errors.Count != 0 && !closed) main.ToastMessage(string.Join("；",errors));
    }

    private Task StartRoomUpload(RoomPeer peer,List<SendJob> jobs)
    {
        var pane = new StackPanel();
        var border=new Border { Child=pane, Margin=new(0,8,0,0) };
        border.SetResourceReference(FrameworkElement.StyleProperty,"WorkspaceState");
        var status = new TextBlock { TextWrapping=TextWrapping.Wrap };
        pane.Children.Add(status);
        var upload=peer.Upload=new(jobs,status,Actions(pane));
        roomOutgoingList.Children.Add(border);
        return RunRoomUpload(peer,upload);
    }

    private void PaintRoomUpload(RoomPeer peer,RoomUpload upload,string stage,string detail)
    {
        upload.Stage=stage;
        if (closed) return;
        upload.Status.Text=peer.Member.Name+" · "+detail;
        var key=(stage,peer.Ended,upload.Cancel is not null);
        if (Equals(upload.Actions.Tag,key)) return;
        upload.Actions.Tag=key;
        upload.Actions.Children.Clear();
        if (peer.Ended) return;
        if (upload.Cancel is not null)
        {
            if (stage=="checking") return;
            Button(upload.Actions,"暂停发送",()=>upload.Pause?.Cancel());
            Button(upload.Actions,"取消发送",()=>upload.Cancel?.Cancel(),"close");
        }
        else if (stage is "paused" or "interrupted" or "canceled")
        {
            if (stage!="canceled" || peer.Engine.SupportsControls)
                Button(upload.Actions,stage=="paused" ? "继续发送" : "重试发送",()=>RunRoomUpload(peer,upload),"history");
            if (stage!="canceled") Button(upload.Actions,"取消发送",()=>{
                CancelRoomUpload(peer,upload);
                PaintRoomUpload(peer,upload,"canceled","已取消发送");
            },"close");
            Button(upload.Actions,"放弃此次发送",()=>{
                CancelRoomUpload(peer,upload);
                peer.Upload=null;
                PaintRoomUpload(peer,upload,"abandoned","已放弃发送");
            });
        }
    }

    private static void CancelRoomUpload(RoomPeer peer,RoomUpload upload)
    {
        if (upload.Jobs.FirstOrDefault()?.Item is { } item) peer.Engine.CancelOutgoing(item);
    }

    private async Task RunRoomUpload(RoomPeer peer,RoomUpload upload)
    {
        if (peer.Ended || closed || upload.Cancel is not null || peer.Upload!=upload) return;
        var disconnected=peer.Engine.ConnectionClosed;
        while (!closed && !peer.Ended && !disconnected.IsCancellationRequested && upload.Jobs.FirstOrDefault() is { } job)
        {
            using var cancel=new CancellationTokenSource();
            using var pause=new CancellationTokenSource();
            using var prep=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token,pause.Token,disconnected);
            upload.Cancel=cancel;
            upload.Pause=pause;
            string stage="done", message="已发送 · "+job.Name;
            PaintRoomUpload(peer,upload,"preparing","正在准备 · "+job.Name);
            Refresh();
            try
            {
                job.Item ??= await job.Prepare(prep.Token);
                var retrying=job.Attempted;
                job.Attempted=true;
                await peer.Engine.SendAsync(job.Item,retrying,cancel.Token,pause.Token);
                upload.Jobs.RemoveAt(0);
            }
            catch (BrowserTransferDeclined)
            {
                upload.Jobs.RemoveAt(0);
                if (job.Group is not null) upload.Jobs.RemoveAll(next=>next.Group==job.Group);
                message="对方拒绝了接收 · "+job.Name;
            }
            catch (Exception ex) when (Expected(ex))
            {
                stage=ex is BrowserTransferStopped stopped ? stopped.Status :
                    disconnected.IsCancellationRequested ? "interrupted" : cancel.IsCancellationRequested ? "canceled" :
                    pause.IsCancellationRequested ? "paused" : "interrupted";
                message=(ex is OperationCanceledException ? stage switch
                    { "paused"=>"已暂停发送", "canceled"=>"已取消发送", _=>"连接已断开" } : Message(ex))+" · "+job.Name;
            }
            finally { upload.Cancel=upload.Pause=null; }
            if (peer.Upload!=upload) return;
            PaintRoomUpload(peer,upload,stage,message);
            if (!closed) Refresh();
            bool resume=upload.ResumeRequested;
            upload.ResumeRequested=false;
            if (stage!="done" && !resume && !peer.Ended && !disconnected.IsCancellationRequested) return;
        }
        if (peer.Upload==upload) peer.Upload=null;
    }
}
