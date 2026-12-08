using System.Diagnostics;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;

namespace CampusLink.Setup;

internal partial class InstallerWindow : Window
{
    private enum Stage { Location, Installing, Ready }
    private enum Failure { None, Occupied, Permissions, Unwritable, AlreadyInstalled, VersionBlocked, ScopeMismatch, InstallChanged, UnsafeUpgrade, PendingUpdate, Running, Install, Launch, AutoStart, UacCancelled, Browse }
    private static readonly Version SetupVersion = typeof(InstallerWindow).Assembly.GetName().Version!;
    private readonly string engine;
    private readonly string? existing;
    private readonly Version? installedVersion;
    private readonly bool machineInstall;
    private bool Upgrading => existing is not null && installedVersion is not null && installedVersion < SetupVersion;
    private bool Blocked => existing is not null && !Upgrading;
    private bool english;
    private bool requestingAdmin;
    private Stage stage;
    private Failure failure;
    private string? destination, log;

    internal InstallerWindow(string engine, bool english, string defaultParent, string? existing, Version? installedVersion, bool machineInstall)
    {
        this.engine = engine;
        this.english = english;
        this.existing = existing;
        this.installedVersion = installedVersion is { Build: >= 0 } ? installedVersion : null;
        this.machineInstall = machineInstall;
        InitializeComponent();
        MaxWidth = Math.Max(1, SystemParameters.WorkArea.Width - 24);
        MaxHeight = Math.Max(1, SystemParameters.WorkArea.Height - 24);
        MinWidth = Math.Min(MinWidth, MaxWidth);
        MinHeight = Math.Min(MinHeight, MaxHeight);
        ParentBox.Text = defaultParent;
        Closing += (_, args) => args.Cancel = stage == Stage.Installing;
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            if (stage != Stage.Installing) Close();
        };
        Render();
    }

    private string L(string zh, string en) => english ? en : zh;
    private static Visibility Show(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void Render()
    {
        Title = Upgrading ? L("更新 CampusLink", "Update CampusLink") : L("安装 CampusLink", "Install CampusLink");
        LanguageButton.Content = L("English", "中文");
        CloseButton.ToolTip = L("关闭", "Close");
        SidebarLabel.Text = Upgrading ? L("更新向导", "UPDATE") : L("安装向导", "SETUP");
        BuildLabel.Text = $"Windows x64  ·  {SetupVersion.ToString(3)}";
        LocationStep.Text = L("01    安装位置", "01    Destination");
        CopyStep.Text = Upgrading ? L("02    更新文件", "02    Update") : L("02    安装文件", "02    Installation");
        ReadyStep.Text = L("03    开始使用", "03    Get started");
        MarkStep(LocationStep, Stage.Location);
        MarkStep(CopyStep, Stage.Installing);
        MarkStep(ReadyStep, Stage.Ready);
        void MarkStep(System.Windows.Controls.TextBlock step, Stage index)
        {
            step.FontWeight = stage == index ? FontWeights.SemiBold : FontWeights.Normal;
            step.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, stage == index ? "Text" : "Muted");
        }

        Heading.Text = stage switch
        {
            Stage.Installing when requestingAdmin => L("等待管理员授权", "Waiting for administrator approval"),
            Stage.Installing => Upgrading ? L("正在更新 CampusLink", "Updating CampusLink") : L("正在安装 CampusLink", "Installing CampusLink"),
            Stage.Ready => Upgrading ? L("更新完成", "Update complete") : L("安装完成", "Ready to go"),
            _ when Upgrading => L("更新 CampusLink", "Update CampusLink"),
            _ when existing is not null => L("已安装 CampusLink", "CampusLink is already installed"),
            _ => L("选择安装位置", "Choose where to install")
        };
        Description.Text = stage switch
        {
            Stage.Installing when requestingAdmin && Upgrading => L("此安装供所有用户使用。请授权更新原安装。", "This installation is for all users. Approve the Windows prompt to update it."),
            Stage.Installing when requestingAdmin => L("当前位置需要管理员权限。授权后将为这台电脑安装 CampusLink。", "This location needs administrator access. Approve the Windows prompt to install CampusLink for this PC."),
            Stage.Installing when Upgrading => L("正在替换程序文件，请稍候。", "Replacing program files."),
            Stage.Installing => L("正在写入程序文件和快捷方式，请稍候。", "Copying program files and creating shortcuts."),
            Stage.Ready => L("启动 CampusLink，即可配对设备，发送文件和剪贴板。", "Launch CampusLink to pair a device and share files or clipboard text."),
            _ when Upgrading => L($"将从 {installedVersion!.ToString(3)} 更新至 {SetupVersion.ToString(3)}，保留原位置和设置。",
                $"Update from {installedVersion!.ToString(3)} to {SetupVersion.ToString(3)}, keeping your current location and settings."),
            _ when installedVersion is not null => L($"当前版本为 {installedVersion.ToString(3)}，此安装包不会覆盖同版或新版。",
                $"Version {installedVersion.ToString(3)} is installed. This package will not replace the same or a newer version."),
            _ when Blocked => L("无法读取已有安装的版本。请检查原目录中的 CampusLink.exe。", "Setup could not read the installed version. Check CampusLink.exe in the existing folder."),
            _ => L("选择上级目录。安装程序会自动创建 CampusLink 子文件夹。", "Choose a parent folder. Setup adds a CampusLink subfolder automatically.")
        };
        PathCard.Visibility = Show(stage == Stage.Location);
        DesktopShortcut.Visibility = Show(stage == Stage.Location && existing is null);
        DesktopShortcut.Content = L("创建桌面快捷方式", "Create a desktop shortcut");
        StartAtLogin.Visibility = DesktopShortcut.Visibility;
        StartAtLogin.Content = L("登录 Windows 时在托盘启动", "Start in the tray when I sign in to Windows");
        ProgressCard.Visibility = Show(stage == Stage.Installing);
        ReadyCard.Visibility = Show(stage == Stage.Ready);
        InstallProgress.IsIndeterminate = stage == Stage.Installing;
        ParentLabel.Text = L("上级目录", "Parent folder");
        ParentLabel.Visibility = ParentPicker.Visibility = Show(existing is null);
        AutomationProperties.SetName(ParentBox, ParentLabel.Text);
        BrowseButton.Content = L("浏览…", "Browse…");
        DestinationLabel.Text = existing is null ? L("最终安装位置", "Final installation path") : L("已有安装位置", "Existing installation");
        DestinationLabel.Margin = new Thickness(0, existing is null ? 15 : 0, 0, 3);
        InstallingPath.Text = InstalledLocation.Text = destination;
        LaunchApp.Content = L("启动 CampusLink", "Launch CampusLink");
        LogButton.Content = L("查看安装日志", "View setup log");
        CancelButton.Content = L("取消", "Cancel");
        CancelButton.Visibility = Show(stage != Stage.Ready && !Blocked);
        CloseButton.IsEnabled = CancelButton.IsEnabled = stage != Stage.Installing;
        ContinueButton.Content = stage switch
        {
            Stage.Ready => L("完成", "Finish"),
            Stage.Installing => Upgrading ? L("正在更新…", "Updating…") : L("正在安装…", "Installing…"),
            _ when Blocked => L("关闭", "Close"),
            _ when Upgrading => L("更新", "Update"),
            _ => L("安装", "Install")
        };
        FooterNote.Text = L("设置和接收的文件单独保存，不会被覆盖。", "Settings and received files are kept separately.");

        if (stage == Stage.Location)
        {
            destination = existing ?? Resolve(ParentBox.Text);
            DestinationText.Text = destination ?? "—";
        }
        var missingDrive = existing is null && destination is not null && !Directory.Exists(Path.GetPathRoot(destination));
        ContinueButton.IsEnabled = stage == Stage.Ready || stage == Stage.Location && (existing is not null || destination is not null && !missingDrive);
        var message = failure != Failure.None ? FailureText() : stage != Stage.Location ? null : destination is null
            ? L("请输入完整的本地磁盘路径。", "Enter an absolute path on a local drive.")
            : missingDrive ? L("此盘符不可用，请选择其他目录。", "This drive is unavailable. Choose a different folder.") : null;
        Feedback.Text = message ?? "";
        Feedback.Visibility = Show(message is not null);
        LogButton.Visibility = Show(message is not null && File.Exists(log));
    }

    private static string? Resolve(string input)
    {
        var path = input.Trim();
        if (!Regex.IsMatch(path, @"^[a-zA-Z]:\\") || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        try
        {
            var full = Path.GetFullPath(path);
            if (full.Length > 3) full = full.TrimEnd('\\');
            if (full.Substring(3).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith(" ", StringComparison.Ordinal) || part.EndsWith(".", StringComparison.Ordinal)))
                return null;
            return Path.GetFileName(full).Equals("CampusLink", StringComparison.OrdinalIgnoreCase)
                ? full : Path.Combine(full, "CampusLink");
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private void ParentChanged(object sender, System.Windows.Controls.TextChangedEventArgs args)
    {
        if (!IsInitialized) return;
        failure = Failure.None;
        log = null;
        Render();
    }

    private void Browse(object sender, RoutedEventArgs args)
    {
        try
        {
            var selected = FolderPicker.Pick(new WindowInteropHelper(this).Handle,
                L("选择程序安装的上级目录", "Choose the parent installation folder"), ParentBox.Text);
            if (selected is not null) ParentBox.Text = selected;
        }
        catch (COMException) { failure = Failure.Browse; Render(); }
    }

    private async void ContinueClick(object sender, RoutedEventArgs args)
    {
        if (!ContinueButton.IsEnabled || destination is not { } path) return;
        if (Blocked) { Close(); return; }
        if (stage == Stage.Ready)
        {
            if (LaunchApp.IsChecked != true) { Close(); return; }
            try
            {
                using var process = Process.Start(new ProcessStartInfo(Path.Combine(path, "CampusLink.exe")) { UseShellExecute = false, WorkingDirectory = path })
                    ?? throw new InvalidOperationException();
                Close();
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            { failure = Failure.Launch; Render(); }
            return;
        }

        var createDesktopShortcut = !Upgrading && DesktopShortcut.IsChecked == true;
        var startAtLogin = !Upgrading && StartAtLogin.IsChecked == true;
        failure = Failure.None;
        log = null;
        stage = Stage.Installing;
        Render();
        try
        {
            if (!machineInstall) failure = await RunBackendAsync(path, createDesktopShortcut, elevated: false);
            if (machineInstall || (failure == Failure.Permissions && !Upgrading))
            {
                requestingAdmin = true;
                failure = Failure.None;
                Render();
                // Let the location/permission explanation paint before UAC takes focus.
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                failure = await RunBackendAsync(path, createDesktopShortcut, elevated: true);
            }
            if (failure == Failure.None)
            {
                stage = Stage.Ready;
                if (startAtLogin)
                {
                    // This frontend is still running under the original user's
                    // account even if the worker used different UAC credentials.
                    try
                    {
                        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                        if (key.GetValue("CampusLink") is null)
                            key.SetValue("CampusLink", Quote(Path.Combine(path, "CampusLink.exe")) + " --tray", RegistryValueKind.String);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { failure = Failure.AutoStart; }
                }
            }
        }
        catch (Win32Exception error) when (requestingAdmin && error.NativeErrorCode == 1223)
        { failure = Failure.UacCancelled; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        { failure = Failure.Install; }
        finally
        {
            requestingAdmin = false;
            if (stage == Stage.Installing) stage = Stage.Location;
            Render();
        }
    }

    private async Task<Failure> RunBackendAsync(string path, bool desktop, bool elevated)
    {
        var options = new List<string> { "/VERYSILENT", "/NORESTART", "/CLINTERACTIVE=yes", english ? "/LANG=en" : "/LANG=zh",
            Quote($"/DIR={path}"), desktop ? "/TASKS=desktopicon" : "/MERGETASKS=!desktopicon" };
        if (Upgrading) options.Add("/CLUPGRADE=yes");
        var start = new ProcessStartInfo(engine) { UseShellExecute = elevated, CreateNoWindow = !elevated };
        DirectoryInfo? job = null;
        string? logPath = null;
        if (elevated)
        {
            start.Verb = "runas";
            options.Add("/ALLUSERS");
            options.Add("/LOG"); // Never supply a writable log path to the administrator process.
        }
        else
        {
            job = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "CampusLinkSetup-" + Guid.NewGuid().ToString("N")));
            logPath = log = Path.Combine(job.FullName, "setup.log");
            options.Add("/SUPPRESSMSGBOXES");
            options.Add(Quote($"/LOG={logPath}"));
        }
        start.Arguments = string.Join(" ", options);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        if (elevated)
        {
            requestingAdmin = false;
            Render();
        }
        await Task.Run(() => process.WaitForExit());
        if (process.ExitCode == 0 && File.Exists(Path.Combine(path, "CampusLink.exe")))
        {
            if (job is not null) DiscardLog(job);
            return Failure.None;
        }
        if (logPath is null || !File.Exists(logPath)) return Failure.Install;
        const string prefix = "CampusLink setup preflight: ";
        var line = File.ReadLines(logPath).LastOrDefault(entry => entry.IndexOf(prefix, StringComparison.Ordinal) >= 0);
        if (line is null) return Failure.Install;
        var code = line.Substring(line.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length);
        if (!Enum.TryParse<Failure>(code, out var result) || result == Failure.None) return Failure.Install;
        if (result == Failure.Permissions && job is not null) DiscardLog(job);
        return result;
    }

    private void DiscardLog(DirectoryInfo job)
    {
        try { File.Delete(log!); job.Delete(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        log = null;
    }

    // These values are validated Windows file paths with no quotes or terminal separators.
    private static string Quote(string argument) => "\"" + argument + "\"";

    private string FailureText() => failure switch
    {
        Failure.Occupied => L("目标目录非空或包含链接。请选择新目录或空目录。", "The destination is not empty or contains a link. Choose a new or empty folder."),
        Failure.Permissions when Upgrading => L("无法写入原安装目录。请检查该目录的权限后重试。", "Setup cannot write to the original installation folder. Check its permissions and try again."),
        Failure.Permissions => L("管理员安装未完成。请检查所选位置，或换一个可写的目录。", "Administrator installation did not complete. Check the location or choose a writable folder."),
        Failure.Unwritable => L("无法写入所选目录。请确认磁盘可写并检查安装路径。", "The selected location cannot be written to. Check the drive and installation path."),
        Failure.UacCancelled when Upgrading => L("已取消管理员授权，仍保留原版本。可重新尝试更新。", "Administrator approval was cancelled. The original version is unchanged. You can retry."),
        Failure.UacCancelled => L("已取消管理员授权，程序文件没有写入。可重试，或选择个人可写的目录。", "Administrator approval was cancelled. No program files were written. Try again or choose a folder you can write to."),
        Failure.Browse => L("未能打开文件夹选择器。可直接输入上级目录。", "Could not open the folder picker. Enter the parent folder directly."),
        Failure.AlreadyInstalled or Failure.InstallChanged or Failure.ScopeMismatch => L("已有安装的状态已变化。请关闭安装程序，再打开一次。", "The existing installation has changed. Close and reopen Setup."),
        Failure.VersionBlocked => L("当前版本不低于此安装包，或无法读取。请使用更新的安装包。", "The installed version is not older than this package, or could not be read. Use a newer package."),
        Failure.UnsafeUpgrade => L("程序文件包含链接，或安装清单不可读。更新已停止。", "Setup stopped because a managed path is linked elsewhere or its inventory could not be read."),
        Failure.PendingUpdate => L("另一次更新尚未完成。请先打开 CampusLink 让它完成，再重试。", "Open CampusLink and let the other update finish, then try again."),
        Failure.Running => L("请从系统托盘退出正在运行的 CampusLink，然后重试。", "Quit CampusLink from the system tray, then try again."),
        Failure.Launch => L("安装已完成。若无法自动启动，请从开始菜单打开 CampusLink。", "CampusLink is installed. Open it from Start if it does not launch automatically."),
        Failure.AutoStart => L("已安装。Windows 未允许设置登录启动，可稍后在 CampusLink 设置中开启。", "Installed. Windows did not allow startup registration. You can enable it later in CampusLink Settings."),
        _ => L("安装未完成。请检查目录权限和剩余磁盘空间，或查看安装日志。", "Setup did not finish. Check write access and free space, or view the setup log.")
    };

    private void OpenLog(object sender, RoutedEventArgs args)
    {
        if (!File.Exists(log)) return;
        try { Process.Start(new ProcessStartInfo(log!) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { Feedback.Text += "\n" + log; }
    }

    private void SwitchLanguage(object sender, RoutedEventArgs args) { english = !english; Render(); }
    private void CancelClick(object sender, RoutedEventArgs args) => Close();
    private void DragHeader(object sender, MouseButtonEventArgs args) { if (!args.Handled && args.LeftButton == MouseButtonState.Pressed) DragMove(); }
}
