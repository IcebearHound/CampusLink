using System.Diagnostics;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Threading;

namespace CampusLink.App;

public partial class MainWindow
{
    private DispatcherTimer? updatesClock;
    private Button? checkUpdatesButton, rollbackButton;
    private TextBlock? updateStatus, rollbackStatus;
    private Expander? rollbackSection;
    private CheckBox? promptsSetting;
    private bool checkingUpdates, applyingUpdate, rollbackAvailable;

    private void UpdateSettings(SettingsPanel parent)
    {
        var banner = new Border
        {
            CornerRadius = new(12), BorderThickness = new(1), Padding = new(17), Margin = new(0, 0, 0, 19)
        };
        banner.SetResourceReference(Border.BackgroundProperty, "Hero");
        banner.SetResourceReference(Border.BorderBrushProperty, "HeroLine");
        parent.Children.Add(banner);
        parent.Register(banner, "当前版本", "download", "检查更新", "GitHub Releases");
        var row = new DockPanel();
        banner.Child = row;
        var icon = SettingsTile("download", 42, 22);
        icon.Margin = new(0, 0, 13, 0);
        row.Children.Add(icon);
        var action = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(action, Dock.Right);
        row.Children.Add(action);
        SettingsAction(action, "本版更新", "history", ShowCurrentRelease).Margin = new(0, 0, 8, 0);
        checkUpdatesButton = SettingsAction(action, "检查更新", "refresh", async () => await CheckUpdatesAsync(true), primary: true);

        var version = new StackPanel { Margin = new(0, 0, 14, 0) };
        row.Children.Add(version);
        version.Children.Add(SettingsText("当前版本", 12, "Accent", true));
        version.Children.Add(SettingsText($"v{Maintenance.Version}", 28, "Ink", true));
        SettingsNote(version, "更新来源：GitHub Releases");
        updateStatus = SettingsNote(version, "", live: true);
        updateStatus.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        updateStatus.Visibility = Visibility.Collapsed;

        var preferences = SettingsSection(parent, "自动更新偏好");
        var automatic = SettingsToggle(preferences, "clock", "每日自动检查", "应用运行时每天检查一次，不会自动安装。",
            state.Options.AutoCheckUpdates, value => { state.Options.AutoCheckUpdates = value; state.Save(); });
        promptsSetting = SettingsToggle(preferences, "bell", "发现新版本时弹出提示", "仅用于自动检查，手动检查不受影响。",
            state.Options.UpdatePrompts, value => { state.Options.UpdatePrompts = value; state.Save(); });
        promptsSetting.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(CheckBox.IsChecked)) { Source = automatic });

        var (recovery, section) = SettingsDetails(parent, "版本回撤", "rollback");
        rollbackSection = section;
        var rollback = SettingsRow(recovery, "rollback", "恢复到上一版本", "回撤后重启，个人设置和接收文件会保留。");
        rollbackButton = SettingsAction(rollback.Controls, "回撤上一版本", "rollback", async () => await RollbackAsync(), warning: true);
        rollbackStatus = SettingsNote(rollback.Copy, "", live: true);
        RefreshMaintenance();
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
        rollbackAvailable = previous is not null;
        AutomationProperties.SetHelpText(rollbackSection!, previous is null ? "暂无可回撤版本" : $"可回撤到 v{previous}");
        rollbackButton.Content = previous is not null ? $"回撤到 v{previous}" : "回撤上一版本";
        rollbackStatus!.Text = previous is null ? "完成一次原地更新后才有可回撤的版本。" : "";
        rollbackStatus.Visibility = previous is null ? Visibility.Visible : Visibility.Collapsed;
        UpdateMaintenanceActions();
    }

    private void UpdateMaintenanceActions()
    {
        bool idle = !checkingUpdates && !applyingUpdate;
        checkUpdatesButton!.IsEnabled = idle;
        checkUpdatesButton.Content = checkingUpdates ? "正在检查…" : "检查更新";
        rollbackButton!.IsEnabled = idle && rollbackAvailable;
    }

    private void ShowUpdateStatus(string text)
    {
        if (updateStatus is null) return;
        updateStatus.Text = text;
        updateStatus.Visibility = Visibility.Visible;
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (checkingUpdates || applyingUpdate || Program.Quitting) return;
        if (!manual && (!state.Options.AutoCheckUpdates || !IsEnabled || GuideVisible ||
            state.Options.LastUpdateCheck is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromDays(1))) return;
        checkingUpdates = true;
        UpdateMaintenanceActions();
        ShowUpdateStatus("正在检查 GitHub Releases…");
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
            ShowUpdateStatus("检查失败 · 无法访问 GitHub Releases");
            if (manual) state.Say("无法访问 GitHub Releases。请检查连接后重试。");
            checkingUpdates = false;
            UpdateMaintenanceActions();
            return;
        }
        try
        {
            if (Program.Quitting) return;
            ShowUpdateStatus(offer is null ? $"v{Maintenance.Version} 已是最新版本。" : $"发现新版本 v{offer.Version}。");
            if (offer is null) { if (manual) state.Say($"CampusLink v{Maintenance.Version} 已是最新版本。"); return; }
            if (!manual && !state.Options.UpdatePrompts) return;
            Program.ShowMain();
            if (ShowUpdatePrompt(offer)) await RunUpdateAsync(offer);
        }
        finally { checkingUpdates = false; UpdateMaintenanceActions(); }
    }

    private void ShowCurrentRelease()
    {
        var dialog = NewUtilityWindow($"本版更新 · v{Maintenance.Version}", 580);
        var form = (StackPanel)dialog.Content;
        using var file = typeof(MainWindow).Assembly.GetManifestResourceStream("CampusLink.ReleaseNotes.md")!;
        using var reader = new StreamReader(file);
        AddReleaseNotes(form, Maintenance.Version, reader.ReadToEnd(), 400);
        var actions = Actions(form);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var close = Action(actions, "知道了", dialog.Close, true, "check");
        close.IsCancel = close.IsDefault = true;
        dialog.ShowDialog();
    }

    // The repository keeps the full history; older GitHub releases did too.
    // Only show the selected version. Treat all remote content as plain text.
    private static void AddReleaseNotes(Panel form, Version version, string notes, double height)
    {
        var body = new StackPanel { Margin = new(16, 13, 16, 3) };
        var heading = $"# CampusLink {version} ";
        foreach (string line in notes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool title = line.StartsWith(heading, StringComparison.Ordinal);
            if (line.StartsWith("# CampusLink ", StringComparison.Ordinal) && !title) break;
            string copy = title ? line[heading.Length..].TrimStart('·', ' ') :
                line.StartsWith("- ", StringComparison.Ordinal) ? line[2..] : line;
            var paragraph = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = title ? 17 : 14,
                LineHeight = title ? 26 : 23, Margin = new(0, 0, 0, 10) };
            paragraph.SetResourceReference(TextBlock.ForegroundProperty, title ? "Accent" : "Ink");
            var parts = copy.Split("**");
            AutomationProperties.SetName(paragraph, string.Concat(parts));
            for (int i = 0; i < parts.Length; i++)
                paragraph.Inlines.Add(new Run(parts[i]) { FontWeight = title || i % 2 == 1 ? FontWeights.SemiBold : FontWeights.Normal });
            body.Children.Add(paragraph);
        }
        if (body.Children.Count == 0) body.Children.Add(SettingsText("发行版未提供摘要。", 14, "Soft"));
        var scroll = new ScrollViewer { MaxHeight = height, Content = body };
        scroll.SetResourceReference(StyleProperty, "PageScroller");
        AutomationProperties.SetName(scroll, $"v{version} 更新摘要");
        var panel = new Border { Child = scroll, CornerRadius = new(10), Margin = new(0, 5, 0, 7) };
        panel.SetResourceReference(Border.BackgroundProperty, "Inset");
        form.Children.Add(panel);
    }

    private bool ShowUpdatePrompt(UpdateOffer offer)
    {
        var dialog = NewUtilityWindow($"更新到 v{offer.Version}", 560);
        var form = (StackPanel)dialog.Content;
        Label(form, $"当前 v{Maintenance.Version}  →  v{offer.Version}   ·   {FileSize.Format(offer.Size)}");
        AddReleaseNotes(form, offer.Version, offer.Notes, 290);
        Label(form, "更新准备就绪后，CampusLink 会结束远程桌面和设备连接，中断尚未完成的传输，然后自动重启。"+
            (Program.UpdateProfile is null && TrustedInputSetup.Enabled
                ? "管理员键鼠会一起更新，已授权设备无需重新确认。" : ""));
        var actions = Actions(form);
        Action(actions, MaintenanceBusy ? "结束并更新" : "原地更新", () => dialog.DialogResult = true, true, "download");
        Action(actions, "跳过一次", dialog.Close, icon: "close").IsCancel = true;
        Action(actions, "永不提示", () =>
        {
            if (promptsSetting is not null) promptsSetting.IsChecked = false;
            else { state.Options.UpdatePrompts = false; state.Save(); }
            dialog.Close();
        }, icon: "bell").ToolTip = "关闭自动弹窗。仍可在设置检查更新或重新开启提示。";
        Action(actions, "发行说明", () =>
        {
            try { Process.Start(new ProcessStartInfo(offer.ReleasePage.AbsoluteUri) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { state.Say("无法打开浏览器。"); }
        }, icon: "external");
        return dialog.ShowDialog() == true;
    }

    private async Task RollbackAsync()
    {
        Version? previous;
        try { previous = Maintenance.Current.AvailableRollback(); }
        catch (Exception ex) when (Maintenance.Expected(ex)) { state.Say("上一版本不可用。"); return; }
        if (previous is null) { state.Say("没有可回撤的上一版本。"); return; }
        if (Prompt($"回撤到 v{previous}？", "CampusLink 将重新启动。个人设置和接收文件不会删除；回撤完成后不再保留当前版本。",
            [("取消", 0), ("回撤并重启", 1)], confirmIcon: "rollback") == 1)
            await RunUpdateAsync(null);
    }

    private async Task RunUpdateAsync(UpdateOffer? offer)
    {
        if (applyingUpdate) return;
        if (offer is null && MaintenanceBusy) { state.Say("请先结束当前传输、连接或内置主机串流，再回撤版本。"); return; }
        applyingUpdate = true;
        UpdateMaintenanceActions();
        PreparedUpdate? prepared = null;
        try
        {
            var title = offer is null ? "准备回撤" : "下载并验证更新";
            var dialog = NewUtilityWindow(title, 455);
            var form = (StackPanel)dialog.Content;
            var note = Label(form, "准备程序目录…");
            var meter = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100, IsIndeterminate = true, Margin = new(0, 8, 0, 10) };
            form.Children.Add(meter);
            var cancel = Action(form, "取消", dialog.Close, icon: "close");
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
            UpdateMaintenanceActions();
        }
    }
}
