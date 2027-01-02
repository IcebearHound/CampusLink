using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static class StreamingDesktopProbe
{
    internal static async Task RunAsync(string? preview,CancellationToken token)
    {
        CheckKeyboardCapture();
        CheckPointerLock();
        await CheckAdminInputAsync(preview,token);
        CheckRecovery();
        Check(DesktopInputTarget.IsProcessElevated((uint)Environment.ProcessId)==!DesktopInputTarget.CanControl &&
            !DesktopInputTarget.IsProcessElevated(0),"Reading the Windows token must distinguish elevation from an unreadable process.");
        Check(RemoteDesktop.StreamAddress(IPAddress.Parse("2001:db8::10"))=="[2001:db8::10]:47989","IPv6 endpoint formatting");
        Check(RemoteDesktop.StreamAddress(IPAddress.Parse("192.168.4.6"))=="192.168.4.6:47989","LAN endpoint formatting");
        Check(RemoteDesktop.StreamAddress(IPAddress.Parse("198.51.100.20")) is null &&
            RemoteDesktop.StreamAddress(IPAddress.Parse("fe80::1%3")) is null,"Unsupported endpoints must not be launched");
        CheckBlocker(false,true,true,"192.168.4.6","本机");
        CheckBlocker(true,false,true,"192.168.4.6","对方未报告串流能力");
        CheckBlocker(true,true,false,"192.168.4.6","无法验证设备身份");
        CheckBlocker(true,true,true,"198.51.100.20","当前网络路径");
        CheckBlocker(true,true,true,"192.168.4.6","通道已断开",closed:true);
        Check(ManagedDesktopHost.DecodePin("0012"u8)=="0012" && ManagedDesktopHost.DecodePin("1 22"u8) is null &&
            ManagedDesktopHost.DecodePin("12345"u8) is null,"Pairing PIN wire parser");
        using (var owned=StartFixture("--managed-stream-child"))
        using (var observer=Process.GetProcessById(owned.Process.Id))
        {
            var exited=observer.WaitForExitAsync(token);
            owned.BeginStartup();
            owned.EndStartup();
            observer.Refresh();
            Check(observer.PriorityClass!=ProcessPriorityClass.AboveNormal,"The startup boost must not outlive the launch.");
            Check(!exited.IsCompleted,"The process fixture was not running before closing the streaming job.");
            owned.Dispose();
            await exited.WaitAsync(TimeSpan.FromSeconds(5),token);
        }
        await CheckStreamHudAsync(preview,token);
        var root=Directory.CreateTempSubdirectory("campuslink-stream-probe-");
        var main=new Window {Width=360,Height=175};
        try
        {
            await StreamStartupChecks.RunAsync(token);
            var grants=new DesktopTrustedDevices(root.FullName);
            await CheckLockedHostAsync(main,grants,root.FullName,preview,token);
            grants.Trust(new("device","设备","screen",false));
            Check(grants.StreamGrants.Count==0,"Native view-only trust automatically granted streaming control");
            grants.TrustStream(new("device","设备"));
            grants=new(root.FullName);
            Check(grants.StreamGrants.Count==1 && grants.StreamGrants[0].Clipboard is null && grants.Grants.Single().Control==false,
                "An older streaming grant should not automatically acquire clipboard permission");
            grants.TrustStream(new("device","设备",Clipboard:false));
            Check(new DesktopTrustedDevices(root.FullName).StreamGrants.Single().Clipboard==false,
                "An explicit clipboard opt-out must stay distinct from an unanswered grant.");
            grants.TrustStream(new("device","设备",Clipboard:true));
            grants.TrustStream(new("other","其他设备",Clipboard:false));
            Check(TrustedInputSetup.SelectGrants(grants,"device").Single().Key=="device" &&
                TrustedInputSetup.SelectGrants(grants,null).Count==2,"First enrollment must only offer the selected device.");
            try { TrustedInputSetup.SelectGrants(grants,"unknown"); throw new InvalidOperationException("Unknown device enrolled."); }
            catch (IOException) { }
            grants.RevokeStream("other");
            Check(new DesktopTrustedDevices(root.FullName).StreamGrants.Single().Clipboard==true,"Streaming clipboard permission did not persist");
            using (var controller=new RemoteDesktop(main,_=>{},grants))
            {
                Check(!controller.CanAutoControl("device"),"An ordinary profile grant is not a protected administrator enrollment.");
                await controller.RevokeStreamTrustAsync(grants.StreamGrants.Single());
            }
            Check(grants.StreamGrants.Count==0 && grants.Find("device") is not null,"Revoking streaming also removed native trust");

            using var local=new BrowserRtc(true,useStun:false,desktopEnabled:true,desktopStreaming:true);
            using var peer=new BrowserRtc(false,useStun:false,desktopEnabled:true,desktopStreaming:true);
            using var localFiles=new BrowserTransfers(root.FullName);
            using var peerFiles=new BrowserTransfers(root.FullName);
            peer.RemoteDescription(await local.LocalDescriptionAsync(true,token),true);
            local.RemoteDescription(await peer.LocalDescriptionAsync(false,token),false);
            await Task.WhenAll(localFiles.AttachAsync(local,token),peerFiles.AttachAsync(peer,token));
            var notice=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock=new Program.DesktopTestClock();
            using var remote=new RemoteDesktop(main,message=>notice.TrySetResult(message),grants,clock:clock);
            var tracked=remote.Track(localFiles.Desktop,"流式测试电脑",localFiles.Clipboard)!;
            var clipboardTransitions=new System.Collections.Generic.List<bool>();
            remote.ClipboardSessionChanged+=(_,active)=>clipboardTransitions.Add(active);
            var wire=peerFiles.Desktop!;
            Check(BrowserWorkspace.StreamingBlocker(localFiles,tracked) is null && tracked.Wire.SupportsStreamingClipboard &&
                tracked.Wire.SupportsStreamPreview && peerFiles.Desktop!.SupportsStreamPreview,
                "The peer did not negotiate the new capability on the existing link.");
            var address=RemoteDesktop.StreamAddress(tracked.Wire.SelectedAddresses().Remote);
            Check(address is not null,"The established peer has no usable direct endpoint.");
            await using var inbox=wire.ReadAsync(token).GetAsyncEnumerator();
            remote.Request(tracked,streaming:true);
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var kind,out _) && kind==DesktopMessage.StreamRequest,
                "The new entry did not use the encrypted desktop lane.");
            DesktopProtocol.TryRead(inbox.Current,out _,out var id);
            byte[] proof=inbox.Current[DesktopProtocol.HeaderSize..];
            Check(wire.VerifyTrustProof(id,proof,streaming:true) is not null &&
                wire.VerifyTrustProof(id,proof) is null &&
                wire.VerifyTrustProof(Guid.NewGuid(),proof,streaming:true) is null,
                "A streaming proof was accepted for another scope or request.");
            DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,id);
            var window=Application.Current.Windows.Cast<Window>().Single(w=>w.Title=="远程桌面 · 流式测试电脑");
            while (!Elements<TextBlock>(window).Any(text=>text.Text.Contains("对方已收到",StringComparison.Ordinal)))
                await Task.Delay(10,token);
            Check(window.WindowStyle==WindowStyle.SingleBorderWindow && window.ResizeMode==ResizeMode.CanResize,
                "The requesting window lost the native minimize, maximize and close controls.");
            Check(Elements<ProgressBar>(window).Any(bar=>bar.IsVisible && bar.IsIndeterminate),
                "A streaming request should use the CampusLink progress window.");
            if (preview is not null)
            {
                window.UpdateLayout();
                var capture=new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth),(int)Math.Ceiling(window.ActualHeight),
                    96,96,PixelFormats.Pbgra32);
                capture.Render(window);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(capture));
                using var file=File.Create(preview);
                png.Save(file);
            }
            DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,id,[1]);
            while (!Elements<TextBlock>(window).Any(text=>text.Text.Contains("对方已允许",StringComparison.Ordinal)))
                await Task.Delay(10,token);
            clock.Advance((int)BundledStreamHost.StartupTimeout.TotalSeconds);
            await Task.Delay(1100,token); // Let the request watchdog observe a slow GPU startup.
            Check(remote.SessionActive,"The viewer expired before Sunshine's startup deadline.");
            DesktopProtocol.Send(wire,DesktopMessage.StreamReady,Guid.NewGuid(),[0]);
            Elements<Button>(window).Single(button=>Equals(button.Content,"⋯")).ContextMenu.Items.OfType<MenuItem>()
                .Single(item=>Equals(item.Header,"取消请求")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var stop,out var stoppedId) &&
                stop==DesktopMessage.End && stoppedId==id && localFiles.Peer is not null,
                "Closing the streaming request must end that session without disconnecting files.");

            remote.Request(tracked,streaming:true);
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var request,out id) && request==DesktopMessage.StreamRequest,
                "The controller could not resend a streaming request.");
            DesktopProtocol.Send(wire,DesktopMessage.Decline,id);
            Check((await notice.Task.WaitAsync(token)).Contains("对方拒绝了请求",StringComparison.Ordinal),
                "A declined streaming request must not be shown as an unsupported peer.");
            Check(remote.LastReport is null,"A canceled or declined streaming request must not create a session report.");
            Check(clipboardTransitions.Count==0,"Canceling or declining a request started sharing the clipboard.");

            remote.Request(tracked,streaming:true);
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var approved,out id) && approved==DesktopMessage.StreamRequest,
                "The controller could not send the clipboard-enabled request.");
            DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,id,[1]);
            DesktopProtocol.Send(wire,DesktopMessage.Features,id,[1 | 1<<5]); // Clipboard and pause support.
            DesktopProtocol.Send(wire,DesktopMessage.StreamReady,id,[0]);
            // This fixture has no workbench to launch Moonlight. The binding must start at readiness and be removed on launch failure.
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var failed,out var failedId) && failed==DesktopMessage.End && failedId==id &&
                clipboardTransitions.SequenceEqual(new[] { true,false }) && localFiles.Clipboard?.Active==false,
                "Clipboard sync should start with the authorized session and end if the viewer fails to launch.");

            remote.Request(tracked);
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var native,out _) && native==DesktopMessage.Request,
                "The original button did not keep the original protocol.");
            DesktopProtocol.TryRead(inbox.Current,out _,out var nativeId);
            DesktopProtocol.Send(wire,DesktopMessage.Accept,nativeId,[0]);
            byte[] image;
            using (var jpeg=new MemoryStream())
            {
                var encoder=new JpegBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(32,24,96,96,PixelFormats.Bgr32,null,
                    new byte[32*24*4],32*4)));
                encoder.Save(jpeg);
                image=jpeg.ToArray();
            }
            new DesktopFrame(1,new(32,24,0,0,32,24),image).Send(wire,nativeId,token);
            while (true)
            {
                Check(await inbox.MoveNextAsync(),"Native viewer closed before acknowledging a frame.");
                if (DesktopProtocol.TryRead(inbox.Current,out var type,out var current) &&
                    type==DesktopMessage.Presented && current==nativeId) break;
            }
            clock.Advance(1);
            DesktopProtocol.Send(wire,DesktopMessage.End,nativeId);
            while (remote.LastReport is null) await Task.Delay(10,token);
            Check(remote.LastReport is { Mode:RemoteDesktop.Mode.Screen, Width:32, Height:24, AverageFps:>0 } report &&
                report.Bytes==image.Length && localFiles.Peer is not null,
                "A remote stop must report native picture statistics without disconnecting paired devices.");
            Console.WriteLine("PASS streaming availability guidance, scoped trust, request/receipt, cancel and decline without disconnecting files");

            async Task<Guid> StartStream(string phase,bool previewStartup=false,bool adminMode=true)
            {
                remote.Request(tracked,RemoteDesktop.Mode.Streaming,adminMode:adminMode);
                Guid requestId=await Read(DesktopMessage.StreamRequest);
                if (previewStartup) await ExercisePreview(requestId);
                // Stand in only for the handoff to the external media programs. Exercise
                // the real watchdog, ordered WebRTC channel and end-of-session path.
                var active=typeof(RemoteDesktop).GetField("session",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(remote)!;
                var field=active.GetType().GetField("Phase")!;
                field.SetValue(active,Enum.Parse(field.FieldType,phase));
                return requestId;
            }

            async Task<Guid> Read(DesktopMessage expected,Guid? sessionId=null)
            {
                while (await inbox.MoveNextAsync())
                {
                    if (!DesktopProtocol.TryRead(inbox.Current,out var message,out var found) ||
                        sessionId.HasValue && sessionId.Value!=found) continue;
                    if (message==expected) return found;
                    Check(message!=DesktopMessage.End,"The stream ended while waiting for "+expected);
                }
                throw new IOException("The stream channel closed while waiting for "+expected);
            }

            Guid viewing=await StartStream("Viewing");
            clock.Advance(8);
            await Read(DesktopMessage.Pulse,viewing);
            var metrics=new StreamPerformance(9_000,60,2560,1600).Encode();
            DesktopProtocol.Send(wire,DesktopMessage.StreamMetrics,viewing,metrics);
            await Read(DesktopMessage.Probe,viewing); // Received metrics started the monitor.
            clock.Advance(14);
            await Read(DesktopMessage.Pulse,viewing);
            DesktopProtocol.Send(wire,DesktopMessage.Probe,viewing,new byte[8]);
            await Read(DesktopMessage.ProbeReply,viewing);
            clock.Advance(12);
            DesktopProtocol.Send(wire,DesktopMessage.StreamMetrics,Guid.NewGuid(),metrics);
            DesktopProtocol.Send(wire,DesktopMessage.StreamMetrics,viewing,[1]);
            DesktopProtocol.Send(wire,DesktopMessage.Probe,viewing,[1]);
            DesktopProtocol.Send(wire,DesktopMessage.ProbeReply,viewing,new byte[8]);
            await Read(DesktopMessage.Pulse,viewing);
            clock.Advance(9);
            await Read(DesktopMessage.End,viewing);
            Check(!remote.SessionActive && remote.LastReport?.Outcome.Contains("超过 20 秒")==true && localFiles.Peer is not null,
                "Local sends, invalid probes and stale session metrics must not keep silent streaming alive.");

            Guid hosting=await StartStream("Hosting");
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,hosting,[1]);
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,hosting,[..Guid.NewGuid().ToByteArray(),..new StreamSourceSize(1920,1080).Encode()]);
            DesktopProtocol.Send(wire,DesktopMessage.Probe,hosting,new byte[8]);
            await Read(DesktopMessage.ProbeReply,hosting);
            var hostSession=typeof(RemoteDesktop).GetField("session",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(remote)!;
            Check(hostSession.GetType().GetField("AdminInputAvailable")!.GetValue(hostSession) is true &&
                hostSession.GetType().GetField("InputHelper")!.GetValue(hostSession) is null,
                "A viewer capability or spoofed grant must never start an elevated helper.");
            var hostMenu=new ContextMenu();
            var more=new Button();
            typeof(RemoteDesktop).GetMethod("AddAdminStopAction",BindingFlags.NonPublic|BindingFlags.Instance)!
                .Invoke(remote,[hostSession,hostMenu,new TextBlock(),new Button(),more]);
            var refresh=(Action)hostSession.GetType().GetField("RefreshInputMenu")!.GetValue(hostSession)!;
            var helperField=hostSession.GetType().GetField("InputHelper")!;
            Check(!hostMenu.HasItems && more.Visibility==Visibility.Collapsed,"An idle sharing bar still offered elevation.");
            var pending=new StreamInputHelper();
            helperField.SetValue(hostSession,pending);
            refresh();
            var cancelAdmin=hostMenu.Items.OfType<MenuItem>().Single();
            Check(Equals(cancelAdmin.Header,"取消管理员授权") && more.Visibility==Visibility.Visible,
                "The sharing bar must retain a local cancel action.");
            cancelAdmin.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(pending.Stopped,"Cancel did not stop the pending permission.");
            helperField.SetValue(hostSession,null);
            refresh();
            const byte legacyCloseOnPause=1<<6;
            typeof(RemoteDesktop).GetMethod("ReadyToStream",BindingFlags.NonPublic|BindingFlags.Instance)!
                .Invoke(remote,[hostSession]);
            await Read(DesktopMessage.Features,hosting);
            Check((inbox.Current[DesktopProtocol.HeaderSize]&(legacyCloseOnPause|RemoteDesktop.LivePauseFeature))==
                RemoteDesktop.LivePauseFeature,"A 2.0.4 viewer must not be asked to close Moonlight.");
            await Read(DesktopMessage.StreamReady,hosting);
            var pausedField=hostSession.GetType().GetField("MediaPaused")!;
            var hostCommand=new ProcessStartInfo();
            using var hostGate=new StreamVideoGate(hostCommand);
            hostSession.GetType().GetField("HostVideoGate")!.SetValue(hostSession,hostGate);
            string eventName=hostCommand.Environment[StreamVideoGate.Variable]!;
            using var hostSignal=EventWaitHandle.OpenExisting(eventName);
            using var hostReady=EventWaitHandle.OpenExisting(eventName+".ready");
            async Task DisplayState(byte state)
            {
                DesktopProtocol.Send(wire,DesktopMessage.ViewerDisplay,hosting,[state]);
                DesktopProtocol.Send(wire,DesktopMessage.Probe,hosting,new byte[8]);
                await Read(DesktopMessage.ProbeReply,hosting);
            }
            await DisplayState(RemoteDesktop.PauseVideo);
            Check(!hostSignal.WaitOne(0),"Cannot gate video before the host encoder is ready.");
            hostReady.Set();
            await DisplayState(0);
            Check(!hostSignal.WaitOne(0) && pausedField.GetValue(hostSession) is false,"Accepted a legacy shutdown request.");
            await DisplayState(RemoteDesktop.PauseVideo);
            await DisplayState(3);
            Check(hostSignal.WaitOne(0) && pausedField.GetValue(hostSession) is true,
                "Host did not pause its own encoder or accepted an invalid transition.");
            await DisplayState(1);
            Check(!hostSignal.WaitOne(0) && pausedField.GetValue(hostSession) is false,"Host encoder stayed paused.");
            var inputRecovery=(TrustedInputRecovery)hostSession.GetType().GetField("InputRecovery")!.GetValue(hostSession)!;
            remote.ResumeTrustedInput();
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,hosting,[1,2]);
            await DisplayState(1);
            var lost=await DisconnectWorker(hosting,token,(wire,helper=>helperField.SetValue(hostSession,helper)));
            var ended=typeof(RemoteDesktop).GetMethod("InputHelperEnded",BindingFlags.NonPublic|BindingFlags.Instance)!;
            ended.Invoke(remote,[hostSession,lost,AdminInputStatus.Failed]);
            await Read(DesktopMessage.StreamAdminInput,hosting);
            Check(inbox.Current.Length==DesktopProtocol.HeaderSize,"The old grant was not withdrawn.");
            await Read(DesktopMessage.StreamAdminInput,hosting);
            Check(inbox.Current.AsSpan(DesktopProtocol.HeaderSize) is [(byte)AdminInputStatus.Restoring] &&
                inputRecovery.Pending && remote.SessionActive,"A dead trusted pipe did not enter local recovery.");
            clock.Advance(1);
            await Read(DesktopMessage.Pulse,hosting);
            Check(!inputRecovery.Pending && helperField.GetValue(hostSession) is null,
                "Recovery did not require a current protected device grant.");
            ended.Invoke(remote,[hostSession,lost,AdminInputStatus.Failed]);
            var stopRecovery=hostMenu.Items.OfType<MenuItem>().Single();
            Check(Equals(stopRecovery.Header,"停止控制管理员应用"),"The user cannot stop a pending input recovery.");
            stopRecovery.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(!inputRecovery.Pending && !hostMenu.HasItems,"The local stop action left an input retry behind.");
            remote.ResumeTrustedInput();
            ended.Invoke(remote,[hostSession,lost,AdminInputStatus.Failed]);
            Check(inputRecovery.Pending,"No input retry before viewer opt-out.");
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,hosting,[0]);
            await DisplayState(1);
            Check(!inputRecovery.Pending,"The viewer opted out but the host retained an input retry.");
            Console.WriteLine("PASS signed worker disconnect, old grant withdrawal, trust recheck and cancellation on both ends");
            clock.Advance(10);
            await Read(DesktopMessage.Pulse,hosting);
            DesktopProtocol.Send(wire,DesktopMessage.End,hosting);
            while (remote.SessionActive) await Task.Delay(10,token);
            Check(!wire.Closed.IsCancellationRequested,"An explicit stop during the grace period disconnected files.");
            Console.WriteLine("PASS streaming control silence, validated peer traffic, bounded timeout and immediate peer stop");

            // Exercise the real media loop against owned native windows. Only
            // Moonlight launch and SDL window discovery are replaced by the fixture.
            async Task ExercisePreview(Guid id)
            {
                // Use synthetic pixels, not a screenshot of the test machine.
                var area=new System.Drawing.Rectangle(0,0,1920,1080);
                using var surface=new DesktopCapture(area,StreamPreview.Edge);
                surface.Pixels.Fill(72);
                var packet=surface.EncodeStartupFrame(1)!;
                Check(StreamPreview.Read(packet) is { Region.Width:960,Region.Height:540 } &&
                    StreamPreview.Read(packet.AsSpan(0,packet.Length-1)) is null &&
                    StreamPreview.Read(new byte[StreamPreview.MaxJpeg+9]) is null,"Malformed preview accepted.");
                var wrongSize=packet.ToArray();
                wrongSize[4]++;
                Check(StreamPreview.Read(wrongSize) is null,"Invalid preview dimensions accepted.");
                var view=remote.Viewer!;
                DesktopProtocol.Send(wire,DesktopMessage.StreamPreview,id,packet);
                DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,id);
                while (!Elements<TextBlock>(view).Any(t=>t.Text.Contains("对方已收到"))) await Task.Delay(10,token);
                Check(!view.Previewing && !view.CanForwardInput,"Preview opened before approval.");

                var sender=new StreamPreview(area);
                int captures=0;
                var timer=Stopwatch.StartNew();
                DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,id,[1]);
                DesktopProtocol.Send(wire,DesktopMessage.StreamPreview,Guid.NewGuid(),packet);
                DesktopProtocol.Send(wire,DesktopMessage.StreamPreview,id,wrongSize);
                var sending=Task.Run(()=>sender.SendFrames(wire,id,token,sequence=>
                {
                    Interlocked.Increment(ref captures);
                    return surface.EncodeStartupFrame(sequence);
                }),token);
                try
                {
                    await Read(DesktopMessage.Presented,id);
                    long elapsed=timer.ElapsedMilliseconds;
                    Check(view.Previewing && Elements<Image>(view).Any(i=>i.Source is WriteableBitmap { PixelWidth:960 }) &&
                        Elements<TextBlock>(view).Any(t=>t.IsVisible && t.Text.Contains("可操作")),
                        "Authorized preview did not appear while the host was starting.");
                    sender.Presented(2);
                    await Task.Delay(170,token);
                    Check(!sender.HasFreshFrame && captures==1,"A stale acknowledgement released preview credit.");
                    sender.Presented(1);
                    Check(sender.HasFreshFrame,"The painted frame didn't enable temporary desktop input.");
                    await Read(DesktopMessage.Presented,id);
                    Check(captures==2,"Preview did not resume after the acknowledgement.");
                    Check(view.ActualHeight>=Math.Min(450,SystemParameters.WorkArea.Height)-1,
                        "The desktop was constrained to the height of the progress panel.");
                    if (preview is not null) SavePreview(view,Path.ChangeExtension(preview,"startup.png"));
                    var forward=(Action<DesktopInput>)typeof(DesktopViewer).GetField("send",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;
                    forward(new(DesktopInputKind.ReleaseAll));
                    await Read(DesktopMessage.Input,id);
                    Check(DesktopInput.TryRead(inbox.Current.AsSpan(DesktopProtocol.HeaderSize),out var action) &&
                        action.Kind==DesktopInputKind.ReleaseAll,"Temporary input did not use the approved session.");
                    Console.WriteLine($"PASS authorized preview: synthetic 960×540 over WebRTC, approval to first paint acknowledgement {elapsed} ms");
                }
                finally
                {
                    sender.Stop();
                    await sending;
                }
                Check(!sender.HasFreshFrame,"Preview input was still active after stop.");
            }

            Guid recovering=await StartStream("Viewing",previewStartup:true);
            const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
            var active=typeof(RemoteDesktop).GetField("session",flags)!.GetValue(remote)!;
            var sessionType=active.GetType();
            sessionType.GetField("Clipboard")!.SetValue(active,true);
            sessionType.GetField("PeerSupportsClipboardPause")!.SetValue(active,true);
            clipboardTransitions.Clear();
            typeof(RemoteDesktop).GetMethod("SetClipboardSession",flags)!.Invoke(remote,[active,true]);
            var life=(CancellationTokenSource)sessionType.GetField("Life")!.GetValue(active)!;
            var commands=new System.Collections.Generic.List<string[]>();
            ManagedDesktopProcess Launch(ProcessStartInfo command)
            {
                commands.Add(command.ArgumentList.ToArray());
                return StartFixture(commands.Count switch
                {
                    1=>"--managed-stream-loss", 4=>"--managed-stream-mouse-toggle", _=>"--managed-stream-window"
                },redirect:true);
            }
            static nint Find(int pid)
            {
                using var process=Process.GetProcessById(pid);
                return process.MainWindowHandle;
            }
            Task RunMedia()=>(Task)typeof(RemoteDesktop).GetMethod("RunManagedStream",flags)!.Invoke(remote,
                [active,"Moonlight.exe","192.168.4.6:47989",life.Token,
                 (Func<ProcessStartInfo,ManagedDesktopProcess>)Launch,(Func<int,nint>)Find])!;
            var loop=RunMedia();
            async Task<MoonlightViewer> NextViewer(MoonlightViewer? previous)
            {
                while (!loop.IsCompleted)
                {
                    if (sessionType.GetField("StreamViewer")!.GetValue(active) is MoonlightViewer current &&
                        current!=previous) return current;
                    await Task.Delay(20,token);
                }
                await loop;
                throw new IOException("Stream ended instead of recovering.");
            }
            var desktopViewer=await NextViewer(null);
            await Read(DesktopMessage.StreamPreview,recovering);
            Check(inbox.Current.Length==DesktopProtocol.HeaderSize && remote.Viewer is null,
                "Temporary input and picture should stop on the Moonlight handoff.");
            await Read(DesktopMessage.StreamAdminInput,recovering);
            await Read(DesktopMessage.StreamAdminInput,recovering);
            Check(inbox.Current.AsSpan(DesktopProtocol.HeaderSize) is [1,2],"Desktop mouse must advertise signed input support.");
            void Status(AdminInputStatus status)=>DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering,[(byte)status]);
            bool Notice(string text)=>Elements<TextBlock>(desktopViewer).Any(t=>t.IsVisible && t.Text.Contains(text));
            Status(AdminInputStatus.Waiting);
            DesktopProtocol.Send(wire,DesktopMessage.StreamInputBlocked,recovering,[1]);
            await Barrier();
            Check(Notice("等待被控电脑确认") && !Notice("Windows 已限制") && !Notice("管理员控制已开启") &&
                desktopViewer.InputHitTest(new Point(desktopViewer.ActualWidth/2,desktopViewer.ActualHeight/2)) is not Border { Focusable:true },
                "Waiting for physical confirmation must not capture input or be hidden by the elevated window warning.");
            if (preview is not null) SavePreview(desktopViewer,Path.ChangeExtension(preview,"admin-waiting.png"));
            DesktopProtocol.Send(wire,DesktopMessage.DesktopPaused,recovering,[1]);
            await Barrier();
            Check(!Notice("等待被控电脑确认") && Notice(DesktopViewer.SecureDesktopText),"A prompt obscured the secure-desktop notice.");
            DesktopProtocol.Send(wire,DesktopMessage.DesktopPaused,recovering,[0]);
            await Barrier();
            Check(Notice("等待被控电脑确认"),"Confirmation guidance disappeared on return from UAC.");
            Status(AdminInputStatus.TimedOut);
            await Barrier();
            Check(Notice("授权超时") && !Notice("等待被控电脑确认"),"Authorization timeout still looked pending.");
            Status(AdminInputStatus.Waiting);
            var grant=Guid.NewGuid();
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering,[..grant.ToByteArray(),..new StreamSourceSize(1920,1080).Encode()]);
            await Barrier();
            Check(Notice("管理员控制已开启") && !Notice("等待被控电脑确认") && !Notice("授权超时"),
                "The authenticated stream grant did not activate the input surface.");
            var taskOffer=new HungTaskOffer(new(1,2,3,4,5,6,"测试程序",default),grant,0);
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering,taskOffer.Encode());
            await Barrier();
            var endButton=Elements<DesktopHud>(desktopViewer).Single().EndHungTask;
            Check(endButton.IsVisible,"A valid offer did not expose the viewer's end-task action.");
            var confirmTask=desktopViewer.Dispatcher.InvokeAsync(()=>
                Application.Current.Windows.OfType<PopupWindow>().Single(w=>w.Title=="结束未响应的任务？").DialogResult=true,
                DispatcherPriority.ApplicationIdle);
            endButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await confirmTask.Task;
            do { await Read(DesktopMessage.StreamAdminInput,recovering); }
            while (inbox.Current.Length==DesktopProtocol.HeaderSize+25);
            using (var taskIdentity=grants.OpenSigningKey())
                Check(taskOffer.Verified(recovering,inbox.Current.AsSpan(DesktopProtocol.HeaderSize),taskIdentity),
                    "End-task confirmation did not round-trip over the signed desktop identity.");
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering);
            await Read(DesktopMessage.StreamAdminInput,recovering);
            Check(RemoteDesktop.TryAdminInput(inbox.Current.AsSpan(DesktopProtocol.HeaderSize),grant,out var release) &&
                release.Kind==DesktopInputKind.ReleaseAll,"Revoking the grant did not release held input on the right session.");
            Check(Notice("Windows 已限制"),"Revocation must restore any outstanding input warning.");
            DesktopProtocol.Send(wire,DesktopMessage.StreamInputBlocked,recovering,[0]);
            Status(AdminInputStatus.Interrupted);
            await Barrier();
            Check(Notice("管理员键鼠已中断"),"A dead input pipe must not look like an active grant.");
            Status(AdminInputStatus.Saving);
            await Barrier();
            Check(Notice("正在为这台设备") && !Notice("管理员控制已开启") &&
                desktopViewer.InputHitTest(new Point(desktopViewer.ActualWidth/2,desktopViewer.ActualHeight/2)) is not Border { Focusable:true },
                "Pending enrollment captured input before receiving a signed grant.");
            var automatic=Guid.NewGuid();
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering,[..automatic.ToByteArray(),..new StreamSourceSize(1920,1080).Encode(),2]);
            await Read(DesktopMessage.StreamAdminInput,recovering);
            using (var identity=grants.OpenSigningKey())
            using (var verifier=TrustedInputProtocol.OpenVerifier(Convert.ToBase64String(identity.ExportSubjectPublicKeyInfo())))
            {
                var pulse=inbox.Current[DesktopProtocol.HeaderSize..];
                Check(TrustedInputProtocol.Verify(verifier,recovering,automatic,1,pulse,out var idle) && idle is null &&
                      !TrustedInputProtocol.Verify(verifier,recovering,grant,1,pulse,out _) &&
                      !TrustedInputProtocol.Verify(verifier,Guid.NewGuid(),automatic,1,pulse,out _) &&
                      !TrustedInputProtocol.Verify(verifier,recovering,automatic,2,pulse,out _),
                      "An automatic grant must bind the device, stream, challenge and packet order.");
                var watch=ReadIdle();
                Thread.Sleep(1500); // No WPF dispatch during a signed idle interval.
                Check(watch.IsCompletedSuccessfully && await watch,"A stalled viewer starved the worker heartbeat.");
                async Task<bool> ReadIdle()
                {
                    while (await inbox.MoveNextAsync().ConfigureAwait(false))
                    {
                        if (DesktopProtocol.TryRead(inbox.Current,out var kind,out var id) && id==recovering &&
                            kind==DesktopMessage.StreamAdminInput)
                            return TrustedInputProtocol.Verify(verifier,id,automatic,2,inbox.Current[DesktopProtocol.HeaderSize..],
                                out var value) && value is null;
                    }
                    return false;
                }
                DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering);
                Status(AdminInputStatus.Restoring);
                await Barrier();
                Check(Notice("正在恢复管理员键鼠") && !Notice("管理员控制已开启") &&
                    sessionType.GetField("InputSigner")!.GetValue(active) is null,
                    "An interrupted helper retained a signing key or claimed active control.");
                if (preview is not null) SavePreview(desktopViewer,Path.ChangeExtension(preview,"admin-restoring.png"));
                Status(AdminInputStatus.Interrupted);
                await Barrier();
                var menu=Elements<DesktopHud>(desktopViewer).Single();
                var manualRetry=menu.Menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"恢复管理员控制"));
                manualRetry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Read(DesktopMessage.StreamAdminInput,recovering);
                await Read(DesktopMessage.StreamAdminInput,recovering);
                Check(inbox.Current.AsSpan(DesktopProtocol.HeaderSize) is [1,2] &&
                    sessionType.GetField("InputSigner")!.GetValue(active) is null,"Manual retry reused the old grant.");
                var previousGrant=automatic;
                automatic=Guid.NewGuid();
                DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering,
                    [..automatic.ToByteArray(),..new StreamSourceSize(1920,1080).Encode(),2]);
                await Read(DesktopMessage.StreamAdminInput,recovering);
                var renewed=inbox.Current[DesktopProtocol.HeaderSize..];
                Check(TrustedInputProtocol.Verify(verifier,recovering,automatic,1,renewed,out idle) && idle is null &&
                    !TrustedInputProtocol.Verify(verifier,recovering,previousGrant,1,renewed,out _) &&
                    Notice("管理员控制已开启") && !Notice("正在恢复管理员键鼠") && commands.Count==1,
                    "Recovery must use a fresh grant and restart only the signed input sequence.");
                var choice=Elements<DesktopHud>(desktopViewer).Single().Menu.Items.OfType<MenuItem>()
                    .Single(item=>Equals(item.Header,"改用普通键鼠"));
                choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                for (long sequence=2;;sequence++)
                {
                    await Read(DesktopMessage.StreamAdminInput,recovering);
                    Check(TrustedInputProtocol.Verify(verifier,recovering,automatic,sequence,
                        inbox.Current[DesktopProtocol.HeaderSize..],out var input),"Signed input order changed.");
                    if (input?.Kind==DesktopInputKind.ReleaseAll) break;
                }
                await Read(DesktopMessage.StreamAdminInput,recovering);
                Check(inbox.Current.AsSpan(DesktopProtocol.HeaderSize) is [0] && Equals(choice.Header,"恢复管理员控制"),
                    "Choosing normal mouse must withdraw the elevated input capability.");
                DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering);
                await Barrier();
                Check(sessionType.GetField("InputSigner")!.GetValue(active)==null,"Revocation retained a signing key.");
                choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Read(DesktopMessage.StreamAdminInput,recovering);
                await Read(DesktopMessage.StreamAdminInput,recovering);
                Check(inbox.Current.AsSpan(DesktopProtocol.HeaderSize) is [1,2],"The controller could not return to trusted mouse mode.");
            }
            // Replay a busy but still connected desktop past both the loss and dwell
            // thresholds. ABR can react, but a quality change must not close the window.
            while (!Elements<TextBlock>(desktopViewer).Any(text=>text.Text.StartsWith("串流不稳")))
                await Task.Delay(20,token);
            foreach (int fps in new[] { 10, 179, 60, 178 })
            {
                clock.Advance(9);
                DesktopProtocol.Send(wire,DesktopMessage.StreamMetrics,recovering,new StreamPerformance(24_500,fps,2560,1600).Encode());
                DesktopProtocol.Send(wire,DesktopMessage.Probe,recovering,new byte[8]);
                await Read(DesktopMessage.ProbeReply,recovering);
            }
            await Task.Delay(1200,token);
            Check(commands.Count==1 && !desktopViewer.StreamClosed && remote.SessionActive,
                "Sustained loss during rapid motion must not replace the live video or end the desktop session.");
            Console.WriteLine("PASS sustained loss across rapid motion kept the same media process and window");
            var mouse=Elements<DesktopHud>(desktopViewer).Single().Menu.Items.OfType<MenuItem>()
                .Single(item=>Equals(item.Header,"游戏鼠标（相对移动）"));
            Check(!mouse.IsChecked && commands.Single().Contains("--absolute-mouse") && commands.Single().Contains("--show-local-cursor"),
                "New sessions must start with desktop motion and a locally rendered pointer.");
            DesktopProtocol.Send(wire,DesktopMessage.StreamPointerLock,Guid.NewGuid(),[1]);
            DesktopProtocol.Send(wire,DesktopMessage.StreamPointerLock,recovering,[2]);
            await Barrier();
            Check(sessionType.GetField("StreamPointerLocked")!.GetValue(active)==null,"Invalid pointer state was accepted.");
            var media=(ManagedDesktopProcess)sessionType.GetField("StreamProcess")!.GetValue(active)!;
            var hwnd=Find(media.Process.Id);
            var point=System.Windows.Forms.Cursor.Position;
            SetWindowPos(hwnd,0,point.X-330,point.Y-200,0,0,0x11);
            desktopViewer.ActivateStream();
            await Task.Delay(150,token);
            bool interactive=RemoteAppWindows.Foreground==hwnd && RemoteAppWindows.WindowAt(point)==hwnd;
            DesktopProtocol.Send(wire,DesktopMessage.StreamPointerLock,recovering,[1]);
            await Barrier();
            Check(sessionType.GetField("StreamPointerLocked")!.GetValue(active) is true,"Host pointer lock was not received.");
            if (interactive)
            {
                await WaitMode(true);
                Check(desktopViewer.AutoMouse && commands.Count==1 && Elements<TextBlock>(desktopViewer).Any(label=>
                    label.IsVisible && label.Text.Contains("F8 释放鼠标")),"Live automatic switch or local release hint missing.");
                if (preview is not null) SavePreview(desktopViewer,Path.ChangeExtension(preview,"game.png"));
                // Feed the local low-level hook directly, never the system keyboard queue.
                var capture=(DesktopKeyboardCapture)typeof(MoonlightViewer).GetField("keys",flags)!.GetValue(desktopViewer)!;
                var onKey=typeof(DesktopKeyboardCapture).GetMethod("OnKey",flags)!;
                var keyData=Marshal.AllocHGlobal(24);
                try
                {
                    foreach (int up in new[]{0,1})
                    {
                        Marshal.Copy(new[]{0x77,0x42,up*0x80,0,0,0},0,keyData,6);
                        Check((nint)onKey.Invoke(capture,[0,(nint)(0x100+up),keyData])! ==1,"F8 escaped to the game.");
                    }
                }
                finally { Marshal.FreeHGlobal(keyData); }
                await Task.Delay(160,token);
                Check(remote.SessionActive && (desktopViewer.IsActive || IsIconic(hwnd)),
                    "Local release must focus the HUD or minimize without ending the session.");
                Console.WriteLine($"PASS local game mouse release: HUD active={desktopViewer.IsActive}, minimized={IsIconic(hwnd)}");
                if (desktopViewer.IsActive)
                {
                    var hud=Elements<DesktopHud>(desktopViewer).Single();
                    hud.More.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(hud.Menu.IsOpen,"The HUD must be accessible after F8.");
                    hud.Menu.IsOpen=false;
                }
                desktopViewer.ActivateStream();
            }
            DesktopProtocol.Send(wire,DesktopMessage.StreamPointerLock,recovering,[0]);
            await Barrier();
            await WaitMode(false);
            Check(desktopViewer.AutoMouse && commands.Count==1,"Returning to the desktop replaced the live stream.");
            Console.WriteLine($"PASS game pointer state across WebRTC, exercised window toggle={interactive}");
            async Task WaitMode(bool relative)
            {
                for (int i=0;i<90 && desktopViewer.GameMouse!=relative;i++) await Task.Delay(35,token);
                Check(desktopViewer.GameMouse==relative,$"Missing native toggle acknowledgement for relative={relative}; "+
                    $"foreground={RemoteAppWindows.Foreground==hwnd}, minimized={IsIconic(hwnd)}, "+
                    $"auto={desktopViewer.AutoMouse}, HUD active={desktopViewer.IsActive}, "+
                    $"host lock={sessionType.GetField("StreamPointerLocked")!.GetValue(active)}");
            }
            mouse.IsChecked=true;
            mouse.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var first=await NextViewer(desktopViewer);
            Check(first.GameMouse && !first.AutoMouse && commands.Count==2 &&
                commands[0].Where(arg=>arg!="--show-local-cursor").Select(arg=>arg=="--absolute-mouse" ? "--no-absolute-mouse" : arg)
                    .SequenceEqual(commands[1]) &&
                Elements<TextBlock>(first).Any(label=>label.IsVisible && label.Text.Contains("Ctrl+Alt+Shift+Z")),
                "The HUD must switch only mouse mode and explain how to release capture.");
            DesktopProtocol.Send(wire,DesktopMessage.StreamMetrics,recovering,metrics);
            Elements<DesktopHud>(first).Single().Menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"暂停剪贴板同步"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(!localFiles.Clipboard!.Enabled,"Pause must take effect before the video drops.");
            async Task Barrier()
            {
                DesktopProtocol.Send(wire,DesktopMessage.Probe,recovering,new byte[8]);
                await Read(DesktopMessage.ProbeReply,recovering);
                clock.Advance(1);
            }
            DesktopProtocol.Send(wire,DesktopMessage.StreamInactive,Guid.NewGuid());
            DesktopProtocol.Send(wire,DesktopMessage.StreamInactive,recovering,[1]);
            await Barrier();
            DesktopProtocol.Send(wire,DesktopMessage.StreamInactive,recovering);
            await Barrier();
            var recovery=(StreamRecovery)sessionType.GetField("Recovery")!.GetValue(active)!;
            Check(!recovery.Disconnected,"Stale or malformed reports must not trigger recovery.");
            DesktopProtocol.Send(wire,DesktopMessage.StreamInactive,recovering);
            await Barrier();
            var second=await NextViewer(first);
            Check(commands.Count==3 && second.GameMouse && !second.AutoMouse && commands[1].SequenceEqual(commands[2]) &&
                clipboardTransitions.SequenceEqual(new[]{true}) && !localFiles.Clipboard.Enabled &&
                Elements<DesktopHud>(second).Single().Menu.Items.OfType<MenuItem>().Any(item=>Equals(item.Header,"恢复剪贴板同步")),
                "Recovery must keep the authorized session, paused clipboard and original video settings.");
            Elements<DesktopHud>(second).Single().Menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"恢复剪贴板同步"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(localFiles.Clipboard.Enabled,"Resume after a drop must use the original clipboard binding.");
            var child=(ManagedDesktopProcess)sessionType.GetField("StreamProcess")!.GetValue(active)!;
            child.Process.Kill(); // Only the probe's own media fixture.
            var third=await NextViewer(second);
            Check(commands.Count==4 && commands[1].SequenceEqual(commands[3]) && localFiles.Clipboard.Enabled &&
                clipboardTransitions.SequenceEqual(new[]{true}),"Abnormal process exit must preserve active clipboard and quality.");
            while (third.GameMouse) await Task.Delay(20,token);
            await Task.Delay(1100,token);
            Check(commands.Count==4 && !third.StreamClosed,"Native mouse toggle must update the HUD without a restart.");
            // Send the same system command as the native caption X, not a HUD stop.
            var closing=(ManagedDesktopProcess)sessionType.GetField("StreamProcess")!.GetValue(active)!;
            Check(PostMessage(Find(closing.Process.Id),0x0112,0xf060,0),"Close the native viewer");
            recovery.Active();
            recovery.Inactive();
            clock.Advance(1);
            recovery.Inactive();
            Check(recovery.Disconnected,"Expected host inactivity while Moonlight cleans up.");
            await loop.WaitAsync(TimeSpan.FromSeconds(5),token);
            await Read(DesktopMessage.End,recovering);
            Check(commands.Count==4 && !remote.SessionActive && clipboardTransitions.SequenceEqual(new[]{true,false}),
                "An intentional native close must stop once, without reconnecting.");
            Console.WriteLine("PASS relative mouse, native toggle, video loss and crash, same-session reconnect, paused/active clipboard and caption close during video loss");

            recovering=await StartStream("Requesting",adminMode:false);
            active=typeof(RemoteDesktop).GetField("session",flags)!.GetValue(remote)!;
            life=(CancellationTokenSource)sessionType.GetField("Life")!.GetValue(active)!;
            DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,recovering,[1]);
            DesktopProtocol.Send(wire,DesktopMessage.Features,recovering,[legacyCloseOnPause]);
            while (sessionType.GetField("FeaturesReceived")!.GetValue(active) is not true) await Task.Delay(10,token);
            var phase=sessionType.GetField("Phase")!;
            phase.SetValue(active,Enum.Parse(phase.FieldType,"Viewing"));
            loop=RunMedia();
            var beforePause=await NextViewer(null);
            await Read(DesktopMessage.StreamAdminInput,recovering);
            Check(inbox.Current.AsSpan(DesktopProtocol.HeaderSize) is [0],"Opt-out advertised administrator input.");
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering,
                [..Guid.NewGuid().ToByteArray(),..new StreamSourceSize(1920,1080).Encode(),2]);
            await Barrier();
            Check(sessionType.GetField("InputSigner")!.GetValue(active) is null,
                "An unsolicited grant overrode the pre-connection choice.");
            Elements<DesktopHud>(beforePause).Single().Menu.Items.OfType<MenuItem>()
                .Single(item=>Equals(item.Header,"恢复管理员控制")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Read(DesktopMessage.StreamAdminInput,recovering);
            await Read(DesktopMessage.StreamAdminInput,recovering);
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering,
                [..Guid.NewGuid().ToByteArray(),..new StreamSourceSize(1920,1080).Encode(),2]);
            await Read(DesktopMessage.StreamAdminInput,recovering);
            var signer=sessionType.GetField("InputSigner")!.GetValue(active);
            Check(signer is not null,"No test grant before minimize.");
            var pausedProcess=(ManagedDesktopProcess)sessionType.GetField("StreamProcess")!.GetValue(active)!;
            using var observed=Process.GetProcessById(pausedProcess.Process.Id);
            var legacyWindow=Find(observed.Id);
            Check(PostMessage(legacyWindow,0x0112,0xf020,0),"Minimize native viewer");
            while (!beforePause.Minimized) await Task.Delay(10,token);
            // Cross the old 1 s timer and reject even a request to shut down, not just a restart.
            for (int beats=0;beats<2;)
            {
                Check(await inbox.MoveNextAsync(),"Control channel closed with a legacy host.");
                if (!DesktopProtocol.TryRead(inbox.Current,out var message,out var found) || found!=recovering) continue;
                Check(message is not (DesktopMessage.ViewerDisplay or DesktopMessage.End),"Sent a legacy cold-pause request.");
                if (message==DesktopMessage.Pulse) beats++;
            }
            var unrelated=new RemoteDesktop.Peer(tracked.Wire,tracked.Name,null,null,null,null,null);
            Check(!remote.RestoreMinimizedDesktop(unrelated) && beforePause.Minimized,
                "A different peer restored this desktop.");
            var resume=Stopwatch.StartNew();
            Check(remote.RestoreMinimizedDesktop(tracked) && !beforePause.Minimized && remote.Viewer is null &&
                !observed.HasExited && Find(observed.Id)==legacyWindow && commands.Count==5 &&
                !remote.RestoreMinimizedDesktop(tracked) &&
                sessionType.GetField("InputSigner")!.GetValue(active)==signer &&
                Elements<DesktopHud>(beforePause).Single().More.ToolTip is string adminHint && adminHint.Contains("管理员控制已开启"),
                "Restore with a 2.0.4 host must reuse the viewer, process and grant.");
            Console.WriteLine($"PASS 2.0.4 host: same window restored in {resume.ElapsedMilliseconds} ms without video restart");
            Check(PostMessage(legacyWindow,0x0112,0xf020,0),"Minimize restored viewer");
            while (!beforePause.Minimized) await Task.Delay(10,token);
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering);
            await Barrier();
            Check(sessionType.GetField("InputSigner")!.GetValue(active) is null &&
                sessionType.GetField("SignInput")!.GetValue(active) is null,"Revocation during pause retained the grant.");
            DesktopProtocol.Send(wire,DesktopMessage.End,recovering);
            try { await loop; } catch (OperationCanceledException) when (!remote.SessionActive) { }
            Check(!remote.SessionActive && remote.Viewer is null && commands.Count==5,
                "Peer stop during pause left a live session or restarted media.");

            recovering=await StartStream("Requesting");
            active=typeof(RemoteDesktop).GetField("session",flags)!.GetValue(remote)!;
            life=(CancellationTokenSource)sessionType.GetField("Life")!.GetValue(active)!;
            DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,recovering,[1]);
            DesktopProtocol.Send(wire,DesktopMessage.Features,recovering,
                [RemoteDesktop.LivePauseFeature | 1 | 1<<5]);
            while (sessionType.GetField("FeaturesReceived")!.GetValue(active) is not true) await Task.Delay(10,token);
            phase.SetValue(active,Enum.Parse(phase.FieldType,"Viewing"));
            clipboardTransitions.Clear();
            peerFiles.Clipboard!.SetDesktopSession(recovering);
            typeof(RemoteDesktop).GetMethod("SetClipboardSession",flags)!.Invoke(remote,[active,true]);
            while (!localFiles.Clipboard.Active || !peerFiles.Clipboard.Active) await Task.Delay(10,token);
            var initialConsent=localFiles.Clipboard.CaptureConsent();
            loop=RunMedia();
            var live=await NextViewer(null);
            media=(ManagedDesktopProcess)sessionType.GetField("StreamProcess")!.GetValue(active)!;
            var nativeWindow=Find(media.Process.Id);
            await Read(DesktopMessage.StreamAdminInput,recovering);
            await Read(DesktopMessage.StreamAdminInput,recovering);
            DesktopProtocol.Send(wire,DesktopMessage.StreamAdminInput,recovering,
                [..Guid.NewGuid().ToByteArray(),..new StreamSourceSize(1920,1080).Encode(),2]);
            await Read(DesktopMessage.StreamAdminInput,recovering);
            var liveSigner=sessionType.GetField("InputSigner")!.GetValue(active);
            for (int cycle=0;cycle<2;cycle++)
            {
                Check(PostMessage(nativeWindow,0x0112,0xf020,0),"Minimize live viewer");
                await Read(DesktopMessage.ViewerDisplay,recovering);
                Check(inbox.Current.AsSpan(DesktopProtocol.HeaderSize) is [RemoteDesktop.PauseVideo] &&
                    media.VideoGate.Paused && live.Minimized && remote.Viewer is null,"Viewer closed instead of gating video.");
                if (cycle==0)
                {
                    await Read(DesktopMessage.Pulse,recovering);
                    Check(initialConsent==localFiles.Clipboard.CaptureConsent() && clipboardTransitions.SequenceEqual(new[]{true}),
                        "Minimizing changed the active clipboard grant.");
                    await CheckBackgroundClipboard(main,localFiles.Clipboard,peerFiles.Clipboard,recovering,token);
                }
                if (cycle==0) Check(remote.RestoreMinimizedDesktop(tracked),"The workbench did not restore the paused viewer.");
                else remote.Request(tracked,streaming:true);
                await Read(DesktopMessage.ViewerDisplay,recovering);
                Check(inbox.Current.AsSpan(DesktopProtocol.HeaderSize) is [1] && !media.VideoGate.Paused &&
                    !live.Minimized && !media.Process.HasExited && Find(media.Process.Id)==nativeWindow &&
                    commands.Count==6 && sessionType.GetField("StreamViewer")!.GetValue(active)==live &&
                    liveSigner is not null && sessionType.GetField("InputSigner")!.GetValue(active)==liveSigner &&
                    ((StreamRecovery)sessionType.GetField("Recovery")!.GetValue(active)!).Attempts==0,
                    "Unexpected media, HWND, signed grant or retry change across live video pause.");
            }
            Check(PostMessage(nativeWindow,0x0112,0xf020,0),"Minimize before stop");
            await Read(DesktopMessage.ViewerDisplay,recovering);
            DesktopProtocol.Send(wire,DesktopMessage.End,recovering);
            try { await loop; } catch (OperationCanceledException) when (!remote.SessionActive) { }
            Check(!remote.SessionActive && commands.Count==6 && !localFiles.Clipboard.Active &&
                clipboardTransitions.SequenceEqual(new[]{true,false}),"Remote stop did not end the paused session.");
            Console.WriteLine("PASS live pause: same process, HWND, signed grant, clipboard and zero retries");

            // Failed first launch, not a mid-stream loss. A missing profile should
            // produce actionable guidance on the viewer, not an administrator action.
            var failedLaunch=await StartStream("Requesting");
            var waiting=typeof(RemoteDesktop).GetField("session",flags)!.GetValue(remote)!;
            DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,failedLaunch,[1]);
            DesktopProtocol.Send(wire,DesktopMessage.StreamFirewall,failedLaunch,[(byte)StreamProfiles.Private]);
            DesktopProtocol.Send(wire,DesktopMessage.StreamFirewall,failedLaunch,[255]);
            DesktopProtocol.Send(wire,DesktopMessage.StreamFirewall,Guid.NewGuid(),[(byte)StreamProfiles.Public]);
            DesktopProtocol.Send(wire,DesktopMessage.Features,failedLaunch,[0]);
            while (!(bool)sessionType.GetField("FeaturesReceived")!.GetValue(waiting)!) await Task.Delay(15,token);
            var hint=(string)typeof(RemoteDesktop).GetMethod("StreamStartError",BindingFlags.Static|BindingFlags.NonPublic)!
                .Invoke(null,[waiting,"fallback"])!;
            Check(hint.Contains("专用网络") && hint.Contains("串流防火墙"),"Use only a valid, authorized, session-specific profile.");
            await Read(DesktopMessage.StreamFirewall,failedLaunch);
            DesktopProtocol.Send(wire,DesktopMessage.End,failedLaunch);
            while (remote.SessionActive) await Task.Delay(10,token);
            Console.WriteLine("PASS scoped firewall feedback and failed launch notification over the desktop channel");
        }
        finally
        {
            main.Close();
            if (Path.GetDirectoryName(root.FullName)==Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
                root.Delete(true);
        }
    }

    private static async Task CheckBackgroundClipboard(Window owner,BrowserClipboard local,BrowserClipboard peer,
        Guid id,CancellationToken token)
    {
        // Simulate missed Windows notifications without reading or changing the user's clipboard.
        uint sequence=1;
        int reads=0;
        var outgoing=new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var incoming=new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Received+=(_,_,data)=>outgoing.TrySetResult(data);
        local.Received+=(_,_,data)=>incoming.TrySetResult(data);
        using var monitor=new ClipboardBridge(HwndSource.FromHwnd(new WindowInteropHelper(owner).EnsureHandle()),
            _=>{},()=>local,(_,_,_)=>{},(_,_,_)=>Task.CompletedTask,(_,_,_)=>Task.CompletedTask,
            ()=>sequence,()=>
            {
                if (++reads==1) return null; // Clipboard owner is still rendering.
                var copy=new DataObject();
                copy.SetText("background copy");
                return copy;
            });
        sequence++;
        Check((await outgoing.Task.WaitAsync(TimeSpan.FromSeconds(3),token)).AsSpan().SequenceEqual("background copy"u8),
            "A missed notification lost the local copy while minimized.");
        Check(peer.Publish("text","peer copy"u8.ToArray()) &&
            (await incoming.Task.WaitAsync(TimeSpan.FromSeconds(3),token)).AsSpan().SequenceEqual("peer copy"u8),
            "The minimized viewer did not receive the remote copy.");
        local.PauseDesktopSession(id,true);
        monitor.RefreshBinding();
        sequence++;
        await Task.Delay(650,token);
        local.PauseDesktopSession(id,false);
        monitor.RefreshBinding();
        await Task.Delay(650,token);
        Check(reads==2,"A paused or already processed clipboard item was read again.");
        Console.WriteLine("PASS minimized clipboard in both directions, missed notification and consent boundaries");
    }

    private static void CheckRecovery()
    {
        static bool Inactive(string json)
        {
            using var doc=JsonDocument.Parse(json);
            return StreamPerformance.NoVideoSession(doc.RootElement);
        }
        Check(Inactive("""{"sessions":[]}""") && Inactive("""{"sessions":[{"active":false},{"active":true,"control_only":true}]}""") &&
            !Inactive("{}") && !Inactive("""{"sessions":[{}]}""") &&
            !Inactive("""{"sessions":[{"active":true,"control_only":false,"measured_bitrate_kbps":0}]}"""),
            "Missing counters or malformed data must not be interpreted as a disconnected client.");
        var clock=new Program.DesktopTestClock();
        const string quit="00:00:04 - SDL Info (0): Quit event received";
        const string interrupted="00:00:03 - SDL Warn (0): Connection interrupted (error -1); attempting to reconnect";
        var failure=new MoonlightExit(clock);
        failure.Observe("00:00:03 - SDL Error (0): Connection terminated: -1",false);
        failure.Observe(quit,false);
        Check(!failure.LocalQuit,"Transport termination also emits SDL_QUIT.");
        var timeout=new MoonlightExit(clock);
        timeout.Observe(interrupted,false);
        clock.Advance(60);
        timeout.Observe(quit,false);
        Check(!timeout.LocalQuit,"Exhausting native reconnects must not suppress recovery.");
        var cancelled=new MoonlightExit(clock);
        cancelled.Observe(interrupted,false);
        cancelled.Observe(quit,false);
        Check(cancelled.LocalQuit,"Closing during native reconnect must end the session.");
        var recovery=new StreamRecovery(clock);
        recovery.Active();
        clock.Advance(90);
        Check(!recovery.Disconnected,"Missing stats alone must not kill healthy high refresh.");
        recovery.Inactive();
        clock.Advance(4);
        recovery.Inactive();
        Check(!recovery.Disconnected,"Require consecutive inactive samples.");
        clock.Advance(1);
        recovery.Inactive();
        Check(recovery.Disconnected,"A confirmed video drop must be recoverable.");
        recovery.Active();
        Check(!recovery.Disconnected,"A recovered stream must cancel pending loss.");
        for (int i=1;i<=3;i++)
        {
            recovery.NextRetry();
            recovery.Started();
            recovery.Inactive();
            clock.Advance(1);
            recovery.Inactive();
            Check(!recovery.Disconnected && recovery.Attempts==i,"Ignore stale reports during restart without renewing retries.");
        }
        bool exhausted=false;
        try { recovery.NextRetry(); } catch (IOException) { exhausted=true; }
        Check(exhausted,"Recovery must be bounded.");
        for (int i=0;i<=30;i++) { recovery.Active(); clock.Advance(1); }
        Check(recovery.Attempts==0,"Stable video must replenish the next incident's budget.");
    }

    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint w);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint CreateWindowEx(
        uint exStyle,string className,string title,uint style,int x,int y,int width,int height,nint owner,nint menu,nint instance,nint param);
    internal static void CloseFixture(nint hwnd)=>PostMessage(hwnd,0x10,0,0);
    // Opt-in interactive check: only the isolated child may ever be closed.
    internal static async Task CheckHungTaskAsync(CancellationToken token)
    {
        var screen=System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        using (var dialog=new System.Windows.Forms.Form { Text="CampusLink · 未响应按钮测试",TopMost=true,
            StartPosition=System.Windows.Forms.FormStartPosition.Manual,Bounds=new(40,80,420,160) })
        {
            dialog.Show();
            Check(CreateWindowEx(0,"Button","结束任务(&E)",0x50000000,80,40,110,34,dialog.Handle,0,0,0)!=0,
                "Could not create a native test button.");
            await Task.Delay(200,token);
            var area=RemoteAppWindows.EndButton(dialog.Handle,screen);
            Check(area.Width==110 && area.Height==34 && RemoteAppWindows.CurrentHungTask(screen) is null,
                $"Unexpected native end button {area} or accepted a dialog without a Windows ghost.");
            Console.WriteLine("PASS Win32 end-task button hit area, normal window rejected");
        }
        using var fixture=StartFixture("--hung-task-child");
        var child=fixture.Process;
        while (child.MainWindowHandle==0 && !child.HasExited) { await Task.Delay(50,token); child.Refresh(); }
        var hwnd=child.MainWindowHandle;
        while (!child.HasExited)
        {
            await Task.Delay(200,token);
            if (!IsHungAppWindow(hwnd) || RemoteAppWindows.CurrentHungTask(screen) is not { } task || task.Pid!=child.Id) continue;
            Check(task.Ghost!=task.Window && !(task with { Started=task.Started-1 }).TryEnd(screen) &&
                !task.TryEnd(System.Drawing.Rectangle.Empty),"A stale target or wrong monitor was accepted.");
            Check(!child.HasExited && task.TryEnd(screen),"Could not close the unresponsive test app.");
            await child.WaitForExitAsync(token);
            Check(child.ExitCode==1 && !task.TryEnd(screen),"The old target could be used twice.");
            Console.WriteLine("PASS Windows ghost resolved to the isolated app, stale target rejected, task ended");
            return;
        }
        throw new IOException("The test app never became a foreground Windows ghost on the primary monitor.");
    }

    private static ManagedDesktopProcess StartFixture(string argument,bool redirect=false)
    {
        var command=new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=redirect};
        if (Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            command.ArgumentList.Add(typeof(StreamingDesktopProbe).Assembly.Location);
        command.ArgumentList.Add(argument);
        return ManagedDesktopProcess.Start(command);
    }

    // Exercise the actual signed pipe on a random, unprivileged test channel.
    // No scheduled task, elevated process, or input injection is involved.
    private static async Task<StreamInputHelper> DisconnectWorker(Guid session,CancellationToken token,
        (DesktopTransport Wire,Action<StreamInputHelper?> Attach)? desktop=null)
    {
        var channel=Guid.NewGuid();
        using var server=StreamInputHelper.CreatePipe(channel);
        using var worker=StreamInputHelper.Client(channel);
        await Task.WhenAll(server.WaitForConnectionAsync(token),worker.ConnectAsync(token));
        using var signer=System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var key=Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
        var helper=new StreamInputHelper();
        var grant=Guid.NewGuid();
        DesktopInput[] burst=desktop is null ? [
            ..Enumerable.Range(1,190).Select(i=>new DesktopInput(DesktopInputKind.Move,(ushort)i,(ushort)i)),
            new(DesktopInputKind.MouseDown,2048,4096,1),new(DesktopInputKind.MouseUp,2048,4096,1)] : [];
        var run=helper.ConnectTrustedAsync(key,session,()=>
        {
            helper.PostSigned(TrustedInputProtocol.Sign(signer,session,Guid.NewGuid(),1,new(DesktopInputKind.KeyDown,Detail:65)));
            helper.PostSigned(TrustedInputProtocol.Sign(signer,session,grant,1,null));
            // All packets arrive before the pipe pump can start.
            for (int i=0;i<burst.Length;i++) helper.PostSigned(TrustedInputProtocol.Sign(signer,session,grant,i+2,burst[i]));
        },token,_=>Task.FromResult(server));
        var request=new byte[1+TrustedInputProtocol.KeySize+16];
        await worker.ReadExactlyAsync(request,token);
        Check(request[0]==0 && new Guid(request.AsSpan(1+TrustedInputProtocol.KeySize))==session,"Incorrect worker request.");
        await worker.WriteAsync(grant.ToByteArray(),token);
        var received=new byte[TrustedInputProtocol.PacketSize];
        await worker.ReadExactlyAsync(received,token);
        using var verifier=TrustedInputProtocol.OpenVerifier(key);
        Check(TrustedInputProtocol.Verify(verifier,session,grant,1,received,out var input) && input is null,
            "Stale input reached the replacement worker.");
        for (int i=0;i<burst.Length;i++)
        {
            await worker.ReadExactlyAsync(received,token);
            Check(helper.Active && TrustedInputProtocol.Verify(verifier,session,grant,i+2,received,out var frame) &&
                frame==burst[i],"A burst interrupted the signed pipe or dropped a click.");
        }
        if (burst.Length!=0) Console.WriteLine($"PASS {burst.Length} signed packets queued before pipe startup, ordered through mouse-up");
        if (desktop is { } host)
        {
            // End the real WebRTC -> helper pipe path here, before any OS input.
            var events=Enumerable.Range(0,12).SelectMany(i=>new DesktopInput[]
            {
                new(DesktopInputKind.KeyDown,Detail:65+i),new(DesktopInputKind.KeyUp,Detail:65+i)
            }).Append(new(DesktopInputKind.ReleaseAll)).ToArray();
            var packets=events.Select((e,i)=>TrustedInputProtocol.Sign(signer,session,grant,i+2,e)).ToArray();
            host.Attach(helper);
            try
            {
                var buffer=new byte[packets.Length*TrustedInputProtocol.PacketSize];
                var timer=Stopwatch.StartNew();
                var read=ReadBurst();
                DesktopProtocol.Send(host.Wire,DesktopMessage.StreamAdminInput,Guid.NewGuid(),packets[0]);
                DesktopProtocol.Send(host.Wire,DesktopMessage.StreamAdminInput,session,
                    TrustedInputProtocol.Sign(signer,session,Guid.NewGuid(),2,events[0]));
                foreach (var packet in packets) DesktopProtocol.Send(host.Wire,DesktopMessage.StreamAdminInput,session,packet);
                Thread.Sleep(500); // Simulate a busy host dispatcher, not a slow network.
                bool queuedBehindUi=!read.IsCompleted;
                var elapsed=await read.WaitAsync(TimeSpan.FromSeconds(3),token);
                Console.WriteLine($"Signed typing: {events.Length} events through WebRTC and pipe in {elapsed.TotalMilliseconds:F1} ms during a 500 ms UI stall.");
                for (int i=0;i<events.Length;i++)
                {
                    var frame=buffer.AsSpan(i*received.Length,received.Length).ToArray();
                    Check(TrustedInputProtocol.Verify(verifier,session,grant,i+2,frame,out var actual) && actual==events[i],
                        "A key press, release or signed sequence changed during rapid typing.");
                }
                Check(!queuedBehindUi,"The host dispatcher held up remote typing.");

                // Send without waiting between messages. The fast path must
                // not overtake pause/resume or replay a key sent while paused.
                int next=events.Length+2;
                DesktopProtocol.Send(host.Wire,DesktopMessage.ViewerDisplay,session,[RemoteDesktop.PauseVideo]);
                SendInput(next,events[0]);
                SendInput(next,events[^1]);
                SendInput(next+1,null);
                DesktopProtocol.Send(host.Wire,DesktopMessage.ViewerDisplay,session,[1]);
                SendInput(next+2,events[0]);
                SendInput(next+3,events[1]);
                foreach (var expected in new DesktopInput?[] {events[^1],null,events[0],events[1]})
                {
                    await worker.ReadExactlyAsync(received,token);
                    Check(TrustedInputProtocol.Verify(verifier,session,grant,next++,received,out var actual) && actual==expected,
                        "Paused typing leaked through, or release, heartbeat or resumed typing was lost.");
                }

                void SendInput(int sequence,DesktopInput? value)=>DesktopProtocol.Send(host.Wire,
                    DesktopMessage.StreamAdminInput,session,TrustedInputProtocol.Sign(signer,session,grant,sequence,value));

                async Task<TimeSpan> ReadBurst()
                {
                    await worker.ReadExactlyAsync(buffer,token).ConfigureAwait(false);
                    return timer.Elapsed;
                }
            }
            finally { host.Attach(null); }
        }
        worker.Close();
        try { await run.WaitAsync(TimeSpan.FromSeconds(2),token); }
        catch (IOException) { } // Windows can report a broken pipe instead of EOF.
        return helper;
    }

    private sealed class BlockedInput():DesktopInjector(new(0,0,1920,1080))
    {
        internal bool Block;
        internal readonly System.Collections.Generic.List<uint> Sent=[];
        internal override bool SubmitNative(NativeInput[] inputs)
        {
            if (Block) return false;
            Sent.AddRange(inputs.Select(input=>input.Union.Mouse.Flags));
            return true;
        }
    }

    private static async Task CheckAdminInputAsync(string? preview,CancellationToken token)
    {
        var target=new BlockedInput();
        Check(target.ApplyAuthorized(new(DesktopInputKind.MouseDown,100,200,1)),"Test press failed.");
        target.Block=true;
        Check(target.ApplyAuthorized(new(DesktopInputKind.MouseUp,100,200,1)) &&
            target.ApplyAuthorized(new(DesktopInputKind.MouseDown,300,400,1)),"A transient native failure ended the grant.");
        target.Block=false;
        Check(target.ApplyAuthorized(null) && target.ApplyAuthorized(new(DesktopInputKind.Move,500,600)) &&
            target.Sent.SequenceEqual(new uint[]{0xc001,2,4,0xc001}),"Missing release or replay of a blocked click.");
        var clock=new Program.DesktopTestClock();
        var recovery=new TrustedInputRecovery();
        var lost=await DisconnectWorker(Guid.NewGuid(),token);
        Check(!recovery.Schedule(clock,new StreamInputHelper()),"One-time input must not recover without local approval.");
        foreach (int delay in new[] {1,2,4})
        {
            recovery.Granted(clock);
            Check(recovery.Schedule(clock,lost),"A short-lived grant must be recoverable.");
            clock.Advance(delay-1);
            Check(!recovery.Due(clock),"Retried an interrupted helper too early.");
            clock.Advance(1);
            Check(recovery.Due(clock),"Did not retry a trusted helper after backoff.");
            recovery.Cancel();
        }
        Check(!recovery.Schedule(clock,lost) && !recovery.Pending,"A failing helper may not restart indefinitely.");
        recovery.Granted(clock);
        clock.Advance(30);
        Check(recovery.Schedule(clock,lost),"Stable administrator input did not replenish the retry budget.");
        recovery.Cancel();
        clock.Advance(10);
        Check(!recovery.Due(clock),"A cancelled retry became active again.");
        lost.Stop();
        Check(!recovery.Schedule(clock,lost),"An explicit stop was treated as a pipe failure.");
        var gate=new AdminPromptGate();
        Check(!gate.ShouldAsk(clock,0,true) && gate.ShouldAsk(clock,42,true),"Only a foreground administrator window should prompt.");
        clock.Advance(60);
        Check(!gate.ShouldAsk(clock,42,true),"Leaving the same window open should not loop consent.");
        Check(!gate.ShouldAsk(clock,0,true) && gate.ShouldAsk(clock,42,true),"Switching back should allow a retry.");
        Check(!gate.ShouldAsk(clock,43,true),"Rapid focus changes should not spam prompts.");
        clock.Advance(10);
        Check(gate.ShouldAsk(clock,43,true),"A new administrator window did not prompt.");
        var requested=new AdminPromptGate { AskOnConnect=true };
        Check(!requested.ShouldAsk(clock,0,false) && requested.ShouldAsk(clock,0,true) &&
            !requested.ShouldAsk(clock,0,true),"New trust must wait for a signed-capable viewer and prompt once.");
        // Inspect a definition only; never register a task or ask for UAC in CI.
        var panel=new StackPanel();
        var remember=new CheckBox();
        Check(RemoteDesktop.AddAdminTrustOption(panel,remember,"secondary") is null,"A secondary profile offered elevation.");
        var admin=RemoteDesktop.AddAdminTrustOption(panel,remember,Profile.DefaultRoot)!;
        Check(admin.Visibility==Visibility.Collapsed,"Temporary access cannot enroll an administrator device.");
        remember.IsChecked=true;
        Check(admin.Visibility==Visibility.Visible && admin.IsChecked==true,"First trust should offer automatic admin input by default.");
        admin.IsChecked=false;
        remember.IsChecked=false;
        remember.IsChecked=true;
        Check(admin.IsChecked==false,"Respect a local opt-out when toggling trust.");
        remember.Visibility=Visibility.Collapsed;
        Check(RemoteDesktop.AddAdminTrustOption(panel,remember,Profile.DefaultRoot) is null,"Clipboard confirmation cannot request elevation.");
        var definition=TrustedInputSetup.Definition();
        Check((int)definition.Triggers.Count==0 && (int)definition.Actions.Count==1 &&
            (int)definition.Principal.LogonType==3 && (int)definition.Principal.RunLevel==1 &&
            (string)definition.Actions[1].Path==Path.Combine(TrustedInputProtocol.Folder,TrustedInputProtocol.Executable) &&
            string.IsNullOrEmpty((string?)definition.Actions[1].Arguments),"The worker must be a fixed interactive on-demand action.");
        using (var worker=typeof(TrustedInputSetup).Assembly.GetManifestResourceStream(TrustedInputProtocol.Executable))
            Check(worker is {Length:>0},"The trusted input worker is missing from the desktop package.");
        using (var signer=System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
        using (var stranger=System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
        using (var verifier=TrustedInputProtocol.OpenVerifier(Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo())))
        {
            var id=Guid.NewGuid();
            var nonce=Guid.NewGuid();
            var click=new DesktopInput(DesktopInputKind.MouseDown,200,500,1);
            var message=TrustedInputProtocol.Sign(signer,id,nonce,1,click);
            var hung=new RemoteAppWindows.HungTask(1,2,3,4,5,6,"example",new(300,400,80,32));
            var offer=new HungTaskOffer(hung,nonce,0);
            var reply=HungTaskOffer.Confirm(id,offer.Encode(),signer);
            Check(offer.Verified(id,reply,verifier) && !offer.Verified(Guid.NewGuid(),reply,verifier) &&
                !new HungTaskOffer(hung,nonce,0).Verified(id,reply,verifier) &&
                !offer.Verified(id,HungTaskOffer.Confirm(id,offer.Encode(),stranger),verifier) &&
                !(offer with { Target=hung with { Name="changed" } }).Verified(id,reply,verifier) &&
                !offer.Verified(id,message,verifier),"Task confirmation not bound to the offer, session and device.");
            using var resource=typeof(TrustedInputSetup).Assembly.GetManifestResourceStream(TrustedInputProtocol.Executable)!;
            using var binary=new MemoryStream();
            resource.CopyTo(binary);
            var embedded=Assembly.Load(binary.ToArray()).GetType("CampusLink.App.TrustedInputProtocol")!;
            var verify=embedded.GetMethod("Verify",BindingFlags.Static|BindingFlags.NonPublic)!;
            Check(verify.Invoke(null,[verifier,id,nonce,1L,message,null]) is true,"Packaged verifier rejected a valid click.");
            Check(TrustedInputProtocol.Verify(verifier,id,nonce,1,message,out var accepted) && accepted==click &&
                !TrustedInputProtocol.Verify(verifier,id,nonce,1,TrustedInputProtocol.Sign(stranger,id,nonce,1,click),out _),
                "Only the enrolled device may send administrator input.");
            message[25]^=1;
            Check(verify.Invoke(null,[verifier,id,nonce,1L,message,null]) is false,"Packaged verifier accepted modified data.");
            Check(!TrustedInputProtocol.Verify(verifier,id,nonce,1,message,out _),"Modified pointer data passed verification.");
        }
        var source=new StreamSourceSize(1920,1080);
        Check(MoonlightViewer.MapInput(source,new(800,600),new(400,300),false,out var x,out var y) && x==32768 && y==32768 &&
            !MoonlightViewer.MapInput(source,new(800,600),new(20,20),false,out _,out _) &&
            MoonlightViewer.MapInput(source,new(800,600),new(801,20),true,out x,out y) && x==65535 && y==0,
            "Administrator pointer mapping must ignore letterboxing and clamp captured drags.");
        var root=Directory.CreateTempSubdirectory("campuslink-consent-");
        try
        {
            var trusted=new DesktopTrustedDevices(root.FullName);
            using var device=System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            string key=Convert.ToBase64String(device.ExportSubjectPublicKeyInfo());
            await Exercise(null,new("设备"));
            await Exercise(AdminChoice.Cancel,new("设备"));
            await Exercise(AdminChoice.Once,new("设备"));
            var fresh=new AdminOffer("设备",key);
            await Exercise(AdminChoice.Always,fresh,installFails:true);
            var added=fresh.AddTrust(trusted)!;
            Check(new DesktopTrustedDevices(root.FullName).FindStream(key)?.Clipboard==false,
                "A new Always grant must not silently enable clipboard sync.");
            AdminOffer.RollbackTrust(trusted,added);
            Check(new DesktopTrustedDevices(root.FullName).FindStream(key) is null,"Failed installation retained new trust.");
            await Exercise(AdminChoice.Always,fresh);
            trusted.TrustStream(new(key,"设备",true));
            var known=new AdminOffer("不同的广播名",key,true);
            await Exercise(AdminChoice.Cancel,known);
            await Exercise(AdminChoice.Once,known);
            await Exercise(AdminChoice.Always,known);
            Check(known.AddTrust(trusted) is null && trusted.FindStream(key)?.Clipboard==true,
                "Enrolling an existing desktop changed its clipboard choice.");
            trusted.RevokeStream(key);
            try { known.AddTrust(trusted); throw new InvalidOperationException("A stale dialog restored revoked trust."); }
            catch (IOException) { }
        }
        finally { root.Delete(true); }
        Console.WriteLine("PASS administrator consent, trusted default, ordered input under load and revocation");

        async Task Exercise(AdminChoice? decision,AdminOffer offer,bool installFails=false)
        {
            Guid channel=Guid.NewGuid();
            using var server=StreamInputHelper.CreatePipe(channel);
            using var client=StreamInputHelper.Client(channel);
            await Task.WhenAll(server.WaitForConnectionAsync(token),client.ConnectAsync(token));
            Check(StreamInputHelper.IsHost(client,Environment.ProcessId) && !StreamInputHelper.IsHost(client,0),
                "The input helper must verify pipe ownership and the expected server PID.");
            using var life=CancellationTokenSource.CreateLinkedTokenSource(token);
            var helper=new StreamInputHelper();
            bool started=false,confirmTrust=false;
            void Ready()
            {
                // Force a burst before the first pipe write. Neither an earlier
                // movement nor a full queue may swallow the final button-up.
                for (ushort i=0;i<1000;i++) helper.Post(new(DesktopInputKind.Move,i,i));
                helper.Post(new(DesktopInputKind.MouseDown,1000,1000,1));
                helper.Post(new(DesktopInputKind.MouseUp,1000,1000,1));
                started=true;
            }
            var exchange=helper.ExchangeAsync(server,offer,Ready,token,life.Token,()=>confirmTrust=true);
            // Exercise the actual dialog in this unprivileged fixture only. No UAC,
            // external process or SendInput call is involved.
            async Task Choose()
            {
                while (Application.Current.Windows.OfType<PopupWindow>().All(w=>!w.IsVisible || w.Title!="允许控制管理员应用？"))
                    await Task.Delay(10,token);
                var dialog=Application.Current.Windows.OfType<PopupWindow>().Single(w=>w.Title=="允许控制管理员应用？");
                try
                {
                    Check(Elements<TextBox>(dialog).Any(t=>t.Text.Contains("「设备」")) && !started && helper.Grant==Guid.Empty,
                        "Missing peer identity or input before consent.");
                    var area=SystemParameters.WorkArea;
                    Check(dialog.Topmost && dialog.ShowInTaskbar && dialog.Owner is null &&
                        Math.Abs(dialog.Left+dialog.ActualWidth/2-(area.Left+area.Width/2))<2 &&
                        Math.Abs(dialog.Top+dialog.ActualHeight/2-(area.Top+area.Height/2))<2,
                        "The approval must be discoverable on the primary monitor without a workbench owner.");
                    if (decision is null)
                    {
                        life.Cancel();
                        server.Dispose();
                        while (dialog.IsVisible) await Task.Delay(10,token);
                        return;
                    }
                    var actions=Elements<Button>(dialog).Where(b=>b.Content is string).ToArray();
                    Check(actions.Any(b=>Equals(b.Content,"始终允许"))==(offer.Key is not null) &&
                        Equals(actions.Single(b=>b.IsDefault).Content,offer.Trusted ? "始终允许" : "取消"),
                        "Only a verified, already trusted desktop should default to Always.");
                    if (preview is not null && decision is AdminChoice.Once or AdminChoice.Always)
                        SavePreview(dialog,Path.ChangeExtension(preview,offer.Key is null ? "admin-confirm.png" :
                            offer.Trusted ? "admin-trusted.png" : "admin-untrusted.png"));
                    string label=decision switch { AdminChoice.Once=>"仅本次允许",AdminChoice.Always=>"始终允许",_=>"取消" };
                    var button=actions.Single(b=>Equals(b.Content,label));
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }
            var choose=Choose();
            var (choice,confirmedKey)=await StreamInputHelper.ConfirmAsync(client,new DesktopTrustedDevices(root.FullName),token);
            await choose;
            Check(choice==(decision ?? AdminChoice.Cancel) && confirmedKey==offer.Key && !confirmTrust,
                "The selected permission or device changed when switching from the prompt to the input pipe.");
            if (decision is null)
            {
                try { await exchange; }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
                Check(!started && helper.Grant==Guid.Empty,"Closing the channel during confirmation granted input.");
                return;
            }
            await client.WriteAsync(new byte[]{(byte)choice},token);
            if (choice==AdminChoice.Always)
            {
                var ack=new byte[1];
                await client.ReadExactlyAsync(ack,token);
                Check(ack[0]==1 && confirmTrust && helper.Enrolling && !helper.Remembered && !started && helper.Grant==Guid.Empty,
                    "The host must recheck the live session and await the installer's reply.");
                if (installFails)
                {
                    await client.WriteAsync(new byte[]{0},token);
                    try { await exchange; throw new InvalidOperationException("An unsuccessful installation was accepted."); }
                    catch (IOException) { }
                    Check(!helper.Remembered && !started && helper.Grant==Guid.Empty,"Failed enrollment granted input.");
                    return;
                }
                await client.WriteAsync(ack,token);
                await exchange;
                Check(helper.Remembered && !started && helper.Grant==Guid.Empty,"Enrollment created an unsigned grant.");
                return;
            }
            if (choice==AdminChoice.Cancel)
            {
                await exchange;
                Check(!started && !confirmTrust && helper.Grant==Guid.Empty,"Declining the prompt granted administrator input.");
                return;
            }
            while (!started) await Task.Delay(10,token);
            Check(helper.Active && !confirmTrust,"A burst of mouse movement stopped the helper or changed trust.");
            byte[] frame=new byte[9];
            DesktopInput received;
            do
            {
                await client.ReadExactlyAsync(frame,token);
                Check(DesktopInput.TryRead(frame,out received),"Invalid input frame.");
            } while (received.Kind==DesktopInputKind.Move);
            await client.ReadExactlyAsync(frame,token);
            Check(received==new DesktopInput(DesktopInputKind.MouseDown,1000,1000,1) &&
                DesktopInput.TryRead(frame,out var released) && released==new DesktopInput(DesktopInputKind.MouseUp,1000,1000,1),
                "Button pair lost after fast mouse movements.");
            var input=new DesktopInput(DesktopInputKind.KeyDown,Detail:65);
            byte[] packet=[..helper.Grant.ToByteArray(),..input.Encode()];
            Check(RemoteDesktop.TryAdminInput(packet,helper.Grant,out var parsed) && parsed==input &&
                !RemoteDesktop.TryAdminInput(packet,Guid.NewGuid(),out _) &&
                !RemoteDesktop.TryAdminInput(packet.AsSpan(1),helper.Grant,out _) &&
                !RemoteDesktop.TryAdminInput(new byte[25],Guid.Empty,out _),"Stale or invalid admin input accepted.");
            packet[16]=255;
            Check(!RemoteDesktop.TryAdminInput(packet,helper.Grant,out _),"Wire data cannot supply a pipe heartbeat.");
            helper.Post(parsed);
            helper.Post(new DesktopInput(DesktopInputKind.ReleaseAll));
            byte[] frames=new byte[18];
            await client.ReadExactlyAsync(frames,token);
            Check(DesktopInput.TryRead(frames.AsSpan(0,9),out var key) && key==input &&
                DesktopInput.TryRead(frames.AsSpan(9),out var up) && up.Kind==DesktopInputKind.ReleaseAll,"Pipe lost key order.");
            if (offer.Trusted) client.Dispose(); // worker exit, no more events arriving
            else life.Cancel();
            try { await exchange; } catch (OperationCanceledException) when (life.IsCancellationRequested) { }
            Check(!server.IsConnected,"Cancellation left the input pipe connected.");
        }
    }

    private static void CheckPointerLock()
    {
        System.Drawing.Rectangle screen=new(0,0,1920,1080),game=new(100,100,1280,720);
        System.Drawing.Point center=new(740,460);
        Check(StreamPointerLock.LooksLocked(screen,game,screen,new(740,460,1,1),center,false) &&
            StreamPointerLock.LooksLocked(screen,game,screen,game,new(600,400),true) &&
            StreamPointerLock.LooksLocked(screen,game,screen,screen,center,true) &&
            StreamPointerLock.LooksLocked(screen,screen,screen,screen,new(960,540),true),
            "Point confinement, hidden clipped cursors and game recentering must request relative motion.");
        Check(!StreamPointerLock.LooksLocked(screen,game,screen,screen,center,false) &&
            !StreamPointerLock.LooksLocked(screen,screen,screen,new(740,460,1,1),center,false) &&
            !StreamPointerLock.LooksLocked(screen,screen,screen,screen,new(160,220),true) &&
            !StreamPointerLock.LooksLocked(screen,new(-1920,0,1920,1080),screen,screen,new(-960,540),true),
            "Visible desktop cursors, idle videos and other monitors must not take the mouse.");
        var detector=new StreamPointerLock();
        bool?[] changes=[..new[]{false,true,false,true,true,true,true,false,false,true,false,false,false,false,false}
            .Select(value=>detector.Observe(value,1)).Where(value=>value.HasValue)];
        Check(changes.SequenceEqual(new bool?[]{false,true,false}),"Cursor flashes must not flap the stream input mode.");
        Check(detector.Observe(true,1)==null && detector.Observe(true,1)==null &&
            detector.Observe(true,2)==null && detector.Observe(true,2)==null && detector.Observe(true,2)==true &&
            detector.Observe(false,3)==false,"A foreground switch must not inherit pending or active mouse capture.");
        Console.WriteLine("PASS pointer confinement, recentering, monitor scope and stable lock transitions");

        var guard=new MoonlightViewer.ViewerPointerGuard();
        System.Drawing.Rectangle video=new(164,100,1152,720),grab=new(740,460,1,1),other=new(300,300,400,200);
        bool Track(bool active,bool relative,System.Drawing.Rectangle clip,bool dragging=false) =>
            guard.ShouldRelease(active,relative,active ? game : default,screen,clip,dragging);
        Check(!Track(true,false,screen) && !Track(true,false,other) && !Track(false,false,other),
            "Default or unrelated clips must never be cleared.");
        Check(Track(true,false,game) && Track(true,false,video) && !Track(true,false,video,true) &&
            Track(true,false,video),"Desktop mode must free the viewport and letterboxed video, except during drag.");
        Check(!Track(true,true,grab) && Track(true,false,grab) && !Track(true,true,grab),
            "Returning from relative mode must clear the old SDL grab without breaking a foreground game.");
        Check(Track(false,true,grab) && !Track(false,true,grab) && !Track(false,false,game),
            "A minimized viewer may release only its own last observed clip, once.");
        Check(Track(true,false,video) && !Track(false,false,other) && !Track(false,false,video) &&
            Track(true,false,video) && Track(false,false,video) && !Track(false,false,video),
            "Refocus must rearm the guard; another application's replacement clip must be preserved.");
        Console.WriteLine("PASS viewer desktop escape, relative capture, focus loss, minimize, restore and clip ownership");
    }

    // Only on an ephemeral runner: ClipCursor affects the entire Windows desktop.
    private static void CheckNativePointerRelease(nint hwnd)
    {
        var desktop=System.Windows.Forms.SystemInformation.VirtualScreen;
        var origin=new NativePoint();
        Check(GetClientRect(hwnd,out var bounds) && ClientToScreen(hwnd,ref origin),"Cannot read the stream client.");
        var area=new System.Drawing.Rectangle(origin.X,origin.Y,bounds.Right,bounds.Bottom);
        if (System.Windows.Forms.Cursor.Clip!=desktop || !desktop.Contains(area) || area==desktop) return;
        var cursor=System.Windows.Forms.Cursor.Position;
        var guard=new MoonlightViewer.ViewerPointerGuard();
        try
        {
            System.Windows.Forms.Cursor.Clip=area;
            guard.Track(hwnd,true,true);
            Check(System.Windows.Forms.Cursor.Clip==area,"The foreground game lost its native mouse clip.");
            guard.Track(hwnd,true,false);
            Check(System.Windows.Forms.Cursor.Clip==desktop,"The desktop mouse remained trapped after a mode switch.");
            System.Windows.Forms.Cursor.Clip=area;
            guard.Track(hwnd,true,true);
            ShowWindow(hwnd,6);
            Check(IsIconic(hwnd),"The stream did not minimize.");
            guard.Track(hwnd,false,true);
            Check(System.Windows.Forms.Cursor.Clip==desktop,"The minimized viewer retained a mouse clip.");
            Console.WriteLine("PASS native Windows mouse release on desktop return and minimize");
        }
        finally
        {
            if (System.Windows.Forms.Cursor.Clip==area) System.Windows.Forms.Cursor.Clip=System.Drawing.Rectangle.Empty;
            System.Windows.Forms.Cursor.Position=cursor;
            if (IsIconic(hwnd)) ShowWindow(hwnd,9);
        }
    }

    private static void CheckKeyboardCapture()
    {
        const string client="Moonlight.exe", endpoint="192.168.4.6:47989", capture="--capture-system-keys";
        MoonlightDisplay display=new(new(1920,1080),60);
        foreach (int fps in new[] { 60,30 })
        foreach (bool enabled in new[] { true,false })
        {
            var args=MoonlightStream.ManagedCommand(client,endpoint,display,fps,20_000,forwardSystemShortcuts:enabled).ArgumentList;
            int option=args.IndexOf(capture), mode=args.IndexOf("--display-mode");
            Check(option>=0 && option+1<args.Count && args[option+1]==(enabled ? "always" : "never") &&
                mode>=0 && mode+1<args.Count && args[mode+1]=="windowed",
                "The managed stream must honor both saved shortcut modes, including after a quality restart.");
        }
        foreach (bool pair in new[] { false,true })
            Check(!MoonlightStream.Command(client,endpoint,pair,MoonlightQuality.Adaptive,false,display).ArgumentList.Contains(capture),
                "Pairing and standalone streams must not override Moonlight's keyboard preferences.");
    }

    private static async Task CheckStreamHudAsync(string? preview,CancellationToken token)
    {
        using var fixture=StartFixture("--managed-stream-window");
        nint hwnd=await WaitForStreamWindowAsync(fixture.Process);
        bool? sync=null;
        bool stopped=false, forwardShortcuts=true;
        Window? transferOwner=null;
        const int windowChrome=0x00cf0000;
        Check((GetWindowLong(hwnd,-16)&windowChrome)!=windowChrome,"The fixture must start without a native caption.");
        var viewer=new MoonlightViewer(hwnd,"远程桌面",true,enabled=>sync=enabled,_=>{},()=>stopped=true,()=>{},
            ()=>forwardShortcuts,enabled=> { forwardShortcuts=enabled; return true; },openTransfer:owner=>transferOwner=owner);
        try
        {
            await WaitForOverlayAsync();
            Check((GetWindowLong(hwnd,-16)&windowChrome)==windowChrome,
                "The windowed stream must have native caption buttons and a resize frame.");
            CheckStreamIcons(hwnd);
            string[] names=["最小化","退出全屏","关闭远程桌面"];
            var buttons=names.Select(name=>Elements<Button>(viewer).Single(button=>AutomationProperties.GetName(button)==name)).ToArray();
            Check(buttons.All(button=>!button.IsVisible) &&
                Elements<TextBlock>(viewer).Any(text=>text.Text=="已连接 · 等待画面…"),
                "A windowed stream must show initial status and avoid duplicate caption buttons.");
            var overlay=new WindowInteropHelper(viewer).Handle;
            Check(GetWindowRect(overlay,out var bounds) && SetWindowPos(overlay,0,bounds.Left+15,bounds.Top+12,0,0,0x15),
                "Could not displace the overlay fixture.");
            await WaitForOverlayAsync();
            var stats=MoonlightViewer.VideoDescription("00:00:01 - SDL Info (0): Video stream is 1920x1080x120 (format 0x100)");
            Check(stats=="1920 × 1080  ·  目标 120 FPS","The negotiated mode must not be labelled as measured FPS.");
            viewer.SetVideo(stats!);
            string status="串流中 · "+stats;
            viewer.UpdateMonitor(new(3,80,6,0,4,0,0),null);
            var hud=Elements<DesktopHud>(viewer).Single();
            Press("文件传输");
            Check(transferOwner==viewer,"The stream HUD did not open file transfer on its own monitor.");
            Check(Elements<TextBlock>(hud).Any(text=>text.Text==status) &&
                Elements<StackPanel>(hud).Any(panel=>panel.ToolTip is TextBlock tip && tip.Text.Contains("CampusLink 控制通道")),
                "The stream HUD does not display the shared stats and identify the measured channel.");
            viewer.SetPerformance(new StreamPerformance(24_500,117,1920,1080));
            status="117 FPS  ·  24.50 Mbps";
            Check(Elements<TextBlock>(hud).Any(text=>text.Text==status),
                "The HUD must display measured host FPS and bitrate without Moonlight's stats overlay.");
            viewer.SetStreamHealth(true);
            Check(Elements<TextBlock>(hud).Any(text=>text.Text=="串流不稳 · "+status),
                "Slow streams must be reported in the CampusLink HUD.");
            viewer.SetStreamHealth(false);
            viewer.UpdateMonitor(default,null,waitingForPeer:true);
            Check(VisibleText("正在等待控制通道恢复…") && !stopped,"Brief control silence should be visible without ending the stream.");
            viewer.UpdateMonitor(new(4,3,1,0,5,0,0),new(24_500,117,1920,1080));
            Check(VisibleText(status),"Recovered traffic must restore the live HUD.");
            Press("暂停剪贴板同步");
            Check(sync==false,"The stream HUD did not pause the clipboard.");
            Press("恢复剪贴板同步");
            Check(sync==true,"The stream HUD did not resume the clipboard.");
            Press("隐藏监控数据");
            Check(hud.More.IsVisible && !Elements<TextBlock>(hud).Single(text=>AutomationProperties.GetName(text)=="远程桌面监控").IsVisible,
                "The stream HUD must keep its menu after hiding metrics.");
            var blocked=Elements<TextBlock>(viewer).Single(text=>text.Text.Contains("Windows 已限制远程键鼠",StringComparison.Ordinal));
            var protectedDesktop=Elements<TextBlock>(viewer).Single(text=>text.Text==DesktopViewer.SecureDesktopText);
            Check(!blocked.IsVisible && !protectedDesktop.IsVisible,"An unrestricted stream must not show input notices.");
            viewer.SetDesktopState(paused:false,inputBlocked:true);
            Check(blocked.IsVisible && !blocked.IsHitTestVisible && !protectedDesktop.IsVisible && hud.More.IsVisible,
                "The elevation notice must not cover the stream or depend on HUD metrics being visible.");
            if (preview is not null) SavePreview(viewer,Path.ChangeExtension(preview,"input-blocked.png"));
            viewer.SetDesktopState(paused:true,inputBlocked:true);
            Check(!blocked.IsVisible && protectedDesktop.IsVisible,"The secure-desktop notice must take priority.");
            viewer.SetDesktopState(paused:false,inputBlocked:false);
            Check(!blocked.IsVisible && !protectedDesktop.IsVisible,"Returning to an unrestricted window must clear the notices.");
            var admin=Elements<TextBlock>(viewer).Single(text=>text.Text.Contains("管理员控制已开启"));
            var sent=new System.Collections.Generic.List<DesktopInput>();
            viewer.SetAdminInput(new(1920,1080),sent.Add);
            viewer.UpdateLayout();
            Check(admin.IsVisible && !blocked.IsVisible && !sent.Any(),"Elevated mode needs visible status before any input.");
            if (preview is not null) SavePreview(viewer,Path.ChangeExtension(preview,"admin-active.png"));
            var surface=viewer.InputHitTest(new Point(viewer.ActualWidth/2,viewer.ActualHeight/2)) as Border;
            Check(surface is { Focusable:true,IsVisible:true },"The overlay must take clicks away from Moonlight during administrator control.");
            await Task.Delay(3200,token);
            viewer.SetDesktopState(paused:false,inputBlocked:false);
            Check(!admin.IsVisible && surface!.IsVisible && hud.More.ToolTip.ToString()!.Contains("管理员控制已开启"),
                "Enabling admin input must not leave a persistent overlay or remove the grant with the notice.");
            int confirmed=0;
            viewer.SetHungTask("测试程序",new(100,100,120,40),()=>confirmed++);
            viewer.UpdateLayout();
            Check(hud.EndHungTask.IsVisible,"The end-task action was hidden with the network metrics.");
            if (preview is not null) SavePreview(viewer,Path.ChangeExtension(preview,"hung-task.png"));
            foreach (bool accept in new[]{false,true})
            {
                var answer=viewer.Dispatcher.InvokeAsync(()=>
                {
                    var dialog=Application.Current.Windows.OfType<PopupWindow>().Single(w=>w.Title=="结束未响应的任务？");
                    if (preview is not null && accept) SavePreview(dialog,Path.ChangeExtension(preview,"end-confirm.png"));
                    dialog.DialogResult=accept;
                },DispatcherPriority.ApplicationIdle);
                hud.EndHungTask.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await answer.Task;
                Check(confirmed==(accept ? 1 : 0) && hud.EndHungTask.IsVisible!=accept,"Unconfirmed task action or duplicate confirmation.");
            }
            Console.WriteLine("PASS transient administrator toast, preserved input surface and explicit end-task confirmation");
            if (viewer.Activate() && surface!.Focus())
            {
                // Routed events stay inside the fixture and never touch the system input queue.
                foreach (var keyEvent in new[]{System.Windows.Input.Keyboard.PreviewKeyDownEvent,System.Windows.Input.Keyboard.PreviewKeyUpEvent})
                    surface.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(viewer)!,0,System.Windows.Input.Key.A) { RoutedEvent=keyEvent });
                Check(sent.TakeLast(2).SequenceEqual(new[]{new DesktopInput(DesktopInputKind.KeyDown,Detail:65),
                    new DesktopInput(DesktopInputKind.KeyUp,Detail:65)}),"Focused administrator surface did not forward the key pair.");
            }
            viewer.SetDesktopState(paused:true,inputBlocked:false);
            Check(!admin.IsVisible && protectedDesktop.IsVisible && sent.Last().Kind==DesktopInputKind.ReleaseAll,
                "The secure desktop must suppress elevated input and release keys.");
            viewer.SetDesktopState(paused:false,inputBlocked:false);
            viewer.SetAdminInput(null,null);
            Check(!admin.IsVisible && !surface!.IsVisible && sent.Count>=2,"Ending elevated input must restore normal mouse handling.");
            var shortcuts=hud.Menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"转发系统快捷键"));
            hud.More.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(hud.Menu.IsOpen && shortcuts.IsVisible && shortcuts.IsCheckable && shortcuts.IsChecked,
                "The collapsed HUD must offer a checked shortcut switch in its settings menu.");
            var mouse=hud.Menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"游戏鼠标（相对移动）"));
            var auto=hud.Menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"自动切换游戏鼠标"));
            Check(!auto.IsVisible,"An older host must not advertise automatic switching.");
            viewer.SetPointerLock(false);
            viewer.UpdateLayout();
            hud.Menu.UpdateLayout();
            Check(auto.IsVisible && auto.IsChecked,"A supported session must default to automatic game capture.");
            Check(mouse.IsVisible && mouse.IsCheckable && !viewer.GameMouse && mouse.InputGestureText=="Ctrl+Alt+Shift+M",
                "The collapsed HUD must show the native game mouse shortcut.");
            var downshift=hud.Menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"自动降档（会重连）"));
            var upshift=hud.Menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"自动升档（会重连）"));
            Check(downshift.IsVisible && downshift.IsCheckable && upshift.IsVisible && upshift.IsCheckable &&
                !viewer.AllowDownshift && !viewer.AllowUpshift,"A new session must not reopen live video to switch tiers.");
            if (preview is not null)
            {
                var menu=hud.Menu;
                var image=new RenderTargetBitmap((int)Math.Ceiling(menu.ActualWidth),(int)Math.Ceiling(menu.ActualHeight),96,96,PixelFormats.Pbgra32);
                image.Render(menu);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using var file=File.Create(Path.ChangeExtension(preview,"hud.png"));
                png.Save(file);
            }
            upshift.IsChecked=true;
            Check(viewer.AllowUpshift && !viewer.AllowDownshift,"Enabling upgrades must not authorize automatic downgrades.");
            upshift.IsChecked=false;
            downshift.IsChecked=true;
            Check(viewer.AllowDownshift && !viewer.AllowUpshift,"The viewer must also support downgrade-only sessions.");
            shortcuts.IsChecked=false;
            Press("转发系统快捷键");
            Check(!forwardShortcuts && !stopped,"The HUD shortcut switch must save off without ending the session.");
            hud.Menu.IsOpen=false;
            forwardShortcuts=true; // Simulate changing the shared preference from Remote Access.
            hud.More.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(shortcuts.IsChecked,"Reopening the HUD menu must read the current saved preference.");
            shortcuts.IsChecked=false;
            Press("转发系统快捷键");
            shortcuts.IsChecked=true;
            Press("转发系统快捷键");
            Check(forwardShortcuts,"The HUD shortcut switch must save on again.");
            hud.Menu.IsOpen=false;
            Press("显示监控数据");
            viewer.UpdateMonitor(new(3,80,6,1,4,2048,8192),new(8300,48,1920,1080));
            Check(VisibleText("48 FPS  ·  8.30 Mbps") && VisibleText("80 ms") && !VisibleText("抖动"),
                "The compact HUD must show the live send rate, bandwidth and round-trip delay.");
            Press("切换为详细 HUD");
            viewer.UpdateLayout();
            Check(VisibleText("发送帧率") && VisibleText("48 FPS") && VisibleText("抖动") && VisibleText("1/4") &&
                VisibleText("2 / 8 KiB") && hud.ActualWidth<=310 && hud.ActualHeight<=110,
                "Detailed metrics must fit in a small HUD and distinguish the stream from control measurements.");
            var drag=Elements<Thumb>(hud).Single(thumb=>AutomationProperties.GetName(thumb)=="拖动网络状态 HUD");
            var viewport=(FrameworkElement)viewer.Content;
            Point origin=hud.TranslatePoint(new Point(),viewport);
            drag.RaiseEvent(new DragDeltaEventArgs(95,-62) { RoutedEvent=Thumb.DragDeltaEvent });
            var moved=hud.TranslatePoint(new Point(),viewport);
            Check(Math.Abs(moved.X-origin.X-95)<1 && Math.Abs(moved.Y-origin.Y+62)<1,
                "Dragging the HUD grip must move only the HUD inside the stream viewport.");
            var movedState=hud.State;
            if (preview is not null)
            {
                var capture=new RenderTargetBitmap((int)Math.Ceiling(hud.ActualWidth),(int)Math.Ceiling(hud.ActualHeight),96,96,PixelFormats.Pbgra32);
                var rect=new DrawingVisual();
                using (var drawing=rect.RenderOpen())
                {
                    var brush=new VisualBrush(hud);
                    drawing.DrawRectangle(brush,null,new System.Windows.Rect(new Point(),hud.RenderSize));
                }
                capture.Render(rect);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(capture));
                using var file=File.Create(Path.ChangeExtension(preview,".detail.png"));
                png.Save(file);
            }
            drag.RaiseEvent(new DragDeltaEventArgs(10_000,-10_000) { RoutedEvent=Thumb.DragDeltaEvent });
            Check(hud.State.Position==new Point(1,0) &&
                hud.TranslatePoint(new Point(hud.ActualWidth,0),viewport).X<=viewport.ActualWidth,
                "The HUD grip must clamp to the viewport edges.");
            Press("重置 HUD 位置");
            Check(hud.State.Position==new Point(0,1),"Reset must return the HUD to the lower-left corner.");
            hud.State=movedState;
            Check(GetWindowRect(hwnd,out var original),"Could not query the native stream bounds.");
            var screen=System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
            _=ShowWindow(hwnd,3); // SW_MAXIMIZE
            await WaitForOverlayAsync();
            Check(IsZoomed(hwnd) && hud.More.IsVisible && buttons.All(button=>!button.IsVisible),
                "Maximize must keep the native caption and HUD and remain distinct from fullscreen.");
            Press("全屏");
            // Windows can round the external frame outward by one physical pixel at fractional DPI.
            Check(GetWindowRect(hwnd,out var full) && full.Left==screen.Left && full.Top==screen.Top &&
                full.Right-screen.Right is >=0 and <=1 && full.Bottom-screen.Bottom is >=0 and <=1,
                $"Managed stream fullscreen did not fill its monitor: got {full}, expected {screen}.");
            await WaitForOverlayAsync();
            Check(buttons.All(button=>button.IsVisible) && hud.More.IsVisible,
                "Fullscreen must show the same three compact controls and HUD as the native viewer.");
            Press("隐藏监控数据");
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var minimizedView=viewer.CaptureView();
            Check(IsIconic(hwnd) && minimizedView is { Fullscreen:true, Minimized:true, Hud.Visible:false },
                "A stream restarted for new shortcut settings must remember when fullscreen was minimized.");
            viewer.ActivateStream();
            await WaitForOverlayAsync();
            Check(buttons.All(button=>button.IsVisible) && GetWindowRect(hwnd,out var resumed) && resumed==full,
                "Restoring from minimized must keep the fullscreen chrome and geometry.");
            Press("显示监控数据");
            buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForOverlayAsync();
            Check(IsZoomed(hwnd) && buttons.All(button=>!button.IsVisible),
                "Leaving fullscreen must restore the native maximized state.");
            _=ShowWindow(hwnd,9); // SW_RESTORE
            await WaitForOverlayAsync();
            Check(GetWindowRect(hwnd,out var restored) && restored==original,"Managed stream did not restore the previous window geometry.");
            Press("最小化");
            Check(IsIconic(hwnd),"Minimize must target the actual stream window.");
            viewer.ActivateStream();
            Check(!IsIconic(hwnd),"The stream could not be restored.");
            if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")=="github-hosted" && RemoteAppWindows.Foreground==hwnd)
                CheckNativePointerRelease(hwnd);

            Press("全屏");
            await ConfirmCloseAsync(false);
            Check(!stopped && buttons[2].IsVisible,"Cancelling close must keep the stream and its controls.");
            await ConfirmCloseAsync(true);
            Check(stopped,"Confirming close must end the CampusLink session.");
            var state=viewer.CaptureView();
            stopped=false;
            Check(state.Fullscreen && state.Placement.Length>0 && state.Hud==movedState && viewer.RequestStreamClose(),
                "A tier change must save the viewer and HUD layout and request a graceful close of the actual stream.");
            viewer.Dismiss();
            await fixture.Process.WaitForExitAsync(token);
            Check(!stopped,"Dismissing the viewer during a tier change must keep the CampusLink session alive.");

            using var replacement=StartFixture("--managed-stream-window");
            var replacementHwnd=await WaitForStreamWindowAsync(replacement.Process);
            var replacementViewer=new MoonlightViewer(replacementHwnd,"远程桌面",true,_=>{},_=>{},()=>stopped=true,()=>{},
                ()=>false,_=>true,priorView:minimizedView);
            try
            {
                CheckStreamIcons(replacementHwnd);
                Check(replacementViewer.CaptureView() is { Fullscreen:true, Minimized:true, Hud.Visible:false } restoredView &&
                    restoredView.Hud==movedState with { Visible=false } && !replacementViewer.AllowUpshift && replacementViewer.AllowDownshift,
                    "Replacing the video window must retain fullscreen, minimized state, HUD layout and the session switching options.");
                replacementViewer.ActivateStream();
                Check(replacementViewer.CaptureView() is { Fullscreen:true, Minimized:false } &&
                    GetWindowRect(replacementHwnd,out var resumedReplacement) && resumedReplacement==full,
                    "Restoring the replacement must keep the original fullscreen geometry.");
            }
            finally { replacementViewer.Dismiss(); }

            void Press(string name) => hud.Menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,name))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            bool VisibleText(string text) => Elements<TextBlock>(hud).Any(label=>label.IsVisible && label.Text==text);

            async Task ConfirmCloseAsync(bool confirm)
            {
                var answer=viewer.Dispatcher.InvokeAsync(()=>
                {
                    var dialog=Application.Current.Windows.OfType<PopupWindow>().Single(w=>w.Title=="关闭远程桌面？");
                    dialog.DialogResult=confirm;
                },DispatcherPriority.ApplicationIdle);
                buttons[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await answer.Task;
            }
        }
        finally { viewer.Dismiss(); }
        Console.WriteLine("PASS system shortcut switch in the folded streaming HUD; clipboard, native caption and fullscreen restart state");

        async Task<nint> WaitForStreamWindowAsync(Process process)
        {
            nint handle;
            while ((handle=process.MainWindowHandle)==0)
            {
                Check(!process.HasExited,"The native stream window fixture exited early.");
                await Task.Delay(30,token);
                process.Refresh();
            }
            return handle;
        }

        async Task WaitForOverlayAsync()
        {
            var overlay=new WindowInteropHelper(viewer).Handle;
            var started=Stopwatch.GetTimestamp();
            do
            {
                await Task.Delay(30,token);
                var origin=new NativePoint();
                if (GetClientRect(hwnd,out var client) && ClientToScreen(hwnd,ref origin) && GetWindowRect(overlay,out var outer) &&
                    outer==new Rect(origin.X,origin.Y,origin.X+client.Right,origin.Y+client.Bottom)) return;
            } while (Stopwatch.GetElapsedTime(started)<TimeSpan.FromSeconds(2));
            throw new IOException("The HUD did not track the external video window's client area.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rect(int Left,int Top,int Right,int Bottom);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X,Y; }
    private static void CheckStreamIcons(nint hwnd)
    {
        static byte[] Pixels(nint handle)
        {
            var image=Imaging.CreateBitmapSourceFromHIcon(handle,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());
            var pixels=new byte[image.PixelWidth*image.PixelHeight*4];
            image.CopyPixels(pixels,image.PixelWidth*4,0);
            return pixels;
        }

        for (int kind=0;kind<=1;kind++)
        {
            var size=kind==0 ? System.Windows.Forms.SystemInformation.SmallIconSize : System.Windows.Forms.SystemInformation.IconSize;
            using var source=Application.GetResourceStream(new("pack://application:,,,/CampusLink;component/Assets/RemoteDesktop.ico")).Stream;
            using var expected=new System.Drawing.Icon(source,size);
            Check(SendMessageTimeout(hwnd,0x7f,kind,0,2,500,out var icon)!=0 && icon!=0 &&
                Pixels(icon).AsSpan().SequenceEqual(Pixels(expected.Handle)),
                $"The native Moonlight window must use the remote desktop icon (WM_GETICON {kind}).");
        }
    }

    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint hwnd,uint message,nint wParam,nint lParam,uint flags,uint timeout,out nint result);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd,out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd,out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd,ref NativePoint point);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd,int command);
    [DllImport("user32.dll",EntryPoint="GetWindowLongW")] private static extern int GetWindowLong(nint hwnd,int index);
    [DllImport("user32.dll",EntryPoint="PostMessageW")] private static extern bool PostMessage(nint hwnd,uint message,nint wParam,nint lParam);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd,nint after,int x,int y,int width,int height,uint flags);

    private static async Task CheckLockedHostAsync(Window main,DesktopTrustedDevices grants,string root,string? preview,CancellationToken token)
    {
        Check(WindowsRemoteLogin.LiveTarget(IPAddress.Parse("fd00::13"),3391)=="[fd00::13]:3391" &&
            WindowsRemoteLogin.LiveTarget(IPAddress.Parse("192.168.5.4"),3389)=="192.168.5.4:3389" &&
            WindowsRemoteLogin.LiveTarget(IPAddress.Loopback,3389) is null &&
            WindowsRemoteLogin.LiveTarget(IPAddress.Parse("192.168.5.4"),0) is null,"lock-screen RDP endpoint");
        using var a=new BrowserRtc(true,useStun:false,desktopEnabled:true,desktopStreaming:true);
        using var b=new BrowserRtc(false,useStun:false,desktopEnabled:true,desktopStreaming:true);
        using var left=new BrowserTransfers(root);
        using var right=new BrowserTransfers(root);
        b.RemoteDescription(await a.LocalDescriptionAsync(true,token),true);
        a.RemoteDescription(await b.LocalDescriptionAsync(false,token),false);
        await Task.WhenAll(left.AttachAsync(a,token),right.AttachAsync(b,token));
        bool locked=true;
        int port=3391;
        using var viewer=new RemoteDesktop(main,Console.WriteLine,grants);
        using var host=new RemoteDesktop(main,Console.WriteLine) { SessionLocked=()=>locked,LoginPort=()=>port };
        var target=viewer.Track(left.Desktop,"测试电脑")!;
        host.Track(right.Desktop,"控制端");
        var original=left.Connection;
        Check(target.Wire.SupportsLockWait && target.Wire.Next(1).SupportsLockWait,"lock wait capability after repair");
        viewer.Request(target,streaming:true);
        var dialog=viewer.Viewer!;
        await Until(()=>Elements<TextBlock>(dialog).Any(t=>t.Text.Contains("目标电脑已锁屏")));
        bool routable=WindowsRemoteLogin.LiveTarget(target.Wire.SelectedAddresses().Remote,port) is not null;
        Check(host.SessionActive && Elements<Button>(dialog).Any(b=>Equals(b.Content,"使用 Windows 登录"))==routable &&
            left.Clipboard?.Active!=true && right.Clipboard?.Active!=true,"locked host must not share before authorization");
        if (preview is not null)
        {
            dialog.UpdateLayout();
            var image=new RenderTargetBitmap((int)Math.Ceiling(dialog.ActualWidth),(int)Math.Ceiling(dialog.ActualHeight),
                96,96,PixelFormats.Pbgra32);
            image.Render(dialog);
            var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file=File.Create(Path.ChangeExtension(preview,"locked.png"));
            png.Save(file);
        }
        Elements<Button>(dialog).Single(b=>Equals(b.Content,"取消")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(()=>!viewer.SessionActive && !host.SessionActive);
        port=0;
        viewer.Request(target);
        var backup=viewer.Viewer!;
        await Until(()=>Elements<TextBlock>(backup).Any(t=>t.Text.Contains("未启用 Windows 远程桌面")));
        Check(!Elements<Button>(backup).Any(b=>Equals(b.Content,"使用 Windows 登录")),"disabled RDP must not launch");
        if (DesktopInputTarget.IsInteractiveDesktop())
        {
            locked=false;
            await Until(()=>Application.Current.Windows.OfType<Window>().Any(w=>w.IsVisible &&
                Elements<Button>(w).Any(b=>Equals(b.Content,"开始共享"))));
            var consent=Application.Current.Windows.OfType<Window>().Single(w=>w.IsVisible &&
                Elements<Button>(w).Any(b=>Equals(b.Content,"开始共享")));
            Elements<Button>(consent).Single(b=>Equals(b.Content,"拒绝")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>!viewer.SessionActive && !host.SessionActive);
            Console.WriteLine("PASS unlocking re-enters ordinary consent without auto-sharing");
        }
        Check(ReferenceEquals(original,left.Connection),"waiting for unlock disconnected the paired link");
        Console.WriteLine($"PASS locked host over native WebRTC, RDP action visible={routable}, cancellation and disabled RDP");
        async Task Until(Func<bool> done)
        {
            while (!done()) await Task.Delay(30,token);
        }
    }

    private static void CheckBlocker(bool local,bool remote,bool trust,string address,string expected,bool closed=false)
    {
        var wire=new DesktopTransport(_=>0,(_,_)=>{},route:()=>(null,IPAddress.Parse(address)))
        {
            LocalStreaming=local,RemoteStreaming=remote,LocalFingerprint=new byte[32],RemoteFingerprint=new byte[32],
            RemoteChallenge=trust ? Guid.NewGuid() : Guid.Empty
        };
        if (closed) wire.Stop();
        var peer=new RemoteDesktop.Peer(wire,"测试电脑",null,null,null,null,null);
        Check(RemoteDesktop.StreamingBlocker(peer)?.Contains(expected,StringComparison.Ordinal)==true,
            "Incorrect streaming guidance: "+expected);
    }

    internal static async Task CheckAppCatalogAsync(string root,CancellationToken token)
    {
        string folder=Directory.CreateDirectory(Path.Combine(root,"existing-stream-host")).FullName;
        string catalog=Path.Combine(folder,"apps.json");
        string clients=Path.Combine(folder,"clients.json");
        string configPath=Path.Combine(folder,"sunshine.conf");
        await File.WriteAllTextAsync(catalog,"""{"apps":[{"name":"Desktop"}]}""",token);
        await File.WriteAllTextAsync(clients,"existing pairings",token);
        await File.WriteAllTextAsync(configPath,"dd_configuration_option = disabled\nresolution_change = automatic\n",token);
        await ManagedDesktopHost.WriteConfigurationAsync(folder,token);

        using var document=JsonDocument.Parse(await File.ReadAllTextAsync(catalog,token));
        var json=document.RootElement;
        Check(json.GetProperty("env").ValueKind==JsonValueKind.Object,
            "Foundation Sunshine cannot load the applications without an env object.");
        var apps=json.GetProperty("apps");
        var command=MoonlightStream.Command(Path.Combine(folder,"Moonlight.exe"),"192.168.1.2:47989",
            pair:false,MoonlightQuality.Adaptive,statistics:false);
        Check(apps.GetArrayLength()==1 && apps[0].GetProperty("name").GetString()==command.ArgumentList.Last() &&
            !apps[0].TryGetProperty("cmd",out _) && !apps[0].TryGetProperty("detached",out _) &&
            json.GetProperty("default-apps-seen").EnumerateArray().Any(item=>item.GetString()=="big-screen"),
            "The managed host must expose only the desktop Moonlight requests, without a launch command.");
        Check(await File.ReadAllTextAsync(clients,token)=="existing pairings",
            "Repairing the catalog must not replace existing pairings.");
        var config=await File.ReadAllLinesAsync(configPath,token);
        Check(config.Contains("file_apps = "+catalog.Replace('\\','/')),
            "Sunshine must load the repaired catalog.");
        Check(config.Contains("display_device_prep = no_operation") &&
            config.Contains("resolution_change = no_operation") &&
            config.Contains("refresh_rate_change = no_operation") &&
            config.Contains("hdr_prep = no_operation") &&
            !config.Contains("resolution_change = automatic") && !config.Contains("dd_configuration_option = disabled"),
            "The managed Foundation host must leave the physical display mode alone when Moonlight connects.");
        Check(config.Contains("clipboard_sync = disabled"),"Sunshine must leave managed clipboard permissions to CampusLink.");
        Check(config.Contains("nvenc_manage_driver_settings = disabled") && !config.Any(line=>line.StartsWith("encoder =",StringComparison.Ordinal)),
            "Avoid NVIDIA driver profile changes without forcing a particular encoder.");
        Check(config.Contains("variable_refresh_rate = enabled") && config.Contains("minimum_fps_target = 10") &&
            config.Contains("input_activity_boost = enabled") && config.Contains("input_activity_boost_fps = 240") &&
            config.Contains("input_activity_boost_window_ms = 150"),
            "Managed streams need a low idle floor and immediate input boost within the negotiated ceiling.");
        Check(config.Contains("launch_splash = disabled"),"Sunshine must leave the managed loading UI to CampusLink.");
        Console.WriteLine("PASS Sunshine desktop app catalog, existing pairings, unchanged host display mode and CampusLink clipboard policy");
    }

    private static void Check(bool condition,string message)
    { if (!condition) throw new IOException(message); }

    private static void SavePreview(Window window,string path)
    {
        window.UpdateLayout();
        var image=new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth),(int)Math.Ceiling(window.ActualHeight),96,96,PixelFormats.Pbgra32);
        image.Render(window);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file=File.Create(path);
        png.Save(file);
    }

    private static System.Collections.Generic.IEnumerable<T> Elements<T>(DependencyObject root) where T:DependencyObject
    {
        for (int index=0;index<VisualTreeHelper.GetChildrenCount(root);index++)
        {
            var child=VisualTreeHelper.GetChild(root,index);
            if (child is T match) yield return match;
            foreach (var nested in Elements<T>(child)) yield return nested;
        }
    }
}
