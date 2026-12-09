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
        (!desktopClipboardDirect && ReadyRoomPeers.Take(2).ToArray() is [var peer] && peer.Engine!=transfers ? peer : null);
    private BrowserTransfers ClipboardEngine => ClipboardRoomPeer?.Engine ?? transfers;

    private void DesktopClipboardChanged(RemoteDesktop.Peer peer, bool active)
    {
        if (closed) return;
        if (peer==desktopPeer) desktopClipboardDirect=active;
        if (active) desktopClipboardRoomPeer = AllRoomPeers.FirstOrDefault(p => p.Desktop == peer && p.Engine!=transfers);
        else if (desktopClipboardRoomPeer?.Desktop == peer) desktopClipboardRoomPeer = null;
        main.RefreshClipboardBinding();
    }

    private void TrackDirectDesktop(KnownDevice? identity) =>
        desktopPeer=desktop.Track(transfers.Desktop,peerName,transfers.Clipboard,identity,ReceiveWakeGrant,
            path=>ShareAsync([main.SharedFiles.BrowseFile(path)]),transfers.RepairDesktop);

    private void TrackRoomDesktop(RoomPeer peer) =>
        peer.Desktop=desktop.Track(peer.Engine.Desktop,peer.Member.Name,peer.Engine.Clipboard,
            offerFile:path=>SendToRoomPeers([main.SharedFiles.BrowseFile(path)],[peer]),repair:peer.Engine.RepairDesktop);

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
                var selected=PickRemoteDevice("新版远程桌面","选择已配对电脑。若目标未在线，将先尝试局域网唤醒，上线后继续发起远程桌面。",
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
        int choice=PickRemoteDevice(app ? "远程应用" : streaming ? "新版远程桌面" : "远程桌面",
            app ? "选择要查看应用的 Windows 设备。对方同意后才会显示窗口列表。"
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
        if (!closed && transfers.Peer is not null && desktopPeer is { } peer && peer.AutomaticIdentity?.Mailbox==target.Device.Mailbox)
            desktop.Request(peer,streaming:true);
    }
}
