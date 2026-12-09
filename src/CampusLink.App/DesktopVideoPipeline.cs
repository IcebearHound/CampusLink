using System.Buffers;
using System.Diagnostics;

namespace CampusLink.App;

/// <summary>One replaceable uncoded snapshot and one ordered result. Never discard a coded reference.</summary>
internal sealed class DesktopVideoPipeline : IDisposable
{
    internal readonly record struct Output(DesktopFrame Frame,double Work,bool Warmup,int Trial,long CapturedAt);
    private readonly record struct Configuration(DesktopRegion Screen,DesktopVideoRequest Request);
    private readonly record struct Snapshot(Configuration Config,byte[] Buffer,double Work,long CapturedAt);

    private readonly DesktopVideoEncoder encoder;
    private readonly object gate=new();
    private readonly AutoResetEvent wake=new(false);
    private readonly Task worker;
    private readonly CancellationToken token;
    private Snapshot? queued;
    private Output? ready;
    private Configuration? opening;
    private DesktopRegion opened;
    private bool processing,stop;
    private volatile bool available=true;

    internal DesktopVideoPipeline(DesktopVideoEncoder encoder,CancellationToken token)
    {
        this.encoder=encoder;
        this.token=token;
        worker=Task.Factory.StartNew(Work,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
    }

    internal bool Available=>available;
    internal bool Busy { get { lock (gate) return processing || queued is not null || ready is not null; } }
    internal bool Preparing { get { lock (gate) return opening is not null; } }

    internal bool Schedule(DesktopRegion screen,ReadOnlySpan<byte> pixels,DesktopVideoRequest request,long started)
    {
        lock (gate)
        {
            if (stop || !available || opening is not null) return false;
            var config=new Configuration(screen,request);
            if (opened!=screen)
            {
                opening=config;
                wake.Set();
                return false; // Continue sending occasional still images while Windows starts the video transform.
            }
            byte[] buffer=queued is { } old && old.Buffer.Length>=pixels.Length ? old.Buffer : ArrayPool<byte>.Shared.Rent(pixels.Length);
            if (queued is { } prior && !ReferenceEquals(prior.Buffer,buffer)) ArrayPool<byte>.Shared.Return(prior.Buffer);
            pixels.CopyTo(buffer);
            queued=new(config,buffer,Stopwatch.GetElapsedTime(started).TotalMilliseconds,started);
            wake.Set();
            return true;
        }
    }

    internal Output? Take()
    {
        lock (gate)
        {
            var output=ready;
            if (output is not null) { ready=null; wake.Set(); }
            return output;
        }
    }

    private void Work()
    {
        using var cancel=token.Register(()=>wake.Set());
        while (!token.IsCancellationRequested)
        {
            Snapshot? input=null;
            Configuration? prepare=null;
            lock (gate)
            {
                if (stop) return;
                if (ready is null && queued is { } next)
                { input=next; queued=null; processing=true; }
                else if (ready is null) prepare=opening;
            }
            if (prepare is { } config)
            {
                bool ok=encoder.Prepare(config.Screen,config.Request.Bitrate,config.Request.Format);
                lock (gate)
                {
                    opened=ok ? config.Screen : default;
                    opening=null;
                    available=encoder.Available!=DesktopVideoFormats.None;
                }
                continue;
            }
            if (input is not { } snapshot) { wake.WaitOne(); continue; }
            Output? output=null;
            try
            {
                long start=Stopwatch.GetTimestamp();
                var c=snapshot.Config;
                int len=c.Screen.Width*c.Screen.Height*4;
                if (encoder.Encode(c.Screen,snapshot.Buffer.AsSpan(0,len),c.Request.Bitrate,c.Request.Format) is { } frame)
                    output=new(frame,Math.Max(snapshot.Work,Stopwatch.GetElapsedTime(start).TotalMilliseconds),encoder.Warmup,c.Request.Trial,snapshot.CapturedAt);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(snapshot.Buffer);
                lock (gate)
                {
                    ready=output;
                    available=encoder.Available!=DesktopVideoFormats.None;
                    processing=false;
                }
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            stop=true;
            if (queued is { } pending) ArrayPool<byte>.Shared.Return(pending.Buffer);
            queued=null;
            wake.Set();
        }
        try { worker.GetAwaiter().GetResult(); }
        finally { wake.Dispose(); }
    }
}
