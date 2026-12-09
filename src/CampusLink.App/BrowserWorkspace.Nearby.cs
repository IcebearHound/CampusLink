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

    private CancellationTokenSource? nearbyDiscovery;

    private void ShowNearbyFailure(string message)
    {
        var body=Present("nearby-failed","附近配对未完成",message,"radar");
        DialogButton(Actions(body),"重新搜索","radar",async ()=>await OpenNearby(),true);
    }

    internal async Task OpenNearby()
    {
        if (nearbyDiscovery is not null || attempt is not null) return;
        CancelRecovery();
        using var lifetime=new CancellationTokenSource(NearbyWindow);
        nearbyDiscovery=lifetime;
        var target=room;
        var body=Present("nearby","附近配对","让对方也打开附近配对，核对编号后即可请求连接。","radar",compact:true);
        var radar=new NearbyRadarView(body);
        var list=DeviceChoices("附近设备");
        body.Children.Add(list);
        var signals=ObservationChannel();
        var choice=new TaskCompletionSource<NearbyObservation[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions=Actions(body);
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        DialogButton(actions,"关闭","close",CloseDialog).IsCancel=true;
        var connect=DialogButton(actions,"请求连接","arrow",()=>{
            if (list.SelectedItem is DeviceChoiceItem { Tag:NearbyObservation[] value }) choice.TrySetResult(value);
        },true);
        connect.IsDefault=true;
        SetConnectEnabled(false);
        list.SelectionChanged+=(_,_)=>SetConnectEnabled(list.SelectedItem is not null && !choice.Task.IsCompleted);
        void SetConnectEnabled(bool enabled)
        {
            connect.IsEnabled=enabled;
            connect.SetResourceReference(FrameworkElement.StyleProperty,enabled ? "Primary" : "Control");
        }
        string? failure=null;
        try
        {
            var token=lifetime.Token;
            var networks=await Task.Run(NearbyNetworks,token);
            using var identity=await Task.Run(()=>new NearbyPairingIdentity());
            token.ThrowIfCancellationRequested();
            radar.SetCode(NearbyBeacon.Number(identity.Tag));
            using var radio=NearbyBluetooth.Scan(b=>signals.Writer.TryWrite(new(b.Tag,null,b)));
            var lan=networks.Length==0 ? Task.CompletedTask :
                NearbyDiscovery.ScanAsync(networks,b=>signals.Writer.TryWrite(new(b.Tag,b,null)),token);
            var sightings=new Dictionary<NearbyObservation,long>();
            var items=new Dictionary<uint,DeviceChoiceItem>();
            string advertise="正在开启可见性…";
            string? connecting=null;
            var incoming=WaitForNearby(networks,identity,line=>advertise=line,token);
            Task<NearbyPairingChannel>? outgoing=null;
            Task<NearbyPairingChannel>? winner=null;
            try
            {
                using var clock=NearbyClock(()=>{
                    for (int i=0;i<48 && signals.Reader.TryRead(out var seen);i++)
                        if (seen.Tag!=identity.Tag && (sightings.ContainsKey(seen) || sightings.Count<128))
                            sightings[seen]=Stopwatch.GetTimestamp();
                    foreach (var stale in sightings.Where(o=>Stopwatch.GetElapsedTime(o.Value)>TimeSpan.FromSeconds(7)).Select(o=>o.Key).ToArray())
                        sightings.Remove(stale);
                    var active=sightings.ToLookup(o=>o.Key.Tag);
                    foreach (var key in items.Keys.Where(k=>!active.Contains(k)).ToArray())
                    {
                        list.Items.Remove(items[key]);
                        items.Remove(key);
                    }
                    foreach (var group in active)
                    {
                        if (!items.TryGetValue(group.Key,out var item))
                        {
                            item=new DeviceChoiceItem("设备 "+NearbyBeacon.Number(group.Key),"","monitor");
                            items.Add(group.Key,item);
                            list.Items.Add(item);
                            NearbyRadarView.Reveal(item);
                        }
                        var routes=group.OrderByDescending(o=>o.Value).Select(o=>o.Key).ToArray();
                        var lanRoute=routes.Any(o=>o.Lan is not null);
                        var radioRoute=routes.Any(o=>o.Radio is not null);
                        item.Tag=routes;
                        item.SetDetail(lanRoute && radioRoute ? "蓝牙优先 · 局域网备用" : radioRoute ? "蓝牙" : "局域网");
                    }
                    Show(list,items.Count>0);
                    radar.Update(items.Count,advertise,connecting);
                });

                var closed=Task.Delay(Timeout.InfiniteTimeSpan,token);
                var first=await Task.WhenAny(incoming,choice.Task,closed);
                if (first==closed) token.ThrowIfCancellationRequested();
                if (first==choice.Task && !incoming.IsCompleted)
                {
                    var selected=await choice.Task;
                    SetConnectEnabled(false);
                    list.IsEnabled=false;
                    connecting="正在请求连接";
                    // Stagger crossed requests. The other computer can still accept
                    // an incoming request while its own dial is being prepared.
                    outgoing=DialNearby(networks,selected,identity.Tag>selected[0].Tag,label=>connecting=label,token);
                    winner=await Task.WhenAny(incoming,outgoing);
                    if (winner==incoming && !incoming.IsCompletedSuccessfully) winner=outgoing;
                    else if (winner==outgoing && !outgoing.IsCompletedSuccessfully && incoming.IsCompletedSuccessfully) winner=incoming;
                }
                else winner=incoming;
                using var link=await winner;
                lifetime.Cancel();
                await RunNearby(link,networks,winner==incoming,target);
            }
            finally
            {
                lifetime.Cancel();
                await StopNearbyDiscovery(lan);
                foreach (var other in new[]{incoming,outgoing})
                {
                    if (other is null || other==winner) continue;
                    try { (await other).Dispose(); }
                    catch (Exception ex) when (Expected(ex) || NearbyPairingChannel.IsLinkError(ex) || NearbyBluetooth.Unavailable(ex)) { }
                }
            }
        }
        catch (Exception ex) when (Expected(ex) || NearbyPairingChannel.IsLinkError(ex) || NearbyBluetooth.Unavailable(ex))
        {
            failure=ex is OperationCanceledException ? "搜索已结束。可以重新开启附近配对。" : Message(ex);
        }
        finally
        {
            nearbyDiscovery=null;
            if (!closed && failure is not null && dialog is not null) ShowNearbyFailure(failure);
        }
    }

    private static Channel<NearbyObservation> ObservationChannel() =>
        System.Threading.Channels.Channel.CreateBounded<NearbyObservation>(new BoundedChannelOptions(128)
        { SingleReader=true, FullMode=BoundedChannelFullMode.DropOldest });

    private async Task RunNearby(NearbyPairingChannel link, NearbySubnet[] networks, bool host, Room? target)
    {
        Attempt? current=null;
        string? failure=null;
        try
        {
            var active=Begin(host,nearby:true);
            current=active;
            current.Lifetime.CancelAfter(NearbyWindow);
            var token=current.Lifetime.Token;
            active.Target=target;
            bool preferLan=false;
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

    private static async Task<NearbyPairingChannel> WaitForNearby(NearbySubnet[] networks,NearbyPairingIdentity identity,
        Action<string> status,CancellationToken token)
    {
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
            status((announcing,bluetoothActive) switch
            {
                (true,true) => "蓝牙与局域网可见",
                (true,false) => "局域网可见",
                (false,true) => "蓝牙可见",
                _ => "正在开启可见性…"
            });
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

    private static async Task<NearbyPairingChannel> DialNearby(NearbySubnet[] networks,NearbyObservation[] selected,
        bool stagger,Action<string> status,CancellationToken token)
    {
        if (stagger) await Task.Delay(650,token);
        var lan=selected.Where(o=>o.Lan is not null).Select(o=>o.Lan!)
            .SelectMany(b=>networks.Where(n=>n.ContainsPeer(b.Address)).Select(n=>(Beacon:b, Network:n))).Take(3).ToArray();
        Exception? radioFailure=null;
        foreach (var route in NearbyDialOrder(selected.Any(o=>o.Radio is not null),lan.Length))
        {
            status(route is null ? "正在连接蓝牙" : radioFailure is null ? "正在连接局域网" : "蓝牙未接通 · 尝试局域网");
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            // An available LAN path makes a long Bluetooth stall unnecessary;
            // Bluetooth-only devices still get time for Classic discovery.
            deadline.CancelAfter(TimeSpan.FromSeconds(route is null ? (lan.Length==0 ? 35 : 12) : 4));
            try
            {
                if (route is null)
                    return await NearbyBluetooth.ConnectAsync(selected.First(o=>o.Radio is not null).Radio!,deadline.Token);
                var endpoint=lan[route.Value];
                return await NearbyPairingChannel.ConnectAsync(endpoint.Beacon,endpoint.Network,deadline.Token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (NearbyPairingChannel.IsLinkError(ex) || route is null && NearbyBluetooth.Unavailable(ex)))
            {
                if (route is null) radioFailure=ex;
            }
        }
        if (radioFailure is not null) throw new IOException(lan.Length==0
            ? "蓝牙连接未建立。请靠近对方，检查蓝牙权限，再试一次。"
            : "蓝牙与备用局域网均未连接。请靠近对方，或检查两台设备能否在同一局域网互通。",radioFailure);
        token.ThrowIfCancellationRequested();
        throw new IOException("局域网连接未建立。请确认两台设备可以互通，或打开蓝牙。");
    }

    internal static IEnumerable<int?> NearbyDialOrder(bool bluetooth, int lanRoutes)
    {
        if (bluetooth) yield return null;
        for (int i=0;i<lanRoutes;i++) yield return i;
    }

    internal static Task<bool> ShowNearbyVerification(DeviceRequestAlerts requests,string code,bool bluetooth,
        Action<bool> setLan,CancellationToken token,Action<Window> opened)
    {
        token.ThrowIfCancellationRequested();
        var window=requests.Create("核对配对验证码",out var body);
        DeviceRequestAlerts.Detail(body,"请直接核对两台电脑屏幕上的验证码。只有一致时，两边才确认。");
        NearbyNumber(body,code);
        var preference=new CheckBox {Content="改用局域网传输（双方均需勾选）",IsChecked=false,Margin=new(0,3,0,3)};
        if (bluetooth)
        {
            body.Children.Add(preference);
            Caption(body,"默认使用蓝牙。双方都勾选且局域网可达时才切换。");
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
