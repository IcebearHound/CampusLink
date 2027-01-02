using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static class KnownSettingsProbe
{
    internal static async Task RunAsync(string? capture,CancellationToken ct)
    {
        await LoginReadiness(ct);
        CheckInputUpgrade();
        var root=Directory.CreateTempSubdirectory("campuslink-known-desktop-");
        string receiver=Path.Combine(root.FullName,"receiver"), sender=Path.Combine(root.FullName,"sender");
        var fixture=new Window {Title="CampusLink historical-device fixture",Width=440,Height=240,
            WindowStartupLocation=WindowStartupLocation.CenterScreen};
        try
        {
            var peer=new KnownDevicesStore(sender).Advertise("实验室电脑") with
                {RdpPort=3390,Networks=[new DeviceNetwork("192.0.2.41","24D09B19AB04")]};
            var store=new KnownDevicesStore(receiver);
            store.Remember(peer);
            if (store.Find(peer.Mailbox)?.AutoConnect!=false) throw new IOException("Automatic admission was enabled before consent.");
            store.AllowAutomatic(peer.Mailbox,true);
            store.SetWakeLogin(peer.Mailbox,true);
            var restarted=new KnownDevicesStore(receiver);
            if (store.Mailbox!=restarted.Mailbox || restarted.Find(peer.Mailbox) is not {AutoConnect:true, WakeLogin:true} saved ||
                saved.Device.Name!=peer.Name || !saved.Device.ReconnectReceipt || saved.Device.RdpPort!=3390 || saved.Device.Networks.Single()!=peer.Networks.Single())
                throw new IOException("Restart lost the approved peer identity or automatically learned remote-access information.");

            fixture.Show();
            var preferences=new RelayState(new Profile(receiver));
            using var desktop=new RemoteDesktop(fixture,_=>{},preferences:preferences);
            string targets=Path.Combine(receiver,"remote-computers.json");
            File.WriteAllBytes(targets,JsonSerializer.SerializeToUtf8Bytes(new[]{new RemoteComputer("旧电脑","lab-pc:3390","24D09B19AB04")}));
            bool openedDevices=false;
            var flow=fixture.Dispatcher.InvokeAsync(()=>new RemoteAccessSettings(fixture,receiver,desktop,restarted.Devices,()=>openedDevices=true).Show());
            Window dialog;
            while (Application.Current.Windows.Cast<Window>().SingleOrDefault(w=>w.Title=="远程访问 · CampusLink" && w.IsVisible) is not { } open)
            {
                if (flow.Task.IsCompleted) { await flow.Task; throw new IOException("Remote settings closed before display."); }
                await Task.Delay(15,ct);
            }
            dialog=Application.Current.Windows.Cast<Window>().Single(w=>w.Title=="远程访问 · CampusLink" && w.IsVisible);
            var advanced=Find<Expander>(dialog).Single();
            var firewall=Find<StreamFirewallPanel>(dialog).Single();
            while (!Find<Button>(firewall).Single().IsEnabled) await Task.Delay(15,ct);
            if (!firewall.IsVisible || !Find<TextBlock>(firewall).Any(t=>t.Text=="串流防火墙"))
                throw new IOException("The host firewall check must be accessible without expanding manual settings.");
            var prompt=new StreamFirewallPanel(Profile.DefaultRoot,hideWhenReady:true);
            prompt.ShowState(new StreamFirewallState(StreamProfiles.Private,StreamProfiles.Private,0));
            if (!Equals(Find<Button>(prompt).Single().Content,"一键修复") ||
                !Find<TextBlock>(prompt).Any(t=>t.Text.Contains("专用网络缺少串流规则") && t.Text.Contains("来源地址不限")))
                throw new IOException("An incomplete default profile needs a local repair action and a scope notice.");
            prompt.ShowState(default(StreamFirewallState));
            if (prompt.Visibility!=Visibility.Collapsed) throw new IOException("Healthy hosts should not prompt for repair.");
            if (advanced.IsExpanded || Find<TextBox>(dialog).Any(t=>t.IsVisible) ||
                Find<Button>(dialog).Any(p=>p.IsVisible && p.Content is ("连接" or "唤醒" or "唤醒并登录" or "IPv6 串流…")) ||
                !Find<TextBlock>(dialog).Any(t=>t.IsVisible && t.Text=="已配对 1 台  ·  已获取 1 台的唤醒资料"))
                throw new IOException("Default settings must show automatic discovery without manual fields or connection actions.");
            await Capture(capture);
            if (Find<CheckBox>(dialog).Any(box=>AutomationProperties.GetName(box).Contains("控制管理员应用")) ||
                Find<Button>(dialog).Any(button=>button.Content is "撤销全部管理员授权" or "更新键鼠助手"))
                throw new IOException("A secondary profile exposed Windows input policy controls.");
            var shortcuts=Find<CheckBox>(dialog).Single(box=>AutomationProperties.GetName(box)=="转发系统快捷键");
            if (!shortcuts.IsVisible || shortcuts.IsChecked!=true)
                throw new IOException("System shortcut forwarding must default on and be visible in remote settings.");
            SetShortcuts(false);
            if (desktop.ForwardStreamSystemShortcuts || new Profile(receiver).Settings.ForwardStreamSystemShortcuts)
                throw new IOException("Turning off system shortcut forwarding did not update the saved preference.");
            string unavailable=Path.Combine(receiver,"settings.json.tmp");
            Directory.CreateDirectory(unavailable);
            try
            {
                SetShortcuts(true);
                if (shortcuts.IsChecked!=false || desktop.ForwardStreamSystemShortcuts)
                    throw new IOException("A failed save must restore the system shortcut switch.");
            }
            finally { Directory.Delete(unavailable); }
            SetShortcuts(true);
            if (!desktop.ForwardStreamSystemShortcuts || !new Profile(receiver).Settings.ForwardStreamSystemShortcuts)
                throw new IOException("Turning system shortcut forwarding back on did not update the saved preference.");
            advanced.IsExpanded=true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var inputs=Find<TextBox>(dialog).Where(t=>t.IsVisible).ToArray();
            if (inputs.Length!=3 || inputs.Single(t=>AutomationProperties.GetName(t).StartsWith("远程桌面地址")).Text!="lab-pc:3390" ||
                !Find<Button>(dialog).Any(b=>b.IsVisible && Equals(b.Content,"IPv6 串流…")) ||
                !Find<Button>(dialog).Any(b=>b.IsVisible && Equals(b.Content,"打开 Windows 登录")))
                throw new IOException("Advanced must reveal legacy values, native sign-in and manual streaming.");
            await Capture(capture is null ? null : Path.ChangeExtension(capture,"advanced.png"));
            var address=inputs.Single(t=>AutomationProperties.GetName(t).StartsWith("远程桌面地址",StringComparison.Ordinal));
            address.Text="invalid /admin";
            Find<Button>(dialog).Single(p=>p.IsVisible && Equals(p.Content,"打开 Windows 登录")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!Find<TextBlock>(dialog).Any(t=>t.IsVisible && t.Text=="请输入有效的 Windows 远程桌面地址。"))
                throw new IOException("Manual sign-in should validate the address before attempting a connection.");
            address.Text="lab-pc:3389";
            Find<Button>(dialog).Single(p=>p.IsVisible && Equals(p.Content,"保存")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (JsonSerializer.Deserialize<RemoteComputer[]>(File.ReadAllBytes(targets))?.Single().Host!="lab-pc:3389")
                throw new IOException("An existing manual target could not be updated and saved.");
            advanced.IsExpanded=false;
            Find<Button>(dialog).Single(p=>p.IsVisible && Equals(p.Content,"查看已配对设备")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await flow.Task.WaitAsync(ct);
            if (!openedDevices) throw new IOException("The overview did not navigate to saved devices.");
            if (TrustedInputSetup.Enabled)
            {
                // A read-only check: no task, policy, or UAC interaction.
                var settings=new RemoteAccessSettings(fixture,Profile.DefaultRoot,desktop);
                var panel=new StackPanel();
                settings.AddInputMaintenance(panel);
                var preview=new PopupWindow("远程桌面信任",490,fixture) { Content=panel };
                panel.Margin=new(22,10,22,22);
                preview.Show();
                dialog=preview;
                await Capture(capture is null ? null : Path.ChangeExtension(capture,"worker.png"));
                if (Find<Button>(panel).Single().Content is not "撤销全部管理员授权")
                    throw new IOException("Input must not have a separate update action.");
                preview.Close();
                Console.WriteLine("PASS installed input retains revocation without manual upgrade controls");
            }

            void SetShortcuts(bool value)
            {
                shortcuts.IsChecked=value;
                shortcuts.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            async Task Capture(string? destination)
            {
                if (destination is null) return;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var image=new RenderTargetBitmap((int)dialog.ActualWidth,(int)dialog.ActualHeight,96,96,PixelFormats.Pbgra32);
                image.Render(dialog);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using var output=File.Create(destination);
                png.Save(output);
            }
            restarted.Forget(peer.Mailbox);
            if (new KnownDevicesStore(receiver).Find(peer.Mailbox) is not null)
                throw new IOException("The forgotten peer remained eligible to reconnect.");
            Console.WriteLine("PASS remote settings, persistent system shortcut switch and failed-save recovery, wake details, and durable forget");
        }
        finally
        {
            fixture.Close();
            foreach (string dir in new[] {receiver,sender})
                if (Directory.Exists(dir))
                {
                    File.Delete(Path.Combine(dir,"remote-computers.json"));
                    File.Delete(Path.Combine(dir,"settings.json"));
                    File.Delete(Path.Combine(dir,"paired-devices.dat"));
                    File.Delete(Path.Combine(dir,"paired-devices.dat.tmp"));
                    Directory.Delete(dir);
                }
            root.Delete();
        }
    }

    private static void CheckInputUpgrade()
    {
        // Isolated fixture only. Exercise the embedded release bytes and atomic
        // swap without touching the user's protected folder or scheduled task.
        var root=Directory.CreateTempSubdirectory("campuslink-input-upgrade-");
        string folder=root.FullName, worker=Path.Combine(folder,TrustedInputProtocol.Executable);
        string policy=Path.Combine(folder,TrustedInputProtocol.Policy);
        var assembly=typeof(TrustedInputSetup).Assembly;
        var target=assembly.GetName().Version!;
        void Stage(string path)
        {
            using var data=TrustedInputSetup.ReleaseWorker(assembly.Location);
            using var output=File.Create(path);
            data.CopyTo(output);
        }
        void Unexpected(string _) => throw new InvalidOperationException("Unexpected input replacement.");
        try
        {
            var trust=new DesktopTrustedDevices(folder);
            trust.TrustStream(new("first","主机",true));
            trust.TrustStream(new("second","笔记本",false));
            trust.TrustStream(new("ordinary","普通设备"));
            trust.Trust(new("viewer","观看设备","主屏",false));
            var identity=File.ReadAllBytes(Path.Combine(folder,"remote-identity.dat"));
            TrustedInputSetup.UpgradeWorker(folder,target,Unexpected);
            if (File.Exists(worker) || File.Exists(policy)) throw new IOException("Installed without consent.");
            File.WriteAllLines(policy,["first","second"]);
            byte[] grants=File.ReadAllBytes(policy);
            File.WriteAllText(worker,"old");
            try
            {
                TrustedInputSetup.UpgradeWorker(folder,target,path=>File.WriteAllText(path,"damaged"));
                throw new InvalidOperationException("Accepted an invalid release.");
            }
            catch (IOException) { }
            if (File.ReadAllText(worker)!="old" || root.GetFiles("*.new").Length!=0)
                throw new IOException("A failed input upgrade damaged the existing instance.");
            TrustedInputSetup.UpgradeWorker(folder,target,Stage);
            using var expected=assembly.GetManifestResourceStream(TrustedInputProtocol.Executable)!;
            using var bytes=new MemoryStream();
            expected.CopyTo(bytes);
            if (!File.ReadAllBytes(worker).SequenceEqual(bytes.ToArray())) throw new IOException("Wrong embedded version.");
            TrustedInputSetup.UpgradeWorker(folder,target,Unexpected);
            TrustedInputSetup.UpgradeWorker(folder,new Version(1,0,0,0),Unexpected);
            File.Delete(worker);
            TrustedInputSetup.UpgradeWorker(folder,target,Stage);
            var reopened=new DesktopTrustedDevices(folder);
            if (TrustedInputSetup.NeedsUpgrade(folder,target) || !File.ReadAllBytes(policy).SequenceEqual(grants) ||
                !identity.SequenceEqual(File.ReadAllBytes(Path.Combine(folder,"remote-identity.dat"))) ||
                !reopened.StreamGrants.SequenceEqual(trust.StreamGrants) || !reopened.Grants.SequenceEqual(trust.Grants))
                throw new IOException("Upgrade lost or broadened an existing grant.");
            Console.WriteLine("PASS embedded input upgrade, same-version skip, rollback, damage recovery and unchanged trust");
        }
        finally { root.Delete(true); }
    }

    private static async Task LoginReadiness(CancellationToken ct)
    {
        const string target="lab-pc:3390";
        if (!WindowsRemoteLogin.ClientStart(target,allowSavedCredentials:true).ArgumentList.SequenceEqual(new[]{"/v:"+target}) ||
            !WindowsRemoteLogin.ClientStart(target,allowSavedCredentials:false).ArgumentList.SequenceEqual(new[]{"/v:"+target,"/prompt"}))
            throw new IOException("Paired login should let Windows reuse credentials; manual targets must prompt.");

        using var server=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
        server.Bind(new IPEndPoint(IPAddress.Loopback,0));
        var endpoint=(IPEndPoint)server.LocalEndPoint!;
        int wakeCalls=0;
        string? message=null;
        await WindowsRemoteLogin.WaitForLogin(new Uri($"rdp://{endpoint}"),_ =>
        {
            ++wakeCalls;
            server.Listen(1); // Simulate the RDP listener becoming ready while the peer boots.
            throw new IOException("This fixture cannot send wake packets.");
        },paired:true,text=>message=text,ct);
        if (wakeCalls!=1 || message?.Contains("开机",StringComparison.Ordinal)!=true)
            throw new IOException("The paired login did not wait for boot when Wake-on-LAN was unavailable.");
        Console.WriteLine("PASS paired credential policy and cold-start readiness retry after a failed wake");
    }

    private static System.Collections.Generic.IEnumerable<T> Find<T>(DependencyObject root) where T:DependencyObject
    {
        if (root is T item) yield return item;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(root,i))) yield return child;
    }
}
