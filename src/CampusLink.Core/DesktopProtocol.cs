using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace CampusLink.Core;

public enum DesktopMessage : byte { Request = 1, Accept, Decline, End, Pulse, Frame, Pixels, Presented, Input, Cursor, InputText, Probe, ProbeReply, Features, WorkspaceList, WorkspaceEntries, WorkspaceGet, VideoFallback, RequestReceived, ViewerDisplay, StreamRequest, StreamReady, StreamPaired, StreamPin, AppRequest, AppCatalog, AppPick, AppStarted, AppPaused, AppUnavailable, StreamMetrics, StreamSourceSize, LinkCheck, LinkCheckReply }
public enum DesktopPixels : byte { Jpeg, LosslessBgr32, H264, Av1, Hevc, Scroll }

[Flags]
public enum DesktopVideoFormats : byte { None=0,H264=1,Av1=2,Hevc=4,All=H264|Av1|Hevc }

public enum DesktopInputKind : byte { Move, MouseDown, MouseUp, Wheel, KeyDown, KeyUp, ReleaseAll }

public readonly record struct DesktopInput(DesktopInputKind Kind, ushort X = 0, ushort Y = 0, int Detail = 0)
{
    public byte[] Encode()
    {
        var bytes = new byte[9];
        bytes[0] = (byte)Kind;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(1), X);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(3), Y);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(5), Detail);
        return bytes;
    }

    public static bool TryRead(ReadOnlySpan<byte> bytes, out DesktopInput input)
    {
        input = default;
        if (bytes.Length != 9) return false;
        var kind = (DesktopInputKind)bytes[0];
        int detail = BinaryPrimitives.ReadInt32LittleEndian(bytes[5..]);
        if (!(kind switch
        {
            DesktopInputKind.Move or DesktopInputKind.ReleaseAll => detail == 0,
            DesktopInputKind.MouseDown or DesktopInputKind.MouseUp => detail is >= 1 and <= 5,
            DesktopInputKind.Wheel => detail is >= -1200 and <= 1200 and not 0,
            DesktopInputKind.KeyDown or DesktopInputKind.KeyUp => detail is > 0 and <= 254,
            _ => false
        })) return false;
        input = new(kind, BinaryPrimitives.ReadUInt16LittleEndian(bytes[1..]), BinaryPrimitives.ReadUInt16LittleEndian(bytes[3..]), detail);
        return true;
    }
}

public static class DesktopProtocol
{
    public const int HeaderSize = 17, MaxWidth = 2560, MaxHeight = 1600, MaxImage = 1536 * 1024;
    public static void Send(DesktopTransport wire, DesktopMessage type, Guid session, ReadOnlySpan<byte> body = default)
    {
        int size=HeaderSize+body.Length;
        byte[]? borrowed=null;
        Span<byte> packet=size<=256 ? stackalloc byte[size] : (borrowed=ArrayPool<byte>.Shared.Rent(size)).AsSpan(0,size);
        try
        {
            packet[0]=(byte)type;
            session.TryWriteBytes(packet.Slice(1,16));
            body.CopyTo(packet[HeaderSize..]);
            wire.Send(packet);
        }
        finally
        {
            if (borrowed is not null) ArrayPool<byte>.Shared.Return(borrowed);
        }
    }

    public static bool TryRead(ReadOnlySpan<byte> packet, out DesktopMessage kind, out Guid session)
    {
        kind = 0;
        session = default;
        if (packet.Length < HeaderSize || packet[0] is < (byte)DesktopMessage.Request or > (byte)DesktopMessage.LinkCheckReply) return false;
        kind = (DesktopMessage)packet[0];
        session = new Guid(packet.Slice(1,16));
        return session != Guid.Empty;
    }

    // Check dimensions before calling a system image decoder on data received from the network.
    // The sender uses baseline JPEG; progressive, abbreviated and oversized images are not part of v1.
    public static bool IsBaselineJpeg(ReadOnlySpan<byte> jpeg, int width, int height)
    {
        if (jpeg.Length < 13 || jpeg[0] != 0xff || jpeg[1] != 0xd8 ||
            jpeg[^2] != 0xff || jpeg[^1] != 0xd9) return false;
        int offset = 2;
        while (offset + 4 <= jpeg.Length && jpeg[offset] == 0xff)
        {
            byte marker = jpeg[offset + 1];
            if (marker == 0xff) { offset++; continue; }
            int size = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset+2)..]);
            if (size < 2 || offset + 2 + size > jpeg.Length) return false;
            if (marker == 0xc0)
                return size >= 8 && jpeg[offset+4] == 8 &&
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset+5)..]) == height &&
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset+7)..]) == width;
            if (marker is 0xc1 or 0xc2 or 0xc3 or >= 0xc5 and <= 0xcf and not 0xc8 and not 0xcc or 0xda) return false;
            offset += 2 + size;
        }
        return false;
    }
}

