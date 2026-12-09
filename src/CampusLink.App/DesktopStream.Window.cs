using System.Diagnostics;
using Drawing=System.Drawing;

namespace CampusLink.App;

internal sealed partial class DesktopStream
{
    internal void RunWindow(RemoteAppWindows.Target target,DesktopTransport wire,Guid id,CancellationToken ct)
    {
        using var clock=new DesktopFrameClock(ct);
        if (!DesktopInputTarget.IsInteractiveDesktop()) throw new IOException("当前 Windows 会话无法共享应用。");
        using var app=new RemoteAppCapture(target);
        pacing.SetCapture(true);
        DesktopCapture? capture=null;
        Drawing.Size sourceSize=default;
        int next=1,edge=0,previousEpoch=0;
        bool paused=false;
        long waitingSince=Stopwatch.GetTimestamp();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!DesktopInputTarget.IsInteractiveDesktop() || app.Closed) throw new IOException("应用窗口已关闭。");
                if (!app.Available)
                {
                    if (!paused)
                    {
                        DesktopProtocol.Send(wire,DesktopMessage.AppPaused,id);
                        paused=true;
                    }
                    clock.Wait(80);
                    continue;
                }
                int epoch=pacing.DisplayEpoch;
                if ((epoch&1)!=0) { clock.Wait(50); continue; }
                if (paused || previousEpoch!=epoch)
                {
                    previousEpoch=epoch;
                    paused=false;
                    app.ResetFrames();
                    capture?.Refresh();
                    waitingSince=Stopwatch.GetTimestamp();
                }
                var plan=pacing.Next(DesktopVideoFormats.None,wire.BufferedBytes);
                if (!pacing.CanCapture(plan,wire.BufferedBytes)) { clock.Wait(8); continue; }
                long started=Stopwatch.GetTimestamp();
                while (capture?.TakePending() is { } patch)
                {
                    Send(patch,default,continuation:true);
                    if (!pacing.CanCapture(plan,wire.BufferedBytes)) break;
                }
                if (!pacing.CanCapture(plan,wire.BufferedBytes)) { clock.Wait(8); continue; }

                using var frame=app.Take();
                if (frame is not null && app.Available)
                {
                    waitingSince=0;
                                        var crop=RemoteAppWindows.ClientCrop(target.Handle,frame.ContentSize.Width,frame.ContentSize.Height);
                    var size=crop.Size;
                    if (capture is null || size!=sourceSize || edge!=plan.Edge)
                    {
                        capture?.Dispose();
                        capture=null;
                        capture=new(new Drawing.Rectangle(Drawing.Point.Empty,size),plan.Edge,scrolling:wire.RemoteScroll);
                        sourceSize=size;
                        edge=plan.Edge;
                    }
                    app.Copy(frame,crop,capture);
                    if (capture.EncodeCaptured(started,plan.MotionQuality,false,out var cost) is { } update)
                        Send(update,cost,continuation:false);
                }
                else if (waitingSince!=0 && Stopwatch.GetElapsedTime(waitingSince)>TimeSpan.FromSeconds(8))
                    throw new IOException("Windows 没有返回应用画面。");

                clock.Wait(Math.Max(1,1000d/Math.Min(60,plan.Fps)-Stopwatch.GetElapsedTime(started).TotalMilliseconds));

                void Send(DesktopFrame frame,DesktopCapture.FrameCost cost,bool continuation)
                {
                    // A captured delta has already advanced the backing frame. Preserve it and wait for credit.
                    while (!pacing.CanSend(frame.Image.Length)) clock.Wait(4);
                    ct.ThrowIfCancellationRequested();
                    int sequence=next++;
                    pacing.Sent(sequence,frame.Image.Length,continuation ? 0 : Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                        cost.Motion,cost.Initial,continuation:continuation,frameEpoch:epoch);
                    (frame with { Sequence=sequence }).Send(wire,id,ct);
                }
            }
        }
        finally { capture?.Dispose(); }
    }
}
