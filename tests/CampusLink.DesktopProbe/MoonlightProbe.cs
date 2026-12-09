using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.App;

internal static class MoonlightProbe
{
    internal static async Task CheckBundleAsync(string portableZip,string? preview,CancellationToken token)
    {
        string temporary=Path.GetFullPath(Path.GetTempPath());
        string root=Directory.CreateTempSubdirectory("CampusLink-Bundle-").FullName;
        try
        {
            string app=Path.Combine(root,"app"), profile=Path.Combine(root,"profile");
            Directory.CreateDirectory(Path.Combine(app,"StreamComponents"));
            using (var package=ZipFile.OpenRead(portableZip))
            {
                foreach (var component in new[] { BundledStreaming.Host,BundledStreaming.Client })
                {
                    var entry=package.GetEntry("StreamComponents/"+component.Archive)
                        ?? throw new IOException("Missing bundled "+component.Archive);
                    entry.ExtractToFile(Path.Combine(app,"StreamComponents",component.Archive));
                }
                Check(package.GetEntry("docs/licenses/Streaming-Components.md") is not null &&
                    package.GetEntry("docs/licenses/Moonlight-VPlus-GPL-3.0.txt") is not null,"Missing third-party license or source notice.");
            }
            var bundle=new BundledStreaming(profile,app);
            string client=await bundle.PrepareAsync(BundledStreaming.Client,token);
            string host=await bundle.PrepareAsync(BundledStreaming.Host,token);
            Check(MoonlightStream.IsAdaptiveClient(client) && MoonlightStream.AdaptiveEnabled(client),
                "Bundled Moonlight V+ is not ready for automatic bitrate.");
            string conf=Path.Combine(Path.GetDirectoryName(host)!,"config","sunshine.conf");
            string text=File.ReadAllText(conf);
            Check(new[] { "address_family = both","upnp = disabled","origin_web_ui_allowed = pc",
                    "lan_encryption_mode = 2","wan_encryption_mode = 2" }.All(text.Contains),
                "Bundled host is missing IPv6 listener or protection defaults.");
            string ini=Path.Combine(Path.GetDirectoryName(client)!,"Moonlight Game Streaming Project","Moonlight.ini");
            File.WriteAllText(ini,"[General]\nsunshineabr=false\n");
            File.AppendAllText(conf,"\nsunshine_name = Preserved\n");
            Check(client==await bundle.PrepareAsync(BundledStreaming.Client,token) &&
                !MoonlightStream.AdaptiveEnabled(client),"The component reinstated ABR over a saved preference.");
            Check(host==await bundle.PrepareAsync(BundledStreaming.Host,token) &&
                File.ReadAllText(conf).Contains("sunshine_name = Preserved",StringComparison.Ordinal),
                "The component discarded an edited host configuration.");
            var window=new MoonlightWindow(null,profile,app).Window;
            var content=(ScrollViewer)window.Content;
            content.Measure(new Size(525,525));
            content.Arrange(new Rect(0,0,525,525));
            content.UpdateLayout();
            var local=Descendants<Expander>(content).Single(x=>Equals(x.Header,"本机作为被控端"));
            local.IsExpanded=true;
            content.UpdateLayout();
            Check(Descendants<TextBlock>(content).Any(x=>x.Text=="内置 Moonlight V+") &&
                Descendants<Button>(content).Any(x=>Equals(x.Content,"启动内置 Sunshine")),
                "The bundled client and host were not offered without separate installation.");
            var secondary=Descendants<CheckBox>(content).Single(x=>Equals(x.Content,"串流虚拟副屏"));
            var hint=Descendants<TextBlock>(content).Single(x=>x.Text.Contains("共用键鼠和焦点",StringComparison.Ordinal));
            Check(secondary.IsChecked==false && hint.Visibility==Visibility.Collapsed,
                "The virtual display changed the existing host default.");
            secondary.IsChecked=true;
            Check(hint.Visibility==Visibility.Visible,"Selecting the secondary display did not reveal its requirements.");
            var panel=BundledStreamHost.ControlPanelCommand(host);
            Check(File.Exists(panel.FileName) && panel.ArgumentList.SequenceEqual(new[] { "--url=https://localhost:47990/config" }),
                "Driver setup must open the bundled desktop panel with its driver bridge.");
            if (preview is not null) await CaptureAsync(window,preview);
            window.Close();
            Console.WriteLine("PASS Windows ZIP runtime archives, retained preferences, virtual-secondary command, and driver panel");
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(root))==Path.TrimEndingDirectorySeparator(temporary) && Directory.Exists(root))
                Directory.Delete(root,true);
        }
    }

    internal static async Task RunAsync(string? preview,CancellationToken token)
    {
        string host=Path.Combine(Path.GetTempPath(),"Sunshine Fixture","sunshine.exe");
        Check(BundledStreamHost.Command(host,false).ArgumentList.Count==0 &&
            BundledStreamHost.Command(host,true).ArgumentList.SequenceEqual(
                new[] { "output_name=ZakoHDR","display_device_prep=ensure_secondary","capture=ddx","capture_target=display" }),
            "The bundled host did not request the virtual display as an extended secondary.");

        foreach (string value in new[] { "192.0.2.4","192.0.2.4:47989","[::ffff:192.0.2.4]","::192.0.2.4",
            "fe80::1%4","ff02::1","::","[::]","[2001:db8::1]:65515","[2001:db8::1]:+47989",
            "https://home.example","home.example/path","-fps","home..example","home.example:0","home.example:abc" })
            Check(!SunshineTarget.TryParse(value,out _),$"Accepted invalid host: {value}");
        Check(SunshineTarget.TryParse("  2001:0db8::2  ",out var literal) &&
            literal.Host=="2001:db8::2" && literal.Port==47989,"IPv6 normalization/default port");
        Check(SunshineTarget.TryParse("Home.Example.:48100",out var dns) &&
            dns.Host=="home.example." && dns.Port==48100,"DDNS normalization/custom port");

        using var listener=new TcpListener(IPAddress.IPv6Loopback,0);
        listener.Start();
        var ep=(IPEndPoint)listener.LocalEndpoint;
        Check(SunshineTarget.TryParse($"[::1]:{ep.Port}",out var loopback),"Bracketed IPv6 with custom port");
        var resolved=await loopback.ResolveAsync(token);
        Check(IPAddress.IPv6Loopback.Equals(resolved),"IPv6 resolved to a different address");
        await loopback.CheckControlPortAsync(resolved!,token);
        using var accepted=await listener.AcceptSocketAsync(token);
        Check(accepted.RemoteEndPoint is IPEndPoint remote && IPAddress.IPv6Loopback.Equals(remote.Address),
            "Control port check did not connect over IPv6");
        listener.Stop();
        try
        {
            await loopback.CheckControlPortAsync(resolved!,token);
            throw new IOException("An offline Sunshine control port was accepted.");
        }
        catch (SocketException ex) when (ex.SocketErrorCode==SocketError.ConnectionRefused) { }

        string path=Path.Combine(Path.GetTempPath(),"Moonlight Fixture","Moonlight.exe");
        string target=loopback.MoonlightAddress(resolved!);
        var pair=MoonlightStream.Command(path,target,true,MoonlightQuality.Smooth,true);
        Check(!pair.UseShellExecute && pair.FileName==path && pair.WorkingDirectory==Path.GetDirectoryName(path) &&
            pair.ArgumentList.SequenceEqual(new[] { "pair",$"[::1]:{ep.Port}" }),"Pair command altered its executable or target");
        foreach (var (preset,resolution,fps,bitrate) in new[]
        {
            (MoonlightQuality.Stable,"--1080","60","15000"),(MoonlightQuality.Sharp,"--1440","60","30000"),
            (MoonlightQuality.Smooth,"--1440","120","50000")
        })
        {
            var info=MoonlightStream.Command(path,target,false,preset,true);
            Check(info.ArgumentList.SequenceEqual(new[] { "stream",resolution,"--fps",fps,"--bitrate",bitrate,
                "--video-codec","auto","--video-decoder","hardware","--vsync","--frame-pacing","--no-hdr","--no-yuv444",
                "--absolute-mouse","--no-quit-after","--performance-overlay",target,"Desktop" }),$"Incorrect {preset} arguments");
        }
        Check(MoonlightStream.Command(path,target,false,MoonlightQuality.ClientSettings,false).ArgumentList.SequenceEqual(
            new[] { "stream","--absolute-mouse","--no-quit-after","--no-performance-overlay",target,"Desktop" }),
            "Custom mode overrode Moonlight's video settings.");
        Check(MoonlightStream.Command(path,target,false,MoonlightQuality.Adaptive,true).ArgumentList.SequenceEqual(
            new[] { "stream","--absolute-mouse","--no-quit-after","--performance-overlay",target,"Desktop" }),
            "Adaptive mode must preserve the V+ client limits and not invent an ABR launch flag.");
        const string application="记事本 \u0022Project A\u0022";
        var named=MoonlightStream.Command(path,target,false,MoonlightQuality.Stable,true,"  "+application+"  ");
        Check(named.ArgumentList[^1]==application && named.ArgumentList[^2]==target &&
            named.ArgumentList.Count==MoonlightStream.Command(path,target,false,MoonlightQuality.Stable,true).ArgumentList.Count,
            "The named application must replace Desktop as a single argument.");
        Check(MoonlightStream.Command(path,target,true,MoonlightQuality.Smooth,true,application).ArgumentList.SequenceEqual(pair.ArgumentList),
            "Pairing should not take a stream application.");
        foreach (string invalid in new[] { "--help","记事本\nDesktop",new string('x',257) })
        {
            try
            {
                MoonlightStream.Command(path,target,false,MoonlightQuality.Adaptive,true,invalid);
                throw new IOException("Invalid application name was handed to Moonlight.");
            }
            catch (ArgumentException) { }
        }
        Check(JsonSerializer.Deserialize<MoonlightPreferences>("{}")?.Application=="" &&
            JsonSerializer.Deserialize<MoonlightPreferences>(JsonSerializer.Serialize(
                new MoonlightPreferences(Application:application)))?.Application==application,
            "Moonlight preferences did not round-trip the target while retaining the old default.");
        CheckAdaptiveSettings();

        var window=new MoonlightWindow(null,Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).Window;
        var root=(ScrollViewer)window.Content;
        root.Measure(new Size(525,450));
        root.Arrange(new Rect(0,0,525,450));
        root.UpdateLayout();
        var mode=Descendants<ComboBox>(root).Single(x=>AutomationProperties.GetName(x)=="串流画质");
        Check(Equals(mode.SelectedValue,MoonlightQuality.Adaptive),"Adaptive mode is not the default.");
        var start=Descendants<Button>(root).Single(x=>Equals(x.Content,"开始串流"));
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Descendants<TextBlock>(root).Any(x=>x.Text.StartsWith("请输入可路由",StringComparison.Ordinal)),
            "Clicking Start without an address did not explain how to continue.");
        var input=Descendants<TextBox>(root).Single(x=>AutomationProperties.GetName(x)=="Sunshine 主机");
        var targetApp=Descendants<TextBox>(root).Single(x=>AutomationProperties.GetName(x)=="Sunshine 应用（可选）");
        input.Text="desktop.example.net";
        Check(targetApp.Text=="","Desktop is no longer the default target on fresh profiles.");
        targetApp.Text="--help";
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Descendants<TextBlock>(root).Any(x=>x.Text.StartsWith("请输入 Sunshine 应用",StringComparison.Ordinal)),
            "Invalid application names did not get a useful error before starting the client.");
        if (preview is not null)
        {
            targetApp.Text="记事本";
            await CaptureAsync(window,preview);
        }
        window.Close();
        Console.WriteLine("PASS IPv6-only control hop, Desktop and named application handoff, V+ ABR opt-in and default adaptive mode");
    }

    private static async Task CaptureAsync(Window window,string preview)
    {
        window.WindowStartupLocation=WindowStartupLocation.Manual;
        window.Left=-32000;
        window.Top=-32000;
        window.ShowActivated=false;
        window.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        var image=new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth),(int)Math.Ceiling(window.ActualHeight),96,96,PixelFormats.Pbgra32);
        image.Render(window);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file=File.Create(preview);
        png.Save(file);
    }

    private static void CheckAdaptiveSettings()
    {
        string root=Directory.CreateTempSubdirectory("CampusLink-Moonlight-").FullName;
        const string organization="Moonlight Game Streaming Project";
        string portable=Path.Combine(root,"portable.dat");
        string fallback=Path.Combine(root,organization+".ini");
        string appDirectory=Path.Combine(root,organization);
        string ini=Path.Combine(appDirectory,"Moonlight.ini");
        string client=Path.Combine(root,"Moonlight.exe");
        try
        {
            Directory.CreateDirectory(appDirectory);
            File.WriteAllText(portable,"");
            Check(!MoonlightStream.AdaptiveEnabled(client),"A fresh V+ profile treated ABR as enabled.");
            File.WriteAllText(fallback,"[General]\nsunshineabr=true\n");
            Check(MoonlightStream.AdaptiveEnabled(client),"The portable organization preference was ignored.");
            File.WriteAllText(ini,"[General]\nsunshineabr=false\n");
            Check(!MoonlightStream.AdaptiveEnabled(client),"An explicit ABR opt-out lost to the fallback.");
            File.WriteAllText(ini,"[General]\nsunshineabr=true\n");
            Check(MoonlightStream.AdaptiveEnabled(client),"An enabled V+ portable ABR preference was missed.");
            Check(File.ReadAllText(ini)=="[General]\nsunshineabr=true\n","Detection changed the V+ preference.");
        }
        finally
        {
            File.Delete(ini);
            File.Delete(fallback);
            File.Delete(portable);
            Directory.Delete(appDirectory);
            Directory.Delete(root);
        }
    }

    private static System.Collections.Generic.IEnumerable<T> Descendants<T>(DependencyObject item) where T : DependencyObject
    {
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(item);i++)
        {
            DependencyObject child=VisualTreeHelper.GetChild(item,i);
            if (child is T match) yield return match;
            foreach (T nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Check(bool condition,string message)
    { if (!condition) throw new IOException(message); }
}
