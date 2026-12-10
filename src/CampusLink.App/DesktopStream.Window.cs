using System.Diagnostics;
using System.Runtime.InteropServices;
using Drawing=System.Drawing;

namespace CampusLink.App;

internal sealed partial class DesktopStream
{
    internal sealed record WindowSurface(RemoteAppWindows.Target Target,Drawing.Size Size);
    internal volatile WindowSurface? AppSurface;

    internal void RunWindow(RemoteAppWindows.Target target,DesktopTransport wire,Guid id,CancellationToken ct,
        Drawing.Rectangle? area=null,Func<bool>? activeApp=null,bool control=false)
    {
        using var clock=new DesktopFrameClock(ct);
        pacing.SetCapture(true);
        RemoteAppCapture? app=null;
        RemoteAppWindows.Target? captured=null, systemPrompt=null;
        DesktopCapture? capture=null;
        Drawing.Size sourceSize=default;
        int next=1,edge=0,previousEpoch=0,pauseReason=-1;
        nint lastForeground=0,failedPopup=0;
        bool wasActive=false,includesSecondary=false;
        long waitingSince=0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!target.Exists) throw new IOException("应用窗口已关闭。");
                if (!DesktopInputTarget.IsInteractiveDesktop())
                {
                    if (activeApp is null) throw new IOException("Windows 已切换到安全桌面。");
                    Pause(1);
                    continue;
                }
                if (!target.Available) { Pause(0); continue; }
                if (!target.OnScreen(area)) { Pause(3); continue; }

                nint foreground=RemoteAppWindows.Foreground;
                bool active=activeApp?.Invoke()==true;
                if (foreground!=lastForeground || active!=wasActive)
                {
                    lastForeground=foreground;
                    wasActive=active;
                    systemPrompt=active ? RemoteAppWindows.SystemPrompt(foreground) : null;
                    failedPopup=0;
                }
                var popup=activeApp is null ? null : (active ? systemPrompt : null) ?? target.ActivePopup(foreground);
                if (popup is not null && (!popup.Available || !popup.OnScreen(area) || popup.Handle==failedPopup))
                { Pause(2); continue; }
                if (popup is null && active && foreground!=target.Handle && RemoteAppWindows.IsFullscreenPopup(foreground,area))
                { Pause(2); continue; }
                var surface=popup ?? target;
                // The optional compositor pass is only used inside an already authorized desktop.
                // Standalone app sharing stays on individual, explicitly selected capture items.
                bool secondary=area is not null && control && active && OperatingSystem.IsWindowsVersionAtLeast(10,0,26100) &&
                    RemoteAppWindows.CanIncludeSecondaryWindows(surface);
                int epoch=pacing.DisplayEpoch;
                if ((epoch&1)!=0) { clock.Wait(50); continue; }
                if (app is null || captured?.Handle!=surface.Handle || previousEpoch!=epoch || app.Closed || secondary!=includesSecondary)
                {
                    previousEpoch=epoch;
                    pauseReason=-1;
                    Reset();
                    includesSecondary=secondary;
                    try { app=new RemoteAppCapture(surface,secondary); }
                    catch (Exception ex) when (popup is not null && ex is IOException or ExternalException or SharpGen.Runtime.SharpGenException)
                    {
                        failedPopup=surface.Handle;
                        Pause(2);
                        continue;
                    }
                    captured=surface;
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
                if (frame is not null && app.Available && target.Available && surface.OnScreen(area) &&
                    DesktopInputTarget.IsInteractiveDesktop() && (!secondary || RemoteAppWindows.CanIncludeSecondaryWindows(surface)))
                {
                    waitingSince=0;
                    int width=frame.ContentSize.Width,height=frame.ContentSize.Height;
                    var crop=control ? new(0,0,width,height) : RemoteAppWindows.ClientCrop(surface.Handle,width,height);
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
                    {
                        AppSurface=new(surface,new(width,height));
                        Send(update,cost,continuation:false);
                    }
                }
                else if (waitingSince!=0 && Stopwatch.GetElapsedTime(waitingSince)>TimeSpan.FromSeconds(8))
                {
                    if (popup is null) throw new IOException("Windows 没有返回应用画面。");
                    failedPopup=surface.Handle;
                    Pause(2);
                    continue;
                }

                int maxFps=activeApp is null || active ? 60 : 30;
                clock.Wait(Math.Max(1,1000d/Math.Min(maxFps,plan.Fps)-Stopwatch.GetElapsedTime(started).TotalMilliseconds));

                void Send(DesktopFrame frame,DesktopCapture.FrameCost cost,bool continuation)
                {
                    // A captured delta has already advanced the backing frame. Preserve it and wait for credit.
                    while (!pacing.CanSend(frame.Image.Length)) clock.Wait(4);
                    ct.ThrowIfCancellationRequested();
                    int sequence=next++;
                    pacing.Sent(sequence,frame.Image.Length,continuation ? 0 : Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                        cost.Motion,cost.Initial,continuation:continuation,frameEpoch:epoch);
                    SendFrame(frame,sequence,wire,id,ct);
                }
            }
        }
        finally { Reset(); }

        void Pause(byte reason)
        {
            if (pauseReason!=reason)
            {
                Reset();
                DesktopProtocol.Send(wire,DesktopMessage.AppPaused,id,activeApp is null ? [] : [reason]);
                pauseReason=reason;
            }
            clock.Wait(80);
        }

        void Reset()
        {
            AppSurface=null;
            app?.Dispose();
            app=null;
            capture?.Dispose();
            capture=null;
        }
    }
}
