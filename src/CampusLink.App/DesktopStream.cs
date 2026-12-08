using System.Buffers.Binary;
using System.Diagnostics;
using Drawing = System.Drawing;

namespace CampusLink.App;

internal sealed class DesktopStream
{
    private readonly DesktopPacing pacing=new();

    internal void Presented(int sequence) => pacing.Presented(sequence);

    internal void Run(Drawing.Rectangle area,DesktopTransport wire,Guid id,CancellationToken ct)
    {
        using var clock=new DesktopFrameClock(ct);
        using var gpu=DesktopDuplication.TryOpen(area);
        pacing.SetCapture(gpu is not null);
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
                var plan=pacing.Next();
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
                bool credit=pacing.CanCapture(plan,buffered);
                if (credit)
                {
                    if (capture is null || edge!=plan.Edge)
                    {
                        capture?.Dispose();
                        capture=null;
                        capture=new(area,plan.Edge);
                        edge=plan.Edge;
                    }
                    long beforeCapture=Stopwatch.GetTimestamp();
                    if (capture.Capture(next,plan.MotionQuality,gpu,plan.Fps>60,out var cost) is { } frame)
                    {
                        lastChange=started;
                        ct.ThrowIfCancellationRequested();
                        pacing.Sent(next++,frame.Image.Length,Stopwatch.GetElapsedTime(beforeCapture).TotalMilliseconds,cost.Motion,cost.Initial);
                        frame.Send(wire,id,ct);
                    }
                }
                double interval=credit ? 1000d/plan.Fps : 7;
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
