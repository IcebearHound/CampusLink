using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Drawing = System.Drawing;

namespace CampusLink.App;

/// <summary>A reusable top-down pixel surface. Only the bounding region of changed tiles is encoded.</summary>
internal sealed class DesktopCapture : IDisposable
{
    private readonly Drawing.Rectangle area;
    private readonly int width, height;
    private readonly IntPtr surface, dib, pixels, oldBitmap;
    private readonly Drawing.Bitmap bitmap;
    private readonly byte[] previous;
    private readonly MemoryStream encoded = new();
    private readonly EncoderParameters settings = new(1);
    private static readonly ImageCodecInfo Codec = ImageCodecInfo.GetImageEncoders().Single(c => c.FormatID == ImageFormat.Jpeg.Guid);
    private bool first = true;
    private long lastVideo,lastPreview;
    private const int Tile = 64;

    internal DesktopCapture(Drawing.Rectangle area,int edge,bool videoAligned=false)
    {
        this.area = area;
        double scale = Math.Min(1, Math.Min((double)edge / Math.Max(area.Width, area.Height),
            Math.Min((double)DesktopProtocol.MaxWidth / area.Width, (double)DesktopProtocol.MaxHeight / area.Height)));
        width = Math.Max(1,(int)Math.Round(area.Width * scale));
        height = Math.Max(1,(int)Math.Round(area.Height * scale));
        if (videoAligned && width>=16 && height>=16) { width&=~15; height&=~15; }
        previous = GC.AllocateUninitializedArray<byte>(width * height * 4);
        IntPtr screen = GetDC(IntPtr.Zero);
        try { surface = CreateCompatibleDC(screen); }
        finally { if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero,screen); }
        if (surface == IntPtr.Zero) throw Failure("无法初始化屏幕捕获");
        try
        {
            var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
            dib = CreateDIBSection(surface, ref info, 0, out pixels, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || pixels == IntPtr.Zero) throw Failure("无法分配屏幕画面");
            oldBitmap = SelectObject(surface,dib);
            if (oldBitmap == IntPtr.Zero || oldBitmap == new IntPtr(-1)) throw Failure("无法选择屏幕画面");
            SetStretchBltMode(surface,3); // COLORONCOLOR: avoid the costly HALFTONE GDI fallback when downsizing.
            bitmap = new Drawing.Bitmap(width,height,width * 4,PixelFormat.Format32bppRgb,pixels);
        }
        catch { ReleaseSurface(); throw; }
    }

    internal readonly record struct FrameCost(bool Motion,bool Initial);

    internal unsafe DesktopFrame? Capture(int sequence,int motionQuality,DesktopDuplication? gpu,bool highRefresh,out FrameCost cost,DesktopVideoPipeline? video=null,int bitrate=0,bool preferAv1=false)
    {
        cost=default;
        long started=Stopwatch.GetTimestamp();
        bool refine=lastVideo!=0 && Stopwatch.GetElapsedTime(lastVideo).TotalMilliseconds>=280;
        if (gpu is null) CopyGdi();
        else if (!gpu.Copy(pixels,width,height,first || refine)) return null;
        var current = new ReadOnlySpan<byte>((void*)pixels, previous.Length);
        int changed=0;
        var screen=new DesktopRegion(width,height,0,0,width,height);
        var region=first ? screen : DirtyRegion(previous,current,width,height,out changed);
        bool motion=changed>=width*height*.24;
        if ((motion || (!refine && lastVideo!=0 && region.Valid)) && video is { Available:true } &&
            (width&15)==0 && (height&15)==0 && video.Schedule(screen,current,bitrate,preferAv1,started))
        {
            if (motion) lastVideo=started;
            current.CopyTo(previous);
            return null;
        }
        if (video is { Busy:true }) return null;
        bool preview=video is { Preparing:true } && motion;
        if (preview)
        {
            if (lastPreview!=0 && Stopwatch.GetElapsedTime(lastPreview,started).TotalMilliseconds<85) return null;
            lastPreview=started;
        }
        if (refine)
        {
            region=screen;
            lastVideo=0;
        }
        if (!region.Valid) return null;
        cost=new(motion && !refine,first || refine || preview);
        DesktopPixels format=DesktopPixels.Jpeg;
        if (!motion && CompressDesktop(current,region,highRefresh))
        {
            format=DesktopPixels.LosslessBgr32;
        }
        else
        {
            using var crop = region.Full ? null : bitmap.Clone(
                new Drawing.Rectangle(region.X,region.Y,region.RegionWidth,region.RegionHeight),PixelFormat.Format32bppRgb);
            var image = crop ?? bitmap;
            Encode(image,preview ? Math.Min(motionQuality,68) : motion && !refine ? motionQuality : first ? 85 : 92);
            if (encoded.Length>DesktopProtocol.MaxImage) Encode(image,74);
            if (encoded.Length>DesktopProtocol.MaxImage) Encode(image,52);
            if (encoded.Length > DesktopProtocol.MaxImage) throw new IOException("画面细节过多，无法按当前画质发送。");
        }
        first = false;
        // The sender only captures after obtaining credit, so every captured delta is sent in order.
        if (region.Full) current.CopyTo(previous);
        else for (int row=region.Y;row<region.Y+region.RegionHeight;row++)
        {
            int offset=(row*width+region.X)*4, count=region.RegionWidth*4;
            current.Slice(offset,count).CopyTo(previous.AsSpan(offset,count));
        }
        return new(sequence,region,encoded.ToArray(),format);
    }

    private void CopyGdi()
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw Failure("无法读取当前桌面");
        try
        {
            const uint copy = 0x40cc0020; // SRCCOPY | CAPTUREBLT includes layered desktop windows.
            bool ok = width == area.Width && height == area.Height
                ? BitBlt(surface,0,0,width,height,screen,area.X,area.Y,copy)
                : StretchBlt(surface,0,0,width,height,screen,area.X,area.Y,area.Width,area.Height,copy);
            if (!ok) throw Failure("屏幕捕获已中断");
            GdiFlush();
        }
        finally { ReleaseDC(IntPtr.Zero,screen); }
    }

    // Flat colors and text compress well without chroma subsampling; use JPEG for photos and motion
    // with many color transitions. Reject a lossless result that would consume too much of the queue.
    private bool CompressDesktop(ReadOnlySpan<byte> bytes,DesktopRegion region,bool highRefresh)
    {
        var words=MemoryMarshal.Cast<byte,uint>(bytes);
        int same=0, tested=0;
        for (int y=region.Y; y<region.Y+region.RegionHeight; y+=17)
            for (int x=region.X+1;x<region.X+region.RegionWidth;x+=19)
            {
                int i=y*width+x;
                if (((words[i]^words[i-1]) & 0xffffff)==0) same++;
                tested++;
            }
        if (tested==0 || same*5<tested*4) return false;
        encoded.SetLength(0);
        using (var compressed=new ZLibStream(encoded,region.Full || highRefresh && region.RegionWidth*region.RegionHeight<=180_000 ? CompressionLevel.Fastest : CompressionLevel.Optimal,leaveOpen:true))
        {
            if (region.Full) compressed.Write(bytes);
            else for (int y=region.Y; y<region.Y+region.RegionHeight; y++)
                compressed.Write(bytes.Slice((y*width+region.X)*4,region.RegionWidth*4));
        }
        return encoded.Length is >= 13 and <= 256 * 1024;
    }

    private void Encode(Drawing.Bitmap image, int quality)
    {
        encoded.SetLength(0);
        using var parameter = new EncoderParameter(Encoder.Quality,(long)quality);
        settings.Param[0] = parameter;
        try { image.Save(encoded,Codec,settings); }
        finally { settings.Param[0] = null!; }
    }

    internal static DesktopRegion DirtyRegion(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, int width,int height,out int changed)
    {
        changed=0;
        if (previous.SequenceEqual(current)) return default;
        int left = width, top = height, right = 0, bottom = 0, stride = width * 4;
        for (int y = 0; y < height; y += Tile)
        {
            int rows = Math.Min(Tile,height-y);
            if (previous.Slice(y*stride,rows*stride).SequenceEqual(current.Slice(y*stride,rows*stride))) continue;
            for (int x = 0; x < width; x += Tile)
            {
                int columns = Math.Min(Tile,width-x);
                for (int row = y; row < y + rows; row++)
                {
                    int offset = row * stride + x * 4, count = columns * 4;
                    if (previous.Slice(offset,count).SequenceEqual(current.Slice(offset,count))) continue;
                    changed+=columns*rows;
                    left = Math.Min(left,x); top = Math.Min(top,y);
                    right = Math.Max(right,x+columns); bottom = Math.Max(bottom,y+rows);
                    break;
                }
            }
        }
        return new(width,height,left,top,right-left,bottom-top);
    }

    private static IOException Failure(string message) => new(message+"。",new Win32Exception(Marshal.GetLastWin32Error()));
    public void Dispose()
    {
        settings.Dispose();
        encoded.Dispose();
        bitmap.Dispose();
        ReleaseSurface();
    }

    private void ReleaseSurface()
    {
        if (oldBitmap != IntPtr.Zero && oldBitmap != new IntPtr(-1)) SelectObject(surface,oldBitmap);
        if (dib != IntPtr.Zero) DeleteObject(dib);
        DeleteDC(surface);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, BitCount;
        internal uint Compression, SizeImage;
        internal int XPels, YPels;
        internal uint Colors, ImportantColors;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr source, int sx, int sy, uint operation);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern bool StretchBlt(IntPtr dest, int x, int y, int w, int h, IntPtr source, int sx, int sy, int sw, int sh, uint operation);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
}
