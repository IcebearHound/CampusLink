using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ellipse=System.Windows.Shapes.Ellipse;
using CampusLink.App;
using CampusLink.Core;

internal static class NearbyUiProbe
{
    private sealed class Fixture(string? output) : App
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            try
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await Exercise(output,timeout.Token);
                Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
        }
    }

    internal static int Run(string? output)
    {
        var app=new Fixture(output) { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        foreach (string resource in new[] {"Palettes/Light.xaml","Theme.xaml"})
            app.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new($"pack://application:,,,/CampusLink;component/{resource}")});
        return app.Run();
    }

    private static async Task Exercise(string? output,CancellationToken token)
    {
        var root=Directory.CreateTempSubdirectory("campuslink-nearby-ui-");
        var route=new NearbyBluetooth.Route(0xdeadbeef1122,987654);
        var packet=NearbyBluetooth.Encode(route);
        Check(packet.Length==26 && NearbyBluetooth.Decode(packet)==route && NearbyBluetooth.Decode(packet[..^1]) is null &&
            NearbyBluetooth.Decode(NearbyBluetooth.Encode(route with {Address=0})) is null,
            "Bluetooth advert carries a Classic route and invitation tag within the legacy BLE payload limit");
        var profile=new Profile(root.FullName);
        profile.Settings.ShowWorkspaceInThisPc=false;
        var main=new MainWindow(new RelayState(profile),new Uri("http://127.0.0.1:1/"));
        try
        {
            main.Show();
            main.UpdateLayout();
            Click(main,"先继续，稍后检查");
            main.UpdateLayout();
            if (output is not null) Directory.CreateDirectory(output);
            Click(main,"加入配对");
            var join=await Dialog("加入");
            var code=Find<PairCodeInput>(join).Single();
            Check(Find<Ellipse>(code).Count(e=>e.IsVisible)==8,"join shows eight empty code dots");
            await Capture(join,"pair-code-empty.png");
            code.Editor.Text="o123-abcd";
            code.Editor.CaretIndex=code.Editor.Text.Length;
            Check(string.Concat(Find<TextBlock>(code).Where(t=>t.IsVisible).Select(t=>t.Text))=="0123ABCD",
                "one editor displays all eight normalized characters");
            await Capture(join,"pair-code-filled.png");
            code.Editor.Text="https://icebearhound.github.io/CampusLink/#room=0123ABCD";
            Check(Find<Ellipse>(code).All(e=>!e.IsVisible) && code.Editor.IsVisible &&
                Buttons(join).Single(b=>Name(b)=="加入").IsEnabled,"pasted invitations use the regular editable input");
            join.Close();

            Click(main,"附近配对");
            var options=await Dialog("让对方找到我");
            if (!Buttons(options).Any(b=>Name(b)=="改用离线链接")) throw new IOException("Missing offline-link fallback.");
            Check(Find<TextBlock>(options).Any(t=>t.Text.Contains("不要求两台电脑连接同一 Wi-Fi")),
                "nearby entry explains independent Bluetooth pairing");
            await Capture(options,"nearby-options.png");

            Click(options,"让对方找到我");
            var advertise=await ByText("等待附近的电脑");
            await Task.Delay(1250,token);
            var radioStatus=await WaitForText(advertise,t=>t.StartsWith("局域网和蓝牙发现") ||
                t.StartsWith("正在局域网广播") || t.StartsWith("正在通过蓝牙等待连接"));
            Check(Find<TextBlock>(advertise).Any(t=>t.Text.Length==6 && t.Text.All(char.IsAsciiDigit)),
                "advertising UI displays a temporary device number");
            await Capture(advertise,"nearby-visible.png");
            Console.WriteLine("HOST "+radioStatus);
            Click(advertise,"取消配对");
            await Until(()=>!main.WebSessionBusy,"advertiser cancellation");

            Click(main,"附近配对");
            Click(await Dialog("查找设备"),"查找设备");
            var scan=await Dialog("请求连接");
            Check(!Buttons(scan).Single(b=>Name(b)=="请求连接").IsEnabled,
                "without a selected device, the scanner cannot start a connection");
            await Capture(scan,"nearby-search.png");
            Click(scan,"取消配对");
            await Until(()=>!main.WebSessionBusy,"scanner cancellation");

            using var check=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await NearbyDiscovery.ScanAsync(NearbySubnet.Available(),_=>{},check.Token); }
            catch(OperationCanceledException) when(check.IsCancellationRequested) { }
            Check(!main.DeviceConnected,"offline onboarding, nearby entry, broadcast and scan cancellation, and link fallback");

            using var pending=CancellationTokenSource.CreateLinkedTokenSource(token);
            Window? verification=null;
            bool? preferLan=null;
            var confirm=BrowserWorkspace.ShowNearbyVerification(main.Requests,"0123 4567",true,
                value=>preferLan=value,pending.Token,window=>verification=window);
            var popup=verification ?? throw new IOException("Bluetooth verification dialog did not open.");
            await Capture(popup,"nearby-confirm-bluetooth.png");
            var preference=Find<CheckBox>(popup).Single();
            Check(popup.ShowInTaskbar && main.Requests.Contains(popup) && preference.IsChecked==true,
                "Bluetooth verification opens an independent request with LAN preference enabled");
            preference.IsChecked=false;
            Click(popup,"一致，允许连接");
            Check(await confirm && preferLan==false && !preference.IsEnabled,
                "Bluetooth-only preference is captured when approving the code");
            popup.Close();
            Check(popup.WindowState==WindowState.Minimized && main.Requests.Contains(popup),
                "an approved code remains accessible while the other device decides");
            pending.Cancel();
            popup.Close();
            Check(!main.Requests.Contains(popup),"the request is removed after the pairing handshake");
        }
        finally
        {
            profile.Settings.TrayOnClose=false;
            main.Close();
        }

        Task<Window> Dialog(string button) => WindowMatching(w=>Buttons(w).Any(b=>Name(b)==button),button);
        Task<Window> ByText(string heading) => WindowMatching(w=>Find<TextBlock>(w).Any(t=>t.Text==heading),heading);
        async Task<Window> WindowMatching(Func<Window,bool> match,string reason)
        {
            Window? result=null;
            await Until(()=> (result=Application.Current.Windows.OfType<Window>()
                .FirstOrDefault(w=>w.Owner==main && w.IsVisible && match(w))) is not null,reason);
            return result!;
        }
        async Task<string> WaitForText(Window window,Func<string,bool> match)
        {
            await Until(()=>Find<TextBlock>(window).Any(t=>match(t.Text)),"host LAN or BLE status");
            return Find<TextBlock>(window).Select(t=>t.Text).First(match);
        }
        async Task Until(Func<bool> condition,string reason)
        {
            using var step=CancellationTokenSource.CreateLinkedTokenSource(token);
            step.CancelAfter(TimeSpan.FromSeconds(5));
            try { while (!condition()) await Task.Delay(30,step.Token); }
            catch(OperationCanceledException) { throw new IOException("Timed out waiting for "+reason); }
        }
        async Task Capture(Window window,string name)
        {
            if (output is null) return;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var surface=(FrameworkElement)window.Content;
            var rect=new Rect(new Size(surface.ActualWidth,surface.ActualHeight));
            var frame=new DrawingVisual();
            using (var drawing=frame.RenderOpen())
            {
                drawing.DrawRectangle(window.Background,null,rect);
                drawing.DrawRectangle(new VisualBrush(surface),null,rect);
            }
            var bitmap=new RenderTargetBitmap((int)rect.Width,(int)rect.Height,96,96,PixelFormats.Pbgra32);
            bitmap.Render(frame);
            var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var file=File.Create(Path.Combine(output,name));
            png.Save(file);
        }
    }

    private static void Click(DependencyObject scope,string label)
    {
        var button=Buttons(scope).Single(b=>Name(b)==label);
        if (!button.IsEnabled) throw new IOException("Disabled button: "+label);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    private static string Name(Button b) => AutomationProperties.GetName(b) is { Length:>0 } name ? name : b.Content?.ToString() ?? "";
    private static System.Collections.Generic.IEnumerable<Button> Buttons(DependencyObject scope) => Find<Button>(scope).Where(b=>b.IsVisible);
    private static System.Collections.Generic.IEnumerable<T> Find<T>(DependencyObject root) where T:DependencyObject
    {
        if (root is T item) yield return item;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(root,i))) yield return child;
    }
    private static void Check(bool condition,string name)
    {
        if (!condition) throw new IOException(name);
        Console.WriteLine("PASS "+name);
    }
}