public readonly record struct DesktopRegion(int Width, int Height, int X, int Y, int RegionWidth, int RegionHeight)
{
    public bool Full => X == 0 && Y == 0 && RegionWidth == Width && RegionHeight == Height;
    public bool Valid => Width is > 0 and <= DesktopProtocol.MaxWidth && Height is > 0 and <= DesktopProtocol.MaxHeight &&
        X >= 0 && Y >= 0 && RegionWidth > 0 && RegionHeight > 0 && X <= Width - RegionWidth && Y <= Height - RegionHeight;
}

public sealed record DesktopFrame(int Sequence, DesktopRegion Region, byte[] Image, DesktopPixels Format = DesktopPixels.Jpeg)
{
    public void DecodeLossless(Span<byte> pixels)
    {
        if (Format != DesktopPixels.LosslessBgr32 || !Region.Valid || pixels.Length != Region.RegionWidth*Region.RegionHeight*4)
            throw new IOException("无效的无损画面格式。");
        using var source = new MemoryStream(Image,false);
        using var compressed = new ZLibStream(source,CompressionMode.Decompress);
        compressed.ReadExactly(pixels);
        if (compressed.ReadByte() != -1) throw new IOException("无损画面超出区域大小。");
    }
    public void Send(DesktopTransport wire, Guid session, CancellationToken ct = default)
    {
        int minimum=Format==DesktopPixels.Scroll ? DesktopScroll.HeaderSize : 13;
        if (Sequence < 1 || !Region.Valid || Image.Length<minimum || Image.Length>DesktopProtocol.MaxImage) throw new IOException("远程桌面帧超出限制。");
        Span<byte> header = stackalloc byte[21];
        header[20] = (byte)Format;
        BinaryPrimitives.WriteInt32LittleEndian(header, Sequence);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], Image.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], (ushort)Region.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(header[10..], (ushort)Region.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], (ushort)Region.X);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], (ushort)Region.Y);
        BinaryPrimitives.WriteUInt16LittleEndian(header[16..], (ushort)Region.RegionWidth);
        BinaryPrimitives.WriteUInt16LittleEndian(header[18..], (ushort)Region.RegionHeight);
        wire.WaitForFrameSpace(DesktopProtocol.HeaderSize+header.Length,ct);
        DesktopProtocol.Send(wire, DesktopMessage.Frame, session, header);
        for (int offset = 0; offset < Image.Length;)
        {
            int size = Math.Min(DesktopTransport.MessageLimit - DesktopProtocol.HeaderSize, Image.Length - offset);
            wire.WaitForFrameSpace(DesktopProtocol.HeaderSize+size,ct);
            DesktopProtocol.Send(wire, DesktopMessage.Pixels, session, Image.AsSpan(offset, size));
            offset += size;
        }
    }
}

/// <summary>One validated image at a time. Deltas require a previous complete frame of the same size.</summary>
public sealed class DesktopFrameReader
{
    private DesktopFrame? pending;
    private int offset, sequence, width, height;

    public void Start(ReadOnlySpan<byte> header)
    {
        if (pending is not null || header.Length != 21 || header[20] > (byte)DesktopPixels.Scroll) throw Invalid();
        var format=(DesktopPixels)header[20];
        int next = BinaryPrimitives.ReadInt32LittleEndian(header);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        var region = new DesktopRegion(
            BinaryPrimitives.ReadUInt16LittleEndian(header[8..]), BinaryPrimitives.ReadUInt16LittleEndian(header[10..]),
            BinaryPrimitives.ReadUInt16LittleEndian(header[12..]), BinaryPrimitives.ReadUInt16LittleEndian(header[14..]),
            BinaryPrimitives.ReadUInt16LittleEndian(header[16..]), BinaryPrimitives.ReadUInt16LittleEndian(header[18..]));
        int minimum=format==DesktopPixels.Scroll ? DesktopScroll.HeaderSize : 13;
        if (next < 1 || next != sequence + 1 || length<minimum || length>DesktopProtocol.MaxImage || !region.Valid ||
            (format is DesktopPixels.H264 or DesktopPixels.Av1 or DesktopPixels.Hevc) && (!region.Full || (region.Width&15)!=0 || (region.Height&15)!=0) ||
            (format==DesktopPixels.Scroll || !region.Full) && (region.Width != width || region.Height != height)) throw Invalid();
        pending = new(next,region,GC.AllocateUninitializedArray<byte>(length),format);
        offset = 0;
    }

    public DesktopFrame? Read(ReadOnlySpan<byte> bytes)
    {
        if (pending is not { } frame || bytes.IsEmpty || bytes.Length > frame.Image.Length - offset) throw Invalid();
        bytes.CopyTo(frame.Image.AsSpan(offset));
        offset += bytes.Length;
        if (offset != frame.Image.Length) return null;
        if (frame.Format == DesktopPixels.Jpeg && !DesktopProtocol.IsBaselineJpeg(frame.Image, frame.Region.RegionWidth, frame.Region.RegionHeight)) throw Invalid();
        pending = null;
        sequence = frame.Sequence;
        width = frame.Region.Width;
        height = frame.Region.Height;
        return frame;
    }

    private static IOException Invalid() => new("收到无效的远程桌面画面。");
}
