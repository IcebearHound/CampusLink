using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private static async Task DesktopDisplayResume(CancellationToken token,string? preview)
    {
        CheckDisplayPacing();

        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct=lifetime.Token;
        var root=Directory.CreateTempSubdirectory("campuslink-display-resume-");
        var main=new Window { Title="CampusLink display resume test",Width=420,Height=240 };
        try
        {
            using var local=new BrowserRtc(true,useStun:false,desktopEnabled:true);
            using var peer=new BrowserRtc(false,useStun:false,desktopEnabled:true);
            using var localFiles=new BrowserTransfers(root.FullName);
            using var peerFiles=new BrowserTransfers(root.FullName);
            peer.RemoteDescription(await local.LocalDescriptionAsync(true,ct),true);
            local.RemoteDescription(await peer.LocalDescriptionAsync(false,ct),false);
            await Task.WhenAll(localFiles.AttachAsync(local,ct),peerFiles.AttachAsync(peer,ct));
            var host=peerFiles.Desktop ?? throw new IOException("No desktop channel.");
            await host.WaitReadyAsync(ct);
            await using var incoming=host.ReadAsync(ct).GetAsyncEnumerator();
            async Task Read(DesktopMessage expected,Guid? id)
            {
                while (await incoming.MoveNextAsync())
                {
                    if (!DesktopProtocol.TryRead(incoming.Current,out var kind,out var found) || id is { } wanted && found!=wanted) continue;
                    if (kind==expected) return;
                    if (kind is DesktopMessage.InputText or DesktopMessage.ViewerDisplay)
                        throw new IOException($"Unexpected {kind} while waiting for {expected}.");
                }
                throw new IOException($"Desktop channel closed while waiting for {expected}.");
            }
            using var remote=new RemoteDesktop(main,_=>{});
            var tracked=remote.Track(localFiles.Desktop,"显示器测试") ?? throw new IOException("No tracked desktop peer.");
            main.Show();
            remote.Request(tracked);
            await Read(DesktopMessage.Request,null);
            if (!DesktopProtocol.TryRead(incoming.Current,out _,out var id)) throw new IOException("No viewer request.");
            DesktopProtocol.Send(host,DesktopMessage.Accept,id,[1]);

            var stream=new DesktopStream();
            int captures=0;
            const int width=1920,height=1080;
            var captureTask=Task.Factory.StartNew(()=>stream.Run(new(0,0,width,height),host,id,ct,draw:surface=>
            {
                Interlocked.Increment(ref captures);
                surface.Pixels.Fill(0x48); // A static desktop never reaches the usual adaptation sample count.
            }),CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
            try
            {
                await AcknowledgeFrame();
                var viewer=remote.Viewer ?? throw new IOException("No remote viewer.");
                var menu=Elements<Button>(viewer).Single(x=>Equals(x.Content,"⋯")).ContextMenu;
                var text=menu.Items.OfType<MenuItem>().Single(x=>Equals(x.Header,"输入文字…"));
                var box=Elements<TextBox>(viewer).Single();
                var send=Elements<Button>(viewer).Single(x=>Equals(x.Content,"发送文字"));
                var resume=Elements<Button>(viewer).Single(x=>Equals(x.Content,"恢复键鼠控制"));
                void OpenText(string value)
                {
                    text.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    box.Text=value;
                }
                void SendText()=>send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                viewer.WindowState=WindowState.Minimized;
                await Read(DesktopMessage.ViewerDisplay,id);
                ApplyPower(expected:0);
                await Task.Delay(120,ct);
                int minimizedCount=Volatile.Read(ref captures);
                await Task.Delay(180,ct);
                if (viewer.CanForwardInput || minimizedCount!=Volatile.Read(ref captures))
                    throw new IOException("Minimizing left capture or input active.");
                viewer.WindowState=WindowState.Normal;
                await Read(DesktopMessage.ViewerDisplay,id);
                ApplyPower(expected:1);
                await AcknowledgeFrame();
                if (remote.Viewer!=viewer || !viewer.CanForwardInput || resume.IsVisible)
                    throw new IOException("Restoring a minimized viewer lost the session or required reapproval.");
                Console.WriteLine("PASS minimized backup desktop stopped capture and restored the same authorized session");

                DesktopProtocol.Send(host,DesktopMessage.DesktopPaused,id,[1]);
                while (viewer.CanForwardInput) await Task.Delay(15,ct);
                if (!Elements<TextBlock>(viewer).Any(text=>text.IsVisible && text.Text==DesktopViewer.SecureDesktopText))
                    throw new IOException("The viewer did not explain a protected host desktop.");
                DesktopProtocol.Send(host,DesktopMessage.DesktopPaused,id,[0]);
                while (!viewer.CanForwardInput) await Task.Delay(15,ct);
                if (remote.Viewer!=viewer) throw new IOException("A protected host desktop replaced the active viewer.");

                NotifyDisplayPower(viewer,2); // dim is not off
                OpenText("正常");
                SendText();
                await Read(DesktopMessage.InputText,id);

                OpenText("熄屏期间的文字");
                bool console=DesktopDisplayPower.OnPhysicalConsole;
                // On a physical console, test the console notification can stop input on its own.
                NotifyDisplayPower(viewer,0,console);
                NotifyDisplayPower(viewer,0); // Overlapping/duplicate off notifications must stay off.
                SendText();
                await Read(DesktopMessage.ViewerDisplay,id);
                ApplyPower(expected:0);
                if (box.Text!="熄屏期间的文字") throw new IOException("The text composer accepted input with the display off.");
                await Task.Delay(120,ct); // Allow any capture in progress when the off message arrived to finish.
                int before=Volatile.Read(ref captures);
                await Task.Delay(120,ct);
                if (before!=Volatile.Read(ref captures)) throw new IOException("The host kept capturing while the viewer was off.");

                long woke=Stopwatch.GetTimestamp();
                NotifyDisplayPower(viewer,1);
                if (console)
                {
                    if (viewer.DisplayAwake!=false || resume.IsVisible)
                        throw new IOException("The session woke but the console still reported its display off.");
                    NotifyDisplayPower(viewer,1,console:true);
                }
                await Read(DesktopMessage.ViewerDisplay,id);
                ApplyPower(expected:1);
                await AcknowledgeFrame();
                if (remote.Viewer!=viewer || box.Text!="熄屏期间的文字")
                    throw new IOException("Waking the display replaced the viewer or replayed queued input.");
                if (viewer.CanForwardInput || !resume.IsVisible)
                    throw new IOException("The wake notification re-enabled control without a local confirmation.");
                double redraw=Stopwatch.GetElapsedTime(woke).TotalMilliseconds;
                SendText();
                if (box.Text!="熄屏期间的文字")
                    throw new IOException("Text was sent after wake without the user rearming control.");
                if (preview is not null) await SaveWindow(viewer,preview);
                resume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!viewer.CanForwardInput || resume.IsVisible)
                    throw new IOException("The local resume button did not re-enable control.");
                SendText();
                await Read(DesktopMessage.InputText,id);
                Console.WriteLine($"PASS display off and wake keep input paused until rearmed; {width}x{height} full frame restored in {redraw:F0} ms");

                async Task AcknowledgeFrame()
                {
                    await Read(DesktopMessage.Presented,id);
                    // The stream sends no frame on a static desktop absent a fresh baseline. At startup
                    // and wake the viewer must have actually drawn the expected full-size image.
                    if (remote.Viewer is not { } view || !Elements<TextBlock>(view).Any(x=>x.Text.StartsWith($"{width} × {height}",StringComparison.Ordinal)))
                        throw new IOException("The viewer did not draw the pre-blank resolution.");
                    stream.Presented(BinaryPrimitives.ReadInt32LittleEndian(incoming.Current.AsSpan(DesktopProtocol.HeaderSize)));
                }
                void ApplyPower(byte expected)
                {
                    if (incoming.Current.Length!=DesktopProtocol.HeaderSize+1 || incoming.Current[^1]!=expected)
                        throw new IOException("Invalid viewer display transition or input leaked while off.");
                    stream.SetViewerAwake(expected==1);
                }
            }
            finally
            {
                lifetime.Cancel();
                try { await captureTask; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }
        }
        finally
        {
            main.Close();
            root.Delete();
        }
    }

    private static void CheckDisplayPacing()
    {
        var time=new DesktopTestClock();
        var pacing=new DesktopPacing(true,time);
        var plan=pacing.Next(DesktopVideoFormats.H264);
        int oldEpoch=pacing.DisplayEpoch;
        pacing.Sent(1,200_000,2,false,true);
        pacing.Sent(2,125_000,4,true,false);
        pacing.SetViewerAwake(false);
        time.Advance(25);
        if (pacing.Next(DesktopVideoFormats.H264)!=plan)
            throw new IOException("Delayed paint while off lowered the selected stream quality.");
        pacing.Presented(1);
        pacing.SetViewerAwake(true);
        pacing.Sent(3,125_000,120,true,false,frameEpoch:oldEpoch);
        pacing.Presented(2);
        pacing.Presented(3);
        if (pacing.Next(DesktopVideoFormats.H264)!=plan || !pacing.CanCapture(plan,0))
            throw new IOException("Old feedback after wake altered quality or leaked capture credits.");
    }

    private static void NotifyDisplayPower(Window window,int state,bool console=false)
    {
        Span<byte> message=stackalloc byte[24];
        new Guid(console ? "6fe69556-704a-47a0-8f24-c28d936fda47" : "2b84c20e-ad23-4ddf-93db-05ffbd7efca5").TryWriteBytes(message);
        BinaryPrimitives.WriteInt32LittleEndian(message[16..],4);
        BinaryPrimitives.WriteInt32LittleEndian(message[20..],state);
        nint buffer=Marshal.AllocHGlobal(message.Length);
        try
        {
            Marshal.Copy(message.ToArray(),0,buffer,message.Length);
            SendDisplayMessage(new WindowInteropHelper(window).Handle,0x218,0x8013,buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("user32.dll",EntryPoint="SendMessageW")]
    private static extern nint SendDisplayMessage(nint hwnd,int message,nint wParam,nint lParam);
}
