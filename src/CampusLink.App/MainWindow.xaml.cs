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

namespace CampusLink.App;

public partial class MainWindow : Window
{
    private readonly RelayState state;
    private readonly DispatcherTimer toastClock;
    private readonly Dictionary<string, FrameworkElement> pages;
    private readonly BrowserWorkspace browser;
    private readonly CacheLocations cache;
    private readonly DispatcherTimer cacheClock;
    private ClipboardBridge? clipboardBridge;
    private readonly WorkspaceShellFolder workspaceFolder;
    private WorkspaceWatch? diskWatch;
    private bool importing, removingWorkspaceItems;
    internal bool ChangingWorkspace => importing || removingWorkspaceItems;
    internal WorkspaceFiles SharedFiles => state.Workspace;
    private object? FileConnection => browser.FileConnection;
    internal bool InMeshRoom => browser.InRoom;
    internal bool WebSessionBusy => browser.SessionBusy;
    internal bool DeviceConnected => browser.Connected;
    internal string DeviceConnectionStatus => DeviceConnected ? "已连接" : browser.Pairing ? "正在配对" : "未连接";
    internal string DeviceDisplayName => browser.Connected ? browser.PeerName : "还未连接设备";
    internal bool CacheCleaning { get; private set; }
    internal string ReceiveDirectory => state.ReceiveDirectory;
    internal string LocalProfilePath => state.DataDirectory;
    internal event Action? ConnectionViewChanged;
    internal event Action? WorkspaceContentsChanged;
    private App Program => (App)Application.Current;

    public MainWindow(RelayState state) : this(state,new Uri(BrowserPairing.DefaultService)) { }

