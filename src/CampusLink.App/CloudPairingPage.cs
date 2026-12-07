using System.Net.Http;
using System.Text.Json;
using System.Windows.Media.Imaging;
using QRCoder;

namespace CampusLink.App;

public partial class MainWindow
{
    private string PairingUrl => state.Options.PairingService ?? PairingService.DefaultUrl;

    private void PairingServiceSettings(Panel parent)
    {
        var card = Card(parent, "云配对服务", "仅在使用配对码或二维码时访问。文件和剪贴板不经过此服务。");
        var address = Input(card, null, "云配对服务地址", 220);
        address.Text = PairingUrl;
        Action(Actions(card), "保存服务地址", () =>
        {
            try
            {
                state.Options.PairingService = string.IsNullOrWhiteSpace(address.Text) ? null : PairingService.ValidateOrigin(address.Text).AbsoluteUri;
                address.Text = PairingUrl;
                state.Save();
                state.Say("已保存云配对服务地址。");
            }
            catch (FormatException e) { state.Say(e.Message); }
        });
    }

    private void OpenCloudPairing(bool mine)
    {
        if (mine ? !state.CanInvite : !state.CanStart) return;
        if (string.IsNullOrWhiteSpace(PairingUrl))
        {
            state.Say("请先在设置填写云配对服务地址；也可以使用离线配对链接。");
            return;
        }
        try
        {
            var service = new PairingService(PairingService.ValidateOrigin(PairingUrl));
            ShowCloudPairing(service, mine);
        }
        catch (FormatException ex) { state.Say(ex.Message); }
    }

