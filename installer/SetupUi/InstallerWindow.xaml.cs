using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using Microsoft.Win32;

namespace CampusLink.Setup;

internal partial class InstallerWindow : Window
{
    private enum Stage { Location, Installing, Ready }
    private enum Failure { None, Occupied, Permissions, AlreadyInstalled, Running, Install, Launch }
    private static readonly Version SetupVersion = typeof(InstallerWindow).Assembly.GetName().Version!;
    private readonly string engine;
    private readonly string? existing;
    private bool english;
    private Stage stage;
    private Failure failure;
    private string? destination, log;

    internal InstallerWindow(string engine, bool english, string defaultParent, string? existing)
    {
        this.engine = engine;
        this.english = english;
        this.existing = existing;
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
        Title = L("安装 CampusLink", "Install CampusLink");
        LanguageButton.Content = L("English", "中文");
        CloseButton.ToolTip = L("关闭", "Close");
        SidebarLabel.Text = L("安装向导", "SETUP");
        BuildLabel.Text = $"Windows x64  ·  {SetupVersion.ToString(3)}";
        LocationStep.Text = L("01    安装位置", "01    Destination");
        CopyStep.Text = L("02    安装文件", "02    Installation");
        ReadyStep.Text = L("03    开始使用", "03    Get started");
        foreach (var (step, index) in new[] { (LocationStep, Stage.Location), (CopyStep, Stage.Installing), (ReadyStep, Stage.Ready) })
        {
            step.FontWeight = stage == index ? FontWeights.SemiBold : FontWeights.Normal;
            step.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, stage == index ? "Text" : "Muted");
        }

        (Heading.Text, Description.Text) = stage switch
        {
            Stage.Installing => (L("正在安装 CampusLink", "Installing CampusLink"),
                L("正在写入程序文件和开始菜单快捷方式，请稍候。", "Copying program files and creating a Start menu shortcut.")),
            Stage.Ready => (L("安装完成", "Ready to go"),
                L("启动 CampusLink，即可配对设备，发送文件和剪贴板。", "Launch CampusLink to pair a device and share files or clipboard text.")),
            _ when existing is not null => (L("已安装 CampusLink", "CampusLink is already installed"),
                L("请在 CampusLink 内打开「设置 → 软件更新」。若需手动重装，请先卸载。", "Open Settings → Software update in CampusLink. To reinstall manually, uninstall first.")),
            _ => (L("选择安装位置", "Choose where to install"),
                L("选择上级目录。安装程序会自动创建 CampusLink 子文件夹。", "Choose a parent folder. Setup adds a CampusLink subfolder automatically."))
        };
        PathCard.Visibility = Show(stage == Stage.Location);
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
        CancelButton.Visibility = Show(stage != Stage.Ready && existing is null);
        CloseButton.IsEnabled = CancelButton.IsEnabled = stage != Stage.Installing;
        ContinueButton.Content = stage switch
        {
            Stage.Ready => L("完成", "Finish"),
            Stage.Installing => L("正在安装…", "Installing…"),
            _ when existing is not null => L("关闭", "Close"),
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
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (full[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries)
                .Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith(' ') || part.EndsWith('.')))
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
        var picker = new OpenFolderDialog { Title = L("选择程序安装的上级目录", "Choose the parent installation folder") };
        if (Directory.Exists(ParentBox.Text)) picker.InitialDirectory = ParentBox.Text;
        if (picker.ShowDialog(this) == true) ParentBox.Text = picker.FolderName;
    }

    private async void ContinueClick(object sender, RoutedEventArgs args)
    {
        if (!ContinueButton.IsEnabled || destination is not { } path) return;
        if (existing is not null) { Close(); return; }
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

        failure = Failure.None;
        log = null;
        stage = Stage.Installing;
        Render();
        try
        {
            failure = await RunBackendAsync(path);
            if (failure == Failure.None) stage = Stage.Ready;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { failure = Failure.Install; }
        finally { if (stage == Stage.Installing) stage = Stage.Location; Render(); }
    }

    private async Task<Failure> RunBackendAsync(string path)
    {
        var job = Directory.CreateTempSubdirectory("CampusLinkSetup-");
        var logPath = log = Path.Combine(job.FullName, "setup.log");
        var start = new ProcessStartInfo(engine) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLINTERACTIVE=yes",
            english ? "/LANG=en" : "/LANG=zh", $"/DIR={path}", $"/LOG={logPath}" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        await process.WaitForExitAsync();
        if (process.ExitCode == 0 && File.Exists(Path.Combine(path, "CampusLink.exe")))
        {
            try { File.Delete(logPath); job.Delete(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            log = null;
            return Failure.None;
        }
        if (!File.Exists(logPath)) return Failure.Install;
        const string prefix = "CampusLink setup preflight: ";
        var line = (await File.ReadAllLinesAsync(logPath)).LastOrDefault(line => line.Contains(prefix, StringComparison.Ordinal));
        if (line is null) return Failure.Install;
        var code = line[(line.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length)..];
        return Enum.TryParse<Failure>(code, out var result) && result != Failure.None ? result : Failure.Install;
    }

    private string FailureText() => failure switch
    {
        Failure.Occupied => L("目标目录非空或包含链接。请选择新目录或空目录。", "The destination is not empty or contains a link. Choose a new or empty folder."),
        Failure.Permissions => L("当前账户无法写入该位置。请选择可写的目录。", "This location is not writable. Choose a folder you can write to."),
        Failure.AlreadyInstalled => L("已安装 CampusLink。请在应用内更新，手动重装前请先卸载。", "CampusLink is already installed. Update in the app or uninstall before reinstalling."),
        Failure.Running => L("请从系统托盘退出正在运行的 CampusLink，然后重试。", "Quit CampusLink from the system tray, then try again."),
        Failure.Launch => L("安装已完成。若无法自动启动，请从开始菜单打开 CampusLink。", "CampusLink is installed. Open it from Start if it does not launch automatically."),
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
