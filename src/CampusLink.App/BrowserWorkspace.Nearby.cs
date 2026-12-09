using CampusLink.Core;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Windows.Automation;
using System.Windows.Threading;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private static readonly TimeSpan NearbyWindow=TimeSpan.FromMinutes(2);

    internal void ShowNearbyOptions(string? failure=null)
    {
        var body=Present("nearby","附近配对","两台 Windows 电脑接入同一 Wi-Fi 或热点。无需外网，也不用传配对码。","link");
        var actions=Actions(body);
        DialogButton(actions,"查找设备","history",async ()=>await RunNearby(false),true);
        DialogButton(actions,"让对方找到我","monitor",async ()=>await RunNearby(true));
        Caption(body,"一台选择让对方找到我，另一台选择查找设备。打开蓝牙也能辅助发现。");
        DialogButton(Actions(body),"改用离线链接","link",async ()=>await ManualOffer())
            .SetResourceReference(FrameworkElement.StyleProperty,"Quiet");
        if (failure is not null) Feedback(failure,true);
    }

    private async Task RunNearby(bool host)
    {
        Attempt? current=null;
        string? failure=null;
        try
        {
            current=Begin(host,nearby:true);
            current.Lifetime.CancelAfter(NearbyWindow);
            var token=current.Lifetime.Token;
            var networks=await Task.Run(NearbySubnet.Available,token);
            token.ThrowIfCancellationRequested();
            if (networks.Length==0)
                throw new IOException("未找到可用的 IPv4 局域网。请让两台电脑接入同一 Wi-Fi 或热点后重试。");
            using var link=host ? await WaitForNearby(networks,token) : await FindNearby(networks,token);
            current.Lifetime.CancelAfter(NearbyWindow);
            Window? verification = null;
            try
            {
                if (!await link.ConfirmAsync((code, ct) => CheckNearbyCode(code,ct,window=>verification=window),token))
                    throw new IOException("连接未获双方确认。请重新查找，并先核对两台屏幕上的验证码。");
            }
            finally { if (verification?.IsVisible == true) verification.Close(); }

            Progress("正在建立局域网加密直连…");
            string name=BrowserInvitation.NameFor(device.Text);
            NearbyDescription peer;
            if (host)
            {
                await link.SendAsync(new(name,await current.Rtc.LocalDescriptionAsync(true,token)),token);
                peer=await link.ReceiveAsync(token);
                current.Rtc.RemoteDescription(peer.Sdp,false);
            }
            else
            {
                peer=await link.ReceiveAsync(token);
                current.Rtc.RemoteDescription(peer.Sdp,true);
                await link.SendAsync(new(name,await current.Rtc.LocalDescriptionAsync(false,token)),token);
            }
            await Connect(current,peer.Name);
        }
        catch (Exception ex) when (Expected(ex) || ex is SocketException or AuthenticationException or NetworkInformationException or CryptographicException)
        {
            failure=ex switch
            {
                OperationCanceledException => "附近配对已超时，请保持两台电脑的配对弹窗打开后重试。",
                SocketException or AuthenticationException or EndOfStreamException =>
                    "无法连接附近的设备。确认两台电脑在同一 Wi-Fi 或热点、没有终端隔离，并按网络策略检查防火墙后重试。",
                NetworkInformationException => "无法读取本机局域网。请重连 Wi-Fi 后重试。",
                CryptographicException => "无法创建附近配对的加密连接，请重试。",
                _ => Message(ex)
            };
        }
        finally
        {
            if (current is not null) await Finish(current,failure);
            else if (!closed && failure is not null) Feedback(failure,true);
        }
    }

    private async Task<NearbyPairingChannel> WaitForNearby(NearbySubnet[] networks,CancellationToken token)
    {
        using var host=await Task.Run(()=>new NearbyPairingHost(networks),token);
        token.ThrowIfCancellationRequested();
        NearbyBeacon Route(NearbySubnet n) => new(n.Local,host.Port,host.Tag);
        var beacon=Route(networks[0]);
        using var broadcasts=CancellationTokenSource.CreateLinkedTokenSource(token);
        using var radio=NearbyBluetooth.Publish(beacon);
        var attempts=networks.Select(n=>NearbyDiscovery.AnnounceAsync(n,Route(n),broadcasts.Token)).ToArray();
        var body=Present("nearby-host","等待附近的电脑","让对方打开「附近配对 → 查找设备」，选择下面的设备编号。","monitor");
        NearbyNumber(body,beacon.DeviceNumber);
        var sources=NearbyHint(body);
        try
        {
            using var clock=NearbyClock(() =>
            {
                bool lan=attempts.Any(t=>!t.IsCompleted);
                sources.Text=(lan,radio?.Active==true) switch
                {
                    (true,true) => "局域网和蓝牙发现已开启。",
                    (true,false) => "正在局域网广播。蓝牙不可用时仍能配对。",
                    (false,true) => "局域网广播不可用。对方可尝试通过蓝牙发现。",
                    _ => "无法广播。请检查网络或改用离线链接。"
                };
            });
            return await host.AcceptAsync(token);
        }
        finally
        {
            broadcasts.Cancel();
            foreach (var task in attempts) await StopNearbyDiscovery(task);
        }
    }

    private sealed record NearbyObservation(NearbyBeacon Beacon,bool Bluetooth,long Seen);
    private sealed record NearbySelection(NearbyBeacon Beacon,NearbySubnet Network);

    private async Task<NearbyPairingChannel> FindNearby(NearbySubnet[] networks,CancellationToken token)
    {
        // Observations arrive on socket/WinRT threads. Bound the queue and coalesce repeats on the dispatcher.
        var signals=System.Threading.Channels.Channel.CreateBounded<NearbyObservation>(new BoundedChannelOptions(48)
        { SingleReader=true, FullMode=BoundedChannelFullMode.DropOldest });
        void Found(NearbyBeacon beacon,bool bluetooth)
        {
            if (networks.Any(n=>n.ContainsPeer(beacon.Address)))
                signals.Writer.TryWrite(new(beacon,bluetooth,Stopwatch.GetTimestamp()));
        }

        NearbySelection[] selected;
        using (var discovery=CancellationTokenSource.CreateLinkedTokenSource(token))
        using (var radio=NearbyBluetooth.Scan(b=>Found(b,true)))
        {
            var lan=NearbyDiscovery.ScanAsync(networks,b=>Found(b,false),discovery.Token);
            var body=Present("nearby-scan","查找附近的电脑","请对方打开「附近配对 → 让对方找到我」，再选择相同的设备编号。","history");
            var sources=NearbyHint(body);
            var list=DeviceChoices("附近设备");
            list.Visibility=Visibility.Collapsed;
            body.Children.Add(list);
            var choice=new TaskCompletionSource<NearbySelection[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connect=DialogButton(Actions(body),"请求连接","arrow",()=>
            {
                if (list.SelectedItem is not ListBoxItem { Tag:NearbySelection[] value }) return;
                choice.TrySetResult(value);
            },true);
            connect.IsEnabled=false;
            connect.IsDefault=true;
            list.SelectionChanged+=(_,_)=>connect.IsEnabled=list.SelectedItem is not null;

            var sightings=new Dictionary<(NearbyBeacon Beacon,bool Bluetooth),NearbyObservation>();
            var items=new Dictionary<uint,DeviceChoiceItem>();
            try
            {
                using var clock=NearbyClock(() =>
                {
                    for (int i=0;i<48 && signals.Reader.TryRead(out var seen);i++)
                    {
                        var key=(seen.Beacon,seen.Bluetooth);
                        if (sightings.ContainsKey(key) || sightings.Count<32)
                            sightings[key]=seen;
                    }
                    foreach (var stale in sightings.Where(p=>Stopwatch.GetElapsedTime(p.Value.Seen)>TimeSpan.FromSeconds(7)).Select(p=>p.Key).ToArray())
                        sightings.Remove(stale);
                    var active=sightings.Values.ToLookup(o=>o.Beacon.Tag);
                    foreach (var key in items.Keys.Where(k=>!active.Contains(k)).ToArray())
                    {
                        list.Items.Remove(items[key]);
                        items.Remove(key);
                    }
                    foreach (var group in active)
                    {
                        var routes=group.OrderBy(o=>o.Bluetooth).ThenByDescending(o=>o.Seen)
                            .Select(o=>o.Beacon).Distinct()
                            .SelectMany(b=>networks.Where(n=>n.ContainsPeer(b.Address)).Select(n=>new NearbySelection(b,n)))
                            .Take(3).ToArray();
                        bool bluetooth=group.Any(o=>o.Bluetooth), local=group.Any(o=>!o.Bluetooth);
                        string methods=bluetooth && local ? "局域网 + 蓝牙" : bluetooth ? "蓝牙" : "局域网";
                        if (!items.TryGetValue(group.Key,out var item))
                        {
                            item=new DeviceChoiceItem($"设备 {routes[0].Beacon.DeviceNumber}",methods,"monitor");
                            items.Add(group.Key,item);
                            list.Items.Add(item);
                        }
                        else item.SetDetail(methods);
                        item.Tag=routes;
                    }
                    Show(list,items.Count>0);
                    sources.Text=items.Count>0 ? $"找到 {items.Count} 台设备" :
                        lan.IsCompleted && radio?.Active!=true ? "无法启动发现。请检查防火墙、开启蓝牙，或改用离线链接。" :
                        radio?.Active==true ? "正在通过局域网和蓝牙查找…" : "正在通过局域网查找…";
                });
                selected=await choice.Task.WaitAsync(token);
            }
            finally
            {
                discovery.Cancel();
                await StopNearbyDiscovery(lan);
            }
        }

        Progress("正在联系附近的电脑…");
        foreach (var route in selected)
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try { return await NearbyPairingChannel.ConnectAsync(route.Beacon,route.Network,deadline.Token); }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is OperationCanceledException or SocketException or IOException or AuthenticationException) { }
        }
        throw new IOException("对方未响应。请确认其窗口仍打开，且所在网络允许设备互通。");
    }

    private Task<bool> CheckNearbyCode(string code,CancellationToken token,Action<Window> opened)
    {
        token.ThrowIfCancellationRequested();
        Progress("收到附近配对请求，请在请求弹窗中核对验证码。");
        var window=main.Requests.Create("核对配对验证码",out var body);
        DeviceRequestAlerts.Detail(body,"请直接查看另一台电脑的屏幕。只有两台电脑显示相同验证码时，才在两边确认。");
        NearbyNumber(body,code);
        var hint=NearbyHint(body);
        var decision=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions=DeviceRequestAlerts.Actions(body);
        DeviceRequestAlerts.Button(actions,"不一致，拒绝",()=>decision.TrySetResult(false));
        DeviceRequestAlerts.Button(actions,"一致，允许连接",()=>
        {
            actions.IsEnabled=false;
            hint.Text="已确认，等待对方确认…";
            decision.TrySetResult(true);
        },primary:true);
        window.Closing+=(_, e)=>
        {
            if (!token.IsCancellationRequested && decision.Task.IsCompletedSuccessfully && decision.Task.Result)
            {
                // Keep the code available to the other device until its decision arrives.
                e.Cancel=true;
                window.WindowState=WindowState.Minimized;
            }
        };
        window.Closed+=(_,_)=>decision.TrySetResult(false);
        opened(window);
        main.Requests.Show(window);
        return decision.Task.WaitAsync(token);
    }

    private static async Task StopNearbyDiscovery(Task task)
    {
        try { await task; }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
    }

    private static TextBlock NearbyHint(Panel panel)
    {
        var hint=new TextBlock { TextWrapping=TextWrapping.Wrap,Margin=new(0,3,0,0) };
        hint.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        AutomationProperties.SetLiveSetting(hint,AutomationLiveSetting.Polite);
        panel.Children.Add(hint);
        return hint;
    }

    private static void NearbyNumber(Panel panel,string value)
    {
        var number=new TextBlock { Text=value,FontFamily=new("Consolas"),FontSize=33,
            FontWeight=FontWeights.SemiBold,HorizontalAlignment=HorizontalAlignment.Center,Margin=new(0,6,0,11) };
        number.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
        var surface=new Border { Child=number,Padding=new(14,6,14,4),CornerRadius=new(9),Margin=new(0,0,0,7) };
        surface.SetResourceReference(Border.BackgroundProperty,"Tint");
        panel.Children.Add(surface);
    }

    private static IDisposable NearbyClock(Action paint)
    {
        var timer=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(500) };
        timer.Tick+=(_,_)=>paint();
        paint();
        timer.Start();
        return new TimerScope(timer);
    }

    private sealed class TimerScope(DispatcherTimer timer) : IDisposable
    {
        public void Dispose()=>timer.Stop();
    }
}
