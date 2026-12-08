using System.Net.Http;
using System.Security.Cryptography;
using System.Windows.Automation;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private readonly KnownDevicesStore known;
    private readonly CancellationTokenSource knownLifetime=new();
    private readonly StackPanel knownList=new();
    private readonly Dictionary<(string Mailbox,Guid Id),long> seenKnown=[];
    private KnownDeviceRelay? knownRelay;

    private void StartKnownRelay()
    {
        if (closed || knownRelay is not null || known.Devices.Count==0) return;
        var relay=knownRelay=new(new Uri(BrowserPairing.DefaultService),known.Secret);
        _=relay.ListenAsync(envelope=>_ = main.Dispatcher.InvokeAsync(()=>ReceiveKnown(envelope)),knownLifetime.Token);
    }

    private void AddKnownDevices(Panel root)
    {
        root.Children.Add(knownList);
        PaintKnownDevices();
        try { StartKnownRelay(); }
        catch (IOException ex) { Caption(knownList,ex.Message); }
    }

    private void PaintKnownDevices()
    {
        knownList.Children.Clear();
        string? error=null;
        IReadOnlyList<RememberedDevice> items=[];
        try { items=known.Devices; } catch (IOException ex) { error=ex.Message; }
        var card=Card(knownList,"历史设备","history");
        if (error is not null) { Caption(card,error); return; }
        if (items.Count==0)
        {
            Caption(card,"新版 Windows 之间首次配对后自动记住。下次点连接，不必交换配对码。");
            return;
        }
        Caption(card,"两台电脑保持 CampusLink 运行即可发起重连。自动重连只免去配对确认，不授予远程控制。");
        foreach (var item in items)
        {
            var line=new StackPanel {Margin=new(0,8,0,0)};
            var block=new Border {Child=line};
            block.SetResourceReference(FrameworkElement.StyleProperty,"WorkspaceState");
            card.Children.Add(block);
            line.Children.Add(new TextBlock {Text=item.Device.Name,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
            Caption(line,"上次连接 · "+item.LastSeen.ToLocalTime().ToString("g"));
            var row=Actions(line);
            Button(row,"连接",()=>Reconnect(item),"enter");
            Button(row,"忘记",()=>ForgetKnown(item),"close");
            var automatic=new CheckBox {Content="允许这台设备以后自动重连",IsChecked=item.AutoConnect,Margin=new(0,3,0,2)};
            AutomationProperties.SetName(automatic,"允许 "+item.Device.Name+" 自动重连");
            automatic.Click+=(_,_) =>
            {
                try { known.AllowAutomatic(item.Device.Mailbox,automatic.IsChecked==true); }
                catch (IOException ex) { main.ToastMessage(ex.Message); PaintKnownDevices(); }
            };
            line.Children.Add(automatic);
        }
    }

    private void ForgetKnown(RememberedDevice item)
    {
        if (MessageBox.Show(main,$"忘记「{item.Device.Name}」后，需要重新配对才能连接。","忘记历史设备",
            MessageBoxButton.OKCancel,MessageBoxImage.Question,MessageBoxResult.Cancel)!=MessageBoxResult.OK) return;
        try { known.Forget(item.Device.Mailbox); PaintKnownDevices(); }
        catch (IOException ex) { main.ToastMessage(ex.Message); }
    }

    private async Task LearnDeviceAsync(KnownDevice? expected)
    {
        if (!transfers.SupportsKnownDevices || transfers.Connection is not { } connection) return;
        try
        {
            var advertisement=known.Advertise(device.Text);
            var profile=await transfers.ExchangeDeviceAsync(advertisement,knownLifetime.Token);
            if (closed || !ReferenceEquals(connection,transfers.Connection) || profile is null) return;
            if (expected is not null && (profile.Mailbox!=expected.Mailbox || profile.PublicKey!=expected.PublicKey))
                throw new IOException("对方的历史设备身份未匹配，本次未更新设备记录。");
            known.Remember(profile);
            PaintKnownDevices();
            StartKnownRelay();
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { main.ToastMessage("未收到设备资料；本次连接和传输仍可使用。"); }
        catch (Exception ex) when (ex is IOException or ArgumentException or CryptographicException or
            System.Net.NetworkInformation.NetworkInformationException)
        { if (!closed) main.ToastMessage(ex.Message); }
    }

    private async Task Reconnect(RememberedDevice selected)
    {
        if (SessionBusy) { main.ToastMessage("请先结束当前连接或配对。"); return; }
        Attempt? current=null;
        string? failure=null;
        bool posted=false;
        try
        {
            var target=known.Find(selected.Device.Mailbox)?.Device ??
                throw new IOException("此设备已被忘记，请重新配对。");
            StartKnownRelay();
            var relay=knownRelay ?? throw new IOException("历史设备信令尚未启动。");
            current=Begin(true);
            current.SavedDevice=target;
            current.SavedRequest=Guid.NewGuid();
            current.KnownExpires=DateTimeOffset.UtcNow.AddSeconds(95).ToUnixTimeMilliseconds();
            current.KnownReply=new(TaskCreationOptions.RunContinuationsAsynchronously);
            current.Lifetime.CancelAfter(TimeSpan.FromSeconds(95));
            var ct=current.Lifetime.Token;
            Progress($"正在联系「{target.Name}」…");
            await relay.WaitAsync(ct);
            var sdp=await current.Rtc.LocalDescriptionAsync(true,ct);
            await SendKnown(target,new(current.SavedRequest,"offer",current.KnownExpires,sdp),ct);
            posted=true;
            Progress($"等待「{target.Name}」接受重连…");
            var reply=await current.KnownReply.Task.WaitAsync(ct);
            if (reply.Kind=="deny") throw new IOException("对方拒绝了重连。");
            if (reply.Kind=="busy") throw new IOException("对方正有其他连接，请稍后再试。");
            if (reply.Kind!="answer" || reply.Sdp is null) throw new IOException("没有收到有效的重连应答。");
            Progress("正在恢复加密直连…");
            current.Rtc.RemoteDescription(reply.Sdp,false);
            await Connect(current,target.Name);
        }
        catch (TimeoutException) { failure="无法访问历史设备信令。请检查网络，或使用离线配对。"; }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { failure=Message(ex); }
        finally
        {
            if (current is not null)
            {
                await Finish(current,failure);
                if (posted && !closed && current.Canceled && current.SavedDevice is { } target)
                    _=TrySendKnown(target,new(current.SavedRequest,"cancel",current.KnownExpires));
            }
            else if (failure is not null && !closed) main.ToastMessage(failure);
        }
    }

    private void ReceiveKnown(KnownEnvelope envelope)
    {
        if (closed) return;
        try
        {
            if (known.Find(envelope.From) is not { } peer || known.Open(peer.Device,envelope) is not { } msg) return;
            if (msg.Kind!="offer")
            {
                if (attempt is not { SavedDevice: { } active } a ||
                    active.Mailbox!=peer.Device.Mailbox || a.SavedRequest!=msg.Id) return;
                if (msg.Kind=="cancel" && a.KnownReply is null) { Stop(); DismissDialog(); }
                else if (msg.Kind is "answer" or "busy" or "deny") a.KnownReply?.TrySetResult(msg);
                return;
            }
            var id=(envelope.From,msg.Id);
            long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var expired in seenKnown.Where(row=>row.Value<now).Select(row=>row.Key).ToArray()) seenKnown.Remove(expired);
            if (seenKnown.Count>=64 || !seenKnown.TryAdd(id,msg.Expires)) return;
            if (SessionBusy) { _=TrySendKnown(peer.Device,msg with {Kind="busy",Sdp=null}); return; }
            _=AcceptKnown(peer,msg);
        }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { }
    }

    private async Task AcceptKnown(RememberedDevice peer,KnownSignal offer)
    {
        Attempt? current=null;
        string? failure=null;
        bool answered=false;
        try
        {
            if (!peer.AutoConnect)
            {
                if (!main.IsVisible) main.Show();
                if (main.WindowState==WindowState.Minimized) main.WindowState=WindowState.Normal;
                main.Activate();
            }
            current=Begin(false,quiet:peer.AutoConnect);
            current.SavedDevice=peer.Device;
            current.SavedRequest=offer.Id;
            current.KnownExpires=offer.Expires;
            current.Lifetime.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0,offer.Expires-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
            var ct=current.Lifetime.Token;
            if (!peer.AutoConnect)
            {
                var approve=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                ShowApproval(peer.Device.Name,approve);
                if (!await approve.Task.WaitAsync(ct))
                {
                    DismissDialog();
                    return;
                }
            }
            if (!peer.AutoConnect) Progress($"正在与「{peer.Device.Name}」恢复加密直连…");
            current.Rtc.RemoteDescription(offer.Sdp!,true);
            string sdp=await current.Rtc.LocalDescriptionAsync(false,ct);
            await SendKnown(peer.Device,offer with {Kind="answer",Sdp=sdp},ct);
            answered=true;
            await Connect(current,peer.Device.Name);
        }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { failure=Message(ex); }
        finally
        {
            if (current is not null) await Finish(current,failure);
            if (!answered && !closed) _=TrySendKnown(peer.Device,offer with {Kind="deny",Sdp=null});
        }
    }

    private Task SendKnown(KnownDevice peer,KnownSignal msg,CancellationToken ct) =>
        (knownRelay ?? throw new IOException("历史设备信令未启动。")).SendAsync(peer.Mailbox,known.Seal(peer,msg),ct);

    private async Task TrySendKnown(KnownDevice peer,KnownSignal msg)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await SendKnown(peer,msg,timeout.Token); }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { }
    }
}
