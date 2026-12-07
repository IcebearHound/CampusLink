using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace CampusLink.App;

/// <summary>Hosts the same WebRTC workspace used by phones. The bridge carries only invitations and UI state.</summary>
internal sealed class WebTransferWindow : Window
{
    private readonly WebView2 web = new() { Visibility = Visibility.Hidden };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(17, 9, 17, 9) };
    private readonly Button browser = new() { Content = "在浏览器中打开", Visibility = Visibility.Collapsed };
    private readonly string dataDirectory;
    private Uri? pending;
    private bool ready, closed;
    private bool failed;
    public bool SessionBusy { get; private set; }

    public WebTransferWindow(string profileDirectory, ImageSource icon)
    {
        dataDirectory = Path.Combine(profileDirectory, "WebView2");
        Title = "CampusLink · 跨平台传输";
        Icon = icon;
        Width = 990; Height = 800; MinWidth = 450; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "Bg");
        SetResourceReference(ForegroundProperty, "Ink");
        var panel = new DockPanel();
        var toolbar = new DockPanel { Margin = new(14, 10, 14, 9) };
        DockPanel.SetDock(toolbar, Dock.Top);
        var tools = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(tools, Dock.Right);
        var paste = new Button { Content = "粘贴网页邀请", Margin = new(0, 0, 7, 0) };
        paste.Click += (_, _) => Paste();
        browser.Click += (_, _) => OpenBrowser();
        tools.Children.Add(paste);
        tools.Children.Add(browser);
        toolbar.Children.Add(tools);
        toolbar.Children.Add(new TextBlock { Text = "跨平台传输", FontSize = 18, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(toolbar);
        DockPanel.SetDock(status, Dock.Top);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        panel.Children.Add(status);
        panel.Children.Add(web);
        Content = panel;
        Loaded += async (_, _) => await LoadWorkspaceAsync();
        SetStatus("正在打开跨平台传输…");
    }

    public void Import(Uri link)
    {
        pending = link;
        DeliverInvitation();
    }

    private void Paste()
    {
        try { Import(WebInvitationLink.Parse(Clipboard.GetText())); }
        catch (FormatException ex) { SetStatus(ex.Message); }
        catch (ExternalException) { SetStatus("剪贴板正被占用，请重试。"); }
    }

    private async Task LoadWorkspaceAsync()
    {
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: dataDirectory);
            if (closed) return;
            await web.EnsureCoreWebView2Async(environment);
            if (closed) return;
            var core = web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NavigationStarting += (_, e) =>
            {
                if (!Trusted(e.Uri))
                {
                    e.Cancel = true;
                    return;
                }
                if (e.IsUserInitiated && ready && SessionBusy)
                    e.Cancel = true;
            };
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    Fail("无法加载跨平台工作台。请检查网络，或改在浏览器中打开。");
                else if (e.IsSuccess) web.Visibility = Visibility.Visible;
            };
            core.SourceChanged += (_, e) =>
            {
                if (e.IsNewDocument) { ready = false; SessionBusy = false; }
            };
            core.ProcessFailed += (_, _) => Fail("内置工作台已停止。可关闭此窗口重试，或改在浏览器中打开。");
            core.WebMessageReceived += (_, e) =>
            {
                if (!Trusted(e.Source)) return;
                string message;
                try { message = e.TryGetWebMessageAsString(); }
                catch (ArgumentException) { return; }
                switch (message)
                {
                    case "campuslink:ready":
                        ready = true;
                        failed = false;
                        browser.Visibility = Visibility.Collapsed;
                        SetStatus(null);
                        DeliverInvitation();
                        break;
                    case "campuslink:active" when ready: SessionBusy = true; break;
                    case "campuslink:idle" when ready: SessionBusy = false; break;
                }
            };
            core.Navigate(WebInvitationLink.Workspace);
            await Task.Delay(TimeSpan.FromSeconds(20));
            if (!closed && !ready && !failed)
                Fail("内置工作台未能就绪。请检查网络，或改在浏览器中打开。");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            if (!closed) Fail("此电脑未安装 Microsoft Edge WebView2 Runtime。可先在浏览器中使用跨平台传输。");
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!closed) Fail("无法启动内置工作台。可关闭此窗口重试，或改在浏览器中打开。");
        }
    }

    private static bool Trusted(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var parsed) &&
        WebInvitationLink.IsWorkspace(parsed);

    private void DeliverInvitation()
    {
        if (!ready || pending is null || web.CoreWebView2 is not { } core || !Trusted(core.Source))
            return;
        try
        {
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "campuslink:invite", url = pending.AbsoluteUri }));
            pending = null;
            SetStatus(null);
            web.Focus();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Fail("无法把邀请交给内置工作台。可改在浏览器中打开。");
        }
    }

    private void OpenBrowser()
    {
        try { Process.Start(new ProcessStartInfo(pending?.AbsoluteUri ?? WebInvitationLink.Workspace) { UseShellExecute = true }); }
        catch (Win32Exception) { SetStatus("无法打开默认浏览器。请手动访问 icebearhound.github.io/CampusLink。"); }
    }

    private void Fail(string message)
    {
        ready = false;
        failed = true;
        SessionBusy = false;
        SetStatus(message);
        browser.Visibility = Visibility.Visible;
    }

    private void SetStatus(string? message)
    {
        status.Text = message ?? "";
        status.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (SessionBusy && Application.Current is App { Quitting: false } &&
            MessageBox.Show(this, "关闭工作台会断开跨平台连接，并清除当前会话的续传入口。仍要关闭吗？",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        web.Dispose();
        base.OnClosed(e);
    }
}
