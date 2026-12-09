using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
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
        var profile=new Profile(Directory.CreateTempSubdirectory("campuslink-titlebar-").FullName);
        profile.Settings.FirstRunGuideCompleted=true;
        profile.Settings.ShowWorkspaceInThisPc=false;
        var window=new MainWindow(new RelayState(profile),service)
        { ShowActivated=false, ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.Manual, Left=30, Top=30 };
        window.Width=window.MinWidth;
        window.Show();
        var device=(TextBlock)window.FindName("TitleDeviceStatus");
        var cloud=(TextBlock)window.FindName("TitleCloudStatus");
        var deviceDot=(Ellipse)window.FindName("TitleDeviceDot");
        var cloudDot=(Ellipse)window.FindName("TitleCloudDot");
        if (device.Text!="设备 · 未连接" || cloud.Text!="Cloudflare · 检测中" || !Equals(cloudDot.Fill,window.FindResource("InputLine")))
            throw new IOException("The title bar must distinguish a pending cloud check from a cloud outage.");

        await Reply("503 Unavailable");
        await ExpectCloud("不可用","Warn");
        window.UpdateLayout();
        var pairingButton=Elements<Button>(window).First(b=>Equals(b.Content,"配对设备"));
        double cloudRight=cloud.TranslatePoint(new Point(cloud.ActualWidth,0),window).X;
        double controlsLeft=pairingButton.TranslatePoint(new Point(0,0),window).X;
        if (output is not null)
        {
            Directory.CreateDirectory(output);
            await SaveWindow(window,Path.Combine(output,"status-light-minimum.png"));
        }
        if (!cloud.IsVisible || cloudRight>controlsLeft)
            throw new IOException($"The title-bar lights end at {cloudRight}, controls start at {controlsLeft}, window width is {window.ActualWidth}.");

        // Recover on the same workbench without navigating to the pairing page.
        await Reply("200 OK");
        await ExpectCloud("可用","Success");
        if (device.Text!="设备 · 未连接" || !Equals(deviceDot.Fill,window.FindResource("InputLine")))
            throw new IOException("Cloud health must not imply a connected device.");
        app.Resources.MergedDictionaries[0]=StatusPalette("Dark");
        window.Width=1070;
        window.UpdateLayout();
        if (!Equals(cloudDot.Fill,window.FindResource("Success"))) throw new IOException("The status light did not follow the new theme.");
        if (output is not null) await SaveWindow(window,Path.Combine(output,"status-dark-default.png"));

        window.Hide();
        window.Show();
        await Reply("503 Unavailable");
        await ExpectCloud("不可用","Warn");
        Console.WriteLine("PASS title-bar layout, cloud checking/outage/recovery, independent device state, theme change, and refresh on reopening");

        async Task ExpectCloud(string status,string brush)
        {
            while (cloud.Text!="Cloudflare · "+status) await Task.Delay(25,token);
            if (!Equals(cloudDot.Fill,window.FindResource(brush))) throw new IOException("Wrong light color for "+status);
        }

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
