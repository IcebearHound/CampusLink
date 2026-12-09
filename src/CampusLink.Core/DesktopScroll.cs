using System.Buffers.Binary;
using System.IO.Compression;

namespace CampusLink.Core;

/// <summary>One vertical copy from the last presented picture, followed by exact pixel patches.</summary>
public sealed class DesktopScroll
{
    public const int HeaderSize=3, MaxPatches=3, MaxPatchPixels=524_288;
    private const int PatchHeader=12;
    public readonly record struct Patch(DesktopRegion Region,byte[] Pixels);

    private DesktopScroll(DesktopRegion target,int sourceY,Patch[] patches)
    { Target=target; SourceY=sourceY; Patches=patches; }

    public DesktopRegion Target { get; }
    public int SourceY { get; }
    public IReadOnlyList<Patch> Patches { get; }

    public static byte[] Encode(int sourceY,ReadOnlySpan<DesktopRegion> patches,ReadOnlySpan<byte> current,int stride)
    {
        if (patches.Length>MaxPatches) throw Invalid();
        using var output=new MemoryStream();
        Span<byte> header=stackalloc byte[PatchHeader];
        Put(header,sourceY);
        header[2]=(byte)patches.Length;
        output.Write(header[..HeaderSize]);
        foreach (var patch in patches)
        {
            Put(header,patch.X); Put(header[2..],patch.Y);
            Put(header[4..],patch.RegionWidth); Put(header[6..],patch.RegionHeight);
            output.Write(header);
            long start=output.Position;
            using (var compressed=new ZLibStream(output,CompressionLevel.Fastest,true))
                for (int y=patch.Y;y<patch.Y+patch.RegionHeight;y++)
                    compressed.Write(current.Slice(y*stride+patch.X*4,patch.RegionWidth*4));
            long end=output.Position;
            BinaryPrimitives.WriteInt32LittleEndian(header,(int)(end-start));
            output.Position=start-4;
            output.Write(header[..4]);
            output.Position=end;
        }
        return output.ToArray();
    }

    public static DesktopScroll Decode(DesktopFrame frame)
    {
        var target=frame.Region;
        var bytes=frame.Image.AsSpan();
        if (frame.Format!=DesktopPixels.Scroll || !target.Valid || bytes.Length<HeaderSize) throw Invalid();
        int sourceY=Get(bytes),count=bytes[2],offset=HeaderSize,pixels=0;
        if (sourceY==target.Y || sourceY>target.Height-target.RegionHeight || count>MaxPatches) throw Invalid();
        var patches=new Patch[count];
        for (int i=0;i<count;i++)
        {
            if (bytes.Length-offset<PatchHeader) throw Invalid();
            var header=bytes[offset..];
            var box=new DesktopRegion(target.Width,target.Height,Get(header),Get(header[2..]),Get(header[4..]),Get(header[6..]));
            int length=BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            offset+=PatchHeader;
            if (!box.Valid || length<=0 || length>bytes.Length-offset) throw Invalid();
            int area=box.RegionWidth*box.RegionHeight;
            pixels+=area;
            if (pixels>MaxPatchPixels) throw Invalid();
            var raw=GC.AllocateUninitializedArray<byte>(area*4);
            using var payload=new MemoryStream(frame.Image,offset,length,writable:false);
            using var compressed=new ZLibStream(payload,CompressionMode.Decompress);
            compressed.ReadExactly(raw);
            if (compressed.ReadByte()!=-1) throw Invalid();
            patches[i]=new(box,raw);
            offset+=length;
        }
        if (offset!=bytes.Length) throw Invalid();
        return new(target,sourceY,patches);
    }

    public void Apply(Span<byte> image,int stride)
    {
        Copy(image,stride,Target,SourceY);
        foreach (var patch in Patches)
        {
            var box=patch.Region;
            int rowBytes=box.RegionWidth*4;
            for (int row=0;row<box.RegionHeight;row++)
                patch.Pixels.AsSpan(row*rowBytes,rowBytes).CopyTo(image.Slice((box.Y+row)*stride+box.X*4,rowBytes));
        }
    }

    public static void Copy(Span<byte> image,int stride,DesktopRegion target,int sourceY)
    {
        int end=target.RegionHeight,step=1,row=0;
        if (target.Y>sourceY) { row=end-1; end=-1; step=-1; }
        for (;row!=end;row+=step)
        {
            int x=target.X*4,width=target.RegionWidth*4;
            image.Slice((sourceY+row)*stride+x,width).CopyTo(image.Slice((target.Y+row)*stride+x,width));
        }
    }

    private static ushort Get(ReadOnlySpan<byte> bytes)=>BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static void Put(Span<byte> bytes,int value)=>BinaryPrimitives.WriteUInt16LittleEndian(bytes,(ushort)value);
    private static IOException Invalid()=>new("收到无效的滚动区域。");
}
