using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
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
    internal static async Task RunAsync(string? preview,CancellationToken token)
    {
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

        var window=new MoonlightWindow(null,Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).Window;
        var root=(ScrollViewer)window.Content;
        root.Measure(new Size(525,450));
        root.Arrange(new Rect(0,0,525,450));
        root.UpdateLayout();
        var start=Descendants<Button>(root).Single(x=>Equals(x.Content,"开始串流"));
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Descendants<TextBlock>(root).Any(x=>x.Text.StartsWith("请输入可路由",StringComparison.Ordinal)),
            "Clicking Start without an address did not explain how to continue.");
        if (preview is not null)
        {
            var input=Descendants<TextBox>(root).Single(x=>AutomationProperties.GetName(x)=="Sunshine 主机");
            input.Text="desktop.example.net";
            window.WindowStartupLocation=WindowStartupLocation.Manual;
            window.Left=-32000;
            window.Top=-32000;
            window.ShowActivated=false;
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            root.UpdateLayout();
            var image=new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth),(int)Math.Ceiling(window.ActualHeight),
                96,96,PixelFormats.Pbgra32);
            image.Render(window);
            var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file=File.Create(preview);
            png.Save(file);
        }
        window.Close();
        Console.WriteLine("PASS IPv6-only control hop, offline failure, Moonlight argument handoff and required host feedback");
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
