using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Drawing = System.Drawing;

namespace CampusLink.App;

/// <summary>A reusable top-down pixel surface. Distant changes can be sent as separate image regions.</summary>
internal sealed class DesktopCapture : IDisposable
{
    private readonly Drawing.Rectangle area;
    private readonly int width, height;
    private readonly IntPtr surface, dib, pixels, oldBitmap;
    private readonly Drawing.Bitmap bitmap;
    private readonly byte[] previous;
    private readonly DesktopDamage damage;
    private readonly bool scrolling;
    private DesktopRegion exactBase;
    private byte[]? scrolled;
    private readonly Queue<DesktopFrame> pending=new(DesktopDamage.MaxRegions-1);
    private readonly MemoryStream encoded = new();
    private readonly EncoderParameters settings = new(1);
    private static readonly ImageCodecInfo Codec = ImageCodecInfo.GetImageEncoders().Single(c => c.FormatID == ImageFormat.Jpeg.Guid);
    private bool first = true;
    private long lastVideo,lastPreview;

    internal DesktopCapture(Drawing.Rectangle area,int edge,bool videoAligned=false,bool scrolling=false)
    {
        this.area = area;
        this.scrolling=scrolling;
        double scale = Math.Min(1, Math.Min((double)edge / Math.Max(area.Width, area.Height),
            Math.Min((double)DesktopProtocol.MaxWidth / area.Width, (double)DesktopProtocol.MaxHeight / area.Height)));
        width = Math.Max(1,(int)Math.Round(area.Width * scale));
        height = Math.Max(1,(int)Math.Round(area.Height * scale));
        if (videoAligned && width>=16 && height>=16) { width&=~15; height&=~15; }
        previous = GC.AllocateUninitializedArray<byte>(width * height * 4);
        damage=new(width,height);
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

    internal void Refresh()
    {
        // The next capture must establish a new full baseline, even on an unchanged desktop.
        first=true;
        exactBase=default;
        pending.Clear();
        lastVideo=lastPreview=0;
    }

    internal bool HasPending=>pending.Count!=0;
    internal DesktopFrame? TakePending()=>pending.TryDequeue(out var frame) ? frame : null;
    internal unsafe Span<byte> Pixels=>new((void*)pixels,previous.Length);
    internal DesktopRegion Screen=>new(width,height,0,0,width,height);

    // Temporary startup frames have no delta dependencies. Never queue fragments
    // ahead of the control messages that start the full-quality stream.
    internal byte[]? StartupFrame(int sequence)
    {
        CopyGdi();
        return EncodeStartupFrame(sequence);
    }

    internal byte[]? EncodeStartupFrame(int sequence)
    {
        for (int quality=64;quality>=8;quality/=2)
        {
            Encode(bitmap,quality);
            if (encoded.Length<=StreamPreview.MaxJpeg)
                return StreamPreview.Packet(sequence,Screen,encoded.GetBuffer().AsSpan(0,(int)encoded.Length));
        }
        return null;
    }

    internal DesktopFrame? Capture(int motionQuality,DesktopDuplication? gpu,bool highRefresh,out FrameCost cost,DesktopVideoPipeline? video=null,DesktopVideoRequest request=default)
    {
        long started=Stopwatch.GetTimestamp();
        if (gpu is null) CopyGdi();
        else if (!gpu.Copy(pixels,width,height,first || NeedsRefinement)) { cost=default; return null; }
        return EncodeCaptured(started,motionQuality,highRefresh,out cost,video,request);
    }

    private bool NeedsRefinement=>lastVideo!=0 && Stopwatch.GetElapsedTime(lastVideo).TotalMilliseconds>=280;

    internal DesktopFrame? EncodeCaptured(long started,int motionQuality,bool highRefresh,out FrameCost cost,DesktopVideoPipeline? video=null,DesktopVideoRequest request=default)
    {
        cost=default;
        bool refine=NeedsRefinement;
        ReadOnlySpan<byte> current=Pixels;
        int changed=0;
        var screen=Screen;
        var region=first ? screen : damage.Measure(previous,current,out changed);
        bool motion=changed>=width*height*.24;
        if (scrolling && !first && lastVideo==0 && video is not { Busy:true } &&
            TryScroll(current,region,changed,out cost) is { } scroll) return scroll;
        if ((motion || (!refine && lastVideo!=0 && region.Valid)) && video is { Available:true } &&
            (width&15)==0 && (height&15)==0 && video.Schedule(screen,current,request,started))
        {
            if (motion) lastVideo=started;
            exactBase=default;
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
        // Office edits can touch opposite corners at once (e.g. a cell and its formula bar).
        // Only split cheap still-image updates; the video stream keeps full reference frames.
        Span<DesktopRegion> updates=stackalloc DesktopRegion[DesktopDamage.MaxRegions];
        updates[0]=region;
        int count=!motion && !first && !refine ? damage.Split(updates) : 1;
        DesktopFrame? leading=null;
        for (int i=0;i<count;i++)
        {
            var frame=EncodeRegion(current,updates[i],motion,refine,preview,motionQuality,highRefresh);
            if (frame is null)
            {
                // No part of this snapshot has been sent. Discard its references and retry a full image.
                Refresh();
                return null;
            }
            if (i==0) leading=frame;
            else pending.Enqueue(frame);
        }
        first=false;
        return leading;
    }

    private DesktopFrame? EncodeRegion(ReadOnlySpan<byte> current,DesktopRegion region,bool motion,bool refine,bool preview,int motionQuality,bool highRefresh)
    {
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
            int quality=preview ? Math.Min(motionQuality,68) : motion && !refine ? motionQuality : first ? 85 : 92;
            Encode(image,quality);
            if (encoded.Length>DesktopProtocol.MaxImage)
            {
                // Estimate a lower quality from this frame's size. Leave headroom for JPEG's nonlinear rate.
                int retry=(int)(quality*.9*DesktopProtocol.MaxImage/encoded.Length);
                Encode(image,retry);
                if (encoded.Length>DesktopProtocol.MaxImage) Encode(image,retry/2);
                if (encoded.Length>DesktopProtocol.MaxImage) Encode(image,1);
                if (encoded.Length>DesktopProtocol.MaxImage) return null;
            }
        }
        var frame=new DesktopFrame(0,region,encoded.ToArray(),format);
        UpdateReference(current,region,format==DesktopPixels.LosslessBgr32);
        return frame;
    }

    private DesktopFrame? TryScroll(ReadOnlySpan<byte> current,DesktopRegion damageRegion,int changed,out FrameCost cost)
    {
        cost=default;
        var move=DesktopScrollDetector.Find(damageRegion,changed,previous,current,out int sourceY);
        if (!move.Valid) return null;
        var source=move with {Y=sourceY};
        if (!Contains(exactBase,source))
        {
            // Lossy video/JPEG isn't a pixel-exact reference. Establish one lossless baseline
            // for the area we need, then use moves on subsequent scroll steps.
            int x=Math.Min(damageRegion.X,source.X),y=Math.Min(damageRegion.Y,source.Y);
            var seed=new DesktopRegion(width,height,x,y,
                Math.Max(damageRegion.X+damageRegion.RegionWidth,source.X+source.RegionWidth)-x,
                Math.Max(damageRegion.Y+damageRegion.RegionHeight,source.Y+source.RegionHeight)-y);
            WriteLossless(current,seed,CompressionLevel.Fastest);
            if (encoded.Length is <13 or >DesktopProtocol.MaxImage) return null;
            var baseline=new DesktopFrame(0,seed,encoded.ToArray(),DesktopPixels.LosslessBgr32);
            UpdateReference(current,seed,true);
            exactBase=seed;
            cost=new(false,true);
            return baseline;
        }

        var prediction=(scrolled??=GC.AllocateUninitializedArray<byte>(previous.Length)).AsSpan();
        previous.AsSpan().CopyTo(prediction);
        DesktopScroll.Copy(prediction,width*4,move,sourceY);
        Span<DesktopRegion> patches=stackalloc DesktopRegion[DesktopScroll.MaxPatches+1];
        int count=DesktopScrollDetector.Patches(Screen,prediction,current,patches),area=0;
        foreach (var patch in patches[..count]) area+=patch.RegionWidth*patch.RegionHeight;
        if (area>Math.Min(DesktopScroll.MaxPatchPixels,changed*2/5)) return null;
        byte[] bytes=DesktopScroll.Encode(sourceY,patches[..count],current,width*4);
        if (bytes.Length>DesktopProtocol.MaxImage) return null;
        current.CopyTo(previous);
        return new(0,move,bytes,DesktopPixels.Scroll);
    }

    private static bool Contains(DesktopRegion outer,DesktopRegion inner) =>
        outer.Valid && outer.X<=inner.X && outer.Y<=inner.Y &&
        outer.X+outer.RegionWidth>=inner.X+inner.RegionWidth && outer.Y+outer.RegionHeight>=inner.Y+inner.RegionHeight;

    private void UpdateReference(ReadOnlySpan<byte> current,DesktopRegion region,bool lossless)
    {
        if (scrolling)
        {
            if (lossless && (!exactBase.Valid || Contains(region,exactBase))) exactBase=region;
            else if (!lossless && region.X<exactBase.X+exactBase.RegionWidth && exactBase.X<region.X+region.RegionWidth &&
                region.Y<exactBase.Y+exactBase.RegionHeight && exactBase.Y<region.Y+region.RegionHeight) exactBase=default;
        }
        // All regions from this snapshot are drained in order before the next capture.
        if (region.Full) current.CopyTo(previous);
        else for (int row=region.Y;row<region.Y+region.RegionHeight;row++)
        {
            int offset=(row*width+region.X)*4, count=region.RegionWidth*4;
            current.Slice(offset,count).CopyTo(previous.AsSpan(offset,count));
        }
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

    // Try lossless for small UI patches. For larger images, skip it when the sampled pixels look photographic.
    private bool CompressDesktop(ReadOnlySpan<byte> bytes,DesktopRegion region,bool highRefresh)
    {
        var words=MemoryMarshal.Cast<byte,uint>(bytes);
        if (region.Full || region.RegionWidth*region.RegionHeight>32_768)
        {
            int same=0,tested=0;
            for (int y=region.Y;y<region.Y+region.RegionHeight;y+=17)
                for (int x=region.X+1;x<region.X+region.RegionWidth;x+=19)
                {
                    int i=y*width+x;
                    if (((words[i]^words[i-1]) & 0xffffff)==0) same++;
                    tested++;
                }
            if (tested==0 || same*5<tested*4) return false;
        }
        WriteLossless(bytes,region,region.Full || highRefresh && region.RegionWidth*region.RegionHeight<=180_000 ?
            CompressionLevel.Fastest : CompressionLevel.Optimal);
        return encoded.Length is >= 13 and <= 256 * 1024;
    }

    private void WriteLossless(ReadOnlySpan<byte> bytes,DesktopRegion region,CompressionLevel level)
    {
        encoded.SetLength(0);
        using (var compressed=new ZLibStream(encoded,level,leaveOpen:true))
        {
            if (region.Full) compressed.Write(bytes);
            else for (int y=region.Y; y<region.Y+region.RegionHeight; y++)
                compressed.Write(bytes.Slice((y*width+region.X)*4,region.RegionWidth*4));
        }
    }

    private void Encode(Drawing.Bitmap image, int quality)
    {
        encoded.SetLength(0);
        using var parameter = new EncoderParameter(Encoder.Quality,(long)quality);
        settings.Param[0] = parameter;
        try { image.Save(encoded,Codec,settings); }
        finally { settings.Param[0] = null!; }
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
