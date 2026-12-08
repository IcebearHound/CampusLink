using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static class KnownSettingsProbe
{
    internal static async Task RunAsync(string? capture,CancellationToken ct)
    {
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
                saved.Device.Name!=peer.Name || saved.Device.RdpPort!=3390 || saved.Device.Networks.Single()!=peer.Networks.Single())
                throw new IOException("Restart lost the approved peer identity or automatically learned remote-access information.");

            fixture.Show();
            using var desktop=new RemoteDesktop(fixture,_=>{});
            RememberedDevice? clicked=null;
            var flow=fixture.Dispatcher.InvokeAsync(()=>new RemoteAccessSettings(fixture,receiver,desktop,restarted.Devices,device=>clicked=device).Show());
            Window dialog;
            while (Application.Current.Windows.Cast<Window>().SingleOrDefault(w=>w.Title=="远程访问 · CampusLink" && w.IsVisible) is not { } open)
                await Task.Delay(15,ct);
            dialog=Application.Current.Windows.Cast<Window>().Single(w=>w.Title=="远程访问 · CampusLink" && w.IsVisible);
            var selection=Find<ComboBox>(dialog).Single(c=>c.IsVisible);
            if (selection.SelectedItem is not RememberedDevice selected || selected.Device.Mailbox!=peer.Mailbox ||
                Find<TextBox>(dialog).Any(t=>t.IsVisible) ||
                !Find<Button>(dialog).Any(p=>p.IsVisible && p.IsEnabled && (string)p.Content=="唤醒并登录") ||
                Find<Button>(dialog).Any(p=>p.IsVisible && (string)p.Content=="Windows 登录"))
                throw new IOException("The selected known device did not offer remote actions without asking for technical fields.");
            if (capture is not null)
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var image=new RenderTargetBitmap((int)dialog.ActualWidth,(int)dialog.ActualHeight,96,96,PixelFormats.Pbgra32);
                image.Render((Visual)dialog.Content);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using var output=File.Create(capture);
                png.Save(output);
            }
            Find<Button>(dialog).Single(p=>p.IsVisible && (string)p.Content=="连接").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await flow.Task.WaitAsync(ct);
            if (clicked?.Device.Mailbox!=peer.Mailbox) throw new IOException("Connect did not use the selected saved identity.");
            restarted.Forget(peer.Mailbox);
            if (new KnownDevicesStore(receiver).Find(peer.Mailbox) is not null)
                throw new IOException("The forgotten peer remained eligible to reconnect.");
            Console.WriteLine("PASS persisted peer identity and auto-connect consent, prefilled wake/login actions, one-click connection selection, and durable forget");
        }
        finally
        {
            fixture.Close();
            foreach (string dir in new[] {receiver,sender})
                if (Directory.Exists(dir))
                {
                    File.Delete(Path.Combine(dir,"paired-devices.dat"));
                    File.Delete(Path.Combine(dir,"paired-devices.dat.tmp"));
                    Directory.Delete(dir);
                }
            root.Delete();
        }
    }

    private static System.Collections.Generic.IEnumerable<T> Find<T>(DependencyObject root) where T:DependencyObject
    {
        if (root is T item) yield return item;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(root,i))) yield return child;
    }
}
