using System.Windows.Automation;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private readonly RemoteDesktop desktop;
    private RemoteDesktop.Peer? desktopPeer;
    private RoomPeer? desktopClipboardRoomPeer;
    private RoomPeer? DesktopClipboardRoomPeer => desktopClipboardRoomPeer is { Ended:false } peer ? peer : null;
    private BrowserTransfers ClipboardEngine => DesktopClipboardRoomPeer?.Engine ?? transfers;

    private void DesktopClipboardChanged(RemoteDesktop.Peer peer, bool active)
    {
        if (closed) return;
        if (active) desktopClipboardRoomPeer = ReadyRoomPeers.FirstOrDefault(p => p.Desktop == peer);
        else if (desktopClipboardRoomPeer?.Desktop == peer) desktopClipboardRoomPeer = null;
        main.RefreshClipboardBinding();
    }

    private IEnumerable<RemoteDesktop.Peer> DesktopPeers
    {
        get
        {
            if (room is not null)
                return ReadyRoomPeers.Select(p=>p.Desktop).OfType<RemoteDesktop.Peer>().Where(p=>!p.Wire.Closed.IsCancellationRequested);
            return desktopPeer is { } peer && transfers.Peer is not null && !peer.Wire.Closed.IsCancellationRequested ? [peer] : [];
        }
    }

    internal void OpenRemoteAccessSettings()
    {
        try { new RemoteAccessSettings(main,main.LocalProfilePath,desktop,known.Devices,peer=>_ = Reconnect(peer)).Show(); }
        catch (IOException ex) { main.ToastMessage(ex.Message); }
    }

    // A closed desktop stream can leave the file connection usable. Keep the action available
    // so it can explain how to reconnect, rather than hiding it or implying a version mismatch.
    internal bool DesktopAvailable => room is not null
        ? ReadyRoomPeers.Any(p=>p.Engine.Desktop is not null)
        : transfers.Peer is not null && transfers.Desktop is not null;

    internal void OpenDesktop()
    {
        var peers=DesktopPeers.ToArray();
        if (peers.Length==0)
        {
            main.ToastMessage(!Connected ? "请先连接对方设备，再发起远程协助。"
                : DesktopAvailable ? "远程桌面通道已断开。请重新连接对方设备，再发起远程协助。"
                : "当前连接不支持远程桌面。请确认两端都使用支持远程桌面的 Windows 版 CampusLink。");
            return;
        }
        if (peers.Length==1) { desktop.Request(peers[0]); return; }
        var content=new StackPanel { Margin=new(20) };
        Caption(content,"选择要查看的 Windows 设备。对方同意后才会共享。");
        var choices=new ComboBox { Margin=new(0,8,0,6),MinWidth=250 };
        AutomationProperties.SetName(choices,"远程桌面设备");
        foreach (var peer in peers) choices.Items.Add(peer.Name);
        choices.SelectedIndex=0;
        content.Children.Add(choices);
        var picker=new Window { Owner=main,Title="远程桌面",Content=content,Width=380,SizeToContent=SizeToContent.Height,
            ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize };
        picker.SetResourceReference(Window.BackgroundProperty,"Panel");
        picker.SetResourceReference(Window.ForegroundProperty,"Ink");
        var actions=Actions(content);
        Button(actions,"取消",()=>picker.DialogResult=false).IsCancel=true;
        Button(actions,"请求协助",()=>picker.DialogResult=true,"monitor").IsDefault=true;
        if (picker.ShowDialog()==true && choices.SelectedIndex>=0)
        {
            var selected=peers[choices.SelectedIndex];
            if (DesktopPeers.Contains(selected)) desktop.Request(selected);
            else main.ToastMessage("此设备的远程桌面通道已断开。请重新连接后再试。");
        }
    }
}
