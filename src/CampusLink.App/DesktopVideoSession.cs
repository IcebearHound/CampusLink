using System.Diagnostics;

namespace CampusLink.App;

/// <summary>One sender owns the reference pictures. Congestion skips capture, never an already coded reference.</summary>
internal sealed class DesktopVideoEncoder(DesktopVideoFormats formats) : IDisposable
{
    private DesktopVideoCodec? codec;
    private DesktopVideoBounds bounds=new();
    private DesktopPixels format;
    private int width,height,rate,warmup,refused,slowAv1Frames;
    private int slowAv1Area=int.MaxValue;
    private bool av1Failed,h264HardwareFailed,h264Failed;
    internal bool Available=>(formats&~(DesktopVideoFormats)Volatile.Read(ref refused)&
        ((av1Failed ? DesktopVideoFormats.None : DesktopVideoFormats.Av1)|
        (h264Failed ? DesktopVideoFormats.None : DesktopVideoFormats.H264)))!=DesktopVideoFormats.None;
    internal bool Warmup { get; private set; }

    internal void Refuse(DesktopVideoFormats which)=>Interlocked.Or(ref refused,(int)which);

    internal bool Prepare(DesktopRegion screen,int bitrate,bool preferAv1)
    {
        if (width!=screen.Width || height!=screen.Height) Reset();
        width=screen.Width; height=screen.Height;
        while (true)
        {
            var supported=formats&~(DesktopVideoFormats)Volatile.Read(ref refused);
            bool h264=(supported&DesktopVideoFormats.H264)!=0 && !h264Failed;
            bool av1=(!h264 || preferAv1 && width*height<slowAv1Area) &&
                (supported&DesktopVideoFormats.Av1)!=0 && !av1Failed;
            if (!av1 && !h264) { Reset(); return false; }

            var selected=av1 ? DesktopPixels.Av1 : DesktopPixels.H264;
            if (codec is not null && format==selected) return true;
            // A new transform starts with its own sequence header and reference frame.
            Reset();
            format=selected;
            bool hardware=av1 || !h264HardwareFailed;
            try
            {
                codec=new(width,height,true,bitrate,hardware:hardware,av1:av1);
                rate=bitrate;
                warmup=3;
                bounds=new();
                return true;
            }
            catch (Exception ex) when (DesktopVideoCodec.Unavailable(ex)) { MarkFailed(); }
        }
    }

    internal DesktopFrame? Encode(DesktopRegion screen,ReadOnlySpan<byte> pixels,int bitrate,bool preferAv1)
    {
        while (Prepare(screen,bitrate,preferAv1) && codec is { } active)
        {
            try
            {
                if (rate!=bitrate) { active.SetBitrate(bitrate); rate=bitrate; }
                long started=Stopwatch.GetTimestamp();
                var bytes=active.Encode(pixels);
                if (bytes is not null && bytes.Length is >= 13 and <= DesktopProtocol.MaxImage)
                {
                    Warmup=warmup>0;
                    if (Warmup) warmup--;
                    var frame=new DesktopFrame(0,screen,bytes,format);
                    bounds.Check(frame);
                    if (!Warmup && format==DesktopPixels.Av1)
                    {
                        // If AV1 cannot keep up even with 30 fps, try H.264 at this size.
                        slowAv1Frames=Stopwatch.GetElapsedTime(started).TotalMilliseconds>1000d/30
                            ? slowAv1Frames+1 : Math.Max(0,slowAv1Frames-1);
                        if (slowAv1Frames>=8) slowAv1Area=Math.Min(slowAv1Area,width*height);
                    }
                    return frame;
                }
                MarkFailed(); // This driver did not deliver one bounded access unit in low-latency mode.
            }
            catch (Exception ex) when (ex is InvalidDataException || DesktopVideoCodec.Unavailable(ex)) { MarkFailed(); }
        }
        return null;
    }

    internal static DesktopVideoFormats Flag(DesktopPixels format)=>format switch
    {
        DesktopPixels.Av1=>DesktopVideoFormats.Av1, DesktopPixels.H264=>DesktopVideoFormats.H264,
        _=>DesktopVideoFormats.None
    };

    private void MarkFailed()
    {
        if (format==DesktopPixels.Av1) av1Failed=true;
        else if (!h264HardwareFailed) h264HardwareFailed=true;
        else h264Failed=true;
        Reset();
    }

    private void Reset() { codec?.Dispose(); codec=null; slowAv1Frames=0; }
    public void Dispose()=>Reset();
}

internal sealed class DesktopVideoDecoder : IDisposable
{
    private readonly object gate=new();
    private DesktopVideoCodec? codec;
    private int width,height;
    private DesktopPixels format;
    private bool stopped;

    internal bool Decode(DesktopFrame frame,Span<byte> pixels)
    {
        lock (gate)
        {
            if (stopped) return false;
            if (codec is null || frame.Format!=format || frame.Region.Width!=width || frame.Region.Height!=height)
            {
                Reset();
                format=frame.Format;
                width=frame.Region.Width;
                height=frame.Region.Height;
                codec=new(width,height,false,av1:format==DesktopPixels.Av1);
            }
            return codec.Decode(frame.Image,pixels);
        }
    }

    private void Reset() { codec?.Dispose(); codec=null; }
    public void Dispose() { lock (gate) { stopped=true; Reset(); } }
}
