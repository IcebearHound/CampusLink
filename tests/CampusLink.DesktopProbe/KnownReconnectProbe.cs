using System;
using System.IO;
using System.Linq;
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
    private sealed class FixtureApp(Uri service,string? preview) : App
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            try
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(100));
                await ExerciseAsync(service,preview,timeout.Token);
                Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
        }
    }

    internal static int Run(string[] args)
    {
        var app=new FixtureApp(new Uri(args.ElementAtOrDefault(1) ?? "http://127.0.0.1:43137"),args.ElementAtOrDefault(2))
            {ShutdownMode=ShutdownMode.OnExplicitShutdown};
        foreach (string resource in new[] { "Palettes/Light.xaml","Theme.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new($"pack://application:,,,/CampusLink;component/{resource}")});
        return app.Run();
    }

    private static async Task ExerciseAsync(Uri service,string? preview,CancellationToken token)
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

            left.GuideCreate();
            string? code=null;
            await Until(()=> (code=Application.Current.Windows.OfType<Window>().Where(w=>w.Owner==a && w.IsVisible)
                .SelectMany(Elements<TextBlock>).Select(t=>t.Text)
                .FirstOrDefault(s=>Regex.IsMatch(s,"^[0-9A-HJKMNP-TV-Z]{8}$"))) is not null,token,"pair code");
            right.GuideJoin();
            var join=await Dialog(b,"加入",token);
            Elements<TextBox>(join).First(t=>t.IsVisible).Text=code!;
            Click(join,"加入");
            var approve=await Dialog(a,"允许连接",token);
            Click(approve,"允许连接");
            await Until(()=>left.Connected && right.Connected && Trust(b) is not null,token,"first Windows pairing");
            if (Trust(b)!.IsChecked==true) throw new IOException("Automatic reconnect was not opt-in.");
            SetTrust(b,true);
            if (new KnownDevicesStore(rightProfile.Root).Devices.Single().AutoConnect!=true)
                throw new IOException("The receiving grant was not saved.");
            if (new DesktopTrustedDevices(rightProfile.Root).Grants.Count!=0)
                throw new IOException("A reconnect grant also granted remote desktop control.");

            if (preview is not null)
            {
                b.UpdateLayout();
                var bitmap=new RenderTargetBitmap((int)b.ActualWidth,(int)b.ActualHeight,96,96,PixelFormats.Pbgra32);
                bitmap.Render(b);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var output=File.Create(preview);
                png.Save(output);
            }

            await Task.Delay(250,token);
            b.Hide();
            await DropAndRecover("one-sided trust, receiver hidden");
            if (b.IsVisible || Application.Current.Windows.OfType<Window>().Any(w=>w.Owner==b && w.IsVisible))
                throw new IOException("The unattended receiver displayed a confirmation window.");
            await Until(()=>Trust(a) is not null,token,"trust toggle after reconnect");
            SetTrust(a,true);
            await Task.Delay(250,token);
            await DropAndRecover("crossed offers with trust on both sides");

            left.Stop();
            await Until(()=>!left.Connected && !right.Connected,token,"intentional disconnect");
            await Task.Delay(2500,token);
            if (left.SessionBusy || right.SessionBusy || left.Connected || right.Connected)
                throw new IOException("An intentional disconnect started a new connection.");

            b.Show();
            await Until(()=>Trust(b) is not null,token,"saved device row");
            SetTrust(b,false);
            var reconnect=left.GetType().GetMethod("Reconnect",BindingFlags.Instance|BindingFlags.NonPublic,
                [typeof(string),typeof(bool)])!;
            string target=new KnownDevicesStore(leftProfile.Root).Devices.Single().Device.Mailbox;
            await (Task)reconnect.Invoke(left,[target,true])!;
            if (!left.Detail.Contains("对方未允许",StringComparison.Ordinal) || left.Connected || right.Connected ||
                Application.Current.Windows.OfType<Window>().Any(w=>w.Owner==b && w.IsVisible))
                throw new IOException("A revoked peer was admitted or prompted on an automatic attempt.");

            Click(left.PairingPanel,"连接");
            var manual=await Dialog(b,"允许连接",token);
            Click(manual,"允许连接");
            await Until(()=>left.Connected && right.Connected,token,"manual saved-device reconnect still asks for consent");
            Console.WriteLine("PASS Windows trusted reconnect: one-time authorization, hidden receiver, fresh direct links, deliberate disconnect, revocation, and manual compatibility");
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

        async Task DropAndRecover(string scenario)
        {
            var aLink=left.FileConnection;
            var bLink=right.FileConnection;
            Field<BrowserTransfers>(left,"transfers").Disconnect();
            Field<BrowserTransfers>(right,"transfers").Disconnect();
            await Until(()=>left.FileConnection is not null && right.FileConnection is not null &&
                !ReferenceEquals(left.FileConnection,aLink) && !ReferenceEquals(right.FileConnection,bLink),token,scenario);
            await Until(()=>!left.Pairing && !right.Pairing,token,scenario+" settled");
            Console.WriteLine("PASS fresh WebRTC connection after unexpected transport loss: "+scenario);
        }
    }

    private static void SwitchToDevices(MainWindow window) =>
        window.GetType().GetMethod("Switch",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,["Connect"]);
    private static T Field<T>(object obj,string name) =>
        (T)obj.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(obj)!;
    private static CheckBox? Trust(Window window) =>
        Elements<CheckBox>(window).FirstOrDefault(b=>b.IsVisible && Equals(b.Content,"信任此设备并自动重连"));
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
            w.Owner==owner && w.IsVisible && Elements<Button>(w).Any(b=>HasLabel(b,label)))) is not null,token,label);
        return dialog!;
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
