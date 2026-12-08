using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Automation;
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
    private readonly WorkspaceDrive drive;
    private WorkspaceWatch? diskWatch;
    internal WorkspaceFiles SharedFiles => state.Workspace;
    private object? FileConnection => browser.FileConnection;
    internal bool WebSessionBusy => browser.SessionBusy;
    internal bool DeviceConnected => browser.Connected;
    internal string DeviceConnectionStatus => DeviceConnected ? "已连接" : browser.Pairing ? "正在配对" : "未连接";
    internal string DeviceDisplayName => browser.Connected ? browser.PeerName : "还未连接设备";
    internal bool CacheCleaning { get; private set; }
    internal string ReceiveDirectory => state.ReceiveDirectory;
    internal event Action? ConnectionViewChanged;
    private App Program => (App)Application.Current;

    public MainWindow(RelayState state)
    {
        this.state = state;
        InitializeComponent();
        DataContext = state;
        cache = new(state);
        browser = new(this,cache);
        drive = new(SharedFiles.Root);
        ConfigureDrive();
        _ = Task.Run(() => SharedFiles.PruneAbandonedParts(DateTime.UtcNow.AddDays(-7)));
        BrowserActivity.Content = browser.ActivityPanel;
        pages = new() { ["Connect"] = browser.PairingPanel, ["Clipboard"] = ClipboardPage(), ["Settings"] = OptionsPage() };
        RefreshConnectionView();
        toastClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        toastClock.Tick += (_, _) => { toastClock.Stop(); Toast.Visibility = Visibility.Collapsed; };
        cacheClock = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromHours(1) };
        cacheClock.Tick += async (_, _) => await CleanCacheAsync(manual:false);
        state.Notice += ToastMessage;
        SourceInitialized += (_, _) =>
        {
            if (HwndSource.FromHwnd(new WindowInteropHelper(this).Handle) is { } source)
                clipboardBridge = new(source, ClipboardFeedback, () => browser.ClipboardBinding, RecordBoundClipboard);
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

    internal void RefreshConnectionView()
    {
        bool active = DeviceConnected;
        ConnectionStatus.Text = DeviceConnectionStatus;
        ConnectionBadge.SetResourceReference(Border.BackgroundProperty, active ? "SuccessFill" : "Inset");
        ConnectionBadge.SetResourceReference(Border.BorderBrushProperty, active ? "SuccessFill" : "Line");
        ConnectionDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, active ? "Success" : "Soft");
        ConnectionStatus.SetResourceReference(TextBlock.ForegroundProperty, active ? "Success" : "Soft");
        ConnectionAction.Content = active || browser.Pairing ? "连接详情" : "配对设备";
        ConnectionPeer.Text = DeviceDisplayName;
        ConnectionChannel.Text = active ? browser.Channel : "";
        ConnectionDetail.Text = browser.Detail;
        ConnectionDetail.ToolTip = ConnectionDetail.Text;
        RefreshClipboardBinding();
        diskWatch?.SetPeer(state.Options.ShareDriveWrites ? FileConnection : null);
        ConnectionViewChanged?.Invoke();
    }

    internal void RecordReceived(Guid id,string path,long size,bool temporary=false,bool notify=false) =>
        state.RecordReceived(id,path,size,temporary,notify);
    internal void ShowWorkspaceAfterPairing()
    {
        if (state.Page == "Connect") Switch("Workspace");
    }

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
        clipboardBridge?.Dispose();
        diskWatch?.Dispose();
        drive.Dispose();
        browser.Dispose();
        base.OnClosed(e);
    }

    private async void PickFiles(object sender, RoutedEventArgs e) => await PickAsync(false, this);
    private async void PickFolder(object sender, RoutedEventArgs e) => await PickAsync(true, this);

    internal async Task PickAsync(bool folder, Window owner)
    {
        if (folder)
        {
            var dialog = new OpenFolderDialog { Title = "添加文件夹到共享工作区", Multiselect = true, InitialDirectory = drive.PathForExplorer };
            if (dialog.ShowDialog(owner) == true) await SendSelectedPathsAsync(dialog.FolderNames, revealWorkspace:true);
        }
        else
        {
            var dialog = new OpenFileDialog { Title = "添加文件到共享工作区", Multiselect = true, InitialDirectory = drive.PathForExplorer };
            if (dialog.ShowDialog(owner) == true) await SendSelectedPathsAsync(dialog.FileNames, revealWorkspace:true);
        }
    }

    internal async Task SendSelectedPathsAsync(string[] paths,bool revealWorkspace = false)
    {
        var target = FileConnection;
        if (revealWorkspace) Switch("Workspace");
        try
        {
            var items = await Task.Run(() => SharedFiles.ImportAsync(paths.Select(drive.Translate).ToArray()));
            if (items.Count == 0) { state.Say("没有可添加的文件。空目录和符号链接会跳过。"); return; }
            state.Say(target is null || !ReferenceEquals(target, FileConnection)
                ? $"已存入共享工作区 · {items.Count} 项" : $"已存入共享工作区 · 正在发送 {items.Count} 项");
            if (target is not null) await ShareFilesAsync(target, items);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { state.Say("无法添加全部文件：" + ex.Message); }
    }

    private Task ShareFilesAsync(object target, IReadOnlyList<Source> items) =>
        ReferenceEquals(target, FileConnection) ? browser.ShareAsync(items) : Task.CompletedTask;

    private void ConfigureDrive()
    {
        try
        {
            SharedFiles.Open();
            diskWatch ??= new(SharedFiles, Dispatcher, ShareFilesAsync, state.Say);
            if (state.Options.WorkspaceDrive) drive.Mount(); else drive.Dispose();
            diskWatch.SetPeer(state.Options.ShareDriveWrites ? FileConnection : null);
            DriveLocation.Text = drive.Letter is { } letter ? $"Windows 共享盘 · {letter}" : "Windows 本地文件夹";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { DriveLocation.Text = "共享文件夹暂不可用"; }
    }

    private void OpenWorkspaceFolder(object sender, RoutedEventArgs e) => OpenDir(drive.PathForExplorer);

    private void OverFiles(object sender, DragEventArgs e)
    {
        e.Effects = FileDrop.CanAccept(e) ? DragDropEffects.Copy : DragDropEffects.None;
        if (e.Effects != DragDropEffects.None) DropArea.SetResourceReference(Border.BorderBrushProperty, "Accent");
        e.Handled = true;
    }
    private void LeaveFiles(object sender, DragEventArgs e) => DropArea.SetResourceReference(Border.BorderBrushProperty, "HeroLine");
    private async void DropFiles(object sender, DragEventArgs e)
    {
        LeaveFiles(sender, e);
        e.Handled = true;
        var paths = FileDrop.Paths(e);
        e.Effects = paths is null ? DragDropEffects.None : DragDropEffects.Copy;
        if (paths is not null)
        {
            await SendSelectedPathsAsync(paths);
        }
    }

    internal void Locate(string path)
    {
        if (!File.Exists(path)) { state.Say("文件已移动或删除。"); return; }
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (Win32Exception) { state.Say("无法打开资源管理器。"); }
    }

    private void OpenDir(string directory)
    {
        try { Directory.CreateDirectory(directory); Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true }); }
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
        var outer = new StackPanel();
        var appearance = Card(outer, "外观", "选择浅色或深色，或随 Windows 应用模式切换。主窗口和小组件同步更新。", "sun");
        var picker = new AppearancePicker { Width = 140, Margin = new(0, 7, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        Bind(picker, Selector.SelectedValueProperty, nameof(state.Appearance), true);
        appearance.Children.Add(picker);
        var pair = TwoColumns(outer);
        var receive = Card(pair, "共享工作区", "已配对的设备发送文件时自动存入工作区。同名保留两份。", "folder");
        Label(receive, SharedFiles.Root);
        var mount = new CheckBox { Content = "在「此电脑」中显示为磁盘", IsChecked = state.Options.WorkspaceDrive };
        mount.Click += (_, _) => { state.Options.WorkspaceDrive = mount.IsChecked == true; state.Save(); ConfigureDrive(); };
        receive.Children.Add(mount);
        var share = new CheckBox { Content = "连接期间自动共享从磁盘写入的文件", IsChecked = state.Options.ShareDriveWrites };
        share.Click += (_, _) => { state.Options.ShareDriveWrites = share.IsChecked == true; state.Save(); ConfigureDrive(); };
        receive.Children.Add(share);
        var workspaceActions = Actions(receive);
        Action(workspaceActions, "打开共享文件夹", () => OpenDir(drive.PathForExplorer), icon: "external");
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
        var desktop = Card(pair, "桌面与连接", null, "widget");
        Toggle(desktop, "小组件保持置顶", nameof(state.WidgetPinned));
        Toggle(desktop, "关闭窗口时保留托盘", nameof(state.TrayOnClose));
        Toggle(desktop, "登录 Windows 时启动", nameof(state.Startup));
        var popups = Card(outer, "小组件自动弹出", "弹出时不抢焦点；关闭主窗口后，托盘模式下也可使用。", "widget");
        Toggle(popups, "从文件资源管理器或桌面拖文件时弹出", nameof(state.WidgetOnDrag));
        Toggle(popups, "文件接收完成时弹出", nameof(state.WidgetOnReceive));
        WidgetShortcutSettings(outer);
        CacheSettings(outer);
        var local = Card(outer, "本地数据", "接收记录只保存文件路径、大小和时间。清除记录不会删除文件。");
        var localActions = Actions(local);
        Action(localActions, "打开配置目录", () => OpenDir(state.DataDirectory));
        Action(localActions, "清除接收记录", () =>
        { if (Prompt("清除接收记录？", "保留已经收到的文件。", [("取消", 0), ("清除记录", 1)]) == 1) state.ClearReceived(); });
        UpdateSettings(outer);
        return outer;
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

    internal int Prompt(string title, string detail, (string Text, int Code)[] choices, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || Program.Quitting) return 0;
        Window owner = Program.PromptOwner();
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
