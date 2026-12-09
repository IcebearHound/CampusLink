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
        var body=Present("nearby","附近配对","用蓝牙或可互通的局域网配对。蓝牙配对不要求两台电脑连接同一 Wi-Fi。","link");
        var actions=Actions(body);
        DialogButton(actions,"查找设备","history",async ()=>await RunNearby(false),true);
        DialogButton(actions,"让对方找到我","monitor",async ()=>await RunNearby(true));
        Caption(body,"一台等待，另一台查找。无需外网，也不用分享邀请。");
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
            var active=Begin(host,nearby:true);
            current=active;
            current.Lifetime.CancelAfter(NearbyWindow);
            var token=current.Lifetime.Token;
            var networks=await Task.Run(NearbyNetworks,token);
            token.ThrowIfCancellationRequested();
            using var link=host ? await WaitForNearby(networks,token) : await FindNearby(networks,token);
            current.Lifetime.CancelAfter(NearbyWindow);
            bool preferLan=true;
            Window? verification = null;
            try
            {
                if (!await link.ConfirmAsync((code,ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    Progress("收到附近配对请求，请在请求弹窗中核对验证码。");
                    return ShowNearbyVerification(main.Requests,code,link.Bluetooth,prefer=>preferLan=prefer,
                        ct,window=>verification=window);
                },token))
                    throw new IOException("连接未获双方确认。请重新查找，并先核对两台屏幕上的验证码。");
            }
            finally { if (verification?.IsVisible == true) verification.Close(); }

            string name=BrowserInvitation.NameFor(device.Text);
            if (link.Bluetooth)
            {
                Progress("正在建立蓝牙加密连接…");
                var preference=new NearbyBluetoothSession.Preference(name,preferLan,
                    preferLan ? networks.Take(32).Select(n=>n.Local.ToString()).ToArray() : null);
                var peer=await NearbyBluetoothSession.ExchangePreferenceAsync(link,preference,token);
                if (preferLan && peer.PreferLan)
                {
                    Progress("正在检查局域网传输路径…");
                    if (await NearbyBluetoothSession.TryLanAsync(link,host,()=>active.Rtc,networks,peer,token))
                    {
                        await Connect(active,peer.Name);
                        return;
                    }
                    active.DisposeRtc();
                }
                Progress("正在连接蓝牙传输…");
                await Connect(active,peer.Name,bluetooth:link.TakeBluetoothTransport());
                return;
            }

            Progress("正在建立局域网加密直连…");
            NearbyDescription description;
            if (host)
            {
                await link.SendAsync(new(name,await active.Rtc.LocalDescriptionAsync(true,token)),token);
                description=await link.ReceiveAsync(token);
                active.Rtc.RemoteDescription(description.Sdp,false);
            }
            else
            {
                description=await link.ReceiveAsync(token);
                active.Rtc.RemoteDescription(description.Sdp,true);
                await link.SendAsync(new(name,await active.Rtc.LocalDescriptionAsync(false,token)),token);
            }
            await Connect(active,description.Name);
        }
        catch (Exception ex) when (Expected(ex) || ex is SocketException or AuthenticationException or CryptographicException)
        {
            failure=ex switch
            {
                OperationCanceledException => "附近配对已超时，请保持两台电脑的配对窗口打开后重试。",
                SocketException or AuthenticationException or EndOfStreamException =>
                    "附近连接已中断。用蓝牙时请靠近两台电脑；用局域网时请确认设备之间能互通。",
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

    private static NearbySubnet[] NearbyNetworks()
    {
        try { return NearbySubnet.Available(); }
        catch (NetworkInformationException) { return []; } // Bluetooth does not require an IP adapter.
    }

    private async Task<NearbyPairingChannel> WaitForNearby(NearbySubnet[] networks,CancellationToken token)
    {
        using var identity=await Task.Run(()=>new NearbyPairingIdentity(),CancellationToken.None);
        token.ThrowIfCancellationRequested();
        var body=Present("nearby-host","等待附近的电脑","让对方打开「附近配对 → 查找设备」，选择下面的设备编号。","monitor");
        NearbyNumber(body,NearbyBeacon.Number(identity.Tag));
        var sources=NearbyHint(body);
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
        var listen=lifetime.Token;
        int radio=0;
        Task[] broadcasts=[];
        var lan=ListenLan();
        var bluetooth=ListenBluetooth();
        List<Task<NearbyPairingChannel?>> pending=[lan,bluetooth];
        Task<NearbyPairingChannel?>? winner=null;
        using var clock=NearbyClock(() =>
        {
            bool announcing=broadcasts.Any(t=>!t.IsCompleted);
            bool bluetoothActive=Volatile.Read(ref radio)==1;
            sources.Text=(announcing,bluetoothActive) switch
            {
                (true,true) => "局域网和蓝牙发现已开启。",
                (true,false) => "正在局域网广播。蓝牙未开启或仍在启动。",
                (false,true) => "正在通过蓝牙等待连接，不需要 Wi-Fi。",
                _ => "正在启动附近发现…"
            };
        });
        try
        {
            while (pending.Count>0)
            {
                var first=await Task.WhenAny(pending);
                pending.Remove(first);
                if (await first is not { } connected) continue;
                winner=first;
                return connected;
            }
            throw new IOException("无法开启附近配对。请打开蓝牙或接入局域网后重试。");
        }
        finally
        {
            lifetime.Cancel();
            foreach (var task in new[]{lan,bluetooth})
            {
                if (task==winner) continue;
                try { (await task)?.Dispose(); }
                catch (OperationCanceledException) when (listen.IsCancellationRequested) { }
            }
        }

        async Task<NearbyPairingChannel?> ListenLan()
        {
            if (networks.Length==0) return null;
            try
            {
                using var host=new NearbyPairingHost(networks,IPAddress.Any,identity);
                using var stop=CancellationTokenSource.CreateLinkedTokenSource(listen);
                broadcasts=networks.Select(n=>NearbyDiscovery.AnnounceAsync(n,new(n.Local,host.Port,host.Tag),stop.Token)).ToArray();
                try
                {
                    var accept=host.AcceptAsync(stop.Token);
                    var advertising=Task.WhenAll(broadcasts);
                    if (await Task.WhenAny(accept,advertising)==accept) return await accept;
                    stop.Cancel();
                    try { (await accept).Dispose(); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    return null;
                }
                finally
                {
                    stop.Cancel();
                    foreach (var task in broadcasts) await StopNearbyDiscovery(task);
                }
            }
            catch (SocketException) { return null; }
        }

        async Task<NearbyPairingChannel?> ListenBluetooth()
        {
            try { return await NearbyBluetooth.ListenAsync(identity,available=>Volatile.Write(ref radio,available?1:0),listen); }
            catch (Exception ex) when (NearbyBluetooth.Unavailable(ex) || ex is IOException)
            { return null; }
        }
    }

    private sealed record NearbyObservation(uint Tag,NearbyBeacon? Lan,NearbyBluetooth.Route? Radio);

    private async Task<NearbyPairingChannel> FindNearby(NearbySubnet[] networks,CancellationToken token)
    {
        var signals=System.Threading.Channels.Channel.CreateBounded<NearbyObservation>(new BoundedChannelOptions(48)
        { SingleReader=true, FullMode=BoundedChannelFullMode.DropOldest });
        NearbyObservation[] selected;
        using (var discovery=CancellationTokenSource.CreateLinkedTokenSource(token))
        using (var radio=NearbyBluetooth.Scan(b=>signals.Writer.TryWrite(new(b.Tag,null,b))))
        {
            var lan=networks.Length==0 ? Task.CompletedTask :
                NearbyDiscovery.ScanAsync(networks,b=>signals.Writer.TryWrite(new(b.Tag,b,null)),discovery.Token);
            var body=Present("nearby-scan","查找附近的电脑","选择与对方屏幕相同的编号。若显示两条连接方式，任选一条即可。","history");
            var sources=NearbyHint(body);
            var list=DeviceChoices("附近设备");
            list.Visibility=Visibility.Collapsed;
            body.Children.Add(list);
            var choice=new TaskCompletionSource<NearbyObservation[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connect=DialogButton(Actions(body),"请求连接","arrow",()=>
            {
                if (list.SelectedItem is ListBoxItem { Tag:NearbyObservation[] value }) choice.TrySetResult(value);
            },true);
            connect.IsEnabled=false;
            connect.IsDefault=true;
            list.SelectionChanged+=(_,_)=>connect.IsEnabled=list.SelectedItem is not null;

            var sightings=new Dictionary<NearbyObservation,long>();
            var items=new Dictionary<(uint,bool),DeviceChoiceItem>();
            try
            {
                using var clock=NearbyClock(() =>
                {
                    for (int i=0;i<48 && signals.Reader.TryRead(out var seen);i++)
                        if (sightings.ContainsKey(seen) || sightings.Count<32)
                            sightings[seen]=Stopwatch.GetTimestamp();
                    foreach (var stale in sightings.Where(p=>Stopwatch.GetElapsedTime(p.Value)>TimeSpan.FromSeconds(7)).Select(p=>p.Key).ToArray())
                        sightings.Remove(stale);
                    var active=sightings.ToLookup(o=>(o.Key.Tag,o.Key.Radio is not null));
                    foreach (var key in items.Keys.Where(k=>!active.Contains(k)).ToArray())
                    {
                        list.Items.Remove(items[key]);
                        items.Remove(key);
                    }
                    foreach (var group in active.OrderBy(g=>g.Key.Item2))
                    {
                        if (!items.TryGetValue(group.Key,out var item))
                        {
                            string method=group.Key.Item2 ? "蓝牙" : "局域网";
                            string title=$"设备 {NearbyBeacon.Number(group.Key.Tag)}";
                            item=new DeviceChoiceItem(title,method,group.Key.Item2 ? "monitor" : "link");
                            AutomationProperties.SetName(item,$"{title}，{method}");
                            items.Add(group.Key,item);
                            list.Items.Add(item);
                        }
                        item.Tag=group.OrderByDescending(s=>s.Value).Take(3).Select(s=>s.Key).ToArray();
                    }
                    Show(list,items.Count>0);
                    sources.Text=items.Count>0 ? $"找到 {items.Keys.Select(k=>k.Item1).Distinct().Count()} 台设备" :
                        (!lan.IsCompleted,radio?.Active==true) switch
                        {
                            (true,true) => "正在通过局域网和蓝牙查找…",
                            (true,false) => "正在通过局域网查找…",
                            (false,true) => "正在通过蓝牙查找…",
                            _ => "没有可用的发现方式。请打开蓝牙或接入局域网。"
                        };
                });
                selected=await choice.Task.WaitAsync(token);
            }
            finally
            {
                discovery.Cancel();
                await StopNearbyDiscovery(lan);
            }
        }

        if (selected[0].Radio is { } bluetooth)
        {
            Progress("正在通过蓝牙连接附近的电脑…");
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(35));
            try { return await NearbyBluetooth.ConnectAsync(bluetooth,deadline.Token); }
            catch (Exception ex) when (!token.IsCancellationRequested && (NearbyPairingChannel.IsLinkError(ex) || NearbyBluetooth.Unavailable(ex)))
            { throw new IOException("蓝牙连接未建立。请靠近对方、检查 Windows 蓝牙权限，再重新查找。",ex); }
        }

        Progress("正在通过局域网连接附近的电脑…");
        foreach (var route in selected.Select(o=>o.Lan!)
            .SelectMany(b=>networks.Where(n=>n.ContainsPeer(b.Address)).Select(n=>(Beacon:b, Network:n))).Take(3))
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try { return await NearbyPairingChannel.ConnectAsync(route.Beacon,route.Network,deadline.Token); }
            catch (Exception ex) when (!token.IsCancellationRequested && NearbyPairingChannel.IsLinkError(ex)) { }
        }
        token.ThrowIfCancellationRequested();
        throw new IOException("局域网连接未建立。请确认设备之间能互通，或重新查找并选择蓝牙。");
    }

    internal static Task<bool> ShowNearbyVerification(DeviceRequestAlerts requests,string code,bool bluetooth,
        Action<bool> setLan,CancellationToken token,Action<Window> opened)
    {
        token.ThrowIfCancellationRequested();
        var window=requests.Create("核对配对验证码",out var body);
        DeviceRequestAlerts.Detail(body,"请直接核对两台电脑屏幕上的验证码。只有一致时，两边才确认。");
        NearbyNumber(body,code);
        var preference=new CheckBox {Content="优先通过可互通的局域网传输",IsChecked=true,Margin=new(0,3,0,3)};
        if (bluetooth)
        {
            body.Children.Add(preference);
            Caption(body,"两台都勾选且局域网直连成功时才使用局域网，否则使用蓝牙传输。");
        }
        var hint=NearbyHint(body);
        var decision=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions=DeviceRequestAlerts.Actions(body);
        DeviceRequestAlerts.Button(actions,"不一致，拒绝",()=>decision.TrySetResult(false));
        DeviceRequestAlerts.Button(actions,"一致，允许连接",()=>
        {
            setLan(preference.IsChecked==true);
            preference.IsEnabled=false;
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
        requests.Show(window);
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
