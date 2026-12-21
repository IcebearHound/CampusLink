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
            var previous=windows[2];
            Dispose(previous);
            windows[2]=Create(new Profile(profiles[2].Root));
            await Until(()=>windows[2].DeviceConnected && windows[1].HasMultipleRecipients,"restart refreshes the group from disk");
            if (windows[2].HasMultipleRecipients || !Saved(2,0).Paused || !Saved(2,1).Mailbox!.Equals(identities[1].Mailbox))
                throw new IOException("已手动断开的设备在重启后不应被自动连接。");
            Console.WriteLine("PASS local saved-device startup, three-peer encrypted group bridge without Cloudflare, group vs device trust, and intentional disconnect after restart");
        }
        finally { foreach (var window in windows) if (window is not null) Dispose(window); }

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
