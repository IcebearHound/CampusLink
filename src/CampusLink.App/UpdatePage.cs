using System.Diagnostics;
using System.Windows.Threading;

namespace CampusLink.App;

public partial class MainWindow
{
    private DispatcherTimer? updatesClock;
    private Button? rollbackButton;
    private TextBlock? updateStatus;
    private CheckBox? promptsSetting;
    private bool checkingUpdates, applyingUpdate;

    private void UpdateSettings(Panel parent)
    {
        var card = Card(parent, "软件更新", $"当前版本 v{Maintenance.Version} · 来自 CampusLink 的 GitHub Releases");
        Setting("每日自动检查", state.Options.AutoCheckUpdates, value => state.Options.AutoCheckUpdates = value);
        promptsSetting = Setting("发现新版本时弹出提示", state.Options.UpdatePrompts, value => state.Options.UpdatePrompts = value);
        var actions = Actions(card);
        Action(actions, "检查更新", async () => await CheckUpdatesAsync(true), true);
        rollbackButton = Action(actions, "回撤上一版本", async () => await RollbackAsync());
        updateStatus = Label(card, "", 2);
        RefreshMaintenance();
        CheckBox Setting(string name, bool initial, Action<bool> onChange)
        {
            var item = new CheckBox { Content = name, IsChecked = initial };
            item.Checked += (_, _) => { onChange(true); state.Save(); };
            item.Unchecked += (_, _) => { onChange(false); state.Save(); };
            card.Children.Add(item);
            return item;
        }
    }

