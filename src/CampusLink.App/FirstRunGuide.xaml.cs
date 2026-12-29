using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CampusLink.UI;
using static CampusLink.App.NetworkCheckPanel;

namespace CampusLink.App;

public partial class FirstRunGuide : UserControl
{
    private static readonly (string Title,string Icon)[] Sections =
        [("配对设备","devices"), ("检查网络","radar"), ("练习拖放","upload"), ("启动与小组件","widget")];
    private readonly MainWindow main;
    private readonly BrowserWorkspace browser;
    private readonly NetworkCheckPanel network;
    private readonly StackPanel preferences;
    private readonly DragPractice practice = new();
    private readonly TextBlock pairStatus = Copy("", 13, "Soft", true);
    private readonly StackPanel pairActions = new();
    private readonly Button createPair, proxy;
    private readonly TextBlock inviteHint;
    private readonly bool replay;
    private int step;

    internal FirstRunGuide(MainWindow main, BrowserWorkspace browser, NetworkDiagnostics diagnostics, StackPanel preferences, bool replay)
    {
        this.main = main;
        this.browser = browser;
        this.preferences = preferences;
        this.replay = replay;
        InitializeComponent();
        Later.Content = replay ? "退出导览" : "收起到托盘";
        if (!replay) Later.ToolTip = "暂时收起到托盘，重新打开 CampusLink 即可继续";
        for (int i=0;i<Sections.Length;i++)
        {
            int index=i;
            var section=new RadioButton { Content=Sections[i].Title, GroupName="GuideStep" };
            section.SetResourceReference(StyleProperty,"Nav");
            Glyph.SetIcon(section,Sections[i].Icon);
            section.Checked+=(_,_)=>GoTo(index);
            Steps.Children.Add(section);
        }
        (createPair,inviteHint)=browser.AddPairShortcuts(pairActions,guide:true);
        pairStatus.Margin=new(0,12,0,0);
        AutomationProperties.SetLiveSetting(pairStatus,AutomationLiveSetting.Polite);
        proxy=Button(pairActions,"打开代理设置","external",()=>
        {
            if (!NetworkDiagnostics.OpenSettings(true)) pairStatus.Text="请手动打开 Windows 设置 → 网络和 Internet → 代理。";
        });
        proxy.Margin=new(0,9,0,0);
        proxy.HorizontalAlignment=HorizontalAlignment.Left;
        network = new(diagnostics, () => browser.SessionBusy);
        main.ConnectionViewChanged += RefreshPair;
        Unloaded += (_, _) => main.ConnectionViewChanged -= RefreshPair;
        IsVisibleChanged+=(_,_)=>CheckPairingService();
        ShowStep();
    }

    private void ShowStep()
    {
        StepBody.Children.Clear();
        ((RadioButton)Steps.Children[step]).IsChecked=true;
        bool welcome=step==0;
        Illustration.SetResourceReference(Border.BackgroundProperty,welcome ? "ConnectBanner" : "Hero");
        if (welcome) ArtTitle.Foreground=Brushes.White;
        else ArtTitle.SetResourceReference(TextBlock.ForegroundProperty,"Ink");
        WelcomeArt.Visibility=welcome ? Visibility.Visible : Visibility.Collapsed;
        ArtHost.Visibility=welcome ? Visibility.Collapsed : Visibility.Visible;
        ArtTitle.Text=step switch { 0=>"欢迎使用 CampusLink", 1=>"手机和电脑直接互传", 2=>"拖动下方的练习文件", _=>"随手打开小组件" };
        StepCounter.Text=$"第 {step+1} 步 / 共 {Sections.Length} 步";
        StepProgress.Value=step+1;
        StepTitle.Text=Sections[step].Title;
        StepIntro.Text=step switch
        {
            0=>"创建在线邀请，用手机相机扫码，或在另一端输入 8 位配对码。核对设备名称后再允许连接。",
            1=>"检测在线配对和公网连接。即使检测未通过，两台 Windows 电脑也可以尝试附近配对。",
            2=>"把文件拖进设备组或小组件，文件会先保存到本机。组内有多台设备在线时，可选择接收方。",
            _=>"按自己的习惯设置。之后可以在「设置 → 常规」和「小组件」中修改。"
        };
        UIElement? art=null;
        switch (step)
        {
            case 1:
                StepBody.Children.Add(network);
                art = GuideArt.Scene(1);
                break;
            case 0:
                StepBody.Children.Add(pairActions);
                StepBody.Children.Add(pairStatus);
                RefreshPair();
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
            art?.BeginAnimation(OpacityProperty, new DoubleAnimation(.35, 1, TimeSpan.FromMilliseconds(240)) { FillBehavior = FillBehavior.Stop });
        }
    }

    private void CheckPairingService()
    {
        if (step==0 && IsVisible) _=browser.CloudStatus.CheckAsync();
    }

    private void RefreshPair()
    {
        if (step!=0) return;
        bool offline=browser.CloudStatus.Available==false;
        browser.PaintInviteShortcut(createPair,inviteHint);
        pairActions.Visibility=browser.SessionBusy ? Visibility.Collapsed : Visibility.Visible;
        proxy.Visibility=offline ? Visibility.Visible : Visibility.Collapsed;
        pairStatus.Text=browser.Connected ? $"已连接 · {browser.PeerName}" :
            browser.Pairing ? "正在配对，请在配对窗口中继续。" :
            offline ? "在线配对暂不可用。两台 Windows 电脑可用蓝牙或局域网配对，手机可用离线链接。" :
            "没有第二台设备？可以先练习拖放，稍后在工作台配对。";
        pairStatus.SetResourceReference(TextBlock.ForegroundProperty,browser.Connected ? "Success" : "Soft");
        RefreshButtons();
    }

    private void RefreshButtons()
    {
        bool last=step==Sections.Length-1;
        Skip.Visibility=!replay && !last ? Visibility.Visible : Visibility.Collapsed;
        Previous.Visibility=step==0 ? Visibility.Collapsed : Visibility.Visible;
        Next.Content=step switch
        {
            0 when browser.Connected => "进入工作台",
            0 => "稍后配对，继续",
            1 => "练习拖放",
            3 => "进入工作台",
            _ => "下一步"
        };
    }

    private void GoTo(int index)
    {
        if (index==step || index<0 || index>=Sections.Length) return;
        step=index;
        ShowStep();
        if (step==1 && network.Result is null) _=network.RunAsync();
    }

    private void Advance(object sender,RoutedEventArgs e)
    {
        if (step==Sections.Length-1 || step==0 && browser.Connected) main.EndGuide(true);
        else GoTo(step+1);
    }

    private void EnterWorkspace(object sender,RoutedEventArgs e) => main.EndGuide(true);
    private void Back(object sender,RoutedEventArgs e) => GoTo(step-1);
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
