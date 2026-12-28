using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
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
            // Simulate both legacy cache entries. The host firewall exception
            // and Sunshine configuration are tied to the unmodified path.
            Check(host==Path.Combine(profile,"stream-components","Sunshine.v2026.1202.Portable-x64","Sunshine","sunshine.exe")
                && host==bundle.HostPath,"Host upgrade would invalidate existing firewall rules.");
            foreach (var component in new[] { BundledStreaming.Host,BundledStreaming.Client })
            {
                string install=Path.Combine(profile,"stream-components",component.Folder);
                File.Delete(Path.Combine(install,BundledStreaming.RevisionFile));
                File.WriteAllText(Path.Combine(install,component.Executable),"legacy");
            }
            Check(client==await bundle.PrepareAsync(BundledStreaming.Client,token) &&
                !MoonlightStream.AdaptiveEnabled(client),"The component reinstated ABR over a saved preference.");
            Check(host==await bundle.PrepareAsync(BundledStreaming.Host,token) &&
                File.ReadAllText(conf).Contains("sunshine_name = Preserved",StringComparison.Ordinal),
                "The component discarded an edited host configuration.");
            Check(new FileInfo(host).Length>1024 && new FileInfo(client).Length>1024,
                "The old streaming executable survived a component upgrade.");
            string snapshot=Path.Combine(Path.GetDirectoryName(conf)!,"original_display_settings.json");
            File.WriteAllText(snapshot,"previous display mode");
            BundledStreamHost.PrepareDisplayRecovery(host,managed:true);
            BundledStreamHost.PrepareDisplayRecovery(host,managed:true);
            Check(!File.Exists(snapshot),"An upgraded managed host would restore the old display mode on startup.");
            BundledStreamHost.PrepareDisplayRecovery(host,managed:false);
            Check(File.ReadAllText(snapshot)=="previous display mode","A managed connection lost standalone display recovery.");
            const string savedPreferences="[General]\nwidth=2560\nheight=1440\nscreencombinationmode=3\nstreamresolutionscale=true\nremotefps=true\nremotefpsrate=60\npointerregionlock=2\n[hosts]\n1\\hostname=测试电脑\n";
            File.WriteAllText(ini,savedPreferences);
            var warming=bundle.WarmManagedClientAsync();
            string managed=await bundle.PrepareAsync(BundledStreaming.Client,token,managedClient:true);
            await warming;
            Check(Directory.GetFiles(Path.GetDirectoryName(managed)!,"*",SearchOption.AllDirectories).Length==
                Directory.GetFiles(Path.GetDirectoryName(client)!,"*",SearchOption.AllDirectories).Length-1,
                "Only the standalone clipboard helper should be omitted from the managed client.");
            string managedIni=Path.Combine(Path.GetDirectoryName(managed)!,"Moonlight Game Streaming Project","Moonlight.ini");
            var expected=File.ReadAllLines(ini);
            expected[3]="screencombinationmode=-1";
            expected[4]="streamresolutionscale=false";
            expected[5]="remotefps=false";
            expected[7]="pointerregionlock=1";
            Check(File.ReadAllLines(managedIni).SequenceEqual(expected.Take(1).Append("autoupdatecheck=false").Append("mdns=false")
                .Append("confwarnings=false").Append("connwarnings=false").Append("overlaymenuplacement=0").Append("sunshineabr=true").Concat(expected.Skip(1))) && File.ReadAllText(ini)==savedPreferences,
                "The managed client must ignore copied scaling, layout and FPS overrides without disturbing standalone preferences.");
            File.WriteAllText(managedIni,savedPreferences.Replace("pointerregionlock=2\n","",StringComparison.Ordinal)
                .Replace("screencombinationmode=3","sunshineabr=false\nconfwarnings=true\ncustomscreenmode=3",StringComparison.Ordinal));
            await bundle.PrepareAsync(BundledStreaming.Client,token,managedClient:true);
            Check(File.ReadAllLines(managedIni).SequenceEqual(new[] { "[General]", "autoupdatecheck=false", "mdns=false", "connwarnings=false", "pointerregionlock=1", "overlaymenuplacement=0", "screencombinationmode=-1",
                "width=2560", "height=1440", "sunshineabr=true", "confwarnings=false", "customscreenmode=3", "streamresolutionscale=false",
                "remotefps=false", "remotefpsrate=60", "[hosts]", "1\\hostname=测试电脑" }),
                "An existing managed profile must skip the hidden launch warning and ignore its saved 60 FPS override.");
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
            if (preview is not null) await CaptureAsync(window,preview);
            window.Close();
            Console.WriteLine("PASS Windows ZIP supplies both runtime archives, ABR defaults, protected host defaults, and retained local preferences");
        }
        finally
        {
            if (Path.GetDirectoryName(Path.GetFullPath(root))==Path.TrimEndingDirectorySeparator(temporary) && Directory.Exists(root))
                Directory.Delete(root,true);
        }
    }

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

        Check(SunshineTarget.TryParse("[::1]:65514",out var upper) && upper.Port==65514,
            "Highest Sunshine base port must leave room for offset ports.");
        using var listener=new TcpListener(IPAddress.IPv6Loopback,0);
        // Windows can assign ephemeral ports all the way to 65535, outside Sunshine's base port range.
        IPEndPoint ep;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            listener.Start();
            ep=(IPEndPoint)listener.LocalEndpoint;
            if (ep.Port is >=1029 and <=65514) break;
            listener.Stop();
        }
        Check(SunshineTarget.TryParse($"[::1]:{ep.Port}",out var loopback),$"Bracketed IPv6 with custom port {ep.Port}");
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
        var display=new MoonlightDisplay(new(2560,1600),165);
        var pair=MoonlightStream.Command(path,target,true,MoonlightQuality.Adaptive,true,display,gameMouse:true);
        var game=MoonlightStream.Command(path,target,false,MoonlightQuality.Adaptive,true,display,gameMouse:true);
        Check(game.ArgumentList.Count(arg=>arg=="--no-absolute-mouse")==1 && !game.ArgumentList.Contains("--absolute-mouse"),
            "Standalone game streams must select only relative mouse input.");
        Check(!pair.UseShellExecute && pair.FileName==path && pair.WorkingDirectory==Path.GetDirectoryName(path) &&
            pair.ArgumentList.SequenceEqual(new[] { "pair",$"[::1]:{ep.Port}" }),"Pair command altered its executable or target");
        foreach (var (preset,resolution,fps,bitrate) in new[]
        {
            (MoonlightQuality.Stable,"--1080","60","15000"),(MoonlightQuality.Sharp,"--1440","60","30000"),
            (MoonlightQuality.Smooth,"--1440","120","50000")
        })
        {
            var info=MoonlightStream.Command(path,target,false,preset,true,display);
            Check(info.ArgumentList.SequenceEqual(new[] { "stream",resolution,"--fps",fps,"--bitrate",bitrate,
                "--video-codec","auto","--video-decoder","hardware","--vsync","--frame-pacing","--no-hdr","--no-yuv444",
                "--absolute-mouse","--no-quit-after","--performance-overlay",target,"Desktop" }),$"Incorrect {preset} arguments");
        }
        Check(MoonlightStream.Command(path,target,false,MoonlightQuality.ClientSettings,false,display).ArgumentList.SequenceEqual(
            new[] { "stream","--absolute-mouse","--no-quit-after","--no-performance-overlay",target,"Desktop" }),
            "Custom mode overrode Moonlight's video settings.");
        Check(MoonlightStream.Command(path,target,false,MoonlightQuality.Adaptive,true).ArgumentList.SequenceEqual(
            new[] { "stream","--fps","60","--absolute-mouse","--no-quit-after","--performance-overlay",target,"Desktop" }),
            "Adaptive mode must use a 60 FPS tier and preserve Moonlight's resolution if no display mode is available.");
        foreach (var (width,height,resolution) in new[]
        {
            (1920,1080,"1920x1080"),(2560,1600,"2560x1600"),(3440,1440,"3440x1440"),
            (3840,2160,"3840x2160"),(5120,2880,"3840x2160"),(2880,5120,"2160x3840"),
            (1365,767,"1364x766")
        })
        {
            var command=MoonlightStream.Command(path,target,false,MoonlightQuality.Adaptive,true,new(new(width,height),0));
            Check(command.ArgumentList.SequenceEqual(new[] { "stream","--resolution",resolution,"--fps","60",
                "--absolute-mouse","--no-quit-after","--performance-overlay",target,"Desktop" }),
                $"Automatic settings for {width}x{height} did not match the display or overrode bitrate.");
        }
        foreach (var (refresh,fps) in new[] {
            (1u,"60"),(24u,"30"),(48u,"30"),(59u,"60"),(75u,"60"),(100u,"90"),(119u,"120"),
            (144u,"144"),(150u,"150"),(165u,"165"),(180u,"180"),(240u,"240"),(500u,"240")
        })
        {
            var command=MoonlightStream.Command(path,target,false,MoonlightQuality.Adaptive,true,display with { RefreshHz=refresh });
            Check(command.ArgumentList.SequenceEqual(new[] { "stream","--resolution","2560x1600","--fps",fps,
                "--absolute-mouse","--no-quit-after","--performance-overlay",target,"Desktop" }),
                $"Automatic frame rate for {refresh} Hz did not match the display or overrode bitrate.");
        }
        Check(MoonlightStream.Command(path,target,false,MoonlightQuality.Adaptive,true,display,adaptiveFps:150).ArgumentList
            .SequenceEqual(new[] { "stream","--resolution","2560x1600","--fps","150",
                "--absolute-mouse","--no-quit-after","--performance-overlay",target,"Desktop" }),
            "Reconnecting at a lower FPS must keep the chosen resolution and automatic bitrate.");
        var viewer=new MoonlightDisplay(new(2560,1440),165);
        var source=StreamSourceSize.FromProbeLine("[2026-12-10 13:21:10.098]: Info: Desktop resolution [2560x1600], Desktop format [DXGI]");
        Check(source==new StreamSourceSize(2560,1600) && StreamSourceSize.Decode(source.Value.Encode())==source &&
            StreamSourceSize.Decode([0,0,16,9]) is null && StreamSourceSize.Decode([0,0,0]) is null &&
            StreamSourceSize.FromProbeLine("[...]: Info: Client requested stream resolution (clientViewport): 2560x1440") is null,
            "The source size must be bounded and distinct from the client-requested stream dimensions.");
        var nativeModes=MoonlightStream.ManagedResolutions(viewer,source);
        Check(nativeModes.Select(mode=>mode.Size).SequenceEqual(new System.Drawing.Size[] {
            new(2560,1600),new(1920,1200),new(1440,900) }) && nativeModes.All(mode=>mode.RefreshHz==165),
            "A 16:10 host must use its full source dimensions and keep this shape when lowering quality.");
        Check(MoonlightStream.ManagedResolutions(viewer,null)[0]==viewer &&
            MoonlightStream.ManagedResolutions(viewer,new(5120,2880))[0].Size==new System.Drawing.Size(3840,2160),
            "Missing source sizes must use the viewer size, and very large sources must fit within 4K.");
        var managed=MoonlightStream.ManagedCommand(path,target,nativeModes[0],165,80_000);
        const string center="SDL_MOUSE_RELATIVE_MODE_CENTER";
        var relative=MoonlightStream.ManagedCommand(path,target,nativeModes[0],165,80_000,gameMouse:true);
        Check(managed.Environment[center]=="0" && relative.Environment[center]=="0" &&
            relative.ArgumentList.Contains("--no-absolute-mouse") && !relative.ArgumentList.Contains("--show-local-cursor") &&
            (game.Environment.TryGetValue(center,out var inherited) ? inherited : null)==Environment.GetEnvironmentVariable(center),
            "Only managed sessions must opt out of SDL center pinning, without disabling game motion.");
        Check(managed.ArgumentList.Contains("--no-performance-overlay") && !managed.ArgumentList.Contains("--performance-overlay"),
            "Managed streaming uses only the CampusLink HUD");
        Check(managed.ArgumentList.Contains("2560x1600") && managed.ArgumentList.Contains("--no-ignore-aspect-ratio") &&
            managed.WindowStyle==System.Diagnostics.ProcessWindowStyle.Hidden && managed.RedirectStandardError,
            "The managed launch must use the full 2560x1600, preserve its aspect ratio, and hide external loading.");
        Check(RemoteStreamPreset.Recommend(new(4,21,4,0,5,0,0))==RemoteStreamPreset.HighRefresh &&
            RemoteStreamPreset.Recommend(new(3,70,15,0,4,0,0))==RemoteStreamPreset.HighRefresh &&
            RemoteStreamPreset.Recommend(new(2,35,31,0,5,0,0))==RemoteStreamPreset.SlowStart &&
            RemoteStreamPreset.Recommend(new(3,10,2,1,5,0,0),complete:false)==RemoteStreamPreset.SlowStart &&
            RemoteStreamPreset.Recommend(new(3,35,26,0,5,0,0))==RemoteStreamPreset.SlowStart &&
            RemoteStreamPreset.Recommend(new(4,3,1,0,3,0,0),complete:false)==RemoteStreamPreset.Cautious &&
            RemoteStreamPreset.Recommend(null)==RemoteStreamPreset.Cautious,
            "The suggested preset did not distinguish usable, poor or unavailable measurements.");
        foreach (var (preset,hz,expectedFps,expectedKbps) in new[] {
            (RemoteStreamPreset.Recommend(null),180u,"180","12000"),
            (RemoteStreamPreset.Recommend(null),165u,"165","12000"),
            (RemoteStreamPreset.Recommend(null),0u,"60","12000"),
            (RemoteStreamPreset.Recommend(new(4,3,1,0,3,0,0),complete:false),240u,"240","12000"),
            (RemoteStreamPreset.Recommend(new(4,3,1,0,5,0,0)),180u,"180","25000"),
            (RemoteStreamPreset.HighRefresh,179u,"180","25000"),
            (RemoteStreamPreset.HighRefresh,165u,"165","25000"),
            (RemoteStreamPreset.HighRefresh,60u,"60","25000"),
            (RemoteStreamPreset.Recommend(new(3,70,15,0,4,0,0)),180u,"180","25000"),
            (RemoteStreamPreset.Recommend(new(2,35,31,0,5,0,0)),180u,"30","9000"),
            (RemoteStreamPreset.Balanced,180u,"60","25000"),
            (RemoteStreamPreset.Sharp,180u,"180","68426") })
        {
            var modes=MoonlightStream.ManagedResolutions(viewer with { RefreshHz=hz },source,preset);
            var policy=new MoonlightQualityPolicy(hz,TimeProvider.System,modes.Length-1,preset.MaxFps,preset.StartMaxFps);
            var args=MoonlightStream.ManagedCommand(path,target,modes[policy.Resolution],policy.Current,policy.Bitrate(preset,modes)).ArgumentList;
            Check(args.Take(7).SequenceEqual(new[] { "stream","--resolution","2560x1600","--fps",expectedFps,"--bitrate",expectedKbps }),
                $"The auto launch for a 2560x1600 desktop must preserve text detail at {expectedFps} FPS / {expectedKbps} kbps.");
        }
        var stable=RemoteStreamPreset.Stable;
        var limited=MoonlightStream.ManagedResolutions(viewer,source,stable);
        var fpsPolicy=new MoonlightQualityPolicy(viewer.RefreshHz,TimeProvider.System,limited.Length-1,stable.MaxFps);
        Check(MoonlightStream.ManagedCommand(path,target,limited[0],fpsPolicy.Current,fpsPolicy.Bitrate(stable,limited)).ArgumentList
            .Take(7).SequenceEqual(new[] { "stream","--resolution","1728x1080","--fps","30","--bitrate","12000" }),
            "The selected preset must constrain the actual launch and retain the host aspect ratio.");
        CheckAdaptiveSettings();

        var window=new MoonlightWindow(null,Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).Window;
        _=new WindowInteropHelper(window).EnsureHandle();
        var currentDisplay=MoonlightStream.DisplayMode(window);
        Check(currentDisplay.Size.Width>0 && currentDisplay.Size.Height>0,"The current display mode did not identify the window's monitor.");
        var root=(ScrollViewer)window.Content;
        root.Measure(new Size(525,450));
        root.Arrange(new Rect(0,0,525,450));
        root.UpdateLayout();
        var mode=Descendants<ComboBox>(root).Single(x=>AutomationProperties.GetName(x)=="串流画质");
        Check(Equals(mode.SelectedValue,MoonlightQuality.Adaptive),"Adaptive mode is not the default.");
        Check(Descendants<CheckBox>(root).Single(x=>Equals(x.Content,"游戏鼠标（相对移动）")).IsChecked==false,
            "The standalone game mouse option must be opt-in.");
        var start=Descendants<Button>(root).Single(x=>Equals(x.Content,"开始串流"));
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Descendants<TextBlock>(root).Any(x=>x.Text.StartsWith("请输入可路由",StringComparison.Ordinal)),
            "Clicking Start without an address did not explain how to continue.");
        if (preview is not null)
        {
            var input=Descendants<TextBox>(root).Single(x=>AutomationProperties.GetName(x)=="Sunshine 主机");
            input.Text="desktop.example.net";
            await CaptureAsync(window,preview);
        }
        window.Close();
        Console.WriteLine($"PASS IPv6-only control hop, Moonlight handoff, automatic video mode and V+ ABR opt-in " +
            $"(current display: {currentDisplay.Size.Width}×{currentDisplay.Size.Height}, {currentDisplay.RefreshHz} Hz)");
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
