namespace CampusLink.App;

/// <summary>One sender owns the reference pictures. Congestion skips capture, never an already coded reference.</summary>
internal sealed class DesktopVideoEncoder(DesktopVideoFormats formats) : IDisposable
{
    private DesktopVideoCodec? codec;
    private DesktopVideoBounds bounds=new();
    private DesktopPixels format;
    private int width,height,rate,warmup,refused;
    private bool h264HardwareFailed;
    internal DesktopVideoFormats Available=>formats&~(DesktopVideoFormats)Volatile.Read(ref refused);
    internal bool Warmup { get; private set; }

    internal void Refuse(DesktopVideoFormats which)=>Interlocked.Or(ref refused,(int)which);

    internal bool Prepare(DesktopRegion screen,int bitrate,DesktopVideoFormats request)
    {
        if (width!=screen.Width || height!=screen.Height) Reset();
        width=screen.Width; height=screen.Height;
        while (true)
        {
            var supported=Available;
            if (supported==DesktopVideoFormats.None) { Reset(); return false; }
            var mode=(supported&request)!=0 ? request : DesktopCodecChoice.First(supported,false);
            var selected=mode switch
            {
                DesktopVideoFormats.Av1=>DesktopPixels.Av1,
                DesktopVideoFormats.Hevc=>DesktopPixels.Hevc,
                _=>DesktopPixels.H264
            };
            if (codec is not null && format==selected) return true;
            // A new transform starts with its own sequence header and reference frame.
            Reset();
            format=selected;
            bool hardware=format!=DesktopPixels.H264 || !h264HardwareFailed;
            try
            {
                codec=new(width,height,true,bitrate,hardware:hardware,format:format);
                rate=bitrate;
                warmup=3;
                bounds=new();
                return true;
            }
            catch (Exception ex) when (DesktopVideoCodec.Unavailable(ex)) { MarkFailed(); }
        }
    }

    internal DesktopFrame? Encode(DesktopRegion screen,ReadOnlySpan<byte> pixels,int bitrate,DesktopVideoFormats request)
    {
        while (Prepare(screen,bitrate,request) && codec is { } active)
        {
            try
            {
                if (rate!=bitrate) { active.SetBitrate(bitrate); rate=bitrate; }
                var bytes=active.Encode(pixels);
                if (bytes is not null && bytes.Length is >= 13 and <= DesktopProtocol.MaxImage)
                {
                    Warmup=warmup>0;
                    if (Warmup) warmup--;
                    var frame=new DesktopFrame(0,screen,bytes,format);
                    bounds.Check(frame);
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
        DesktopPixels.Hevc=>DesktopVideoFormats.Hevc,
        _=>DesktopVideoFormats.None
    };

    private void MarkFailed()
    {
        if (format==DesktopPixels.H264 && !h264HardwareFailed) h264HardwareFailed=true;
        else Refuse(Flag(format));
        Reset();
    }

    private void Reset() { codec?.Dispose(); codec=null; }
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
                codec=new(width,height,false,format:format);
            }
            return codec.Decode(frame.Image,pixels);
        }
    }

    private void Reset() { codec?.Dispose(); codec=null; }
    public void Dispose() { lock (gate) { stopped=true; Reset(); } }
}
