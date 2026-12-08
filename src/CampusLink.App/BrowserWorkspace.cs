using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using QRCoder;
using CampusLink.UI;

namespace CampusLink.App;

/// <summary>Native WPF workspace for the browser-compatible WebRTC protocol.</summary>
internal sealed class BrowserWorkspace : IDisposable
{
    private readonly BrowserTransfers transfers;
    private readonly BrowserPairing signaling = new(new Uri(BrowserPairing.DefaultService));
    private readonly CacheLocations cache;
    private readonly TextBox device = new() { MaxLength = 48 };
    private readonly TextBox target = new() { MaxLength = 46_000, MinWidth = 210 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) };
    private readonly TextBlock sent = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 0, 0) };
    private readonly TextBlock emptyActivity = new() { Text = "还没有传输", Margin = new(0, 7, 0, 7) };
    private readonly TextBox linkText = new() { IsReadOnly = true, MaxHeight = 46, TextWrapping = TextWrapping.Wrap };
    private readonly Image qr = new() { Width=132, Height=132, HorizontalAlignment=HorizontalAlignment.Left };
    private readonly StackPanel incomingList = new();
    private readonly Dictionary<Guid,(TextBlock Status, WrapPanel Actions)> incoming = [];
    private readonly Button create, join, paste, offline, copy, allow, deny, stop, cancel, retry;
    private readonly MainWindow main;
    private Attempt? attempt;
    private TaskCompletionSource<bool>? approval;
    private CancellationTokenSource? sending;
    private BrowserOutgoing? retryItem;
    private string? latestLink;
    private bool closed;
    public bool CacheInUse => sending is not null || saving;
    private bool saving;
    private string peerName = "", channel = "";
    public FrameworkElement PairingPanel { get; }
    public FrameworkElement ActivityPanel { get; }
    internal BrowserClipboard? ClipboardBinding => transfers.Clipboard;
    public bool HasActivity => incoming.Count != 0 || sent.Text.Length != 0;
    public bool Connected => transfers.Peer is not null;
    public bool Pairing => attempt is not null;
    public string PeerName => peerName;
    public string Channel => channel;
    public string Detail => status.Text;

    private sealed class Attempt(bool host, bool cloud)
    {
        private BrowserRtc? rtc;
        public BrowserRtc Rtc => rtc ??= new BrowserRtc(host);
        public void DisposeRtc() => rtc?.Dispose();
        public CancellationTokenSource Lifetime { get; } = new(TimeSpan.FromMinutes(5));
        public BrowserInvitation? Manual;
        public BrowserPairTicket? Ticket;
        public bool CanSwitchOffline => cloud && Ticket is null && !Lifetime.IsCancellationRequested;
        public bool SwitchOffline;
        public bool OwnsTicket, Attached;
    }
    public bool SessionBusy => attempt is not null || transfers.Peer is not null || sending is not null;

    public BrowserWorkspace(MainWindow main, CacheLocations cache)
    {
        this.main = main;
        this.cache = cache;
        transfers = new(cache.LegacyWebRoot, kind => TransferCache.NewPayload(cache.Root(kind != "file"), TransferCache.PartialName));
        transfers.IncomingChanged += row => main.Dispatcher.InvokeAsync(() => { if (!closed) { PaintIncoming(row); Refresh(); } });
        transfers.SentProgress += (row,n) => main.Dispatcher.InvokeAsync(() =>
        {
            if (!closed && sending is not null) sent.Text = $"发送 · {row.Name} · {TransferRow.FormatSize(n)} / {TransferRow.FormatSize(row.Size)}";
        });
        transfers.Disconnected += () => main.Dispatcher.InvokeAsync(() =>
        {
            if (!closed && attempt is null)
            {
                peerName = channel = "";
                Status("连接已断开。保留双方工作台，重新配对后可继续传输。");
                Refresh();
            }
        });

        var root = new StackPanel();
        PairingPanel = root;
        var pair = Card(root,"配对设备","devices");
        Caption(pair,"创建一个邀请发给对方，或通过对方的链接、配对码加入。");
        Caption(pair,"本机名称");
        device.Text=BrowserInvitation.NameFor(Environment.MachineName);
        AutomationProperties.SetName(device,"本机名称");
        pair.Children.Add(device);
        var row=Actions(pair);
        create=Button(row,"创建配对",() => Cloud(true),"plus");
        create.SetResourceReference(FrameworkElement.StyleProperty,"Primary");
        offline=Button(row,"离线配对（复制链接）",ChooseOffline,"link");
        offline.ToolTip="无代理时推荐：复制邀请链接发给对方，再交换应答。";
        Caption(pair,"对方的配对码或链接");
        AutomationProperties.SetName(target,"对方的配对码或链接");
        pair.Children.Add(target);
        row=Actions(pair);
        join=Button(row,"加入",JoinTarget,"arrow");
        paste=Button(row,"粘贴邀请",Paste,"clipboard");
        allow=Button(row,"允许配对",() => approval?.TrySetResult(true),"check");
        deny=Button(row,"拒绝",() => approval?.TrySetResult(false),"close");
        stop=Button(row,"断开 / 取消配对",Stop,"close");
        target.PreviewKeyDown += async (_,e) => { if (e.Key==Key.Enter && join.IsEnabled) { e.Handled=true; await JoinTarget(); } };
        target.TextChanged += (_,_) => join.IsEnabled=CanJoin;
        AutomationProperties.SetLiveSetting(status,AutomationLiveSetting.Polite);
        pair.Children.Add(status);
        pair.Children.Add(qr);
        AutomationProperties.SetName(qr,"扫码加入配对");
        AutomationProperties.SetName(linkText,"要分享的配对链接");
        pair.Children.Add(linkText);
        copy=Button(Actions(pair),"复制配对链接",() => {
            if(latestLink is not null) main.CopyPrivate(latestLink,"已复制配对链接。");
        },"copy");

        var activity=new StackPanel();
        ActivityPanel=activity;
        var files=Card(activity,"传输活动","history");
        row=Actions(files);
        cancel=Button(row,"取消发送",() => sending?.Cancel(),"close");
        retry=Button(row,"继续 / 重试",async () => {
            if(retryItem is { } item) await RunSending(async token => await SendItem(item,true,token));
        },"history");
        files.Children.Add(sent);
        files.Children.Add(emptyActivity);
        files.Children.Add(incomingList);
        Status("从配对码或链接开始。");
        Refresh(notify:false);
    }

    private static StackPanel Card(Panel root,string title,string icon)
    {
        var border=new Border { Margin=new(0,0,0,13) };
        border.SetResourceReference(FrameworkElement.StyleProperty,"Card");
        var panel=new StackPanel();
        border.Child=panel; root.Children.Add(border);
        panel.Children.Add(MainWindow.CardHeading(title,icon));
        return panel;
    }
    private static void Caption(Panel root,string text)
    {
        var line=new TextBlock { Text=text, TextWrapping=TextWrapping.Wrap, Margin=new(0,6,0,3) };
        line.SetResourceReference(FrameworkElement.StyleProperty,"Low"); root.Children.Add(line);
    }
    private static WrapPanel Actions(Panel root)
    {
        var row=new WrapPanel { Margin=new(0,6,0,0) }; root.Children.Add(row); return row;
    }
    private static Button Button(Panel row,string name,Action action,string? icon = null)
    {
        var item=new Button { Content=name, Margin=new(0,0,6,4) };
        if (icon is not null) Glyph.SetIcon(item,icon);
        item.Click+=(_,_)=>action(); row.Children.Add(item); return item;
    }
    private static Button Button(Panel row,string name,Func<Task> work,string? icon = null) => Button(row,name,(Action)(async () => await work()),icon);
    private static void Show(UIElement element,bool value) => element.Visibility=value ? Visibility.Visible : Visibility.Collapsed;
    private void Status(string text) => status.Text=text;

    private bool CanJoin => !string.IsNullOrWhiteSpace(target.Text) &&
        ((!SessionBusy && main.LegacyIdle) || attempt?.Manual is not null);

    internal void Refresh(bool notify = true)
    {
        var peer=transfers.Peer;
        create.IsEnabled=!SessionBusy && main.LegacyIdle;
        offline.IsEnabled=create.IsEnabled || attempt?.CanSwitchOffline == true;
        target.IsEnabled=paste.IsEnabled=create.IsEnabled || attempt?.Manual is not null;
        join.IsEnabled=CanJoin;
        Show(allow,approval is not null);
        Show(deny,approval is not null);
        Show(stop,SessionBusy || !main.LegacyIdle);
        Show(cancel,sending is not null);
        Show(retry,sending is null && peer is not null && retryItem?.Peer==peer);
        Show(copy,latestLink is not null);
        Show(linkText,latestLink is not null);
        Show(qr,qr.Source is not null);
        Show(emptyActivity,!HasActivity);
        if (notify) main.RefreshConnectionView();
    }
    private void OfferLink(string? value,bool showQr=false)
    {
        latestLink=value;
        linkText.Text=value ?? "";
        qr.Source=showQr && value is not null ? RenderQr(value) : null;
        Refresh();
    }
    private static BitmapImage RenderQr(string value)
    {
        using var data=QRCodeGenerator.GenerateQrCode(value,QRCodeGenerator.ECCLevel.M);
        using var render=new PngByteQRCode(data);
        using var stream=new MemoryStream(render.GetGraphic(4));
        var image=new BitmapImage();
        image.BeginInit(); image.CacheOption=BitmapCacheOption.OnLoad; image.StreamSource=stream; image.EndInit(); image.Freeze();
        return image;
    }

    private async Task JoinTarget()
    {
        if (!CanJoin) return;
        try
        {
            var input = PairingTarget.Parse(target.Text);
            if (input.Legacy is { } legacy)
            {
                if(SessionBusy) { Status("请先结束当前配对或连接。"); return; }
                target.Clear();
                await main.JoinLegacyInvitationAsync(legacy);
            }
            else if (input.Link is { } link && link.Fragment.StartsWith("#invite=",StringComparison.Ordinal))
                await UseImported(link);
            else if (input.Code is not null || input.Link is not null)
            {
                if(SessionBusy) { Status("请先结束当前配对或连接。"); return; }
                await Cloud(false,input.Code ?? input.Link!.Fragment[6..],probeLegacy:input.Kind==PairingTargetKind.Code);
            }
        }
        catch(FormatException ex) { Status(ex.Message); }
    }
    private void Paste()
    {
        try
        {
            var value = Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(value)) { Status("剪贴板没有可加入的配对信息。"); return; }
            _ = PairingTarget.Parse(value);
            target.Text=value.Trim();
            target.Focus();
            target.CaretIndex=0;
            Status("已粘贴邀请，确认来源后点击「加入」。");
        }
        catch(FormatException ex) { Status(ex.Message); }
        catch(ExternalException) { Status("剪贴板正被占用，请重试。"); }
        Refresh();
    }

    private const string CloudNetworkHint = "在线配对需要访问 Cloudflare。请使用中国大陆以外的网络，或在中国大陆开启代理。\n仅配对阶段可能需要代理，设备直连和文件传输无需代理。没有代理时推荐离线配对。";

    private static string CloudFailure(string reason) =>
        reason + "请开启代理或切换到中国大陆以外的网络后重试。没有代理时推荐「离线配对（复制链接）」。";

    private Attempt Begin(bool host, bool cloud = false)
    {
        if(SessionBusy || !main.LegacyIdle) throw new InvalidOperationException("请先结束当前配对或连接。");
        var current=new Attempt(host, cloud);
        attempt=current;
        Status(cloud ? CloudNetworkHint : "正在准备配对…");
        Refresh();
        return current;
    }

    private async Task Cloud(bool host,string? shortCode = null,bool probeLegacy = false)
    {
        Attempt? current=null;
        try
        {
            current=Begin(host, cloud:true);
            var ct=current.Lifetime.Token;
            string name=BrowserInvitation.NameFor(device.Text);
            if(host)
                current.Ticket=await signaling.CreateAsync(name,await current.Rtc.LocalDescriptionAsync(true,ct),ct);
            else
            {
                var match=await signaling.MatchCodeAsync(name,shortCode!,
                    probeLegacy ? token => main.ResolveLegacyCodeAsync(shortCode!,Status,token) : null,ct);
                if (match.Legacy is { } legacy)
                {
                    ct.ThrowIfCancellationRequested();
                    await Finish(current);
                    current=null;
                    if (closed) return;
                    target.Clear();
                    await main.JoinLegacyCodeAsync(legacy);
                    return;
                }
                current.Ticket=match.Ticket ?? throw new IOException("配对服务未返回有效邀请。");
            }
            current.OwnsTicket=true;
            ct.ThrowIfCancellationRequested();
            if(host) OfferLink(WebInvitationLink.Workspace+"#code="+current.Ticket.Code,true);
            Status(host ? $"等待对方加入 · {current.Ticket.Code}（5 分钟内有效）" : "等待对方允许连接…");
            bool decided=false;
            while(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()<current.Ticket.Expires)
            {
                var reply=await signaling.StatusAsync(current.Ticket,ct);
                if(reply.Phase=="denied")
                {
                    current.OwnsTicket=false;
                    throw new IOException("对方拒绝了配对。");
                }
                if(host && reply.Phase=="requested" && !decided)
                {
                    OfferLink(null);
                    approval=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    Status($"「{reply.Name}」请求连接。只允许你认识的设备。");
                    Refresh();
                    bool accept=await approval.Task.WaitAsync(ct);
                    approval=null; Refresh();
                    await signaling.DecideAsync(current.Ticket,accept,ct);
                    if(!accept) { current.OwnsTicket=false; Status("已拒绝配对。"); return; }
                    decided=true;
                    Status("已允许，等待对方应答…");
                }
                if(!host && reply.Phase is "approved" or "answered" && reply.Sdp is { } offer)
                {
                    current.Rtc.RemoteDescription(offer,true);
                    await signaling.AnswerAsync(current.Ticket,await current.Rtc.LocalDescriptionAsync(false,ct),ct);
                    current.OwnsTicket=false;
                    await Connect(current,reply.Name);
                    return;
                }
                if(host && reply.Phase=="answered" && reply.Sdp is { } answer)
                {
                    current.Rtc.RemoteDescription(answer,false);
                    await Connect(current,reply.Name);
                    return;
                }
                await Task.Delay(1400,ct);
            }
            Status("配对已过期，请重新创建。");
        }
        catch(Exception ex) when(Expected(ex))
        {
            if (!closed && current?.SwitchOffline != true) Status(ex switch
            {
                HttpRequestException => CloudFailure("无法访问 Cloudflare 配对服务。"),
                OperationCanceledException { InnerException: TimeoutException } when current?.Lifetime.IsCancellationRequested == false =>
                    CloudFailure("Cloudflare 配对服务响应超时。"),
                _ => Message(ex)
            });
        }
        finally
        {
            if (current is not null)
            {
                await Finish(current);
                if(current.SwitchOffline && !closed && !SessionBusy && main.LegacyIdle) await ManualOffer();
            }
        }
    }

    private Task ChooseOffline()
    {
        if(attempt is not { CanSwitchOffline:true } current) return ManualOffer();
        current.SwitchOffline=true;
        Status("正在切换到离线配对…");
        current.Lifetime.Cancel();
        if(attempt==current) Refresh();
        return Task.CompletedTask;
    }

    private async Task ManualOffer()
    {
        Attempt? current=null;
        try
        {
            current=Begin(true);
            var sdp=await current.Rtc.LocalDescriptionAsync(true,current.Lifetime.Token);
            current.Manual=new(1,"offer",Guid.NewGuid(),BrowserInvitation.NameFor(device.Text),DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),sdp);
            OfferLink(current.Manual.Link());
            Status("把邀请链接发给对方。收到应答后，粘贴回此工作台。");
            _=ExpireManual(current);
        }
        catch(Exception ex) when(Expected(ex))
        {
            if(!closed) Status(Message(ex));
            if(current is not null) await Finish(current);
        }
    }

    private async Task ExpireManual(Attempt current)
    {
        try { await Task.Delay(Timeout.InfiniteTimeSpan,current.Lifetime.Token); }
        catch(OperationCanceledException)
        {
            if(attempt==current && current.Manual is not null)
            {
                Status("手动邀请已取消或过期，可以重新创建。");
                await Finish(current);
            }
        }
    }
    private async Task UseImported(Uri link)
    {
        Attempt? current=null;
        try
        {
            var invite=BrowserInvitation.Parse(link);
            if(invite.Type=="answer")
            {
                if(attempt?.Manual?.Id!=invite.Id) throw new IOException("此应答不属于当前邀请。");
                current=attempt;
                current.Manual=null;
                current.Rtc.RemoteDescription(invite.Sdp,false);
            }
            else
            {
                current=Begin(false);
                current.Rtc.RemoteDescription(invite.Sdp,true);
                var answer=await current.Rtc.LocalDescriptionAsync(false,current.Lifetime.Token);
                OfferLink((invite with { Type="answer",Name=BrowserInvitation.NameFor(device.Text),Sdp=answer }).Link());
                Status("把应答链接发回对方，等待建立直连。");
            }
            target.Clear();
            await Connect(current,invite.Name,keepLink:invite.Type=="offer");
        }
        catch(Exception ex) when(Expected(ex)) { if(!closed) Status(Message(ex)); }
        finally { if(current is not null) await Finish(current); else Refresh(); }
    }

    private async Task Connect(Attempt current,string? name,bool keepLink=false)
    {
        if(!keepLink) { OfferLink(null); Status("正在建立 WebRTC 加密直连…"); }
        await transfers.AttachAsync(current.Rtc,current.Lifetime.Token,keepLink ? TimeSpan.FromMinutes(5) : null);
        current.Attached=true;
        string? family=current.Rtc.AddressFamilyLabel();
        peerName = string.IsNullOrWhiteSpace(name) ? "对方设备" : name;
        if (ClipboardBinding is { } live)
        {
            string source = peerName;
            live.Changed += () => main.Dispatcher.InvokeAsync(main.RefreshClipboardBinding);
            live.Received += (revision,kind,bytes) => main.Dispatcher.InvokeAsync(
                () => main.ApplyBoundClipboard(live,revision,kind,bytes,source));
        }
        channel = family is null ? "WebRTC · 加密直连" : family + " · WebRTC 加密直连";
        target.Clear();
        Status($"已与「{peerName}」建立加密直连。");
        Refresh();
        main.ShowWorkspaceAfterPairing();
    }
    private async Task Finish(Attempt current)
    {
        if(attempt!=current) return;
        attempt=null; approval=null;
        current.Lifetime.Cancel();
        current.Lifetime.Dispose();
        if(!current.Attached) current.DisposeRtc();
        if(!closed) OfferLink(null);
        if(current.OwnsTicket && current.Ticket is not null)
        {
            using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await signaling.CancelAsync(current.Ticket,ct.Token); }
            catch(Exception ex) when(Expected(ex)) { }
        }
    }
    internal void Stop()
    {
        if(attempt is { } current) current.Lifetime.Cancel();
        else if(Connected || sending is not null) transfers.Disconnect();
        else main.StopLegacyConnection();
    }

    internal async Task PrepareAndSend(string[] paths) => await RunSending(async token =>
    {
        foreach(var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if(Directory.Exists(path))
            {
                var staged=cache.NewOutgoing(false, "文件夹.zip");
                await Task.Run(() => ZipFolder(path,staged,token),token);
                var name=Path.GetFileName(Path.TrimEndingDirectorySeparator(path))+".zip";
                await SendItem(await transfers.PrepareAsync(staged,"file",name,token),false,token);
            }
            else
            {
                if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("不会发送指向其他位置的文件链接。");
                await SendItem(await transfers.PrepareAsync(path,"file",Path.GetFileName(path),token),false,token);
            }
        }
    });
    private static void ZipFolder(string path,string staged,CancellationToken token)
    {
        var sources=Source.Collect([path]);
        if(sources.Count==0) throw new IOException("文件夹中没有可发送的文件。");
        if(sources.Sum(f => new FileInfo(f.Local).Length)>BrowserTransfers.MaxFile-4*1024*1024)
            throw new IOException("文件夹太大，请分开打包后再发送。");
        using var archive=ZipFile.Open(staged,ZipArchiveMode.Create);
        foreach(var source in sources)
        {
            token.ThrowIfCancellationRequested();
            archive.CreateEntryFromFile(source.Local,source.Relative,CompressionLevel.Fastest);
        }
    }

    private async Task RunSending(Func<CancellationToken,Task> sendWork)
    {
        if(sending is not null || transfers.Peer is null) return;
        if(main.CacheCleaning) { main.ToastMessage("正在清理缓存，请稍后再发送。"); return; }
        using var ct=new CancellationTokenSource();
        sending=ct;
        sent.Text="正在准备…";
        Refresh();
        try { await sendWork(ct.Token); }
        catch(Exception ex) when(Expected(ex)) { if(!closed) sent.Text=Message(ex); }
        finally { if(ct.IsCancellationRequested) retryItem=null; sending=null; if(!closed) Refresh(); }
    }
    private async Task SendItem(BrowserOutgoing item,bool continuing,CancellationToken token)
    {
        retryItem=item;
        sent.Text=$"等待对方接收 · {item.Name}";
        try { await transfers.SendAsync(item,continuing,token); }
        catch(BrowserTransferDeclined) { retryItem=null; throw; }
        retryItem=null;
        if(!closed) sent.Text=$"已发送 · {item.Name}";
    }

    private void PaintIncoming(BrowserIncoming row)
    {
        if(row.Status=="expired")
        {
            if(incoming.Remove(row.Id,out var expired))
            {
                incomingList.Children.Remove(expired.Status);
                incomingList.Children.Remove(expired.Actions);
            }
            return;
        }
        if(!incoming.TryGetValue(row.Id,out var ui))
        {
            var label=new TextBlock { TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,0) };
            incomingList.Children.Add(label);
            ui=(label,Actions(incomingList));
            incoming[row.Id]=ui;
            if (row.Status=="waiting") main.ToastMessage($"收到文件邀请：{row.Name}");
        }
        var stage=row.Status switch { "waiting"=>"等待接收","receiving"=>"接收中","checking"=>"正在校验","done"=>"已完成",
            "interrupted"=>"已中断","canceled"=>"已取消",_=>"失败" };
        ui.Status.Text=$"{row.Name} · {stage} · {TransferRow.FormatSize(row.Count)} / {TransferRow.FormatSize(row.Size)}";
        if (Equals(ui.Actions.Tag,row.Status)) return;
        ui.Actions.Tag=row.Status;
        ui.Actions.Children.Clear();
        if(row.Status=="waiting")
        {
            Button(ui.Actions,"接收",() => Decide(row,true),"download");
            Button(ui.Actions,"跳过",() => Decide(row,false));
        }
        if(row.Status=="receiving") Button(ui.Actions,"取消接收",() => Decide(row,false),"close");
        if(row.Status=="done")
        {
            if(row.Kind=="file") main.RecordReceived(row.Id,row.Path,row.Size,temporary:true,notify:true);
            Button(ui.Actions,"保存文件",() => Save(row),"download");
            if(row.Kind=="text") Button(ui.Actions,"复制文本",() => Copy(row),"copy");
            if(row.Kind=="image") Button(ui.Actions,"复制图片",() => Copy(row),"copy");
        }
    }
    private async Task Decide(BrowserIncoming row,bool accept)
    {
        try { await transfers.DecideAsync(row,accept); }
        catch(Exception ex) when(Expected(ex)) { Status(Message(ex)); }
    }
    private void Save(BrowserIncoming row)
    {
        if(main.CacheCleaning) { main.ToastMessage("正在清理缓存，请稍后再保存。"); return; }
        var picker=new SaveFileDialog { FileName=row.Kind=="text" ? row.Name+".txt" : row.Name, OverwritePrompt=true,
            InitialDirectory = main.ReceiveDirectory };
        saving=true;
        try
        {
            if(picker.ShowDialog(main)==true)
            {
                if(cache.Contains(picker.FileName)) throw new IOException("请将文件保存到 CampusLink 缓存区以外。");
                File.Copy(row.Path,picker.FileName,true);
                main.RecordReceived(row.Id,picker.FileName,row.Size);
                main.ToastMessage("文件已保存。");
            }
        }
        catch(Exception ex) when(Expected(ex)) { main.ToastMessage(Message(ex)); }
        finally { saving=false; }
    }
    private void Copy(BrowserIncoming row)
    {
        if(main.CacheCleaning) { main.ToastMessage("正在清理缓存，请稍后再复制。"); return; }
        try
        {
            if(row.Kind=="text") main.CopyPrivate(File.ReadAllText(row.Path),"已复制跨平台剪贴板文本。");
            else
            {
                using var image=File.OpenRead(row.Path);
                Span<byte> header=stackalloc byte[24];
                image.ReadExactly(header);
                if(!header[..8].SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
                    !header[12..16].SequenceEqual("IHDR"u8) ||
                    (long)BinaryPrimitives.ReadInt32BigEndian(header[16..20])*BinaryPrimitives.ReadInt32BigEndian(header[20..24]) is <=0 or >16_000_000)
                    throw new IOException("这不是可复制的 PNG 图片，或其尺寸超限。");
                image.Position=0;
                var frame=new PngBitmapDecoder(image,BitmapCreateOptions.None,BitmapCacheOption.OnLoad).Frames[0];
                if((long)frame.PixelWidth*frame.PixelHeight>16_000_000) throw new IOException("图片超过可复制的像素限制。可保存文件。");
                var data=new DataObject();
                data.SetImage(frame); data.SetData("CampusLink.Clipboard.v1","local-only");
                Clipboard.SetDataObject(data,true);
                Status("已复制图片。");
            }
        }
        catch(Exception ex) when(Expected(ex)) { Status(Message(ex)); }
    }

    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidOperationException or OperationCanceledException or ArgumentException or FormatException or JsonException or
        HttpRequestException or ExternalException or DllNotFoundException or NotSupportedException or TypeInitializationException;
    private static string Message(Exception ex) => ex is OperationCanceledException ? "已取消、超时或连接断开。" :
        ex is HttpRequestException ? "无法访问网页配对服务，可改用手动邀请。" :
        ex is DllNotFoundException or TypeInitializationException ? "无法启动原生 WebRTC。请重新安装当前版本。" : ex.Message;

    public void Dispose()
    {
        closed=true; sending?.Cancel(); attempt?.Lifetime.Cancel();
        transfers.Dispose();
    }

    internal async Task<TransferCache.Cleanup> CleanCacheAsync(DateTime? cutoff)
    {
        var roots = cache.Roots();
        var result = await Task.Run(() => transfers.CleanCacheAsync(active =>
        {
            var current = TransferCache.Clean(roots, cutoff, active);
            var legacy = TransferCache.Clean([cache.LegacyWebRoot], cutoff, null, legacy:true);
            current.Deleted.UnionWith(legacy.Deleted);
            return new TransferCache.Cleanup(current.Deleted, current.Failed + legacy.Failed);
        }));
        if (retryItem is { } retry && result.Deleted.Contains(retry.Path))
        {
            retryItem = null;
            sent.Text = "发送缓存已清理。需要重试时，请重新选择源内容。";
        }
        if (!closed) Refresh();
        return result;
    }
}
