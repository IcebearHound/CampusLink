using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace CampusLink.App;

public sealed class RelayState : INotifyPropertyChanged
{
    private readonly Profile profile;
    private readonly Dispatcher ui;
    private readonly PairingGate pairing = new();
    private readonly Dictionary<Guid, (Source Source, string Pin)> retries = [];
    private readonly Dictionary<Guid, TransferRow> rows = [];
    private readonly DispatcherTimer addressClock;
    private readonly DispatcherTimer invitationClock;
    private Peer? peer;
    private Transfer? transfer;
    private TcpListener? listener;
    private sealed record CloudGrant(string Pin, DateTimeOffset Expires);
    private CloudGrant? cloudGrant;
    private CancellationTokenSource? operation;
    private int remoteClip;
    private CancellationTokenSource? clipboardBatch;
    private readonly HashSet<Guid> seenClips = [];
    private readonly Queue<Guid> clipOrder = [];
    private bool clipOn, clipPaused, closing;
    private Invitation? outboundInvitation, inboundInvitation;
    private string invitationInput = "";
    private const string InvitationHelp = "支持配对链接和旧版 CL1 口令。";
    private string page = "Workspace";
    private string addressText = "";
    private string clipboardNote = "开启后，仅同步新的复制操作。";
    private string status = "未连接", detail = "连接一台设备，开始直传。";
    private Device? selectedDevice;
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? Notice;
    public event Action<HistoryEntry>? FileReceived;
    public Func<Device, CancellationToken, Task<bool>>? PairPrompt { get; set; }
    public Func<ReceiveOffer, CancellationToken, Task<Conflict?>>? ReceivePrompt { get; set; }
    public ClipboardBridge? Bridge { get; set; }
    public ObservableCollection<TransferRow> Transfers { get; } = [];
    public ObservableCollection<HistoryEntry> Received { get; } = [];
    public ObservableCollection<string> Addresses { get; } = [];
    public ObservableCollection<Device> Devices { get; } = [];
    public Preferences Options => profile.Settings;
    public string Machine => Environment.MachineName;
    public string DataDirectory => profile.Root;
    public string LocalPin => profile.Pin;
    public string LocalAddress => SelectedAddress ?? "未找到可用地址";
    public string Status => status;
    public string Detail => detail;
    public bool Connected => peer is not null;
    public bool IsListening => listener is not null;
    public bool CanStart => operation is null;
    public bool CanStop => !CanStart;
    public bool CanInvite => IsListening && !Connected && operation is { IsCancellationRequested: false };
    public bool CanJoinInvitation => CanStart && inboundInvitation is not null;
    public (string Address, int Port)? ListenEndpoint => CanInvite && listener?.LocalEndpoint is IPEndPoint ep
        ? (ep.Address.ToString(), ep.Port) : null;
    public bool HasTransfers => Transfers.Count > 0;
    public bool HasReceived => Received.Count > 0;
    public bool HasActive => Transfers.Any(x => x.Active);
    public string PeerName => peer?.Device.Name ?? "还未连接设备";
    public string Channel => peer is { } current ? $"IPv6   /   {current.Encryption}" : "IPv6   /   端到端加密";
    public string TransferCount => Transfers.Count == 0 ? "本次会话" : $"{Transfers.Count} 项 · 本次会话";
    public string ReceivedCount => Received.Count == 0 ? "等待文件" : $"{Received.Count} 项可拖出";
    public string ConnectionAction => Connected ? "连接详情" : "连接设备";
    public string ClipboardNote { get => clipboardNote; set { clipboardNote = value; Change(nameof(ClipboardNote)); } }
    public string ClipboardStatus => !clipOn ? "未开启" : clipPaused ? "已暂停" : !Connected ? "等待设备" :
        remoteClip == 0 && ClipDirection != 2 ? "等待对端允许接收" : "同步进行中";
    public string InvitationInput { get => invitationInput; set => ReadInvitation(value, false); }
    public string InvitationPreview { get; private set; } = InvitationHelp;
    public string InvitationAvailability
    {
        get
        {
            var left = pairing.Remaining;
            return left > TimeSpan.Zero
                ? $"剩余 {TimeSpan.FromSeconds(Math.Ceiling(left.TotalSeconds)):mm\\:ss} · 仅发给可信设备"
                : "复制时生成新邀请 · 两分钟内仅可用一次";
        }
    }
    public string RemoteAddress { get => addressText; set => addressText = value; }
    public string RemotePort { get; set; } = "48620";
    public string ListenPort { get; set; }
    public string Diagnostic { get; set; } = "输入对端地址后，可检查指定端口是否能建立 TCP 连接。";
    public string? SelectedAddress { get; set; }
    public Device? SelectedDevice
    {
        get => selectedDevice;
        set
        {
            selectedDevice = value;
            if (value is null) return;
            RemoteAddress = value.Address;
            RemotePort = value.Port.ToString();
            Change(nameof(RemoteAddress), nameof(RemotePort));
        }
    }
    public string Page { get => page; set { page = value; Change(nameof(Page), nameof(PageTitle), nameof(PageDescription)); } }
    public string PageTitle => page switch { "Connect" => "设备", "Clipboard" => "剪贴板", "Settings" => "设置", _ => "工作台" };
    public string PageDescription => page switch
    {
        "Connect" => "共享配对邀请，或从这台设备加入。",
        "Clipboard" => "在已连接的设备之间共享剪贴板。",
        "Settings" => "自定义外观、接收目录和桌面行为。",
        _ => "发送文件，并查看当前会话的传输进度。"
    };
    public string ReceiveDirectory => Options.ReceiveDirectory;
    public bool AutoAccept { get => Options.AutoAccept; set { Options.AutoAccept = value; Save(); } }
    public bool AutoReconnect { get => Options.AutoReconnect; set { Options.AutoReconnect = value; Save(); } }
    public bool TrayOnClose { get => Options.TrayOnClose; set { Options.TrayOnClose = value; Save(); } }
    public bool WidgetPinned { get => Options.WidgetPinned; set { Options.WidgetPinned = value; Save(); Change(nameof(WidgetPinned)); } }
    public bool WidgetOnDrag { get => Options.WidgetOnDrag; set { Options.WidgetOnDrag = value; Save(); Change(nameof(WidgetOnDrag)); } }
    public bool WidgetOnReceive { get => Options.WidgetOnReceive; set { Options.WidgetOnReceive = value; Save(); } }
    public AppearanceMode Appearance
    {
        get => Options.Appearance is { } mode && Enum.IsDefined(mode) ? mode : Options.LightTheme switch
        {
            true => AppearanceMode.Light,
            false => AppearanceMode.Dark,
            null => AppearanceMode.System
        };
        set
        {
            if (value == Appearance) return;
            Options.Appearance = value;
            // Keep the explicit preference readable if the user rolls back to an older version.
            Options.LightTheme = value == AppearanceMode.System ? null : value == AppearanceMode.Light;
            Save();
            Change(nameof(Appearance));
        }
    }
    public bool Startup
    {
        get => profile.Startup;
        set
        {
            try { profile.Startup = value; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("无法修改当前用户的开机启动设置。"); }
            Change(nameof(Startup));
        }
    }
    public bool ClipOn { get => clipOn; set { clipOn = value; clipPaused = false; ClipChanged(); } }
    public bool ClipPaused { get => clipPaused; set { clipPaused = value; ClipChanged(); } }
    public bool ClipText { get => Options.ClipText; set { Options.ClipText = value; Save(); ClipChanged(); } }
    public bool ClipImage { get => Options.ClipImage; set { Options.ClipImage = value; Save(); ClipChanged(); } }
    public bool ClipFiles { get => Options.ClipFiles; set { Options.ClipFiles = value; Save(); ClipChanged(); } }
    public int ClipDirection { get => Options.ClipDirection; set { Options.ClipDirection = value; Save(); ClipChanged(); } }

