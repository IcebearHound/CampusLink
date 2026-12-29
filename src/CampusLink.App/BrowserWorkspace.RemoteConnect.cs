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
        if (peer.Desktop is { } existing && desktop.RestoreMinimizedDesktop(existing)) return;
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
        var header=new DockPanel();
        var state=Text("",12,"Soft",strong:true);
        AutomationProperties.SetName(state,"网络检测状态");
        AutomationProperties.SetLiveSetting(state,AutomationLiveSetting.Polite);
        var badge=new Border { Child=state,CornerRadius=new(8),Padding=new(8,3,8,3),VerticalAlignment=VerticalAlignment.Center };
        DockPanel.SetDock(badge,Dock.Right);
        header.Children.Add(badge);
        header.Children.Add(MainWindow.CardHeading("网络检测","radar"));
        network.Children.Add(header);
        var route=Text("",12,"Soft");
        route.TextWrapping=TextWrapping.Wrap;
        network.Children.Add(route);
        var progress=new ProgressBar { Height=4,Margin=new(0,6,0,0),Visibility=Visibility.Hidden };
        progress.SetResourceReference(Control.ForegroundProperty,"Accent");
        AutomationProperties.SetName(progress,"网络检测进度");
        network.Children.Add(progress);
        var metrics=new UniformGrid { Columns=3,Margin=new(0,7,0,0) };
        network.Children.Add(metrics);
        var rtt=Metric("往返延迟");
        var jitter=Metric("抖动");
        var timeouts=Metric("探测超时");
        var recommendation=Text("",12,"Soft");
        recommendation.TextWrapping=TextWrapping.Wrap;
        recommendation.Margin=new(0,4,0,0);
        network.Children.Add(recommendation);

        var adminMode=new CheckBox { Content="管理员模式",IsChecked=true,VerticalAlignment=VerticalAlignment.Center };
        const string automatic="已授权时自动开启，否则遇到管理员窗口再询问对方。";
        var adminHint=Text(automatic,12,"Soft");
        adminMode.Unchecked+=(_,_)=>adminHint.Text="本次只用普通键鼠，不请求管理员权限。";
        adminMode.Checked+=(_,_)=>adminHint.Text=automatic;
        adminHint.Margin=new(10,0,0,0);
        adminHint.TextWrapping=TextWrapping.Wrap;
        adminHint.VerticalAlignment=VerticalAlignment.Center;
        var adminRow=new DockPanel { Margin=new(0,0,0,12),Children={adminMode,adminHint} };
        body.Children.Add(adminRow);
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
        popup.Loaded+=async (_,_)=>
        {
            if (!desktop.SessionActive && StreamingBlocker(peer.Engine,Current()) is null)
                _=new BundledStreaming(main.LocalProfilePath).WarmManagedClientAsync();
            await MeasureAsync();
        };
        RefreshDialog();
        if (popup.ShowDialog()==true && chosen is { } mode && Current() is { } remote)
            desktop.Request(remote,mode,chosenPreset,!measuring && remote==sampledPeer ? sample : null,
                adminMode:adminMode.IsChecked==true);

        RemoteDesktop.Peer? Current() => Listed(peer) && Ready(peer) && peer.Desktop is { } remote && CanRequestDesktop(remote)
            ? remote : null;

        RemoteStreamPreset SelectedPreset() => (presets.SelectedItem as PresetChoice)?.Preset ??
            RemoteStreamPreset.Recommend(Current()==sampledPeer ? sample : null,complete:!measuring);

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
            sample=await desktop.CheckLinkAsync(sampledPeer!,token,quality=>
            {
                if (token.IsCancellationRequested) return;
                sample=quality;
                RefreshDialog();
            });
            if (token.IsCancellationRequested) return;
            measuring=false;
            RefreshDialog();
        }

        void RefreshDialog()
        {
            var remote=Current();
            var blocker=StreamingBlocker(peer.Engine,remote);
            bool streaming=blocker is null;
            adminRow.Visibility=streaming ? Visibility.Visible : Visibility.Collapsed;
            bool canApp=remote?.Wire.SupportsRemoteApp==true;
            desktopAction.IsEnabled=remote is not null;
            appAction.IsEnabled=canApp;
            backup.IsEnabled=remote is not null;
            presets.IsEnabled=streaming;
            checkAgain.IsEnabled=!measuring && remote is { Wire.SupportsLinkCheck:true,Wire.Closed.IsCancellationRequested:false };
            desktopDetail.Text=streaming ? "观看和控制整个桌面" : remote is not null ?
                "串流不可用，将使用备用远程桌面" : "此设备当前无法共享桌面";
            if (remote?.Clipboard is not null && (!streaming || remote.Wire.SupportsStreamingClipboard))
                desktopDetail.Text+="\n获授权后默认同步剪贴板";
            appDetail.Text=remote?.Wire.SupportsRemoteAppWindows==true ? "选择一个或多个应用，键鼠需对方授权" :
                canApp ? "仅观看对方授权的一个窗口" : "此设备当前不支持远程应用";
            RefreshNetwork(remote);
            var preset=SelectedPreset();
            string label=presets.SelectedIndex>0 ? "已选" : measuring ? "现在连接" : "推荐";
            recommendation.Text=streaming
                ? $"{label} · {preset.Name} · {preset.Description(MoonlightStream.DisplayMode(popup).RefreshHz)}"
                : blocker;
        }

        void RefreshNetwork(RemoteDesktop.Peer? remote)
        {
            var address=remote?.Wire.SelectedAddresses().Remote;
            string path=peer.Engine.UsesBluetooth ? "蓝牙" : address?.AddressFamily switch
            {
                AddressFamily.InterNetworkV6=>"IPv6 直连",
                AddressFamily.InterNetwork=>"IPv4 直连",
                _=>"桌面通道"
            };
            var measured=remote is not null && remote==sampledPeer ? sample : null;
            bool checking=measuring && remote is not null && remote==sampledPeer;
            var (label,color,background)=checking ? ("正在检测","Accent","Tint") :
                measured is { LatencyMs:not null } stats ? stats.Bars switch
                {
                    4=>("检测完成 · 稳定","Success","Inset"),
                    3=>("检测完成 · 一般","Ink","Inset"),
                    2=>("检测完成 · 波动","Warn","WarnFill"),
                    _=>("检测完成 · 较差","Warn","WarnFill")
                } :
                measured is { TimeoutCount:>0 } ? ("探测未收到回应","Warn","WarnFill") :
                !Ready(peer) ? ("设备未连接","Warn","WarnFill") :
                remote is null ? ("桌面通道不可用","Soft","Inset") :
                ("暂无质量数据","Soft","Inset");
            state.Text=label;
            state.SetResourceReference(TextBlock.ForegroundProperty,color);
            badge.SetResourceReference(Border.BackgroundProperty,background);
            route.Text="连接路径："+path+(remote is { Wire.SupportsLinkCheck:false } ? " · 对方不支持前置检测" : "");
            progress.Visibility=checking ? Visibility.Visible : Visibility.Hidden;
            progress.IsIndeterminate=checking;
            rtt.Text=measured?.LatencyMs is { } latency ? $"{latency:F0} ms" : "—";
            jitter.Text=measured?.JitterMs is { } variation ? $"{variation:F0} ms" : "—";
            timeouts.Text=measured is { ProbeCount:>0 } count ? $"{count.TimeoutCount} / {count.ProbeCount}" : "—";
        }

        TextBlock Metric(string label)
        {
            var value=Text("—",13,"Ink",strong:true);
            AutomationProperties.SetName(value,label);
            var detail=new StackPanel { Children={Text(label,11,"Soft"),value} };
            var tile=new Border { Child=detail,CornerRadius=new(7),Padding=new(7,5,7,5),Margin=new(0,0,5,0) };
            tile.SetResourceReference(Border.BackgroundProperty,"Inset");
            metrics.Children.Add(tile);
            return value;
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

    }
}
