using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using static CampusLink.App.NetworkCheckPanel;

namespace CampusLink.App;

public partial class FirstRunGuide : UserControl
{
    private static readonly string[] StepsLabel = ["检查网络", "连接另一台设备", "试一次拖拽", "设置桌面习惯"];
    private readonly MainWindow main;
    private readonly BrowserWorkspace browser;
    private readonly NetworkCheckPanel network;
    private readonly StackPanel preferences;
    private readonly DragPractice practice = new();
    private readonly TextBlock pairStatus = Copy("", 13, "Soft", true);
    private readonly WrapPanel pairActions = new();
    private Button? createPair;
    private readonly bool replay;
    private int step;

    internal FirstRunGuide(MainWindow main, BrowserWorkspace browser, NetworkDiagnostics diagnostics, StackPanel preferences, bool replay)
    {
        this.main = main;
        this.browser = browser;
        this.preferences = preferences;
        this.replay = replay;
        InitializeComponent();
        Later.Content = replay ? "退出导览" : "稍后继续";
        if (!replay) Later.ToolTip = "暂时收起到托盘，重新打开 CampusLink 即可继续";
        network = new(diagnostics, () => browser.SessionBusy);
        network.Changed += RefreshButtons;
        main.ConnectionViewChanged += RefreshPair;
        Unloaded += (_, _) => main.ConnectionViewChanged -= RefreshPair;
        IsVisibleChanged+=(_,_)=>CheckPairingService();
        Loaded += async (_, _) => await network.RunAsync();
        ShowStep();
    }

    private void ShowStep()
    {
        StepBody.Children.Clear();
        createPair=null;
        ArtTitle.Text = step switch { 0 => "先通路，再连接", 1 => "两端建立直连", 2 => "拖进来，就位", _ => "把常用操作放在手边" };
        StepCounter.Text = $"STEP 0{step + 1} / 04";
        StepTitle.Text = StepsLabel[step];
        StepIntro.Text = step switch
        {
            0 => "检测公网直连和在线配对服务。用蓝牙或局域网进行附近配对不需要公网。",
            1 => "在手机或另一台电脑上打开 CampusLink，选择一端发起。",
            2 => "把文件拖进目标设备组的工作区，或拖到小组件。文件先保存在本机，再发送给组内选定的设备。",
            _ => "现在就选好；之后可在设置中更改。"
        };
        Steps.Children.Clear();
        for (int i = 0; i < StepsLabel.Length; i++)
        {
            var current = i == step;
            var row = new Border { CornerRadius = new(9), Padding = new(8, 5, 8, 5), Margin = new(0, 1, 0, 1) };
            if (current) row.SetResourceReference(Border.BackgroundProperty, "Panel");
            var dock = new DockPanel();
            var index = Copy(i < step ? "✓" : $"0{i + 1}", 12, i <= step ? "Accent" : "Soft", true);
            index.Width = 29;
            dock.Children.Add(index);
            dock.Children.Add(Copy(StepsLabel[i], 13, current ? "Ink" : "Soft", current));
            row.Child = dock;
            Steps.Children.Add(row);
        }

        UIElement art;
        switch (step)
        {
            case 0:
                StepBody.Children.Add(network);
                art = GuideArt.Scene(0);
                break;
            case 1:
                AddPairing();
                art = GuideArt.Scene(1);
                break;
            case 2:
                StepBody.Children.Add(practice.Controls);
                art = practice.Art;
                break;
            default:
                StepBody.Children.Add(preferences);
                art = GuideArt.Scene(3);
                break;
        }
        ArtHost.Content = art;
        RefreshButtons();
        CheckPairingService();
        StepScroll.ScrollToTop();
        if (SystemParameters.ClientAreaAnimation)
        {
            var slide = new TranslateTransform();
            StepBody.RenderTransform = slide;
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(220))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
            StepBody.BeginAnimation(OpacityProperty, new DoubleAnimation(.32, 1, TimeSpan.FromMilliseconds(200)) { FillBehavior = FillBehavior.Stop });
            art.BeginAnimation(OpacityProperty, new DoubleAnimation(.35, 1, TimeSpan.FromMilliseconds(240)) { FillBehavior = FillBehavior.Stop });
        }
    }

    private void CheckPairingService()
    {
        if (step==1 && IsVisible) _=browser.CloudStatus.CheckAsync();
    }

    private void AddPairing()
    {
        var route = network.Result?.CloudReachable == true;
        var lead = new Border { CornerRadius = new(12), Padding = new(13), Margin = new(0, 0, 0, 12) };
        lead.SetResourceReference(Border.BackgroundProperty, "Tint");
        var body = new StackPanel();
        lead.Child = body;
        body.Children.Add(Copy(route ? "扫码或输入配对码" : "在同一网络下离线配对", 17, "Accent", true));
        var explanation = Copy(route ? "发起方出示二维码或分享 8 位配对码，另一端扫码或粘贴。发起方核对名称后允许连接。" :
            "两台 Windows 电脑可通过蓝牙或局域网使用「附近配对」。手机网页仍可通过离线链接交换邀请和应答。",
            13, "Ink");
        explanation.Margin = new(0, 5, 0, 0);
        body.Children.Add(explanation);
        StepBody.Children.Add(lead);
        pairActions.Children.Clear();
        StepBody.Children.Add(pairActions);
        createPair=Button(pairActions, "创建配对", "qr", browser.GuideCreate, route);
        Button(pairActions, "附近配对", "radar", () => _ = browser.OpenNearby(), !route);
        Button(pairActions, "加入配对", "enter", browser.GuideJoin);
        Button(pairActions, "离线配对", "link", browser.GuideOffline);
        if (!route) Button(pairActions, "打开代理设置", "external", () =>
        {
            if (!NetworkDiagnostics.OpenSettings(true)) pairStatus.Text = "请手动打开 Windows 设置 → 网络和 Internet → 代理。";
        });
        pairStatus.Margin = new(0, 8, 0, 0);
        AutomationProperties.SetLiveSetting(pairStatus, AutomationLiveSetting.Polite);
        StepBody.Children.Add(pairStatus);
        RefreshPair();
    }

    private void RefreshPair()
    {
        if (createPair is not null) browser.ApplyCloudAppearance(createPair);
        pairActions.Visibility = browser.SessionBusy ? Visibility.Collapsed : Visibility.Visible;
        pairStatus.Text = browser.Connected ? $"已连接 · {browser.PeerName}" : browser.Pairing ?
            "正在配对，在配对窗口内继续。" : "身边没有第二台设备？可以先学习拖拽，之后再配对。";
        pairStatus.SetResourceReference(TextBlock.ForegroundProperty, browser.Connected ? "Success" : "Soft");
        RefreshButtons();
    }

    private void RefreshButtons()
    {
        Previous.Visibility = step == 0 ? Visibility.Collapsed : Visibility.Visible;
        Next.Content = step switch
        {
            0 when network.Result?.Ipv6Reachable != true => "先继续，稍后检查",
            1 when !browser.Connected => "稍后配对，继续",
            3 => "进入工作台",
            _ => "下一步"
        };
    }

    private void Advance(object sender, RoutedEventArgs e)
    {
        if (step == StepsLabel.Length - 1) { main.EndGuide(true); return; }
        step++;
        ShowStep();
    }

    private async void Back(object sender, RoutedEventArgs e)
    {
        if (step == 0) return;
        step--;
        ShowStep();
        if (step == 0) await network.RunAsync();
    }

    private void Leave(object sender, RoutedEventArgs e) => main.EndGuide(false);
    private void CloseWindow(object sender, RoutedEventArgs e) => main.Close();
    private void Minimize(object sender, RoutedEventArgs e) => main.WindowState = WindowState.Minimized;
    private void MoveWindow(object sender, MouseButtonEventArgs e)
    {
        if (!e.Handled && main.WindowState == WindowState.Normal && e.ButtonState == MouseButtonState.Pressed)
            main.DragMove();
    }
}

