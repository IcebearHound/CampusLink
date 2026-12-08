using System.Buffers.Binary;
using System.Diagnostics;
using Drawing = System.Drawing;

namespace CampusLink.App;

internal sealed class DesktopStream
{
    private readonly record struct Profile(int Edge,int Quality,int Fps);
    private static readonly Profile[] Profiles = [new(960,73,15),new(1280,82,24),new(1920,88,30),new(2560,92,60),new(2560,92,120)];
    private readonly Queue<(int Sequence,long At,int Bytes)> pending = [];
    private readonly object gate = new();
    private int tier=3, ceiling=3, good, bad, pendingBytes;
    private long lastAdjustment=Stopwatch.GetTimestamp();
    private double roundTrip, captureTime;

    private Profile Current { get { lock (gate) return Profiles[tier]; } }

    // An acknowledgement means the decoder and WPF surface both consumed the update.
    // Bound bytes as well as frame count: four small deltas need less bandwidth than one busy desktop image.
    internal void Presented(int sequence)
    {
        lock (gate)
        {
            if (!pending.TryPeek(out var oldest) || oldest.Sequence != sequence)
                throw new IOException("远程桌面帧确认顺序无效。");
            pending.Dequeue();
            pendingBytes-=oldest.Bytes;
            double elapsed=Stopwatch.GetElapsedTime(oldest.At).TotalMilliseconds;
            roundTrip=roundTrip==0 ? elapsed : .85*roundTrip+.15*elapsed;
            bool highRefresh=tier==Profiles.Length-1;
            bool readyForFastFrames=roundTrip<30 && captureTime<8.3;
            good=(tier<3 ? roundTrip<65 : readyForFastFrames) ? good+1 : 0;
            bad=(roundTrip>145 || highRefresh && (roundTrip>57 || captureTime>14)) ? bad+1 : 0;
            if (bad>=5) Adjust(-1);
            else if (good>=36) Adjust(1);
        }
    }

    private bool Credit(int buffered,Profile profile)
    {
        lock (gate)
        {
            if (pending.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest.At).TotalMilliseconds > 230) Adjust(-1);
            int window=profile.Fps>60 ? 4 : profile.Fps>30 ? 3 : 2;
            return pending.Count<window && pendingBytes<320*1024 && buffered<128*1024;
        }
    }

    private void Adjust(int direction)
    {
        if (Stopwatch.GetElapsedTime(lastAdjustment)<TimeSpan.FromMilliseconds(direction<0 ? 850 : 1800)) return;
        tier=Math.Clamp(tier+direction,0,ceiling);
        good = bad = 0;
        lastAdjustment = Stopwatch.GetTimestamp();
    }

    internal void Run(Drawing.Rectangle area,DesktopTransport wire,Guid id,CancellationToken ct)
    {
        using var clock=new DesktopFrameClock(ct);
        using var gpu=DesktopDuplication.TryOpen(area);
        lock (gate) ceiling=gpu is null ? 3 : Profiles.Length-1;
        DesktopCapture? capture = null;
        var cursor = new byte[5];
        var priorCursor = new byte[5];
        int edge=0, next=1;
        long lastChange=Stopwatch.GetTimestamp();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                long started=Stopwatch.GetTimestamp();
                var profile=Current;
                if (gpu is null && profile.Fps>30) profile=profile with { Fps=30 };
                if (!DesktopInputTarget.IsInteractiveDesktop()) throw new IOException("Windows 已锁定或切换到安全桌面，共享已停止。");
                var buffered=wire.BufferedBytes;
                if (buffered < 96 * 1024)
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
                if (Credit(buffered,profile))
                {
                    if (capture is null || edge!=profile.Edge)
                    {
                        capture?.Dispose();
                        capture=null;
                        capture=new(area,profile.Edge);
                        edge=profile.Edge;
                    }
                    long beforeCapture=Stopwatch.GetTimestamp();
                    if (capture.Capture(next,profile.Quality,gpu,profile.Fps>60) is { } frame)
                    {
                        lastChange=started;
                        ct.ThrowIfCancellationRequested();
                        lock (gate)
                        {
                            double elapsed=Stopwatch.GetElapsedTime(beforeCapture).TotalMilliseconds;
                            captureTime=captureTime==0 ? elapsed : .9*captureTime+.1*elapsed;
                            pending.Enqueue((next++,Stopwatch.GetTimestamp(),frame.Image.Length));
                            pendingBytes+=frame.Image.Length;
                        }
                        frame.Send(wire,id,ct);
                    }
                }
                double interval=1000d/profile.Fps;
                if (Stopwatch.GetElapsedTime(lastChange).TotalSeconds>2)
                    interval=Math.Max(gpu is null ? 50 : 24,interval);
                double left=interval-Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                clock.Wait(left);
            }
        }
        finally { capture?.Dispose(); }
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
