using System.Windows.Automation;
using Microsoft.Win32;

namespace CampusLink.App;

public partial class MainWindow
{
    private Button? clearCache;
    private TextBlock? cacheFeedback;

    private void CacheSettings(StackPanel outer)
    {
        var card = Card(outer, "传输缓存", "文件缓存保存传输中的数据和兼容打包文件。已进共享工作区的文件不会被清理。", "folder");
        var locations = TwoColumns(card);
        foreach (bool clipboard in new[] { false, true })
        {
            var title = clipboard ? "剪贴板缓存区" : "文件缓存区";
            var column = new StackPanel { Margin = new(0,5,12,4) };
            locations.Children.Add(column);
            Label(column,title).FontWeight = FontWeights.SemiBold;
            var path = Label(column,cache.Root(clipboard),0);
            path.ToolTip = path.Text;
            var actions = Actions(column);
            void Change(string? folder)
            {
                try
                {
                    cache.Change(clipboard,folder is null ? null : drive.Translate(folder));
                    path.ToolTip = path.Text = cache.Root(clipboard);
                    cacheFeedback!.Text = "后续传输使用新位置；原缓存仍可清理。";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                { cacheFeedback!.Text = "无法更改缓存位置：" + ex.Message; }
            }
            Action(actions,"更改位置", () =>
            {
                var picker = new OpenFolderDialog { Title = "选择" + title + "的上级文件夹",
                    InitialDirectory = Path.GetDirectoryName(cache.Root(clipboard)) };
                if (picker.ShowDialog(this) == true) Change(picker.FolderName);
            });
            Action(actions,"打开", () => OpenDir(cache.Root(clipboard)));
            Action(actions,"恢复默认", () => Change(null));
        }

        Label(card, "定期清理");
        int[] days = [0, 1, 7, 30];
        var retention = new ComboBox
        {
            ItemsSource = new[] { "关闭", "保留 1 天", "保留 7 天", "保留 30 天" },
            SelectedIndex = Math.Max(0,Array.IndexOf(days,state.Options.CacheRetentionDays)),
            MinWidth = 155, HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetName(retention,"定期清理");
        card.Children.Add(retention);
        retention.SelectionChanged += async (_, _) =>
        {
            if (retention.SelectedIndex < 0) return;
            state.Options.CacheRetentionDays = days[retention.SelectedIndex];
            state.Save();
            await CleanCacheAsync(manual:false);
        };
        clearCache = Action(Actions(card), "一键清理缓存", async () =>
        {
            if (CacheInUse)
            { cacheFeedback!.Text = "文件正在发送、保存或拖出，操作完成后可清理。"; return; }
            if (Prompt("清理文件和剪贴板缓存？",
                "未另存的临时收件、已中断的跨平台续传数据和本机剪贴板记录将被删除。保留正在接收的文件、已保存文件和系统剪贴板。",
                [("取消",0),("清理缓存",1)]) == 1)
                await CleanCacheAsync(manual:true);
        });
        cacheFeedback = Label(card,"定期清理在 App 启动和运行期间执行。重要文件请先另存或从小组件拖到常用文件夹。",1);
    }

    internal void StartCacheCleanup()
    {
        cacheClock.Start();
        _ = Dispatcher.InvokeAsync(() => CleanCacheAsync(manual:false), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private bool CacheInUse => browser.CacheInUse || Program.WidgetDraggingOut;

    private async Task CleanCacheAsync(bool manual)
    {
        if (Program.Quitting || CacheCleaning) return;
        if (CacheInUse)
        {
            if (manual) cacheFeedback!.Text = "文件正在发送、保存或拖出，操作完成后可清理。";
            return;
        }
        int keep = state.Options.CacheRetentionDays;
        if (!manual && keep is not (1 or 7 or 30)) return;
        CacheCleaning = true;
        clearCache!.IsEnabled = false;
        if (manual) cacheFeedback!.Text = "正在清理缓存…";
        try
        {
            DateTime? cutoff = manual ? null : DateTime.UtcNow.AddDays(-keep);
            var clip = CleanClipboardHistory(cutoff);
            var result = await browser.CleanCacheAsync(cutoff);
            if (Program.Quitting) return;
            state.ForgetCacheFiles(result.Deleted);
            if (manual || result.Deleted.Count + clip.Removed > 0 || result.Failed + clip.Failed > 0)
                cacheFeedback!.Text = $"清理了 {result.Deleted.Count} 个传输缓存文件、{clip.Removed} 条剪贴板记录。" +
                    (result.Failed + clip.Failed > 0 ? $"有 {result.Failed + clip.Failed} 处无法清理；请检查目录权限或文件占用。" : "");
        }
        finally
        {
            CacheCleaning = false;
            clearCache.IsEnabled = true;
        }
    }
}
