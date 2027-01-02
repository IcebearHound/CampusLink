using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private sealed class StreamFixture : System.Windows.Forms.Form
    {
        private int nextKey;
        protected override void WndProc(ref System.Windows.Forms.Message message)
        {
            // Acknowledge only a complete, balanced, window-scoped V+ mouse combo.
            if (message.Msg is 0x100 or 0x101)
            {
                ReadOnlySpan<int> keys=[17,18,16,77,77,16,18,17];
                if (message.Msg==(nextKey<4 ? 0x100 : 0x101) && message.WParam==keys[nextKey] &&
                    (message.LParam & 0xff0000)!=0) nextKey++;
                else nextKey=0;
                if (nextKey==keys.Length)
                {
                    nextKey=0;
                    Console.Error.WriteLine("00:00:03 - SDL Info (0): Detected mouse mode toggle combo");
                }
            }
            base.WndProc(ref message);
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--sdl-pointer"]) return SdlPointerProbe.Run();
        if (args is ["--hung-task-child"])
        {
            using var test=new StreamFixture { Text="CampusLink · 未响应测试（自动退出）",
                StartPosition=System.Windows.Forms.FormStartPosition.Manual,Bounds=new(40,80,420,150) };
            test.Shown+=async (_,_)=>{
                await Task.Delay(1000);
                var window=test.Handle;
                _=Task.Run(async ()=>{ await Task.Delay(500); StreamingDesktopProbe.CloseFixture(window); });
                Thread.Sleep(15000);
            };
            System.Windows.Forms.Application.Run(test);
            return 0;
        }
        if (args is ["--managed-stream-child"]) { Thread.Sleep(TimeSpan.FromSeconds(30)); return 0; }
        if (args is ["--managed-stream-window" or "--managed-stream-mouse-toggle" or "--managed-stream-loss"])
        {
            if (Environment.GetEnvironmentVariable(StreamVideoGate.Variable) is { } name)
            {
                using var ready=EventWaitHandle.OpenExisting(name+".ready");
                ready.Set();
            }
            using var window=new StreamFixture
            {
                Text="Moonlight test stream",Width=680,Height=420,FormBorderStyle=System.Windows.Forms.FormBorderStyle.None
            };
            if (args[0]=="--managed-stream-loss")
                window.Shown+=(_,_)=>Console.Error.WriteLine("00:00:01 - SDL Info (0): Connection status update: 1");
            if (args[0]=="--managed-stream-mouse-toggle")
                window.Shown+=(_,_) =>
                {
                    Console.Error.WriteLine("00:00:01 - SDL Info (0): Detected mouse capture toggle combo");
                    Console.Error.WriteLine("00:00:02 - SDL Info (0): Detected mouse mode toggle combo");
                };
            window.FormClosing+=(_,_) =>
            {
                Console.Error.WriteLine("00:00:04 - SDL Info (0): Quit event received");
                // V+ begins cleanup before destroying its window. The host can
                // report no video while this window is still alive.
                if (args[0]=="--managed-stream-mouse-toggle") Thread.Sleep(1600);
            };
            System.Windows.Forms.Application.Run(window);
            return args[0]=="--managed-stream-mouse-toggle" ? 1 : 0;
        }
        if (args is ["--send-activation", var pipe]) return DesktopActivation.RequestAsync(pipe).GetAwaiter().GetResult() ? 0 : 1;
        if (args is ["--send-activation", var devicePipe, var mailbox])
            return DesktopActivation.RequestAsync(devicePipe,mailbox).GetAwaiter().GetResult() ? 0 : 1;
        if (args.FirstOrDefault()=="--video-codec") { DesktopVideoProbe.Run(args.ElementAtOrDefault(1)); return 0; }
        if (args.FirstOrDefault()=="--codec-switch") { DesktopVideoProbe.VerifySwitching(); return 0; }
        if (args.FirstOrDefault()=="--codec-policy") { DesktopVideoProbe.VerifyRatePolicy(); return 0; }
        if (args.FirstOrDefault()=="--office-deltas") { OfficeDeltaProbe.Run(); return 0; }
        if (args is ["--clipboard-formats"]) { ClipboardFormatProbe.Run(); return 0; }
        if (args.FirstOrDefault() is "--trusted-reconnect" or "--group-relay" or "--saved-link" or "--known-signal-guidance" or "--device-request-flow" or "--device-shortcut-flow")
            return KnownReconnectProbe.Run(args);
        if (args.FirstOrDefault()=="--nearby-ui") return NearbyUiProbe.Run(args.ElementAtOrDefault(1));
        if (args.FirstOrDefault()=="--nearby-socket") { NearbySocketProbe.RunAsync().GetAwaiter().GetResult(); return 0; }
        if (args.FirstOrDefault()=="--device-groups") return RunDeviceGroups(args);
        if (args.FirstOrDefault()=="--quick-access") return RunQuickAccess(args.ElementAtOrDefault(1));
        if (args.FirstOrDefault()=="--group-reconnect") return RunGroupReconnect(args.ElementAtOrDefault(1));
        if (args.FirstOrDefault()=="--usage-ui") return RunUsageUi(args.ElementAtOrDefault(1));
        if (args.FirstOrDefault()=="--settings-ui") return RunSettingsUi(args.ElementAtOrDefault(1));
        if (args.FirstOrDefault()=="--titlebar-status") return RunTitlebarStatus(args.ElementAtOrDefault(1));
        if (args.FirstOrDefault()=="--tray") return TrayProbe.Run(args.ElementAtOrDefault(1));
        if (args.FirstOrDefault()=="--remote-file-widget") return new RemoteFileProbeApp(args.ElementAtOrDefault(1)).Run();
        var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        foreach (string resource in new[] { "Palettes/Light.xaml","Theme.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source=new($"pack://application:,,,/CampusLink;component/{resource}") });
        app.Startup+=async (_,_) =>
        {
            try
            {
                using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(args.FirstOrDefault() is
                    "--motion-bench" or "--scroll-bench" or "--streaming-desktop" or "--video-pause-loopback" ? 65 : 40));
                if (args.FirstOrDefault()=="--known-settings") await KnownSettingsProbe.RunAsync(args.ElementAtOrDefault(1),limit.Token);
                else if (args is ["--device-shortcuts"]) await RemoteShortcutProbe.RunAsync(limit.Token);
                else if (args.FirstOrDefault()=="--remote-app-ui") await RemoteAppUi(args.ElementAtOrDefault(1));
                else if (args.FirstOrDefault() is "--remote-app" or "--remote-app-trust")
                    await RemoteAppFlow(args.ElementAtOrDefault(1),limit.Token,trustedOnly:args[0]=="--remote-app-trust");
                else if (args.FirstOrDefault()=="--remote-app-fixture") await RemoteAppFixture();
                else if (args.FirstOrDefault()=="--viewer-preview") ViewerPreview(args.ElementAtOrDefault(1));
                else if (args.FirstOrDefault()=="--viewer-window-layout") await ViewerWindowLayout(args.ElementAtOrDefault(1));
                else if (args.FirstOrDefault()=="--moonlight") await MoonlightProbe.RunAsync(args.ElementAtOrDefault(1),limit.Token);
                else if (args is ["--video-pause-loopback"]) await VideoPauseProbe.RunAsync(limit.Token);
                else if (args is ["--stream-startup"])
                {
                    await StreamStartupChecks.RunAsync(limit.Token);
                    await StreamStartupChecks.CheckLoopbackAsync(limit.Token);
                }
                else if (args.FirstOrDefault()=="--streaming-desktop") await StreamingDesktopProbe.RunAsync(args.ElementAtOrDefault(1),limit.Token);
                else if (args is ["--hung-task"]) await StreamingDesktopProbe.CheckHungTaskAsync(limit.Token);
                else if (args.FirstOrDefault()=="--bundled-components") await MoonlightProbe.CheckBundleAsync(args[1],args.ElementAtOrDefault(2),limit.Token);
                else if (args.FirstOrDefault()=="--desktop-timeout-retry") await DesktopTimeoutRetry(limit.Token);
                else if (args.FirstOrDefault()=="--desktop-display-resume") await DesktopDisplayResume(limit.Token,args.ElementAtOrDefault(1));
                else if (args.FirstOrDefault()=="--keyboard") await KeyboardProbe(limit.Token);
                else if (args.FirstOrDefault()=="--popups") await PopupProbe.RunAsync(args.ElementAtOrDefault(1),limit.Token);
                else if (args.FirstOrDefault()=="--request-alerts") await RequestAlertProbe.RunAsync(args.ElementAtOrDefault(1),limit.Token);
                else if (args.FirstOrDefault()=="--codec-loopback") await DesktopMotionProbe.VerifyCodecsAsync(limit.Token);
                else if (args.FirstOrDefault() is "--scroll-bench" or "--scroll-pixels")
                    await ScrollBenchmark(args[0]=="--scroll-pixels",limit.Token);
                else if (args.FirstOrDefault()=="--motion-bench") await DesktopMotionProbe.RunAsync(limit.Token,args.ElementAtOrDefault(1) switch
                {
                    "--jpeg"=>DesktopVideoFormats.None,"--h264"=>DesktopVideoFormats.H264,"--av1"=>DesktopVideoFormats.Av1,"--hevc"=>DesktopVideoFormats.Hevc,
                    _=>DesktopVideoCodec.ReceiveFormats
                });
                else await TestAsync(args.FirstOrDefault(arg=>arg!="--status-only"),args.Contains("--status-only"),limit.Token);
                app.Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        };
        return app.Run();
    }

    private static void ViewerPreview(string? destination)
    {
        DesktopLinkPolicy();
        CheckWorkspacePages();
        RemoteDesktop.WorkspaceRequest? viewed=null;
        string? pulledFile=null;
        bool? sync=null;
        var viewer=new DesktopViewer("实验室电脑",_=>{},_=>true,()=>{},request=>viewed=request,path=>pulledFile=path,on=>sync=on);
        var root=(FrameworkElement)viewer.Content;
        viewer.Measure(new Size(1050,650));
        viewer.Arrange(new Rect(0,0,1050,650));
        root.Measure(new Size(1050,650));
        root.Arrange(new Rect(0,0,1050,650));
        root.UpdateLayout();
        var more=Elements<Button>(root).Single(x=>Equals(x.Content,"⋯"));
        var menu=more.ContextMenu;
        MenuItem Action(string name) => menu.Items.OfType<MenuItem>().Single(x=>Equals(x.Header,name));
        void Press(string name) => Action(name).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        if (Action("全屏").Visibility!=Visibility.Collapsed || Action("取消请求").Visibility!=Visibility.Visible)
            throw new IOException("The compact request did not keep its primary action in the HUD menu.");
        viewer.Accepted(true,true);
        viewer.ShowFrame(new DesktopRegion(960,540,0,0,960,540),new byte[960*540*4]);
        viewer.Features(true,true);
        if (viewed is null) Press("显示目标文件");
        if (viewed is not { Folder:"", After:"" }) throw new IOException("The integrated file pane did not request the target root.");
        CheckWorkspacePane(viewer,root,()=>viewed,()=>pulledFile);
        Press("暂停剪贴板同步");
        if (sync!=false) throw new IOException("The remote clipboard could not be paused.");
        var signal=Elements<StackPanel>(root).Single(x=>AutomationProperties.GetName(x).StartsWith("网络质量：",StringComparison.Ordinal));
        void CheckSignal(DesktopLinkQuality reading,Color color)
        {
            viewer.UpdateLink(reading);
            var bars=signal.Children.OfType<Border>().ToArray();
            if (bars.Length!=4 || bars.Take(reading.Bars).Any(b=>b.Opacity!=1 || (b.Background as SolidColorBrush)?.Color!=color) ||
                bars.Skip(reading.Bars).Any(b=>b.Opacity>=1 || (b.Background as SolidColorBrush)?.Color!=Color.FromRgb(0xA4,0xB1,0xC3)) ||
                !AutomationProperties.GetName(signal).Contains($"{reading.Bars} 格",StringComparison.Ordinal))
                throw new IOException($"The HUD did not show {reading.Bars} bars in the correct color.");
        }
        CheckSignal(default,Colors.Transparent);
        CheckSignal(new(1,24,3,3,8,0,null),Color.FromRgb(0xFB,0x71,0x85));
        CheckSignal(new(2,24,3,0,8,0,215*1024),Color.FromRgb(0xFB,0x92,0x3C));
        if (signal.ToolTip is not TextBlock { Text:var details } || !details.Contains("往返延迟：24 ms　抖动：3 ms",StringComparison.Ordinal) ||
            !details.Contains("探测超时（近 8 秒）：0/8",StringComparison.Ordinal) || !details.Contains("对方 215 KiB",StringComparison.Ordinal))
            throw new IOException("The hover details must explain the downgrade despite low RTT.");
        CheckSignal(new(3,24,14,0,8,0,0),Color.FromRgb(0xFA,0xCC,0x15));
        CheckSignal(new(4,24,3,0,8,0,0),Color.FromRgb(0x4A,0xDE,0x80));
        if (Elements<TextBlock>(root).Any(x=>x.Text.Contains("IPv6",StringComparison.Ordinal) || x.Text.Contains("键鼠协助",StringComparison.Ordinal)))
            throw new IOException("The HUD should keep network details within the icon.");
        Press("隐藏监控数据");
        var hud=Elements<DesktopHud>(root).Single();
        if (hud.State.Visible || more.Visibility!=Visibility.Visible)
            throw new IOException("Hiding monitoring must leave the HUD settings available.");
        Press("显示监控数据");
        if (!hud.State.Visible)
            throw new IOException("The HUD monitoring could not be restored.");
        if (Action("结束会话").Visibility!=Visibility.Visible || Action("全屏").Visibility!=Visibility.Visible)
            throw new IOException("Active session commands are missing from the HUD menu.");
        root.UpdateLayout();
        void Snapshot(string? target,int width,int height)
        {
            if (target is null) return;
            var image=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            image.Render(root);
            var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file=File.Create(target);
            png.Save(file);
        }
        Snapshot(destination,1050,650);
        root.Measure(new Size(424,240));
        root.Arrange(new Rect(0,0,424,240));
        root.UpdateLayout();
        var fileList=Elements<ListBox>(root).Single();
        if (fileList.ActualHeight<38 || fileList.ActualWidth<130 || fileList.TranslatePoint(new Point(0,0),root).X<260)
            throw new IOException("The compact viewer must fit a file row and keep room for remote controls.");
        Snapshot(Path.ChangeExtension(destination,".compact.png"),424,240);
        Console.WriteLine("PASS remote viewer HUD, paged target workspace, local search and clipboard controls");
    }

    private static async Task TestAsync(string? preview,bool statusOnly,CancellationToken token)
    {
        if (!DesktopInputTarget.IsInteractiveDesktop()) throw new IOException("Run this probe on an unlocked Windows desktop.");
        var screen=System.Windows.Forms.Screen.PrimaryScreen ?? throw new IOException("No physical display.");
        var fixture=new Window { WindowStyle=WindowStyle.None,ResizeMode=ResizeMode.NoResize,Topmost=true,
            ShowInTaskbar=false,Title="CampusLink controlled test scene",Content=Scene(0),WindowStartupLocation=WindowStartupLocation.Manual };
        fixture.SourceInitialized+=(_,_) =>
        {
            var b=screen.Bounds;
            if (!SetWindowPos(new WindowInteropHelper(fixture).Handle,new(-1),b.X,b.Y,b.Width,b.Height,0x10))
                throw new IOException("Cannot cover the display used by the capture probe.");
        };
        if (!statusOnly) fixture.Show();
        var root=Directory.CreateTempSubdirectory("campuslink-desktop-probe-");
        try
        {
            using var near=new BrowserRtc(true,useStun:false,desktopEnabled:true,desktopVideo:DesktopVideoCodec.ReceiveFormats);
            using var far=new BrowserRtc(false,useStun:false,desktopEnabled:true);
            using var files=new BrowserTransfers(root.FullName);
            using var other=new BrowserTransfers(root.FullName);
            far.RemoteDescription(await near.LocalDescriptionAsync(true,token),true);
            near.RemoteDescription(await far.LocalDescriptionAsync(false,token),false);
            await Task.WhenAll(files.AttachAsync(near,token),other.AttachAsync(far,token));
            var peer=other.Desktop ?? throw new IOException("No desktop capability.");
            await peer.WaitReadyAsync(token);
            var notices = new List<string>();
            var trusted=new DesktopTrustedDevices(root.FullName);
            using var remote = new RemoteDesktop(fixture, text=> { notices.Add(text); Console.WriteLine("NOTICE "+text); },trusted);
            using var identity=ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string identityKey=Convert.ToBase64String(identity.ExportSubjectPublicKeyInfo());
            var localClipboard = files.Clipboard ?? throw new IOException("No clipboard capability.");
            var peerClipboard = other.Clipboard ?? throw new IOException("No peer clipboard capability.");
            var tracked = remote.Track(files.Desktop,"实验室电脑",localClipboard) ?? throw new IOException("No connected peer.");
            await using var incoming=peer.ReadAsync(token).GetAsyncEnumerator();

            var id=Guid.NewGuid();
            DesktopProtocol.Send(peer,DesktopMessage.Request,id);
            Verify(await Next(),id,DesktopMessage.RequestReceived);
            var consent=await WaitWindow("远程协助请求",token);
            var checkbox=Elements<CheckBox>(consent).Single(b=>((string)b.Content).StartsWith("同时",StringComparison.Ordinal));
            if (checkbox.IsChecked==true) throw new IOException("Keyboard/mouse permission was enabled by default.");
            DesktopProtocol.Send(peer,DesktopMessage.Input,id,new DesktopInput(DesktopInputKind.KeyDown,Detail:0x47).Encode());
            Task<byte[]> firstMessage=Next();
            if (await Task.WhenAny(firstMessage,Task.Delay(250,token))==firstMessage)
                throw new IOException("Screen or state was sent before explicit consent.");

            long started = Stopwatch.GetTimestamp();
            peerClipboard.SetDesktopSession(id);
            if (localClipboard.Active) throw new IOException("Clipboard started before the host accepted desktop sharing.");
            Click(consent,"开始共享");
            byte[] accept=await firstMessage;
            Verify(accept,id,DesktopMessage.Accept);
            if (accept.AsSpan(DesktopProtocol.HeaderSize).SequenceEqual(new byte[] { 0 })==false)
                throw new IOException("View-only approval enabled control.");
            const long probeStamp=12345678;
            byte[] sentProbe=new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(sentProbe,probeStamp);
            DesktopProtocol.Send(peer,DesktopMessage.Probe,id,sentProbe);
            bool confirmedLatencyProbe=false;
            while (!localClipboard.Active || !peerClipboard.Active) await Task.Delay(15,token);
            if (!localClipboard.Automatic || !peerClipboard.Automatic)
                throw new IOException("Approved view-only desktop session did not auto-bind the clipboard.");
            var sharing=await WaitWindow("正在共享 · CampusLink",token);
            await CheckCompact(sharing,preview is null ? null : Path.ChangeExtension(preview,".sharing.png"));
            if (!Elements<TextBlock>(sharing).Where(t=>t.IsVisible).Select(t=>t.Text).SequenceEqual(new[] { "实验室电脑" }))
                throw new IOException("The sharing strip must show just the remote device name alongside its icons.");
            foreach (var name in new[] { "最小化到任务栏","收起为小图标","结束共享" })
                CheckSharingHit(sharing,FindNamedButton(sharing,name));
            double right=sharing.Left+sharing.ActualWidth, top=sharing.Top, fullWidth=sharing.ActualWidth;
            var sharingHandle=new WindowInteropHelper(sharing).Handle;
            if (Math.Abs(right-(SystemParameters.WorkArea.Right-16))>1 || Math.Abs(top-(SystemParameters.WorkArea.Top+40))>1)
                throw new IOException("The sharing status is not inset from the upper-right work area.");
            InvokeButton(sharing,"收起为小图标");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            double dockedRight=SystemParameters.WorkArea.Right;
            if (Math.Abs(sharing.ActualWidth-44)>1 || Math.Abs(sharing.ActualHeight-44)>1 ||
                Math.Abs(sharing.Left+sharing.ActualWidth-dockedRight)>1 || Math.Abs(sharing.Top-top)>1 ||
                sharing.WindowState!=WindowState.Normal || !sharing.ShowInTaskbar || !sharing.Topmost ||
                new WindowInteropHelper(sharing).Handle!=sharingHandle)
                throw new IOException($"The sharing icon did not dock to the nearest edge: {sharing.ActualWidth} × {sharing.ActualHeight}, at {sharing.Left}, {sharing.Top}.");
            var secondary=new Rect(-1600,20,1600,860);
            if (RemoteDesktop.SharingPosition(new(-1596,250,44,44),secondary,true)!=new Point(-1600,250) ||
                RemoteDesktop.SharingPosition(new(-54,250,44,44),secondary,true)!=new Point(-44,250) ||
                RemoteDesktop.SharingPosition(new(-800,26,44,44),secondary,true)!=new Point(-800,20) ||
                RemoteDesktop.SharingPosition(new(-800,830,44,44),secondary,true)!=new Point(-800,836) ||
                RemoteDesktop.SharingPosition(new(-1780,250,232,44),secondary,false)!=new Point(-1600,250))
                throw new IOException("The compact sharing window must dock to any edge and expand inside the same monitor.");
            const string expandSharing="正在共享屏幕 · 仅观看，展开共享提示";
            var compactIcon=FindNamedButton(sharing,expandSharing);
            CheckSharingHit(sharing,compactIcon);
            if (statusOnly) await DragSharingIcon(sharing,compactIcon,token);
            double expandedLeft=Math.Max(SystemParameters.WorkArea.Left,sharing.Left+sharing.ActualWidth-fullWidth);
            double expandedTop=sharing.Top;
            if (preview is not null) await SaveWindow(sharing,Path.ChangeExtension(preview,".sharing-icon.png"));
            var animation=((Grid)fixture.Content).Children.OfType<Border>().Last();
            int samples=0;
            EventHandler tick=(_,_)=>animation.Background=new SolidColorBrush(Color.FromRgb((byte)(50+samples++%100),92,148));
            CompositionTarget.Rendering+=tick;
            var wireReader=new DesktopFrameReader();
            int frames=0,delta=0,lossless=0,bytes=0,minWidth=int.MaxValue,maxWidth=0;
            double first=-1,peak=0;
            var recent=new Queue<long>();
            try
            {
                while (frames==0 || !statusOnly && Stopwatch.GetElapsedTime(started).TotalSeconds<4.5)
                {
                    var frame=await ReadFrame();
                    if (frame.Format==DesktopPixels.LosslessBgr32)
                    {
                        lossless++;
                        int length=frame.Region.RegionWidth*frame.Region.RegionHeight*4;
                        var pixels=System.Buffers.ArrayPool<byte>.Shared.Rent(length);
                        try { frame.DecodeLossless(pixels.AsSpan(0,length)); }
                        finally { System.Buffers.ArrayPool<byte>.Shared.Return(pixels); }
                    }
                    else
                    {
                        using var buffer=new MemoryStream(frame.Image,false);
                        var decoded=BitmapDecoder.Create(buffer,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
                        if (decoded.PixelWidth!=frame.Region.RegionWidth) throw new IOException("JPEG decode dimension mismatch.");
                    }
                    if (frames++==0) first=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (!frame.Region.Full) delta++;
                    minWidth=Math.Min(minWidth,frame.Region.Width); maxWidth=Math.Max(maxWidth,frame.Region.Width);
                    bytes+=frame.Image.Length;
                    long stamp=Stopwatch.GetTimestamp();
                    recent.Enqueue(stamp);
                    while (recent.TryPeek(out var head) && Stopwatch.GetElapsedTime(head,stamp).TotalSeconds>1) recent.Dequeue();
                    if (Stopwatch.GetElapsedTime(started,stamp).TotalSeconds>=1) peak=Math.Max(peak,recent.Count);
                    Ack(frame);
                }
                if (!statusOnly && (frames<12 || delta==0)) throw new IOException("Capture did not stream changing areas continuously.");
                double seconds=Stopwatch.GetElapsedTime(started).TotalSeconds;
                if (!statusOnly)
                    Console.WriteLine($"PASS desktop opt-in, view-only, capture and delta decode; first frame {first:F0} ms, {frames/seconds:F1} frames/s average, {peak:F0} peak over 1 s ({delta}/{frames} deltas, {lossless} lossless), {(bytes*8/seconds/1_000_000):F2} Mbit/s, width {minWidth}–{maxWidth}px");

                if (!statusOnly && maxWidth>1280)
                {
                    // Hold acknowledgements to exercise the exact same rate control as a congested path.
                    long slow=Stopwatch.GetTimestamp();
                    int congestedWidth=maxWidth;
                    while (Stopwatch.GetElapsedTime(slow).TotalSeconds<3.2)
                    {
                        var frame=await ReadFrame();
                        congestedWidth=Math.Min(congestedWidth,frame.Region.Width);
                        await Task.Delay(330,token);
                        Ack(frame);
                    }
                    if (congestedWidth>=maxWidth) throw new IOException("Backpressure did not reduce screen resolution.");
                    Console.WriteLine($"PASS simulated slow receiver: adaptive width {maxWidth} → {congestedWidth}px");
                }
            }
            finally { CompositionTarget.Rendering-=tick; }
            InvokeButton(sharing,expandSharing);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (Math.Abs(sharing.ActualWidth-fullWidth)>1 || Math.Abs(sharing.Left-expandedLeft)>1 ||
                Math.Abs(sharing.Top-expandedTop)>1)
                throw new IOException($"The sharing panel did not expand at its docked position: {sharing.ActualWidth} × {sharing.ActualHeight} at {sharing.Left}, {sharing.Top}.");
            InvokeButton(sharing,"最小化到任务栏");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (sharing.WindowState!=WindowState.Minimized)
                throw new IOException("The sharing strip's taskbar button did not minimize the window.");
            sharing.WindowState=WindowState.Normal;
            await MinimizeFromClose(sharing);
            bool receivedPulse=false;
            while (!receivedPulse || !confirmedLatencyProbe)
            {
                var message=await Next();
                if (!DesktopProtocol.TryRead(message,out var type,out var messageId) || messageId!=id) continue;
                if (type==DesktopMessage.End) throw new IOException("Sharing ended while checking the pulse and HUD RTT.");
                if (type==DesktopMessage.Pulse) receivedPulse=true;
                if (type==DesktopMessage.ProbeReply && message.AsSpan(DesktopProtocol.HeaderSize).SequenceEqual(sentProbe))
                    confirmedLatencyProbe=true;
            }
            if (!localClipboard.Active || !peerClipboard.Active)
                throw new IOException("Minimizing the sharing status broke clipboard binding.");
            sharing.WindowState=WindowState.Normal;
            InvokeButton(sharing,"结束共享");
            while (peerClipboard.Active) await Task.Delay(15,token);
            if (localClipboard.Active) throw new IOException("Clipboard remained active after ending desktop sharing.");
            peerClipboard.SetDesktopSession(null);
            while (true)
            {
                var message=await Next();
                if (DesktopProtocol.TryRead(message,out var m,out var s) && m==DesktopMessage.End && s==id) break;
            }
            Console.WriteLine("PASS sharing strip, compact docking, expand, minimize and stop"+(statusOnly ? ", including mouse drag" : ""));

            if (statusOnly)
            {
                var retry=Guid.NewGuid();
                DesktopProtocol.Send(peer,DesktopMessage.Request,retry);
                Verify(await Next(),retry,DesktopMessage.RequestReceived);
                var nextConsent=await WaitWindow("远程协助请求",token);
                CloseFromChrome(nextConsent);
                // The consent form is not a passive indicator: × must still decline the request.
                Verify(await Next(),retry,DesktopMessage.Decline);
                Console.WriteLine("PASS immediate retry on the same connection shows a fresh consent prompt; consent × declines");
                return;
            }

            async Task<DesktopFrame> ReadFrame()
            {
                while (true)
                {
                    var msg=await Next();
                    if (!DesktopProtocol.TryRead(msg,out var type,out var session) || session!=id) throw new IOException("Wrong desktop stream.");
                    if (type==DesktopMessage.End) throw new IOException("Capture ended: "+string.Join(" / ",notices));
                    if (type==DesktopMessage.ProbeReply && msg.AsSpan(DesktopProtocol.HeaderSize).SequenceEqual(sentProbe)) confirmedLatencyProbe=true;
                    if (type==DesktopMessage.Frame) wireReader.Start(msg.AsSpan(DesktopProtocol.HeaderSize));
                    if (type==DesktopMessage.Pixels && wireReader.Read(msg.AsSpan(DesktopProtocol.HeaderSize)) is { } frame) return frame;
                }
            }

            void Ack(DesktopFrame frame)
            {
                Span<byte> ack=stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(ack,frame.Sequence);
                DesktopProtocol.Send(peer,DesktopMessage.Presented,id,ack);
            }

            fixture.Show();
            remote.Request(tracked);
            byte[] request=await Next();
            if (!DesktopProtocol.TryRead(request,out var kind,out id) || kind!=DesktopMessage.Request) throw new IOException("Controller did not request consent.");
            var viewer=await WaitWindow("备用远程桌面 · 实验室电脑",token);
            if (!fixture.IsVisible || viewer.Owner is not null || !viewer.ShowInTaskbar ||
                viewer.Icon?.ToString().Contains("/RemoteDesktop.ico",StringComparison.Ordinal)!=true)
                throw new IOException("The independent remote window must use the remote desktop icon.");
            await CheckCompact(viewer,preview is null ? null : Path.ChangeExtension(preview,".waiting.png"));
            ClickCloseButton(viewer);
            var cancelClose=await WaitWindow("关闭远程桌面？",token);
            if (cancelClose.Owner!=viewer || !fixture.IsVisible)
                throw new IOException("The viewer must own the confirmation without hiding the workbench.");
            if (preview is not null) await SaveWindow(cancelClose,Path.ChangeExtension(preview,".confirm.png"));
            Click(cancelClose,"取消");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (!viewer.IsVisible || !fixture.IsVisible)
                throw new IOException("Cancelling close interrupted the remote workspace.");
            await ClickViewerMenu(viewer,"最小化");
            DesktopProtocol.Send(peer,DesktopMessage.Accept,id,[1]);
            var tile=Scene(1);
            var width=1920;
            var height=1080;
            tile.Measure(new(width,height));
            tile.Arrange(new(0,0,width,height));
            tile.UpdateLayout();
            var source=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            source.Render(tile);
            var encoder=new JpegBitmapEncoder { QualityLevel=92 };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var jpeg=new MemoryStream();
            encoder.Save(jpeg);
            byte[] picture=jpeg.ToArray();
            await Present(1);
            if (viewer.WindowState!=WindowState.Minimized)
                throw new IOException("First frame restored a window the user had minimized.");
            viewer.WindowState=WindowState.Normal;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (viewer.ActualHeight<=160) throw new IOException("Viewer did not expand after the first frame.");
            if (!Elements<TextBlock>(viewer).Any(t=>t.Text.Contains("1920 × 1080",StringComparison.Ordinal)))
                throw new IOException("Viewer did not display the negotiated resolution.");
            int nextViewerSequence=2;
            if ((peer.RemoteVideo&DesktopVideoFormats.H264)!=0)
            {
                int codedHeight=height&~15;
                var region=new DesktopRegion(width,codedHeight,0,0,width,codedHeight);
                var bgr=new byte[width*codedHeight*4];
                source.CopyPixels(new Int32Rect(0,0,width,codedHeight),bgr,width*4,0);
                using var avc=new DesktopVideoCodec(width,codedHeight,true);
                for (int i=0;i<4;i++)
                {
                    byte[] payload=avc.Encode(bgr) ?? throw new IOException("Test encoder buffered a frame.");
                    new DesktopFrame(nextViewerSequence++,region,payload,DesktopPixels.H264).Send(peer,id,token);
                    while (true)
                    {
                        var message=await Next();
                        if (!DesktopProtocol.TryRead(message,out var m,out var current) || current!=id) continue;
                        if (m is DesktopMessage.End or DesktopMessage.VideoFallback) throw new IOException("Viewer rejected the H.264 test stream.");
                        if (m==DesktopMessage.Presented) break;
                    }
                }
                while (!Elements<TextBlock>(viewer).Any(t=>t.Text.Contains("1920 × 1072",StringComparison.Ordinal) && t.Text.Contains("H.264",StringComparison.Ordinal)))
                    await Task.Delay(15,token);
                Console.WriteLine("PASS actual WPF viewer presented negotiated H.264 and displays the active codec");
            }
            await ClickViewerMenu(viewer,"输入文字…");
            const string composed="远程中文输入，𠮷";
            Elements<TextBox>(viewer).Single(t=>t.IsVisible).Text=composed;
            Click(viewer,"发送文字");
            while (true)
            {
                var message=await Next();
                if (DesktopProtocol.TryRead(message,out var m,out var s) && s==id && m==DesktopMessage.InputText)
                {
                    if (DesktopText.Read(message.AsSpan(DesktopProtocol.HeaderSize))!=composed)
                        throw new IOException("The viewer changed the controller's composed text.");
                    break;
                }
                if (m==DesktopMessage.End) throw new IOException("IME text was not sent.");
            }
            if (!statusOnly)
            {
                double previousWidth=viewer.ActualWidth;
                await ClickViewerMenu(viewer,"全屏");
                if (viewer.WindowState!=WindowState.Maximized || viewer.ResizeMode!=ResizeMode.NoResize)
                    throw new IOException("Fullscreen toggle did not take effect.");
                await ClickViewerMenu(viewer,"退出全屏");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (Math.Abs(viewer.ActualWidth-previousWidth)>2) throw new IOException("Fullscreen changed the normal viewer width.");
            }
            if (preview is not null) await SaveWindow(viewer,preview);
            await ClickViewerMenu(viewer,"最小化");
            await Present(nextViewerSequence);
            viewer.WindowState=WindowState.Normal;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CloseFromChrome(viewer);
            Click(await WaitWindow("关闭远程桌面？",token),"关闭远程桌面");
            while (true)
            {
                var message=await Next();
                if (DesktopProtocol.TryRead(message,out var m,out var s) && m==DesktopMessage.End && s==id) break;
            }
            if (!fixture.IsVisible || viewer.IsVisible)
                throw new IOException("Confirming close did not return to the original workbench.");
            Console.WriteLine("PASS independent viewer, close confirmation and cancellation, frames while minimized, and return to workbench");

            remote.Request(tracked);
            Guid retryId;
            while (true)
            {
                if (DesktopProtocol.TryRead(await Next(),out var m,out retryId) && m==DesktopMessage.Request) break;
            }
            var retryViewer=await WaitWindow("备用远程桌面 · 实验室电脑",token);
            CloseFromChrome(retryViewer);
            var pendingClose=await WaitWindow("关闭远程桌面？",token);
            DesktopProtocol.Send(peer,DesktopMessage.End,retryId);
            while (retryViewer.IsVisible || pendingClose.IsVisible || !fixture.IsVisible) await Task.Delay(15,token);
            Console.WriteLine("PASS peer disconnect dismisses pending confirmation and restores the workbench");

            async Task Present(int sequence)
            {
                new DesktopFrame(sequence,new(width,height,0,0,width,height),picture).Send(peer,id,token);
                while (true)
                {
                    var message=await Next();
                    if (!DesktopProtocol.TryRead(message,out var m,out var s) || s!=id) continue;
                    if (m==DesktopMessage.End) throw new IOException("Viewer failed to present: "+string.Join(" / ",notices));
                    if (m==DesktopMessage.Presented && BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(DesktopProtocol.HeaderSize))==sequence) return;
                }
            }

            if (statusOnly) return;

            if (DesktopInputTarget.CanControl)
            {
                // Only use a local window with this throwaway input field; never type into another app.
                fixture.Content=new Grid { Background=Brushes.White };
                var input=new TextBox { Width=400,Height=50,VerticalAlignment=VerticalAlignment.Center,
                    HorizontalAlignment=HorizontalAlignment.Center };
                ((Grid)fixture.Content).Children.Add(input);
                fixture.Show();
                id=Guid.NewGuid();
                DesktopProtocol.Send(peer,DesktopMessage.Request,id,peer.CreateTrustProof(id,identity)!);
                var allowControl=await WaitWindow("远程协助请求",token);
                Elements<CheckBox>(allowControl).Single(b=>((string)b.Content).StartsWith("信任",StringComparison.Ordinal)).IsChecked=true;
                Elements<CheckBox>(allowControl).Single(b=>((string)b.Content).StartsWith("同时",StringComparison.Ordinal)).IsChecked=true;
                Click(allowControl,"开始共享");
                var granted=await Next();
                Verify(granted,id,DesktopMessage.Accept);
                if (granted.Length!=DesktopProtocol.HeaderSize+1 || granted[^1]!=1) throw new IOException("Local keyboard/mouse approval failed.");
                fixture.Activate();
                input.Focus();
                await Dispatcher.Yield(DispatcherPriority.Input);
                if (GetForegroundWindow()!=new WindowInteropHelper(fixture).Handle || !input.IsKeyboardFocused)
                    throw new IOException("Probe fixture did not own the foreground; no keyboard input was sent.");
                DesktopProtocol.Send(peer,DesktopMessage.Input,id,new DesktopInput(DesktopInputKind.KeyDown,Detail:0x47).Encode());
                DesktopProtocol.Send(peer,DesktopMessage.Input,id,new DesktopInput(DesktopInputKind.KeyUp,Detail:0x47).Encode());
                var until=Stopwatch.GetTimestamp();
                while (input.Text.Length==0 && Stopwatch.GetElapsedTime(until)<TimeSpan.FromSeconds(2))
                    await Task.Delay(15,token);
                if (!string.Equals(input.Text,"g",StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Authorized remote keyboard did not reach the local fixture.");
                DesktopProtocol.Send(peer,DesktopMessage.InputText,id,DesktopText.Encode(composed)!);
                until=Stopwatch.GetTimestamp();
                while (!input.Text.EndsWith(composed,StringComparison.Ordinal) && Stopwatch.GetElapsedTime(until)<TimeSpan.FromSeconds(2))
                    await Task.Delay(15,token);
                if (!input.Text.EndsWith(composed,StringComparison.Ordinal))
                    throw new IOException("Authorized Unicode text did not reach the host's focused test window.");
                InvokeButton(await WaitWindow("正在共享 · CampusLink",token),"结束共享");
                Console.WriteLine("PASS explicit consent, actual Windows keyboard and Chinese Unicode input (including a supplementary character)");
                while (true)
                {
                    var m=await Next();
                    if (DesktopProtocol.TryRead(m,out var k,out var s) && k==DesktopMessage.End && s==id) break;
                }
                if (new DesktopTrustedDevices(root.FullName).Find(identityKey) is not { Control:true })
                    throw new IOException("The explicit remembered device grant was not saved.");

                id=Guid.NewGuid();
                DesktopProtocol.Send(peer,DesktopMessage.Request,id,peer.CreateTrustProof(id,identity)!);
                var auto=await Next();
                Verify(auto,id,DesktopMessage.Accept);
                if (auto[^1]!=1 || Application.Current.Windows.Cast<Window>().Any(w=>w.Title=="远程协助请求" && w.IsVisible))
                    throw new IOException("Trusted connection required a second approval or lost its saved permission.");
                remote.RevokeTrust(identityKey);
                while (true)
                {
                    var m=await Next();
                    if (DesktopProtocol.TryRead(m,out var k,out var s) && k==DesktopMessage.End && s==id) break;
                }
                if (new DesktopTrustedDevices(root.FullName).Find(identityKey) is not null)
                    throw new IOException("Revocation did not remove the durable grant.");
                Console.WriteLine("PASS saved trust grants one-click assistance, and revocation ends the active session");
            }
            else Console.WriteLine("SKIP real keyboard injection: run the probe without administrator privileges");

            if (!WindowsRemoteLogin.TryAddress("LAB-PC:3390",out var custom) || custom!="lab-pc:3390" ||
                !WindowsRemoteLogin.TryAddress("fd00::7",out var ip) || ip!="[fd00::7]" ||
                WindowsRemoteLogin.TryAddress("host /admin",out _) || WindowsRemoteLogin.TryAddress("host:66000",out _))
                throw new IOException("Windows Remote Desktop target validation failed.");
            _=fixture.Dispatcher.InvokeAsync(()=>new RemoteAccessSettings(fixture,root.FullName,remote).Show());
            var settings=await WaitWindow("远程访问 · CampusLink",token);
            var advanced=Elements<Expander>(settings).Single();
            if (advanced.IsExpanded || Elements<TextBox>(settings).Any(t=>t.IsVisible))
                throw new IOException("Manual remote-access options should be collapsed by default.");
            advanced.IsExpanded=true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (!Elements<Button>(settings).Any(b=>b.IsVisible && Equals(b.Content,"打开 Windows 登录")) ||
                Elements<Button>(settings).Any(b=>b.IsVisible && Equals(b.Content,"唤醒")))
                throw new IOException("Windows sign-in must remain available without a standalone wake action.");
            if (preview is not null)
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var img=new RenderTargetBitmap((int)Math.Ceiling(settings.ActualWidth),(int)Math.Ceiling(settings.ActualHeight),96,96,PixelFormats.Pbgra32);
                img.Render((Visual)settings.Content);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(img));
                using var output=File.Create(Path.ChangeExtension(preview,".settings.png"));
                png.Save(output);
            }
            settings.Close();
            Console.WriteLine("PASS native Windows login and network wake entry points; no actual sleep or OS sign-in on this fixture");

            async Task<byte[]> Next() => await incoming.MoveNextAsync() ? incoming.Current : throw new IOException("Desktop channel closed.");
        }
        finally
        {
            fixture.Close();
            foreach (string file in new[] { "remote-identity.dat","remote-identity.dat.tmp" }) File.Delete(Path.Combine(root.FullName,file));
            root.Delete();
        }
    }

    private static Grid Scene(int theme)
    {
        var grid=new Grid { Background=new SolidColorBrush(Color.FromRgb(237,243,250)) };
        var text=new StackPanel { Margin=new(78,52,650,30) };
        text.Children.Add(new TextBlock { Text="CAMPUSLINK / INTERACTIVE TEST",FontSize=20,FontWeight=FontWeights.SemiBold,Foreground=Brushes.SteelBlue });
        text.Children.Add(new TextBlock { Text="远程桌面 · 测试画面",FontSize=57,FontWeight=FontWeights.Bold,Margin=new(0,26,0,8) });
        text.Children.Add(new TextBlock { Text="模拟工作区　　•　　编码与渲染检查",FontSize=29,Foreground=Brushes.DimGray });
        var code=new StackPanel { Margin=new(0,16,0,0) };
        for(int row=1;row<=13;row++)
            code.Children.Add(new TextBlock { Text=$"{row:00}     {new[] { "CampusLink / synthetic frame", "capture  →  encode  →  present", "桌面文字 · 按钮 · 窗口边缘" }[row%3]}",
                FontFamily=new("Consolas, Microsoft YaHei UI"),FontSize=22,Margin=new(0,8,0,0),Foreground=Brushes.DarkSlateGray });
        text.Children.Add(code);
        grid.Children.Add(text);
        grid.Children.Add(new Border { Width=370,Height=230,HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,
            Margin=new(0,0,78,67),CornerRadius=new(27),Background=theme==1 ? Brushes.SteelBlue : Brushes.CadetBlue,
            Child=new TextBlock { Text="运动区域",FontSize=27,Foreground=Brushes.White,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center } });
        return grid;
    }

    private static void Verify(byte[] packet,Guid id,DesktopMessage expected)
    {
        if (!DesktopProtocol.TryRead(packet,out var kind,out var actual) || kind!=expected || actual!=id)
            throw new IOException("Expected "+expected+" but received "+kind+".");
    }

    private static async Task<Window> WaitWindow(string title,CancellationToken token)
    {
        while (Application.Current.Windows.Cast<Window>().FirstOrDefault(w=>w.Title==title && w.IsVisible) is not { } window)
            await Task.Delay(15,token);
        return Application.Current.Windows.Cast<Window>().First(w=>w.Title==title && w.IsVisible);
    }

    private static void Click(Window window,string caption) =>
        Elements<Button>(window).Single(b=>Equals(b.Content,caption)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task ClickViewerMenu(Window viewer,string caption)
    {
        var more=Elements<Button>(viewer).Single(b=>Equals(b.Content,"⋯"));
        var menu=more.ContextMenu;
        more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!menu.IsOpen || menu.PlacementTarget!=more) throw new IOException("The HUD did not open its settings menu.");
        var item=menu.Items.OfType<MenuItem>().Single(i=>Equals(i.Header,caption) && i.Visibility==Visibility.Visible);
        menu.IsOpen=false;
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static void CloseFromChrome(Window window) =>
        SendMessage(new WindowInteropHelper(window).Handle,0x0112,0xf060,0); // WM_SYSCOMMAND / SC_CLOSE

    private static void ClickCloseButton(Window window)
        => InvokeButton(window,"关闭窗口");

    private static void InvokeButton(Window window,string name)
    {
        var button=FindNamedButton(window,name);
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static Button FindNamedButton(Window window,string name) =>
        Elements<Button>(window).Single(b=>b.IsVisible && AutomationProperties.GetName(b)==name);

    private static void CheckSharingHit(Window window,Button button)
    {
        var center=button.PointToScreen(new Point(button.ActualWidth/2,button.ActualHeight/2));
        var screenPoint=(nint)((ushort)(int)center.X | (ushort)(int)center.Y << 16);
        var hit=SendMessage(new WindowInteropHelper(window).Handle,0x84,0,screenPoint); // WM_NCHITTEST / HTCLIENT
        if (hit!=1)
            throw new IOException($"Window chrome intercepted clicks on {AutomationProperties.GetName(button)} at {center} (hit {hit}).");
    }

    private static async Task DragSharingIcon(Window window,Button icon,CancellationToken token)
    {
        window.Activate();
        var hwnd=new WindowInteropHelper(window).Handle;
        var area=System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
        var start=icon.PointToScreen(new Point(icon.ActualWidth/2,icon.ActualHeight/2));
        var end=new Point(area.Left+24,area.Top+area.Height/2);
        if (!ReadGroupProbeCursor(out var saved)) throw new IOException("Cannot read the probe cursor.");
        await Task.Run(async ()=>
        {
            try
            {
                SetGroupProbeCursor((int)start.X,(int)start.Y);
                await Task.Delay(60,token);
                GroupProbeMouse(0x0002,0,0,0,0);
                for (int step=1;step<=12;step++)
                {
                    await Task.Delay(35,token);
                    var point=start+(end-start)*(step/12d);
                    SetGroupProbeCursor((int)point.X,(int)point.Y);
                }
            }
            finally
            {
                GroupProbeMouse(0x0004,0,0,0,0);
                await Task.Delay(80);
                SetGroupProbeCursor(saved.X,saved.Y);
            }
        },token);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!icon.IsVisible || Math.Abs(window.Left-SystemParameters.WorkArea.Left)>1 ||
            window.Top<SystemParameters.WorkArea.Top+SystemParameters.WorkArea.Height/3)
            throw new IOException($"The compact sharing icon did not drag and dock without expanding: {window.Left}, {window.Top}.");
    }

    private static async Task MinimizeFromClose(Window window)
    {
        CloseFromChrome(window);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (window.WindowState!=WindowState.Minimized || !window.IsVisible || !window.ShowInTaskbar)
            throw new IOException("Native × did not minimize a restorable remote window.");
    }

    private static async Task CheckCompact(Window window,string? preview)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        // The viewer has a title bar; the sharing strip must stay one row.
        var (maxWidth,maxHeight)=window is DesktopViewer ? (370,160) : (234,45);
        if (window.ActualWidth>maxWidth || window.ActualHeight>maxHeight)
            throw new IOException($"Remote status is too large: {window.ActualWidth} × {window.ActualHeight}.");
        if (preview is not null) await SaveWindow(window,preview);
    }

    private static async Task SaveWindow(Window window,string preview)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var img=new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth),(int)Math.Ceiling(window.ActualHeight),96,96,PixelFormats.Pbgra32);
        img.Render(window);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(img));
        using var output=File.Create(preview);
        png.Save(output);
    }

    private static IEnumerable<T> Elements<T>(DependencyObject root) where T:DependencyObject
    {
        if (root is T t) yield return t;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            foreach(var child in Elements<T>(VisualTreeHelper.GetChild(root,i))) yield return child;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd,uint message,nint wParam,nint lParam);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int width,int height,uint flags);
}
