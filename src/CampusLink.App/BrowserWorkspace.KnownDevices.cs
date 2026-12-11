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
    private readonly List<Button> knownConnectButtons=[];
    private readonly Dictionary<(string Mailbox,Guid Id),long> seenKnown=[];
    private KnownDeviceRelay? knownRelay;
    private (KnownDevice Peer,object Link,RoomPeer Row)? rememberedLink;
    private CancellationTokenSource? recovery;

    private void StartKnownRelay()
    {
        if (closed || knownRelay is not null) return;
        var relay=knownRelay=new(service,known.Secret);
        _=relay.ListenAsync(envelope=>_ = main.Dispatcher.InvokeAsync(async ()=>await ReceiveKnown(envelope)),knownLifetime.Token);
    }

    private void AddKnownDevices(Panel root)
    {
        knownNotice.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(knownNotice,System.Windows.Automation.AutomationLiveSetting.Polite);
        root.Children.Add(knownNotice);
        root.Children.Add(stopRecovery);
        root.Children.Add(knownList);
        LabelButton(stopRecovery,"停止重连","close");
        stopRecovery.Click+=(_,_)=> {
            if (recovery is not null) CancelRecovery();
            else Stop();
            KnownStatus("已停止重连。");
        };
        PaintKnownDevices();
        try { if (known.Devices.Count>0) StartKnownRelay(); }
        catch (IOException ex) { main.ToastMessage(ex.Message); }
    }

    private void PaintKnownDevices()
    {
        knownList.Children.Clear();
        knownConnectButtons.Clear();
        var card=Card(knownList,"配对历史与信任","history");
        IReadOnlyList<RememberedDevice> items;
        try { items=known.Devices; }
        catch (IOException ex) { Caption(card,ex.Message); return; }
        foreach (var group in rooms.Where(g=>g.Pairings.Count>0))
        {
            var history=new StackPanel();
            var block=new Border { Child=history,Margin=new(0,7,0,0) };
            block.SetResourceReference(FrameworkElement.StyleProperty,"WorkspaceState");
            card.Children.Add(block);
            history.Children.Add(MainWindow.CardHeading(group.Name,"devices"));
            foreach (var entry in group.Pairings)
            {
                var saved=items.FirstOrDefault(d=>d.Device.Mailbox==entry.Mailbox);
                var trust=saved is null ? "仅配对记录" : saved.AutoConnect ? "已信任" : "未开启重连信任";
                Caption(history,$"{entry.Name} · {entry.At.ToLocalTime():yyyy-MM-dd HH:mm} · {trust}");
            }
        }
        if (items.Count==0)
            Caption(card,"支持设备身份的 Windows 电脑配对后，可以逐台设置重连信任。");
        else
        {
            card.Children.Add(MainWindow.CardHeading("设备信任","lock"));
            Caption(card,"信任按设备设置：自动重连，也可直接查看应用窗口，不授权键鼠。");
        }

        foreach (var item in items)
        {
            var line=new StackPanel();
            var block=new Border { Child=line, Margin=new(0,7,0,0) };
            block.SetResourceReference(FrameworkElement.StyleProperty,"WorkspaceState");
            card.Children.Add(block);
            var identity=new DockPanel();
            line.Children.Add(identity);
            var row=new WrapPanel { VerticalAlignment=VerticalAlignment.Center };
            DockPanel.SetDock(row,Dock.Right);
            identity.Children.Add(row);
            var connect=Button(row,"连接",()=>Reconnect(item),"enter");
            knownConnectButtons.Add(connect);
            var shortcut=Button(row,RemoteDeviceShortcut.Label,()=>ShowRemoteShortcut(main,item.Device.Mailbox),"external");
            System.Windows.Automation.AutomationProperties.SetName(shortcut,$"「{item.Device.Name}」的远程桌面快捷入口");
            if (item is {WakeLogin:true,Device.RdpPort:>0})
                Button(row,"Windows 登录…",()=>OpenKnownWindowsLogin(item.Device.Mailbox),"monitor");
            var forget=Button(row,"忘记",()=>ForgetKnown(item),"trash");
            forget.SetResourceReference(FrameworkElement.StyleProperty,"Caution");
            System.Windows.Automation.AutomationProperties.SetHelpText(forget,"忘记后需要重新配对。");

            var icon=Icon("monitor",18);
            icon.Margin=new(0,0,8,0);
            identity.Children.Add(icon);
            identity.Children.Add(new TextBlock { Text=item.Device.Name,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,
                VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,8,0) });
            if (GroupFor(item.Device.Mailbox) is null)
                Caption(line,$"最近配对 · {item.LastSeen.ToLocalTime():yyyy-MM-dd HH:mm}");
            TrustToggle(line,item);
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
        Show(stopRecovery,recovery is not null || attempt is { SavedDevice:not null,KnownIncoming:false });
        Show(knownNotice,knownNotice.Text.Length>0);
        foreach (var button in knownConnectButtons) button.IsEnabled=!PairBusy && recovery is null;
    }

    private void TrustToggle(Panel root,RememberedDevice item)
    {
        var toggle=new CheckBox {IsChecked=item.AutoConnect,Margin=new(0,7,0,2)};
        System.Windows.Automation.AutomationProperties.SetName(toggle,$"信任 {item.Device.Name} 并自动重连");
        toggle.Content = PreferenceLabel("lock", "信任此设备并自动重连");
        toggle.Click+=(_,_) =>
        {
            try
            {
                bool allow=toggle.IsChecked==true;
                known.AllowAutomatic(item.Device.Mailbox,allow);
                if (allow) StartKnownRelay();
                else
                {
                    CancelIncoming(item.Device.Mailbox);
                    desktop.RevokeDeviceTrust(item.Device.Mailbox);
                }
                if (rememberedLink is { } live && live.Peer.Mailbox==item.Device.Mailbox &&
                    ReferenceEquals(live.Link,transfers.Connection))
                {
                    transfers.SetReconnectPermission(live.Link,allow);
                    if (allow && desktopPeer is { } peer) peer.AutomaticIdentity=live.Peer;
                }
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
            var profile=await engine.ExchangeDeviceAsync(known.Advertise(device.Text),knownLifetime.Token);
            if (closed || !Listed(peer) || !ReferenceEquals(connection,engine.Connection) || profile is null) return;
            if (expected is not null && (profile.Mailbox!=expected.Mailbox || profile.PublicKey!=expected.PublicKey))
                throw new IOException("对方的设备身份未匹配，本次未更新设备记录。");
            known.Remember(profile);
            if (peer.Desktop is { } remote) remote.ShortcutMailbox=profile.Mailbox;
            RecordPairing(peer,profile.Mailbox);
            StartKnownRelay();
            if (engine==transfers)
            {
                rememberedLink=(profile,connection,peer);
                if (desktopPeer?.WakeOffered is { } wake) known.SetWakeLogin(profile.Mailbox,wake);
                transfers.SetReconnectPermission(connection,known.Find(profile.Mailbox)?.AutoConnect==true);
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
        try { known.SetWakeLogin(peer.Peer.Mailbox,allow); PaintKnownDevices(); }
        catch (IOException ex) { main.ToastMessage(ex.Message); }
    }

    private void KnownLinkEnded(object connection,bool shouldReconnect)
    {
        if (rememberedLink is not { } previous || !ReferenceEquals(connection,previous.Link)) return;
        rememberedLink=null;
        PaintKnownDevices();
        if (closed || !shouldReconnect || transfers.Connection is not null || attempt is not null) return;
        if (recovery is null) _=RecoverKnown(previous.Peer.Mailbox,previous.Row.Group);
    }

    private void CancelRecovery()
    {
        recovery?.Cancel();
        recovery=null;
        if (attempt is { KnownAutomatic:true,KnownIncoming:false } current)
        {
            current.Canceled=true;
            current.Lifetime.Cancel();
        }
    }

    private async Task RecoverKnown(string mailbox,Room group)
    {
        using var run=CancellationTokenSource.CreateLinkedTokenSource(knownLifetime.Token);
        recovery=run;
        int delay=2;
        try
        {
            while (!closed && transfers.Peer is null)
            {
                if (knownNotice.Text.Length==0) Status("直连已中断，正在自动重连…");
                Refresh();
                await Task.Delay(TimeSpan.FromSeconds(delay),run.Token);
                if (transfers.Peer is not null) break;
                if (!rooms.Contains(group) || !PairBusy && !await Reconnect(mailbox,true,group)) break;
                delay=Math.Min(20,delay*2);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(recovery,run))
            {
                recovery=null;
                if (!closed) Refresh();
            }
        }
    }

    private async Task Reconnect(RememberedDevice selected)
    {
        // An explicit request to the same device should not interrupt an in-flight recovery.
        if (attempt is { KnownAutomatic:true,SavedDevice:{ } active } && active.Mailbox==selected.Device.Mailbox)
            return;
        CancelRecovery();
        await Reconnect(selected.Device.Mailbox,false);
    }

    // An explicit refusal is terminal; offline or busy peers may recover.
    private Task<bool> Reconnect(string mailbox,bool automatic) => Reconnect(mailbox,automatic,GroupFor(mailbox));

    private async Task<bool> Reconnect(string mailbox,bool automatic,Room? group)
    {
        if (PairBusy || closed) return false;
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
            relayOperation=true;
            await relay.WaitAsync(ct);
            relayOperation=false;
            var sdp=await current.Rtc.LocalDescriptionAsync(true,ct);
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
            if (msg.Automatic && !peer.AutoConnect) { _=TrySendKnown(peer.Device,msg with {Kind="deny",Sdp=null}); return; }
            if (attempt is { SavedDevice: { } other,KnownIncoming:false } crossed && other.Mailbox==peer.Device.Mailbox)
            {
                // If both sides dial after the same drop, only the lower mailbox remains the offerer.
                if (string.CompareOrdinal(known.Mailbox,peer.Device.Mailbox)<0) return;
                crossed.Canceled=true;
                await Finish(crossed,null);
            }
            if (PairBusy) { _=TrySendKnown(peer.Device,msg with {Kind="busy",Sdp=null}); return; }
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
            current.Target=GroupFor(peer.Device.Mailbox);
            current.KnownIncoming=true;
            current.SavedDevice=peer.Device;
            current.SavedRequest=offer.Id;
            current.KnownExpires=offer.Expires;
            current.Lifetime.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0,offer.Expires-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
            var ct=current.Lifetime.Token;
            bool needsConsent=!peer.AutoConnect;
            if (needsConsent)
            {
                if (!await AskConnection(peer.Device.Name,ct)) { refused=true; return; }
            }
            KnownStatus($"正在与「{peer.Device.Name}」恢复加密直连…");
            current.Rtc.RemoteDescription(offer.Sdp!,true);
            string sdp=await current.Rtc.LocalDescriptionAsync(false,ct);
            var remembered=known.Find(peer.Device.Mailbox);
            if (remembered is null || (!needsConsent && !remembered.AutoConnect))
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

    private Room? GroupFor(string mailbox) =>
        (from scope in rooms
         from entry in scope.Pairings
         where entry.Mailbox==mailbox
         orderby entry.At descending
         select scope).FirstOrDefault();

    private void KnownStatus(string message) { knownNotice.Text=message; Status(message); Refresh(); }

    private Task SendKnown(KnownDevice peer,KnownSignal msg,CancellationToken ct) =>
        (knownRelay ?? throw new IOException("可信设备信令未启动。")).SendAsync(peer.Mailbox,known.Seal(peer,msg),ct);

    private async Task TrySendKnown(KnownDevice peer,KnownSignal msg)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await SendKnown(peer,msg,timeout.Token); }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { }
    }
}
