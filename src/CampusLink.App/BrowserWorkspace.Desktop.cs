using System.Windows.Automation;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private readonly RemoteDesktop desktop;
    internal Window? RemoteViewer => desktop.Viewer;
    private RemoteDesktop.Peer? desktopPeer;
    private RoomPeer? desktopClipboardRoomPeer;
    private bool desktopClipboardDirect;
    private RoomPeer? DesktopClipboardRoomPeer => desktopClipboardRoomPeer is { Ended:false } peer ? peer : null;
    private RoomPeer? ClipboardRoomPeer => DesktopClipboardRoomPeer ??
        (!desktopClipboardDirect && SinglePeer is { } peer && peer.Engine!=transfers ? peer : null);
    private BrowserTransfers ClipboardEngine => ClipboardRoomPeer?.Engine ?? transfers;

    private void DesktopClipboardChanged(RemoteDesktop.Peer peer, bool active)
    {
        if (closed) return;
        if (peer==desktopPeer) desktopClipboardDirect=active;
        if (active) desktopClipboardRoomPeer = AllRoomPeers.FirstOrDefault(p => p.Desktop == peer && p.Engine!=transfers);
        else if (desktopClipboardRoomPeer?.Desktop == peer) desktopClipboardRoomPeer = null;
        main.RefreshClipboardBinding();
    }

    private void TrackDirectDesktop(KnownDevice? identity)
    {
        var link=transfers.Connection;
        desktopPeer=desktop.Track(transfers.Desktop,peerName,transfers.Clipboard,identity,ReceiveWakeGrant,
            path=>ShareAsync([main.SharedFiles.BrowseFile(path)]),transfers.RepairDesktop,
            new(()=>transfers.ReceiveWorkspace ?? main.SharedFiles,()=>FileLinkLive(transfers,link),items=>ShareAsync(items,link),transfers.Peer));
    }

    private void TrackRoomDesktop(RoomPeer peer)
    {
        var link=peer.Engine.Connection;
        peer.Desktop=desktop.Track(peer.Engine.Desktop,peer.Member.Name,peer.Engine.Clipboard,peer.Authenticated,
            wakeChanged:allow=>
            {
                if (Listed(peer) && FileLinkLive(peer.Engine,link) && peer.Desktop?.ShortcutMailbox is { } id)
                    SaveWakeGrant(id,allow);
            },
            offerFile:path=>SendToPeer([main.SharedFiles.BrowseFile(path)],peer),repair:peer.Engine.RepairDesktop,
            files:new(()=>peer.Group.Files,()=>!peer.Ended && FileLinkLive(peer.Engine,link),items=>SendToPeer(items,peer),peer.Engine.Peer));
        if (peer.Desktop is { } remote) remote.ShortcutMailbox=peer.Pairing?.Mailbox ?? peer.Authenticated?.Mailbox;
    }

    private static bool FileLinkLive(BrowserTransfers engine,object? link) =>
        link is not null && ReferenceEquals(link,engine.Connection) && !engine.ConnectionClosed.IsCancellationRequested;

    private void ShowRemoteShortcut(Window owner,string mailbox)
    {
        try
        {
            if (known.Find(mailbox) is not { } item || RemoteDeviceShortcut.For(mailbox,item.Device.Name) is not { } shortcut)
            { main.ToastMessage("找不到这台电脑的配对记录，请重新配对。"); return; }
            var body=new StackPanel { Margin=new(20,8,20,18) };
            var popup=new PopupWindow("快捷入口 · "+item.Device.Name,490,owner) { Content=body };
            Caption(body,"打开快捷入口时，直接连接这台电脑；共享权限不变。");
            var hint=Text("要固定到任务栏，请先添加到开始菜单。",13,"Soft");
            var row=Actions(body);
            Button(row,"创建桌面快捷方式…",()=>Create(false),"external");
            Button(row,"添加到开始菜单",()=>Create(true),"pin");
            hint.Margin=new(0,6,0,0);
            hint.TextWrapping=TextWrapping.Wrap;
            AutomationProperties.SetLiveSetting(hint,AutomationLiveSetting.Polite);
            body.Children.Add(hint);
            Button(Actions(body),"关闭",popup.Close,"close").IsCancel=true;
            popup.ShowDialog();

            void Create(bool start)
            {
                try
                {
                    if (start)
                    {
                        var label=shortcut.AddToStart(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
                        hint.Text=$"已添加「{label}」。在开始菜单的「{RemoteDeviceShortcut.StartFolder}」中右键此项，选择「更多 → 固定到任务栏」。";
                    }
                    else if (shortcut.Save(popup)) hint.Text="快捷方式已创建。双击即可连接这台电脑。";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
                { hint.Text=start ? "无法写入开始菜单。请检查当前 Windows 用户的权限后重试。" : "无法创建快捷方式。请检查保存位置后重试。"; }
            }
        }
        catch (IOException ex) { main.ToastMessage(ex.Message); }
    }

    private string? shortcutDial;

    internal async Task OpenSavedRemoteDesktopAsync(string mailbox,QuickAccessItem? app=null)
    {
        if (closed || shortcutDial==mailbox) return;
        try
        {
            if (known.Find(mailbox) is not { } target)
            { Inform("找不到快捷方式对应的配对记录。请重新配对并创建快捷方式。"); return; }
            if (ActivateExisting()) return;
            if (app is not null && OpenLiveTarget()) return;
            if (desktop.SessionActive)
            { Inform("请先结束当前的远程桌面或远程应用会话。"); return; }
            if (OpenLiveTarget()) return;
            if (KnownBusy)
            {
                Inform("当前正在配对。请完成配对后再打开此快捷方式。");
                return;
            }
            DesktopActivation.Show(main);
            ShowSavedDevices();
            shortcutDial=mailbox;
            try
            {
                if (app is null) _=new BundledStreaming(main.LocalProfilePath).WarmManagedClientAsync();
                await Reconnect(target);
                if (!closed && !ActivateExisting()) OpenLiveTarget();
            }
            finally { shortcutDial=null; }
        }
        catch (IOException ex) { if (!closed) Inform(ex.Message); }

        bool ActivateExisting() => app is null ? desktop.ActivateSavedDesktop(mailbox) : desktop.ActivateSavedApp(app);

        bool OpenLiveTarget()
        {
            var row=AllRoomPeers.FirstOrDefault(p=>Ready(p) && p.Pairing?.Mailbox==mailbox);
            // A reconnect already authenticated the paired ID, before any profile exchange finishes.
            row ??= AllRoomPeers.FirstOrDefault(p=>Ready(p) && p.Desktop?.ShortcutMailbox==mailbox);
            if (row is null) return false;
            if (row.Desktop is not { } remote || !CanRequestDesktop(remote))
            {
                Inform("这台电脑的远程桌面通道不可用。请通过局域网或 IPv6 重新连接两端 Windows 客户端后再试。");
                return true;
            }
            DesktopActivation.Show(main);
            if (app is not null) desktop.RequestSavedApp(remote,app);
            else desktop.Request(remote,StreamingBlocker(row.Engine,remote) is null ? RemoteDesktop.Mode.Streaming : RemoteDesktop.Mode.Screen);
            return true;
        }

        void Inform(string message)
        {
            DesktopActivation.Show(main);
            main.ToastMessage(message);
        }
    }

    private static bool CanRequestDesktop(RemoteDesktop.Peer peer) => !peer.Wire.Closed.IsCancellationRequested || peer.CanRepair;

    private IEnumerable<(BrowserTransfers Engine, RemoteDesktop.Peer? Desktop)> DesktopConnections =>
        room is not null ? ReadyRoomPeers.Select(p=>(p.Engine,p.Desktop)) :
        transfers.Peer is not null ? [(transfers,desktopPeer)] : [];

    private IEnumerable<RemoteDesktop.Peer> DesktopPeers =>
        DesktopConnections.Select(p=>p.Desktop).OfType<RemoteDesktop.Peer>().Where(CanRequestDesktop);

    internal static string? StreamingBlocker(BrowserTransfers engine, RemoteDesktop.Peer? peer) =>
        engine.UsesBluetooth ? "当前是纯蓝牙传输，不能共享桌面。请在两端用可互通的 IPv6 或局域网重新连接，不要勾选「仅用蓝牙传文件」。" :
        peer is not null ? RemoteDesktop.StreamingBlocker(peer) :
        "当前连接没有远程桌面通道。请确认两端都使用 Windows 客户端，再重新连接。";

    internal void OpenRemoteAccessSettings()
    {
        try { new RemoteAccessSettings(main,main.LocalProfilePath,desktop,known.Devices,ShowSavedDevices).Show(); }
        catch (IOException ex) { main.ToastMessage(ex.Message); }
    }

    // A closed desktop stream can leave the file connection usable. Keep the action available
    // so it can explain how to reconnect, rather than hiding it or implying a version mismatch.
    internal bool DesktopAvailable => room is not null
        ? ReadyRoomPeers.Any(p=>p.Engine.Desktop is not null)
        : transfers.Peer is not null && transfers.Desktop is not null;

    internal bool RemoteAppAvailable => room is not null
        ? ReadyRoomPeers.Any(p=>p.Engine.Desktop?.SupportsRemoteApp==true)
        : transfers.Desktop?.SupportsRemoteApp==true && transfers.Peer is not null;

    internal void OpenDesktop(bool streaming=false) => OpenRemoteSession(streaming ? RemoteDesktop.Mode.Streaming : RemoteDesktop.Mode.Screen);
    internal void OpenRemoteApp() => OpenRemoteSession(RemoteDesktop.Mode.App);

    private void OpenRemoteSession(RemoteDesktop.Mode mode)
    {
        bool streaming=mode==RemoteDesktop.Mode.Streaming, app=mode==RemoteDesktop.Mode.App;
        var targets=streaming ? DesktopConnections.Select(p=>(p.Desktop,Blocker:StreamingBlocker(p.Engine,p.Desktop))).ToArray() : [];
        var peers=streaming ? targets.Where(p=>p.Blocker is null).Select(p=>p.Desktop!).ToArray() :
            DesktopPeers.Where(peer=>!app || peer.Wire.SupportsRemoteApp).ToArray();
        if (peers.Length==0)
        {
            if (streaming && room?.Ticket is null && !Connected && !PairBusy && known.Devices is { Count:>0 } remembered)
            {
                var selected=PickRemoteDevice("远程桌面","选择已配对电脑。若目标未在线，将先尝试局域网唤醒，上线后继续发起远程桌面。",
                    remembered.Select(device=>device.Device.Name).ToArray(),"连接并发起");
                if (selected>=0) _=ReconnectForStreaming(remembered[selected]);
                return;
            }
            main.ToastMessage(!Connected ? "请先连接对方设备，再发起远程协助。"
                : streaming ? string.Join("\n",targets.Select(p=>p.Blocker).Distinct())
                : app ? "远程应用不可用。请确认两端支持远程应用，并重新连接。"
                : DesktopAvailable ? "远程桌面通道已断开。请重新连接对方设备，再发起远程协助。"
                : "当前连接不支持远程桌面。请确认两端都使用支持远程桌面的 Windows 版 CampusLink。");
            return;
        }
        if (peers.Length==1) { desktop.Request(peers[0],mode); return; }
        int choice=PickRemoteDevice(app ? "远程应用" : streaming ? "远程桌面" : "备用远程桌面",
            app ? "选择要查看应用的 Windows 设备。已获信任可直接查看，其他设备需要对方确认。"
                : streaming ? "选择要串流的 Windows 设备。新设备需由对方同意键鼠控制。"
                : "选择要查看的 Windows 设备。对方同意后才会共享。",
            peers.Select(peer=>peer.Name).ToArray(),"请求协助");
        if (choice>=0)
        {
            var selected=peers[choice];
            if (DesktopPeers.Contains(selected)) desktop.Request(selected,mode);
            else main.ToastMessage("此设备的远程桌面通道已断开。请重新连接后再试。");
        }
    }

    private int PickRemoteDevice(string title,string help,string[] names,string action)
    {
        var content=new StackPanel { Margin=new(20,8,20,20) };
        Caption(content,help);
        var choices=new ComboBox { Margin=new(0,8,0,6),MinWidth=250,ItemsSource=names,SelectedIndex=0 };
        AutomationProperties.SetName(choices,"远程桌面设备");
        content.Children.Add(choices);
        var picker=new PopupWindow(title,380,main) { Content=content };
        var actions=Actions(content);
        Button(actions,"取消",()=>picker.DialogResult=false,"close").IsCancel=true;
        Button(actions,action,()=>picker.DialogResult=true,"monitor").IsDefault=true;
        return picker.ShowDialog()==true ? choices.SelectedIndex : -1;
    }

    private async Task ReconnectForStreaming(RememberedDevice target)
    {
        ShowSavedDevices();
        var connection=Reconnect(target);
        knownNotice.BringIntoView();
        await connection;
        if (!closed && LiveSaved(target.Device.Mailbox)?.Desktop is { } peer)
            desktop.Request(peer,streaming:true);
    }
}