    internal async Task<Device> ResolveLegacyCodeAsync(string code, Action<string> status, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(PairingUrl)) throw new IOException("配对码已过期或不存在。");
        var service = new PairingService(PairingService.ValidateOrigin(PairingUrl));
        PairingTicket? ticket = null;
        bool matched = false;
        try
        {
            ticket = await service.JoinAsync(state,code,token);
            status("等待对方允许配对…");
            while (DateTimeOffset.UtcNow < ticket.Ends)
            {
                var reply = await service.StatusAsync(ticket,token);
                if (reply.Phase == "denied") throw new IOException("对方拒绝了配对。");
                if (reply.Phase == "approved" && reply.Peer is { Address: not null } peer &&
                    Invitation.IsPin(peer.Pin) && peer.Port is > 0 and <= 65535)
                {
                    var device = new Device(peer.Name,peer.Pin,Peer.IPv6(peer.Address).ToString(),peer.Port);
                    matched=true;
                    return device;
                }
                await Task.Delay(1500,token);
            }
            throw new IOException("配对码已过期或不存在。");
        }
        finally
        {
            if(ticket is not null && !matched)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await service.CancelAsync(ticket,limit.Token); }
                catch(Exception ex) when(IsCloudError(ex)) { }
            }
        }
    }

    private Window NewPairWindow(string title, double width)
    {
        var box = new Window
        {
            Owner = this, Title = title, Icon = Icon, Width = width, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, FontFamily = FontFamily,
            Content = new StackPanel { Margin = new(24) }
        };
        box.SetResourceReference(BackgroundProperty, "Panel");
        box.SetResourceReference(ForegroundProperty, "Ink");
        ((StackPanel)box.Content).Children.Add(new TextBlock
        { Text = title, FontSize = 23, FontWeight = FontWeights.SemiBold });
        return box;
    }

    private void ShowCloudPairing(PairingService service, bool host)
    {
        var title = host ? "配对码 / 二维码" : "显示加入端二维码";
        var window = NewPairWindow(title, 465);
        var form = (StackPanel)window.Content;
        var headline = Label(form, "正在联系配对服务…");
        var codeLine = new TextBlock { FontFamily = new("Consolas"), FontSize = 31, FontWeight = FontWeights.Bold, Margin = new(0, 6, 0, 1) };
        codeLine.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        form.Children.Add(codeLine);
        var image = new Image { Width = 190, Height = 190, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed,
            Margin = new(0, 8, 0, 4) };
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(image, System.Windows.Media.BitmapScalingMode.NearestNeighbor);
        form.Children.Add(image);
        var options = Actions(form);
        var detail = Label(form, "", 2);
        var approval = Actions(form);
        var exit = Action(Actions(form), "关闭", window.Close);
        exit.IsCancel = true;

        var lifetime = new CancellationTokenSource();
        var ct = lifetime.Token;
        PairingTicket? ticket = null;
        bool keepTicket = false;
        bool deciding = false;
        Device? connect = null;
        window.Closed += (_, _) => lifetime.Cancel();

        async Task DecideAsync(PairingPeer other, bool accept)
        {
            if (deciding || ticket is null) return;
            deciding = true;
            approval.IsEnabled = false;
            try
            {
                if (accept && !state.ExpectCloudPeer(other.Pin, ticket.Ends))
                    throw new IOException("监听已停止或邀请已过期。");
                await service.ApproveAsync(ticket, other.Pin, accept, ct);
                keepTicket = accept;
                if (accept) state.Say("已允许设备。等待对端建立 IPv6 直连。");
                else state.Say("已拒绝此次配对。");
                window.Close();
            }
            catch (Exception ex) when (IsCloudError(ex))
            {
                if (accept) state.ClearCloudGrant();
                if (!ct.IsCancellationRequested) { detail.Text = ErrorText(ex); approval.IsEnabled = true; deciding = false; }
            }
        }

        async Task Work()
        {
            try
            {
                ticket = await service.CreateAsync(state, host, ct);
                if (ct.IsCancellationRequested) return;
                headline.Text = host ? "在另一台电脑输入配对码，或用手机依次扫描两台电脑。" : "在手机配对页扫描这个二维码。";
                if (ticket.Code is { Length: 8 } shortCode)
                {
                    codeLine.Text = shortCode[..4] + "  " + shortCode[4..];
                    Action(options, "复制配对码", () => CopyPrivate(shortCode.Insert(4, "-"), "已复制配对码。"));
                }
                var link = service.Qr(ticket).AbsoluteUri;
                image.Source = RenderQr(link);
                image.Visibility = Visibility.Visible;
                Action(options, "复制扫码链接", () => CopyPrivate(link, "已复制扫码链接。请只发送给可信人员。"));
                while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < ticket.Ends)
                {
                    double remain = Math.Max(1, Math.Ceiling((ticket.Ends - DateTimeOffset.UtcNow).TotalSeconds));
                    detail.Text = $"剩余 {(int)remain} 秒 · 一次性邀请";
                    var status = await service.StatusAsync(ticket, ct);
                    if (status.Phase == "denied") { headline.Text = "本次配对已取消或被拒绝。"; return; }
                    if (host && status.Phase == "requested" && status.Peer is { } candidate && Invitation.IsPin(candidate.Pin))
                    {
                        codeLine.Text = "";
                        image.Visibility = Visibility.Collapsed;
                        options.Visibility = Visibility.Collapsed;
                        headline.Text = $"「{candidate.Name}」请求配对。只允许你正在操作的电脑。";
                        detail.Text = $"设备指纹：{candidate.Pin}";
                        Action(approval, "拒绝", async () => await DecideAsync(candidate, false));
                        Action(approval, "允许配对", async () => await DecideAsync(candidate, true), true);
                        return;
                    }
                    if (!host && status.Phase == "approved" && status.Peer is { Address: not null } peer &&
                        Invitation.IsPin(peer.Pin) && peer.Port is > 0 and <= 65535)
                    {
                        connect = new(peer.Name, peer.Pin, Peer.IPv6(peer.Address).ToString(), peer.Port);
                        keepTicket = true;
                        window.Close();
                        break;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
                if (!ct.IsCancellationRequested) headline.Text = "邀请已过期。关闭后可重新生成。";
            }
            catch (Exception ex) when (IsCloudError(ex))
            { if (!ct.IsCancellationRequested) headline.Text = ErrorText(ex); }
        }

        Task? running = null;
        window.Loaded += (_, _) => running = Work();
        window.ShowDialog();
        if (connect is not null) _ = state.JoinCloudAsync(connect);
        _ = FinishAsync();
        async Task FinishAsync()
        {
            if (running is not null) await running;
            if (ticket is not null && !keepTicket)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await service.CancelAsync(ticket, limit.Token); }
                catch (Exception ex) when (IsCloudError(ex)) { }
            }
            lifetime.Dispose();
        }
    }

    private static bool IsCloudError(Exception ex) => ex is IOException or HttpRequestException or OperationCanceledException
        or JsonException or FormatException or InvalidOperationException or ArgumentException;
    private static string ErrorText(Exception ex) => ex is IOException or FormatException or InvalidOperationException
        ? ex.Message : "无法访问云配对服务；可改用离线邀请链接。";

    private static BitmapImage RenderQr(string text)
    {
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
        using var renderer = new PngByteQRCode(data);
        using var png = new MemoryStream(renderer.GetGraphic(5));
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = png;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
