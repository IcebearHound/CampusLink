using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;

namespace CampusLink.App;

// One full, independently decodable frame in flight. The normal desktop lane
// carries the picture only until the managed Moonlight window takes over.
internal sealed class StreamPreview(Rectangle screen)
{
    internal const int Edge=960;
    private const int Header=8;
    internal const int MaxJpeg=DesktopTransport.MessageLimit-DesktopProtocol.HeaderSize-Header;
    internal static readonly TimeSpan MaxAge=TimeSpan.FromSeconds(2);
    private readonly DesktopInputTarget input=new(screen);
    private volatile bool stopped;
    private int pending;
    private long sent;
    private long presented;

    internal static byte[] Packet(int sequence,DesktopRegion region,ReadOnlySpan<byte> jpeg)
    {
        var data=new byte[Header+jpeg.Length];
        BinaryPrimitives.WriteInt32LittleEndian(data,sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4),(ushort)region.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6),(ushort)region.Height);
        jpeg.CopyTo(data.AsSpan(Header));
        return data;
    }

    internal static DesktopFrame? Read(ReadOnlySpan<byte> body)
    {
        if (body.Length<=Header || body.Length>MaxJpeg+Header) return null;
        int sequence=BinaryPrimitives.ReadInt32LittleEndian(body);
        int width=BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
        int height=BinaryPrimitives.ReadUInt16LittleEndian(body[6..]);
        if (sequence<=0 || width is <1 or >Edge || height is <1 or >Edge ||
            !DesktopProtocol.IsBaselineJpeg(body[Header..],width,height)) return null;
        return new(sequence,new(width,height,0,0,width,height),body[Header..].ToArray());
    }

    internal void Run(DesktopTransport wire,Guid id,CancellationToken token)
    {
        using var capture=new DesktopCapture(screen,Edge);
        SendFrames(wire,id,token,sequence=>
        {
            if (!DesktopInputTarget.IsInteractiveDesktop() || DesktopInputTarget.IsSessionLocked()) return null;
            var packet=capture.StartupFrame(sequence);
            return DesktopInputTarget.IsInteractiveDesktop() ? packet : null;
        });
    }

    // This is the only worker. Input, acknowledgements and stopping are on
    // the host dispatcher. Publish the timestamp before the sequence number.
    internal void SendFrames(DesktopTransport wire,Guid id,CancellationToken token,Func<int,byte[]?> capture)
    {
        long started=Stopwatch.GetTimestamp(),lastSend=started;
        int sequence=0;
        while (!stopped && !token.IsCancellationRequested && Stopwatch.GetElapsedTime(started)<TimeSpan.FromSeconds(30))
        {
            if (Stopwatch.GetElapsedTime(lastSend)>MaxAge) break;
            if (Volatile.Read(ref pending)==0 && wire.BufferedBytes<16*1024)
            {
                var packet=capture(++sequence);
                if (packet is null || stopped || token.IsCancellationRequested) break;
                sent=lastSend=Stopwatch.GetTimestamp();
                Volatile.Write(ref pending,sequence);
                DesktopProtocol.Send(wire,DesktopMessage.StreamPreview,id,packet);
            }
            Thread.Sleep(125);
        }
        stopped=true;
    }

    internal void Presented(int sequence)
    {
        if (sequence<=0 || Volatile.Read(ref pending)!=sequence || stopped) return;
        presented=sent;
        Volatile.Write(ref pending,0);
    }

    internal bool HasFreshFrame=>!stopped && presented!=0 && Stopwatch.GetElapsedTime(presented)<=MaxAge;

    internal void Apply(DesktopInput action)
    {
        if (!HasFreshFrame || !DesktopInputTarget.IsInteractiveDesktop() || DesktopInputTarget.IsSessionLocked())
        { input.Release(); return; }
        input.Apply(action);
    }

    internal void Stop()
    {
        stopped=true;
        input.Release();
    }
}
