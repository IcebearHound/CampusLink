using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;
using CampusLink.UI;

namespace CampusLink.App;

public partial class MainWindow
{
    private ScrollViewer? SettingsScroll => settingsTabs.Template?.FindName("SettingsScroll",settingsTabs) as ScrollViewer;

    private void ConfigureSettings()
    {
        var tabs = settingsTabs;
        tabs.SetResourceReference(StyleProperty, "SettingsCategories");
        AutomationProperties.SetName(tabs, "设置分类");

        SettingsPanel Category(string name, string icon)
        {
            var tab = new TabItem { Header = name };
            var content = new SettingsPanel(this, tab) { Margin = new(0, 9, 24, 22) };
            tab.Content = content;
            Glyph.SetIcon(tab, icon);
            tab.SetResourceReference(StyleProperty, "SettingsTab");
            tabs.Items.Add(tab);
            return content;
        }

        GeneralSettings(Category("常规", "settings"));
        WidgetSettings(Category("小组件", "widget"));
        StorageSettings(Category("文件与数据", "folder"));
        var connection = Category("网络", "link");
        var network = SettingsSection(connection, "网络自检与修复");
        var panel = new NetworkCheckPanel(diagnostics, () => MaintenanceBusy, primaryCheck: true)
        {
            Margin = new(16, 14, 16, 12)
        };
        void Preview() => panel.Preview(ipv6Status, browser.CloudStatus);
        panel.Loaded += (_, _) =>
        {
            ipv6Status.Changed += Preview;
            browser.CloudStatus.Changed += Preview;
            Preview();
        };
        panel.Unloaded += (_, _) =>
        {
            ipv6Status.Changed -= Preview;
            browser.CloudStatus.Changed -= Preview;
        };
        network.Children.Add(panel);
        connection.Register(network, "连接诊断", "radar", "网络自检与修复", null);
        var access = SettingsSection(connection, "远程访问");
        var remote = SettingsRow(access, "monitor", "远程桌面与信任", "管理免确认共享、键鼠授权、系统快捷键和局域网唤醒。");
        SettingsAction(remote.Controls, "管理远程访问", "external", browser.OpenRemoteAccessSettings);
        UpdateSettings(Category("软件更新", "download"));
        tabs.SelectionChanged += (_, e) => { if (e.Source == tabs) SettingsScroll?.ScrollToTop(); };
    }