    public RelayState(Profile profile, Dispatcher ui)
    {
        this.profile = profile;
        this.ui = ui;
        ListenPort = Options.Port.ToString();
        foreach (var entry in profile.History.Where(x => File.Exists(x.Local))) Received.Add(entry);
        foreach (var device in Options.Devices) Devices.Add(device);
        SelectedDevice = Devices.FirstOrDefault(d => d.Pin == Options.LastDevice) ?? Devices.FirstOrDefault();
        RefreshAddresses();
        addressClock = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Background, (_, _) => RefreshAddresses(), ui);
        addressClock.Start();
        invitationClock = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(1) };
        invitationClock.Tick += (_, _) =>
        {
            if (pairing.Remaining == TimeSpan.Zero) invitationClock.Stop();
            Change(nameof(InvitationAvailability));
        };
    }

    private void Change(params string[] properties)
    {
        foreach (var p in properties) PropertyChanged?.Invoke(this, new(p));
    }

    public void Say(string message) => Notice?.Invoke(message);
    public void Save()
    {
        try { profile.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("无法保存本地设置。"); }
    }

    public void SetReceiveDirectory(string dir)
    {
        Options.ReceiveDirectory = dir;
        Save();
        Change(nameof(ReceiveDirectory));
    }

    public void ClearReceived()
    {
        try { profile.ClearHistory(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("无法清除接收记录。"); return; }
        Received.Clear();
        Change(nameof(HasReceived), nameof(ReceivedCount));
    }

    internal void ForgetCacheFiles(IReadOnlySet<string> deleted)
    {
        try { profile.ForgetCacheFiles(deleted); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("缓存已清理，但无法更新磁盘上的接收记录。"); }
        foreach (var entry in Received.Where(x => x.Temporary && deleted.Contains(x.Local)).ToArray()) Received.Remove(entry);
        Change(nameof(HasReceived), nameof(ReceivedCount));
    }

    private void StatusTo(string title, string subtitle)
    {
        status = title;
        detail = subtitle;
        Change(nameof(Status), nameof(Detail), nameof(Connected), nameof(IsListening), nameof(CanStart), nameof(CanStop),
            nameof(CanInvite), nameof(CanJoinInvitation), nameof(PeerName), nameof(Channel), nameof(ConnectionAction), nameof(ClipboardStatus));
    }

    private void RefreshAddresses()
    {
        var list = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(x => x.Address.AddressFamily == AddressFamily.InterNetworkV6 &&
                !x.Address.IsIPv4MappedToIPv6 && x.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)
            .Select(x => x.Address)
            .OrderBy(a => IPAddress.IsLoopback(a) ? 2 : a.IsIPv6LinkLocal ? 1 : 0)
            .Select(x => x.ToString()).Append("::1").Distinct().ToArray();
        if (Addresses.SequenceEqual(list)) return;
        bool changed = Addresses.Count > 0;
        string? old = SelectedAddress ?? Options.ListenAddress;
        Addresses.Clear();
        foreach (var item in list) Addresses.Add(item);
        SelectedAddress = old is not null && list.Contains(old) ? old : list.FirstOrDefault();
        Change(nameof(SelectedAddress), nameof(LocalAddress));
        if (changed && old is not null && !list.Contains(old))
            Say("原 IPv6 地址已变化。请重新监听，并把新地址告知对端。");
    }

    private static int Port(string value) => int.TryParse(value, out int port) && port is > 0 and <= 65535
        ? port : throw new FormatException("请输入 1 到 65535 之间的端口。");

    public void StartListening()
    {
        if (!CanStart) return;
        try
        {
            if (SelectedAddress is null) throw new FormatException("请选择本机 IPv6 地址。");
            var ip = Peer.IPv6(SelectedAddress);
            int port = Port(ListenPort);
            var tcp = new TcpListener(ip, port);
            tcp.Server.DualMode = false;
            tcp.Start(8);
            listener = tcp;
            operation = new();
            Options.Port = port;
            Options.ListenAddress = ip.ToString();
            Save();
            StatusTo("正在监听", $"[{ip}]:{port} · 可生成配对邀请");
            _ = ListenLoopAsync(tcp, operation);
            GenerateInvitation();
        }
        catch (Exception ex) when (ex is FormatException or SocketException or ArgumentException)
        { StatusTo("监听未启动", Explain(ex)); Say(Detail); }
    }

    public void GenerateInvitation()
    {
        if (!CanInvite || listener is not { } tcp) return;
        try
        {
            var ep = (IPEndPoint)tcp.LocalEndpoint;
            var ip = ep.Address;
            if (ip.IsIPv6LinkLocal)
            {
                Say("链路本地地址的接口号只在本机有效。请换用全局 IPv6 地址生成邀请。");
                return;
            }
            outboundInvitation = new Invitation(ip.ToString(), ep.Port, profile.Pin, pairing.Issue());
            invitationClock.Start();
            Change(nameof(InvitationAvailability));
        }
        catch (InvalidOperationException ex) { Say(ex.Message); }
    }

    public string? InvitationForCopy(bool legacy)
    {
        if (!CanInvite) return null;
        if (outboundInvitation is null || pairing.Remaining == TimeSpan.Zero) GenerateInvitation();
        if (outboundInvitation is not { } invitation || pairing.Remaining == TimeSpan.Zero) return null;
        return legacy ? invitation.ToString() : InvitationLink.Create(invitation);
    }

    public void ReadInvitation(string text, bool fromClipboard)
    {
        inboundInvitation = null;
        invitationInput = fromClipboard ? "" : text;
        InvitationPreview = InvitationHelp;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                var invite = InvitationLink.Parse(text);
                if (invite.Pin == profile.Pin) throw new FormatException("这是本机的邀请，请粘贴另一台电脑发来的邀请。");
                inboundInvitation = invite;
                if (fromClipboard)
                    invitationInput = text.TrimStart().StartsWith("CL1|", StringComparison.Ordinal) ? invite.ToString() : InvitationLink.Create(invite);
                InvitationPreview = $"已识别 · [{Peer.IPv6(invite.Address)}]:{invite.Port} · 等待连接";
            }
            catch (FormatException ex) { InvitationPreview = ex.Message; }
        }
        else if (fromClipboard) InvitationPreview = "剪贴板里没有配对链接或口令。";
        Change(nameof(InvitationInput), nameof(InvitationPreview), nameof(CanJoinInvitation));
    }

    public async Task JoinAsync(bool invitation)
    {
        if (!CanStart) return;
        try
        {
            if (invitation)
            {
                if (inboundInvitation is not { } code) throw new FormatException(InvitationPreview);
                InvitationInput = "";
                await ConnectLoopAsync(new("新设备", code.Pin, code.Address, code.Port), code.Secret);
            }
            else
            {
                if (SelectedDevice is null) throw new FormatException("首次连接时，请从监听设备取得配对邀请。");
                var ip = Peer.IPv6(RemoteAddress);
                await ConnectLoopAsync(SelectedDevice with { Address = ip.ToString(), Port = Port(RemotePort) }, null);
            }
        }
        catch (FormatException ex) { Say(ex.Message); }
    }

    public Task JoinCloudAsync(Device target) => CanStart ? ConnectLoopAsync(target, null, matched: true) : Task.CompletedTask;

    public bool ExpectCloudPeer(string pin, DateTimeOffset expires)
    {
        if (!CanInvite || !Invitation.IsPin(pin) || expires <= DateTimeOffset.UtcNow) return false;
        Volatile.Write(ref cloudGrant, new(pin, expires));
        return true;
    }

    public void ClearCloudGrant() => Interlocked.Exchange(ref cloudGrant, null);

    private Device? AuthorizeCloudPeer(string pin)
    {
        var grant = Volatile.Read(ref cloudGrant);
        if (grant is null || grant.Pin != pin || grant.Expires <= DateTimeOffset.UtcNow ||
            Interlocked.CompareExchange(ref cloudGrant, null, grant) != grant) return null;
        // Peer calls this only after mutual TLS proves possession of the advertised certificate.
        return new Device("已确认设备", pin, "", 0);
    }

    private async Task ConnectLoopAsync(Device target, string? secret, bool matched = false)
    {
        var cts = new CancellationTokenSource();
        operation = cts;
        int attempt = 0;
        try
        {
            while (!cts.IsCancellationRequested)
            {
                StatusTo(attempt == 0 ? (matched ? "已匹配 · 正在直连" : secret is null ? "正在连接" : "正在配对") : "正在重连",
                    attempt == 0 ? $"[{target.Address}]:{target.Port}" : $"第 {attempt} 次重试 · [{target.Address}]:{target.Port}");
                try
                {
                    var live = await Task.Run(() => Peer.ConnectAsync(target, secret, profile.Identity, Machine, cts.Token));
                    if (cts.IsCancellationRequested) { await live.DisposeAsync(); break; }
                    target = live.Device;
                    Remember(target);
                    secret = null;
                    attempt = 0;
                    await UsePeerAsync(live);
                    if (!cts.IsCancellationRequested) StatusTo("连接已断开", "可以重连已配对的设备。");
                    if (!Options.AutoReconnect || cts.IsCancellationRequested) break;
                }
                catch (Exception ex) when (NetworkError(ex))
                {
                    if (cts.IsCancellationRequested) break;
                    StatusTo(ex is AuthenticationException ? "验证失败" : matched ? "已匹配，无法直连" : "连接失败", Explain(ex));
                    if (attempt == 0 || secret is not null || ex is AuthenticationException || !Options.AutoReconnect)
                    { Say(Detail); break; }
                }
                attempt++;
                StatusTo("等待重连", $"{Math.Min(20, 2 * attempt)} 秒后重试。也可以手动断开。");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(20, 2 * attempt)), cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally { EndOperation(cts); }
    }

    private async Task ListenLoopAsync(TcpListener tcp, CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client = await tcp.AcceptTcpClientAsync(cts.Token);
                client.NoDelay = true;
                try
                {
                    var trusted = Devices.ToDictionary(x => x.Pin, StringComparer.OrdinalIgnoreCase);
                    var live = await Task.Run(() => Peer.AcceptAsync(client, profile.Identity, Machine,
                        pin => trusted.GetValueOrDefault(pin) ?? AuthorizeCloudPeer(pin), pairing,
                        async (device, ct) => await ui.InvokeAsync(async () =>
                        {
                            HideInvitation();
                            StatusTo("待确认配对", $"{device.Name} 请求建立信任。");
                            return !closing && PairPrompt is { } fn && await fn(device, ct);
                        }).Task.Unwrap(), cts.Token));
                    if (cts.IsCancellationRequested) { await live.DisposeAsync(); break; }
                    // On the listening side use a remembered outbound endpoint, not the client's ephemeral TCP port.
                    if (!trusted.ContainsKey(live.Device.Pin)) Remember(live.Device);
                    HideInvitation();
                    await UsePeerAsync(live);
                }
                catch (Exception ex) when (NetworkError(ex)) { client.Dispose(); }
                if (!cts.IsCancellationRequested)
                {
                    StatusTo("正在监听", $"{tcp.LocalEndpoint} · 等待设备连接");
                    await Task.Delay(250, cts.Token);
                }
            }
        }
        catch (Exception ex) when (NetworkError(ex))
        { if (!cts.IsCancellationRequested) StatusTo("监听已停止", Explain(ex)); }
        finally { tcp.Stop(); listener = null; EndOperation(cts); }
    }

    private async Task UsePeerAsync(Peer live)
    {
        peer = live;
        var engine = new Transfer(live, () => Options.ReceiveDirectory,
            (offer, ct) => ui.InvokeAsync(() => DecideAsync(offer, ct)).Task.Unwrap(),
            update => ui.BeginInvoke(() => UpdateTransfer(update)));
        transfer = engine;
        seenClips.Clear();
        clipOrder.Clear();
        remoteClip = 0;
        StatusTo("已连接", $"{live.Device.Name} · {live.Device.Address}");
        try
        {
            await AdvertiseClipAsync();
            await Task.Run(() => live.RunAsync(async (packet, bytes) =>
            {
                if (!await engine.HandleAsync(packet, bytes))
                    await ui.InvokeAsync(() => HandleAsync(live, engine, packet, bytes)).Task.Unwrap();
            }));
        }
        catch (Exception ex) when (NetworkError(ex))
        { if (CanStop && ex is not OperationCanceledException) Say("设备连接中断。未完成的文件可在重连后继续。"); }
        finally
        {
            live.Close();
            await engine.DisconnectAsync();
            await live.DisposeAsync();
            peer = null;
            transfer = null;
            remoteClip = 0;
            Change(nameof(HasActive), nameof(Connected), nameof(ClipboardStatus));
        }
    }

    private Task<Conflict?> DecideAsync(ReceiveOffer offer, CancellationToken ct) =>
        ct.IsCancellationRequested || closing ? Task.FromResult<Conflict?>(null) :
        Options.AutoAccept && !offer.Exists ? Task.FromResult<Conflict?>(Conflict.Rename) :
        ReceivePrompt?.Invoke(offer, ct) ?? Task.FromResult<Conflict?>(null);

    private void Remember(Device device)
    {
        for (int i = Devices.Count - 1; i >= 0; i--) if (Devices[i].Pin == device.Pin) Devices.RemoveAt(i);
        Devices.Insert(0, device);
        if (Devices.Count > 50) Devices.RemoveAt(Devices.Count - 1);
        Options.Devices = Devices.ToList();
        Options.LastDevice = device.Pin;
        SelectedDevice = device;
        Change(nameof(SelectedDevice));
        Save();
    }

    public void Forget(Device device)
    {
        if (peer?.Device.Pin == device.Pin || IsListening) Stop();
        Devices.Remove(device);
        Options.Devices = Devices.ToList();
        if (Options.LastDevice == device.Pin) Options.LastDevice = null;
        if (SelectedDevice == device) { SelectedDevice = Devices.FirstOrDefault(); Change(nameof(SelectedDevice)); }
        Save();
        Say("已撤销该设备的信任。");
    }

    private void HideInvitation()
    {
        pairing.Invalidate();
        outboundInvitation = null;
        invitationClock.Stop();
        Change(nameof(InvitationAvailability));
    }

    public void Stop()
    {
        if (operation is null) return;
        HideInvitation();
        ClearCloudGrant();
        operation.Cancel();
        listener?.Stop();
        peer?.Close();
        StatusTo("正在断开", "已请求结束当前连接。");
    }

    private void EndOperation(CancellationTokenSource cts)
    {
        if (operation != cts) return;
        var wasCanceled = cts.IsCancellationRequested;
        cts.Dispose();
        operation = null;
        HideInvitation();
        if (wasCanceled) StatusTo("未连接", "连接一台设备，开始直传。");
        else StatusTo(status, detail);
    }

    public async Task DiagnoseAsync()
    {
        try
        {
            var ip = Peer.IPv6(RemoteAddress);
            var port = Port(RemotePort);
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var tcp = new TcpClient(AddressFamily.InterNetworkV6);
            Diagnostic = $"正在检查 [{ip}]:{port}…";
            Change(nameof(Diagnostic));
            await tcp.ConnectAsync(ip, port, ct.Token);
            Diagnostic = "IPv6 TCP 已建立。配对与 TLS 验证将在正式连接时进行。";
        }
        catch (Exception ex) when (NetworkError(ex) || ex is FormatException)
        { Diagnostic = ex is OperationCanceledException ? "TCP 超时。请检查对端监听、地址与入站规则。" : Explain(ex); }
        Change(nameof(Diagnostic));
    }

    public async Task<bool> SendPathsAsync(string[] paths, bool clipboard = false, CancellationToken cancellation = default)
    {
        if (peer is not { } session || transfer is not { } engine)
        { Say("请先连接设备，再发送文件。"); return false; }
        try
        {
            var items = await Task.Run(() => Source.Collect(paths), cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (items.Count == 0) { Say("没有可发送的文件。空文件夹和符号链接会被跳过。"); return false; }
            if (clipboard && items.Count > 400) { Say("剪贴板一次最多同步 400 个文件。请改用文件发送。"); return false; }
            var sent = new List<Guid>();
            var tasks = items.Select(async source =>
            {
                var id = Guid.NewGuid();
                retries[id] = (source, session.Device.Pin);
                bool done = await Task.Run(() => engine.SendAsync(source, id, cancellation));
                if (done) retries.Remove(id);
                return done ? id : Guid.Empty;
            });
            sent.AddRange(await Task.WhenAll(tasks));
            if (clipboard && !cancellation.IsCancellationRequested && sent.All(x => x != Guid.Empty) && session == peer && Access().Send && (remoteClip & 4) != 0)
                await session.SendAsync(new("clip-files", Guid.NewGuid()), JsonSerializer.SerializeToUtf8Bytes(sent));
            return sent.All(x => x != Guid.Empty);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return false; }
        catch (Exception ex) when (NetworkError(ex) || ex is ArgumentException or UnauthorizedAccessException)
        { Say(ex is IOException ? ex.Message : "无法完成文件发送。"); return false; }
    }

    public async Task RetryAsync(Guid id)
    {
        if (!retries.TryGetValue(id, out var job)) return;
        if (peer?.Device.Pin != job.Pin || transfer is not { } engine)
        { Say("请先重新连接原接收设备。"); return; }
        if (await Task.Run(() => engine.SendAsync(job.Source, id))) retries.Remove(id);
    }

    public async Task CancelAsync(Guid id)
    {
        if (transfer is not { } engine) return;
        try { await Task.Run(() => engine.CancelAsync(id)); }
        catch (Exception ex) when (NetworkError(ex)) { }
    }

    public void CancelAll() { transfer?.CancelAll(); }

    private void UpdateTransfer(TransferUpdate update)
    {
        if (closing) return;
        if (!rows.TryGetValue(update.Id, out var row))
        {
            row = new TransferRow(update);
            rows.Add(update.Id, row);
            Transfers.Insert(0, row);
        }
        else row.Apply(update);
        for (int i = Transfers.Count - 1; Transfers.Count > 200 && i >= 0; i--)
        {
            if (Transfers[i].Active) continue;
            var id = Transfers[i].Id;
            rows.Remove(id);
            retries.Remove(id);
            Transfers.RemoveAt(i);
        }
        if (!update.Sending && update.Phase == Phase.Done && update.Local is { } path)
            RecordReceived(update.Id,path,update.Size);
        Change(nameof(HasTransfers), nameof(HasActive), nameof(TransferCount));
    }

    internal void RecordReceived(Guid id,string path,long size, bool temporary = false, bool notify = true)
    {
        var entry = new HistoryEntry(id,path,size,DateTimeOffset.Now,temporary);
        try { profile.Record(entry); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("已保存文件，但无法更新接收记录。"); }
        foreach (var old in Received.Where(x => x.Id == entry.Id).ToArray()) Received.Remove(old);
        Received.Insert(0,entry);
        if (Received.Count > 100) Received.RemoveAt(100);
        Change(nameof(HasReceived),nameof(ReceivedCount));
        if (notify) FileReceived?.Invoke(entry);
    }

    public ClipAccess Access()
    {
        bool sync = clipOn && !clipPaused && peer is not null && !closing;
        return new(sync && ClipDirection != 2 && remoteClip != 0, sync && ClipDirection != 1, ClipText, ClipImage, ClipFiles);
    }

    private void ClipChanged()
    {
        Bridge?.InvalidateIncoming();
        if (!Access().Send || !ClipFiles) clipboardBatch?.Cancel();
        Change(nameof(ClipboardStatus), nameof(ClipPaused), nameof(ClipOn));
        ClipboardNote = !ClipOn ? "开启后，仅同步新的复制操作。" : ClipPaused ? "暂停期间不会读取或覆盖剪贴板。" : "仅在当前可信连接内同步。";
        _ = AdvertiseClipAsync();
    }

    private async Task AdvertiseClipAsync()
    {
        if (peer is not { } live) return;
        var a = Access();
        int mask = a.Receive ? (a.Text ? 1 : 0) | (a.Image ? 2 : 0) | (a.Files ? 4 : 0) : 0;
        try { await live.SendAsync(new("clip-state", Size: mask)); }
        catch (Exception ex) when (NetworkError(ex)) { }
    }

    public async Task SendClipAsync(ClipChange data)
    {
        var mask = data.Format switch { "clip-text" => 1, "clip-image" => 2, _ => 4 };
        if (!Access().Send || (remoteClip & mask) == 0 || peer is not { } live) return;
        try
        {
            bool done;
            if (data.Paths is { } paths)
            {
                clipboardBatch?.Cancel();
                using var batch = CancellationTokenSource.CreateLinkedTokenSource(live.Closed);
                clipboardBatch = batch;
                try { done = await SendPathsAsync(paths, true, batch.Token); }
                finally { if (clipboardBatch == batch) clipboardBatch = null; }
            }
            else { await live.SendAsync(new(data.Format, Guid.NewGuid()), data.Bytes!); done = true; }
            if (done) ClipboardNote = $"已发送 · {DateTime.Now:HH:mm}";
        }
        catch (Exception ex) when (NetworkError(ex)) { ClipboardNote = "连接已断开，未同步此项。"; }
    }

    private Task HandleAsync(Peer sender, Transfer engine, Packet p, byte[] bytes)
    {
        if (sender != peer || closing) return Task.CompletedTask;
        if (p.Type == "clip-state")
        {
            remoteClip = (int)(p.Size & 7);
            if ((remoteClip & 4) == 0) clipboardBatch?.Cancel();
            Change(nameof(ClipboardStatus));
            return Task.CompletedTask;
        }
        if (p.Type == "note")
        {
            if (p.Text is { Length: > 0 and <= 512 } message)
                Say($"来自 {sender.Device.Name}：{message}");
            return Task.CompletedTask;
        }
        if (p.Type is not ("clip-text" or "clip-image" or "clip-files"))
            throw new InvalidDataException("收到了此版本不识别的消息。");
        if (Bridge is null || !Access().Receive || p.Id == Guid.Empty || !seenClips.Add(p.Id)) return Task.CompletedTask;
        clipOrder.Enqueue(p.Id);
        if (clipOrder.Count > 128) seenClips.Remove(clipOrder.Dequeue());
        string[]? paths = null;
        if (p.Type == "clip-files" && ClipFiles)
        {
            try
            {
                if (JsonSerializer.Deserialize<Guid[]>(bytes) is not { Length: > 0 and <= 400 } ids) return Task.CompletedTask;
                var files = ids.Select(engine.FindReceived).ToArray();
                if (files.Any(x => x is null)) return Task.CompletedTask;
                paths = files.Select(x => x!.Local).Distinct().ToArray();
            }
            catch (JsonException) { return Task.CompletedTask; }
        }
        _ = Bridge.ApplyAsync(p, bytes, paths, sender.Closed);
        return Task.CompletedTask;
    }

    public async Task SendNoteAsync(string message)
    {
        if (peer is not { } live || string.IsNullOrWhiteSpace(message)) return;
        try { await live.SendAsync(new("note", Text: message[..Math.Min(512, message.Length)])); Say("测试消息已发出。"); }
        catch (Exception ex) when (NetworkError(ex)) { Say("测试消息未发出，连接已中断。"); }
    }

    public void Shutdown()
    {
        closing = true;
        addressClock.Stop();
        Stop();
        Bridge?.Dispose();
        Save();
    }

    private static bool NetworkError(Exception error) => error is IOException or SocketException or AuthenticationException
        or TimeoutException or ObjectDisposedException or OperationCanceledException or JsonException or InvalidDataException;

    private static string Explain(Exception ex) => ex switch
    {
        AuthenticationException when ex.Message.Contains("邀请") || ex.Message.Contains("配对") => ex.Message,
        AuthenticationException => "TLS 设备证书无法验证。请核对邀请来源；身份变更后需重新配对。",
        SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } => "端口已被占用，请换一个监听端口。",
        SocketException { SocketErrorCode: SocketError.AddressNotAvailable } => "此 IPv6 地址已不可用，请重新选择本机地址。",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "TCP 连接被拒绝。请确认对端正在监听指定端口。",
        SocketException => "IPv6 TCP 不可用。请核对地址、端口、网络及受限入站规则。",
        TimeoutException or FormatException => ex.Message,
        _ => "连接已中断。请检查对端后重试。"
    };
}

