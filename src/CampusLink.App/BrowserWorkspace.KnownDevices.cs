using System.Net.Http;
using System.Security.Cryptography;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private readonly KnownDevicesStore known;
    private readonly CancellationTokenSource knownLifetime=new();
    private readonly StackPanel knownList=new();
    private readonly TextBlock knownNotice=new() {TextWrapping=TextWrapping.Wrap,Margin=new(0,4,0,5)};
    private readonly Button stopRecovery=new();
    private sealed record KnownRow(Button Connect,TextBlock State,string Mailbox,bool Paused,
        string Name, Room? Group, FrameworkElement View);
    private readonly List<KnownRow> knownRows=[];
    private readonly Dictionary<(string Mailbox,Guid Id),long> seenKnown=[];
    private KnownDeviceRelay? knownRelay;
    private (KnownDevice Peer,object Link,RoomPeer Row)? rememberedLink;

    private void StartKnownRelay()
    {
        if (closed || knownRelay is not null) return;
        StartDirectListener();
        var relay=knownRelay=new(service,known.Secret);
        relay.RouteAvailable+=()=>_ = main.Dispatcher.InvokeAsync(()=>RouteAvailable());
        _=relay.ListenAsync(envelope=>_ = main.Dispatcher.InvokeAsync(async ()=>await ReceiveKnown(envelope)),knownLifetime.Token);
        StartGroupReconnect();
    }

    private void AddKnownDevices(Panel root)
    {
        knownNotice.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(knownNotice,System.Windows.Automation.AutomationLiveSetting.Polite);
        root.Children.Add(knownNotice);
        root.Children.Add(stopRecovery);
        root.Children.Add(knownList);
        LabelButton(stopRecovery,"停止重连","close");
        stopRecovery.Click+=(_,_)=>StopReconnecting();
        PaintKnownDevices();
        try { if (known.Devices.Count>0) StartKnownRelay(); }
        catch (IOException ex) { main.ToastMessage(ex.Message); }
    }

    private void PaintKnownDevices()
    {
        knownList.Children.Clear();
        knownRows.Clear();
        var card=Card(knownList,"配对历史与信任","history");
        IReadOnlyList<RememberedDevice> items;
        try { items=known.Devices; }
        catch (IOException ex) { Caption(card,ex.Message); return; }
        if (rooms.Count==0 && items.Count==0)
        {
            Caption(card,"配对后可在这里管理自动重连和远程访问权限。");
            RefreshKnownControls();
            return;
        }
        Caption(card,"组信任与单独信任各自生效。组信任只允许自动重连和转发加密连接信令，不授予远程操作权限。");
        var grouped=new HashSet<string>();
        foreach (var group in rooms)
        {
            var history=new StackPanel();
            var block=new Border { Child=history,Margin=new(0,7,0,0) };
            block.SetResourceReference(FrameworkElement.StyleProperty,"WorkspaceState");
            card.Children.Add(block);
            history.Children.Add(MainWindow.CardHeading(group.Name,"devices"));
            GroupTrustToggle(history,group);
            foreach (var entry in group.Pairings)
            {
                var saved=items.FirstOrDefault(d=>d.Device.Mailbox==entry.Mailbox);
                if (saved is null)
                {
                    Caption(history,$"{entry.Name} · 仅配对记录");
                    continue;
                }
                grouped.Add(saved.Device.Mailbox);
                AddSavedRow(history,saved,group,entry);
            }
        }
        var loose=items.Where(item=>!grouped.Contains(item.Device.Mailbox)).ToArray();
        if (loose.Length>0)
        {
            card.Children.Add(MainWindow.CardHeading("未分组设备","monitor"));
            foreach (var item in loose) AddSavedRow(card,item,null,null);
        }
        RefreshKnownControls();
    }

    internal IEnumerable<QuickAccessItem> DeviceShortcuts()
    {
        foreach (var device in known.Devices.Select(item=>item.Device))
        {
            yield return new(Guid.NewGuid(),QuickAccessKind.Device,device.Name,device.Mailbox);
            yield return new(Guid.NewGuid(),QuickAccessKind.Desktop,device.Name+" · 远程桌面",device.Mailbox);
        }
    }

    // Unlike a pinned Connect action, a search result only reveals the saved device.
    internal IEnumerable<Destination> DeviceDestinations()
    {
        foreach (var row in knownRows)
            yield return new(row.Name, "设备  /  "+(row.Group?.Name ?? "未分组设备")+"  ·  "+row.State.Text,"monitor",()=>
            {
                main.ShowDevicePage();
                var current=knownRows.FirstOrDefault(r=>r.Mailbox==row.Mailbox && r.Group==row.Group);
                if (current is not null) main.RevealRow(current.View);
                else main.ToastMessage("配对记录已更改。");
            });
    }

    internal async Task OpenQuickDevice(string mailbox)
    {
        try
        {
            if (known.Find(mailbox) is not { } target)
            {
                main.ToastMessage("找不到这台设备的配对记录。");
                return;
            }
            ShowSavedDevices();
            if (!AllRoomPeers.Any(peer=>Ready(peer) &&
                (peer.Pairing?.Mailbox==mailbox || peer.Desktop?.ShortcutMailbox==mailbox)))
                await Reconnect(target);
        }
        catch (IOException ex) { main.ToastMessage(ex.Message); }
    }

    private void AddSavedRow(Panel host,RememberedDevice item,Room? group,GroupPairing? entry)
    {
        var line=new StackPanel { Margin=new(10,8,0,6) };
        host.Children.Add(line);
        var identity=new DockPanel();
        line.Children.Add(identity);
        var row=new StackPanel { Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center };
        DockPanel.SetDock(row,Dock.Right);
        identity.Children.Add(row);
        var connect=WorkbenchButton(null,"enter",()=>_ = Reconnect(item,group),$"连接 {item.Device.Name}");
        var state=Text("",13,"Soft");
        state.Margin=new(8,0,8,0);
        state.VerticalAlignment=VerticalAlignment.Center;
        DockPanel.SetDock(state,Dock.Right);
        identity.Children.Add(state);
        knownRows.Add(new(connect,state,item.Device.Mailbox,entry?.Paused==true,entry?.Name ?? item.Device.Name,group,line));
        row.Children.Add(connect);
        row.Children.Add(WorkbenchButton(null,"external",()=>ShowRemoteShortcut(main,item.Device.Mailbox),
            $"「{item.Device.Name}」的远程桌面快捷入口"));
        if (item is { WakeLogin:true,Device.RdpPort:>0 })
            row.Children.Add(WorkbenchButton(null,"monitor",()=>OpenKnownWindowsLogin(item.Device.Mailbox),"Windows 登录"));
        row.Children.Add(WorkbenchButton(null,"trash",()=>ForgetKnown(item),$"忘记 {item.Device.Name}"));
        var symbol=Icon("monitor",16);
        symbol.Margin=new(0,0,8,0);
        identity.Children.Add(symbol);
        identity.Children.Add(new TextBlock { Text=entry?.Name ?? item.Device.Name,FontWeight=FontWeights.SemiBold,
            TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center });
        if (group?.Trusted==true) Caption(line,"继承组信任");
        TrustToggle(line,item);
    }

    private void GroupTrustToggle(Panel root,Room group)
    {
        var toggle=new CheckBox { IsChecked=group.Trusted,Margin=new(0,6,0,4),
            Content=PreferenceLabel("lock","信任此设备组并自动重连") };
        System.Windows.Automation.AutomationProperties.SetName(toggle,$"信任设备组 {group.Name}");
        toggle.Click+=(_,_) =>
        {
            if (!rooms.Contains(group)) return;
            group.Trusted=toggle.IsChecked==true;
            foreach (var entry in group.Pairings)
            {
                if (entry.Mailbox is not { } id) continue;
                groupRetries.Remove(id);
                if (!group.Trusted && known.Find(id)?.AutoConnect!=true) recoveries.Remove(id);
                if (!group.Trusted && known.Find(id)?.AutoConnect!=true && groupDials.GetValueOrDefault(id) is { } dial && dial.Group==group)
                    dial.Stop.Cancel();
            }
            foreach (var peer in group.Members.Where(Ready)) RefreshPeerPermission(peer);
            StoreGroups();
            CheckGroupsSoon();
            Refresh();
        };
        root.Children.Add(toggle);
    }

    private void OpenGroupTrust(Room group)
    {
        if (!rooms.Contains(group)) return;
        var content=new StackPanel { Margin=new(20,8,20,18) };
        var window=new PopupWindow("设备组信任",420,main) { Content=content };
        content.Children.Add(MainWindow.CardHeading(group.Name,"devices"));
        Caption(content,"允许本机对已配对的组内设备自动重连。远程桌面和键鼠授权仍需单独设置。");
        GroupTrustToggle(content,group);
        DialogButton(Actions(content),"完成","check",window.Close,true).IsCancel=true;
        window.ShowDialog();
    }

    private void PauseSavedMember(RoomPeer peer)
    {
        if (!rooms.Contains(peer.Group) || peer.Pairing?.Mailbox is not { } mailbox) return;
        // A disconnect notification may run after the row became clickable. It
        // belongs to the old link, not a newer pairing or a manual request.
        int index=peer.Group.Pairings.FindIndex(p=>ReferenceEquals(p,peer.Pairing));
        if (index<0 || peer.Group.Pairings[index].Paused) return;
        peer.Pairing=peer.Group.Pairings[index]=peer.Group.Pairings[index] with { Paused=true };
        recoveries.Remove(mailbox);
        groupRetries.Remove(mailbox);
        if (groupDials.GetValueOrDefault(mailbox) is { Offer.Automatic:true } pending) pending.Stop.Cancel();
        StoreGroups();
        Refresh();
    }

    private void ShowSavedDevices()
    {
        main.ShowDevicePage();
        knownList.BringIntoView();
    }

    private void OpenKnownWindowsLogin(string mailbox)
    {
        try
        {
            if (known.Find(mailbox) is not {WakeLogin:true,Device.RdpPort:>0} item) return;
            var device=item.Device;
            string host=LocalWake.NearbyAddress(device.Networks)?.ToString() ?? device.Computer;
            if (host.Length==0) { main.ToastMessage("没有可用的 Windows 登录地址，请先连接设备以刷新资料。"); return; }
            WindowsRemoteLogin.Show(main,$"{host}:{device.RdpPort}",device.Networks.Length==0 ? null :
                ct=>LocalWake.WakeKnownAsync(device.Networks,ct),paired:true);
        }
        catch (Exception ex) when (ex is IOException or System.Net.NetworkInformation.NetworkInformationException)
        { main.ToastMessage(ex.Message); }
    }

    private void RefreshKnownControls()
    {
        Show(stopRecovery,recoveries.Count>0 || attempt is { SavedDevice:not null,KnownIncoming:false } ||
            groupDials.Values.Any(d=>!d.Incoming && !d.Offer.Automatic));
        Show(knownNotice,knownNotice.Text.Length>0);
        foreach (var row in knownRows)
        {
            var (connect,state,id,paused)=(row.Connect,row.State,row.Mailbox,row.Paused);
            bool live=LiveSaved(id) is not null;
            var stage=ReconnectStage(id);
            connect.IsEnabled=!live && !KnownBusy && CanReconnect(id);
            state.Text=live ? "已连接" : stage ?? (paused ? "已手动断开" : "未连接");
            state.SetResourceReference(TextBlock.ForegroundProperty,live ? "Success" : stage is not null ? "Accent" : "Soft");
        }
    }

    private void TrustToggle(Panel root,RememberedDevice item)
    {
        var toggle=new CheckBox {IsChecked=item.AutoConnect,Margin=new(0,7,0,2)};
        System.Windows.Automation.AutomationProperties.SetName(toggle,$"信任 {item.Device.Name} 并自动重连");
        toggle.Content = PreferenceLabel("lock", "单独信任此设备并自动重连");
        toggle.Click+=(_,_) =>
        {
            try
            {
                bool allow=toggle.IsChecked==true;
                known.AllowAutomatic(item.Device.Mailbox,allow);
                groupRetries.Remove(item.Device.Mailbox);
                if (allow) { StartKnownRelay(); CheckGroupsSoon(); }
                else
                {
                    var id=item.Device.Mailbox;
                    recoveries.Remove(id);
                    if (groupDials.GetValueOrDefault(id) is { } active && !active.Group.Trusted) active.Stop.Cancel();
                    CancelIncoming(id);
                    desktop.RevokeDeviceTrust(item.Device.Mailbox);
                }
                if (rememberedLink is { } live && live.Peer.Mailbox==item.Device.Mailbox &&
                    ReferenceEquals(live.Link,transfers.Connection))
                {
                    if (allow && desktopPeer is { } peer) peer.AutomaticIdentity=live.Peer;
                }
                foreach (var peer in AllRoomPeers.Where(p=>Ready(p) && p.Pairing?.Mailbox==item.Device.Mailbox))
                    RefreshPeerPermission(peer);
            }
            catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { main.ToastMessage(Message(ex)); }
            PaintKnownDevices();
        };
        root.Children.Add(toggle);

        var remote=new CheckBox {IsChecked=item.AutoConnect && item.AutoDesktop,
            IsEnabled=item.AutoConnect,Margin=new(22,3,0,4)};
        System.Windows.Automation.AutomationProperties.SetName(remote,$"自动同意 {item.Device.Name} 的远程桌面请求（仅观看主屏幕）");
        remote.Content = PreferenceLabel("monitor", "同时自动同意备用远程桌面（仅观看主屏幕）");
        remote.Click+=(_,_) =>
        {
            try
            {
                bool allow=remote.IsChecked==true;
                known.AllowAutomaticDesktop(item.Device.Mailbox,allow);
                if (!allow) desktop.RevokeAutomatic(item.Device.Mailbox);
                else if (rememberedLink is { } live && live.Peer.Mailbox==item.Device.Mailbox &&
                    ReferenceEquals(live.Link,transfers.Connection) && desktopPeer is { } peer)
                    // The user is explicitly granting permission to the device on this current one-to-one connection.
                    peer.AutomaticIdentity=live.Peer;
            }
            catch (IOException ex) { main.ToastMessage(ex.Message); }
            PaintKnownDevices();
        };
        root.Children.Add(remote);
        if (item.AutoDesktop && rememberedLink is { } link && link.Peer.Mailbox==item.Device.Mailbox &&
            ReferenceEquals(link.Link,transfers.Connection) && desktopPeer is { AutomaticIdentity:null })
            Caption(root,"要在这次配对后启用远程免确认，请断开，再从下方的设备记录连接。");
    }

    private static DockPanel PreferenceLabel(string icon,string label)
    {
        var row = new DockPanel();
        var symbol = Icon(icon, 15);
        symbol.Margin = new(0,0,6,0);
        row.Children.Add(symbol);
        row.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        return row;
    }

    private void CancelIncoming(string mailbox)
    {
        if (attempt is { KnownIncoming:true, SavedDevice: { } active } current && active.Mailbox==mailbox)
        {
            current.Canceled=true;
            current.Lifetime.Cancel();
        }
    }

    private void ForgetKnown(RememberedDevice item)
    {
        if (!PopupWindow.Confirm(main, "忘记设备", $"忘记「{item.Device.Name}」后，需要重新配对才能连接。", "忘记设备", "trash")) return;
        try
        {
            known.Forget(item.Device.Mailbox);
            groupRetries.Remove(item.Device.Mailbox);
            recoveries.Remove(item.Device.Mailbox);
            if (groupDials.GetValueOrDefault(item.Device.Mailbox) is { } dial) dial.Stop.Cancel();
            if (attempt is { SavedDevice:{ } target } && target.Mailbox==item.Device.Mailbox) Stop();
            desktop.RevokeDeviceTrust(item.Device.Mailbox);
            if (rememberedLink is { } live && live.Peer.Mailbox==item.Device.Mailbox)
            {
                rememberedLink=null;
                transfers.SetReconnectPermission(live.Link,false);
            }
            foreach (var group in rooms)
            {
                for (int i=0;i<group.Pairings.Count;i++)
                    if (group.Pairings[i].Mailbox==item.Device.Mailbox)
                        group.Pairings[i]=group.Pairings[i] with { Mailbox=null };
                foreach (var peer in group.Members)
                {
                    if (peer.Pairing?.Mailbox==item.Device.Mailbox) peer.Pairing=null;
                    if (peer.Desktop is { } remote && remote.ShortcutMailbox==item.Device.Mailbox) remote.ShortcutMailbox=null;
                }
            }
            StoreGroups();
        }
        catch (Exception ex) when (Expected(ex)) { main.ToastMessage(Message(ex)); }
    }

    private async Task LearnDeviceAsync(RoomPeer peer,KnownDevice? expected)
    {
        var engine=peer.Engine;
        if (!engine.SupportsKnownDevices || engine.Connection is not { } connection) return;
        try
        {
            var local=await known.AdvertiseAsync(device.Text,StartDirectListener(),knownLifetime.Token);
            if (closed || !Listed(peer) || !ReferenceEquals(connection,engine.Connection)) return;
            var profile=await engine.ExchangeDeviceAsync(local,knownLifetime.Token);
            if (closed || !Listed(peer) || !ReferenceEquals(connection,engine.Connection) || profile is null) return;
            if (expected is not null && known.Find(expected.Mailbox)?.Device.PublicKey!=expected.PublicKey) return;
            if (expected is not null && (profile.Mailbox!=expected.Mailbox || profile.PublicKey!=expected.PublicKey))
                throw new IOException("对方的设备身份未匹配，本次未更新设备记录。");
            known.Remember(profile);
            if (peer.Desktop is { } remote) remote.ShortcutMailbox=profile.Mailbox;
            if (peer.Pairing?.Mailbox!=profile.Mailbox) RecordPairing(peer,profile.Mailbox);
            else if (engine!=transfers) PaintKnownDevices();
            WatchGroupBridge(peer);
            RefreshPeerPermission(peer);
            groupRetries.Remove(profile.Mailbox);
            recoveries.Remove(profile.Mailbox);
            StartKnownRelay();
            if (known.Find(profile.Mailbox) is { } item && GroupAllows(peer.Group,item)) RouteAvailable(peer.Group);
            if (peer.Desktop?.WakeOffered is { } wake) SaveWakeGrant(profile.Mailbox,wake);
            if (engine==transfers)
            {
                rememberedLink=(profile,connection,peer);
                PaintKnownDevices();
            }
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { if (!closed) main.ToastMessage("未交换设备身份，本次连接和传输仍可使用。"); }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException)
        { if (!closed) main.ToastMessage(Message(ex)); }
    }

    private void ReceiveWakeGrant(bool allow)
    {
        if (rememberedLink is not { } peer || !ReferenceEquals(peer.Link,transfers.Connection)) return;
        SaveWakeGrant(peer.Peer.Mailbox,allow);
    }

    private void SaveWakeGrant(string mailbox,bool allow)
    {
        try { known.SetWakeLogin(mailbox,allow); PaintKnownDevices(); }
        catch (IOException ex) { main.ToastMessage(ex.Message); }
    }

    private void KnownLinkEnded(object connection,bool shouldReconnect)
    {
        if (rememberedLink is not { } previous || !ReferenceEquals(connection,previous.Link)) return;
        rememberedLink=null;
        PaintKnownDevices();
        if (shouldReconnect) RecoverGranted(previous.Peer.Mailbox,previous.Row.Group);
    }

    private void RefreshPeerPermission(RoomPeer peer)
    {
        if (peer.Engine.Connection is { } link && peer.Pairing?.Mailbox is { } mailbox &&
            known.Find(mailbox) is { } item)
            peer.Engine.SetReconnectPermission(link,GroupAllows(peer.Group,item));
    }

    private void RecoverGranted(string mailbox,Room group)
    {
        // A connected peer can grant automatic recovery even if our side has not
        // opted into accepting its future requests (the original one-sided flow).
        if (closed || !rooms.Contains(group) || LiveSaved(mailbox) is not null ||
            !group.Pairings.Any(p=>p.Mailbox==mailbox && !p.Paused)) return;
        recoveries[mailbox]=group;
        groupRetries.Remove(mailbox);
        CheckGroupsSoon();
    }

    private void CancelRecovery()
    {
        foreach (var id in recoveries.Keys)
            if (groupDials.GetValueOrDefault(id) is {Incoming:false,Offer.Automatic:true} pending)
                pending.Stop.Cancel();
        recoveries.Clear();
        if (attempt is { KnownAutomatic:true,KnownIncoming:false } current)
        {
            current.Canceled=true;
            current.Lifetime.Cancel();
        }
    }

    private void StopReconnecting()
    {
        // An explicit stop must survive the next scheduler tick, just like
        // disconnecting a live peer. Only pause the requests being stopped.
        var targets=new Dictionary<string,Room>(recoveries);
        foreach (var (id,dial) in groupDials.ToArray())
        {
            if (dial.Incoming || dial.Offer.Automatic) continue;
            targets[id]=dial.Group;
            dial.Stop.Cancel();
        }
        if (attempt is { SavedDevice:{ } device,KnownIncoming:false } current)
        {
            if (current.Target is { } group) targets[device.Mailbox]=group;
            Stop();
        }
        CancelRecovery();
        bool changed=false;
        foreach (var (id,group) in targets)
        {
            if (!rooms.Contains(group) || LiveSaved(id) is not null) continue;
            int index=group.Pairings.FindIndex(p=>p.Mailbox==id && !p.Paused);
            if (index<0) continue;
            group.Pairings[index]=group.Pairings[index] with { Paused=true };
            changed=true;
        }
        if (changed) StoreGroups();
        KnownStatus("已停止重连。");
    }

    private bool CanReconnect(string id) => attempt?.SavedDevice?.Mailbox!=id &&
        (!groupDials.TryGetValue(id,out var dial) || dial is { Incoming:false,Offer.Automatic:true,HasReply:false });

    private Task Reconnect(RememberedDevice selected) => Reconnect(selected,null);

    private async Task Reconnect(RememberedDevice selected,Room? group)
    {
        string mailbox=selected.Device.Mailbox;
        if (attempt?.SavedDevice?.Mailbox==mailbox) return;
        if (knownRelay is { IsReady:false } relay) relay.RetryNow();
        // A foreground action can preempt a silent background probe. Keep an
        // acknowledged handshake or an incoming request, including its consent.
        if (groupDials.GetValueOrDefault(mailbox) is { Incoming:false,Offer.Automatic:true,HasReply:false } probe)
            probe.Stop.Cancel();
        // Crossed offers replace the losing dial. A shortcut must follow the winner through attach.
        while (!closed && groupDials.TryGetValue(mailbox,out var pending))
        {
            await pending.Finished.Task;
            if (!pending.Offer.Automatic && !groupDials.ContainsKey(mailbox)) return;
        }
        if (closed || LiveSaved(mailbox) is not null || known.Find(mailbox) is not { } latest ||
            latest.Device.PublicKey!=selected.Device.PublicKey || group is not null && !rooms.Contains(group)) return;
        selected=latest;
        recoveries.Remove(mailbox);
        groupRetries.Remove(mailbox);
        group ??= GroupFor(selected.Device.Mailbox);
        if (group is not null)
        {
            var result=await DialGroup(group,selected,automatic:false);
            while (!closed && groupDials.TryGetValue(mailbox,out var winner))
                await winner.Finished.Task;
            if (closed) return;
            if (LiveSaved(mailbox) is not null) result=DialResult.Connected;
            if (result!=DialResult.Unavailable)
            {
                if (result==DialResult.Connected) KnownStatus("");
                else if (result==DialResult.Declined)
                {
                    groupRetries[mailbox]=(Environment.TickCount64+30_000,30,true);
                    KnownStatus("对方未允许此次重连。");
                }
                else if (result==DialResult.Busy) KnownStatus("对方正在处理其他连接，请稍后重试。");
                else if (result==DialResult.DirectFailed) KnownStatus("已联系到对方，但未能建立加密直连。请检查两台电脑间的网络。");
                else if (!closed) KnownStatus("已停止本次重连。");
                return;
            }
        }
        if (!closed) await Reconnect(selected.Device.Mailbox,false,group);
    }

    private Task<bool> Reconnect(string mailbox,bool automatic) => Reconnect(mailbox,automatic,GroupFor(mailbox));

    // An explicit refusal is terminal; offline or busy peers may recover.
    private async Task<bool> Reconnect(string mailbox,bool automatic,Room? group)
    {
        if (KnownBusy || closed || groupDials.ContainsKey(mailbox)) return false;
        Attempt? current=null;
        string? failure=null;
        bool posted=false,relayOperation=false,waitingForPeer=false;
        try
        {
            if (known.Find(mailbox) is not { } selected)
            {
                failure="此设备已被忘记，请重新配对。";
                return false;
            }
            var target=selected.Device;
            StartKnownRelay();
            var relay=knownRelay ?? throw new IOException("可信设备信令尚未启动。");
            current=Begin(true,knownConnection:true);
            current.Target=group;
            current.SavedDevice=target;
            current.KnownAutomatic=automatic;
            current.SavedRequest=Guid.NewGuid();
            // Background recovery never wakes a computer that may have been put to sleep intentionally.
            bool canWake=!automatic && target.Networks.Length>0;
            var limit=TimeSpan.FromSeconds(canWake ? 95 : 50);
            current.KnownExpires=DateTimeOffset.UtcNow.Add(limit).ToUnixTimeMilliseconds();
            current.KnownReply=new(TaskCreationOptions.RunContinuationsAsynchronously);
            current.KnownReached=new(TaskCreationOptions.RunContinuationsAsynchronously);
            current.Lifetime.CancelAfter(limit);
            var ct=current.Lifetime.Token;
            if (!automatic || knownNotice.Text.Length==0) KnownStatus($"正在联系「{target.Name}」…");
            // A cold mailbox and ICE gathering are independent. Do not post an offer
            // until the reply subscription is live, or dispose the RTC while gathering.
            var subscription=relay.WaitAsync(ct);
            var description=current.Rtc.LocalDescriptionAsync(true,ct);
            try { await Task.WhenAll(subscription,description); }
            catch { relayOperation=!subscription.IsCompletedSuccessfully; throw; }
            var sdp=await description;
            relayOperation=true;
            bool expectsReceipt=canWake && target.ReconnectReceipt;
            var offer=new KnownSignal(current.SavedRequest,"offer",current.KnownExpires,sdp,Automatic:automatic,Receipt:expectsReceipt);
            await KnownDeviceDial.SendAsync(async token=>{
                await SendKnown(target,offer,token);
                posted=true;
            },current.KnownReached.Task,canWake ? async token=>{
                await LocalWake.WakeKnownAsync(target.Networks,token);
                KnownStatus($"已向「{target.Name}」发送唤醒信号，正在等待上线…");
            } : null,expectsReceipt,ct);
            relayOperation=false;
            // Keep the usual consent window, even though a waking peer gets additional time to come online.
            if (canWake && current.KnownExpires-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()>50_000)
                current.Lifetime.CancelAfter(TimeSpan.FromSeconds(50));
            KnownStatus(automatic ? $"已发出重连请求，等待「{target.Name}」应答…" : $"等待「{target.Name}」接受连接…");
            waitingForPeer=true;
            var reply=automatic
                ? await current.KnownReply.Task.WaitAsync(TimeSpan.FromSeconds(15),ct)
                : await current.KnownReply.Task.WaitAsync(ct);
            waitingForPeer=false;
            if (reply.Kind=="deny")
            {
                failure="对方未允许此设备自动连接，请重新配对或让对方开启信任。";
                return false;
            }
            if (reply.Kind=="busy") throw new IOException("对方正有其他连接，请稍后再试。");
            if (reply.Kind!="answer" || reply.Sdp is null) throw new IOException("没有收到有效的重连应答。");
            KnownStatus("正在恢复加密直连…");
            current.Rtc.RemoteDescription(reply.Sdp,false);
            await Connect(current,target.Name);
            return false;
        }
        catch (Exception ex) when (Expected(ex) || ex is TimeoutException or CryptographicException)
        {
            failure=relayOperation ? KnownRelayMessage(ex)
                : waitingForPeer && ex is (TimeoutException or OperationCanceledException)
                    ? "重连请求已发出，但对方未及时应答。请确认对方的 CampusLink 仍在运行。"
                    : KnownDirectMessage(ex);
        }
        finally
        {
            if (current is not null)
            {
                await Finish(current,failure);
                if (posted && !current.Attached && !closed && current.SavedDevice is { } target)
                    _=TrySendKnown(target,new(current.SavedRequest,"cancel",current.KnownExpires));
            }
            else if (failure is not null && !closed) KnownStatus(failure);
        }
        return current?.Canceled!=true;
    }

    private async Task ReceiveKnown(KnownEnvelope envelope)
    {
        if (closed) return;
        try
        {
            if (known.Find(envelope.From) is not { } peer || known.Open(peer.Device,envelope) is not { } msg) return;
            // Group recovery shares one request across the direct, bridge and mailbox transports.
            // Explicit cloud requests keep the existing consent, receipt and wake flow below.
            var pending=groupDials.GetValueOrDefault(envelope.From);
            if (msg.Kind=="offer" ? (msg.Automatic || msg.GroupRoute) && GroupFor(envelope.From) is not null : pending?.Matches(msg)==true)
            {
                await ReceiveGroupSignal(peer,msg,null,viaRelay:true);
                return;
            }
            if (msg.Kind!="offer")
            {
                if (attempt is not { SavedDevice: { } active } a ||
                    active.Mailbox!=peer.Device.Mailbox || a.SavedRequest!=msg.Id || a.KnownExpires!=msg.Expires) return;
                if (msg.Kind=="cancel" && a.KnownIncoming) { a.Canceled=true; a.Lifetime.Cancel(); }
                else if (!a.KnownIncoming && msg.Kind is ("received" or "answer" or "busy" or "deny"))
                {
                    a.KnownReached?.TrySetResult();
                    if (msg.Kind!="received") a.KnownReply?.TrySetResult(msg);
                }
                return;
            }
            var id=(envelope.From,msg.Id);
            long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var expired in seenKnown.Where(row=>row.Value<now).Select(row=>row.Key).ToArray()) seenKnown.Remove(expired);
            if (seenKnown.TryGetValue(id,out var expires))
            {
                // A retry can recover a lost receipt but must never open a second request.
                if (expires==msg.Expires && msg.Receipt && attempt is {KnownIncoming:true} receiving && receiving.SavedRequest==msg.Id)
                    _=TrySendKnown(peer.Device,msg with {Kind="received",Sdp=null});
                return;
            }
            if (seenKnown.Count>=96) return;
            seenKnown.Add(id,msg.Expires);
            if (msg.Automatic && GroupFor(peer.Device.Mailbox,g=>GroupAllows(g,peer)) is null &&
                !(GroupFor(peer.Device.Mailbox) is null && peer.AutoConnect)) { _=TrySendKnown(peer.Device,msg with {Kind="deny",Sdp=null}); return; }
            if (attempt is { SavedDevice: { } other,KnownIncoming:false } crossed && other.Mailbox==peer.Device.Mailbox)
            {
                // If both sides dial after the same drop, only the lower mailbox remains the offerer.
                if (string.CompareOrdinal(known.Mailbox,peer.Device.Mailbox)<0) return;
                crossed.Canceled=true;
                await Finish(crossed,null);
            }
            if (!msg.Automatic && !KnownBusy && pending is { Incoming:false,Offer.Automatic:true })
            {
                pending.Stop.Cancel();
                groupDials.Remove(envelope.From);
            }
            if (KnownBusy || groupDials.ContainsKey(peer.Device.Mailbox) || LiveSaved(peer.Device.Mailbox) is not null)
            { _=TrySendKnown(peer.Device,msg with {Kind="busy",Sdp=null}); return; }
            if (msg.Receipt) _=TrySendKnown(peer.Device,msg with {Kind="received",Sdp=null});
            await AcceptKnown(peer,msg);
        }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { }
    }

    private async Task AcceptKnown(RememberedDevice peer,KnownSignal offer)
    {
        Attempt? current=null;
        string? failure=null;
        bool answered=false, refused=false, relayOperation=false;
        try
        {
            current=Begin(false,knownConnection:true);
            current.Target=GroupFor(peer.Device.Mailbox,g=>GroupAllows(g,peer)) ?? GroupFor(peer.Device.Mailbox);
            current.KnownIncoming=true;
            current.SavedDevice=peer.Device;
            current.SavedRequest=offer.Id;
            current.KnownExpires=offer.Expires;
            current.Lifetime.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0,offer.Expires-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
            var ct=current.Lifetime.Token;
            bool Allowed(RememberedDevice item) => current.Target is { } group ? GroupAllows(group,item) : item.AutoConnect;
            bool needsConsent=!Allowed(peer);
            if (needsConsent)
            {
                if (!await AskConnection(peer.Device.Name,ct)) { refused=true; return; }
            }
            KnownStatus($"正在与「{peer.Device.Name}」恢复加密直连…");
            current.Rtc.RemoteDescription(offer.Sdp!,true);
            string sdp=await current.Rtc.LocalDescriptionAsync(false,ct);
            var remembered=known.Find(peer.Device.Mailbox);
            if (remembered is null || (!needsConsent && !Allowed(remembered)))
            {
                refused=true;
                throw new IOException("此设备的重连授权已撤销。");
            }
            ct.ThrowIfCancellationRequested();
            relayOperation=true;
            await SendKnown(peer.Device,offer with {Kind="answer",Sdp=sdp},ct);
            relayOperation=false;
            answered=true;
            await Connect(current,peer.Device.Name);
        }
        catch (Exception ex) when (Expected(ex) || ex is TimeoutException or CryptographicException)
        { failure=relayOperation ? KnownRelayMessage(ex) : KnownDirectMessage(ex); }
        finally
        {
            if (current is not null && ReferenceEquals(attempt,current))
            {
                await Finish(current,failure);
            }
            if (!answered && !closed)
                _=TrySendKnown(peer.Device,offer with {Kind=refused ? "deny" : "busy",Sdp=null});
        }
    }

    private string KnownRelayMessage(Exception failure)
    {
        bool official=service==new Uri(BrowserPairing.DefaultService);
        return failure switch
        {
            KnownDeviceOfflineException => official
                ? "对方未在线。请让对方打开 CampusLink，并确认能连接 Cloudflare 配对服务；如需代理，请在对方电脑上开启系统代理。"
                : "对方未在线。请让对方打开 CampusLink，并确认能连接已配置的配对服务。",
            TimeoutException or HttpRequestException or OperationCanceledException =>
                (official
                    ? "本机未能通过 Cloudflare 配对服务交换重连信令。请检查网络，或在本机开启系统代理后重试。"
                    : "本机未能通过已配置的配对服务交换重连信令。请检查服务地址和网络后重试。")
                + "也可改用「附近配对」或「离线配对」。",
            _ => Message(failure)
        };
    }

    private static string KnownDirectMessage(Exception failure) =>
        failure is TimeoutException ? "等待加密直连确认超时。请检查两台设备间的网络后重试。" : Message(failure);

    private Room? GroupFor(string mailbox,Func<Room,bool>? accepts=null) =>
        (from scope in rooms
         where accepts is null || accepts(scope)
         from entry in scope.Pairings
         where entry.Mailbox==mailbox
         orderby entry.At descending
         select scope).FirstOrDefault();

    private void KnownStatus(string message) { knownNotice.Text=message; Status(message); Refresh(); }

    private Task SendKnown(KnownDevice peer,KnownSignal msg,CancellationToken ct) =>
        (knownRelay ?? throw new IOException("可信设备信令未启动。")).SendAsync(peer.Mailbox,known.Seal(peer,msg),ct);

    private async Task TrySendKnown(KnownDevice peer,KnownSignal msg,CancellationToken parent=default)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(knownLifetime.Token,parent);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try { await SendKnown(peer,msg,timeout.Token); }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { }
    }
}
