using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private sealed class RemoteFileProbeApp(string? preview) : App
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            try
            {
                foreach (string resource in new[] { "Palettes/Light.xaml","Theme.xaml" })
                    Resources.MergedDictionaries.Add(new ResourceDictionary { Source=new($"pack://application:,,,/CampusLink;component/{resource}") });
                using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await CheckRemoteFiles(preview,limit.Token);
                Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
        }
    }

    private static async Task CheckRemoteFiles(string? preview,CancellationToken token)
    {
        var root=Directory.CreateTempSubdirectory("campuslink-remote-file-widget-");
        var local=Workbench("controller");
        var host=Workbench("host");
        var localFiles=new WorkspaceFiles(Path.Combine(root.FullName,"controller-group"));
        var hostFiles=new WorkspaceFiles(Path.Combine(root.FullName,"host-group"));
        localFiles.Open();
        hostFiles.Open();
        using var near=new BrowserRtc(true,useStun:false,desktopEnabled:true);
        using var far=new BrowserRtc(false,useStun:false,desktopEnabled:true);
        using var a=new BrowserTransfers(Path.Combine(root.FullName,"a"),workspace:localFiles);
        using var b=new BrowserTransfers(Path.Combine(root.FullName,"b"),workspace:hostFiles);
        far.RemoteDescription(await near.LocalDescriptionAsync(true,token),true);
        near.RemoteDescription(await far.LocalDescriptionAsync(false,token),false);
        await Task.WhenAll(a.AttachAsync(near,token),b.AttachAsync(far,token));
        using var controller=new RemoteDesktop(local,Console.WriteLine,preferences:(RelayState)local.DataContext);
        using var sharing=new RemoteDesktop(host,Console.WriteLine,preferences:(RelayState)host.DataContext);
        var target=controller.Track(a.Desktop,"共享电脑",files:Target(localFiles,a))!;
        sharing.Track(b.Desktop,"控制电脑",files:Target(hostFiles,b));
        controller.Request(target);
        var viewer=await WaitWindow("备用远程桌面 · 共享电脑",token);
        var hud=Elements<DesktopHud>(viewer).Single();
        var sendItem=hud.Menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"文件传输"));
        Check(sendItem.Visibility==Visibility.Collapsed,"File transfer appeared before desktop acceptance.");
        Click(await WaitWindow("远程协助请求",token),"开始共享");
        while (sendItem.Visibility!=Visibility.Visible) await Task.Delay(15,token);
        var status=await WaitWindow("正在共享 · CampusLink",token);
        await ClickViewerMenu(viewer,"文件传输");
        var sending=(WidgetWindow)await WaitWindow("控制端 · 文件传输",token);
        await ClickViewerMenu(status,"文件传输");
        var receiving=(WidgetWindow)await WaitWindow("被控端 · 文件传输",token);
        CheckIdentity();
        Check(sending.Left<receiving.Left && sending.Top<receiving.Top,
            "The controller's floating widget would overlap the host's widget in a fullscreen view.");
        if (preview is not null)
        {
            await SaveWindow(sending,Path.ChangeExtension(preview,"controller-light.png"));
            await SaveWindow(receiving,Path.ChangeExtension(preview,"host-light.png"));
        }
        Application.Current.Resources.MergedDictionaries[0]=new ResourceDictionary
        { Source=new("pack://application:,,,/CampusLink;component/Palettes/Dark.xaml") };
        CheckIdentity();
        if (preview is not null)
        {
            await SaveWindow(sending,Path.ChangeExtension(preview,"controller-dark.png"));
            await SaveWindow(receiving,Path.ChangeExtension(preview,"host-dark.png"));
        }

        await Send(sending,hostFiles,"from-controller.txt");
        await Send(receiving,localFiles,"from-host.txt");
        Check(!File.Exists(Path.Combine(local.SharedFiles.Root,"from-controller.txt")) &&
            !File.Exists(Path.Combine(host.SharedFiles.Root,"from-host.txt")),"Transfer followed the unrelated selected workspace.");

        sending.Close();
        receiving.Close();
        await RightClickMenu(hud,"文件传输");
        sending=(WidgetWindow)await WaitWindow("控制端 · 文件传输",token);
        InvokeButton(status,"收起为小图标");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var compact=Elements<Button>(status).Single(button=>button.IsVisible && button.ContextMenu is not null);
        await RightClickMenu(compact,"文件传输");
        receiving=(WidgetWindow)await WaitWindow("被控端 · 文件传输",token);
        await ClickViewerMenu(viewer,"结束会话");
        while (sending.IsVisible || receiving.IsVisible) await Task.Delay(15,token);
        Check(a.Peer is not null && b.Peer is not null,"Ending the desktop closed the file connection.");
        while (sharing.LastReport is null) await Task.Delay(15,token);
        var localUsage=local.Usage.Read(local.Usage.Today,1).Total;
        var hostUsage=host.Usage.Read(host.Usage.Today,1).Total;
        Check(localUsage.NativeSessions==1 && localUsage.HostedSessions==0 &&
            hostUsage.NativeSessions==1 && hostUsage.HostedSessions==1,
            "An ended remote session must be accounted for once on both devices with the correct role.");
        Console.WriteLine("PASS dual HUD menus, compact sharing icon, both themes, bidirectional widget transfer and session usage");

        MainWindow Workbench(string name)
        {
            var profile=new Profile(Path.Combine(root.FullName,name));
            var state=new RelayState(profile);
            state.Options.FirstRunGuideCompleted=true;
            state.Options.ShowWorkspaceInThisPc=false;
            return new MainWindow(state,new Uri("http://127.0.0.1:1"),_=>Task.FromResult(false));
        }

        RemoteDesktop.FileTarget Target(WorkspaceFiles files,BrowserTransfers transfer) => new(()=>files,
            ()=>!transfer.ConnectionClosed.IsCancellationRequested,async sources=>
            {
                foreach (var file in sources)
                    await transfer.SendAsync(await transfer.PrepareAsync(file.Local,"file",file.Relative,token,file.Relative),false,token);
            });

        void CheckIdentity()
        {
            TextBlock Element(Window window,string name) => (TextBlock)window.FindName(name);
            var controllerRole=Element(sending,"WidgetStatus");
            var hostRole=Element(receiving,"WidgetStatus");
            Check(controllerRole.Text=="控制端" && hostRole.Text=="被控端" &&
                Element(sending,"WidgetPeer").Text=="发送给 共享电脑" && Element(receiving,"WidgetPeer").Text=="发送给 控制电脑",
                "A widget did not identify the role and recipient.");
            Check(controllerRole.Foreground is SolidColorBrush blue && blue.Color.B>blue.Color.R &&
                hostRole.Foreground is SolidColorBrush amber && amber.Color.R>amber.Color.B,"The widget role colors are not distinct.");
        }

        async Task Send(WidgetWindow widget,WorkspaceFiles destination,string name)
        {
            string source=Path.Combine(root.FullName,name), received=Path.Combine(destination.Root,name);
            await File.WriteAllTextAsync(source,name,token);
            await widget.SendPaths([source]);
            Check(await File.ReadAllTextAsync(received,token)==name,"The widget did not deliver the original file.");
        }

        static void Check(bool condition,string message)
        {
            if (!condition) throw new IOException(message);
        }
    }

    private static async Task RightClickMenu(FrameworkElement surface,string caption)
    {
        var menu=surface.ContextMenu;
        var right=new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Right)
        { RoutedEvent=UIElement.MouseRightButtonUpEvent };
        surface.RaiseEvent(right);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!right.Handled || !menu.IsOpen || menu.PlacementTarget!=surface)
            throw new IOException("Right click did not open the local HUD menu.");
        menu.IsOpen=false;
        menu.Items.OfType<MenuItem>().Single(x=>Equals(x.Header,caption)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }
}
