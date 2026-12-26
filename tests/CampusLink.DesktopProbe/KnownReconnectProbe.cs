using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CampusLink.App;
using CampusLink.Core;

internal static class KnownReconnectProbe
{
    private sealed class FixtureApp(Uri service,string? preview,string scenario) : App
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            try
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(100));
                if (scenario=="--saved-link") await ExerciseSavedLinkAsync(preview,timeout.Token);
                else if (scenario=="--group-relay") await ExerciseGroupRelayAsync(service,timeout.Token);
                else if (scenario=="--known-signal-guidance") await ExerciseSignalGuidanceAsync(service,preview,timeout.Token);
                else await ExerciseAsync(service,preview,scenario,timeout.Token);
                Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
        }
    }

    internal static int Run(string[] args)
    {
        var app=new FixtureApp(new Uri(args.ElementAtOrDefault(1) ?? "http://127.0.0.1:43137"),args.ElementAtOrDefault(2),
            args[0])
            {ShutdownMode=ShutdownMode.OnExplicitShutdown};
        foreach (string resource in new[] { "Palettes/Light.xaml","Theme.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new($"pack://application:,,,/CampusLink;component/{resource}")});
        return app.Run();
    }

    private static async Task ExerciseSavedLinkAsync(string? preview,CancellationToken token)
    {
        var root=Directory.CreateTempSubdirectory("campuslink-saved-link-");
        string address=NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n=>n.GetIPProperties().UnicastAddresses).Select(n=>n.Address).First(KnownDirectRoute.Usable).ToString();
        using var a=new KnownDirectSignal(0);
        using var b=new KnownDirectSignal(0);
        var profiles=new[] {"电脑甲","电脑乙"}.Select(name=>new Profile(Path.Combine(root.FullName,name))).ToArray();
        var stores=profiles.Select(p=>new KnownDevicesStore(p.Root)).ToArray();
        int[] ports=[a.Port,b.Port];
        var ids=stores.Select((s,i)=>
        {
            s.SaveDirectPort(ports[i]);
            return s.Advertise(Path.GetFileName(profiles[i].Root),new([address],ports[i])) with { Networks=[] };
        }).ToArray();
        a.Dispose(); b.Dispose();
        for (int i=0;i<2;i++)
        {
            var other=ids[1-i];
            // An in-place upgrade starts with a profile saved before incremental ICE.
            stores[i].Remember(other with { TrickleReconnect=false });
            var settings=profiles[i].Settings;
            settings.DeviceName=ids[i].Name;
            settings.WorkbenchGroups=[new(Guid.NewGuid(),"测试",[new(other.Name,DateTimeOffset.Now,other.Mailbox)],Trusted:true)];
            settings.FirstRunGuideCompleted=true;
            settings.ShowWorkspaceInThisPc=false;
            settings.AutoCheckUpdates=false;
            profiles[i].Save();
        }
        var offline=new Uri("http://127.0.0.1:1/");
        var windows=profiles.Select(p=>new MainWindow(new RelayState(p),offline) { ShowActivated=false,ShowInTaskbar=false }).ToArray();
        var peers=windows.Select(w=>Field<BrowserWorkspace>(w,"browser")).ToArray();
        var watch=Stopwatch.StartNew();
        try
        {
            await Connected("two saved devices, no pairing service");
            await Until(()=>peers.All(p=>Field<KnownDevicesStore>(p,"known").Devices.Single().Device is
                { TrickleReconnect:true,Direct:{ } route } &&
                route.Addresses.Contains(address)),token,"addresses refreshed");
            await Task.Delay(250,token);
            var original=peers.Select(p=>p.FileConnection).ToArray();
            var engines=peers.Select(ConnectedEngine).ToArray();
            watch.Restart();
            foreach (var engine in engines) engine.Disconnect();
            await Connected("unexpected loss with mutual trust",original);
            await Task.Delay(200,token);

            // The ordinary crossed-offer winner now has a stale route. Only the
            // other side's socket works; choosing by mailbox alone can loop forever.
            using var obsolete=new KnownDirectSignal(0);
            using var listen=CancellationTokenSource.CreateLinkedTokenSource(token);
            var listening=obsolete.ListenAsync(_=>{},listen.Token);
            int winner=string.CompareOrdinal(ids[0].Mailbox,ids[1].Mailbox)<0 ? 0 : 1;
            Field<KnownDevicesStore>(peers[winner],"known").Remember(ids[1-winner] with { Direct=new([address],obsolete.Port) });
            var before=peers.Select(p=>p.FileConnection).ToArray();
            var live=peers.Select(ConnectedEngine).ToArray();
            watch.Restart();
            foreach (var engine in live) engine.Disconnect();
            await Connected("crossed recovery with only the losing direction reachable",before);
            listen.Cancel();
            await listening;
            await Task.Delay(200,token);
            peers[0].Stop();
            await Until(()=>windows.All(w=>!w.DeviceConnected && w.SavedGroups.Single().Pairings is [{Paused:true}]),
                token,"intentional disconnect paused both peers");

            // The initiator moved networks. Only the receiver's address is still usable.
            // The TCP connection carrying the invitation is the only possible return path.
            Field<KnownDevicesStore>(peers[1],"known").Remember(ids[0] with { Direct=null });
            windows[0].Show();
            SwitchToDevices(windows[0]);
            var indicator=(TextBlock)windows[0].FindName("TitleDeviceStatus");
            watch.Restart();
            var manual=peers[0].OpenQuickDevice(ids[1].Mailbox);
            var prompt=await Dialog(windows[1],"允许连接",token);
            await Until(()=>Elements<TextBlock>(windows[0]).Any(b=>b.IsVisible && b.Text=="等待对方确认"),
                token,"receipt visible in the device list");
            if (windows[0].DeviceConnected || indicator.Text!="设备 · 连接中" ||
                !Elements<Button>(windows[0]).Any(b=>b.IsVisible && !b.IsEnabled && AutomationProperties.GetName(b).StartsWith("重连：")))
                throw new IOException("A pending request must not appear offline, ready, or clickable again.");
            if (preview is not null) Capture(windows[0],preview);
            Click(prompt,"允许连接");
            await Connected("manual reconnect with no reverse route");
            await manual.WaitAsync(token);
            if (indicator.Text!="设备 · 已连接" || windows.Any(w=>w.HasMultipleRecipients || w.Requests.Count!=0))
                throw new IOException("Expected one connection with no repeated prompts.");
            var members=Field<StackPanel>(peers[0],"roomMembers");
            if (windows[0].SavedGroups.Single().Pairings is not [{ Name:var name }] ||
                !Elements<TextBlock>(members).Any(b=>b.IsVisible && b.Text==name) ||
                !Elements<TextBlock>(members).Any(b=>b.IsVisible && b.Text.StartsWith("已连接")) ||
                !Elements<Button>(members).Any(b=>b.IsVisible && b.IsEnabled && AutomationProperties.GetName(b)=="断开连接："+name))
                throw new IOException("The connected device disappeared from the device list.");
            if (preview is not null)
            {
                Capture(windows[0],Path.ChangeExtension(preview,".connected.png"));
                Field<StackPanel>(peers[0],"knownList").BringIntoView();
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Capture(windows[0],Path.ChangeExtension(preview,".history.png"));
                windows[0].ShowWorkspaceAfterPairing();
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Capture(windows[0],Path.ChangeExtension(preview,".workbench.png"));
                SwitchToDevices(windows[0]);
            }

            // The right peer still allows the left one to call back; the reverse
            // permission has been revoked. Only the granted direction may recover.
            await Until(()=>Field<KnownDevicesStore>(peers[1],"known").Devices.Single().Device.Direct is not null,
                token,"profile exchange after manual consent");
            var history=Field<StackPanel>(peers[0],"knownList");
            await Until(()=>Elements<TextBlock>(history).Any(b=>b.IsVisible && b.Text=="已连接"),
                token,"restored link visible in pairing history");
            var trust=Elements<CheckBox>(history).Single(b=>AutomationProperties.GetName(b)=="信任设备组 测试");
            trust.IsChecked=false;
            trust.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(250,token);
            var authorized=peers.Select(p=>p.FileConnection).ToArray();
            watch.Restart();
            ConnectedEngine(peers[0]).Disconnect();
            await Connected("one-sided recovery after a single endpoint drops",authorized);
            if (windows[0].SavedGroups.Single().Trusted || windows.Any(w=>w.HasMultipleRecipients || w.Requests.Count!=0))
                throw new IOException("Calling back must not grant inbound trust or request it again.");

            // Simultaneous manual callers must also be able to use the sole working
            // socket, without bypassing the receiver's normal confirmation.
            peers[0].Stop();
            await Until(()=>windows.All(w=>!w.DeviceConnected && w.SavedGroups.Single().Pairings is [{Paused:true}]),
                token,"pause before crossing manual requests");
            using var silent=new KnownDirectSignal(0);
            Field<KnownDevicesStore>(peers[winner],"known").Remember(ids[1-winner] with { Direct=new([address],silent.Port) });
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            watch.Restart();
            var callers=peers.Select((peer,i)=>peer.OpenQuickDevice(ids[1-i].Mailbox)).ToArray();
            var consent=await Dialog(windows[winner],"允许连接",limit.Token);
            if (windows.Sum(w=>w.Requests.Count)!=1 || callers.Any(c=>c.IsCompleted))
                throw new IOException("Crossed local requests must wait for a single approval.");
            Click(consent,"允许连接");
            await Task.WhenAll(callers).WaitAsync(limit.Token);
            await Connected("crossed manual callers with only one reachable address");
        }
        finally
        {
            foreach (var peer in peers) peer.Dispose();
            foreach (var window in windows) window.Hide();
        }
        await StopRetryAsync(new Profile(Path.Combine(root.FullName,"stop")),stores[1],ids[1],address,offline,token);

        async Task Connected(string scenario,object?[]? stale=null)
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            await Until(()=>peers.All(p=>p.FileConnection is { } file && stale?.Contains(file)!=true && p.DesktopAvailable),
                deadline.Token,scenario);
            Console.WriteLine($"PASS {scenario}: {watch.ElapsedMilliseconds} ms");
        }
    }

    private static async Task StopRetryAsync(Profile local,KnownDevicesStore remote,KnownDevice target,
        string address,Uri offline,CancellationToken token)
    {
        using var sink=new KnownDirectSignal(0);
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var store=new KnownDevicesStore(local.Root);
        var caller=store.Advertise("测试电脑");
        store.Remember(target with { Direct=new([address],sink.Port),Networks=[] });
        local.Settings.WorkbenchGroups=[new(Guid.NewGuid(),"测试",[new(target.Name,DateTimeOffset.Now,target.Mailbox)],Trusted:true)];
        local.Settings.FirstRunGuideCompleted=true;
        local.Settings.ShowWorkspaceInThisPc=false;
        local.Settings.AutoCheckUpdates=false;
        local.Save();
        var automatic=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manual=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listen=sink.ListenAsync(packet=>
        {
            if (remote.Open(caller,packet.Envelope) is { Kind:"offer" } offer)
                (offer.Automatic ? automatic : manual).TrySetResult();
        },limit.Token);
        var window=new MainWindow(new RelayState(local),offline) {ShowActivated=false,ShowInTaskbar=false};
        var browser=Field<BrowserWorkspace>(window,"browser");
        try
        {
            window.Show();
            SwitchToDevices(window);
            await automatic.Task.WaitAsync(limit.Token);
            var request=browser.OpenQuickDevice(target.Mailbox);
            await manual.Task.WaitAsync(limit.Token);
            var stop=Field<Button>(browser,"stopRecovery");
            if (!stop.IsVisible || !stop.IsEnabled) throw new IOException("Missing stop action.");
            stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await request.WaitAsync(limit.Token);
            await Task.Delay(1200,limit.Token);
            if (browser.ReconnectingDevice || window.SavedGroups.Single().Pairings is not [{Paused:true}])
                throw new IOException("Automatic scheduling restarted an explicitly stopped request.");
            Console.WriteLine("PASS manual request supersedes a silent probe and stop pauses automatic retries");
        }
        finally { browser.Dispose(); window.Hide(); limit.Cancel(); await listen; }
    }

    private static async Task ExerciseGroupRelayAsync(Uri loopback,CancellationToken token)
    {
        if (!loopback.IsLoopback) throw new ArgumentException("Use an isolated loopback Worker for this fixture.");
        var root=Directory.CreateTempSubdirectory("campuslink-group-relay-");
        string address=NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n=>n.GetIPProperties().UnicastAddresses).Select(n=>n.Address).First(KnownDirectRoute.Usable).ToString();
        using var obsolete=new KnownDirectSignal(0);
        var oldRoute=new KnownDirectRoute([address],obsolete.Port);
        var profiles=new[] {"甲","乙"}.Select(name=>new Profile(Path.Combine(root.FullName,name))).ToArray();
        var stores=profiles.Select(p=>new KnownDevicesStore(p.Root)).ToArray();
        var ids=stores.Select((s,i)=>s.Advertise("电脑"+i,oldRoute) with { Networks=[] }).ToArray();
        for (int i=0;i<2;i++)
        {
            var other=ids[1-i];
            stores[i].Remember(other);
            if (i==0) stores[i].AllowAutomatic(other.Mailbox,true);
            var settings=profiles[i].Settings;
            settings.WorkbenchGroups=[new(Guid.NewGuid(),"测试",[new(other.Name,DateTimeOffset.Now,other.Mailbox)],Trusted:i!=0)];
            settings.FirstRunGuideCompleted=true;
            settings.ShowWorkspaceInThisPc=false;
            settings.AutoCheckUpdates=false;
            profiles[i].Save();
        }

        // Both old TCP endpoints accept the request but never return a reply.
        // Only the local Worker can deliver the answer. The two peers start on the same dispatcher tick.
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(32));
        var packets=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listen=obsolete.ListenAsync(_=>packets.TrySetResult(),limit.Token);
        var watch=Stopwatch.StartNew();
        var windows=profiles.Select(p=>new MainWindow(new RelayState(p),loopback)).ToArray();
        var peers=windows.Select(w=>Field<BrowserWorkspace>(w,"browser")).ToArray();
        try
        {
            await Until(()=>peers.All(p=>p.FileConnection is not null),limit.Token,"cold relay with stale addresses");
            watch.Stop();
            await packets.Task.WaitAsync(limit.Token);
            await Until(()=>peers.All(p=>Field<KnownDevicesStore>(p,"known").Devices.Single().Device.Direct is { } route &&
                route.Port!=obsolete.Port),limit.Token,"learn current addresses after the relay restored the link");
            if (windows.Any(w=>w.HasMultipleRecipients || w.Requests.Count!=0))
                throw new IOException("Crossed automatic offers duplicated a session or prompted the user.");
            Console.WriteLine($"PASS simultaneous cold start over the Worker with unresponsive cached endpoints: {watch.ElapsedMilliseconds} ms");
            // Now both paths are valid. Delivering duplicate offers must not create two links.
            var links=peers.Select(p=>p.FileConnection).ToArray();
            var engines=peers.Select(ConnectedEngine).ToArray();
            foreach (var engine in engines) engine.Disconnect();
            await Until(()=>peers.All(p=>p.FileConnection is { } link && !links.Contains(link)),
                limit.Token,"recover after data channel loss with both local and relay signaling");
            await Task.Delay(500,limit.Token);
            if (windows.Any(w=>!w.DeviceConnected || w.HasMultipleRecipients || w.Requests.Count!=0))
                throw new IOException("The two routes did not settle into a single trusted session.");
            Console.WriteLine("PASS one session after a drop with both signaling paths live");
            peers[0].Stop();
            await Until(()=>windows.All(w=>!w.DeviceConnected && w.SavedGroups.Single().Pairings is [{Paused:true}]),
                limit.Token,"manual disconnect pauses both copies");
            await Task.Delay(3100,limit.Token);
            if (peers.Any(p=>p.HasConnectedDevice)) throw new IOException("Automatic relay undid a manual disconnect.");

            // A manual reconnect cannot wait for the stale local endpoint before sending to the Worker.
            // An explicit denial must end both copies of the request.
            for (int i=0;i<2;i++) Field<KnownDevicesStore>(peers[i],"known").Remember(ids[1-i]);
            using var manual=CancellationTokenSource.CreateLinkedTokenSource(token);
            manual.CancelAfter(TimeSpan.FromSeconds(9));
            var dial=peers[0].OpenQuickDevice(ids[1].Mailbox);
            var consent=await Dialog(windows[1],"允许连接",manual.Token);
            if (windows[1].Requests.Count!=1) throw new IOException("Manual request was duplicated.");
            Click(consent,"拒绝");
            await dial.WaitAsync(manual.Token);
            if (peers.Any(p=>p.HasConnectedDevice) || !peers[0].Detail.Contains("未允许"))
                throw new IOException("Declined manual request was retried.");
            Console.WriteLine("PASS manual reconnect over relay with a stale route, single consent and terminal denial");

            // Both callers must stay attached to the winning offer until the file link is ready.
            await Until(()=>peers.All(p=>Field<System.Collections.IDictionary>(p,"groupDials").Count==0),
                manual.Token,"previous refusal settled");
            int receiver=string.CompareOrdinal(ids[0].Mailbox,ids[1].Mailbox)>0 ? 0 : 1;
            var crossed=peers.Select((p,i)=>p.OpenQuickDevice(ids[1-i].Mailbox)).ToArray();
            using var crossing=CancellationTokenSource.CreateLinkedTokenSource(token);
            crossing.CancelAfter(TimeSpan.FromSeconds(18));
            var prompt=await Dialog(windows[receiver],"允许连接",crossing.Token);
            await Task.Delay(100,crossing.Token);
            if (crossed.Any(t=>t.IsCompleted)) throw new IOException("Lost the pending request during crossed offers.");
            Click(prompt,"允许连接");
            await Task.WhenAll(crossed).WaitAsync(crossing.Token);
            if (peers.Any(p=>p.FileConnection is null || !p.DesktopAvailable) || windows.Any(w=>w.HasMultipleRecipients))
                throw new IOException("Manual callers returned before the winning desktop link was ready.");
            Console.WriteLine("PASS simultaneous manual callers follow one approved desktop link");
        }
        finally
        {
            foreach (var peer in peers) peer.Dispose();
            foreach (var window in windows) window.Hide();
            limit.Cancel();
            await listen;
        }

        // No direct addresses or bridge, and the other mailbox is offline during the first attempt.
        var local=new Profile(profiles[0].Root);
        new KnownDevicesStore(local.Root).Remember(ids[1] with { Direct=null });
        local.Settings.WorkbenchGroups=[new(Guid.NewGuid(),"重试",[new(ids[1].Name,DateTimeOffset.Now,ids[1].Mailbox)])];
        local.Save();
        using var retry=CancellationTokenSource.CreateLinkedTokenSource(token);
        retry.CancelAfter(TimeSpan.FromSeconds(22));
        var browser=Field<BrowserWorkspace>(new MainWindow(new RelayState(local),loopback),"browser");
        var retries=Field<Dictionary<string,(long Due,int Delay,bool Declined)>>(browser,"groupRetries");
        Task inbox=Task.CompletedTask;
        try
        {
            // No stale 30-second cooldown may survive the mailbox becoming usable.
            retries[ids[1].Mailbox]=(Environment.TickCount64+30_000,30,false);
            await Until(()=>retries.TryGetValue(ids[1].Mailbox,out var next) && next.Delay==2,
                retry.Token,"new mailbox subscription bypasses an old network backoff");
            if (retries[ids[1].Mailbox].Delay!=2) throw new IOException("First offline retry was not scheduled for two seconds.");
            var relay=new KnownDeviceRelay(loopback,stores[1].Secret);
            var delivered=new TaskCompletionSource<KnownEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            watch.Restart();
            inbox=relay.ListenAsync(e=>delivered.TrySetResult(e),retry.Token);
            await relay.WaitAsync(retry.Token);
            var envelope=await delivered.Task.WaitAsync(retry.Token);
            if (stores[1].Open(ids[0],envelope) is not {Kind:"offer",Automatic:true} || watch.Elapsed>TimeSpan.FromSeconds(10))
                throw new IOException("Late peer did not get a fresh automatic offer promptly.");
            Console.WriteLine($"PASS late mailbox without cached routes: retry delivered in {watch.ElapsedMilliseconds} ms");
        }
        finally { browser.Dispose(); retry.Cancel(); await inbox; }
    }

    private static async Task ExerciseSignalGuidanceAsync(Uri loopback,string? preview,CancellationToken token)
    {
        if (!loopback.IsLoopback) throw new ArgumentException("Use an isolated loopback Worker for this fixture.");
        var root=Directory.CreateTempSubdirectory("campuslink-signal-guidance-");
        var profile=new Profile(Path.Combine(root.FullName,"local"));
        profile.Settings.FirstRunGuideCompleted=true;
        profile.Settings.ShowWorkspaceInThisPc=false;
        var window=new MainWindow(new RelayState(profile),new Uri(BrowserPairing.DefaultService))
            {Title="CampusLink · 重连提示测试",ShowActivated=false,ShowInTaskbar=false};
        var browser=Field<BrowserWorkspace>(window,"browser");
        using var listening=CancellationTokenSource.CreateLinkedTokenSource(token);
        Task receiver=Task.CompletedTask,silentReceiver=Task.CompletedTask;
        try
        {
            // A saved fixture identity has no cloud listener. Use the loopback Worker for the actual relay.
            var store=Field<KnownDevicesStore>(browser,"known");
            var peerStore=new KnownDevicesStore(Path.Combine(root.FullName,"offline-peer"));
            // This case tests the relay's offline response, not Wake-on-LAN. The
            // test machine's adapters must never become the synthetic peer's targets.
            var peer=peerStore.Advertise("测试电脑") with { Networks=[] };
            store.Remember(peer);
            var relay=new KnownDeviceRelay(loopback,store.Secret);
            browser.GetType().GetField("knownRelay",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(browser,relay);
            browser.GetType().GetMethod("PaintKnownDevices",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(browser,null);
            window.Show();
            SwitchToDevices(window);
            window.UpdateLayout();

            Click(browser.PairingPanel,"连接 测试电脑");
            await Until(()=>browser.Detail.StartsWith("本机未能通过 Cloudflare 配对服务交换重连信令",StringComparison.Ordinal),token,"local signal timeout");
            var notice=Field<TextBlock>(browser,"knownNotice");
            if (!notice.IsVisible || notice.Text!=browser.Detail || !notice.Text.Contains("本机开启系统代理",StringComparison.Ordinal) ||
                !notice.Text.Contains("附近配对",StringComparison.Ordinal) || !notice.Text.Contains("离线配对",StringComparison.Ordinal))
                throw new IOException("Local relay timeout did not identify the local computer and actionable alternatives.");
            if (preview is not null)
            {
                notice.BringIntoView();
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Capture(window,preview);
            }

            receiver=relay.ListenAsync(_=>{},listening.Token);
            await relay.WaitAsync(token);
            Click(browser.PairingPanel,"连接 测试电脑");
            await Until(()=>!browser.Pairing,token,"peer offline");
            if (!browser.Detail.StartsWith("对方未在线",StringComparison.Ordinal) || !notice.IsVisible ||
                notice.Text!=browser.Detail || !notice.Text.Contains("对方电脑上开启系统代理",StringComparison.Ordinal))
                throw new IOException("The offline peer was not distinguished from the local signal timeout: "+browser.Detail);

            var silent=new KnownDeviceRelay(loopback,peerStore.Secret);
            var delivered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            silentReceiver=silent.ListenAsync(_=>delivered.TrySetResult(),listening.Token);
            await silent.WaitAsync(token);
            var reconnect=browser.GetType().GetMethod("Reconnect",BindingFlags.Instance|BindingFlags.NonPublic,
                [typeof(string),typeof(bool)])!;
            var attempt=(Task)reconnect.Invoke(browser,[peer.Mailbox,true])!;
            await delivered.Task.WaitAsync(token);
            // An explicit connection must not cancel in-flight automatic recovery to the same device.
            var manual=browser.GetType().GetMethod("Reconnect",BindingFlags.Instance|BindingFlags.NonPublic,[typeof(RememberedDevice)])!;
            await (Task)manual.Invoke(browser,[store.Find(peer.Mailbox)!])!;
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            await attempt.WaitAsync(deadline.Token);
            if (!browser.Detail.StartsWith("重连请求已发出，但对方未及时应答",StringComparison.Ordinal) || browser.Detail.Contains("Cloudflare"))
                throw new IOException("An unanswered request was reported as a cloud failure, canceled, or took too long.");
            Console.WriteLine("PASS trusted reconnect distinguishes local signaling timeout, offline peer, and a delivered but unanswered request");
        }
        finally
        {
            listening.Cancel();
            await Task.WhenAll(receiver,silentReceiver);
            browser.Dispose();
            window.Hide();
        }
    }

    private static async Task ExerciseAsync(Uri service,string? preview,string scenario,CancellationToken token)
    {
        var root=Directory.CreateTempSubdirectory("campuslink-reconnect-");
        var leftProfile=ProfileAt("A");
        var rightProfile=ProfileAt("B");
        var a=new MainWindow(new RelayState(leftProfile),service) {Title="CampusLink · 电脑 A"};
        var b=new MainWindow(new RelayState(rightProfile),service) {Title="CampusLink · 电脑 B"};
        var left=Field<BrowserWorkspace>(a,"browser");
        var right=Field<BrowserWorkspace>(b,"browser");
        try
        {
            a.Show(); b.Show();
            SwitchToDevices(a); SwitchToDevices(b);
            Field<TextBox>(left,"device").Text="测试电脑 A";
            Field<TextBox>(right,"device").Text="测试电脑 B";
            left.CreateWorkbenchGroup();
            Guid explicitlyCreated=a.SavedGroups.Single().Id;

            left.GuideCreate();
            string? code=null;
            await Until(()=> (code=Application.Current.Windows.OfType<Window>().Where(w=>w.Owner==a && w.IsVisible)
                .SelectMany(Elements<TextBlock>).Select(t=>t.Text)
                .FirstOrDefault(s=>Regex.IsMatch(s,"^[0-9A-HJKMNP-TV-Z]{8}$"))) is not null,token,"pair code");
            if (a.SavedGroups.Count!=1) throw new IOException("An unused pairing invitation created a device group.");
            right.GuideJoin();
            var join=await Dialog(b,"加入",token);
            Elements<TextBox>(join).First(t=>t.IsVisible).Text=code!;
            Click(join,"加入");
            a.Hide();
            var approve=await Dialog(a,"允许连接",token);
            CheckRequest(a,approve);
            Click(approve,"允许连接");
            await Until(()=>left.Connected && right.Connected && Trust(b) is not null,token,"first Windows pairing");
            await Until(()=>a.SavedGroups.Count==2 && a.SavedGroups.Any(g=>g.Id!=explicitlyCreated && g.Pairings is [{Mailbox:not null}]),
                token,"standalone pairing is recorded in a separate card");
            Guid pairingGroup=a.SavedGroups.Single(g=>g.Id!=explicitlyCreated).Id;
            if (a.SavedGroups.Single(g=>g.Id==explicitlyCreated).Pairings?.Count!=0)
                throw new IOException("Standalone pairing joined the previously selected device group.");
            a.Show();
            if (scenario=="--device-shortcut-flow")
            {
                await CheckDeviceShortcut();
                return;
            }
            await CheckIncomingActions();
            if (scenario=="--device-request-flow")
            {
                // Click as soon as the row is usable, even if the dispatcher still
                // has an old link's close notification queued.
                bool pressed=false;
                void Retry()
                {
                    if (pressed || left.SessionBusy) return;
                    pressed=true;
                    a.ConnectionViewChanged-=Retry;
                    Click(left.PairingPanel,"连接 测试电脑 B");
                }
                b.WindowState=WindowState.Minimized;
                a.ConnectionViewChanged+=Retry;
                left.Stop();
                await Until(()=>pressed,token,"reconnect button available after disconnect");
                await CheckManualReconnectAndRemote(pairingGroup,pressed:true);
                return;
            }
            if (Trust(b)!.IsChecked==true) throw new IOException("Automatic reconnect was not opt-in.");
            SetTrust(b,true);
            RememberedDevice Saved() => new KnownDevicesStore(rightProfile.Root).Devices.Single();
            if (Saved() is not {AutoConnect:true,AutoDesktop:false} || AllowRemote(b)?.IsChecked!=false)
                throw new IOException("A reconnect grant either failed to save or enabled remote sharing without opt-in.");
            SetRemote(b,true);
            if (Saved() is not {AutoConnect:true,AutoDesktop:true} || new DesktopTrustedDevices(rightProfile.Root).Grants.Count!=0)
                throw new IOException("The combined grant did not save separately from keyboard and mouse permissions.");

            if (preview is not null) Capture(b,preview);

            await RequestAutomaticRemote("current pairing after explicit consent");
            await Task.Delay(250,token);
            b.Hide();
            await DropAndRecover("one-sided trust, receiver hidden");
            if (b.IsVisible || b.Requests.Count!=0 || Application.Current.Windows.OfType<Window>().Any(w=>w.Owner==b && w.IsVisible))
                throw new IOException("The unattended receiver displayed a confirmation window.");
            await Until(()=>HostSharing() is null,token,"old sharing session ends after transport loss");
            await RequestAutomaticRemote("authenticated link after automatic reconnect");
            if (b.IsVisible) throw new IOException("Automatic screen sharing opened the device settings window.");
            b.Show();
            SetRemote(b,false);
            await Until(()=>HostSharing() is null,token,"disabling automatic remote stops sharing immediately");
            if (Saved() is not {AutoConnect:true,AutoDesktop:false} || !right.Connected)
                throw new IOException("Disabling automatic remote incorrectly revoked reconnect or disconnected the peer.");
            SetRemote(b,true);
            await Until(()=>Trust(a) is not null,token,"trust toggle after reconnect");
            SetTrust(a,true);
            await Task.Delay(250,token);
            await DropAndRecover("crossed offers with trust on both sides");
            await RequestAutomaticRemote("authenticated link after crossed offers");
            SetTrust(b,false);
            await Until(()=>HostSharing() is null,token,"revoking reconnect trust stops sharing");
            if (Saved() is not {AutoConnect:false,AutoDesktop:false} || AllowRemote(b)?.IsEnabled!=false)
                throw new IOException("Revoking reconnect trust did not clear its remote permission.");

            left.Stop();
            await Until(()=>!left.Connected && !right.Connected,token,"intentional disconnect");
            await Task.Delay(2500,token);
            if (left.SessionBusy || right.SessionBusy || left.Connected || right.Connected)
                throw new IOException("An intentional disconnect started a new connection.");

            b.Show();
            await Until(()=>Trust(b) is not null,token,"saved device row");
            var reconnect=left.GetType().GetMethod("Reconnect",BindingFlags.Instance|BindingFlags.NonPublic,
                [typeof(string),typeof(bool)])!;
            string target=new KnownDevicesStore(leftProfile.Root).Devices.Single().Device.Mailbox;
            await (Task)reconnect.Invoke(left,[target,true])!;
            var reconnectNotice=Field<TextBlock>(left,"knownNotice");
            if (!reconnectNotice.Text.Contains("对方未允许",StringComparison.Ordinal) || left.Connected || right.Connected ||
                b.Requests.Count!=0)
                throw new IOException($"A revoked automatic attempt was not denied without prompting. Status: {reconnectNotice.Text}");

            await CheckManualReconnectAndRemote(pairingGroup);
            Console.WriteLine("PASS Windows trusted reconnect and remote desktop: explicit opt-in, hidden receiver, view-only sharing, revocation, and manual compatibility");
        }
        finally
        {
            left.Dispose(); right.Dispose();
            a.Hide(); b.Hide();
        }

        Profile ProfileAt(string name)
        {
            var profile=new Profile(Path.Combine(root.FullName,name));
            profile.Settings.FirstRunGuideCompleted=true;
            profile.Settings.ShowWorkspaceInThisPc=false;
            profile.Settings.ReceiveDirectory=Path.Combine(profile.Root,"received");
            return profile;
        }

        async Task CheckIncomingActions()
        {
            b.Hide();
            try
            {
                var senderClipboard=left.ClipboardBinding!;
                senderClipboard.Enable(true);
                var clipboard=await Dialog(b,"同意绑定",token);
                CheckRequest(b,clipboard);
                senderClipboard.Enable(false);
                await Until(()=>b.Requests.Count==0,token,"clipboard withdrawal dismisses the popup");
                if (right.ClipboardBinding?.Active==true) throw new IOException("Clipboard bound without consent.");

                var sender=Field<BrowserTransfers>(left,"transfers");
                var path=Path.Combine(root.FullName,"large-file.bin");
                using (var file=File.Create(path)) file.SetLength(BrowserTransfers.ConfirmationBytes+1);
                var offer=await sender.PrepareAsync(path,"file","测试大文件.bin",token);
                var sent=sender.SendAsync(offer,false,token);
                var receive=await Dialog(b,"接收",token);
                CheckRequest(b,receive);
                Click(receive,"拒绝");
                try { await sent; throw new IOException("The rejected file was sent."); }
                catch (BrowserTransferDeclined) { }
                await Until(()=>b.Requests.Count==0,token,"file refusal closes the popup");
                Console.WriteLine("PASS hidden receiver: incoming clipboard withdrawal and large-file rejection");
            }
            finally { b.Show(); }
        }

        async Task CheckManualReconnectAndRemote(Guid pairingGroup,bool pressed=false)
        {
            if (!pressed)
            {
                b.WindowState=WindowState.Minimized;
                Elements<Button>(left.PairingPanel).Single(btn=>(AutomationProperties.GetName(btn) ?? "").StartsWith("连接 ")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            var manual=await Dialog(b,"允许连接",token);
            CheckRequest(b,manual);
            Click(manual,"允许连接");
            await Until(()=>left.Connected && right.Connected,token,"manual saved-device reconnect still asks for consent");
            if (a.SavedGroups.Count!=2 || a.SavedGroups.Single(g=>g.Id==pairingGroup).Pairings is not [{Mailbox:not null}])
                throw new IOException("Saved-device reconnect did not reuse the recorded group.");
            await Until(()=>left.DesktopAvailable && right.DesktopAvailable,token,"desktop available after manual reconnect");
            left.OpenDesktop();
            var remoteRequest=await Dialog(b,"开始共享",token);
            CheckRequest(b,remoteRequest);
            Click(remoteRequest,"拒绝");
            await Until(()=>b.Requests.Count==0,token,"remote request closes after refusal");
            Console.WriteLine("PASS minimized receiver: saved-device reconnect and remote-assistance refusal");
        }

        async Task CheckDeviceShortcut()
        {
            string mailbox=new KnownDevicesStore(leftProfile.Root).Devices.Single().Device.Mailbox;
            SwitchToDevices(a);
            var create=Elements<Button>(left.PairingPanel).Single(btn=>(AutomationProperties.GetName(btn) ?? "").EndsWith("的远程桌面快捷入口"));
            if (!create.IsVisible || !create.IsEnabled) throw new IOException("The paired computer has no usable shortcut action.");
            _=a.Dispatcher.InvokeAsync(()=>create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            var shortcuts=await Dialog(a,"创建桌面快捷方式…",token);
            if (!Elements<Button>(shortcuts).Any(btn=>HasLabel(btn,"添加到开始菜单")))
                throw new IOException("The shortcut popup is missing its taskbar route.");
            if (preview is not null)
                Capture(shortcuts,preview);
            Click(shortcuts,"关闭");
            await a.OpenSavedRemoteDesktopAsync(new string('f',64));
            if (a.RemoteViewer is not null || b.Requests.Count!=0)
                throw new IOException("An unknown shortcut targeted the currently connected computer.");

            await a.OpenSavedRemoteDesktopAsync(mailbox);
            var viewer=a.RemoteViewer ?? throw new IOException("The current connection was not reused.");
            var request=await Dialog(b,"拒绝",token);
            viewer.WindowState=WindowState.Minimized;
            await a.OpenSavedRemoteDesktopAsync(mailbox);
            if (a.RemoteViewer!=viewer || viewer.WindowState==WindowState.Minimized)
                throw new IOException("Opening the same shortcut did not restore the existing viewer.");
            Click(request,"拒绝");
            await Until(()=>a.RemoteViewer is null,token,"first viewer declines");

            left.Stop();
            await Until(()=>!left.SessionBusy && !right.SessionBusy,token,"disconnect before opening the shortcut");
            a.Hide();
            var open=a.OpenSavedRemoteDesktopAsync(mailbox);
            var consent=await Dialog(b,"允许连接",token);
            if (!a.IsVisible || a.RemoteViewer is not null) throw new IOException("Reconnection progress or consent was skipped.");
            Click(consent,"允许连接");
            await open.WaitAsync(token);
            var remoteRequest=await Dialog(b,"拒绝",token);
            if (!left.Connected || a.RemoteViewer is null) throw new IOException("The shortcut did not continue to desktop sharing.");
            Click(remoteRequest,"拒绝");
            await Until(()=>a.RemoteViewer is null,token,"reconnected viewer declines");
            if (!left.Connected) throw new IOException("Refusing desktop sharing incorrectly ended the paired link.");
            Console.WriteLine("PASS device shortcut finds only its paired target, restores the same viewer, and reconnects with normal consent");
        }

        async Task DropAndRecover(string scenario)
        {
            var aLink=left.FileConnection;
            var bLink=right.FileConnection;
            var leftEngine=ConnectedEngine(left);
            var rightEngine=ConnectedEngine(right);
            leftEngine.Disconnect();
            rightEngine.Disconnect();
            await Until(()=>left.FileConnection is not null && right.FileConnection is not null &&
                !ReferenceEquals(left.FileConnection,aLink) && !ReferenceEquals(right.FileConnection,bLink),token,scenario);
            await Until(()=>!left.Pairing && !right.Pairing,token,scenario+" settled");
            Console.WriteLine("PASS fresh WebRTC connection after unexpected transport loss: "+scenario);
        }

        Window? HostWindow(string title) => Application.Current.Windows.OfType<Window>().FirstOrDefault(w=>w.IsVisible && w.Title==title);
        Window? HostSharing() => HostWindow("正在共享 · CampusLink");

        async Task RequestAutomaticRemote(string scenario)
        {
            await Until(()=>left.DesktopAvailable && right.DesktopAvailable &&
                !Application.Current.Windows.OfType<DesktopViewer>().Any(w=>w.IsVisible),token,scenario+" ready");
            left.OpenDesktop();
            Window? sharing=null;
            await Until(()=>
            {
                if (HostWindow("远程协助请求") is not null) throw new IOException("Unexpected desktop confirmation: "+scenario);
                return (sharing=HostSharing()) is not null;
            },token,scenario);
            if (!Elements<TextBlock>(sharing!).Any(t=>AutomationProperties.GetName(t)
                .StartsWith("正在共享屏幕 · 仅观看，",StringComparison.Ordinal)))
                throw new IOException("The sharing indicator did not report view-only access: "+scenario);
            await Until(()=>Application.Current.Windows.OfType<DesktopViewer>().Any(w=>w.IsVisible &&
                Elements<Image>(w).Any(i=>i.Source is WriteableBitmap) &&
                !Field<bool>(w,"control")),token,scenario+" draws a view-only frame");
            await Until(()=>left.ClipboardBinding is {Active:false,StartingWithDesktop:false} &&
                right.ClipboardBinding is {Active:false,StartingWithDesktop:false},token,scenario+" does not bind the clipboard");
            Console.WriteLine("PASS automatic remote desktop, view only: "+scenario);
        }
    }

    private static void Capture(Window window,string path)
    {
        window.UpdateLayout();
        var bitmap=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
        bitmap.Render(window);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output=File.Create(path);
        png.Save(output);
    }

    private static void SwitchToDevices(MainWindow window) =>
        window.GetType().GetMethod("Switch",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,["Connect"]);
    private static BrowserTransfers ConnectedEngine(BrowserWorkspace workspace)
    {
        var peer=typeof(BrowserWorkspace).GetProperty("SinglePeer",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(workspace)
            ?? throw new IOException("No selected connected peer.");
        return (BrowserTransfers)peer.GetType().GetField("Engine")!.GetValue(peer)!;
    }

    private static T Field<T>(object obj,string name) =>
        (T)obj.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(obj)!;
    private static CheckBox? Trust(Window window) =>
        Elements<CheckBox>(window).FirstOrDefault(b=>b.IsVisible && AutomationProperties.GetName(b).EndsWith("并自动重连",StringComparison.Ordinal));
    private static CheckBox? AllowRemote(Window window) =>
        Elements<CheckBox>(window).FirstOrDefault(b=>b.IsVisible && AutomationProperties.GetName(b).EndsWith("的远程桌面请求（仅观看主屏幕）",StringComparison.Ordinal));
    private static void SetRemote(Window window,bool allow)
    {
        var toggle=AllowRemote(window) ?? throw new IOException("Automatic remote control missing.");
        if (!toggle.IsEnabled) throw new IOException("Automatic remote consent checkbox is disabled.");
        toggle.IsChecked=allow;
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    private static void SetTrust(Window window,bool allow)
    {
        var toggle=Trust(window) ?? throw new IOException("Trust control missing.");
        toggle.IsChecked=allow;
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    private static bool HasLabel(Button b,string label) =>
        b.IsVisible && (AutomationProperties.GetName(b)==label || Equals(b.Content,label));
    private static void Click(DependencyObject root,string label) =>
        Elements<Button>(root).First(b=>HasLabel(b,label) && b.IsEnabled).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static async Task<Window> Dialog(Window owner,string label,CancellationToken token)
    {
        Window? dialog=null;
        await Until(()=> (dialog=Application.Current.Windows.OfType<Window>().FirstOrDefault(w=>
            (w.Owner==owner || (owner as MainWindow)?.Requests.Contains(w)==true) &&
            w.IsVisible && Elements<Button>(w).Any(b=>HasLabel(b,label)))) is not null,token,label);
        return dialog!;
    }
    private static void CheckRequest(MainWindow receiver,Window popup)
    {
        if (!receiver.Requests.Contains(popup) || popup.Owner is not null || !popup.ShowInTaskbar || !popup.IsVisible ||
            receiver.IsVisible && receiver.WindowState!=WindowState.Minimized ||
            !Elements<TextBlock>(popup).Any(t=>t.Text.StartsWith("收到于 ",StringComparison.Ordinal)))
            throw new IOException("Device consent did not surface independently with a timestamp and taskbar entry.");
    }
    private static async Task Until(Func<bool> ready,CancellationToken token,string stage)
    {
        try { while (!ready()) await Task.Delay(40,token); }
        catch (OperationCanceledException ex) { throw new IOException("Reconnect probe timed out: "+stage,ex); }
    }
    private static System.Collections.Generic.IEnumerable<T> Elements<T>(DependencyObject root) where T:DependencyObject
    {
        if (root is T value) yield return value;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            foreach (var child in Elements<T>(VisualTreeHelper.GetChild(root,i))) yield return child;
    }
}
