using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private const string AppProbeTitle="CampusLink test · project notes";
    private const string AppProbeOther="CampusLink test · unrelated window";
    private const string AppProbeProtected="CampusLink test · capture protected";
    private const string AppProbeMinimized="CampusLink test · minimized window";
    private static readonly Color NoteColor=Color.FromRgb(13,91,82), DialogColor=Color.FromRgb(211,104,30);

    private static async Task RemoteAppFixture()
    {
        var target=new Window
        {
            Title=AppProbeTitle,Width=610,Height=420,Left=140,Top=100,WindowStartupLocation=WindowStartupLocation.Manual,
            Icon=WindowTaskbar.CampusLinkIcon,
            Content=new Grid
            {
                Background=new SolidColorBrush(NoteColor),
                Children={new TextBlock { Text="Project notes\nSingle-window capture",FontSize=30,Foreground=Brushes.White,Margin=new(30) }}
            }
        };
        var other=new Window { Title=AppProbeOther,Width=610,Height=420,Left=140,Top=100,Topmost=true,Background=Brushes.Magenta,
            WindowStartupLocation=WindowStartupLocation.Manual };
        var protectedWindow=new Window { Title=AppProbeProtected,Width=260,Height=120,Left=35,Top=35,
            WindowStartupLocation=WindowStartupLocation.Manual };
        var minimized=new Window { Title=AppProbeMinimized,Width=360,Height=250,Left=420,Top=160,Background=Brushes.DarkBlue,
            WindowStartupLocation=WindowStartupLocation.Manual };
        target.Show();
        minimized.Show();
        minimized.WindowState=WindowState.Minimized;
        protectedWindow.Show();
        if (!SetWindowDisplayAffinity(new WindowInteropHelper(protectedWindow).Handle,0x11))
            throw new IOException("Could not protect the test window from capture.");
        other.Show(); // Deliberately covers the selected app for the entire capture.
        target.Activate();
        Console.WriteLine(new WindowInteropHelper(target).Handle.ToInt64());
        Window? dialog=null;
        while (await Task.Run(Console.ReadLine) is { Length:>0 } command)
        {
            if (command=="open dialog")
            {
                var editor=new TextBox { Margin=new(18),VerticalAlignment=VerticalAlignment.Top };
                editor.PreviewKeyDown+=(_,e)=>
                {
                    if (e.Key==Key.F8 || e.Key==Key.ImeProcessed && e.ImeProcessedKey==Key.F8) Console.WriteLine("physical key");
                };
                dialog=new Window
                {
                    Title="CampusLink test · owned dialog",Owner=target,ShowInTaskbar=false,Topmost=true,
                    Width=300,Height=180,WindowStartupLocation=WindowStartupLocation.CenterOwner,
                    Content=new Grid { Background=new SolidColorBrush(DialogColor),Children={editor} }
                };
                dialog.Loaded+=(_,_) =>
                {
                    editor.Focus();
                    Console.WriteLine(new WindowInteropHelper(dialog).Handle.ToInt64());
                };
                _=dialog.Dispatcher.InvokeAsync(()=>dialog.ShowDialog());
            }
            else if (command=="close dialog")
            {
                dialog?.Close();
                dialog=null;
                Console.WriteLine("dialog closed");
            }
            else if (command=="hold restore")
            {
                minimized.WindowState=WindowState.Minimized;
                Console.WriteLine("holding");
                Thread.Sleep(3600); // Keep SW_RESTORE queued beyond the old three-second opening cutoff.
            }
            else if (command=="close selected")
            {
                target.Close();
                Console.WriteLine("closed");
            }
        }
    }

    private static async Task RemoteAppUi(string? preview)
    {
        if (RemoteDesktop.ReadAppCatalog("[{\"Id\":1,\"App\":\"a\",\"Title\":\"A\"},{\"Id\":1,\"App\":\"b\",\"Title\":\"B\"}]"u8) is not null ||
            RemoteDesktop.ReadAppCatalog("[null]"u8) is not null)
            throw new IOException("The picker accepted an invalid or ambiguous app ID.");

        var catalog=RemoteDesktop.ReadAppCatalog("[{\"Id\":1,\"App\":\"笔记\",\"Title\":\"项目周报\"},{\"Id\":2,\"App\":\"计算器\",\"Title\":\"计算器\"},{\"Id\":3,\"App\":\"照片\",\"Title\":\"设计参考.png\"}]"u8)
            ?? throw new IOException("Could not decode a valid app catalog.");
        RemoteAppWindows.Entry[]? picked=null;
        var picker=new RemoteAppPicker("测试电脑",3,x=>picked=x,()=>{}) { ShowActivated=false };
        picker.Show();
        try
        {
            var list=Elements<ListBox>(picker).Single();
            if (list.IsVisible || list.Items.Count!=0) throw new IOException("Waiting picker displayed a window title.");
            picker.ShowEntries(catalog);
            if (preview is not null) await SaveWindow(picker,Path.ChangeExtension(preview,".picker.png"));
            list.SelectedItems.Add(list.Items[0]);
            list.SelectedItems.Add(list.Items[2]);
            Click(picker,"打开窗口");
            if (picked is null || !picked.SequenceEqual(new[]{catalog[0],catalog[2]}) || list.IsEnabled)
                throw new IOException("The picker did not open exactly the selected entries.");
        }
        finally { picker.Close(); }
        var area=new Rect(80,40,1440,900);
        foreach (int count in Enumerable.Range(2,RemoteAppWindows.OpenLimit-1))
        {
            var cells=RemoteDesktop.AppTiles(area,count);
            if (cells.Length!=count || Math.Abs(cells.Sum(t=>t.Width*t.Height)-area.Width*area.Height)>1 ||
                cells.Any(t=>!area.Contains(t)) ||
                cells.Where((left,i)=>cells.Skip(i+1).Any(right=>
                    Rect.Intersect(left,right) is { Width:>0.001,Height:>0.001 })).Any())
                throw new IOException("Remote app tiles overlapped or did not fill the work area.");
        }
        var icon=CheckAppBadge(preview);
        await CheckAppPauseUi(preview,icon);
        Console.WriteLine("PASS catalog validation, multi-selection, proportional tiling, remote desktop badge and one-click restore without remote mouse input.");
    }


    private static async Task RemoteAppFlow(string? preview,CancellationToken token,bool trustedOnly=false)
    {
        if (!RemoteAppCapture.Supported) throw new IOException("The interactive Windows capture probe requires Windows Graphics Capture.");
        var root=Directory.CreateTempSubdirectory("campuslink-remote-app-");
        var localMain=new Window { Title="CampusLink app probe · viewer",Width=340,Height=150,ShowActivated=false,Icon=WindowTaskbar.CampusLinkIcon };
        var hostMain=new Window { Title="CampusLink app probe · host",Width=340,Height=150,ShowActivated=false };
        using var fixture=Process.Start(new ProcessStartInfo
        {
            FileName=Path.ChangeExtension(typeof(Program).Assembly.Location,".exe"),Arguments="--remote-app-fixture",
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true
        }) ?? throw new IOException("Could not start the window fixture.");
        try
        {
            var target=(nint)long.Parse(await fixture.StandardOutput.ReadLineAsync(token) ?? throw new IOException("Window fixture did not start."));
            using var localRtc=new BrowserRtc(true,useStun:false,desktopEnabled:true);
            using var hostRtc=new BrowserRtc(false,useStun:false,desktopEnabled:true);
            using var localFiles=new BrowserTransfers(root.FullName);
            using var hostFiles=new BrowserTransfers(root.FullName);
            hostRtc.RemoteDescription(await localRtc.LocalDescriptionAsync(true,token),true);
            localRtc.RemoteDescription(await hostRtc.LocalDescriptionAsync(false,token),false);
            await Task.WhenAll(localFiles.AttachAsync(localRtc,token),hostFiles.AttachAsync(hostRtc,token));
            if (localFiles.Desktop?.SupportsRemoteAppWindows!=true || hostFiles.Desktop?.SupportsRemoteAppWindows!=true)
                throw new IOException("Multi-window capability was not negotiated.");

            var notices=new System.Collections.Generic.List<string>();
            var requesterTrust=new DesktopTrustedDevices(Path.Combine(root.FullName,"controller"));
            var hostTrust=new DesktopTrustedDevices(Path.Combine(root.FullName,"host"));
            var known=new KnownDevicesStore(Path.Combine(root.FullName,"host"));
            using var requester=new RemoteDesktop(localMain,m=>{ notices.Add(m); Console.WriteLine("viewer: "+m); },requesterTrust);
            using var host=new RemoteDesktop(hostMain,m=>{ notices.Add(m); Console.WriteLine("host: "+m); },hostTrust,
                allowTrustedApps:known.AllowsTrustedApps);
            var peer=requester.Track(localFiles.Desktop,"测试电脑")!;
            var hostPeer=host.Track(hostFiles.Desktop,"发起设备")!;
            localMain.Show();

            if (trustedOnly)
            {
                var challenge=Guid.NewGuid();
                var proof=requesterTrust.Proof(localFiles.Desktop,challenge) ?? throw new IOException("No desktop trust proof.");
                var key=hostFiles.Desktop.VerifyTrustProof(challenge,proof) ?? throw new IOException("No verified desktop identity.");
                var otherTarget=RemoteAppWindows.List(0).Single(w=>w.Entry.Title==AppProbeOther);
                var screen=System.Windows.Forms.Screen.FromHandle(otherTarget.Handle);
                var display=DesktopInputTarget.MonitorIdentity(screen) ?? throw new IOException("No monitor identity.");
                hostTrust.Trust(new(key,"发起设备",display,Control:true,Clipboard:true,Workspace:true));

                requester.Request(peer,RemoteDesktop.Mode.App);
                var trustedPicker=await WaitWindow("远程应用",token);
                var trustedList=Elements<ListBox>(trustedPicker).Single();
                await Until(()=>trustedList.IsVisible);
                if (Application.Current.Windows.OfType<Window>().Any(w=>w.Title=="远程应用请求") ||
                    trustedList.Items.Cast<ListBoxItem>().Any(i=>(i.Tag as RemoteAppWindows.Entry)?.Title==AppProbeMinimized))
                    throw new IOException("Trusted app access prompted or allowed a minimized window to be restored.");
                var safe=trustedList.Items.Cast<ListBoxItem>().First(i=>(i.Tag as RemoteAppWindows.Entry)?.Title==AppProbeOther);
                trustedList.SelectedItem=safe;
                Click(trustedPicker,"打开窗口");
                await Until(()=>WindowsWithFrame(AppProbeOther).Any());
                var viewer=WindowsWithFrame(AppProbeOther).Single();
                if (viewer.CanForwardInput)
                    throw new IOException("Read-only app trust inherited keyboard or mouse access.");
                if (preview is not null)
                    await SaveWindow(viewer,Path.ChangeExtension(preview,".trusted-viewer.png"));
                Click(viewer,"远程任务栏");
                await Until(()=>FindAppButton(viewer,AppProbeTitle) is not null);
                if (FindAppButton(viewer,AppProbeMinimized) is not null)
                    throw new IOException("Read-only trust may not expose a minimized window in the taskbar.");
                host.RevokeTrust(key);
                await Until(()=>requester.Viewer is null);

                var identity=new KnownDevicesStore(Path.Combine(root.FullName,"controller")).Advertise("发起设备");
                known.Remember(identity);
                known.AllowAutomatic(identity.Mailbox,true);
                hostPeer.AutomaticIdentity=identity;
                requester.Request(peer,RemoteDesktop.Mode.App);
                var pairedPicker=await WaitWindow("远程应用",token);
                await Until(()=>Elements<ListBox>(pairedPicker).Single().IsVisible);
                if (preview is not null)
                    await SaveWindow(pairedPicker,Path.ChangeExtension(preview,".trusted-picker.png"));
                known.AllowAutomatic(identity.Mailbox,false);
                host.RevokeDeviceTrust(identity.Mailbox);
                await Until(()=>!pairedPicker.IsVisible);
                Console.WriteLine("PASS trusted app read-only, no approval, and live revocation for both desktop and paired-device trust.");
                return;
            }

            requester.Request(peer,RemoteDesktop.Mode.App);
            var picker=await WaitWindow("远程应用",token);
            var approval=await WaitWindow("远程应用请求",token);
            var list=Elements<ListBox>(picker).Single();
            if (list.IsVisible || list.Items.Count!=0 || requester.Viewer is not null)
                throw new IOException("A peer received window metadata before host approval.");
            bool canControl=DesktopInputTarget.CanControl;
            if (canControl) Elements<CheckBox>(approval).Single().IsChecked=true;
            Click(approval,"允许选择窗口");
            await Until(()=>list.IsVisible);
            var items=list.Items.Cast<ListBoxItem>().ToArray();
            if (!items.Any(i=>(i.Tag as RemoteAppWindows.Entry)?.Title==AppProbeOther) ||
                !items.Any(i=>(i.Tag as RemoteAppWindows.Entry)?.Title==AppProbeMinimized) ||
                items.Any(i=>(i.Tag as RemoteAppWindows.Entry)?.Title==AppProbeProtected))
                throw new IOException("The list did not filter protected or non-shareable windows.");
            list.SelectedItems.Add(items.Single(i=>(i.Tag as RemoteAppWindows.Entry)?.Title==AppProbeTitle));
            list.SelectedItems.Add(items.Single(i=>(i.Tag as RemoteAppWindows.Entry)?.Title==AppProbeMinimized));
            if (preview is not null) await RemoteAppUi(preview);
            Click(picker,"打开窗口");
            await Until(()=>WindowsWithFrame(AppProbeTitle).Any() && WindowsWithFrame(AppProbeMinimized).Any());
            var remote=WindowsWithFrame(AppProbeTitle).Single();
            var second=WindowsWithFrame(AppProbeMinimized).Single();
            if (Rect.Intersect(new(remote.Left,remote.Top,remote.Width,remote.Height),
                new(second.Left,second.Top,second.Width,second.Height)) is { Width:>1,Height:>1 })
                throw new IOException("The selected windows were not tiled without overlap.");
            second.Close();
            await Until(()=>requester.Viewer==remote);
            var image=Elements<Image>(remote).Single(i=>i.Source is WriteableBitmap);
            if (picker.IsVisible || remote.Title!=AppProbeTitle+" · 远程应用" || !remote.ShowInTaskbar ||
                remote.WindowStyle!=WindowStyle.SingleBorderWindow || remote.ResizeMode!=ResizeMode.CanResize ||
                Elements<Button>(remote).Any(b=>b.IsVisible && Equals(b.Content,"⋯")))
                throw new IOException("The remote app did not open as a separate native window without the desktop HUD.");
            if (ReadShellAppId(new WindowInteropHelper(remote).Handle)?.StartsWith("CampusLink.RemoteApp.",StringComparison.Ordinal)!=true)
                throw new IOException("The remote app is not separately grouped on the Windows taskbar.");
            var actualIcon=remote.Icon as BitmapSource ?? throw new IOException("Missing badged app icon.");
            var original=RemoteAppWindows.ReadIcon(RemoteAppWindows.List(target).Single(w=>w.Handle==target)) ??
                throw new IOException("The fixture's actual application icon was not extracted.");
            if (ImageBits(actualIcon).AsSpan().SequenceEqual(ImageBits(RemoteAppWindows.BadgedIcon(null))) ||
                !ImageBits(actualIcon).AsSpan().SequenceEqual(ImageBits(RemoteAppWindows.BadgedIcon(original))))
                throw new IOException("The taskbar icon did not combine the selected app with the remote desktop badge.");
            CheckPixels(image);
            if (preview is not null)
            {
                await SaveWindow(remote,Path.ChangeExtension(preview,".viewer.png"));
                var png=new PngBitmapEncoder { Frames={BitmapFrame.Create(actualIcon)} };
                using var file=File.Create(Path.ChangeExtension(preview,".icon.png"));
                png.Save(file);
            }
            Console.WriteLine("PASS host consent, protected-window filtering, native window, badged taskbar identity and pixels from the chosen app only.");

            var hwnd=new WindowInteropHelper(remote).Handle;
            SendMessage(hwnd,0x0112,0xf020,0); // SC_MINIMIZE
            if (remote.WindowState!=WindowState.Minimized || !remote.ShowInTaskbar) throw new IOException("The remote app cannot minimize to the taskbar.");
            SendMessage(hwnd,0x0112,0xf120,0); // SC_RESTORE
            if (remote.WindowState!=WindowState.Normal) throw new IOException("The remote app cannot restore.");

            await fixture.StandardInput.WriteLineAsync("open dialog");
            if (!long.TryParse(await fixture.StandardOutput.ReadLineAsync(token),out long dialog))
                throw new IOException("Could not open the fixture dialog.");
            await Until(()=>HasSampleColor(image,DialogColor));
            if (canControl)
            {
                if (!remote.CanForwardInput) throw new IOException("Host approval did not enable app keyboard and mouse.");
                var shellId=ReadShellAppId(new WindowInteropHelper(remote).Handle)!;
                var appId=Guid.ParseExact(shellId["CampusLink.RemoteApp.".Length..],"N");
                DesktopProtocol.Send(localFiles.Desktop,DesktopMessage.AppFocus,appId);
                bool haveCursor=ReadGroupProbeCursor(out var cursor);
                try
                {
                    DesktopProtocol.Send(localFiles.Desktop,DesktopMessage.Input,appId,
                        new DesktopInput(DesktopInputKind.MouseDown,32768,16384,1).Encode());
                    DesktopProtocol.Send(localFiles.Desktop,DesktopMessage.Input,appId,
                        new DesktopInput(DesktopInputKind.MouseUp,32768,16384,1).Encode());
                    await Task.Delay(150,token);
                    if (RemoteAppWindows.Foreground==(nint)dialog)
                    {
                        DesktopProtocol.Send(localFiles.Desktop,DesktopMessage.Input,appId,new DesktopInput(DesktopInputKind.KeyDown,Detail:0x77).Encode());
                        DesktopProtocol.Send(localFiles.Desktop,DesktopMessage.Input,appId,new DesktopInput(DesktopInputKind.KeyUp,Detail:0x77).Encode());
                        if (await fixture.StandardOutput.ReadLineAsync(token)!="physical key")
                            throw new IOException("The host dialog did not receive the forwarded physical key.");
                        Console.WriteLine("PASS physical keyboard input reaches the host's focused editor through the app stream.");
                    }
                    else Console.WriteLine("SKIP physical keyboard injection: Windows did not foreground the fixture dialog.");
                }
                finally { if (haveCursor) SetGroupProbeCursor(cursor.X,cursor.Y); }
            }
            await fixture.StandardInput.WriteLineAsync("close dialog");
            if (await fixture.StandardOutput.ReadLineAsync(token)!="dialog closed") throw new IOException("Could not close the fixture dialog.");
            await Until(()=>HasSampleColor(image,NoteColor));
            Console.WriteLine("PASS an owned dialog replaces the app frame and closing it restores the selected app.");

            int oldWidth=((BitmapSource)image.Source).PixelWidth;
            if (!SetWindowPos(target,0,0,0,oldWidth-80,300,0x16)) throw new IOException("Cannot resize target fixture.");
            await Until(()=>((BitmapSource)image.Source).PixelWidth<oldWidth-35);
            CheckPixels(image);
            PostAppMessage(target,0x0112,0xf020,0);
            await Until(()=>image.Opacity==0);
            PostAppMessage(target,0x0112,0xf120,0);
            await Until(()=>image.Opacity==1);
            CheckPixels(image);
            if (canControl)
            {
                PostAppMessage(target,0x0112,0xf020,0);
                await Until(()=>image.Opacity==0 && FindAppButton(remote,"恢复应用") is not null);
                ClickAppBackdrop(remote);
                await Until(()=>image.Opacity==1 && HasSampleColor(image,NoteColor));
                if (RemoteAppWindows.List(0,includeMinimized:true).Single(window=>window.Handle==target).Minimized)
                    throw new IOException("The black-screen click did not restore the host window.");
            }

            Click(remote,"远程任务栏");
            await Until(()=>FindAppButton(remote,AppProbeMinimized) is { IsEnabled:true });
            if (FindAppButton(remote,AppProbeProtected) is not null)
                throw new IOException("A protected window was listed in the remote taskbar.");
            if (preview is not null) await SaveWindow(remote,Path.ChangeExtension(preview,".taskbar.png"));
            await fixture.StandardInput.WriteLineAsync("hold restore");
            if (await fixture.StandardOutput.ReadLineAsync(token)!="holding") throw new IOException("The fixture did not hold restore.");
            FindAppButton(remote,AppProbeMinimized)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>Application.Current.Windows.OfType<DesktopViewer>().Any(viewer=>
                viewer.Title==AppProbeMinimized+" · 远程应用" && viewer.AppIsPaused));
            await Until(()=>WindowsWithFrame(AppProbeMinimized).Any());
            Console.WriteLine("PASS a delayed SW_RESTORE stays connected and draws the first frame after Windows restores the window.");
            WindowsWithFrame(AppProbeMinimized).Single().Close();
            Console.WriteLine("PASS minimize and restore on both ends; one click on a taskbar entry opens another app in the existing session.");

            await fixture.StandardInput.WriteLineAsync("close selected");
            if (await fixture.StandardOutput.ReadLineAsync(token)!="closed") throw new IOException("The fixture did not close the selected window.");
            await Until(()=>requester.Viewer is null);
            if (remote.IsVisible || !notices.Any(x=>x.Contains("应用已关闭",StringComparison.Ordinal)))
                throw new IOException("Closing the target did not retire the isolated viewer.");
            if (requester.LastReport is not { Mode:RemoteDesktop.Mode.App, Hosting:false, Bytes:>0, AverageFps:>0, Width:>0 } ||
                host.LastReport is not { Mode:RemoteDesktop.Mode.App, Hosting:true, Bytes:>0, AverageFps:>0 })
                throw new IOException("Both ends must record duration and actual picture metrics when the shared application closes.");
            var report=Application.Current.Windows.OfType<Window>().Single(w=>w.Title=="远程会话报告" && w.Owner==localMain);
            if (!Elements<TextBlock>(report).Any(text=>text.Text=="总流量") ||
                !Elements<TextBlock>(report).Any(text=>text.Text=="会话趋势"))
                throw new IOException("The ended session did not open a visual report.");
            if (preview is not null) await SaveWindow(report,Path.ChangeExtension(preview,".report.png"));
            Click(report,"完成");
            if (report.IsVisible || requester.LastReport is null || localFiles.Peer is null)
                throw new IOException("Closing the report must keep the report available and file transfer connected.");
            Console.WriteLine("PASS closing the selected app ends sharing instead of switching targets.");

            var app=RemoteAppWindows.List(0).Single(window=>window.Entry.Title==AppProbeMinimized).Entry;
            requester.RequestSavedApp(peer,new(Guid.NewGuid(),QuickAccessKind.RemoteApp,app.Title,RemoteShortcutProbe.DeviceId,app.App,app.Title));
            var savedApproval=await WaitWindow("远程应用请求",token);
            if (WindowsWithFrame(AppProbeMinimized).Any()) throw new IOException("A shortcut bypassed host consent.");
            Click(savedApproval,"允许选择窗口");
            await Until(()=>WindowsWithFrame(AppProbeMinimized).Any());
            Click(WindowsWithFrame(AppProbeMinimized).Single(),"切到远程桌面");
            var desktopApproval=await WaitWindow("远程协助请求",token);
            if (WindowsWithFrame(AppProbeMinimized).Any())
                throw new IOException("Switching to desktop left the standalone app session active.");
            Console.WriteLine("PASS a saved app opens through the approved catalog, then switches to the same peer's desktop with separate consent.");
            Click(desktopApproval,"开始共享");
            var desktop=requester.Viewer ?? throw new IOException("No desktop viewer.");
            await Until(()=>Elements<Image>(desktop).Any(i=>i.Source is WriteableBitmap));
            var more=Elements<Button>(desktop).Single(button=>Equals(button.Content,"⋯"));
            var openApps=more.ContextMenu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"打开远程应用…"));
            openApps.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var embeddedPicker=await WaitWindow("远程应用",token);
            var embeddedList=Elements<ListBox>(embeddedPicker).Single();
            await Until(()=>embeddedList.IsVisible);
            embeddedList.SelectedItem=embeddedList.Items.Cast<ListBoxItem>()
                .Single(item=>(item.Tag as RemoteAppWindows.Entry)?.Title==AppProbeMinimized);
            Click(embeddedPicker,"打开窗口");
            await Until(()=>WindowsWithFrame(AppProbeMinimized).Any());
            var embedded=WindowsWithFrame(AppProbeMinimized).Single();
            desktop.WindowState=WindowState.Minimized;
            Click(embedded,"返回远程桌面");
            if (desktop.WindowState==WindowState.Minimized || !embedded.IsVisible)
                throw new IOException("Returning to the existing desktop did not restore it and preserve the app.");
            embedded.Close();
            if (requester.Viewer!=desktop || !desktop.IsVisible || requester.Viewer.CanForwardInput)
                throw new IOException("Opening or closing an app ended the parent desktop or widened its permissions.");
            Console.WriteLine("PASS opening and closing an app from a view-only desktop leaves the desktop connected.");

        }
        finally
        {
            localMain.Close();
            hostMain.Close();
            if (!fixture.HasExited)
            {
                await fixture.StandardInput.WriteLineAsync();
                await fixture.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }
            root.Delete(true);
        }

        async Task Until(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(15,token);
        }
        static System.Collections.Generic.IEnumerable<DesktopViewer> WindowsWithFrame(string title) =>
            Application.Current.Windows.OfType<DesktopViewer>().Where(viewer=>viewer.Title==title+" · 远程应用" &&
                Elements<Image>(viewer).Any(image=>image.Source is WriteableBitmap));
    }

    private static Button? FindAppButton(Window window,string name) =>
        Elements<Button>(window).SingleOrDefault(button=>button.IsVisible &&
            (Equals(button.Content,name) || AutomationProperties.GetName(button)==name));

    private static void ClickAppBackdrop(DesktopViewer window)
    {
        var stage=Elements<Border>(window).Single(border=>AutomationProperties.GetName(border)=="远程应用画面");
        stage.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left)
            { RoutedEvent=Mouse.MouseUpEvent });
    }

    private static BitmapSource CheckAppBadge(string? preview)
    {
        var original=Imaging.CreateBitmapSourceFromHIcon(System.Drawing.SystemIcons.Information.Handle,
            Int32Rect.Empty,BitmapSizeOptions.FromWidthAndHeight(RemoteAppWindows.IconSize,RemoteAppWindows.IconSize));
        var icon=RemoteAppWindows.BadgedIcon(ImageBits(new FormatConvertedBitmap(original,PixelFormats.Bgra32,null,0)));
        if (ImageBits(icon).AsSpan().SequenceEqual(ImageBits(RemoteAppWindows.BadgedIcon(null))))
            throw new IOException("The badge replaced the application icon.");
        var desktop=new IconBitmapDecoder(new Uri("pack://application:,,,/CampusLink;component/Assets/RemoteDesktop.ico"),
            BitmapCreateOptions.None,BitmapCacheOption.OnLoad).Frames.Single(frame=>frame.PixelWidth==20);
        // Compare the opaque interior, excluding the rounded corners over the white outline.
        byte[] expected=new byte[16*16*4],actual=new byte[expected.Length];
        new FormatConvertedBitmap(desktop,PixelFormats.Pbgra32,null,0).CopyPixels(new Int32Rect(2,2,16,16),expected,64,0);
        icon.CopyPixels(new Int32Rect(29,29,16,16),actual,64,0);
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new IOException("The bottom-right badge must match the remote desktop icon.");
        if (preview is not null)
        {
            var png=new PngBitmapEncoder { Frames={BitmapFrame.Create(icon)} };
            using var file=File.Create(Path.ChangeExtension(preview,".badge.png"));
            png.Save(file);
        }
        return icon;
    }

    private static async Task CheckAppPauseUi(string? preview,BitmapSource icon)
    {
        foreach (bool control in new[]{true,false})
        {
            int restores=0,inputs=0;
            var bar=new RemoteAppTaskbar(_=>{},_=>{},()=>{},true,()=>{});
            var viewer=new DesktopViewer("测试电脑",_=>inputs++,_=>false,()=>{},_=>{},_=>{},_=>{},
                ("项目周报","CampusLink.RemoteApp.Probe",icon),
                focusApp:control ? ()=>restores++ : null,taskbar:bar) { ShowActivated=false };
            viewer.Accepted(control,false);
            viewer.Show();
            try
            {
                viewer.ShowFrame(new DesktopRegion(2,2,0,0,2,2),new byte[16]);
                viewer.AppPaused(AppPause.Minimized);
                if (viewer.CanForwardInput || (FindAppButton(viewer,"恢复应用") is not null)!=control)
                    throw new IOException("Only a controller may request restore while app input is paused.");
                if (preview is not null && control) await SaveWindow(viewer,Path.ChangeExtension(preview,".paused.png"));
                ClickAppBackdrop(viewer);
                if (restores!=(control ? 1 : 0) || inputs!=0)
                    throw new IOException("A backdrop click must request focus exactly once and never inject a mouse event.");
                viewer.AppPaused(AppPause.SecureDesktop);
                ClickAppBackdrop(viewer);
                if (restores!=(control ? 1 : 0) || FindAppButton(viewer,"恢复应用") is not null)
                    throw new IOException("App restore must not be offered on the secure desktop.");
                viewer.ShowFrame(new DesktopRegion(2,2,0,0,2,2),new byte[16]);
                if (viewer.AppIsPaused || (control && !viewer.CanForwardInput))
                    throw new IOException("The new frame did not clear the app pause.");
            }
            finally { viewer.Close(); }
        }
    }

    private static void CheckPixels(Image image)
    {
        if (!HasSampleColor(image,NoteColor))
            throw new IOException("Shared pixels include the overlapping unrelated window or wrong target.");
    }

    private static bool HasSampleColor(Image image,Color color)
    {
        var bitmap=(BitmapSource)image.Source;
        var pixel=new byte[4];
        bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth*5/6,bitmap.PixelHeight*5/6,1,1),pixel,4,0);
        return Math.Abs(pixel[0]-color.B)<=10 && Math.Abs(pixel[1]-color.G)<=10 && Math.Abs(pixel[2]-color.R)<=10;
    }

    private static byte[] ImageBits(BitmapSource image)
    {
        var pixels=new byte[RemoteAppWindows.IconBytes];
        image.CopyPixels(pixels,RemoteAppWindows.IconSize*4,0);
        return pixels;
    }

    private static unsafe string? ReadShellAppId(nint hwnd)
    {
        Guid iid=new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), format=new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(hwnd,in iid,out nint store));
        byte* key=stackalloc byte[20],value=stackalloc byte[24];
        *(Guid*)key=format;
        *(uint*)(key+16)=5;
        try
        {
            var read=(delegate* unmanaged[Stdcall]<nint,byte*,byte*,int>)(*(nint**)store)[5];
            Marshal.ThrowExceptionForHR(read(store,key,value));
            try { return *(ushort*)value==31 ? Marshal.PtrToStringUni(*(nint*)(value+8)) : null; }
            finally { PropVariantClear(value); }
        }
        finally { Marshal.Release(store); }
    }

    [DllImport("user32.dll",EntryPoint="PostMessageW")]
    private static extern bool PostAppMessage(nint window,uint message,nint wp,nint lp);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint window,uint affinity);
    [DllImport("shell32.dll",ExactSpelling=true)]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd,in Guid iid,out nint store);
    [DllImport("ole32.dll")] private static extern unsafe int PropVariantClear(byte* value);
}
