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
        foreach (string resource in new[] {"Palettes/Dark.xaml","Theme.xaml"})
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
        profile.Settings.FirstRunGuideCompleted=true;
        var main=new MainWindow(new RelayState(profile),new Uri("http://127.0.0.1:1/"));
        try
        {
            main.Show();
            main.ShowDevicePage();
            main.UpdateLayout();
            if (output is not null) Directory.CreateDirectory(output);
            Click(main,"添加设备");
            var add=await Dialog("创建在线邀请");
            await Until(()=>Buttons(add).Any(b=>Name(b)=="创建在线邀请" &&
                AutomationProperties.GetHelpText(b).Contains("不可用")),"Cloudflare availability check");
            var create=Buttons(add).Single(b=>Name(b)=="创建在线邀请");
            Check(create.IsEnabled && create.Background.Equals(main.FindResource("Inset")),
                "unavailable create is dimmed but remains clickable");
            Click(add,"创建在线邀请");
            var unavailable=await Dialog("使用离线配对");
            Check(Find<TextBlock>(unavailable).Any(t=>t.Text.Contains("无法连接 Cloudflare")),
                "clicking the dimmed action explains the service outage and offers offline pairing");
            Click(unavailable,"重试创建");
            await WaitForText(unavailable,t=>t.Contains("仍无法连接"));
            await Capture(unavailable,"cloud-unavailable.png");
            unavailable.Close();
            Click(main,"添加设备");
            Click(await Dialog("输入配对码或链接"),"输入配对码或链接");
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

            Click(main,"添加设备");
            Click(await Dialog("附近配对"),"附近配对");
            var radar=await Dialog("请求连接");
            await WaitForText(radar,t=>t.EndsWith("可见"));
            Check(Find<TextBlock>(radar).Any(t=>t.Text.Length==6 && t.Text.All(char.IsAsciiDigit)) &&
                Find<ListBox>(radar).Any(list=>AutomationProperties.GetName(list)=="附近设备") &&
                Buttons(radar).All(b=>Name(b)!="查找设备" && Name(b)!="让对方找到我"),
                "one radar both advertises its number and scans; there is no role chooser");
            Check(!Buttons(radar).Single(b=>Name(b)=="请求连接").IsEnabled,
                "without a selected device, nearby pairing cannot start a connection");
            var rotation=Find<Canvas>(radar).Select(c=>c.RenderTransform).OfType<RotateTransform>().Single(r=>r.CenterX==76);
            double angle=rotation.Angle;
            if (SystemParameters.ClientAreaAnimation)
            {
                await Task.Delay(220,token);
                Check(Math.Abs(rotation.Angle-angle)>.5,"radar sweep advances while the dialog is open");
            }
            Check(BrowserWorkspace.NearbyDialOrder(true,2).SequenceEqual(new int?[]{null,0,1}) &&
                BrowserWorkspace.NearbyDialOrder(false,1).SequenceEqual(new int?[]{0}),
                "Bluetooth is tried first; advertised LAN paths are the fallback");
            await Capture(radar,"nearby-radar.png");
            Click(radar,"关闭");
            await Until(()=>!main.WebSessionBusy,"radar cancellation");

            var previewBody=new StackPanel { Margin=new(18) };
            var preview=new PopupWindow("附近配对 · 设备预览",480,main) { Content=previewBody };
            var previewRadar=new NearbyRadarView(previewBody);
            previewRadar.SetCode("868065");
            previewRadar.Update(2,"蓝牙与局域网可见",connecting:null);
            var cards=new ListBox { Background=Brushes.Transparent,BorderThickness=new(0),Padding=new(0) };
            previewBody.Children.Add(cards);
            var card=new BrowserWorkspace.DeviceChoiceItem("设备 703650","蓝牙优先 · 局域网备用","monitor");
            cards.Items.Add(card);
            cards.Items.Add(new BrowserWorkspace.DeviceChoiceItem("设备 465802","蓝牙","monitor"));
            cards.SelectedIndex=0;
            preview.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var title=Find<TextBlock>(card).Single(t=>t.Text=="设备 703650");
            Check(title.Foreground is SolidColorBrush foreground && foreground.Color.R>220,
                "revealed device names use the dark palette's readable foreground");
            await Capture(preview,"nearby-devices-dark.png");
            preview.Close();

            using var check=new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await NearbyDiscovery.ScanAsync(NearbySubnet.Available(),_=>{},check.Token); }
            catch(OperationCanceledException) when(check.IsCancellationRequested) { }
            Check(!main.DeviceConnected,"closing the radar releases nearby discovery without starting a connection");

            using var pending=CancellationTokenSource.CreateLinkedTokenSource(token);
            Window? verification=null;
            bool? preferLan=null;
            var confirm=BrowserWorkspace.ShowNearbyVerification(main.Requests,"0123 4567",true,
                value=>preferLan=value,pending.Token,window=>verification=window);
            var popup=verification ?? throw new IOException("Bluetooth verification dialog did not open.");
            await Capture(popup,"nearby-confirm-bluetooth.png");
            var preference=Find<CheckBox>(popup).Single();
            Check(popup.ShowInTaskbar && main.Requests.Contains(popup) && preference.IsChecked==false,
                "Bluetooth verification opens an independent request with IP selected by default");
            Click(popup,"一致，允许连接");
            Check(await confirm && preferLan==true && !preference.IsEnabled,
                "by default Bluetooth verification requests an IP link");
            popup.Close();
            Check(popup.WindowState==WindowState.Minimized && main.Requests.Contains(popup),
                "an approved code remains accessible while the other device decides");
            pending.Cancel();
            popup.Close();
            Check(!main.Requests.Contains(popup),"the request is removed after the pairing handshake");

            using var manual=CancellationTokenSource.CreateLinkedTokenSource(token);
            var manualConfirm=BrowserWorkspace.ShowNearbyVerification(main.Requests,"0123 4567",true,
                value=>preferLan=value,manual.Token,window=>verification=window);
            popup=verification ?? throw new IOException("Manual Bluetooth verification dialog did not open.");
            Find<CheckBox>(popup).Single().IsChecked=true;
            Click(popup,"一致，允许连接");
            Check(await manualConfirm && preferLan==false,"explicit Bluetooth files are distinct from the default IP mode");
            manual.Cancel();
            popup.Close();
        }
        finally
        {
            profile.Settings.TrayOnClose=false;
            main.Close();
        }

        Task<Window> Dialog(string button) => WindowMatching(w=>Buttons(w).Any(b=>Name(b)==button),button);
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
