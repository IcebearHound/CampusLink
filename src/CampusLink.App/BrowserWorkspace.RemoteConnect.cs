using System.Net.Sockets;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private sealed record PresetChoice(string Label,RemoteStreamPreset? Preset);

    private void ConnectRemote(RoomPeer peer)
    {
        if (!Listed(peer)) return;
        using var lifetime=new CancellationTokenSource();
        var token=lifetime.Token;
        var body=new StackPanel { Margin=new(20,8,20,18) };
        var popup=new PopupWindow("远程连接",530,main)
        {
            MaxHeight=SystemParameters.WorkArea.Height-24,
            Content=new ScrollViewer { Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto }
        };
        popup.Closed+=(_,_)=>lifetime.Cancel();
        Caption(body,"目标设备："+peer.Name+"。共享仍需对方授权。");

        var network=new StackPanel();
        var networkCard=new Border { Child=network,Margin=new(0,8,0,12) };
        networkCard.SetResourceReference(FrameworkElement.StyleProperty,"WorkspaceState");
        body.Children.Add(networkCard);
        network.Children.Add(MainWindow.CardHeading("网络检测","radar"));
        var result=Text("",13,"Ink",strong:true);
        result.TextWrapping=TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(result,AutomationLiveSetting.Polite);
        network.Children.Add(result);
        var recommendation=Text("",12,"Soft");
        recommendation.TextWrapping=TextWrapping.Wrap;
        recommendation.Margin=new(0,4,0,0);
        network.Children.Add(recommendation);

        var choices=new UniformGrid { Columns=2 };
        body.Children.Add(choices);
        var desktopDetail=Text("",12,"Soft");
        var appDetail=Text("",12,"Soft");
        var desktopAction=AddOption("远程桌面","monitor",desktopDetail);
        desktopAction.Margin=new(0,0,5,0);
        var appAction=AddOption("远程应用","window",appDetail);
        appAction.Margin=new(5,0,0,0);

        var advancedBody=new StackPanel { Margin=new(0,5,0,0) };
        var advanced=new Expander { Header="高级选项",Content=advancedBody,Margin=new(0,12,0,0) };
        body.Children.Add(advanced);
        Caption(advancedBody,"串流画质");
        var presets=new ComboBox
        {
            DisplayMemberPath=nameof(PresetChoice.Label),ItemsSource=new[]
            {
                new PresetChoice("自动推荐",null),
                new PresetChoice(RemoteStreamPreset.Sharp.Name,RemoteStreamPreset.Sharp),
                new PresetChoice(RemoteStreamPreset.Balanced.Name,RemoteStreamPreset.Balanced),
                new PresetChoice(RemoteStreamPreset.Stable.Name,RemoteStreamPreset.Stable)
            },
            SelectedIndex=0
        };
        AutomationProperties.SetName(presets,"串流画质预设");
        advancedBody.Children.Add(presets);
        Caption(advancedBody,"网络检测使用当前控制通道；推荐码率是上限，串流时仍可自适应调整。");
        var advancedActions=Actions(advancedBody);
        var backup=new Button { Content="备用远程桌面",Margin=new(0,0,6,0) };
        var checkAgain=new Button { Content="重新检测" };
        Glyph.SetIcon(backup,"monitor");
        Glyph.SetIcon(checkAgain,"refresh");
        advancedActions.Children.Add(backup);
        advancedActions.Children.Add(checkAgain);
        var footer=Actions(body);
        if ((peer.Pairing?.Mailbox ?? peer.Desktop?.ShortcutMailbox) is { } mailbox)
            Button(footer,RemoteDeviceShortcut.Label,()=>ShowRemoteShortcut(popup,mailbox),"external");
        var cancel=Button(footer,"取消",popup.Close,"close");
        cancel.IsCancel=true;

        RemoteDesktop.Mode? chosen=null;
        RemoteStreamPreset? chosenPreset=null;
        RemoteDesktop.Peer? sampledPeer=null;
        DesktopLinkQuality? sample=null;
        bool measuring=false;
        desktopAction.Click+=(_,_)=>Choose(StreamingBlocker(peer.Engine,Current()) is null
            ? RemoteDesktop.Mode.Streaming : RemoteDesktop.Mode.Screen);
        appAction.Click+=(_,_)=>Choose(RemoteDesktop.Mode.App);
        backup.Click+=(_,_)=>Choose(RemoteDesktop.Mode.Screen);
        checkAgain.Click+=async (_,_)=>await MeasureAsync();
        presets.SelectionChanged+=(_,_)=>RefreshDialog();
        popup.Loaded+=async (_,_)=>await MeasureAsync();
        RefreshDialog();
        if (popup.ShowDialog()==true && chosen is { } mode && Current() is { } remote)
            desktop.Request(remote,mode,chosenPreset);

        RemoteDesktop.Peer? Current() => Listed(peer) && Ready(peer) && peer.Desktop is { } remote && CanRequestDesktop(remote)
            ? remote : null;

        RemoteStreamPreset SelectedPreset() => (presets.SelectedItem as PresetChoice)?.Preset ??
            RemoteStreamPreset.Recommend(Current()==sampledPeer ? sample : null);

        void Choose(RemoteDesktop.Mode mode)
        {
            if (Current() is not { } remote || mode==RemoteDesktop.Mode.App && !remote.Wire.SupportsRemoteApp)
            { RefreshDialog(); return; }
            chosen=mode;
            chosenPreset=mode==RemoteDesktop.Mode.Streaming ? SelectedPreset() : null;
            popup.DialogResult=true;
        }

        async Task MeasureAsync()
        {
            if (measuring || token.IsCancellationRequested) return;
            sampledPeer=Current();
            sample=null;
            measuring=sampledPeer is { Wire.SupportsLinkCheck:true, Wire.Closed.IsCancellationRequested:false };
            RefreshDialog();
            if (!measuring) return;
            sample=await desktop.CheckLinkAsync(sampledPeer!,token);
            if (token.IsCancellationRequested) return;
            measuring=false;
            RefreshDialog();
        }

        void RefreshDialog()
        {
            var remote=Current();
            var blocker=StreamingBlocker(peer.Engine,remote);
            bool streaming=blocker is null;
            bool canApp=remote?.Wire.SupportsRemoteApp==true;
            desktopAction.IsEnabled=remote is not null && (!streaming || !measuring || presets.SelectedIndex>0);
            appAction.IsEnabled=canApp;
            backup.IsEnabled=remote is not null;
            presets.IsEnabled=streaming;
            checkAgain.IsEnabled=!measuring && remote?.Wire.SupportsLinkCheck==true;
            desktopDetail.Text=streaming ? "观看和控制整个桌面" : remote is not null ?
                "串流不可用，将使用备用远程桌面" : "此设备当前无法共享桌面";
            appDetail.Text=remote?.Wire.SupportsRemoteAppWindows==true ? "选择一个或多个应用，键鼠需对方授权" :
                canApp ? "仅观看对方授权的一个窗口" : "此设备当前不支持远程应用";

            var address=remote?.Wire.SelectedAddresses().Remote;
            string path=peer.Engine.UsesBluetooth ? "蓝牙" : address?.AddressFamily switch
            {
                AddressFamily.InterNetworkV6=>"IPv6 直连",
                AddressFamily.InterNetwork=>"IPv4 直连",
                _=>"桌面通道"
            };
            var measured=remote==sampledPeer ? sample : null;
            result.Text=measuring ? $"{path} · 正在检测延迟和稳定性…" :
                measured is { LatencyMs: { } latency } stats
                    ? $"{path} · {NetworkLabel(stats.Bars)} · 往返 {latency:F0} ms" +
                        (stats.JitterMs is { } jitter ? $" · 抖动 {jitter:F0} ms" : "") +
                        (stats.TimeoutCount>0 ? $" · 超时 {stats.TimeoutCount}/{stats.ProbeCount}" : "")
                    : $"{path} · " + (measured is { TimeoutCount:>0 } ? "探测未收到回应" : "暂无质量数据");
            var preset=SelectedPreset();
            recommendation.Text=streaming
                ? (measuring && presets.SelectedIndex==0 ? "正在推荐分辨率、帧率和码率…" :
                    $"{(presets.SelectedIndex==0 ? "推荐" : "已选")} · {preset.Name} · {preset.Description(MoonlightStream.DisplayMode(popup).RefreshHz)}")
                : blocker;
        }

        Button AddOption(string title,string icon,TextBlock detail)
        {
            detail.TextWrapping=TextWrapping.Wrap;
            var card=new StackPanel { Children={MainWindow.CardHeading(title,icon),detail} };
            var button=new Button { Content=card,HorizontalContentAlignment=HorizontalAlignment.Stretch,
                MinHeight=88,Padding=new(11,9,11,9) };
            AutomationProperties.SetName(button,title);
            choices.Children.Add(button);
            return button;
        }

        static string NetworkLabel(int bars) => bars switch { 4=>"稳定",3=>"一般",2=>"波动",_=>"较差" };
    }
}
