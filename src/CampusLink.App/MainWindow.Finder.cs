using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace CampusLink.App;

public partial class MainWindow
{
    private readonly TabControl settingsTabs = new();
    private readonly List<Destination> settingLinks = [];

    // Register each setting as the real row is constructed. Index the label and help,
    // not paths, clipboard content, editable values or the current network report.
    private sealed class SettingsPanel(MainWindow owner, TabItem tab) : StackPanel
    {
        internal void Register(FrameworkElement row, string section, string icon, string title, string? help)
        {
            owner.settingLinks.Add(new(title, $"{tab.Header}  /  {section}", icon, () => owner.RevealSetting(tab, row),
                Keywords: help + " " + Aliases(title)));
        }

        private static string Aliases(string title) => title switch
        {
            "登录 Windows 时启动" => "自启 开机 自动启动 登录启动",
            "外观主题" => "浅色 深色 暗色 夜间 明亮 系统 皮肤",
            "强调色" => "配色 调色板 主题颜色 海蓝 青松 紫藤 石墨",
            "手动清理" => "一键清理缓存 清空缓存 临时文件",
            "恢复到上一版本" => "降级 回滚 还原",
            "网络自检与修复" => "断线 连不上 IPv6 Cloudflare DHCPv6 代理 网络检测",
            "检查更新" => "本版更新 升级 版本号 下载",
            "接收记录" => "最近接收 清除接收记录 历史",
            "另存为默认位置" => "下载目录 收件路径 下载文件夹",
            "已移除文件" => "找回 回收站 恢复 删除",
            _ => ""
        };
    }

    private sealed class SettingsBlock(SettingsPanel page, string section) : StackPanel
    {
        internal void Index(FrameworkElement row, string icon, string title, string? help) =>
            page.Register(row, section, icon, title, help);
    }

    private void RevealSetting(TabItem tab, FrameworkElement row)
    {
        Switch("Settings");
        settingsTabs.SelectedItem = tab;
        if (row.Parent is SettingsBlock { Parent: Expander section }) section.IsExpanded = true;
        RevealRow(row);
    }

    internal void RevealRow(FrameworkElement row,double contextAbove=.32)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (!row.IsVisible) return;
            // Put the result in context, rather than just showing its last pixel at the bottom.
            var scroll = state.Page == "Settings" ? SettingsScroll : PageScroll;
            if (scroll is null) return;
            var top = row.TranslatePoint(new Point(), scroll).Y + scroll.VerticalOffset;
            scroll.ScrollToVerticalOffset(Math.Max(0, top - scroll.ViewportHeight * contextAbove));
            if (!row.Focusable) { row.Focusable = true; KeyboardNavigation.SetIsTabStop(row, false); }
            row.Focus();
            if (AdornerLayer.GetAdornerLayer(row) is not { } layer) return;
            var highlight = new SearchHighlight(row) { IsHitTestVisible = false };
            layer.Add(highlight);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (_, _) => { timer.Stop(); layer.Remove(highlight); };
            timer.Start();
        }, DispatcherPriority.Loaded);
    }

    private sealed class SearchHighlight(FrameworkElement row) : Adorner(row)
    {
        protected override void OnRender(DrawingContext drawingContext)
        {
            var bounds = new Rect(AdornedElement.RenderSize);
            bounds.Inflate(-1, -1);
            if (!bounds.IsEmpty) drawingContext.DrawRoundedRectangle(null,
                new Pen((Brush)((FrameworkElement)AdornedElement).FindResource("Accent"), 1.5), bounds, 9, 9);
        }
    }

    private void EditMachine(object sender, RoutedEventArgs e) => RenameMachine();

    private void RenameMachine()
    {
        Switch("Connect");
        Dispatcher.InvokeAsync(browser.FocusName, DispatcherPriority.Loaded);
    }

    private void OpenFinder(object sender, RoutedEventArgs e) => FindDestination();
    private void OpenSettingsFinder(object sender, RoutedEventArgs e) => FindDestination(settings: true);
    private void OpenFileFinder(object sender, RoutedEventArgs e) => FindFiles();

    private FileSearchArea[] FileAreas() => [new("本机文件",SharedFiles,localFiles),..browser.GroupSearchAreas];

    private void FindFiles() => QuickFinder.FindFiles(this,FileAreas());

    private void FindDestination(bool settings = false)
    {
        if (GuideVisible || !IsVisible) return;
        QuickFinder.Show(this, settings ? settingLinks : ActionsAndPages().Concat(settingLinks), settings);
    }

    private IEnumerable<Destination> ActionsAndPages()
    {
        yield return new("配对设备", "创建邀请、加入配对或查找附近设备", "link", browser.AddDevice, "Ctrl+N", "二维码 配对码 离线");
        yield return new("选择文件…", "添加到当前工作区，有可用设备时发起共享", "upload",
            () => _ = PickForGroupAsync(false, this, browser.SelectedGroup, reveal: true), "Ctrl+O", "发送 传输 文件夹");
        yield return new("本机文件", "工作台  /  本机文件区", "folder", () => ShowFiles(LocalCard), Keywords: "共享工作区");
        yield return new("查找文件", "跨文件夹搜索本机和各设备组中的文件", "search", FindFiles, "Ctrl+Shift+F", "搜索文件 路径");
        yield return new("传输活动", "工作台  /  本次运行的收发进度", "transfer", () => ShowActivity(), "Ctrl+T", "暂停 取消 重试 传输记录");
        yield return new("最近接收", "查找已经收到的文件", "inbox", () => Switch("Inbox"), "Ctrl+J", "下载 收件 历史");
        yield return new("粘贴到本机文件", "从资源管理器复制文件或文件夹，不自动发送", "clipboard",
            PasteFromExplorer, "Ctrl+V", "暂存 粘贴文件");
        yield return new("修改本机名称", "设备  /  对方看到的名称", "edit", RenameMachine, Keywords: "改名 重命名");
        yield return new("远程访问", "管理远程桌面、信任与唤醒", "monitor", browser.OpenRemoteAccessSettings, Keywords: "控制 键鼠 管理员 RDP");
        yield return new("打开小组件", "使用浮动文件窗口", "widget", Program.ShowWidget, "Ctrl+Shift+W");
        yield return new("工作台", "设备组和文件", "workspace", () => ShowFiles(), "Ctrl+1");
        yield return new("设备", "配对历史与信任", "devices", ShowDevicePage, "Ctrl+2", "重连 蓝牙");
        yield return new("剪贴板", "绑定设备和浏览剪贴板记录", "clipboard", () => Switch("Clipboard"), "Ctrl+3");
        yield return new("统计", "查看流量与远程会话用量", "chart", () => Switch("Usage"), "Ctrl+4", "导出 CSV");
        yield return new("设置", "管理这台电脑的偏好", "settings", () => Switch("Settings"), "Ctrl+5");
        yield return new("添加快捷访问", "在工作台固定常用入口", "pin", () => { ShowFiles(); ChooseQuickAccess(); });
        foreach (var group in browser.GroupFileShortcuts)
            yield return new(group.Name, "工作台  /  设备组", "devices", () => _ = OpenQuickAccess(group));
        foreach (var device in browser.DeviceDestinations()) yield return device;
    }
}
