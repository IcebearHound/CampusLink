using System.Windows.Automation;
using System.Windows.Threading;
using CampusLink.UI;

namespace CampusLink.App;

public partial class MainWindow
{
    private readonly SearchField inboxSearch = new("搜索接收记录", "搜索文件名、设备组或路径 · Ctrl+F");

    private FrameworkElement InboxPage()
    {
        const int pageSize = 20;
        int limit = pageSize;
        var content = new StackPanel();
        var surface = new Border { Child = content };
        surface.SetResourceReference(StyleProperty, "Card");
        var tools = new DockPanel();
        var range = new ComboBox { ItemsSource = new[] { "全部日期", "今天", "最近 7 天", "最近 30 天" },
            SelectedIndex = 0, Width = 122, Margin = new(9,0,0,0) };
        AutomationProperties.SetName(range, "接收日期");
        DockPanel.SetDock(range, Dock.Right);
        tools.Children.Add(range);
        tools.Children.Add(inboxSearch);
        content.Children.Add(tools);

        var summary = new DockPanel { Margin = new(2,10,0,1) };
        var count = SettingsText("", 13, "Soft");
        count.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(count, AutomationLiveSetting.Polite);
        var clear = QuickButton("清除接收记录", "trash", ClearInbox);
        clear.Margin = new(0);
        clear.ToolTip = "清除全部接收记录，不删除文件";
        DockPanel.SetDock(clear, Dock.Right);
        summary.Children.Add(clear);
        summary.Children.Add(count);
        content.Children.Add(summary);
        var list = new StackPanel();
        content.Children.Add(list);
        Button more = null!;
        more = QuickButton("显示更多收件", "chevron", () => { limit += pageSize; Paint(); });
        more.HorizontalAlignment = HorizontalAlignment.Center;
        more.Margin = new(0,10,0,0);
        content.Children.Add(more);

        void Paint()
        {
            list.Children.Clear();
            if (!surface.IsVisible) return;
            var all = state.RecentReceipts;
            var words = inboxSearch.Query.Replace('/','\\').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var areas = FileAreas();
            int days = range.SelectedIndex switch { 1 => 1, 2 => 7, 3 => 30, _ => 0 };
            var today = DateTime.Today;
            var found = all.Where(item => days == 0 || item.At.LocalDateTime.Date >= today.AddDays(1 - days))
                .Select(item => (Item: item, Folder: ReceiptFolder(item,areas)))
                .Where(row => words.All(word => row.Item.Local.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                    row.Folder.Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
            bool filtered = days != 0 || words.Length > 0;
            count.Text = (filtered ? $"匹配 {found.Length} / {all.Count} 项" : $"共 {all.Count} 项") +
                (found.Length > 0 ? $"   ·   {FileSize.Format(found.Sum(row => (double)row.Item.Size))}" : "");
            clear.IsEnabled = all.Count > 0;
            more.Visibility = found.Length > limit ? Visibility.Visible : Visibility.Collapsed;
            if (found.Length == 0)
            {
                var blank = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new(8,32,8,36) };
                blank.Children.Add(SettingsTile(filtered ? "search" : "inbox", 48, 24));
                var title = SettingsText(filtered ? "没有匹配的接收记录" : "还没有收到文件", 16, "Ink", true);
                title.Margin = new(0,13,0,4);
                title.TextAlignment = TextAlignment.Center;
                blank.Children.Add(title);
                SettingsNote(blank, filtered ? "换个关键词，或试试其他日期。" : "接收完成后，可以在这里找到保存位置。").TextAlignment = TextAlignment.Center;
                var next = QuickButton(filtered ? "重置筛选" : "前往工作台", filtered ? "rollback" : "workspace", () =>
                {
                    if (filtered) { inboxSearch.Clear(); range.SelectedIndex = 0; inboxSearch.FocusSearch(); }
                    else ShowFiles();
                });
                next.Margin = new(0,12,0,0);
                next.HorizontalAlignment = HorizontalAlignment.Center;
                next.SetResourceReference(StyleProperty, "AccentAction");
                blank.Children.Add(next);
                list.Children.Add(blank);
                return;
            }
            DateTime? previous = null;
            foreach (var (item,folder) in found.Take(limit))
            {
                var date = item.At.LocalDateTime.Date;
                if (date != previous)
                {
                    string day = date == today ? "今天" : date == today.AddDays(-1) ? "昨天" : date.ToString("yyyy-MM-dd");
                    var label = SettingsText(day, 13, "Soft", true);
                    label.Margin = new(3,12,0,5);
                    AutomationProperties.SetHeadingLevel(label, AutomationHeadingLevel.Level2);
                    list.Children.Add(label);
                    previous = date;
                }
                list.Children.Add(ReceiptRow(item,folder));
            }
        }

        bool queued = false;
        state.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(state.RecentReceipts) || !surface.IsVisible || queued) return;
            queued = true;
            Dispatcher.InvokeAsync(() => { queued = false; Paint(); }, DispatcherPriority.Background);
        };
        inboxSearch.Changed += () => { limit = pageSize; Paint(); };
        range.SelectionChanged += (_, _) => { limit = pageSize; Paint(); };
        surface.IsVisibleChanged += (_, _) => Paint();
        return surface;
    }

    // Show the same location as the workbench, not an AppData path or group ID.
    // A receipt may outlive the file or the group; never touch the disk to label it.
    private static string ReceiptFolder(HistoryEntry item, FileSearchArea[] areas)
    {
        if (item.Temporary) return "临时缓存";
        var folder = Path.GetDirectoryName(item.Local) ?? "";
        foreach (var area in areas)
        {
            string root = area.Files.Root;
            if (folder.Equals(root, StringComparison.OrdinalIgnoreCase)) return area.Name;
            if (folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return area.Name + " / " + folder[(root.Length + 1)..].Replace("\\", " / ");
        }
        return folder.Length > 32 ? @"…\" + Path.GetFileName(folder) : folder;
    }

    private FrameworkElement ReceiptRow(HistoryEntry item, string folder)
    {
        string name = Path.GetFileName(item.Local);
        var row = new DockPanel { Margin = new(0,3,0,2) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        var locate = QuickButton("定位", "folder", () => Locate(item.Local));
        AutomationProperties.SetName(locate, "定位收件 " + name);
        locate.ToolTip = "在资源管理器中显示";
        locate.SetResourceReference(StyleProperty, "Control");
        actions.Children.Add(locate);
        var copy = QuickButton(null, "copy", () => CopyPrivate(item.Local, "已复制保存路径。"));
        AutomationProperties.SetName(copy, "复制路径 " + name);
        copy.ToolTip = "复制保存路径";
        actions.Children.Add(copy);
        var forget = QuickButton(null, "close", () =>
        {
            if (PopupWindow.Confirm(this, "移除接收记录？", $"仅移除「{name}」的这条记录，已保存的文件不受影响。", "移除记录", "history"))
                state.ForgetReceipts(new HashSet<HistoryEntry> { item });
        });
        AutomationProperties.SetName(forget, "移除接收记录 " + name);
        forget.ToolTip = "移除记录，保留文件";
        actions.Children.Add(forget);

        var tile = SettingsTile(FileGlyph.For(name), 34, 17);
        tile.Margin = new(0,0,11,0);
        row.Children.Add(tile);
        var info = new StackPanel { ToolTip = item.Local, VerticalAlignment = VerticalAlignment.Center, Margin = new(0,0,10,0) };
        var label = SettingsText(name, 14, "Ink", true);
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        info.Children.Add(label);
        var location = SettingsPath(info, $"{item.At.LocalDateTime:HH:mm}   ·   {FileSize.Format(item.Size)}   ·   {folder}");
        location.ToolTip = item.Local;
        AutomationProperties.SetHelpText(location,item.Local);
        row.Children.Add(info);
        var border = new Border { Child = row, Padding = new(9,6,2,6), CornerRadius = new(9) };
        border.SetResourceReference(Border.BackgroundProperty, "Inset");
        border.Margin = new(0,2,0,2);
        return border;
    }

    private void ClearInbox()
    {
        // File arrivals continue during a modal dialog. Only clear the records we confirmed.
        var snapshot = state.RecentReceipts.ToHashSet();
        if (snapshot.Count == 0) { ToastMessage("没有可清除的接收记录。"); return; }
        if (PopupWindow.Confirm(this, "清除接收记录？", $"清除本机全部 {snapshot.Count} 条接收记录，包括筛选外的记录。文件和本次运行的传输活动会保留。", "清除记录", "trash"))
            state.ForgetReceipts(snapshot);
    }
}
