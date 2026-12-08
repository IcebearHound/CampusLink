using System.Buffers.Binary;
using System.Diagnostics;
using Drawing = System.Drawing;

namespace CampusLink.App;

internal sealed class DesktopStream
{
    internal readonly record struct Profile(int Edge, int Quality, int Interval);
    private static readonly Profile[] Profiles = [new(960,73,66),new(1280,82,42),new(1920,88,33),new(2560,92,33)];
    private readonly Queue<(int Sequence,long At)> pending = [];
    private readonly object gate = new();
    private int tier = 3, good, bad;
    private long lastAdjustment = Stopwatch.GetTimestamp();
    private double roundTrip;

    private Profile Current { get { lock (gate) return Profiles[tier]; } }

    // Acknowledge only frames actually painted by the viewer. At most two are ever in flight.
    internal void Presented(int sequence)
    {
        lock (gate)
        {
            if (!pending.TryPeek(out var oldest) || oldest.Sequence != sequence)
                throw new IOException("远程桌面帧确认顺序无效。");
            pending.Dequeue();
            double elapsed = Stopwatch.GetElapsedTime(oldest.At).TotalMilliseconds;
            roundTrip = roundTrip == 0 ? elapsed : .82*roundTrip + .18*elapsed;
            good = roundTrip < 65 ? good+1 : 0;
            bad = roundTrip > 145 ? bad+1 : 0;
            if (bad >= 4) Adjust(-1);
            else if (good >= 45) Adjust(1);
        }
    }

    private bool Credit(int buffered)
    {
        lock (gate)
        {
            if (pending.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest.At).TotalMilliseconds > 230) Adjust(-1);
            return pending.Count < 2 && buffered < 128 * 1024;
        }
    }

    private void Adjust(int direction)
    {
        if (Stopwatch.GetElapsedTime(lastAdjustment) < TimeSpan.FromMilliseconds(direction < 0 ? 850 : 3000)) return;
        tier = Math.Clamp(tier+direction,0,Profiles.Length-1);
        good = bad = 0;
        lastAdjustment = Stopwatch.GetTimestamp();
    }

    internal void Run(Drawing.Rectangle area,DesktopTransport wire,Guid id,CancellationToken ct)
    {
        using var clock=new DesktopFrameClock(ct);
        using var gpu=DesktopDuplication.TryOpen(area);
        DesktopCapture? capture = null;
        var cursor = new byte[5];
        var priorCursor = new byte[5];
        int edge=0, next=1, unchanged=0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                long started=Stopwatch.GetTimestamp();
                var profile=Current;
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
                    }
                }
                if (Credit(buffered))
                {
                    if (capture is null || edge!=profile.Edge)
                    {
                        capture?.Dispose();
                        capture=null;
                        capture=new(area,profile.Edge);
                        edge=profile.Edge;
                    }
                    if (capture.Capture(next,profile.Quality,gpu) is { } frame)
                    {
                        unchanged=0;
                        ct.ThrowIfCancellationRequested();
                        lock (gate) pending.Enqueue((next++,Stopwatch.GetTimestamp()));
                        frame.Send(wire,id,ct);
                    }
                    else unchanged++;
                }
                var interval = unchanged > 180 ? Math.Max(50,profile.Interval) : profile.Interval;
                double left = interval-Stopwatch.GetElapsedTime(started).TotalMilliseconds;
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