    private void GeneralSettings(SettingsPanel page)
    {
        var theme = SettingsSection(page, "外观");
        var appearance = SettingsRow(theme, "sun", "外观主题", "主窗口、弹窗和小组件一起切换。");
        var picker = new AppearancePicker { Width = 146 };
        Bind(picker, Selector.SelectedValueProperty, nameof(state.Appearance), true);
        appearance.Controls.Children.Add(picker);
        var colors = SettingsRow(theme, "palette", "强调色", null);
        var options = new UniformGrid { Columns = WindowsAppearance.Schemes.Length, Margin = new(-4, 9, -4, 4) };
        AutomationProperties.SetName(options, "强调色");
        foreach (var scheme in WindowsAppearance.Schemes)
        {
            var samples = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            foreach (var swatch in new[] { scheme.Light.Tint, scheme.Dark.Accent, scheme.Light.Accent })
                samples.Children.Add(new System.Windows.Shapes.Ellipse { Width = 15, Height = 15, Margin = new(2,0,2,0),
                    Fill = WindowsAppearance.Paint(swatch), Stroke = WindowsAppearance.Paint("#1A344256"), StrokeThickness = 1 });
            var label = new TextBlock { Text = scheme.Name, Margin = new(0,4,0,0), HorizontalAlignment = HorizontalAlignment.Center };
            var option = new RadioButton { GroupName = "AccentChoice", Margin = new(4,0,4,0),
                Content = new StackPanel { Children = { samples, label } }, IsChecked = state.Accent == scheme.Id };
            option.SetResourceReference(StyleProperty, "ChoiceTile");
            AutomationProperties.SetName(option, scheme.Name);
            option.Checked += (_, _) => state.Accent = scheme.Id;
            state.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(state.Accent)) option.IsChecked = state.Accent == scheme.Id;
            };
            options.Children.Add(option);
        }
        colors.Copy.Children.Add(options);
        SettingsToggle(theme, "workspace", "紧凑侧栏", "只显示导航图标，为文件留出更多空间。窗口较窄时自动收起。", nameof(state.CompactNavigation));

        var (desktop, startup) = SettingsDetails(page, "启动与托盘", "enter");
        var landing = SettingsRow(desktop, "workspace", "启动时打开", "每次启动应用时显示的页面。从托盘返回时保留当前页。");
        var pages = new Dictionary<string,string>
        {
            ["Workspace"]="工作台", ["Activity"]="传输活动", ["Connect"]="设备", ["Clipboard"]="剪贴板",
            ["Inbox"]="最近接收", ["Usage"]="统计"
        };
        var start = new ComboBox { Width = 146, SelectedValuePath = "Key", DisplayMemberPath = "Value", ItemsSource = pages };
        AutomationProperties.SetName(start, "启动时打开");
        Bind(start, Selector.SelectedValueProperty, nameof(state.StartPage), true);
        landing.Controls.Children.Add(start);
        SettingsToggle(desktop, "enter", "登录 Windows 时启动", "登录当前账户后，自动运行到系统托盘。", nameof(state.Startup));
        SettingsToggle(desktop, "minimize", "关闭窗口时保留托盘", "关闭主窗口后继续传输，双击托盘图标即可返回。", nameof(state.TrayOnClose));

        DescribeSettings(startup, () =>
            $"{pages[state.StartPage]} · {(state.Startup ? "登录时启动" : "手动启动")} · {(state.TrayOnClose ? "关闭到托盘" : "关闭即退出")}",
            nameof(state.StartPage), nameof(state.Startup), nameof(state.TrayOnClose));

        var (help, _) = SettingsDetails(page, "帮助", "help", "使用导览、操作与快捷键");
        var guide = SettingsRow(help, "help", "使用导览", "回顾配对、共享工作区和小组件的用法。");
        SettingsAction(guide.Controls, "重看使用导览", "arrow", ShowGuide);
        var search = SettingsRow(help, "keyboard", "操作与快捷键", "按 Ctrl+K 查找页面、设备组和设置。");
        SettingsAction(search.Controls, "查看常用操作", "search", () => FindDestination());
    }

    private void WidgetSettings(SettingsPanel page)
    {
        var placement = SettingsSection(page, "窗口位置");
        var position = SettingsRow(placement, "window", "默认弹出位置", "首次打开和自动弹出时使用。远程传输小窗仍分居对角。");
        var corners = new UniformGrid { Columns=4, Margin=new(-4,9,-4,4) };
        foreach (var (corner,label) in new[] { (WidgetCorner.TopLeft,"左上角"), (WidgetCorner.TopRight,"右上角"),
                     (WidgetCorner.BottomLeft,"左下角"), (WidgetCorner.BottomRight,"右下角") })
        {
            var indicator = new Border { CornerRadius = new(2), Width=10, Height=7,
                HorizontalAlignment = corner is WidgetCorner.TopLeft or WidgetCorner.BottomLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = corner is WidgetCorner.TopLeft or WidgetCorner.TopRight ? VerticalAlignment.Top : VerticalAlignment.Bottom };
            indicator.SetResourceReference(Border.BackgroundProperty, "Accent");
            var screen = new Border { Child=indicator, Width=32, Height=21, CornerRadius=new(4), Padding=new(2),
                BorderThickness=new(1), Margin=new(0,0,0,4) };
            screen.SetResourceReference(Border.BorderBrushProperty, "Soft");
            screen.SetResourceReference(Border.BackgroundProperty, "Panel");
            var option = new RadioButton { GroupName="WidgetCorner", Margin=new(4,0,4,0), IsChecked=state.WidgetPosition==corner,
                Content = new StackPanel { Children = { screen, new TextBlock { Text=label } } } };
            option.SetResourceReference(StyleProperty, "ChoiceTile");
            AutomationProperties.SetName(option, label);
            option.Checked += (_, _) => state.WidgetPosition = corner;
            state.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(state.WidgetPosition)) option.IsChecked = state.WidgetPosition == corner;
            };
            corners.Children.Add(option);
        }
        position.Copy.Children.Add(corners);
        SettingsToggle(placement, "pin", "小组件保持置顶", "让小组件显示在普通窗口上方。", nameof(state.WidgetPinned));

        var (triggers, popup) = SettingsDetails(page, "自动弹出", "widget");
        SettingsToggle(triggers, "upload", "拖动文件时弹出", "从文件资源管理器或桌面拖动文件时显示，不抢焦点。", nameof(state.WidgetOnDrag));
        SettingsToggle(triggers, "download", "接收文件时弹出", "文件接收完成后显示，不抢焦点。", nameof(state.WidgetOnReceive));
        DescribeSettings(popup, () => (state.WidgetOnDrag, state.WidgetOnReceive) switch
        {
            (true, true) => "拖动或接收文件时",
            (true, false) => "仅拖动文件时",
            (false, true) => "仅接收文件时",
            _ => "已关闭"
        }, nameof(state.WidgetOnDrag), nameof(state.WidgetOnReceive));
        AddWidgetShortcutRows(page);
    }

    private void StorageSettings(SettingsPanel page)
    {
        var workspace = SettingsSection(page, "共享工作区");
        var files = SettingsRow(workspace, "folder", "共享文件夹", "这里是本机文件。各设备组的收件保存在各自的组文件夹。");
        SettingsPath(files.Copy, SharedFiles.Root);
        SettingsAction(files.Controls, "打开共享文件夹", "external", () => OpenDir(SharedFiles.Root));
        SettingsToggle(workspace, "transfer", "连接时自动共享写入的文件", "当前组为单设备直连时，从资源管理器或其他应用写入本机共享文件夹即可发送。",
            state.Options.ShareFolderWrites, value => { state.Options.ShareFolderWrites = value; state.Save(); RefreshConnectionView(); });
        SettingsToggle(workspace, "send", "发送前确认接收设备", "从工作台、设备页或普通小组件发送时，即使只有一台设备在线也先确认。不影响上方的自动共享。", nameof(state.ConfirmRecipient));
        var (privacy, clipboard) = SettingsDetails(page, "剪贴板隐私", "clipboard");
        SettingsToggle(privacy, "history", "保留剪贴板记录", "关闭后不再保存新记录，不影响双向同步、已有记录或 Windows 自带的剪贴板历史。", nameof(state.KeepClipboardHistory));
        SettingsToggle(privacy, "eye-off", "隐藏剪贴板预览", "列表中隐藏文本、文件名和图片。查看单条记录时再显示。", nameof(state.HideClipboardPreviews));
        DescribeSettings(clipboard, () =>
            (state.KeepClipboardHistory ? "保留记录" : "已暂停记录") + (state.HideClipboardPreviews ? " · 预览已隐藏" : " · 预览可见"),
            nameof(state.KeepClipboardHistory), nameof(state.HideClipboardPreviews));

        var (locations, _) = SettingsDetails(page, "文件位置", "folder", "此电脑、设备组、已移除文件与另存为");
        SettingsToggle(locations, "monitor", "在「此电脑」中显示共享文件夹", "在 Windows 文件资源管理器中保留工作区入口。",
            state.Options.ShowWorkspaceInThisPc, value => { state.Options.ShowWorkspaceInThisPc = value; state.Save(); ConfigureWorkspace(); });
        var groupFiles = SettingsRow(locations,"devices","设备组文件位置","每组使用独立文件夹。删除设备组后，已保存的文件仍可在这里找回。");
        SettingsAction(groupFiles.Controls,"打开设备组文件位置","external",()=>OpenDir(GroupWorkspaceRoot));
        var removed = SettingsRow(locations, "history", "已移除文件", "从共享工作区移出的文件可在这里查看。");
        SettingsAction(removed.Controls, "打开已移除文件", "external", OpenRemovedWorkspaceFolder);
        var receive = SettingsRow(locations, "file", "另存为默认位置", "选择「另存为」时，文件选择器从此目录打开。");
        var path = SettingsPath(receive.Copy, state.ReceiveDirectory);
        Bind(path, TextBlock.TextProperty, nameof(state.ReceiveDirectory));
        var directoryActions = SettingsInlineActions(receive.Copy);
        SettingsAction(directoryActions, "更改另存为位置", "edit", () =>
        {
            var dialog = new OpenFolderDialog { Title = "选择另存为的初始文件夹", InitialDirectory = state.ReceiveDirectory };
            if (dialog.ShowDialog(this) != true) return;
            if (cache.Contains(dialog.FolderName)) state.Say("另存为的位置不能设在缓存区内。");
            else state.SetReceiveDirectory(dialog.FolderName);
        });
        SettingsAction(directoryActions, "打开旧接收目录", "external", () => OpenDir(state.ReceiveDirectory));

        CacheSettings(page);
        var (local, _) = SettingsDetails(page, "本地数据", "drive", "配置目录、清除接收记录");
        var profile = SettingsRow(local, "settings", "配置目录", "CampusLink 在此保存本机设置。");
        SettingsAction(profile.Controls, "打开配置目录", "external", () => OpenDir(state.DataDirectory));
        var received = SettingsRow(local, "history", "接收记录", "清除路径、大小和接收时间记录，不删除文件。");
        SettingsAction(received.Controls, "清除接收记录", "trash", ClearInbox, warning: true);
    }

    internal static Expander Disclosure(Panel parent, FrameworkElement body, string title, string icon, string summary)
    {
        var section = new Expander { Header = title, Content = body };
        section.SetResourceReference(StyleProperty, "Disclosure");
        Glyph.SetIcon(section, icon);
        AutomationProperties.SetName(section, title);
        AutomationProperties.SetHelpText(section, summary);
        AutomationProperties.SetHeadingLevel(section, AutomationHeadingLevel.Level2);
        section.Expanded += (_, e) =>
        {
            // A header near the bottom should reveal its options, not just turn its arrow.
            if (e.OriginalSource != section || !section.IsKeyboardFocusWithin) return;
            section.Dispatcher.InvokeAsync(() =>
            {
                if (section.IsExpanded) section.BringIntoView(new Rect(0, 0, section.ActualWidth, Math.Min(260, section.ActualHeight)));
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        };
        parent.Children.Add(section);
        return section;
    }

    private static (SettingsBlock Rows, Expander Section) SettingsDetails(SettingsPanel page, string title, string icon, string summary = "")
    {
        var rows = new SettingsBlock(page, title);
        var section = Disclosure(page, rows, title, icon, summary);
        section.Margin = new(0, 0, 0, 10);
        return (rows, section);
    }

    private void DescribeSettings(Expander section, Func<string> describe, params string[] properties)
    {
        AutomationProperties.SetHelpText(section, describe());
        state.PropertyChanged += (_, change) =>
        {
            if (properties.Contains(change.PropertyName)) AutomationProperties.SetHelpText(section, describe());
        };
    }

    private static StackPanel SettingsSection(SettingsPanel parent, string title)
    {
        var heading = SettingsText(title, 14, "Ink", true);
        heading.Margin = new(2, 0, 0, 7);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        parent.Children.Add(heading);
        var group = new SettingsBlock(parent, title);
        var border = new Border { Child = group, Margin = new(0, 0, 0, 19) };
        border.SetResourceReference(StyleProperty, "SettingsGroup");
        parent.Children.Add(border);
        return group;
    }

    private static (StackPanel Copy, StackPanel Controls) SettingsRow(Panel group, string icon, string title, string? detail)
    {
        var row = new DockPanel { Margin = new(15, 0, 15, 0), MinHeight = 59 };
        if (group.Children.Count > 0)
        {
            var divider = new Border { Height = 1, Margin = new(44, 0, 0, 0) };
            divider.SetResourceReference(Border.BackgroundProperty, "Line");
            DockPanel.SetDock(divider, Dock.Top);
            row.Children.Add(divider);
        }
        var tile = SettingsTile(icon);
        tile.Margin = new(0, 12, 12, 0);
        tile.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(tile, Dock.Left);
        row.Children.Add(tile);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(controls, Dock.Right);
        row.Children.Add(controls);

        var copy = new StackPanel { Margin = new(0, 10, 12, 10), VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(SettingsText(title, 14, "Ink", true));
        if (detail is not null) SettingsNote(copy, detail);
        row.Children.Add(copy);
        group.Children.Add(row);
        if (group is SettingsBlock section) section.Index(row, icon, title, detail);
        return (copy, controls);
    }

    private static Border SettingsTile(string icon, double size = 32, double glyph = 17)
    {
        var tile = new Border { Child = new Glyph { Kind = icon, Width = glyph, Height = glyph } };
        tile.SetResourceReference(StyleProperty, "IconTile");
        tile.Width = tile.Height = size;
        return tile;
    }

    private static TextBlock SettingsText(string text, double size, string brush, bool strong = false)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size,
            FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return label;
    }

    private static TextBlock SettingsNote(Panel parent, string text, bool live = false)
    {
        var label = SettingsText(text, 13, "Soft");
        label.Margin = new(0, 3, 0, 0);
        if (live) AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
        parent.Children.Add(label);
        return label;
    }

    private static TextBlock SettingsPath(Panel parent, string path)
    {
        var label = SettingsNote(parent, path);
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.SetBinding(ToolTipProperty, new System.Windows.Data.Binding(nameof(TextBlock.Text)) { Source = label });
        return label;
    }

    private static WrapPanel SettingsInlineActions(Panel parent)
    {
        var actions = new WrapPanel { Margin = new(0, 8, 0, 0) };
        parent.Children.Add(actions);
        return actions;
    }

    private static Button SettingsAction(Panel parent, string title, string icon, Action click, bool primary = false, bool warning = false)
    {
        var button = new Button { Content = title, Padding = new(11, 7, 11, 7) };
        Glyph.SetIcon(button, icon);
        if (parent is WrapPanel) button.Margin = new(0, 0, 6, 4);
        if (primary || warning) button.SetResourceReference(StyleProperty, primary ? "Primary" : "Caution");
        button.Click += (_, _) => click();
        parent.Children.Add(button);
        return button;
    }

    private static CheckBox SettingsToggle(Panel group, string icon, string title, string detail, string property)
    {
        var toggle = SettingsToggle(group, icon, title, detail);
        Bind(toggle, ToggleButton.IsCheckedProperty, property, true);
        return toggle;
    }

    private static CheckBox SettingsToggle(Panel group, string icon, string title, string detail, bool initial, Action<bool> change)
    {
        var toggle = SettingsToggle(group, icon, title, detail);
        toggle.IsChecked = initial;
        toggle.Checked += (_, _) => change(true);
        toggle.Unchecked += (_, _) => change(false);
        return toggle;
    }

    internal static CheckBox SettingsToggle(Panel group, string icon, string title, string detail)
    {
        // The complete row is the switch target, not just the track at the right.
        var content = new StackPanel();
        content.Children.Add(SettingsText(title, 14, "Ink", true));
        SettingsNote(content, detail);
        var toggle = new CheckBox { Content = content };
        Glyph.SetIcon(toggle, icon);
        toggle.SetResourceReference(StyleProperty, "SettingsSwitch");
        AutomationProperties.SetName(toggle, title);
        AutomationProperties.SetHelpText(toggle, detail);
        if (group.Children.Count > 0)
        {
            var divider = new Border { Height = 1, Margin = new(59, 0, 15, 0) };
            divider.SetResourceReference(Border.BackgroundProperty, "Line");
            group.Children.Add(divider);
        }
        group.Children.Add(toggle);
        if (group is SettingsBlock section) section.Index(toggle, icon, title, detail);
        return toggle;
    }
}
