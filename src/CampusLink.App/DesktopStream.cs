using System.Buffers.Binary;
using System.Diagnostics;
using Drawing = System.Drawing;

namespace CampusLink.App;

internal sealed partial class DesktopStream(DesktopVideoFormats formats=DesktopVideoFormats.None, DesktopSessionMetrics? metrics=null)
{
    private readonly DesktopPacing pacing=new(formats!=DesktopVideoFormats.None);
    private readonly DesktopVideoEncoder video=new(formats);
    internal void RefuseVideo(DesktopVideoFormats format) => video.Refuse(format);
    internal void Presented(int sequence) => pacing.Presented(sequence);
    internal bool ViewerAwake => (pacing.DisplayEpoch&1)==0;
    internal void SetViewerAwake(bool awake) => pacing.SetViewerAwake(awake);

    private void SendFrame(DesktopFrame frame, int sequence, DesktopTransport wire, Guid id, CancellationToken ct)
    {
        (frame with { Sequence=sequence }).Send(wire,id,ct);
        metrics?.NativeFrame(frame,sent:true);
    }

    internal void Run(Drawing.Rectangle area,DesktopTransport wire,Guid id,CancellationToken ct,Action<DesktopCapture>? draw=null,
        Action<int,long>? frameSent=null)
    {
        using var clock=new DesktopFrameClock(ct);
        var gpu=draw is null ? DesktopDuplication.TryOpen(area) : null;
        using var encoder=video;
        using var pipeline=formats==DesktopVideoFormats.None ? null : new DesktopVideoPipeline(video,ct);
        pacing.SetCapture(gpu is not null);
        DesktopCapture? capture=null;
        var cursor=new byte[5];
        var priorCursor=new byte[5];
        int edge=0,next=1,previousEpoch=0;
        bool refreshing=false,paused=false;
        long lastChange=Stopwatch.GetTimestamp(),captureAt=0;
        try
        {
            long lastCapturedAt=0;
            while (!ct.IsCancellationRequested)
            {
                long started=Stopwatch.GetTimestamp();
                if (!DesktopInputTarget.IsInteractiveDesktop())
                {
                    if (!wire.SupportsRemoteAppWindows)
                        throw new IOException("Windows 已锁定或切换到安全桌面，共享已停止。");
                    if (!paused)
                    {
                        paused=true;
                        gpu?.Dispose();
                        gpu=null;
                        DesktopProtocol.Send(wire,DesktopMessage.DesktopPaused,id,[1]);
                    }
                    clock.Wait(80);
                    continue;
                }
                if (paused)
                {
                    gpu=draw is null ? DesktopDuplication.TryOpen(area) : null;
                    pacing.SetCapture(gpu is not null);
                    capture?.Refresh();
                    refreshing=true;
                    captureAt=0;
                    paused=false;
                    DesktopProtocol.Send(wire,DesktopMessage.DesktopPaused,id,[0]);
                }
                int epoch=pacing.DisplayEpoch;
                if ((epoch&1)!=0) { clock.Wait(20); continue; }
                if (epoch!=previousEpoch)
                {
                    previousEpoch=epoch;
                    refreshing=true;
                    capture?.Refresh();
                    captureAt=0;
                }
                int buffered=wire.BufferedBytes;
                var plan=pacing.Next(video.Available,buffered,pipeline is not { Busy:true } && pipeline is not { Preparing:true });
                if (started>=captureAt && buffered<96*1024)
                {
                    DesktopInputTarget.CursorPosition(area,cursor);
                    if (!cursor.AsSpan().SequenceEqual(priorCursor))
                    {
                        ct.ThrowIfCancellationRequested();
                        DesktopProtocol.Send(wire,DesktopMessage.Cursor,id,cursor);
                        cursor.CopyTo(priorCursor,0);
                        lastChange=started;
                    }
                }
                bool credit=pacing.CanCapture(plan,buffered);
                DrainPatches();
                if (credit && pipeline?.Take() is { } output)
                {
                    // Drain ordered video references before the new full image, without sampling their delay.
                    Send(output.Frame,output.Work,true,output.Warmup,
                        new DesktopVideoSample(DesktopVideoEncoder.Flag(output.Frame.Format),output.Trial,
                            Stopwatch.GetElapsedTime(output.CapturedAt).TotalMilliseconds),capturedAt:output.CapturedAt,stale:refreshing);
                    credit=pacing.CanCapture(plan,wire.BufferedBytes);
                }
                if (started>=captureAt && credit && (!refreshing || pipeline is not { Busy:true }))
                {
                    if (edge!=plan.Edge && pipeline is not { Busy:true })
                    {
                        capture?.Dispose();
                        capture=null;
                        capture=new(area,plan.Edge,formats!=DesktopVideoFormats.None,wire.RemoteScroll);
                        edge=plan.Edge;
                    }
                    if (edge==plan.Edge && capture is not null)
                    {
                        long before=Stopwatch.GetTimestamp();
                        DesktopCapture.FrameCost cost;
                        DesktopFrame? update;
                        if (draw is null)
                        {
                            try { update=capture.Capture(plan.MotionQuality,gpu,plan.Fps>60,out cost,pipeline,plan.Video); }
                            catch (IOException ex) when (wire.SupportsRemoteAppWindows &&
                                (!DesktopInputTarget.IsInteractiveDesktop() || ex.InnerException?.HResult==unchecked((int)0x887a0026)))
                            {
                                // Desktop duplication can lose access during the switch and report it
                                // after the user has already returned to the ordinary desktop.
                                gpu?.Dispose();
                                gpu=null;
                                pacing.SetCapture(false);
                                capture.Refresh();
                                refreshing=true;
                                continue;
                            }
                        }
                        else
                        {
                            draw(capture);
                            update=capture.EncodeCaptured(before,plan.MotionQuality,plan.Fps>60,out cost,pipeline,plan.Video);
                        }
                        if (update is { } frame)
                        {
                            refreshing=false;
                            lastCapturedAt=before;
                            Send(frame,Stopwatch.GetElapsedTime(before).TotalMilliseconds,cost.Motion,cost.Initial,capturedAt:before);
                            credit=pacing.CanCapture(plan,wire.BufferedBytes);
                            DrainPatches();
                        }
                    }
                    double interval=1000d/plan.Fps;
                    if (Stopwatch.GetElapsedTime(lastChange).TotalSeconds>2)
                        interval=Math.Max(gpu is null ? 50 : 24,interval);
                    captureAt=started+(long)(interval*Stopwatch.Frequency/1000d);
                }

                double left=(captureAt-Stopwatch.GetTimestamp())*1000d/Stopwatch.Frequency;
                clock.Wait(!credit ? 5 : pipeline is { Busy:true } ? Math.Clamp(left,refreshing ? 1 : 0,3) : Math.Max(0,left));

                void DrainPatches()
                {
                    while (credit && capture?.TakePending() is { } patch)
                    {
                        Send(patch,0,false,false,continuation:true,capturedAt:lastCapturedAt);
                        credit=pacing.CanCapture(plan,wire.BufferedBytes);
                    }
                }

                void Send(DesktopFrame frame,double work,bool motion,bool initial,DesktopVideoSample? observation=null,bool continuation=false,long capturedAt=0,bool stale=false)
                {
                    lastChange=started;
                    // The capture or encoder has already advanced its reference frame.
                    // Wait for byte credit rather than skipping a delta or video reference.
                    while (!pacing.CanSend(frame.Image.Length))
                    {
                        ct.ThrowIfCancellationRequested();
                        clock.Wait(4);
                    }
                    ct.ThrowIfCancellationRequested();
                    int sequence=next++;
                    pacing.Sent(sequence,frame.Image.Length,work,motion,initial,observation,continuation,stale ? epoch-1 : epoch);
                    frameSent?.Invoke(sequence,capturedAt);
                    SendFrame(frame,sequence,wire,id,ct);
                }
            }
        }
        finally { capture?.Dispose(); gpu?.Dispose(); }
    }
}

internal static class DesktopPresentation
{
    internal static void Acknowledge(DesktopTransport wire,Guid id,int sequence)
    {
        Span<byte> value=stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(value,sequence);
        DesktopProtocol.Send(wire,DesktopMessage.Presented,id,value);
    }
}
