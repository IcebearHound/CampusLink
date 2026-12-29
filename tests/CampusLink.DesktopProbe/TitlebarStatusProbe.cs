using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using Ellipse=System.Windows.Shapes.Ellipse;
using CampusLink.App;

internal static partial class Program
{
    private sealed class TitlebarStatusApp(string? output) : App
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            try
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(40));
                await ExerciseTitlebarStatus(this,output,timeout.Token);
                Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
        }
    }

    private static int RunTitlebarStatus(string? output)
    {
        var app=new TitlebarStatusApp(output) { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(StatusPalette("Light"));
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source=new("pack://application:,,,/CampusLink;component/Theme.xaml") });
        return app.Run();
    }

    private static ResourceDictionary StatusPalette(string name) =>
        new() { Source=new($"pack://application:,,,/CampusLink;component/Palettes/{name}.xaml") };

    private static async Task ExerciseTitlebarStatus(App app,string? output,CancellationToken token)
    {
        using var server=new TcpListener(IPAddress.Loopback,0);
        server.Start();
        var service=new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}");
        var ipv6Requests=Channel.CreateUnbounded<TaskCompletionSource<bool>>();
        var profile=new Profile(Directory.CreateTempSubdirectory("campuslink-titlebar-").FullName);
        profile.Settings.FirstRunGuideCompleted=true;
        profile.Settings.ShowWorkspaceInThisPc=false;
        var window=new MainWindow(new RelayState(profile),service,ProbeIpv6)
        { ShowActivated=false, ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.Manual, Left=30, Top=30 };
        window.Width=window.MinWidth;
        window.Show();
        var device=(TextBlock)window.FindName("TitleDeviceStatus");
        var deviceDot=(Ellipse)window.FindName("TitleDeviceDot");
        var cloud=Indicator("Cloudflare","Cloud");
        var ipv6=Indicator("IPv6","Ipv6");
        await Expect(cloud,"检测中","InputLine",canRefresh:false);
        await Expect(ipv6,"检测中","InputLine",canRefresh:false);

        await Reply("503 Unavailable");
        await Expect(cloud,"不可用","Warn",canRefresh:true);
        await Expect(ipv6,"检测中","InputLine",canRefresh:false);
        await ReplyIpv6(false);
        await Expect(ipv6,"不可用","Warn",canRefresh:true);
        window.UpdateLayout();
        var pairingButton=FindButton(window,"配对设备");
        if (pairingButton is null || pairingButton.ActualWidth<26)
            throw new IOException("A compact title bar must keep an accessible pairing button.");
        double controlsLeft=pairingButton.TranslatePoint(new Point(0,0),window).X;
        foreach (var indicator in new[] { cloud,ipv6 })
        {
            var button=indicator.Refresh;
            var corner=button.TranslatePoint(new Point(button.ActualWidth,button.ActualHeight),window);
            var center=indicator.Label.TranslatePoint(new Point(0,indicator.Label.ActualHeight/2),window);
            if (!indicator.Label.IsVisible || corner.X>controlsLeft || corner.Y>56 || Math.Abs(center.Y-28)>3)
                throw new IOException($"{indicator.Name} does not fit the minimum-width title bar: {corner}.");
        }
        if (output is not null)
        {
            Directory.CreateDirectory(output);
            await SaveWindow(window,Path.Combine(output,"status-light-minimum.png"));
        }

        Invoke(cloud.Refresh);
        await Expect(cloud,"重连中","InputLine",canRefresh:false);
        await Reply("200 OK");
        await Expect(cloud,"可用","Success",canRefresh:false);
        await Expect(ipv6,"不可用","Warn",canRefresh:true);
        Invoke(ipv6.Refresh);
        await Expect(ipv6,"重连中","InputLine",canRefresh:false);
        await ReplyIpv6(true);
        await Expect(ipv6,"可用","Success",canRefresh:false);
        cloud.Refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ipv6.Refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100,token);
        if (server.Pending() || ipv6Requests.Reader.TryPeek(out _))
            throw new IOException("Clicking a healthy indicator must not send another request.");
        if (device.Text!="设备 · 未连接" || !Equals(deviceDot.Fill,window.FindResource("InputLine")))
            throw new IOException("Network health must not imply a connected device.");
        app.Resources.MergedDictionaries[0]=StatusPalette("Dark");
        window.Width=1070;
        window.UpdateLayout();
        if (!Equals(pairingButton.Content,"配对设备"))
            throw new IOException("Restore the pairing label when the window is widened.");
        if (!Equals(cloud.Dot.Fill,window.FindResource("Success")) || !Equals(ipv6.Dot.Fill,window.FindResource("Success")))
            throw new IOException("The status lights did not follow the new theme.");
        if (output is not null) await SaveWindow(window,Path.Combine(output,"status-dark-default.png"));

        var settings=Elements<RadioButton>(window).Single(b=>Equals(b.Tag,"Settings"));
        settings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        window.UpdateLayout();
        var network=Elements<TabItem>(window).Single(t=>Equals(t.Header,"网络"));
        network.IsSelected=true;
        window.UpdateLayout();
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var panel=Elements<NetworkCheckPanel>(window).Single(t=>t.IsVisible);
        if (Elements<TextBlock>(panel).Count(t=>t.Text=="可用")!=2 || server.Pending() || ipv6Requests.Reader.TryPeek(out _))
            throw new IOException("Network settings must reflect both current probes without extra requests.");

        window.Hide();
        window.Show();
        await Reply("503 Unavailable");
        await ReplyIpv6(false);
        await Expect(cloud,"不可用","Warn",canRefresh:true);
        await Expect(ipv6,"不可用","Warn",canRefresh:true);
        if (Elements<TextBlock>(panel).Count(t=>t.Text=="不可用")!=2)
            throw new IOException("Network settings must reflect changes to live statuses.");
        window.Hide();
        await Reply("200 OK");
        await ReplyIpv6(true);
        await Expect(cloud,"可用","Success",canRefresh:false);
        await Expect(ipv6,"可用","Success",canRefresh:false);
        Console.WriteLine("PASS independent Cloudflare and IPv6 lights, manual refresh only while unavailable, and automatic recovery while hidden");

        (string Name,TextBlock Label,Button Refresh,Ellipse Dot) Indicator(string name,string id) =>
            (name,(TextBlock)window.FindName("Title"+id+"Status"),(Button)window.FindName("Title"+id+"Refresh"),
                (Ellipse)window.FindName("Title"+id+"Dot"));

        static void Invoke(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

        async Task Expect((string Name,TextBlock Label,Button Refresh,Ellipse Dot) indicator,string status,string brush,bool canRefresh)
        {
            string text=indicator.Name+" · "+status;
            while (indicator.Label.Text!=text) await Task.Delay(25,token);
            if (!Equals(indicator.Dot.Fill,window.FindResource(brush))) throw new IOException("Wrong light color for "+text);
            if (indicator.Refresh.IsEnabled!=canRefresh) throw new IOException("Incorrect refresh availability for "+text);
        }

        Task<bool> ProbeIpv6(CancellationToken cancel)
        {
            var reply=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!ipv6Requests.Writer.TryWrite(reply)) throw new IOException("Unable to queue the IPv6 probe.");
            return reply.Task.WaitAsync(cancel);
        }

        async Task ReplyIpv6(bool reachable) => (await ipv6Requests.Reader.ReadAsync(token)).SetResult(reachable);

        async Task Reply(string status)
        {
            using var client=await server.AcceptTcpClientAsync(token);
            using var stream=client.GetStream();
            using var reader=new StreamReader(stream,Encoding.ASCII,leaveOpen:true);
            if (await reader.ReadLineAsync(token)!="GET /api/health HTTP/1.1")
                throw new IOException("Unexpected service request from the title bar.");
            while (await reader.ReadLineAsync(token) is { Length:>0 }) { }
            const string body="""{"product":"CampusLink","protocol":1}""";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"),token);
        }
    }
}