public sealed class TransferRow(TransferUpdate current) : INotifyPropertyChanged
{
    private TransferUpdate item = current;
    public event PropertyChangedEventHandler? PropertyChanged;
    public Guid Id => item.Id;
    public string Name => item.Name;
    public string? Local => item.Local;
    public string DirectionIcon => item.Sending ? "upload" : "download";
    public string Size => FormatSize(item.Size);
    public bool Active => item.Phase is Phase.Queued or Phase.Checking or Phase.Waiting or Phase.Sending or Phase.Receiving or Phase.Verifying;
    public bool CanRetry => item.Sending && item.Phase is Phase.Interrupted or Phase.Failed or Phase.Refused;
    public bool CanOpen => !item.Sending && item.Phase == Phase.Done && item.Local is not null;
    public double Percent => item.Phase == Phase.Done ? 100 : item.Size == 0 ? 0 : Math.Clamp(item.Bytes * 100.0 / item.Size, 0, 100);
    public string ProgressLabel => item.Phase is Phase.Sending or Phase.Receiving ? $"{Percent:0}%" : "";
    public string State => item.Phase switch
    {
        Phase.Queued => "排队中", Phase.Checking => "计算校验值", Phase.Waiting => "等待接收",
        Phase.Sending => "发送中", Phase.Receiving => "接收中", Phase.Verifying => "校验中",
        Phase.Done => "已完成", Phase.Canceled => "已取消", Phase.Interrupted => "已中断",
        Phase.Refused => "未接收", _ => "传输失败"
    };
    public string Subline => item.Detail ?? (item.Speed > 0
        ? $"{FormatSize(item.Speed)}/s · 剩余 {TimeSpan.FromSeconds(Math.Clamp((item.Size - item.Bytes) / item.Speed, 0, 359999)):g}"
        : (item.Sending ? "发送" : "接收") + $" · {Size}");
    public void Apply(TransferUpdate update)
    {
        item = update;
        PropertyChanged?.Invoke(this, new(""));
    }

    public static string FormatSize(double bytes) => bytes < 1024 ? $"{bytes:0} B" :
        bytes < 1 << 20 ? $"{bytes / 1024:0.#} KiB" : bytes < 1 << 30 ? $"{bytes / (1 << 20):0.#} MiB" : $"{bytes / (1 << 30):0.##} GiB";
}
