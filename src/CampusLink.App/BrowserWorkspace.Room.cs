using System.Net;
using System.Net.Http;
using Microsoft.Win32;
using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private readonly MeshPairing meshApi;
    private readonly StackPanel roomPanel = new(), roomMembers = new(), roomInvite = new();
    private readonly TextBlock roomNotice = new() { TextWrapping=TextWrapping.Wrap };
    private readonly TextBlock roomHeading = new() { FontWeight=FontWeights.SemiBold,FontSize=17 };
    private readonly ComboBox groupSelect = new() { MinWidth=126,MaxWidth=188,Margin=new(0,4,0,8),HorizontalAlignment=HorizontalAlignment.Left };
    private Button roomSend = null!, editGroupsButton = null!;
    private Border groupSurface = null!;
    private readonly Dictionary<BrowserIncoming,(BrowserTransfers Engine,string Name)> roomOffers = [];
    private readonly List<Room> rooms = [];
    private readonly HashSet<Room> retiredRooms = [];
    private Room? room;
    private Room? primaryRoom;
    private bool updatingGroups;
    private (Room Room, string Label)[] groupOptions = [];
    private string? paintedInvite, paintedRoom;
    private sealed class RoomUpload(List<SendJob> jobs)
    {
        public readonly List<SendJob> Jobs = jobs;
        public SendJob? Current;
        public CancellationTokenSource? Cancel, Pause;
        public bool ResumeRequested;
    }
    private sealed class Room(string folder, Guid id, string? joinCode = null)
    {
        public string Name => CustomName ?? FirstDevice ?? "新设备组";
        public string? CustomName, FirstDevice;
        public readonly Guid Id = id;
        public readonly WorkspaceFiles Files = new(Path.Combine(folder,id.ToString("N")));
        // Signaling peers stay with their original room. The ordered local list can be edited.
        public readonly List<RoomPeer> Members = [];
        public readonly List<GroupPairing> Pairings = [];
        public bool Retired, Trusted;
        public bool Starting;
        public readonly string? JoinCode = joinCode;
        public readonly CancellationTokenSource Lifetime = new();
        public readonly Dictionary<string,RoomPeer> Peers = [];
        public readonly HashSet<string> RemovedCloudMembers = [];
        public readonly Dictionary<string,DeviceRequestAlerts.Offer> Requests = [];
        public readonly HashSet<string> Deciding = [];
        public MeshTicket? Ticket;
        public bool Active, Inviting, SignalingEnded, Renewing, InviteExpanded = joinCode is null;
        public int InviteRevision = -1;
        public string? InviteCode;
        public string Notice = "添加设备后即可开始传输。";
        public MeshMember[] Pending = [];
    }
    private sealed class RoomPeer(Room origin, MeshMember member, BrowserTransfers engine)
    {
        public readonly MeshMember Member = member;
        public Room Origin { get; } = origin;
        public Room Group = origin;
        public string? Alias;
        public string Name => Alias ?? Member.Name;
        public readonly BrowserTransfers Engine = engine;
        public readonly TaskCompletionSource<string> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Lifetime = new();
        public bool Started, Ended, Cloud;
        public BrowserRtc? Rtc;
        public RoomUpload? Upload;
        public RemoteDesktop.Peer? Desktop;
        public KnownDevice? Authenticated;
        public GroupPairing? Pairing;
        public string State = "正在直连";
    }
    private static bool Ready(RoomPeer peer) => !peer.Ended && peer.Engine.Peer is not null && !peer.Engine.ConnectionClosed.IsCancellationRequested;
    private bool RoomConnected => ReadyRoomPeers.Any();
    private RoomPeer? SinglePeer => ReadyRoomPeers.Take(2).ToArray() is [var peer] ? peer : null;
    internal bool HasMultipleRecipients => ReadyRoomPeers.Skip(1).Any();
    internal object? SelectedGroup => room;
    internal WorkspaceFiles SelectedWorkspace => room?.Files ?? main.SharedFiles;
    private IEnumerable<RoomPeer> ReadyRoomPeers => room?.Members.Where(Ready) ?? [];
    private IEnumerable<RoomPeer> AllRoomPeers => rooms.SelectMany(r=>r.Members);

    private Room CreateGroup(string? code=null) => new(main.GroupWorkspaceRoot,Guid.NewGuid(),code);

    private void StoreGroups()
    {
        main.StoreGroups(rooms.Where(r=>r.JoinCode is null || r.Pairings.Count>0)
            .Select(r=>new SavedWorkbenchGroup(r.Id,r.CustomName ?? r.FirstDevice,r.Pairings.ToList(),r.Trusted)).ToList());
        PaintKnownDevices();
    }

    private void RestoreGroups()
    {
        foreach (var row in main.SavedGroups.DistinctBy(g=>g.Id))
        {
            var group=new Room(main.GroupWorkspaceRoot,row.Id) { CustomName=row.Name,Trusted=row.Trusted };
            group.Pairings.AddRange(row.Pairings ?? []);
            rooms.Add(group);
        }
        room=rooms.FirstOrDefault();
    }

    private void AddMember(Room group, RoomPeer peer)
    {
        group.Members.Add(peer);
        group.FirstDevice ??= peer.Name;
    }

    private void RecordPairing(RoomPeer peer,string? mailbox=null)
    {
        var group=peer.Group;
        if (!rooms.Contains(group) || !group.Members.Contains(peer)) return;
        if (peer.Pairing is { } previous)
        {
            group.Pairings.Remove(previous);
            mailbox ??= previous.Mailbox;
        }
        if (mailbox is not null) group.Pairings.RemoveAll(entry=>entry.Mailbox==mailbox);
        peer.Pairing=new(peer.Name,DateTimeOffset.Now,mailbox);
        group.Pairings.Insert(0,peer.Pairing);
        if (group.Pairings.Count>48) group.Pairings.RemoveRange(48,group.Pairings.Count-48);
        StoreGroups();
    }

    private void AddRoomDetails(Panel pairCard)
    {
        var title = (FrameworkElement)pairCard.Children[0];
        pairCard.Children.RemoveAt(0);
        var header = new DockPanel();
        pairCard.Children.Add(header);
        var groupActions = new WrapPanel { Margin = new(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(groupActions,Dock.Right);
        header.Children.Add(groupActions);
        title.Margin = new(0);
        header.Children.Add(title);
        AutomationProperties.SetName(groupSelect,"当前连接");
        groupSelect.Margin = new(0, 0, 8, 4);
        groupActions.Children.Add(groupSelect);
        groupActions.Children.Add(WorkbenchButton("添加设备","link",AddDevice));
        groupActions.Children.Add(WorkbenchButton("新建设备组","plus",()=>NewGroup()));
        editGroupsButton=WorkbenchButton(null,"settings",EditGroups,"编辑设备组");
        groupActions.Children.Add(editGroupsButton);
        groupSelect.SelectionChanged+=(_,_)=>{
            if (updatingGroups || groupSelect.SelectedItem is not ComboBoxItem item) return;
            room=item.Tag as Room;
            Refresh();
        };
        groupSurface = new Border { Child = roomPanel, Margin = new(0, 8, 0, 0) };
        groupSurface.SetResourceReference(FrameworkElement.StyleProperty, "WorkspaceState");
        pairCard.Children.Add(groupSurface);
        var groupHeader=new DockPanel();
        roomPanel.Children.Add(groupHeader);
        var buttons=new StackPanel { Orientation=Orientation.Horizontal };
        DockPanel.SetDock(buttons,Dock.Right);
        groupHeader.Children.Add(buttons);
        roomHeading.TextTrimming=TextTrimming.CharacterEllipsis;
        roomHeading.VerticalAlignment=VerticalAlignment.Center;
        groupHeader.Children.Add(roomHeading);
        buttons.Children.Add(WorkbenchButton(null,"plus",()=>OpenAddDevice(room),"向设备组添加设备"));
        roomSend=WorkbenchButton(null,"file",()=>_ = PickRoomFiles(),"发送文件…");
        buttons.Children.Add(roomSend);
        buttons.Children.Add(WorkbenchButton(null,"lock",()=>{ if (room is { } current) OpenGroupTrust(current); },"设备组信任"));
        buttons.Children.Add(WorkbenchButton(null,"edit",()=>{ if (room is { } current) RenameGroup(current,main); },"重命名"));
        buttons.Children.Add(WorkbenchButton(null,"close",()=>{ if (room is { } current) DeleteGroups([current],main); },"离开设备组"));
        roomPanel.Children.Add(roomNotice);
        roomPanel.Children.Add(roomInvite);
        roomPanel.Children.Add(roomMembers);
    }

    private Room NewGroup()
    {
        var group = room = CreateGroup();
        rooms.Add(group);
        StoreGroups();
        Refresh();
        return group;
    }

    private async Task InviteOnline(Room group)
    {
        if (!rooms.Contains(group)) return;
        room=group;
        main.ShowDevicePage();
        if (group is { Ticket: { Owner:true }, SignalingEnded:false })
        {
            if (group.Inviting) { group.InviteExpanded=true; Refresh(); }
            else await ToggleRoomInvite(group);
            return;
        }
        if (group.Ticket is { Owner:false } && !group.SignalingEnded)
        {
            await Cloud(true,group:group);
            return;
        }
        await StartRoom(null,group);
    }

    private async Task StartRoom(string? code, Room? target=null)
    {
        if (closed || attempt is not null) return;
        if (code is not null && rooms.FirstOrDefault(r=>r.JoinCode==code || r.Ticket?.Code==code || r.InviteCode==code) is { } existing)
        {
            room=existing;
            Refresh();
            return;
        }
        if (rooms.Any(r=>r.Starting)) { main.ToastMessage("请等待当前邀请准备完成。"); return; }
        var joined=rooms.Concat(retiredRooms).Select(r=>r.Ticket?.Code).OfType<string>().ToArray();
        var current=room=target ?? CreateGroup(code);
        if (target is null) rooms.Add(current);
        current.Starting=true;
        current.InviteExpanded=code is null;
        current.Notice="正在准备在线邀请…";
        var ct=current.Lifetime.Token;
        Refresh();
        try
        {
            current.Ticket=await meshApi.StartAsync(BrowserInvitation.NameFor(device.Text),code,ct,joined);
            if (!rooms.Contains(current)) { await ReleaseRoom(current); return; }
            var ticket=current.Ticket;
            current.Starting=false;
            int revision=-1;
            while (rooms.Contains(current) || retiredRooms.Contains(current))
            {
                MeshSnapshot snapshot;
                try { snapshot=await meshApi.StatusAsync(ticket,revision,ct); }
                catch (MeshRequestException ex) when (ex.Status==HttpStatusCode.NotFound)
                {
                    if (current.Retired || !rooms.Contains(current)) return;
                    if (!current.Active) throw new IOException("房主拒绝了请求，或邀请已失效。");
                    current.SignalingEnded=true;
                    UpdateRoomRequests(current,[]);
                    current.Inviting=false;
                    current.Notice="邀请服务已结束，已建立的直连仍可传输。";
                    Refresh();
                    return;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is HttpRequestException or OperationCanceledException ||
                     ex is MeshRequestException {Status:HttpStatusCode.TooManyRequests or >=HttpStatusCode.InternalServerError}))
                {
                    current.Notice="在线邀请暂不可用；组内已有直连不受影响。";
                    Refresh();
                    await Task.Delay(2000,ct);
                    continue;
                }
                if (!rooms.Contains(current) && !retiredRooms.Contains(current)) return;
                revision=snapshot.Revision;
                current.Active=snapshot.State=="active";
                if (current.Active && !current.Retired && current.FirstDevice is null && snapshot.Peers.Length>0)
                {
                    current.FirstDevice=snapshot.FirstJoinedName ?? (ticket.Owner ? snapshot.Peers[0].Name :
                        snapshot.Peers.Length<=1 ? BrowserInvitation.NameFor(device.Text) : snapshot.Peers[1].Name);
                    StoreGroups();
                }
                current.Notice=!current.Active ? "等待房主允许…" :
                    snapshot.Peers.Length==0 ? "等待其他设备加入。" : "设备间直传；可单发或发给全部已直连设备。";
                if (snapshot.Revision>=current.InviteRevision)
                {
                    current.InviteRevision=snapshot.Revision;
                    current.Inviting=snapshot.Inviting;
                    current.InviteCode=snapshot.InviteCode ?? ticket.Code;
                }
                var ids=snapshot.Peers.Select(p=>p.Id).ToHashSet();
                foreach (var p in current.Peers.Values.Where(p=>p.Cloud && !ids.Contains(p.Member.Id)).ToArray())
                {
                    current.Peers.Remove(p.Member.Id);
                    if (!Ready(p))
                    {
                        FinishPeer(p,"已离开");
                        p.Group.Members.Remove(p);
                    }
                }
                if (current.Retired && ReleaseRetiredIfEmpty(current)) return;
                foreach (var member in snapshot.Peers)
                {
                    bool dial=string.CompareOrdinal(ticket.Id,member.Id)<0;
                    if (!current.Peers.TryGetValue(member.Id,out var p))
                    {
                        if (current.Retired || current.RemovedCloudMembers.Contains(member.Id)) continue;
                        p=MakeRoomPeer(current,member,cloud:true);
                        current.Peers.Add(member.Id,p);
                        AddMember(current,p);
                    }
                    if (member.Answer is { } answer) p.Answer.TrySetResult(answer);
                    if (!p.Started && (dial || member.Offer is not null))
                    {
                        p.Started=true;
                        _=LinkRoomPeer(current,p,dial,member.Offer);
                    }
                }
                if (!current.Retired) UpdateRoomRequests(current,snapshot.Pending);
                Refresh();
            }
        }
        catch (Exception ex) when (Expected(ex))
        {
            if (rooms.Contains(current))
            {
                current.Starting=false;
                if (target is null && !current.Active) LeaveRoom(current);
                else { current.Notice=Message(ex); Refresh(); }
                main.ToastMessage(Message(ex));
            }
        }
    }

    private void RefreshGroups()
    {
        if (room is null) room=rooms.LastOrDefault();
        var options=rooms.Select(r=>(Room:r,Label:r.Name+(r.Pending.Length>0 ? $" · {r.Pending.Length} 个加入请求" : ""))).ToArray();
        Show(groupSelect,options.Length>1);
        editGroupsButton.IsEnabled = options.Length > 0;
        updatingGroups=true;
        try
        {
            if (!options.SequenceEqual(groupOptions))
            {
                groupOptions=options;
                groupSelect.Items.Clear();
                foreach (var (target,label) in options) groupSelect.Items.Add(new ComboBoxItem { Tag=target,Content=label });
            }
            groupSelect.SelectedIndex=Array.FindIndex(options,o=>o.Room==room);
        }
        finally { updatingGroups=false; }
        Show(groupSurface,room is not null);
        pairScope.Text=room is null ? "配对后自动创建设备组" : $"添加到「{room.Name}」";
        pairScope.ToolTip=pairScope.Text;
        if (room is not { } current) return;
        roomHeading.Text=current.Name;
        roomHeading.ToolTip=current.Name;
        roomNotice.Text=SinglePeer is not null ? "已建立加密直连。" :
            current.Ticket is null && !current.Starting && RoomConnected
                ? "已连接 "+ReadyRoomPeers.Count()+" 台设备" : current.Ticket is null && !current.Starting && current.Pairings.Count>0
                    ? "已保存设备。未连接的成员仍可查看或手动重连。" : current.Notice;
        roomSend.IsEnabled=RoomConnected;
        var expanded=!current.SignalingEnded && current.Inviting && current.InviteExpanded && current.Ticket?.Owner==true;
        Show(roomInvite,expanded);
        roomInvite.IsEnabled=!current.Renewing;
        if (expanded && current.InviteCode is { } code && code!=paintedInvite)
        {
            paintedInvite=code;
            roomInvite.Children.Clear();
            ShowRoomInvite(code);
            roomInvite.BringIntoView();
        }
        RenderRoomMembers(current);
    }

    private void UpdateRoomRequests(Room current,MeshMember[] pending)
    {
        current.Pending=pending;
        var ids=pending.Select(p=>p.Id).ToHashSet();
        foreach (var old in current.Requests.Keys.Where(id=>!ids.Contains(id)).ToArray())
        {
            if (current.Requests.Remove(old,out var alert)) alert.Dispose();
            current.Deciding.Remove(old);
        }
        foreach (var request in pending)
        {
            if (current.Requests.ContainsKey(request.Id)) continue;
            current.Requests[request.Id]=main.Requests.ShowOffer("加入设备组请求",
                $"「{request.Name}」请求加入「{current.Name}」。","允许加入",
                allow=>DecideRoom(current,request.Id,allow));
        }
    }

    private void RenderRoomMembers(Room current)
    {
        var saved=SavedOffline(current).ToArray();
        var visible=current.Members.Where(p=>!p.Ended || p.Pairing?.Mailbox is null).ToArray();
        var signature=current.Id+"|"+string.Join("|",current.Pending.Select(p=>p.Id)
            .Concat(visible.Select(p=>p.Member.Id+p.Name+p.State+Ready(p)))
            .Concat(saved.Select(p=>p.Device.Mailbox+p.Device.Name+p.Device.Paused+p.Progress+p.CanReconnect)));
        if (signature!=paintedRoom)
        {
            paintedRoom=signature;
            roomMembers.Children.Clear();
            foreach (var request in current.Pending)
            {
                Caption(roomMembers,request.Name+" · 请求加入");
                var actions=Actions(roomMembers);
                Button(actions,"允许加入",()=>DecideRoom(current,request.Id,true),"check");
                Button(actions,"拒绝",()=>DecideRoom(current,request.Id,false),"close");
            }
            foreach (var p in visible)
            {
                var row=new DockPanel { Margin=new(0,4,0,2),MinHeight=32 };
                bool ready=Ready(p);
                if (ready)
                {
                    var disconnect=Button(row,"断开连接",()=>OpenDisconnect(p),"close");
                    DockPanel.SetDock(disconnect,Dock.Right);
                    AutomationProperties.SetName(disconnect,"断开连接："+p.Name);
                }
                AddDeviceStatus(row,p.Name,DeviceState(p,ready),ready ? "Success" : "Soft");
                roomMembers.Children.Add(row);
            }
            foreach (var entry in saved) roomMembers.Children.Add(OfflineDevice(current,entry));
            if (RoomConnected) Button(Actions(roomMembers),"打开工作台",main.ShowWorkspaceAfterPairing,"arrow");
        }
    }
    private async Task DecideRoom(Room current,string id,bool allow)
    {
        if (!rooms.Contains(current) || !current.Requests.TryGetValue(id,out var alert) || !current.Deciding.Add(id)) return;
        try
        {
            await meshApi.DecideAsync(current.Ticket!,id,allow,current.Lifetime.Token);
            alert.Dispose();
        }
        catch (Exception ex) when (Expected(ex))
        {
            current.Deciding.Remove(id);
            if (!closed && rooms.Contains(current)) main.ToastMessage(Message(ex));
        }
    }

    private async Task ToggleRoomInvite(Room? target,bool renew=false)
    {
        if (target is not { Ticket: { Owner:true } ticket, SignalingEnded:false, Renewing:false } current ||
            !rooms.Contains(current)) return;
        if (current.Inviting && !renew)
        {
            current.InviteExpanded=!current.InviteExpanded;
            Refresh();
            return;
        }
        current.Renewing=true;
        current.InviteExpanded=true;
        Refresh();
        try
        {
            var invite=await meshApi.RenewInviteAsync(ticket,current.Lifetime.Token);
            if (invite.Revision>=current.InviteRevision)
            {
                current.InviteRevision=invite.Revision;
                current.Inviting=true;
                current.InviteCode=invite.InviteCode;
            }
        }
        catch (Exception ex) when (Expected(ex)) { if (rooms.Contains(current)) main.ToastMessage(Message(ex)); }
        finally { current.Renewing=false; if (rooms.Contains(current)) Refresh(); }
    }

    private void ShowRoomInvite(string code)
    {
        var link=WebInvitationLink.Workspace+"#room="+code;
        var bar=Actions(roomInvite);
        var qr=new Image { Width=112,Height=112,Source=RenderQr(link),Margin=new(0,0,12,0) };
        AutomationProperties.SetName(qr,"房间邀请二维码");
        bar.Children.Add(qr);
        var details=new StackPanel();
        bar.Children.Add(details);
        Caption(details,"设备组邀请码");
        details.Children.Add(new TextBlock { Text=code,FontSize=22,FontWeight=FontWeights.SemiBold });
        var actions=Actions(details);
        Button(actions,"复制设备组链接",()=>main.CopyPrivate(link,"已复制设备组邀请链接。"),"copy");
        var current=room;
        Button(actions,"换新邀请码",async ()=>{
            if (main.Prompt("换新邀请码？","原链接和二维码将失效，已连接的设备不受影响。",
                [("取消",0),("换新邀请码",1)],owner:main)==1)
                await ToggleRoomInvite(current,renew:true);
        },"qr");
    }

    private async Task LinkRoomPeer(Room current,RoomPeer p,bool dial,string? offer)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(current.Lifetime.Token,p.Lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(42));
        var ct=timeout.Token;
        try
        {
            // Group signaling discovers peers; every link uses the same one-to-one transfer protocol.
            var rtc=p.Rtc=new BrowserRtc(dial,desktopEnabled:true,desktopVideo:DesktopVideoCodec.ReceiveFormats,
                desktopScroll:true,desktopStreaming:BundledStreaming.Present);
            await meshApi.ConnectPeerAsync(current.Ticket!,p.Member.Id,rtc,offer,p.Answer.Task,ct);
            await p.Engine.AttachAsync(rtc,ct);
            if (p.Ended || !rooms.Contains(p.Group)) return;
            TrackGroupPeer(p);
            var family=rtc.AddressFamilyLabel();
            p.State=family is null ? "已直连" : family+" 直连";
            RecordPairing(p);
            _=LearnDeviceAsync(p,null);
        }
        catch (Exception ex) when (Expected(ex) || ex is TimeoutException)
        { FinishPeer(p,"无法直连"); }
        if (rooms.Contains(p.Group) && !closed) Refresh();
    }
    private RoomPeer MakeRoomPeer(Room current, MeshMember member, bool cloud)
    {
        var engine=new BrowserTransfers(cache.LegacyWebRoot,
            kind=>TransferCache.NewPayload(cache.Root(kind!="file"),TransferCache.PartialName),
            current.Files,autoAccept:!cloud,rememberDevices:true,clipboardFiles:true);
        engine.UsageSettled += main.Usage.RecordTransfer;
        var owner=new RoomPeer(current,member,engine) { Cloud=cloud };
        engine.IncomingChanged+=row=>main.Dispatcher.InvokeAsync(()=>{
            if (closed) return;
            roomOffers[row]=(engine,member.Name);
            PaintIncoming(row);
        });
        engine.SentStage+=(row,stage)=>main.Dispatcher.InvokeAsync(()=>{
            if (closed || owner.Upload is not { Cancel:not null } upload || upload.Current?.Item?.Id!=row.Id) return;
            upload.Current.Item=row;
            PaintRoomUpload(owner,upload,stage);
        });
        engine.Preparing+=(row,count)=>main.Dispatcher.InvokeAsync(()=>{
            if (closed || owner.Upload is not { Cancel:not null } upload || upload.Current?.Item?.Id!=row.Id) return;
            PaintRoomUpload(owner,upload,"preparing",bytes:count);
        });
        engine.SentProgress+=(row,count)=>main.Dispatcher.InvokeAsync(()=>{
            if (closed || owner.Upload is not { Cancel:not null } upload || upload.Jobs.FirstOrDefault()?.Item?.Id!=row.Id) return;
            PaintRoomUpload(owner,upload,"sending",bytes:count);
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
        engine.DesktopReplaced+=(link,wire)=>main.Dispatcher.InvokeAsync(()=>
        {
            if (closed || owner.Ended || !rooms.Contains(owner.Group) ||
                !ReferenceEquals(engine.Connection,link) || engine.Desktop!=wire) return;
            var previous=owner.Desktop;
            TrackRoomDesktop(owner);
            desktop.ResumeAfterRepair(previous,owner.Desktop);
            Refresh();
        });
        engine.Disconnected+=()=>main.Dispatcher.InvokeAsync(()=>{
            if (closed || !rooms.Contains(owner.Group)) return;
            FinishPeer(owner,"连接已断开");
            if (!owner.Cloud || current.Retired)
            {
                owner.Group.Members.Remove(owner);
                current.Peers.Remove(member.Id);
                ReleaseRetiredIfEmpty(current);
            }
            Refresh();
        });
        engine.LinkEnded+=(link,reconnect)=>main.Dispatcher.InvokeAsync(()=>
        {
            if (closed) return;
            if (engine.WasClosedByChoice(link)) PauseSavedMember(owner);
            else if (reconnect && owner.Pairing?.Mailbox is { } mailbox) RecoverGranted(mailbox,owner.Group);
        });
        return owner;
    }

    private void TrackGroupPeer(RoomPeer p)
    {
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
                    PaintRoomUpload(p,upload,"abandoned","剪贴板绑定已解除，剪贴板内容未发送。");
                }
                main.RefreshClipboardBinding();
            });
            live.Received += (revision,kind,bytes) => main.Dispatcher.InvokeAsync(
                () => main.ApplyBoundClipboard(live,revision,kind,bytes,p.Member.Name));
        }
        TrackRoomDesktop(p);
    }

    private RoomPeer AddPrimaryPeer(string name, Room group)
    {
        RemovePrimaryPeer();
        primaryRoom=group;
        var member=new MeshMember(Guid.NewGuid().ToString("N"),name);
        var peer=new RoomPeer(group,member,transfers) { State=channel };
        AddMember(group,peer);
        room=group;
        return peer;
    }

    private void RemovePrimaryPeer()
    {
        if (primaryRoom is not { } group) return;
        foreach (var peer in group.Members.Where(p=>p.Engine==transfers).ToArray())
        {
            group.Members.Remove(peer);
            peer.Ended=true;
            peer.Lifetime.Dispose();
        }
    }

    private void FinishPeer(RoomPeer p,string state)
    {
        if (p.Ended) return;
        p.Ended=true;
        p.State=state;
        if (p.Upload is { } running) RemoveQueued(running.Jobs);
        if (p.Upload is { Cancel:null } upload)
        {
            PaintRoomUpload(p,upload,"abandoned",state);
            p.Upload=null;
        }
        p.Lifetime.Cancel();
        p.Rtc?.Dispose();
        p.Engine.Dispose();
        p.Lifetime.Dispose();
    }
    private void LeaveRoom(Room current)
    {
        if (!rooms.Remove(current)) return;
        UpdateRoomRequests(current,[]);
        if (room==current) room=rooms.LastOrDefault();
        if (attempt is { Target: { } target } pending && target==current) pending.Lifetime.Cancel();
        foreach (var peer in current.Members.ToArray()) RemoveMember(peer);
        if (primaryRoom==current) primaryRoom=null;
        current.Retired=true;
        retiredRooms.Add(current);
        ReleaseRetiredIfEmpty(current);
        if (!closed) { StoreGroups(); Refresh(); }
    }

    private bool ReleaseRetiredIfEmpty(Room group)
    {
        if ((!closed && group.Peers.Count>0) || !retiredRooms.Remove(group)) return false;
        group.Lifetime.Cancel();
        group.Lifetime.Dispose();
        _=ReleaseRoom(group);
        return true;
    }

    private void RemoveMember(RoomPeer peer)
    {
        peer.Group.Members.Remove(peer);
        if (!closed && rooms.Contains(peer.Group))
        {
            if (peer.Pairing?.Mailbox is { } mailbox)
                peer.Group.Pairings.RemoveAll(p=>p.Mailbox==mailbox);
            else if (peer.Pairing is { } history) peer.Group.Pairings.Remove(history);
            StoreGroups();
        }
        if (peer.Engine==transfers)
        {
            peer.Ended=true;
            peer.Lifetime.Dispose();
            if (!closed) _=transfers.DisconnectByChoiceAsync();
            return;
        }
        if (peer.Cloud)
        {
            peer.Origin.Peers.Remove(peer.Member.Id);
            peer.Origin.RemovedCloudMembers.Add(peer.Member.Id);
        }
        FinishPeer(peer,"已移除");
        ReleaseRetiredIfEmpty(peer.Origin);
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
        var current=room;
        var peers=ReadyRoomPeers.ToArray();
        var dialog=new OpenFileDialog { Title="选择发送给组内设备的文件",Multiselect=true };
        if (dialog.ShowDialog(main)==true && current is not null && current==room)
            await SendToGroup(current,dialog.FileNames.Select(p=>new Source(p,Path.GetFileName(p))).ToArray(),main,peers);
    }

    internal async Task SendToRoom(IReadOnlyList<Source> sources,Window? owner=null)
    {
        if (room is { } current) await SendToGroup(current,sources,owner);
    }

    private async Task SendToGroup(Room current,IReadOnlyList<Source> sources,Window? owner=null,RoomPeer[]? recipientsSnapshot=null)
    {
        if (!rooms.Contains(current) || sources.Count==0) return;
        // Snapshot device identities before the modal is shown. Never broaden a
        // chosen recipient if a new device joins while the dialog is open.
        var peers=(recipientsSnapshot ?? current.Members.ToArray()).Where(p=>p.Group==current && Ready(p)).ToArray();
        if (peers.Length==0) { main.ToastMessage("接收设备已断开，文件未发送。"); return; }
        bool single=peers.Length==1;
        if (single && !main.ConfirmRecipient && recipientsSnapshot is not { Length: > 1 })
        { await SendToPeer(sources,peers[0]); return; }
        var recipients=DeviceChoices("发送给");
        recipients.SelectionMode=SelectionMode.Multiple;
        foreach (var peer in peers)
        {
            var item=new DeviceChoiceItem(peer.Name,"已直连",peer.Desktop is null ? "devices" : "monitor");
            item.Tag=peer;
            recipients.Items.Add(item);
        }
        var body=new StackPanel { Margin=new(20,8,20,20) };
        body.Children.Add(MainWindow.CardHeading(single ? "确认接收设备" : "选择接收设备","transfer"));
        Caption(body,$"{current.Name} · {sources.Count} 个文件");
        var names=new TextBlock { Text=string.Join(Environment.NewLine,sources.Select(s=>s.Relative)),TextWrapping=TextWrapping.Wrap,
            FontSize=13,LineHeight=20,Margin=new(10,7,10,7) };
        var review=new ScrollViewer { Content=names,MaxHeight=95 };
        review.SetResourceReference(FrameworkElement.StyleProperty,"PageScroller");
        AutomationProperties.SetName(review,"待发送文件");
        var fileList=new Border { Child=review,Margin=new(0,4,0,5),CornerRadius=new(8) };
        fileList.SetResourceReference(Border.BackgroundProperty,"Inset");
        body.Children.Add(fileList);
        body.Children.Add(recipients);
        var picker=new PopupWindow("发送文件",460,owner ?? main) { Content=body };
        var actions=Actions(body);
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        Button(actions,"取消",()=>picker.DialogResult=false,"close").IsCancel=true;
        if (!single) DialogButton(actions,"全选","check",recipients.SelectAll);
        var send=DialogButton(actions,"发送","transfer",()=>picker.DialogResult=true,true);
        send.IsDefault=true;
        send.IsEnabled=false;
        recipients.SelectionChanged+=(_,_)=>send.IsEnabled=recipients.SelectedItems.Count>0;
        if (single) recipients.SelectedIndex=0;
        if (picker.ShowDialog()!=true) { main.ToastMessage("已取消发送，本机文件不受影响。"); return; }
        var targets=recipients.SelectedItems.Cast<ListBoxItem>().Select(i=>(RoomPeer)i.Tag).ToArray();
        if (!rooms.Contains(current) || targets.Length==0 || targets.Any(p=>p.Group!=current || !Ready(p)))
        { main.ToastMessage("所选设备已断开或移动，文件未发送。请重新选择。"); return; }
        await SendToRoomPeers(sources,targets);
    }

    private async Task SendToRoomPeers(IReadOnlyList<Source> sources,RoomPeer[] targets)
        => await Task.WhenAll(targets.Select(peer=>SendToPeer(sources,peer)));

    private async Task SendToPeer(IReadOnlyList<Source> sources,RoomPeer peer)
    {
        if (main.CacheCleaning) { main.ToastMessage("文件尚未发送，请稍后重试。"); return; }
        try
        {
            if (peer.Upload is { Cancel:null,Jobs.Count:1,Current.Activity:{Stage:"canceled"} previous })
            {
                previous.Forget=null;
                previous.Controls(null);
                peer.Upload=null;
            }
            if (peer.Upload is not null) throw new IOException("请先在传输活动中处理原来的发送。");
            if (!Ready(peer) || peer.Engine.Peer is not { } peerId) throw new IOException("设备已断开。");
            if (peer.Engine==transfers) { await ShareAsync(sources); return; }
            var jobs=BuildShareJobs(sources,peer.Engine,peerId);
            if (jobs.Count>5000) throw new IOException("一次最多发送 5000 项。");
            await StartRoomUpload(peer,jobs);
        }
        catch (Exception ex) when (Expected(ex)) { if (!closed) main.ToastMessage(peer.Name+"："+Message(ex)); }
    }

    internal Task ShareToSinglePeerAsync(object connection,IReadOnlyList<Source> sources) =>
        SinglePeer is { } peer && ReferenceEquals(connection,peer.Engine.Connection)
            ? SendToPeer(sources,peer) : Task.CompletedTask;

    private Task StartRoomUpload(RoomPeer peer,List<SendJob> jobs)
    {
        var upload=peer.Upload=new(jobs);
        ListQueued(jobs,jobs,peer.Name,upload);
        return RunRoomUpload(peer,upload);
    }

    private void PaintRoomUpload(RoomPeer peer,RoomUpload upload,string stage,string detail="",long? bytes=null)
    {
        if (closed || upload.Current is not { } job) return;
        var entry=job.Activity??=activity.Add(job.Name,peer.Name,true);
        bool progress=stage is "sending" or "preparing" && entry.Stage==stage;
        entry.Peer=job.Peer;
        if (!progress) entry.Cancel=()=>{ if (upload.Current==job) upload.Cancel?.Cancel(); };
        if (stage is "paused" or "interrupted" && entry.Stage!="preparing") bytes??=entry.Bytes;
        bool finished=stage is "done" or "skipped" or "abandoned";
        entry.Update(stage,detail,job.Item?.Size,bytes,finished ? 0 : Math.Max(0,upload.Jobs.Count-1));
        if (progress) return;
        if (finished || peer.Ended) { entry.Controls(null); return; }
        if (stage=="canceled")
        {
            entry.ForgetNote=FolderWarning(job,upload.Jobs);
            entry.Forget=()=>
            {
                if (peer.Upload!=upload || upload.Current!=job || upload.Cancel is not null) return;
                upload.Jobs.Remove(job);
                if (job.Group is not null) RemoveQueued(upload.Jobs,job.Group);
                if (upload.Jobs.Count==0) peer.Upload=null;
                else _=RunRoomUpload(peer,upload);
            };
        }
        entry.Controls((stage,upload.Cancel is not null),actions=>
        {
            if (upload.Cancel is not null)
            {
                if (stage=="checking") return;
                Button(actions,"暂停发送",()=>upload.Pause?.Cancel(),"pause");
                Button(actions,"取消发送",()=>upload.Cancel?.Cancel(),"close");
            }
            else if (stage is "paused" or "interrupted" or "canceled")
            {
                if (stage!="canceled" || peer.Engine.SupportsControls)
                    Button(actions,stage=="paused" ? "继续发送" : "重试发送",()=>RunRoomUpload(peer,upload),
                        stage=="paused" ? "play" : "refresh").SetResourceReference(FrameworkElement.StyleProperty,"Primary");
                if (stage!="canceled") Button(actions,"取消发送",()=>{
                    CancelRoomUpload(peer,upload);
                    PaintRoomUpload(peer,upload,"canceled");
                },"close");
                if (stage!="canceled" || upload.Jobs.Count>1) Button(actions,"放弃此次发送",()=>{
                    CancelRoomUpload(peer,upload);
                    RemoveQueued(upload.Jobs);
                    peer.Upload=null;
                    PaintRoomUpload(peer,upload,"abandoned");
                },"trash").SetResourceReference(FrameworkElement.StyleProperty,"Caution");
            }
        });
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
            string stage="done",message="";
            upload.Current=job;
            PaintRoomUpload(peer,upload,"preparing");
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
                if (job.Group is not null) RemoveQueued(upload.Jobs,job.Group);
                stage="skipped";
                message="对方拒绝了接收。";
            }
            catch (Exception ex) when (Expected(ex))
            {
                stage=ex is BrowserTransferStopped stopped ? stopped.Status :
                    disconnected.IsCancellationRequested ? "interrupted" : cancel.IsCancellationRequested ? "canceled" :
                    pause.IsCancellationRequested ? "paused" : "interrupted";
                message=ex is OperationCanceledException ? (stage=="interrupted" ? "连接已断开。" : "") : Message(ex);
            }
            finally { upload.Cancel=upload.Pause=null; }
            if (peer.Upload!=upload) return;
            if (peer.Ended && stage=="interrupted") stage="abandoned";
            PaintRoomUpload(peer,upload,stage,message);
            bool resume=upload.ResumeRequested;
            upload.ResumeRequested=false;
            if (stage is not ("done" or "skipped") && !resume && !peer.Ended && !disconnected.IsCancellationRequested) return;
        }
        if (peer.Upload==upload)
        {
            RemoveQueued(upload.Jobs);
            peer.Upload=null;
        }
    }
}
