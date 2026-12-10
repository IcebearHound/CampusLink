using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;
using CampusLink.UI;

namespace CampusLink.App;

public partial class MainWindow
{
    private FrameworkElement OptionsPage()
    {
        var tabs = new TabControl();
        tabs.SetResourceReference(StyleProperty, "SettingsCategories");
        AutomationProperties.SetName(tabs, "设置分类");

        StackPanel Category(string name, string icon)
        {
            var content = new StackPanel { Margin = new(0, 18, 0, 0) };
            var tab = new TabItem { Header = name, Content = content };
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
        network.Children.Add(new NetworkCheckPanel(diagnostics, () => MaintenanceBusy, primaryCheck: true)
        {
            Margin = new(16, 14, 16, 12)
        });
        UpdateSettings(Category("软件更新", "download"));
        tabs.SelectionChanged += (_, e) => { if (e.Source == tabs) PageScroll.ScrollToTop(); };
        return tabs;
    }

    private void GeneralSettings(Panel page)
    {
        var theme = SettingsSection(page, "外观");
        var appearance = SettingsRow(theme, "sun", "外观主题", "主窗口和小组件同步切换，也可跟随 Windows。");
        var picker = new AppearancePicker { Width = 146 };
        Bind(picker, Selector.SelectedValueProperty, nameof(state.Appearance), true);
        appearance.Controls.Children.Add(picker);

        var desktop = SettingsSection(page, "启动与托盘");
        SettingsToggle(desktop, "enter", "登录 Windows 时启动", "登录当前 Windows 账户后自动运行 CampusLink。", nameof(state.Startup));
        SettingsToggle(desktop, "minimize", "关闭窗口时保留托盘", "关闭主窗口后继续运行，可从系统托盘重新打开。", nameof(state.TrayOnClose));

        var help = SettingsSection(page, "帮助");
        var guide = SettingsRow(help, "help", "使用导览", "回顾配对、共享工作区和小组件的用法。");
        SettingsAction(guide.Controls, "重看使用导览", "arrow", ShowGuide);
    }

    private void WidgetSettings(Panel page)
    {
        var placement = SettingsSection(page, "窗口位置");
        SettingsToggle(placement, "pin", "小组件保持置顶", "让小组件显示在普通窗口上方。", nameof(state.WidgetPinned));

        var triggers = SettingsSection(page, "自动弹出");
        SettingsToggle(triggers, "upload", "拖动文件时弹出", "从文件资源管理器或桌面拖动文件时显示，不抢焦点。", nameof(state.WidgetOnDrag));
        SettingsToggle(triggers, "download", "接收文件时弹出", "文件接收完成后显示，不抢焦点。", nameof(state.WidgetOnReceive));
        AddWidgetShortcutRows(SettingsSection(page, "全局快捷键"), inSettings: true);
    }

    private void StorageSettings(Panel page)
    {
        var workspace = SettingsSection(page, "共享工作区");
        var files = SettingsRow(workspace, "folder", "共享文件夹", "本机文件的资源管理器入口。各设备组的收件保存在自己的组文件夹。");
        SettingsPath(files.Copy, SharedFiles.Root);
        SettingsAction(files.Controls, "打开共享文件夹", "external", () => OpenDir(SharedFiles.Root));
        SettingsToggle(workspace, "monitor", "在「此电脑」中显示共享文件夹", "在 Windows 文件资源管理器中保留工作区入口。",
            state.Options.ShowWorkspaceInThisPc, value => { state.Options.ShowWorkspaceInThisPc = value; state.Save(); ConfigureWorkspace(); });
        SettingsToggle(workspace, "transfer", "连接时自动共享写入的文件", "当前组为单设备直连时，从资源管理器或其他应用写入本机共享文件夹即可发送。",
            state.Options.ShareFolderWrites, value => { state.Options.ShareFolderWrites = value; state.Save(); RefreshConnectionView(); });
        var groupFiles = SettingsRow(workspace,"devices","设备组文件位置","每组使用独立文件夹。删除设备组后，已保存的文件仍可在这里找回。");
        SettingsAction(groupFiles.Controls,"打开设备组文件位置","external",()=>OpenDir(GroupWorkspaceRoot));
        var removed = SettingsRow(workspace, "history", "已移除文件", "从共享工作区移出的文件可在这里查看。");
        SettingsAction(removed.Controls, "打开已移除文件", "external", OpenRemovedWorkspaceFolder);

        var locations = SettingsSection(page, "另存为");
        var receive = SettingsRow(locations, "file", "默认位置", "选择「另存为」时，文件选择器从此目录打开。");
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
        var local = SettingsSection(page, "本地数据");
        var profile = SettingsRow(local, "settings", "配置目录", "CampusLink 在此保存本机设置。");
        SettingsAction(profile.Controls, "打开配置目录", "external", () => OpenDir(state.DataDirectory));
        var received = SettingsRow(local, "history", "接收记录", "清除路径、大小和接收时间记录，不删除文件。");
        SettingsAction(received.Controls, "清除接收记录", "trash", () =>
        {
            if (Prompt("清除接收记录？", "保留已经收到的文件。", [("取消", 0), ("清除记录", 1)], confirmIcon: "trash") == 1)
                state.ClearReceived();
        }, warning: true);
    }

    private static StackPanel SettingsSection(Panel parent, string title)
    {
        var heading = SettingsText(title, 14, "Ink", true);
        heading.Margin = new(2, 0, 0, 7);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        parent.Children.Add(heading);
        var group = new StackPanel();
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
        var label = SettingsText(text, 12.5, "Soft");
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
        return toggle;
    }
}