    internal void BeginUpdateChecks()
    {
        updatesClock = new DispatcherTimer { Interval = TimeSpan.FromMinutes(20) };
        updatesClock.Tick += async (_, _) => await CheckUpdatesAsync(false);
        updatesClock.Start();
        _ = CheckAfterStartupAsync();

        async Task CheckAfterStartupAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(7));
            if (!Program.Quitting) await CheckUpdatesAsync(false);
        }
    }

    internal void RefreshMaintenance()
    {
        if (rollbackButton is null) return;
        Version? previous;
        try { previous = Maintenance.Current.AvailableRollback(); }
        catch (Exception ex) when (Maintenance.Expected(ex)) { previous = null; }
        rollbackButton.IsEnabled = previous is not null;
        rollbackButton.Content = previous is not null ? $"回撤到 v{previous}" : "回撤上一版本";
        if (updateStatus is not null)
            updateStatus.Text = previous is null ? "完成一次原地更新后，这里会保留一个可回撤的版本。" : "回撤保留个人设置和接收文件。";
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (checkingUpdates || applyingUpdate || Program.Quitting) return;
        if (!manual && (!state.Options.AutoCheckUpdates || !IsEnabled || GuideVisible ||
            state.Options.LastUpdateCheck is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromDays(1))) return;
        checkingUpdates = true;
        if (updateStatus is not null) updateStatus.Text = "正在检查 GitHub 发行版…";
        state.Options.LastUpdateCheck = DateTimeOffset.UtcNow;
        state.Save();
        UpdateOffer? offer;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            offer = await UpdateFeed.CheckAsync(Maintenance.Version, deadline.Token);
        }
        catch (Exception ex) when (Maintenance.Expected(ex))
        {
            if (updateStatus is not null) updateStatus.Text = "检查失败 · 无法访问 GitHub Releases";
            if (manual) state.Say("无法访问 GitHub Releases。请检查连接后重试。");
            checkingUpdates = false;
            return;
        }
        try
        {
            if (Program.Quitting) return;
            if (updateStatus is not null) updateStatus.Text = offer is null ? $"v{Maintenance.Version} 已是最新版本。" : $"发现新版本 v{offer.Version}。";
            if (offer is null) { if (manual) state.Say($"CampusLink v{Maintenance.Version} 已是最新版本。"); return; }
            if (!manual && !state.Options.UpdatePrompts) return;
            Program.ShowMain();
            if (ShowUpdatePrompt(offer)) await RunUpdateAsync(offer);
        }
        finally { checkingUpdates = false; }
    }

    private bool ShowUpdatePrompt(UpdateOffer offer)
    {
        var dialog = NewUtilityWindow($"更新到 v{offer.Version}", 560);
        var form = (StackPanel)dialog.Content;
        Label(form, $"当前 v{Maintenance.Version}  →  v{offer.Version}   ·   {FileSize.Format(offer.Size)}");
        var notes = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 290,
            Margin = new(0, 5, 0, 7),
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, Margin = new(13),
                Text = string.IsNullOrWhiteSpace(offer.Notes) ? "发行版未提供摘要。" : offer.Notes
            }
        };
        var panel = new Border { Child = notes, CornerRadius = new(9) };
        panel.SetResourceReference(Border.BackgroundProperty, "Inset");
        form.Children.Add(panel);
        Label(form, "更新准备就绪后，CampusLink 会结束远程桌面和设备连接，中断尚未完成的传输，然后自动重启。");
        var actions = Actions(form);
        Action(actions, MaintenanceBusy ? "结束并更新" : "原地更新", () => dialog.DialogResult = true, true);
        Action(actions, "跳过一次", dialog.Close).IsCancel = true;
        Action(actions, "永不提示", () =>
        {
            if (promptsSetting is not null) promptsSetting.IsChecked = false;
            else { state.Options.UpdatePrompts = false; state.Save(); }
            dialog.Close();
        }).ToolTip = "关闭自动弹窗。仍可在设置检查更新或重新开启提示。";
        Action(actions, "发行说明", () =>
        {
            try { Process.Start(new ProcessStartInfo(offer.ReleasePage.AbsoluteUri) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { state.Say("无法打开浏览器。"); }
        });
        return dialog.ShowDialog() == true;
    }

    private async Task RollbackAsync()
    {
        Version? previous;
        try { previous = Maintenance.Current.AvailableRollback(); }
        catch (Exception ex) when (Maintenance.Expected(ex)) { state.Say("上一版本不可用。"); return; }
        if (previous is null) { state.Say("没有可回撤的上一版本。"); return; }
        if (Prompt($"回撤到 v{previous}？", "CampusLink 将重新启动。个人设置和接收文件不会删除；回撤完成后不再保留当前版本。",
            [("取消", 0), ("回撤并重启", 1)]) == 1)
            await RunUpdateAsync(null);
    }

    private async Task RunUpdateAsync(UpdateOffer? offer)
    {
        if (applyingUpdate) return;
        if (offer is null && MaintenanceBusy) { state.Say("请先结束当前传输、连接或内置主机串流，再回撤版本。"); return; }
        applyingUpdate = true;
        PreparedUpdate? prepared = null;
        try
        {
            var title = offer is null ? "准备回撤" : "下载并验证更新";
            var dialog = NewUtilityWindow(title, 455);
            var form = (StackPanel)dialog.Content;
            var note = Label(form, "准备程序目录…");
            var meter = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100, IsIndeterminate = true, Margin = new(0, 8, 0, 10) };
            form.Children.Add(meter);
            var cancel = Action(form, "取消", dialog.Close);
            cancel.IsCancel = true;
            using var ct = new CancellationTokenSource();
            Task? working = null;
            Exception? error = null;
            dialog.Closed += (_, _) => { if (prepared is null) ct.Cancel(); };
            dialog.Loaded += (_, _) => working = DoWorkAsync();
            async Task DoWorkAsync()
            {
                try
                {
                    var progress = new Progress<double>(p =>
                    {
                        meter.IsIndeterminate = p >= 100;
                        meter.Value = p;
                        note.Text = p < 0 ? "此安装目录不可写，请在 Windows 提示中授权更新助手。"
                            : p < 100 ? $"正在下载 · {p:0}%" : "正在校验、解压并准备重启…";
                    });
                    var profile = Program.UpdateProfile;
                    prepared = await Task.Run(() => Maintenance.PrepareAsync(offer, profile, progress, ct.Token));
                    if (dialog.IsVisible) dialog.Close();
                }
                catch (Exception ex) when (Maintenance.Expected(ex))
                {
                    if (!ct.IsCancellationRequested)
                    {
                        error = ex;
                        dialog.Close();
                    }
                }
            }
            dialog.ShowDialog();
            if (working is not null) await working;
            if (error is { } failure)
            {
                state.Say(failure switch
                {
                    UnauthorizedAccessException => "无法写入更新目录，当前版本不受影响。",
                    OperationCanceledException => failure.Message,
                    IOException or InvalidDataException => failure.Message,
                    _ => "未能准备更新，当前版本仍可正常使用。"
                });
                return;
            }
            if (prepared is null || ct.IsCancellationRequested) return;
            if (offer is null && MaintenanceBusy) { state.Say("尚未回撤。请先结束当前传输、连接或内置主机串流。"); return; }
            if (Program.RestartForUpdate(prepared)) prepared = null;
        }
        catch (Exception ex) when (Maintenance.Expected(ex))
        {
            state.Say(ex is IOException ? ex.Message : "无法启动更新进程；当前版本仍可用。");
        }
        finally
        {
            if (prepared is not null)
            {
                try { Maintenance.Abandon(prepared); }
                catch (Exception ex) when (Maintenance.Expected(ex)) { state.Say("部分更新暂存未能清理。"); }
            }
            applyingUpdate = false;
        }
    }
}
