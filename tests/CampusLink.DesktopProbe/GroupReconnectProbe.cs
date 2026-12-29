using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private sealed class GroupReconnectApp(string? preview) : App
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(75));
            try { await GroupReconnectWithoutService(preview,limit.Token); Quit(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode=1; Quit(); }
        }
    }

    private static int RunGroupReconnect(string? preview)
    {
        var app=new GroupReconnectApp(preview) { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        foreach (var theme in new[] { "Palettes/Light.xaml", "Theme.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source=new($"pack://application:,,,/CampusLink;component/{theme}") });
        app.Run();
        return Environment.ExitCode;
    }

    private static async Task GroupReconnectWithoutService(string? preview,CancellationToken token)
    {
        string address=NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n=>n.GetIPProperties().UnicastAddresses).Select(n=>n.Address)
            .Where(KnownDirectRoute.Usable).First().ToString();
        using var reserveA=new KnownDirectSignal(0);
        using var reserveB=new KnownDirectSignal(0);
        using var reserveC=new KnownDirectSignal(0);
        var root=Directory.CreateTempSubdirectory("campuslink-offline-group-");
        var profiles=new[] { "甲","桥接电脑","丙" }.Select(name=>new Profile(Path.Combine(root.FullName,name))).ToArray();
        var stores=profiles.Select(p=>new KnownDevicesStore(p.Root)).ToArray();
        int[] ports=[reserveA.Port,reserveB.Port,reserveC.Port];
        var identities=stores.Select((store,i)=>
        {
            store.SaveDirectPort(ports[i]);
            return store.Advertise(Path.GetFileName(profiles[i].Root),new([address],ports[i])) with { Networks=[] };
        }).ToArray();
        reserveA.Dispose(); reserveB.Dispose(); reserveC.Dispose();
        for (int i=0;i<3;i++)
        {
            var peers=identities.Where((_,j)=>j!=i).Select(p=> i!=1 && p.Mailbox!=identities[1].Mailbox
                ? p with { Direct=null } : p).ToArray();
            foreach (var peer in peers)
            {
                stores[i].Remember(peer);
                if (i==1) stores[i].AllowAutomatic(peer.Mailbox,true);
            }
            profiles[i].Settings.WorkbenchGroups=[new(Guid.NewGuid(),"离线设备组",
                peers.Select(p=>new GroupPairing(p.Name,DateTimeOffset.UtcNow,p.Mailbox)).ToList(),Trusted:i!=1)];
            profiles[i].Settings.FirstRunGuideCompleted=true;
            profiles[i].Settings.ShowWorkspaceInThisPc=false;
            profiles[i].Settings.AutoCheckUpdates=false;
            profiles[i].Save();
        }

        // No Worker is listening. A and C have no cached route to each other:
        // only their already trusted middle peer can forward their SDPs.
        var deadService=new Uri("http://127.0.0.1:1/");
        // Check the offline row before bringing up the other two listeners. On a local
        // network both links can now finish while the last window is still being shown.
        var windows=new MainWindow[3];
        windows[0]=Create(profiles[0]);
        try
        {
            var host=windows[0];
            host.ShowDevicePage();
            await Until(()=>Elements<Button>(host).Any(b=>b.IsVisible && AutomationProperties.GetName(b)=="重连：桥接电脑"),
                "saved offline members are visible before discovery");
            if (preview is not null)
            {
                Press(host,"向设备组添加设备");
                var popup=await WaitWindow("CampusLink · 配对设备",token);
                var names=Elements<Button>(popup).Where(b=>b.IsVisible).Select(AutomationProperties.GetName).ToArray();
                if (!new[] {"创建在线邀请","输入配对码或链接","附近配对","离线配对"}.All(names.Contains))
                    throw new IOException("四种配对方式没有在同一个弹窗出现。");
                await SaveWindow(popup,preview);
                popup.Close();
                await SaveWindow(host,Path.ChangeExtension(preview,".group.png"));
            }
            long start=Environment.TickCount64;
            windows[1]=Create(profiles[1]);
            windows[2]=Create(profiles[2]);
            await Until(()=>windows.All(w=>w.HasMultipleRecipients),"all three peers restore two links with Cloudflare unavailable");
            Console.WriteLine($"PASS three-peer cold start in {Environment.TickCount64-start} ms");
            if (windows.Any(w=>w.Requests.Count!=0)) throw new IOException("信任组的恢复过程不应请求授权。");
            if (new KnownDevicesStore(profiles[0].Root).Devices.Any(d=>d.AutoConnect || d.AutoDesktop))
                throw new IOException("组信任覆盖了逐台设备或远程权限。");
            var browser=(BrowserWorkspace)typeof(MainWindow).GetField("browser",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(host)!;
            await VerifyDelivery(browser);
            var live=browser.GetType().GetMethod("LiveSaved",BindingFlags.Instance|BindingFlags.NonPublic)!;
            var cLink=live.Invoke(browser,[identities[2].Mailbox])!;
            var engine=(BrowserTransfers)cLink.GetType().GetField("Engine")!.GetValue(cLink)!;
            var desktop=(RemoteDesktop.Peer)cLink.GetType().GetField("Desktop")!.GetValue(cLink)!;
            desktop.WakeChanged!.Invoke(true);
            if (new KnownDevicesStore(profiles[0].Root).Devices.Single(d=>d.WakeLogin).Device.Mailbox!=identities[2].Mailbox)
                throw new IOException("Windows login grant was not assigned to the requesting group member.");
            desktop.WakeChanged(false);
            await engine.DisconnectByChoiceAsync();
            await Until(()=>!host.HasMultipleRecipients && !windows[2].HasMultipleRecipients &&
                Saved(0,2).Paused && Saved(2,0).Paused,"intentional disconnect survives the auto-reconnect loop");
            await VerifyConfirmation(browser);
            var previous=windows[2];
            Dispose(previous);
            windows[2]=Create(new Profile(profiles[2].Root));
            await Until(()=>windows[2].DeviceConnected && windows[1].HasMultipleRecipients,"restart refreshes the group from disk");
            if (windows[2].HasMultipleRecipients || !Saved(2,0).Paused || !Saved(2,1).Mailbox!.Equals(identities[1].Mailbox))
                throw new IOException("已手动断开的设备在重启后不应被自动连接。");
            Console.WriteLine("PASS local saved-device startup, three-peer encrypted group bridge without Cloudflare, group vs device trust, and intentional disconnect after restart");
        }
        finally { foreach (var window in windows) if (window is not null) Dispose(window); }

        async Task VerifyConfirmation(BrowserWorkspace browser)
        {
            var host=windows[0];
            var result=browser.DeviceDestinations().Single(d=>d.Title=="桥接电脑");
            result.Open();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(((RelayState)host.DataContext).Page=="Connect" && host.DeviceConnected && !host.HasMultipleRecipients,
                "A saved-device result must show the record without altering any connections.");
            var local=Path.Combine(root.FullName,"仅在本机.txt");
            File.WriteAllText(local,"只粘贴、不发送");
            await host.PasteLocalFiles(ClipboardBridge.FileCopy([local]));
            Require(File.Exists(Path.Combine(host.SharedFiles.Root,"仅在本机.txt")) && File.Exists(local) &&
                !File.Exists(Path.Combine(host.WidgetWorkspace.Root,"仅在本机.txt")),
                "Pasting a file must only copy to local files, even with a connected group.");
            ((RelayState)host.DataContext).ConfirmRecipient=true;
            const string name="需要确认的文件.txt";
            var source=new Source(Path.Combine(root.FullName,name),name);
            File.WriteAllText(source.Local,"确认后再分享");
            string received=Path.Combine(windows[1].WidgetWorkspace.Root,name);
            foreach (var action in new[]{"取消","发送"})
            {
                var pending=host.Dispatcher.InvokeAsync(()=>browser.SendToRoom([source])).Task.Unwrap();
                var picker=await WaitWindow("发送文件",token);
                var review=Elements<ScrollViewer>(picker).Single(s=>AutomationProperties.GetName(s)=="待发送文件");
                Require(Elements<ListBox>(picker).Single().SelectedItems.Count==1 && ((TextBlock)review.Content).Text==name &&
                    !File.Exists(received),"A single device should be preselected, not sent to before confirmation.");
                if (action=="发送" && preview is not null) await SaveWindow(picker,Path.ChangeExtension(preview,".confirmation.png"));
                Press(picker,action);
                await pending.WaitAsync(token);
            }
            await Until(()=>File.Exists(received) && File.ReadAllText(received)=="确认后再分享","confirmed file delivered");
            Require(!File.Exists(Path.Combine(windows[1].WidgetWorkspace.Root,"仅在本机.txt")),
                "Pasted files must not be sent to the connected device.");
            Console.WriteLine("PASS single-device recipient confirmation, review, cancellation and delivery");
        }

        async Task VerifyDelivery(BrowserWorkspace browser)
        {
            var names=new[] { "课程安排.txt","讲义.pdf" };
            var sources=names.Select(name=>new Source(Path.Combine(root.FullName,name),name)).ToArray();
            foreach (var source in sources) File.WriteAllText(source.Local,source.Relative+" 版本 2");
            var target=windows[1].WidgetWorkspace;
            target.Open();
            var original=Path.Combine(target.Root,names[0]);
            File.WriteAllText(original,"保留的原件");
            var pending=windows[0].Dispatcher.InvokeAsync(()=>browser.SendToRoom(sources)).Task.Unwrap();
            var picker=await WaitWindow("发送文件",token);
            Press(picker,"全选");
            Press(picker,"发送");
            await pending.WaitAsync(token);
            foreach (var window in windows) OpenTransferActivity(window);
            var feed=browser.ActivityPanel;
            await Until(()=>Elements<TextBlock>(feed).Count(t=>t.IsVisible && t.Text=="已发送")==4,
                "two sent files for each recipient must survive subsequent jobs");
            foreach (var window in windows.Skip(1))
            {
                var inbox=(ContentControl)window.FindName("BrowserActivity");
                await Until(()=>Elements<Button>(inbox).Count(b=>b.IsVisible && Equals(b.Content,"显示文件"))==2,
                    "both received items should have a locate action");
                foreach (var name in names)
                    Require(Directory.EnumerateFiles(window.WidgetWorkspace.Root).Any(f=>File.ReadAllText(f)==name+" 版本 2"),
                        "The activity feed must point to a completed group transfer.");
            }
            Require(File.ReadAllText(original)=="保留的原件" && Elements<TextBlock>(windows[1]).Any(t=>t.IsVisible &&
                t.Text.StartsWith("已保存为：") && File.Exists(Path.Combine(target.Root,t.Text["已保存为：".Length..]))),
                "A name collision should leave the original untouched and show the actual saved name.");
            if (preview is not null) await SaveWindow(windows[1],Path.ChangeExtension(preview,".received.png"));
            Console.WriteLine("PASS live group transfer, per-recipient send history, verified receive actions and renamed copies");
            var receivedRow=Elements<TransferActivity.Row>(windows[1]).Single(r=>r.IsVisible &&
                Elements<TextBlock>(r).Any(t=>t.Text.StartsWith("已保存为：")));
            var receivedName=Elements<TextBlock>(receivedRow).Single(t=>t.Text.StartsWith("已保存为：")).Text["已保存为：".Length..];
            var remove=windows[1].Dispatcher.InvokeAsync(()=>Elements<Button>(receivedRow)
                .Single(b=>Equals(b.Content,"移除文件")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            var confirm=await WaitWindow("移出本机工作区？",token);
            Press(confirm,"移除");
            await remove;
            await Until(()=>File.Exists(Path.Combine(target.RemovedRoot,receivedName)),"Move a verified file to recovery while paired");
            Require(File.Exists(original) && File.Exists(sources[0].Local),"Removing a received copy touched the original.");

            // One byte above the confirmation boundary. No payload should leave this profile.
            var large=new Source(Path.Combine(root.FullName,"确认测试.bin"),"确认测试.bin");
            using (var file=File.Create(large.Local)) file.SetLength(BrowserTransfers.ConfirmationBytes+1);
            try
            {
                var offer=windows[0].Dispatcher.InvokeAsync(()=>browser.SendToRoom([large])).Task.Unwrap();
                picker=await WaitWindow("发送文件",token);
                Elements<ListBox>(picker).Single().SelectedIndex=0;
                Press(picker,"发送");
                await Until(()=>windows.Skip(1).Any(w=>FindButton(w,"接收") is not null),"a single selected peer awaits consent");
                var receiver=windows.Skip(1).Single(w=>FindButton(w,"接收") is not null);
                Press(windows[0],"暂停发送");
                await offer.WaitAsync(token);
                await Until(()=>FindButton(windows[0],"继续发送") is not null && FindButton(receiver,"接收") is null,
                    "paused offers keep the resume action and retire the old consent buttons");
                Press(windows[0],"继续发送");
                await Until(()=>FindButton(receiver,"接收") is not null,"resume must ask again for an unapproved offer");
                if (preview is not null) await SaveWindow(receiver,Path.ChangeExtension(preview,".waiting.png"));
                Press(receiver,"拒绝");
                await Until(()=>Elements<TextBlock>(feed).Any(t=>t.IsVisible && t.Text=="已拒绝"),"rejection should not be counted as a success");
                Require(windows.Skip(1).All(w=>!File.Exists(Path.Combine(w.WidgetWorkspace.Root,large.Relative))) &&
                    windows.Skip(1).All(w=>w.Requests.Count==0),"Rejected content must not arrive or leave a pending request.");
                Console.WriteLine("PASS single-recipient approval, pause, resume without implied consent and refusal in the Windows activity feed");
            }
            finally { File.Delete(large.Local); }
        }
        MainWindow Create(Profile profile)
        {
            var window=new MainWindow(new RelayState(profile),deadService) { ShowInTaskbar=false,ShowActivated=false };
            window.Show();
            return window;
        }
        GroupPairing Saved(int owner,int peer)=>new Profile(profiles[owner].Root).Settings.WorkbenchGroups.Single()
            .Pairings!.Single(e=>e.Mailbox==identities[peer].Mailbox);
        static void Dispose(MainWindow window)
        {
            ((BrowserWorkspace)typeof(MainWindow).GetField("browser",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!).Dispose();
            window.Hide();
        }
        async Task Until(Func<bool> check,string step)
        {
            try { while (!check()) await Task.Delay(45,token); }
            catch (OperationCanceledException) { throw new IOException("Timed out: "+step); }
        }
    }
}