    internal MainWindow(RelayState state,Uri pairingService)
    {
        this.state = state;
        InitializeComponent();
        DataContext = state;
        cache = new(state);
        browser = new(this,cache,pairingService);
        workspaceFolder = new(SharedFiles.Root,state.DataDirectory,state.IsDefaultProfile,state.CacheKey);
        RetiredWorkspaceDrive.Remove(SharedFiles.Root);
        ConfigureWorkspace();
        FileBrowser.IsVisibleChanged += (_, _) => RefreshVisibleFiles();
        _ = Task.Run(() => SharedFiles.PruneAbandonedParts(DateTime.UtcNow.AddDays(-7)));
        BrowserActivity.Content = browser.ActivityPanel;
        pages = new() { ["Connect"] = browser.PairingPanel, ["Clipboard"] = ClipboardPage(), ["Settings"] = OptionsPage() };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && state.Options.FirstRunGuideCompleted == false && !initialGuidePresented)
                ShowGuide();
        };
        RefreshConnectionView();
        toastClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        toastClock.Tick += (_, _) => { toastClock.Stop(); Toast.Visibility = Visibility.Collapsed; };
        cacheClock = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromHours(1) };
        cacheClock.Tick += async (_, _) => await CleanCacheAsync(manual:false);
        state.Notice += ToastMessage;
        SourceInitialized += (_, _) =>
        {
            if (HwndSource.FromHwnd(new WindowInteropHelper(this).Handle) is { } source)
                clipboardBridge = new(source, ClipboardFeedback, () => browser.ClipboardBinding, RecordBoundClipboard,browser.ShareClipboardAsync);
        };
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            Glyph.SetIcon(MaximizeButton, maximized ? "restore" : "maximize");
            string label = maximized ? "还原窗口" : "最大化";
            AutomationProperties.SetName(MaximizeButton, label);
            MaximizeButton.ToolTip = label;
        };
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

    private void Switch(string page)
    {
        state.Page = page;
        WorkNav.IsChecked = page == "Workspace"; ConnectNav.IsChecked = page == "Connect";
        ClipNav.IsChecked = page == "Clipboard"; SettingsNav.IsChecked = page == "Settings";
        WorkspacePage.Visibility = page == "Workspace" ? Visibility.Visible : Visibility.Collapsed;
        OtherPage.Content = pages.GetValueOrDefault(page);
        OtherPage.Visibility = page == "Workspace" ? Visibility.Collapsed : Visibility.Visible;
        PageScroll.ScrollToTop();
    }

    private void Navigate(object sender, RoutedEventArgs e)
    { if (sender is FrameworkElement { Tag: string name }) Switch(name); }
    private void GoConnect(object sender, RoutedEventArgs e) => Switch("Connect");
    private void OpenDesktop(object sender, RoutedEventArgs e) => browser.OpenDesktop();
    private void OpenRemoteAccess(object sender, RoutedEventArgs e) => browser.OpenRemoteAccessSettings();

    internal void RefreshConnectionView()
    {
        bool active = DeviceConnected;
        ConnectionStatus.Text = DeviceConnectionStatus;
        ConnectionBadge.SetResourceReference(Border.BackgroundProperty, active ? "SuccessFill" : "Inset");
        ConnectionBadge.SetResourceReference(Border.BorderBrushProperty, active ? "SuccessFill" : "Line");
        ConnectionDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, active ? "Success" : "Soft");
        ConnectionStatus.SetResourceReference(TextBlock.ForegroundProperty, active ? "Success" : "Soft");
        ConnectionAction.Content = active || browser.Pairing ? "连接详情" : "配对设备";
        DesktopAction.Visibility = browser.DesktopAvailable ? Visibility.Visible : Visibility.Collapsed;
        ConnectionPeer.Text = DeviceDisplayName;
        ConnectionChannel.Text = active ? browser.Channel : "";
        ConnectionDetail.Text = browser.Detail;
        ConnectionDetail.ToolTip = ConnectionDetail.Text;
        WorkspaceImportHint.Text = InMeshRoom ? "拖入文件或文件夹，加入工作区后可选择接收设备。" : "拖入文件或文件夹。连接时共享，超过 100 MB 需对方确认；断开时保留在本机。";
        RefreshClipboardBinding();
        diskWatch?.SetPeer(state.Options.ShareFolderWrites ? FileConnection : null);
        foreach (var button in workspaceSendButtons) button.IsEnabled = active;
        ConnectionViewChanged?.Invoke();
    }

    internal void RecordReceived(Guid id,string path,long size,bool temporary=false,bool notify=false) =>
        state.RecordReceived(id,path,size,temporary,notify);
    internal void ShowWorkspaceAfterPairing()
    {
        if (state.Page == "Connect") Switch("Workspace");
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
        if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control) { PickFiles(sender, e); e.Handled = true; }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Program.Quitting) { e.Cancel = true; if (state.TrayOnClose) Hide(); else Program.Quit(); }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        cacheClock.Stop();
        workspaceBrowseClosed = true;
        clipboardBridge?.Dispose();
        diskWatch?.Dispose();
        try { workspaceFolder.Remove(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        browser.Dispose();
        base.OnClosed(e);
    }

    private async void PickFiles(object sender, RoutedEventArgs e) => await PickAsync(false, this);
    private async void PickFolder(object sender, RoutedEventArgs e) => await PickAsync(true, this);

    internal async Task PickAsync(bool folder, Window owner)
    {
        if (ChangingWorkspace) { state.Say("共享工作区正在处理文件，请稍候。"); return; }
        if (folder)
        {
            var dialog = new OpenFolderDialog { Title = "添加文件夹到共享工作区", Multiselect = true, InitialDirectory = SharedFiles.Root };
            if (dialog.ShowDialog(owner) == true) await SendSelectedPathsAsync(dialog.FolderNames, revealWorkspace:true, sendOwner:owner);
        }
        else
        {
            var dialog = new OpenFileDialog { Title = "添加文件到共享工作区", Multiselect = true, InitialDirectory = SharedFiles.Root };
            if (dialog.ShowDialog(owner) == true) await SendSelectedPathsAsync(dialog.FileNames, revealWorkspace:true, sendOwner:owner);
        }
    }

    internal async Task SendSelectedPathsAsync(string[] paths,bool revealWorkspace = false,Window? sendOwner = null)
    {
        if (ChangingWorkspace) { state.Say("共享工作区正在处理文件，请稍候。"); return; }
        var target = FileConnection;
        var roomTarget = browser.RoomIdentity;
        if (revealWorkspace) Switch("Workspace");
        importing = true;
        ChooseFilesButton.IsEnabled = ChooseFolderButton.IsEnabled = false;
        ShowImport("clock","正在存入工作区","正在读取文件和文件夹…");
        var progress = new Progress<(int Saved, int Total)>(step =>
        {
            if (!importing) return;
            ImportDetail.Text = $"{step.Saved} / {step.Total} 项";
            ImportProgress.IsIndeterminate = step.Saved == 0;
            ImportProgress.Maximum = Math.Max(1,step.Total);
            ImportProgress.Value = step.Saved;
        });
        IReadOnlyList<Source> items;
        try
        {
            items = await Task.Run(() => SharedFiles.ImportAsync(paths,progress));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowImport("alert","未能添加全部文件",
                "已经写入的文件仍在工作区。" + ex.Message);
            return;
        }
        finally
        {
            importing = false;
            ChooseFilesButton.IsEnabled = ChooseFolderButton.IsEnabled = true;
        }
        if (items.Count == 0) { ShowImport("folder","没有可添加的文件","空文件夹和符号链接会跳过。"); return; }
        bool sharing = target is not null && ReferenceEquals(target,FileConnection);
        ShowImport("check","已存入共享工作区",$"{items.Count} 项 · " + (sharing ? "发送进度见传输活动" : "保留在本机"));
        if (sharing) await ShareFilesAsync(target!,items);
        else if (roomTarget is not null && ReferenceEquals(roomTarget,browser.RoomIdentity) && browser.Connected)
            await browser.SendToRoom(items,sendOwner);
    }

    private void ShowImport(string icon,string title,string detail)
    {
        var key = icon switch { "check" => "Success", "alert" => "Warn", _ => "Accent" };
        ImportIcon.Kind = icon;
        ImportIcon.SetResourceReference(ForegroundProperty,key);
        ImportTitle.Text = title;
        ImportDetail.Text = detail;
        ImportProgress.Visibility = icon == "clock" ? Visibility.Visible : Visibility.Collapsed;
        ImportProgress.IsIndeterminate = icon == "clock";
        ImportFeedback.Visibility = Visibility.Visible;
        if (UIElementAutomationPeer.FromElement(ImportTitle) is { } peer) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        if (icon != "clock" && (!IsVisible || WindowState == WindowState.Minimized)) state.Say(title + " · " + detail);
    }

    private Task ShareFilesAsync(object target, IReadOnlyList<Source> items) =>
        ReferenceEquals(target, FileConnection) ? browser.ShareAsync(items) : Task.CompletedTask;

    private void ConfigureWorkspace()
    {
        try
        {
            SharedFiles.Open();
            diskWatch ??= new(SharedFiles, Dispatcher, ShareFilesAsync, state.Say, UpdateWorkspaceViews);
            diskWatch.SetPeer(state.Options.ShareFolderWrites ? FileConnection : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { WorkspaceLocation.Text = "共享文件夹暂不可用"; return; }

        try
        {
            var inThisPc = state.Options.ShowWorkspaceInThisPc;
            workspaceFolder.SetVisible(inThisPc);
            WorkspaceLocation.Text = inThisPc ? "此电脑 · 共享文件夹" : "Windows 本地文件夹";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { WorkspaceLocation.Text = "系统入口暂不可用 · 可直接打开文件夹"; }
    }

    internal void OpenWorkspaceFolder() => OpenDir(SharedFiles.Root);
    internal void OpenRemovedWorkspaceFolder()
    {
        try { ReceivePaths.CheckChain(SharedFiles.RemovedRoot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { state.Say("无法打开已移除文件夹。"); return; }
        OpenDir(SharedFiles.RemovedRoot);
    }
    private void OpenWorkspaceFolder(object sender, RoutedEventArgs e) => OpenWorkspaceFolder();
    private void UpdateWorkspaceViews()
    {
        RefreshVisibleFiles();
        WorkspaceContentsChanged?.Invoke();
    }

    internal async Task<(int Removed, int Failed)?> RemoveWorkspaceItemsAsync(string[] relatives)
    {
        if (ChangingWorkspace || browser.CacheInUse || Program.Quitting) return null;
        removingWorkspaceItems = true;
        try
        {
            return await Task.Run(() =>
            {
                int removed = 0;
                foreach (string relative in relatives)
                {
                    try { SharedFiles.MoveToRemoved(relative); removed++; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                return (removed, relatives.Length - removed);
            });
        }
        finally
        {
            removingWorkspaceItems = false;
            UpdateWorkspaceViews();
        }
    }

    private void OverFiles(object sender, DragEventArgs e)
    {
        e.Effects = !ChangingWorkspace && FileDrop.CanAccept(e) ? DragDropEffects.Copy : DragDropEffects.None;
        if (e.Effects != DragDropEffects.None) DropArea.SetResourceReference(Border.BorderBrushProperty, "Accent");
        e.Handled = true;
    }
    private void LeaveFiles(object sender, DragEventArgs e) => DropArea.SetResourceReference(Border.BorderBrushProperty, "HeroLine");
    private async void DropFiles(object sender, DragEventArgs e)
    {
        LeaveFiles(sender, e);
        e.Handled = true;
        var paths = ChangingWorkspace ? null : FileDrop.Paths(e);
        e.Effects = paths is null ? DragDropEffects.None : DragDropEffects.Copy;
        if (paths is not null)
        {
            await SendSelectedPathsAsync(paths);
        }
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
        try
        {
            var data = new DataObject();
            data.SetText(value);
            data.SetData("CampusLink.Clipboard.v1", "local-only");
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[1]));
            Clipboard.SetDataObject(data, true);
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

    private FrameworkElement OptionsPage()
    {
        var tabs = new TabControl { BorderThickness = new(0), Padding = new(0, 12, 0, 0) };
        tabs.SetResourceReference(Control.BackgroundProperty, "Panel");
        tabs.SetResourceReference(Control.ForegroundProperty, "Ink");
        AutomationProperties.SetName(tabs, "设置分类");

        StackPanel Category(string name, string icon)
        {
            var glyph = new Glyph { Kind = icon, Width = 18, Height = 18, Margin = new(0, 0, 6, 0) };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(3, 6, 3, 6) };
            header.Children.Add(glyph);
            header.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
            var panel = new StackPanel { Margin = new(0, 12, 0, 0) };
            var tab = new TabItem { Header = header, Content = panel };
            tab.SetResourceReference(StyleProperty, "SettingsTab");
            AutomationProperties.SetName(tab, name);
            tabs.Items.Add(tab);
            return panel;
        }

        var general = Category("常规", "sun");
        var widgets = Category("小组件", "widget");
        var storage = Category("文件与数据", "folder");
        var connection = Category("网络", "devices");
        var updates = Category("软件更新", "download");
        tabs.SelectionChanged += (_, e) => { if (e.Source == tabs) PageScroll.ScrollToTop(); };

        var network = Card(connection, "网络自检与修复", null, "devices");
        network.Children.Add(new NetworkCheckPanel(diagnostics, () => WebSessionBusy));
        var guide = Actions(network);
        Action(guide, "重看使用导览", ShowGuide, icon: "arrow");
        var appearance = Card(general, "外观", "选择浅色或深色，或随 Windows 应用模式切换。主窗口和小组件同步更新。", "sun");
        var picker = new AppearancePicker { Width = 140, Margin = new(0, 7, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        Bind(picker, Selector.SelectedValueProperty, nameof(state.Appearance), true);
        appearance.Children.Add(picker);
        var receive = Card(storage, "共享工作区", "校验成功的文件存入工作区，超过 100 MB 需先确认接收。同名保留两份。", "folder");
        Label(receive, SharedFiles.Root);
        var shellEntry = new CheckBox { Content = "在「此电脑」中显示共享文件夹", IsChecked = state.Options.ShowWorkspaceInThisPc };
        shellEntry.Click += (_, _) => { state.Options.ShowWorkspaceInThisPc = shellEntry.IsChecked == true; state.Save(); ConfigureWorkspace(); };
        receive.Children.Add(shellEntry);
        var share = new CheckBox { Content = "连接期间自动共享从文件夹写入的文件", IsChecked = state.Options.ShareFolderWrites };
        share.Click += (_, _) => { state.Options.ShareFolderWrites = share.IsChecked == true; state.Save(); RefreshConnectionView(); };
        receive.Children.Add(share);
        var workspaceActions = Actions(receive);
        Action(workspaceActions, "打开共享文件夹", () => OpenDir(SharedFiles.Root), icon: "external");
        Action(workspaceActions, "已移除文件", OpenRemovedWorkspaceFolder, icon: "folder");
        Action(workspaceActions, "打开旧接收目录", () => OpenDir(state.ReceiveDirectory), icon: "external");
        Action(workspaceActions, "更改另存为位置", () =>
        {
            var dialog = new OpenFolderDialog { Title = "选择另存为的初始文件夹", InitialDirectory = state.ReceiveDirectory };
            if (dialog.ShowDialog(this) == true)
            {
                if (cache.Contains(dialog.FolderName)) state.Say("另存为的位置不能设在缓存区内。");
                else state.SetReceiveDirectory(dialog.FolderName);
            }
        }, icon: "folder");
        var desktop = Card(general, "启动与托盘", null, "monitor");
        Toggle(desktop, "关闭窗口时保留托盘", nameof(state.TrayOnClose));
        Toggle(desktop, "登录 Windows 时启动", nameof(state.Startup));
        var popups = Card(widgets, "位置与弹出", "弹出时不抢焦点；关闭主窗口后，托盘模式下也可使用。", "widget");
        Toggle(popups, "小组件保持置顶", nameof(state.WidgetPinned));
        Toggle(popups, "从文件资源管理器或桌面拖文件时弹出", nameof(state.WidgetOnDrag));
        Toggle(popups, "文件接收完成时弹出", nameof(state.WidgetOnReceive));
        WidgetShortcutSettings(widgets);
        CacheSettings(storage);
        var local = Card(storage, "本地数据", "接收记录只保存文件路径、大小和时间。清除记录不会删除文件。", "history");
        var localActions = Actions(local);
        Action(localActions, "打开配置目录", () => OpenDir(state.DataDirectory));
        Action(localActions, "清除接收记录", () =>
        { if (Prompt("清除接收记录？", "保留已经收到的文件。", [("取消", 0), ("清除记录", 1)]) == 1) state.ClearReceived(); });
        UpdateSettings(updates);
        return tabs;
    }

    private Window NewUtilityWindow(string title, double width)
    {
        var box = new Window
        {
            Owner = this, Title = title, Icon = Icon, Width = width, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, FontFamily = FontFamily,
            Content = new StackPanel { Margin = new(24) }
        };
        box.SetResourceReference(BackgroundProperty, "Panel");
        box.SetResourceReference(ForegroundProperty, "Ink");
        ((StackPanel)box.Content).Children.Add(new TextBlock
        { Text = title, FontSize = 23, FontWeight = FontWeights.SemiBold });
        return box;
    }

    internal int Prompt(string title, string detail, (string Text, int Code)[] choices, CancellationToken ct = default, Window? owner = null)
    {
        if (ct.IsCancellationRequested || Program.Quitting) return 0;
        owner ??= Program.PromptOwner();
        var window = new Window
        {
            Title = title, Icon = Icon, Owner = owner, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.Height, Width = 465, FontFamily = FontFamily, Topmost = owner.Topmost
        };
        window.SetResourceReference(BackgroundProperty, "Panel"); window.SetResourceReference(ForegroundProperty, "Ink");
        var stack = new StackPanel { Margin = new(22) }; window.Content = stack;
        stack.Children.Add(new TextBlock { Text = title, FontSize = 21, FontWeight = FontWeights.SemiBold });
        var info = Label(stack, detail, 9); info.MaxHeight = 240;
        var actions = Actions(stack); actions.HorizontalAlignment = HorizontalAlignment.Right;
        int result = 0;
        foreach (var (text, code) in choices)
        {
            var button = Action(actions, text, () => { result = code; window.Close(); }, code == 1);
            button.IsCancel = code == 0;
        }
        using var registration = ct.Register(() => Dispatcher.BeginInvoke(() => { if (window.IsVisible) window.Close(); }));
        if (!ct.IsCancellationRequested) window.ShowDialog();
        return result;
    }

    private static UniformGrid TwoColumns(Panel panel)
    { var grid = new UniformGrid { Columns = 2 }; panel.Children.Add(grid); return grid; }

    private StackPanel Card(Panel outer, string title, string? detail, string? icon = null)
    {
        var border = new Border { Style = (Style)FindResource("Card"), Margin = outer is UniformGrid ? new(0, 0, 8, 14) : new(0, 0, 0, 14) };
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
