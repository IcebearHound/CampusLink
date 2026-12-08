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
    private FrameworkElement? legacyControls, legacyClipboard, knownDevices;
    private Button? rejoinKnown;
    internal bool WebSessionBusy => browser.SessionBusy;
    internal bool LegacyIdle => state.CanStart;
    internal bool DeviceConnected => browser.Connected || state.Connected;
    internal string DeviceConnectionStatus => DeviceConnected ? "已连接" : browser.Pairing ? "正在配对" : state.Status;
    internal bool CacheCleaning { get; private set; }
    internal string ReceiveDirectory => state.ReceiveDirectory;
    internal string DeviceDisplayName => browser.Connected ? browser.PeerName : state.PeerName;
    internal event Action? ConnectionViewChanged;
    private App Program => (App)Application.Current;

    public MainWindow(RelayState state)
    {
        this.state = state;
        InitializeComponent();
        DataContext = state;
        cache = new(state);
        browser = new(this,cache);
        BrowserActivity.Content = browser.ActivityPanel;
        pages = new() { ["Connect"] = ConnectionPage(), ["Clipboard"] = ClipboardPage(), ["Settings"] = OptionsPage() };
        state.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(state.Status))
            {
                browser.Refresh();
                if (state.Connected && state.Status=="已连接") ShowWorkspaceAfterPairing();
            }
            else if (e.PropertyName == nameof(state.SelectedDevice)) RefreshConnectionView();
        };
        state.Devices.CollectionChanged += (_, _) => RefreshConnectionView();
        RefreshConnectionView();
        toastClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        toastClock.Tick += (_, _) => { toastClock.Stop(); Toast.Visibility = Visibility.Collapsed; };
        cacheClock = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromHours(1) };
        cacheClock.Tick += async (_, _) => await CleanCacheAsync(manual:false);
        state.Notice += ToastMessage;
        SourceInitialized += (_, _) =>
        {
            if (HwndSource.FromHwnd(new WindowInteropHelper(this).Handle) is { } source)
                state.Bridge = new(source, state.Access, state.SendClipAsync, ClipboardFeedback,
                    () => browser.ClipboardBinding, RecordBoundClipboard);
        };
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            Glyph.SetIcon(MaximizeButton, maximized ? "restore" : "maximize");
            string label = maximized ? "还原窗口" : "最大化";
            AutomationProperties.SetName(MaximizeButton, label);
            MaximizeButton.ToolTip = label;
        };
        state.PairPrompt = (device, ct) => Task.FromResult(Prompt("允许此设备配对？",
            $"{device.Name} · {device.Address}\n\n请在对端确认以下指纹一致，再允许配对。\n{device.Pin}",
            [("拒绝", 0), ("允许配对", 1)], ct) == 1);
        state.ReceivePrompt = (offer, ct) => Task.FromResult<Conflict?>(Prompt(offer.Exists ? "接收目录有同名项目" : "接收这个文件？",
            $"{offer.Relative}\n{TransferRow.FormatSize(offer.Size)} · {state.PeerName}",
            offer.Exists ? [("跳过", 0), ("覆盖", 2), ("保留两份", 1)] : [("拒绝", 0), ("接收", 1)], ct) switch
            { 1 => Conflict.Rename, 2 => Conflict.Replace, _ => null });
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
        ConnectionChannel.Text = browser.Connected ? browser.Channel : state.Connected ? state.Channel : "";
        ConnectionDetail.Text = browser.Connected || browser.Pairing ? browser.Detail : state.Detail;
        ConnectionDetail.ToolTip = ConnectionDetail.Text;
        bool showBrowserActivity = browser.Connected || (browser.HasActivity && state.CanStart);
        BrowserActivity.Visibility = showBrowserActivity ? Visibility.Visible : Visibility.Collapsed;
        LegacyActivity.Visibility = showBrowserActivity ? Visibility.Collapsed : Visibility.Visible;
        if (legacyControls is not null) legacyControls.IsEnabled = !browser.SessionBusy;
        if (knownDevices is not null) knownDevices.Visibility = state.Devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rejoinKnown is not null) rejoinKnown.IsEnabled = state.CanStart && state.SelectedDevice is not null;
        if (legacyClipboard is not null) legacyClipboard.Visibility = browser.Connected ? Visibility.Collapsed : Visibility.Visible;
        RefreshClipboardBinding();
        ConnectionViewChanged?.Invoke();
    }

    internal void StopLegacyConnection() => state.Stop();
    internal void RecordReceived(Guid id,string path,long size,bool temporary=false,bool notify=false) =>
        state.RecordReceived(id,path,size,temporary,notify);
    internal void ShowWorkspaceAfterPairing()
    {
        if (state.Page == "Connect") Switch("Workspace");
    }

    internal Task JoinLegacyInvitationAsync(Invitation invitation)
    {
        state.ReadInvitation(InvitationLink.Create(invitation),true);
        return state.JoinAsync(true);
    }
    internal Task JoinLegacyCodeAsync(Device target) => state.JoinCloudAsync(target);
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
        browser.Dispose();
        base.OnClosed(e);
    }

    private async void PickFiles(object sender, RoutedEventArgs e) => await PickAsync(false, this);
    private async void PickFolder(object sender, RoutedEventArgs e) => await PickAsync(true, this);

    internal async Task PickAsync(bool folder, Window owner)
    {
        if (!DeviceConnected) { Program.ShowMain(); Switch("Connect"); state.Say("连接设备后即可发送文件。"); return; }
        if (folder)
        {
            var dialog = new OpenFolderDialog { Title = "选择要发送的文件夹", Multiselect = true };
            if (dialog.ShowDialog(owner) == true) await SendSelectedPathsAsync(dialog.FolderNames, revealWorkspace:true);
        }
        else
        {
            var dialog = new OpenFileDialog { Title = "选择要发送的文件", Multiselect = true };
            if (dialog.ShowDialog(owner) == true) await SendSelectedPathsAsync(dialog.FileNames, revealWorkspace:true);
        }
    }

    internal Task SendSelectedPathsAsync(string[] paths,bool revealWorkspace = false)
    {
        if (!DeviceConnected)
        {
            Program.ShowMain();
            Switch("Connect");
            state.Say("连接设备后即可发送文件。");
            return Task.CompletedTask;
        }
        if (revealWorkspace) Switch("Workspace");
        return browser.Connected ? browser.PrepareAndSend(paths) : state.SendPathsAsync(paths);
    }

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

    private async void CancelOne(object sender, RoutedEventArgs e) { if (sender is Button { Tag: Guid id }) await state.CancelAsync(id); }
    private async void RetryOne(object sender, RoutedEventArgs e) { if (sender is Button { Tag: Guid id }) await state.RetryAsync(id); }
    private void CancelAll(object sender, RoutedEventArgs e) => state.CancelAll();
    private void LocateOne(object sender, RoutedEventArgs e) { if (sender is Button { Tag: string path }) Locate(path); }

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

    internal void CopyPrivate(string value, string notification)
    {
        if (value.Length == 0) return;
        try
        {
            var data = new DataObject();
            data.SetText(value);
            data.SetData("CampusLink.Clipboard.v1", "local-only");
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[1]));
            Clipboard.SetDataObject(data, true);
            state.Say(notification);
        }
        catch (ExternalException) { state.Say("剪贴板正被其他应用占用，请重试。"); }
    }

    private void CopyInvitation(bool legacy)
    {
        if (state.InvitationForCopy(legacy) is { } value)
            CopyPrivate(value, legacy ? "已复制旧版口令。请通过可信渠道发送。" : "已复制配对链接。请通过可信渠道发送。");
    }

    private FrameworkElement ConnectionPage()
    {
        var outer = new StackPanel();
        outer.Children.Add(browser.PairingPanel);

        var legacy = new StackPanel();
        outer.Children.Add(legacy);
        legacyControls = legacy;
        var known = new StackPanel();
        legacy.Children.Add(known);
        knownDevices = known;
        var reconnect = Card(known, "已配对设备", "可直接重连以前配对的 Windows 设备。", "devices");
        On(Combo(reconnect, "已配对设备", nameof(state.Devices), nameof(state.SelectedDevice), "Name"), nameof(state.CanStart));
        rejoinKnown = Action(Actions(reconnect), "重连设备", async () => await state.JoinAsync(false));
        var advanced = new Expander { Header = "旧版兼容与网络排查", Margin = new(0,4,0,0) };
        advanced.SetResourceReference(ForegroundProperty,"Soft");
        var tools = new StackPanel { Margin = new(0,9,0,0) };
        advanced.Content = tools;
        legacy.Children.Add(advanced);

        var pair = TwoColumns(tools);
        var listen = Card(pair, "接收旧版 Windows 客户端", "仅在对方无法使用通用邀请时，提供旧版链接或扫码。");
        Label(listen, "本机 IPv6");
        var addresses = Combo(listen, "本机 IPv6", nameof(state.Addresses), nameof(state.SelectedAddress));
        On(addresses, nameof(state.CanStart));
        Label(listen, "监听端口");
        On(Input(listen, nameof(state.ListenPort), "监听端口", 5), nameof(state.CanStart));
        var listenActions = Actions(listen);
        On(Action(listenActions, "开始监听", state.StartListening, true), nameof(state.CanStart));
        var invite = new StackPanel();
        listen.Children.Add(invite);
        ShowWhen(invite, nameof(state.CanInvite));
        Action(invite, "复制配对链接", () => CopyInvitation(false), true);
        BoundText(invite, nameof(state.InvitationAvailability));
        var alternatives = Actions(invite);
        Action(alternatives, "换新邀请", state.GenerateInvitation).ToolTip = "使先前的链接和口令失效";
        Action(alternatives, "复制旧版口令", () => CopyInvitation(true));
        Action(invite, "配对码 / 二维码", () => OpenCloudPairing(true));

        var join = Card(pair, "旧版双扫码与地址", "输入的地址用于重连已配对设备或检查 IPv6。");
        On(Action(Actions(join), "显示旧版加入二维码", () => OpenCloudPairing(false)), nameof(state.CanStart));
        Label(join, "对端 IPv6 / 端口");
        var endpoint = new DockPanel();
        join.Children.Add(endpoint);
        var port = Input(null, nameof(state.RemotePort), "对端端口", 5);
        port.Width = 68; port.Margin = new(7, 0, 0, 0);
        DockPanel.SetDock(port, Dock.Right);
        endpoint.Children.Add(port);
        endpoint.Children.Add(Input(null, nameof(state.RemoteAddress), "对端 IPv6", 90));
        var diagnostic = Card(tools, "连接诊断", null);
        BoundText(diagnostic, nameof(state.Diagnostic));
        Action(Actions(diagnostic), "检查 IPv6 TCP", async () => await state.DiagnoseAsync());
        Label(diagnostic, "测试消息");
        var probe = new DockPanel(); diagnostic.Children.Add(probe); On(probe, nameof(state.Connected));
        var text = Input(null, null, "测试消息", 512);
        var send = Action(probe, "发送", async () => { await state.SendNoteAsync(text.Text); text.Clear(); });
        send.Margin = new(7, 0, 0, 0); DockPanel.SetDock(send, Dock.Right); probe.Children.Add(text);
        return outer;
    }

    private FrameworkElement ClipboardPage()
    {
        var page = new StackPanel();
        AddClipboardBinding(page);
        var outer = new StackPanel();
        var legacy = new Expander { Header = "旧版 Windows 剪贴板同步", Content = outer };
        legacy.SetResourceReference(Control.ForegroundProperty,"Soft");
        legacyClipboard = legacy;
        page.Children.Add(legacy);
        var card = Card(outer, "共享剪贴板", "通过当前可信连接同步新的复制操作。每次启动默认关闭。", "clipboard");
        Toggle(card, "开启剪贴板同步", nameof(state.ClipOn));
        On(Toggle(card, "暂停同步", nameof(state.ClipPaused)), nameof(state.ClipOn));
        var detail = new Border { CornerRadius = new(9), Padding = new(13), Margin = new(0, 11, 0, 0) };
        detail.SetResourceReference(Border.BackgroundProperty, "Tint");
        var statusPanel = new StackPanel(); detail.Child = statusPanel; card.Children.Add(detail);
        var statusLine = BoundText(statusPanel, nameof(state.ClipboardStatus));
        statusLine.SetResourceReference(TextBlock.ForegroundProperty, "Accent"); statusLine.FontWeight = FontWeights.SemiBold;
        BoundText(statusPanel, nameof(state.ClipboardNote));
        var formats = Card(outer, "同步范围", null);
        Label(formats, "同步方向");
        var direction = new ComboBox { Width = 172, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = new[] { "双向共享", "仅发送", "仅接收" } };
        AutomationProperties.SetName(direction, "同步方向");
        Bind(direction, Selector.SelectedIndexProperty, nameof(state.ClipDirection), true);
        formats.Children.Add(direction);
        Toggle(formats, "文本 · 最多 1 MiB", nameof(state.ClipText));
        Toggle(formats, "图片 · 最多 12 MiB", nameof(state.ClipImage));
        Toggle(formats, "复制的文件和文件夹内容", nameof(state.ClipFiles));
        Label(formats, "文件全部接收且通过校验后，才会写入对端剪贴板。");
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
        var receive = Card(pair, "接收文件", null, "download");
        BoundText(receive, nameof(state.ReceiveDirectory));
        var actions = Actions(receive);
        Action(actions, "更改目录", () =>
        {
            var dialog = new OpenFolderDialog { Title = "选择接收目录", InitialDirectory = state.ReceiveDirectory };
            if (dialog.ShowDialog(this) == true)
            {
                if (cache.Contains(dialog.FolderName)) state.Say("正式接收目录不能设在缓存区内。");
                else state.SetReceiveDirectory(dialog.FolderName);
            }
        }, icon: "folder");
        Action(actions, "打开目录", () => OpenDir(state.ReceiveDirectory), icon: "external");
        Toggle(receive, "自动接收可信设备的新文件", nameof(state.AutoAccept));
        Label(receive, "同名文件仍会询问。", top: 3);
        var desktop = Card(pair, "桌面与连接", null, "widget");
        Toggle(desktop, "小组件保持置顶", nameof(state.WidgetPinned));
        Toggle(desktop, "断开后自动重连", nameof(state.AutoReconnect));
        Toggle(desktop, "关闭窗口时保留托盘", nameof(state.TrayOnClose));
        Toggle(desktop, "登录 Windows 时启动", nameof(state.Startup));
        var popups = Card(outer, "小组件自动弹出", "弹出时不抢焦点；关闭主窗口后，托盘模式下也可使用。", "widget");
        Toggle(popups, "从文件资源管理器或桌面拖文件时弹出", nameof(state.WidgetOnDrag));
        Toggle(popups, "文件接收完成时弹出", nameof(state.WidgetOnReceive));
        WidgetShortcutSettings(outer);
        CacheSettings(outer);
        var trusted = Card(outer, "可信设备", "撤销信任后，双方需要重新配对。", "devices");
        var list = new StackPanel(); trusted.Children.Add(list);
        void Populate()
        {
            list.Children.Clear();
            if (state.Devices.Count == 0) Label(list, "还没有配对设备。", 0);
            foreach (var device in state.Devices)
            {
                var row = new DockPanel { Margin = new(0, 0, 0, 5) };
                var remove = Action(row, "撤销", () =>
                {
                    if (Prompt("撤销设备信任？", device.Name, [("取消", 0), ("撤销", 1)]) == 1) state.Forget(device);
                });
                DockPanel.SetDock(remove, Dock.Right);
                Label(row, device.Name, 6);
                list.Children.Add(row);
            }
        }
        Populate();
        state.Devices.CollectionChanged += (_, _) => Populate();
        Label(trusted, "本机设备指纹 · SHA-256");
        var pin = Input(trusted, nameof(state.LocalPin), "本机设备指纹", 64, readOnly: true);
        pin.FontFamily = new("Consolas");
        var local = Card(outer, "本地数据", "接收记录只保存文件路径、大小和时间。清除记录不会删除文件。");
        var localActions = Actions(local);
        Action(localActions, "打开配置目录", () => OpenDir(state.DataDirectory));
        Action(localActions, "清除接收记录", () =>
        { if (Prompt("清除接收记录？", "保留已经收到的文件。", [("取消", 0), ("清除记录", 1)]) == 1) state.ClearReceived(); });
        Action(localActions, "清理未完成文件", CleanParts);
        PairingServiceSettings(outer);
        UpdateSettings(outer);
        return outer;
    }

    private void CleanParts()
    {
        if (state.CanStop) { state.Say("先断开连接并停止监听，再清理未完成文件。"); return; }
        if (Prompt("删除未完成文件？", "当前接收目录中的未完成文件将无法续传。完整文件不会受到影响。",
            [("取消", 0), ("删除未完成文件", 1)]) != 1) return;
        try
        {
            var dir = Path.Combine(state.ReceiveDirectory, ".campuslink-parts");
            ReceivePaths.CheckChain(dir);
            if (!Directory.Exists(dir)) { state.Say("没有未完成的文件。"); return; }
            int count = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*.partial"))
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) continue;
                File.Delete(file); count++;
            }
            state.Say($"已清理 {count} 个未完成文件。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { state.Say("部分未完成文件无法清理。"); }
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
    private static ComboBox Combo(Panel parent, string name, string items, string selected, string display = "")
    {
        var box = new ComboBox { DisplayMemberPath = display };
        AutomationProperties.SetName(box, name);
        Bind(box, ItemsControl.ItemsSourceProperty, items);
        Bind(box, Selector.SelectedItemProperty, selected, true);
        parent.Children.Add(box); return box;
    }
    private static CheckBox Toggle(Panel parent, string text, string property)
    {
        var box = new CheckBox { Content = text }; Bind(box, ToggleButton.IsCheckedProperty, property, true); parent.Children.Add(box); return box;
    }
    private void ShowWhen(FrameworkElement item, string property) =>
        item.SetBinding(VisibilityProperty, new Binding(property) { Converter = (IValueConverter)FindResource("Visible") });
    private static void On(FrameworkElement item, string property) => Bind(item, IsEnabledProperty, property);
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
        value is long size ? TransferRow.FormatSize(size) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
