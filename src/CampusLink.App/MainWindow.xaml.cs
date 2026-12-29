using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using CampusLink.UI;
using Ellipse=System.Windows.Shapes.Ellipse;
using Shape=System.Windows.Shapes.Shape;

namespace CampusLink.App;

public partial class MainWindow : Window
{
    private readonly RelayState state;
    private readonly DispatcherTimer toastClock;
    private readonly DispatcherTimer importClock = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly Dictionary<string, FrameworkElement> pages;
    private readonly BrowserWorkspace browser;
    private string? liveStatus;
    private bool compactNavigation;
    private readonly ReachabilityProbe ipv6Status;
    private readonly CacheLocations cache;
    private readonly DispatcherTimer cacheClock;
    private ClipboardBridge? clipboardBridge;
    private readonly WorkspaceShellFolder workspaceFolder;
    private WorkspaceWatch? diskWatch;
    private bool importing, removingWorkspaceItems;
    private CancellationTokenSource? importStop;
    private void CancelAdding(object sender,RoutedEventArgs e) => importStop?.Cancel();
    private readonly WorkspaceBrowser localFiles;
    internal string GroupWorkspaceRoot => Path.Combine(state.DataDirectory,"group-workspaces");
    internal IReadOnlyList<SavedWorkbenchGroup> SavedGroups => state.Options.WorkbenchGroups;
    internal WorkspaceFiles WidgetWorkspace => browser.SelectedWorkspace;
    internal TransferActivity Activity => browser.ActivityPanel;
    internal string? WidgetGroupName => browser.SelectedGroup is null ? null : browser.PeerName;
    internal void StoreGroups(List<SavedWorkbenchGroup> groups)
    {
        state.Options.WorkbenchGroups=groups;
        try { state.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { ToastMessage("无法保存本机的设备组设置。"); }
    }
    internal bool ChangingWorkspace => importing || removingWorkspaceItems;
    internal WorkspaceFiles SharedFiles => state.Workspace;
    internal UsageStatistics Usage => state.Usage;
    private object? FileConnection => browser.FileConnection;
    internal bool HasMultipleRecipients => browser.HasMultipleRecipients;
    internal bool ConfirmRecipient => state.ConfirmRecipient;
    internal bool WebSessionBusy => browser.SessionBusy;
    internal bool MaintenanceBusy => WebSessionBusy || BundledStreamHost.Running;
    internal Window? RemoteViewer => browser.RemoteViewer;
    internal Task OpenSavedRemoteDesktopAsync(string mailbox) => browser.OpenSavedRemoteDesktopAsync(mailbox);
    internal DeviceRequestAlerts Requests { get; }
    internal bool DeviceConnected => browser.Connected;
    internal string DeviceConnectionStatus => DeviceConnected ? "已连接" : browser.ReconnectingDevice ? "连接中" : browser.Pairing ? "正在配对" : "未连接";
    internal string DeviceDisplayName => browser.Connected ? browser.PeerName : "还未连接设备";
    internal bool CacheCleaning { get; private set; }
    internal string ReceiveDirectory => state.ReceiveDirectory;
    internal string LocalProfilePath => state.DataDirectory;
    internal event Action? ConnectionViewChanged;
    internal event Action? WorkspaceContentsChanged;
    private App Program => (App)Application.Current;

    public MainWindow(RelayState state) : this(state,new Uri(BrowserPairing.DefaultService)) { }

    internal MainWindow(RelayState state,Uri pairingService,Func<CancellationToken,Task<bool>>? ipv6Probe=null)
    {
        this.state = state;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        SizeChanged+=(_,_)=>AdaptFrame();
        state.PropertyChanged+=(_,e)=>
        {
            if (e.PropertyName is nameof(state.CompactNavigation) or nameof(state.Machine)) AdaptFrame();
        };
        Requests = new(this);
        DataContext = state;
        cache = new(state);
        browser = new(this,cache,pairingService,state);
        ipv6Status=new(this,ipv6Probe ?? NetworkDiagnostics.CanReachIpv6Async);
        workspaceFolder = new(SharedFiles.Root,state.DataDirectory,state.IsDefaultProfile,state.CacheKey);
        RetiredWorkspaceDrive.Remove(SharedFiles.Root);
        localFiles=new(this,SharedFiles,()=>browser.CaptureGroupSender(browser.SelectedGroup,this),
            pickFiles:()=>PickForGroupAsync(false,this,null));
        LocalFilesHost.Content=localFiles;
        EnableFileDrop(LocalCard,()=>null);
        ConfigureWorkspace();
        InitializeGroupWorkspaceWatch();
        _ = Task.Run(() => SharedFiles.PruneAbandonedParts(DateTime.UtcNow.AddDays(-7)));
        BrowserActivity.Content = browser.ActivityPanel;
        var liveTransfers=new TransferActivity.Strip();
        WorkbenchGroups.Children.Insert(0,liveTransfers);
        browser.ActivityPanel.ActiveChanged+=(waiting,active,stopped)=>
        {
            liveTransfers.ShowActive(Activity);
            ActivityTab.Content=waiting>0 ? $"传输活动 · {waiting} 项待确认" : active>0 ? $"传输活动 · {active} 项进行中" :
                stopped>0 ? $"传输活动 · {stopped} 项需处理" : "传输活动";
            AutomationProperties.SetName(ActivityTab,ActivityTab.Content.ToString());
            liveStatus=waiting>0 ? $"{waiting} 项待确认" : active>0 ? $"{active} 项进行中" : stopped>0 ? $"{stopped} 项需处理" : null;
            AutomationProperties.SetName(LiveActivity,"查看传输 · "+liveStatus);
            LiveActivity.ToolTip="查看传输 · "+liveStatus;
            Glyph.SetIcon(LiveActivity,waiting>0 ? "bell" : active>0 ? "transfer" : "pause");
            RefreshLiveAction();
        };
        pages = new() { ["Connect"] = browser.PairingPanel, ["Clipboard"] = ClipboardPage(), ["Inbox"] = InboxPage(),
            ["Usage"] = new UsagePage(Usage) };
        ConfigureSettings();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && state.Options.FirstRunGuideCompleted == false && !initialGuidePresented)
                ShowGuide();
        };
        DesktopShell.IsVisibleChanged += (_, _) =>
        {
            if (DesktopShell.IsVisible && WindowState!=WindowState.Minimized) CheckNetworkStatus();
        };
        browser.CloudStatus.Changed+=RefreshNetworkStatus;
        ipv6Status.Changed+=RefreshNetworkStatus;
        RefreshNetworkStatus();
        RefreshConnectionView();
        toastClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        toastClock.Tick += (_, _) => DismissToast();
        importClock.Tick += (_, _) =>
        {
            if (ImportFeedback.IsMouseOver || ImportFeedback.IsKeyboardFocusWithin) return;
            importClock.Stop();
            ImportFeedback.Visibility=Visibility.Collapsed;
        };
        RenderQuickAccess();
        cacheClock = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromHours(1) };
        cacheClock.Tick += async (_, _) => await CleanCacheAsync(manual:false);
        state.Notice += ToastMessage;
        if (state.Options.FirstRunGuideCompleted != false && state.StartPage != "Workspace")
        {
            if (state.StartPage == "Activity") SetWorkbenchActivity(true);
            else Switch(state.StartPage);
        }
        SourceInitialized += (_, _) =>
        {
            var hwnd=new WindowInteropHelper(this).Handle;
            WindowTaskbar.SetWorkbench(hwnd);
            if (HwndSource.FromHwnd(hwnd) is { } source)
                clipboardBridge = new(source, ClipboardFeedback, () => browser.ClipboardBinding, RecordBoundClipboard,browser.ShareClipboardAsync,browser.ShareClipboardFilesAsync);
            browser.CloudStatus.Start();
            ipv6Status.Start();
        };
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            Glyph.SetIcon(MaximizeButton, maximized ? "restore" : "maximize");
            string label = maximized ? "还原窗口" : "最大化";
            AutomationProperties.SetName(MaximizeButton, label);
            MaximizeButton.ToolTip = label;
            if (IsVisible && WindowState!=WindowState.Minimized) CheckNetworkStatus();
        };
    }

    private void AdaptFrame()
    {
        bool narrow=ActualWidth<850, small=ActualHeight<600;
        PairButton.Content=ActualWidth<820 ? null : "配对设备";
        WidgetButton.Content=ActualWidth<950 ? null : "小组件";
        ToolbarAppearance.Tag=ActualWidth<900 ? "CompactAppearance" : null;
        ToolbarAppearance.Width=ActualWidth<900 ? 57 : 116;
        compactNavigation=narrow || state.CompactNavigation;
        RailColumn.Width=new GridLength(compactNavigation ? 70 : 170);
        RailPanel.Padding=small ? new(11,12,11,9) : new(12,20,12,14);
        foreach (var nav in new[] { WorkNav, ConnectNav, ClipNav, InboxNav, UsageNav, SettingsNav })
            nav.HorizontalContentAlignment=compactNavigation ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        AccountLabel.Visibility=compactNavigation ? Visibility.Collapsed : Visibility.Visible;
        AccountIcon.Margin=compactNavigation ? new(0) : new(0,0,9,0);
        Account.Padding=compactNavigation ? new(2,4,2,4) : new(6,7,6,7);
        Account.ToolTip=state.Machine+" · 修改本机名称";
        WorkHeading.Visibility=compactNavigation || small ? Visibility.Collapsed : Visibility.Visible;
        PageIntro.Visibility=small ? Visibility.Collapsed : Visibility.Visible;
        WelcomeArt.Height=small ? 100 : 125;
        NoGroups.Padding=small ? new(18,8,16,8) : new(23,17,18,17);
        localFiles?.CompactDropZone(small);
        FinderButton.Margin=new(0,0,0,small ? 9 : 22);
        FinderButton.HorizontalContentAlignment=compactNavigation ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        FinderButton.Content=compactNavigation ? null : FinderLabel;
        RefreshLiveAction();
    }

    private void RefreshLiveAction()
    {
        LiveActivity.Visibility=liveStatus is not null && !(state.Page=="Workspace" && ActivityTab.IsChecked==true)
            ? Visibility.Visible : Visibility.Collapsed;
        LiveActivity.Content=compactNavigation ? null : liveStatus;
    }

    internal void ToastMessage(string message)
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            Program.WidgetNotice(message);
            return;
        }
        ToastText.Text = message.Length > 470 ? message[..470] + "…" : message;
        Toast.Visibility = Visibility.Visible;
        toastClock.Stop();
        toastClock.Start();
    }

    private void DismissToast()
    {
        toastClock.Stop();
        Toast.Visibility=Visibility.Collapsed;
    }
    private void HideToast(object sender,RoutedEventArgs e) => DismissToast();
    private void HideImport(object sender,RoutedEventArgs e)
    {
        importClock.Stop();
        ImportFeedback.Visibility=Visibility.Collapsed;
    }

    private void Switch(string page)
    {
        if (state.Page!=page) DismissToast();
        state.Page = page;
        WorkNav.IsChecked = page == "Workspace"; ConnectNav.IsChecked = page == "Connect";
        ClipNav.IsChecked = page == "Clipboard"; UsageNav.IsChecked = page == "Usage"; SettingsNav.IsChecked = page == "Settings";
        InboxNav.IsChecked = page == "Inbox";
        bool settings = page == "Settings";
        SearchSettings.Visibility = SettingsHost.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        SettingsHost.Content = settings ? settingsTabs : null;
        PageScroll.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        WorkspacePage.Visibility = page == "Workspace" ? Visibility.Visible : Visibility.Collapsed;
        OtherPage.Content = settings ? null : pages.GetValueOrDefault(page);
        OtherPage.Visibility = OtherPage.Content is null ? Visibility.Collapsed : Visibility.Visible;
        PageScroll.ScrollToTop();
        if (settings) SettingsScroll?.ScrollToTop();
        RefreshLiveAction();
        UpdateConnectionBadge();
    }

    private void Navigate(object sender, RoutedEventArgs e)
    { if (sender is FrameworkElement { Tag: string name }) Switch(name); }
    internal void ShowDevicePage() => Switch("Connect");
    private void GoConnect(object sender, RoutedEventArgs e) => browser.AddDevice();
    private void CreatePair(object sender, RoutedEventArgs e) => browser.CreatePair();
    private void JoinPair(object sender, RoutedEventArgs e) => browser.JoinPair();
    private void OpenRemoteAccess(object sender, RoutedEventArgs e) => browser.OpenRemoteAccessSettings();

    internal void RefreshConnectionView()
    {
        RefreshDeviceViews(notify:false);
        localFiles.CanSend(DeviceConnected,browser.PeerName,browser.SelectedGroup);
        NoGroups.Visibility=browser.HasGroups ? Visibility.Collapsed : Visibility.Visible;
        RefreshClipboardBinding();
        diskWatch?.SetPeer(state.Options.ShareFolderWrites ? FileConnection : null);
        ConnectionViewChanged?.Invoke();
    }

    internal void RefreshDeviceViews(bool notify=true)
    {
        RefreshDeviceStatus();
        browser.RenderWorkbench(GroupCards);
        UpdateConnectionBadge();
        if (notify) ConnectionViewChanged?.Invoke();
    }

    private void UpdateConnectionBadge()
    {
        var groups=browser.OnlineGroups;
        bool aggregate=state.Page=="Workspace";
        bool active=aggregate ? groups>0 : DeviceConnected;
        ConnectionBadge.Visibility=(state.Page is "Workspace" or "Connect" or "Clipboard") && (active || browser.Pairing || browser.ReconnectingDevice)
            ? Visibility.Visible : Visibility.Collapsed;
        ConnectionStatus.Text=aggregate && active ? $"{groups} 个组已连接" : active ? "已连接" :
            browser.ReconnectingDevice ? "连接中" : browser.Pairing ? "正在配对" : "未连接";
        ConnectionBadge.SetResourceReference(Border.BackgroundProperty, active ? "SuccessFill" : "Inset");
        ConnectionBadge.SetResourceReference(Border.BorderBrushProperty, active ? "SuccessFill" : "Line");
        ConnectionDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, active ? "Success" : "Soft");
        ConnectionStatus.SetResourceReference(TextBlock.ForegroundProperty, active ? "Success" : "Soft");
    }

    private void RefreshDeviceStatus()
    {
        var (deviceStatus, deviceBrush) = browser.HasConnectedDevice ? ("已连接", "Success") :
            browser.ReconnectingDevice ? ("连接中", "Accent") :
            browser.PairingAnyDevice ? ("配对中", "Accent") : ("未连接", "InputLine");
        TitleDeviceStatus.Text = "设备 · " + deviceStatus;
        TitleDeviceStatus.ToolTip = "设备连接：" + deviceStatus + "（所有设备组）";
        TitleDeviceDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, deviceBrush);
    }

    private void CheckNetworkStatus()
    {
        _=browser.CloudStatus.CheckAsync();
        _=ipv6Status.CheckAsync();
    }

    private void RefreshNetworkStatus()
    {
        RenderNetworkStatus(browser.CloudStatus,"Cloudflare",TitleCloudRefresh,TitleCloudStatus,TitleCloudDot,
            "可访问在线配对服务。","将自动重试，也可点击立即刷新。附近配对和已建立的直连不受影响。");
        RenderNetworkStatus(ipv6Status,"IPv6",TitleIpv6Refresh,TitleIpv6Status,TitleIpv6Dot,
            "已通过不经代理的公网 IPv6 直连检测。","无法直连公网 IPv6。将自动重试，也可点击立即刷新。");
    }

    private static void RenderNetworkStatus(ReachabilityProbe probe,string name,Button button,TextBlock label,Ellipse dot,
        string availableHint,string unavailableHint)
    {
        var (status,brush,hint)=probe.Available switch
        {
            true => ("可用","Success",availableHint),
            false when probe.Checking => ("重连中","InputLine",$"正在重新检测 {name}。"),
            false => ("不可用","Warn",unavailableHint),
            null => ("检测中","InputLine",$"正在检测 {name}。")
        };
        bool canRefresh=probe.CanRefresh;
        label.Text=name+" · "+status;
        label.TextDecorations=canRefresh ? TextDecorations.Underline : null;
        button.ToolTip=hint;
        button.IsEnabled=canRefresh;
        button.Cursor=canRefresh ? Cursors.Hand : Cursors.Arrow;
        AutomationProperties.SetName(button,label.Text);
        AutomationProperties.SetHelpText(button,hint);
        dot.SetResourceReference(Shape.FillProperty,brush);
    }

    private async void RefreshNetworkStatusClicked(object sender,RoutedEventArgs e)
    {
        var probe=sender==TitleIpv6Refresh ? ipv6Status : browser.CloudStatus;
        if (probe.CanRefresh) await probe.CheckAsync();
    }

    internal void RecordReceived(Guid id,string path,long size,bool temporary=false,bool notify=false) =>
        state.RecordReceived(id,path,size,temporary,notify);
    internal void ShowWorkspaceAfterPairing()
    {
        if (state.Page == "Connect") ShowFiles();
    }

    internal void SetRemoteViewFocus(bool active) => Program.SetRemoteViewFocus(active);

    private void ShowWidget(object sender, RoutedEventArgs e) => Program.ShowWidget();
    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
    private void MoveWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        if (e.ClickCount == 2) ToggleMaximize();
        else if (WindowState == WindowState.Normal && e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
    private void Hotkeys(object sender, KeyEventArgs e)
    {
        if (GuideHost.Visibility == Visibility.Visible) return;
        if (e.Key == Key.W && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) { Program.ShowWidget(); e.Handled = true; }
        if (e.Key == Key.F && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (!e.IsRepeat) FindFiles();
            e.Handled=true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        switch (e.Key)
        {
            case Key.O: _=PickForGroupAsync(false,this,browser.SelectedGroup,reveal:true); break;
            case Key.V when state.Page=="Workspace" && GroupsTab.IsChecked==true &&
                Keyboard.FocusedElement is not (TextBoxBase or PasswordBox):
                if (!e.IsRepeat) PasteFromExplorer();
                break;
            case Key.N: browser.AddDevice(); break;
            case Key.K: if (!e.IsRepeat) FindDestination(); break;
            case Key.J: Switch("Inbox"); break;
            case Key.T: ShowActivity(); break;
            case Key.OemComma: Switch("Settings"); break;
            case Key.F when state.Page == "Settings": if (!e.IsRepeat) FindDestination(settings:true); break;
            case Key.F when state.Page == "Inbox": inboxSearch.FocusSearch(); break;
            case Key.F when state.Page == "Connect": if (!e.IsRepeat) FindDestination(); break;
            case Key.F when state.Page=="Workspace" && ActivityTab.IsChecked==true:
                browser.ActivityPanel.FocusSearch();
                break;
            case Key.F when state.Page=="Workspace" && GroupsTab.IsChecked==true:
                if (!browser.FocusFileSearch(localFiles)) ToastMessage("当前工作区还没有可搜索的文件。");
                break;
            case Key.F when state.Page=="Clipboard":
                if (clipFilters.IsVisible) clipSearch.FocusSearch();
                else ToastMessage("还没有可搜索的剪贴板记录。");
                break;
            case Key.D1: Switch("Workspace"); break;
            case Key.D2: Switch("Connect"); break;
            case Key.D3: Switch("Clipboard"); break;
            case Key.D4: Switch("Usage"); break;
            case Key.D5: Switch("Settings"); break;
            default: return;
        }
        e.Handled=true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Program.Quitting) { e.Cancel = true; if (state.TrayOnClose) Hide(); else Program.Quit(); }
        base.OnClosing(e);
        if (!e.Cancel) WindowTaskbar.Clear(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        cacheClock.Stop();
        importClock.Stop();
        toastClock.Stop();
        groupDiskWatch?.Dispose();
        clipboardBridge?.Dispose();
        diskWatch?.Dispose();
        try { workspaceFolder.Remove(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        ipv6Status.Dispose();
        browser.Dispose();
        base.OnClosed(e);
    }

    private void CreateWorkbenchGroup(object sender,RoutedEventArgs e)
    {
        GroupsTab.IsChecked=true;
        SetWorkbenchActivity(false);
        browser.CreateWorkbenchGroup();
    }
    private void ShowWorkspaceGroups(object sender,RoutedEventArgs e) => SetWorkbenchActivity(false);
    private void ShowWorkspaceActivity(object sender,RoutedEventArgs e) => SetWorkbenchActivity(true);
    private void OpenLiveActivity(object sender, RoutedEventArgs e) => ShowActivity(currentOnly:true);
    private void ShowActivity(bool currentOnly=false)
    {
        Switch("Workspace");
        SetWorkbenchActivity(true);
        if (currentOnly) Activity.FocusCurrent();
        ShowGroupCard(BrowserActivity);
    }
    internal void ShowFiles(FrameworkElement? target=null)
    {
        Switch("Workspace");
        SetWorkbenchActivity(false);
        if (target is not null) ShowGroupCard(target);
    }
    private void SetWorkbenchActivity(bool active)
    {
        GroupsTab.IsChecked=!active;
        ActivityTab.IsChecked=active;
        WorkbenchGroups.Visibility=active ? Visibility.Collapsed : Visibility.Visible;
        BrowserActivity.Visibility=active ? Visibility.Visible : Visibility.Collapsed;
        if (active && importClock.IsEnabled) { importClock.Stop(); ImportFeedback.Visibility=Visibility.Collapsed; }
        RefreshLiveAction();
        PageScroll.ScrollToTop();
    }

    private async void PickLocalFiles(object sender,RoutedEventArgs e) => await PickForGroupAsync(false,this,null);
    private async void PickLocalFolder(object sender,RoutedEventArgs e) => await PickForGroupAsync(true,this,null);
    private void PasteLocal(object sender,RoutedEventArgs e) => PasteFromExplorer();

    private async void PasteFromExplorer()
    {
        try { await PasteLocalFiles(Clipboard.GetDataObject()); }
        catch (Exception ex) when (ex is ExternalException or IOException or InvalidOperationException or NotSupportedException)
        { ToastMessage("暂时无法读取剪贴板，请重新复制文件后再试。"); }
    }

    internal Task PasteLocalFiles(IDataObject? data)
    {
        if (data is null || !data.GetDataPresent(DataFormats.FileDrop,false) || ClipboardBridge.ReadFileCopy(data) is not { } paths)
        {
            ToastMessage("请在资源管理器中复制文件或文件夹。为保留原件，这里不接受剪切。");
            return Task.CompletedTask;
        }
        // Paste has a fixed local destination. Never infer consent to send from the active group.
        ShowFiles(LocalCard);
        localFiles.ShowRoot();
        return ImportIntoAsync(paths,null,this);
    }

    internal static string[]? PickWorkspacePaths(bool folder,Window owner,WorkspaceFiles files,string? peer=null)
    {
        string kind=folder ? "文件夹" : "文件";
        string title=peer is null ? $"添加{kind}到共享工作区" : $"选择发给 {peer} 的{kind}";
        if (folder)
        {
            var folders=new OpenFolderDialog { Title=title,Multiselect=true,InitialDirectory=files.Root };
            return folders.ShowDialog(owner)==true ? folders.FolderNames : null;
        }
        var dialog=new OpenFileDialog { Title=title,Multiselect=true,InitialDirectory=files.Root };
        return dialog.ShowDialog(owner)==true ? dialog.FileNames : null;
    }

    internal async Task PickForGroupAsync(bool folder,Window owner,object? group,bool reveal=false)
    {
        if (ChangingWorkspace) { state.Say("共享工作区正在处理文件，请稍候。"); return; }
        if (browser.WorkspaceFor(group) is not { } files) return;
        var send=browser.CaptureGroupSender(group,owner);
        if (PickWorkspacePaths(folder,owner,files) is not { } paths) return;
        if (!ReferenceEquals(browser.WorkspaceFor(group),files)) { ToastMessage("目标工作区已更改，请重新选择。"); return; }
        if (reveal) ShowFiles();
        await ImportIntoAsync(paths,files,browser.WorkspaceName(group),send,notice:owner is WidgetWindow widget ? widget.Notice : null);
    }

    internal Task SendSelectedPathsAsync(string[] paths,Window? sendOwner = null) =>
        ImportIntoAsync(paths,browser.SelectedGroup,sendOwner);

    private Task ImportIntoAsync(string[] paths,object? group,Window? owner=null) =>
        browser.WorkspaceFor(group) is { } files
            ? ImportIntoAsync(paths,files,browser.WorkspaceName(group),browser.CaptureGroupSender(group,owner),
                notice:owner is WidgetWindow widget ? widget.Notice : null)
            : Task.CompletedTask;

    internal WidgetWindow CreateRemoteTransferWidget(WidgetWindow.RemoteTransfer transfer) => new(state,this,transfer);

    internal Task ImportRemoteFilesAsync(string[] paths,WidgetWindow.RemoteTransfer transfer,Action<string> notice) =>
        ImportIntoAsync(paths,transfer.Target.Workspace(),"共享文件区",transfer.Target.Send,transfer.Available,notice);

    private async Task ImportIntoAsync(string[] paths,WorkspaceFiles files,string workspaceName,
        Func<IReadOnlyList<Source>,Task>? send,Func<bool>? canSend=null,Action<string>? notice=null)
    {
        if (ChangingWorkspace) { (notice ?? state.Say)("共享工作区正在处理文件，请稍候。"); return; }
        importing = true;
        using var stop=importStop=new CancellationTokenSource();
        Report("clock","正在存入工作区","正在读取文件和文件夹…");
        var progress = new Progress<(int Saved, int Total)>(step =>
        {
            if (stop!=importStop) return;
            ImportDetail.Text = $"{step.Saved} / {step.Total} 项";
            ImportProgress.IsIndeterminate = step.Saved == 0;
            ImportProgress.Maximum = Math.Max(1,step.Total);
            ImportProgress.Value = step.Saved;
        });
        var copying=new Progress<(string File,long Count,long Size)>(step=>
        {
            if (stop!=importStop || step.Size<=0) return;
            ImportDetail.Text=$"{Path.GetFileName(step.File)}  ·  {FileSize.Format(step.Count)} / {FileSize.Format(step.Size)}";
            ImportProgress.IsIndeterminate=false;
            ImportProgress.Maximum=step.Size;
            ImportProgress.Value=step.Count;
        });
        IReadOnlyList<Source> items;
        try
        {
            items = await Task.Run(() => files.ImportAsync(paths,progress,copying,stop.Token));
            stop.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Report("folder","已取消添加","已存入工作区的文件会保留，未发送给其他设备。");
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Report("alert","未能添加全部文件",
                "已经写入的文件仍在工作区。" + ex.Message);
            return;
        }
        finally
        {
            importing = false;
            importStop=null;
            UpdateWorkspaceViews();
        }
        if (items.Count == 0) { Report("folder","没有可添加的文件","空文件夹和符号链接会跳过。"); return; }
        bool ready=send is not null && canSend?.Invoke()!=false;
        Report("check","已存入"+workspaceName,
            $"{items.Count} 项 · " + (ready ? "发送进度可在「传输活动」查看" : "已保存在本机"));
        if (ready) await send!(items);

        void Report(string icon,string title,string detail)
        {
            ShowImport(icon,title,detail,announce:notice is null);
            notice?.Invoke(title+" · "+detail);
        }
    }

    private void ShowImport(string icon,string title,string detail,bool announce=true)
    {
        var key = icon switch { "check" => "Success", "alert" => "Warn", _ => "Accent" };
        importClock.Stop();
        if (icon=="check") importClock.Start();
        ImportFeedback.SetResourceReference(Border.BackgroundProperty,icon switch { "check"=>"SuccessFill", "alert"=>"WarnFill", _=>"Tint" });
        ImportIcon.Kind = icon;
        ImportIcon.SetResourceReference(ForegroundProperty,key);
        ImportTitle.Text = title;
        ImportDetail.Text = detail;
        ImportProgress.Visibility = icon == "clock" ? Visibility.Visible : Visibility.Collapsed;
        ImportProgress.IsIndeterminate = icon == "clock";
        DismissImport.Visibility = icon == "clock" ? Visibility.Collapsed : Visibility.Visible;
        CancelImport.Visibility = icon == "clock" ? Visibility.Visible : Visibility.Collapsed;
        ImportFeedback.Visibility = Visibility.Visible;
        if (UIElementAutomationPeer.FromElement(ImportTitle) is { } peer) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        if (announce && icon != "clock" && (!IsVisible || WindowState == WindowState.Minimized)) state.Say(title + " · " + detail);
    }

    private Task ShareFilesAsync(object target, IReadOnlyList<Source> items) =>
        browser.ShareToSinglePeerAsync(target,items);

    private void ConfigureWorkspace()
    {
        try
        {
            SharedFiles.Open();
            diskWatch ??= new(SharedFiles, Dispatcher, ShareFilesAsync, state.Say, UpdateWorkspaceViews);
            diskWatch.SetPeer(state.Options.ShareFolderWrites ? FileConnection : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return; }

        try
        {
            var inThisPc = state.Options.ShowWorkspaceInThisPc;
            workspaceFolder.SetVisible(inThisPc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { }
    }

    internal void OpenWorkspaceFolder() => OpenWorkspace(WidgetWorkspace);
    internal void OpenWorkspace(WorkspaceFiles files)
    {
        try { files.Open(); OpenDir(files.Root,create:false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { state.Say("无法打开该工作区。"); }
    }
    private void OpenLocalWorkspace(object sender,RoutedEventArgs e) => OpenWorkspace(SharedFiles);
    internal void OpenRemovedWorkspaceFolder() => OpenRemovedWorkspaceFolder(SharedFiles);
    internal void OpenRemovedWorkspaceFolder(WorkspaceFiles files)
    {
        try { ReceivePaths.CheckChain(files.RemovedRoot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { state.Say("无法打开已移除文件夹。"); return; }
        OpenDir(files.RemovedRoot);
    }
    private WorkspaceWatch? groupDiskWatch;
    private void InitializeGroupWorkspaceWatch()
    {
        try
        {
            groupDiskWatch=new(new WorkspaceFiles(GroupWorkspaceRoot),Dispatcher,(_,_)=>Task.CompletedTask,state.Say,UpdateWorkspaceViews);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private void UpdateWorkspaceViews()
    {
        localFiles.Refresh();
        browser.RefreshWorkbenchFiles();
        WorkspaceContentsChanged?.Invoke();
    }

    internal bool CanRemoveWorkspaceItems => !ChangingWorkspace && !browser.WorkspaceBusy && !Program.Quitting;
    internal async Task<(int Removed, int Failed)?> RemoveWorkspaceItemsAsync(WorkspaceFiles files,WorkspaceEntry[] entries)
    {
        if (!CanRemoveWorkspaceItems || browser.InUse(files,entries)) return null;
        removingWorkspaceItems = true;
        try
        {
            return await Task.Run(() =>
            {
                int removed = 0;
                foreach (var entry in entries)
                {
                    try { files.MoveToRemoved(entry); removed++; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                return (removed, entries.Length - removed);
            });
        }
        finally
        {
            removingWorkspaceItems = false;
            UpdateWorkspaceViews();
        }
    }

    internal void EnableFileDrop(Border area,Func<object?> target)
    {
        area.AllowDrop=true;
        void Reset() => area.SetResourceReference(Border.BorderBrushProperty,"Line");
        area.DragOver+=(_,e)=>{
            if (!FileDrop.IsExternalFile(e.Data)) return;
            e.Effects=!ChangingWorkspace && FileDrop.CanAccept(e) ? DragDropEffects.Copy : DragDropEffects.None;
            area.SetResourceReference(Border.BorderBrushProperty,e.Effects==DragDropEffects.Copy ? "Accent" : "Line");
            e.Handled=true;
        };
        area.DragLeave+=(_,_)=>Reset();
        area.Drop+=async (_,e)=>{
            if (!FileDrop.IsExternalFile(e.Data)) return;
            Reset();
            var paths=ChangingWorkspace ? null : FileDrop.Paths(e);
            e.Effects=paths is null ? DragDropEffects.None : DragDropEffects.Copy;
            e.Handled=true;
            if (paths is not null) await ImportIntoAsync(paths,target());
        };
    }

    internal void ShowGroupCard(FrameworkElement card) =>
        Dispatcher.InvokeAsync(()=>card.BringIntoView(),DispatcherPriority.Loaded);
    internal void ScrollWorkbenchDrag(DragEventArgs drag)
    {
        var y=drag.GetPosition(PageScroll).Y;
        if (y<32) PageScroll.ScrollToVerticalOffset(Math.Max(0,PageScroll.VerticalOffset-18));
        else if (y>PageScroll.ActualHeight-32) PageScroll.ScrollToVerticalOffset(PageScroll.VerticalOffset+18);
    }

    internal void Locate(string path)
    {
        if (!Path.Exists(path)) { state.Say("文件或文件夹已移动或删除。"); return; }
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (Win32Exception) { state.Say("无法打开资源管理器。"); }
    }

    internal void RevealWorkspaceEntry(string path, bool isFolder)
    {
        if (isFolder && Directory.Exists(path)) OpenDir(path, create: false);
        else Locate(path);
    }

    private void OpenDir(string directory, bool create = true)
    {
        try
        {
            if (create) Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { state.Say("无法打开该文件夹。"); }
    }

    internal bool CopyPrivate(string value, string notification)
    {
        if (value.Length == 0) return false;
        var data = new DataObject();
        data.SetText(value);
        return WritePrivateClipboard(ClipboardBridge.MarkLocalCopy(data,includeInHistory:false),notification);
    }

    internal bool WritePrivateClipboard(DataObject data,string notification)
    {
        try
        {
            Clipboard.SetDataObject(data,true);
            state.Say(notification);
            return true;
        }
        catch (ExternalException) { state.Say("剪贴板正被其他应用占用，请重试。"); return false; }
    }

    private FrameworkElement ClipboardPage()
    {
        var page=new StackPanel();
        AddClipboardBinding(page);
        return page;
    }

    private Window NewUtilityWindow(string title, double width) => new PopupWindow(title, width, this)
    { Content = new StackPanel { Margin = new(24,8,24,24) } };

    internal int Prompt(string title, string detail, (string Text, int Code)[] choices, CancellationToken ct = default, Window? owner = null, string? confirmIcon = null)
    {
        if (ct.IsCancellationRequested || Program.Quitting) return 0;
        owner ??= Program.PromptOwner();
        var stack = new StackPanel { Margin = new(22,8,22,22) };
        var window = new PopupWindow(title, 465, owner) { Content = stack };
        var info = Label(stack, detail, 9); info.MaxHeight = 240;
        var actions = Actions(stack); actions.HorizontalAlignment = HorizontalAlignment.Right;
        int result = 0;
        foreach (var (text, code) in choices)
        {
            var button = Action(actions, text, () => { result = code; window.Close(); }, code == 1,
                confirmIcon is null ? null : code == 0 ? "close" : confirmIcon);
            button.IsCancel = code == 0;
        }
        using var registration = ct.Register(() => Dispatcher.BeginInvoke(() => { if (window.IsVisible) window.Close(); }));
        if (!ct.IsCancellationRequested) window.ShowDialog();
        return result;
    }

    private StackPanel Card(Panel outer, string title, string? detail, string? icon = null)
    {
        var border = new Border { Style = (Style)FindResource("Card"), Margin = new(0, 0, 0, 14) };
        var stack = new StackPanel(); border.Child = stack; outer.Children.Add(border);
        stack.Children.Add(CardHeading(title, icon));
        if (detail is not null) Label(stack, detail, 0);
        return stack;
    }

    internal static FrameworkElement CardHeading(string title, string? icon)
    {
        var heading = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(StyleProperty, "Heading");
        var row = new DockPanel { Margin = new(0, 0, 0, 6) };
        if (icon is not null)
        {
            var tile = new Border { Child = new Glyph { Kind = icon }, Margin = new(0, 0, 9, 0) };
            tile.SetResourceReference(StyleProperty, "IconTile");
            DockPanel.SetDock(tile, Dock.Left);
            row.Children.Add(tile);
        }
        row.Children.Add(heading);
        return row;
    }

    private TextBlock Label(Panel parent, string text, int top = 8)
    {
        var item = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, top, 0, 5), Style = (Style)FindResource("Low") };
        parent.Children.Add(item); return item;
    }
    private TextBlock BoundText(Panel parent, string property)
    { var item = Label(parent, "", 4); Bind(item, TextBlock.TextProperty, property); return item; }
    private static WrapPanel Actions(Panel parent)
    { var panel = new WrapPanel { Margin = new(0, 10, 0, 2) }; parent.Children.Add(panel); return panel; }
    private Button Action(Panel parent, string text, Action action, bool primary = false, string? icon = null)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 0, 6, 4) };
        if (icon is not null) Glyph.SetIcon(button, icon);
        if (primary) button.Style = (Style)FindResource("Primary");
        button.Click += (_, _) => action(); parent.Children.Add(button); return button;
    }
    private static TextBox Input(Panel? parent, string? property, string name, int max, bool readOnly = false)
    {
        var item = new TextBox { MaxLength = max, IsReadOnly = readOnly };
        AutomationProperties.SetName(item, name);
        if (property is not null) Bind(item, TextBox.TextProperty, property, !readOnly);
        parent?.Children.Add(item);
        return item;
    }
    private static CheckBox Toggle(Panel parent, string text, string property)
    {
        var box = new CheckBox { Content = text }; Bind(box, ToggleButton.IsCheckedProperty, property, true); parent.Children.Add(box); return box;
    }
    private static void Bind(FrameworkElement item, DependencyProperty target, string property, bool twoWay = false) =>
        item.SetBinding(target, new Binding(property) { Mode = twoWay ? BindingMode.TwoWay : BindingMode.OneWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
}

public sealed class FalseVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
public sealed class FileLabel : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is string x ? Path.GetFileName(x) :
        value is long size ? FileSize.Format(size) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