public partial class MainWindow
{
    private readonly NetworkDiagnostics diagnostics = new();
    private bool initialGuidePresented;
    internal bool GuideVisible => GuideHost.Visibility == Visibility.Visible;

    private void ShowGuide()
    {
        if (GuideHost.Content is not null) return;
        initialGuidePresented = true;
        var preferences = new StackPanel();
        preferences.Children.Add(CardHeading("启动与小组件", "widget"));
        Toggle(preferences, "登录 Windows 时启动到托盘", nameof(state.Startup));
        Toggle(preferences, "小组件保持置顶", nameof(state.WidgetPinned));
        Toggle(preferences, "拖动文件时自动弹出小组件", nameof(state.WidgetOnDrag));
        var divider = new Border { Height = 1, Margin = new(0, 12, 0, 12) };
        divider.SetResourceReference(Border.BackgroundProperty, "Line");
        preferences.Children.Add(divider);
        preferences.Children.Add(CardHeading("小组件快捷键", "grip"));
        AddWidgetShortcutRows(preferences);
        GuideHost.Content = new FirstRunGuide(this, browser, diagnostics, preferences, state.Options.FirstRunGuideCompleted != false);
        DesktopShell.Visibility = Visibility.Collapsed;
        GuideHost.Visibility = Visibility.Visible;
    }

    internal void EndGuide(bool finished)
    {
        if (!finished && state.Options.FirstRunGuideCompleted == false)
        {
            Hide();
            return;
        }
        if (finished && state.Options.FirstRunGuideCompleted == false)
        {
            state.Options.FirstRunGuideCompleted = true;
            state.Save();
        }
        GuideHost.Content = null;
        GuideHost.Visibility = Visibility.Collapsed;
        DesktopShell.Visibility = Visibility.Visible;
        if (finished) Switch("Workspace");
    }
}
