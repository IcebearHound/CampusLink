using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed class NetworkCheckPanel : StackPanel
{
    private readonly NetworkDiagnostics diagnostics;
    private readonly Func<bool> sessionBusy;
    private readonly TextBlock v6Mark, v6Detail, cloudMark, cloudDetail, feedback, adapterDetail;
    private readonly Button check, renew, proxy;
    private readonly ComboBox adapter;
    private readonly WrapPanel repair;
    private readonly Expander details;
    private readonly ProgressBar progress;
    private CancellationTokenSource? scan;
    private bool repairing;
    internal NetworkCheckResult? Result { get; private set; }

    internal NetworkCheckPanel(NetworkDiagnostics diagnostics, Func<bool> sessionBusy, bool primaryCheck = false)
    {
        this.diagnostics = diagnostics;
        this.sessionBusy = sessionBusy;
        (v6Mark, v6Detail) = Row("公网 IPv6 直连", "检测本机能否不经代理访问公网 IPv6。", "link");
        (cloudMark, cloudDetail) = Row("Cloudflare 配对服务", "检测在线配对服务。不可用时仍可使用离线链接。", "qr");
        progress = new() { Visibility = Visibility.Collapsed, Margin = new(0, 0, 0, 6) };
        AutomationProperties.SetName(progress, "正在检测网络");
        Children.Add(progress);

        var controls = new WrapPanel { Margin = new(0, 4, 0, 0) };
        Children.Add(controls);
        check = Button(controls, "开始检测", "radar", async () => await RunAsync(), primary: primaryCheck);
        Button(controls, "Windows 网络设置", "external", () => OpenSettings(false));
        proxy = Button(controls, "代理设置", "settings", () => OpenSettings(true));
        proxy.Visibility = Visibility.Collapsed;

        repair = new() { Margin = new(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        Children.Add(repair);
        adapter = new() { DisplayMemberPath = nameof(Ipv6Adapter.Name), MinWidth = 142, MaxWidth = 220, Margin = new(0, 0, 7, 4) };
        adapter.SelectionChanged += (_, _) => renew!.IsEnabled = !repairing && scan is null && adapter.SelectedItem is Ipv6Adapter;
        AutomationProperties.SetName(adapter, "选择需要续租的网卡");
        repair.Children.Add(adapter);
        renew = Button(repair, "修复 DHCPv6", "refresh", Renew);
        renew.ToolTip = "先续租；仍无可用公网地址时，释放所选网卡的旧租约并重新申请。";
        feedback = Copy("", 12, "Accent");
        feedback.Margin = new(0, 4, 0, 4);
        feedback.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        Children.Add(feedback);
        adapterDetail = Copy("", 12, "Soft");
        adapterDetail.Margin = new(0, 5, 0, 0);
        var detailsHeader = new DockPanel();
        detailsHeader.Children.Add(new Glyph { Kind = "monitor", Width = 15, Height = 15, Margin = new(0, 0, 6, 0) });
        detailsHeader.Children.Add(Copy("网卡与检测详情", 13, "Ink"));
        details = new Expander { Header = detailsHeader, Content = adapterDetail, Margin = new(0, 5, 0, 0),
            Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(details, "网卡与检测详情");
        details.SetResourceReference(Control.ForegroundProperty, "Ink");
        Children.Add(details);
        Unloaded += (_, _) => scan?.Cancel();
    }

    private (TextBlock mark, TextBlock detail) Row(string title, string description, string icon)
    {
        var box = new Border { Margin = new(0, 0, 0, 8), Padding = new(11, 9, 11, 9), CornerRadius = new(10), BorderThickness = new(1) };
        box.SetResourceReference(Border.BorderBrushProperty, "Line");
        box.SetResourceReference(BackgroundProperty, "Inset");
        var dock = new DockPanel();
        var symbol = new Glyph { Kind = icon, Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 2, 8, 0) };
        symbol.SetResourceReference(Control.ForegroundProperty, "Accent");
        dock.Children.Add(symbol);
        var body = new StackPanel();
        dock.Children.Add(body);
        var heading = new DockPanel();
        var mark = Copy("待检测", 12, "Soft");
        mark.FontWeight = FontWeights.SemiBold;
        DockPanel.SetDock(mark, Dock.Right);
        mark.Margin = new(7, 1, 0, 0);
        heading.Children.Add(mark);
        heading.Children.Add(Copy(title, 14, "Ink", true));
        body.Children.Add(heading);
        var detail = Copy(description, 13, "Soft");
        detail.Margin = new(0, 3, 0, 0);
        AutomationProperties.SetLiveSetting(detail, AutomationLiveSetting.Polite);
        body.Children.Add(detail);
        box.Child = dock;
        Children.Add(box);
        return (mark, detail);
    }

    // Show the title-bar probes until the user asks for an adapter-level diagnosis.
    // Opening the settings page never starts another network request.
    internal void Preview(ReachabilityProbe ipv6, ReachabilityProbe cloud)
    {
        if (scan is not null || repairing || Result is not null) return;
        static void Status(TextBlock mark, ReachabilityProbe probe)
        {
            if (probe.Available==true) Mark(mark,"可用","Success");
            else if (probe.Checking) Mark(mark,probe.Available==false ? "重连中" : "检测中","Soft");
            else if (probe.Available==false) Mark(mark,"不可用","Warn");
            else Mark(mark,"待检测","Soft");
        }
        Status(v6Mark,ipv6);
        Status(cloudMark,cloud);
        v6Detail.Text = ipv6.Available==false ? "当前未能直连公网 IPv6。开始检测可检查网卡和地址状态。" :
            "不经过代理。开始检测可查看网卡和地址状态。";
        cloudDetail.Text = cloud.Available==true ? "可通过二维码、配对码或链接邀请其他设备。" :
            "无法使用在线邀请时，仍可交换离线邀请与应答。";
        proxy.Visibility=cloud.Available==false ? Visibility.Visible : Visibility.Collapsed;
    }

    internal async Task RunAsync(string? afterRepair = null)
    {
        if (scan is not null || repairing) return;
        using var current = scan = new();
        Result = null;
        repair.Visibility = details.Visibility = proxy.Visibility = Visibility.Collapsed;
        adapter.ItemsSource = null;
        Busy(true);
        Mark(v6Mark, "检测中", "Accent");
        Mark(cloudMark, "检测中", "Accent");
        v6Detail.Text = "正在测试公网 IPv6，并读取 Windows 网卡状态…";
        cloudDetail.Text = "正在访问 CampusLink 的在线配对服务…";
        ShowFeedback(afterRepair ?? "");
        try
        {
            Result = await diagnostics.CheckAsync(current.Token);
            Render(Result);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            Mark(v6Mark, "待检测", "Soft");
            Mark(cloudMark, "待检测", "Soft");
            v6Detail.Text = "上次检测已停止，请重新检测。";
            cloudDetail.Text = "尚未完成服务检测。";
        }
        finally
        {
            scan = null;
            Busy(false);
        }
    }

    private void Render(NetworkCheckResult result)
    {
        var time=DateTime.Now.ToString("HH:mm")+" · ";
        Mark(v6Mark, time + (result.Ipv6Reachable ? "已通过" : "不可达"), result.Ipv6Reachable ? "Success" : "Warn");
        Mark(cloudMark, time + (result.CloudReachable ? "可达" : "不可达"), result.CloudReachable ? "Success" : "Warn");
        v6Detail.Text = result.Issue switch
        {
            Ipv6Issue.None => "已直连公网 IPv6。两台设备能否互连，以实际配对为准。",
            Ipv6Issue.StackUnavailable => "Windows IPv6 协议栈不可用。请检查网卡属性中的 TCP/IPv6，或联系网络管理员。",
            Ipv6Issue.Disconnected => "没有已连接的网卡。请连接 Wi-Fi 或以太网，再检测。",
            Ipv6Issue.Disabled => "已连接的网卡未启用 IPv6。请在 Windows 网络设置中打开网卡属性，启用 TCP/IPv6。",
            Ipv6Issue.Duplicate => "Windows 检测到 IPv6 地址冲突。请重连网络；若仍冲突，请联系网络管理员。",
            Ipv6Issue.Tentative => "Windows 仍在验证 IPv6 地址。等几秒后重新检测。",
            Ipv6Issue.DhcpExpired => "DHCPv6 地址已失效，或上次记录的有效期已过、当前未获新地址。请选择当前网卡续租。",
            Ipv6Issue.DhcpDeprecated => "DHCPv6 地址首选期已过，尚无可用的新地址。请选择当前网卡续租。",
            Ipv6Issue.AddressExpired => "IPv6 地址已过期或不再首选。若由路由器自动配置（SLAAC），请重连 Wi-Fi 或网线。",
            Ipv6Issue.NoGlobalAddress => "没有可用的公网 IPv6 地址。请重连网络；仅在网络使用 DHCPv6 时尝试续租。",
            Ipv6Issue.NoGateway => "已有公网地址，但未看到 IPv6 网关。请重连网络并检查路由器的 IPv6 路由通告。",
            Ipv6Issue.InspectionFailed => "Windows 未能读取网卡信息，公网 IPv6 探测也未通过。请重查或打开网络设置。",
            _ => "已有 IPv6 地址，但公网探测点都未连通。请确认路由器或校园网已开通 IPv6，或换网复查。"
        };
        cloudDetail.Text = result.CloudReachable ? "配对服务响应正常，可扫码或使用配对码。" :
            "在线配对可能不可用。配置代理后重查，或直接交换离线邀请与应答链接。";
        proxy.Visibility = result.CloudReachable ? Visibility.Collapsed : Visibility.Visible;
        var candidates = result.Adapters.Where(x => x.CanRenew && !x.Addresses.Any(a => a.Global && a.Preferred)).ToArray();
        adapter.ItemsSource = candidates;
        // One known DHCPv6 adapter is a sensible default; otherwise let the user identify the active network.
        var dhcp = candidates.Where(x => x.Addresses.Any(a => a.Global && a.Dhcp)).ToArray();
        adapter.SelectedItem = dhcp.Length == 1 ? dhcp[0] : candidates.Length == 1 ? candidates[0] : null;
        repair.Visibility = candidates.Length != 0 && (!result.Ipv6Reachable || dhcp.Any(x =>
            x.Addresses.Any(a => a.Global && a.Dhcp && (a.Expired || a.Deprecated)) &&
            !x.Addresses.Any(a => a.Global && a.Dhcp && a.Preferred))) ? Visibility.Visible : Visibility.Collapsed;
        var lines = result.Adapters.Select(x =>
        {
            var global = x.Addresses.Where(a => a.Global).ToArray();
            var leases = global.Where(a => a.Dhcp).ToArray();
            string address = !x.Enabled ? "IPv6 未启用" : global.Length == 0 ? "无公网地址" :
                $"公网地址 {global.Length} 个 · 首选 {global.Count(a => a.Preferred)} 个" +
                (leases.Length == 0 ? "" : $" · DHCPv6 {leases.Length} 个（失效 {leases.Count(a => a.Expired)}，首选期已过 {leases.Count(a => !a.Expired && a.Deprecated)}）");
            return $"{x.Name}：{address}";
        });
        adapterDetail.Text = string.Join("\n", lines.Append("直连探测：清华镜像 / 中科大镜像 / Quad9，IPv6 TCP 443，不使用代理。"));
        details.Visibility = Visibility.Visible;
    }

    private async void Renew()
    {
        if (repairing || scan is not null || adapter.SelectedItem is not Ipv6Adapter chosen) return;
        if (sessionBusy())
        {
            ShowFeedback("请先结束配对或断开设备，再续租，以免连接中断。");
            return;
        }
        if (!PopupWindow.Confirm(Window.GetWindow(this), "修复 DHCPv6",
            $"修复「{chosen.Name}」的 DHCPv6？\n\n先尝试续租；若仍无可用公网 IPv6，会释放此网卡的旧租约并重新申请，最多申请三次。Windows 将请求授权，连接可能短暂中断。",
            "修复 DHCPv6", "refresh")) return;
        repairing = true;
        Result = null;
        Busy(true);
        ShowFeedback("正在修复所选网卡并等待新的 IPv6 地址…");
        var message = await diagnostics.RenewAsync(chosen);
        repairing = false;
        Busy(false);
        if (IsLoaded) await RunAsync(message + " 已重新发起检测。");
    }

    private void Busy(bool on)
    {
        check.IsEnabled = !on;
        check.Content = scan is not null ? "正在检测…" : "重新检测";
        adapter.IsEnabled = !on;
        renew.IsEnabled = !on && adapter.SelectedItem is Ipv6Adapter;
        progress.IsIndeterminate = on;
        progress.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenSettings(bool forProxy)
    {
        if (!NetworkDiagnostics.OpenSettings(forProxy))
            ShowFeedback(forProxy ? "请手动打开 Windows 设置 → 网络和 Internet → 代理。" :
                "请手动打开 Windows 设置 → 网络和 Internet。");
    }

    private void ShowFeedback(string text)
    {
        feedback.Text = text;
        feedback.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static TextBlock Copy(string text, double size, string brush, bool bold = false)
    {
        var label = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return label;
    }

    private static void Mark(TextBlock label, string text, string brush)
    {
        label.Text = text;
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    internal static Button Button(Panel panel, string text, string icon, Action click, bool primary = false)
    {
        var button = new Button { Content = text, Margin = new(0, 0, 7, 4) };
        Glyph.SetIcon(button, icon);
        if (primary) button.SetResourceReference(StyleProperty, "Primary");
        button.Click += (_, _) => click();
        panel.Children.Add(button);
        return button;
    }
}
