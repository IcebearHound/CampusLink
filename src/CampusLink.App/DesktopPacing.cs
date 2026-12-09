namespace CampusLink.App;

/// <summary>Trades image size and JPEG quality for responsive delivery before reducing the frame cadence.</summary>
internal sealed class DesktopPacing(bool preferVideo=false,TimeProvider? time=null)
{
    internal readonly record struct Plan(int Edge,int Fps,int MotionQuality,int CreditFrames,DesktopVideoRequest Video);
    private static readonly int[] Edges=[960,1280,1600,1920,2560];
    private const int MaxBytes=1024*1024;
    private readonly TimeProvider clock=time ?? TimeProvider.System;
    private readonly object gate=new();
    private readonly Queue<(int Sequence,long At,int Bytes,bool Initial,DesktopVideoSample? Video,int DisplayEpoch)> waiting=[];
    private readonly DesktopCodecChoice codecs=new();
    private int level=preferVideo ? 3 : Edges.Length-1, fps=60, quality=77, outstanding, samples, pressure, recovery;
    private double sendDelay, minimumDelay, workTime, payload;
    private int bitrate=10_000_000;
    private long? lastVideo;
    private long lastRate=(time ?? TimeProvider.System).GetTimestamp();
    private long lastChange=(time ?? TimeProvider.System).GetTimestamp();
    private bool gpu,constrained;
    private int displayEpoch; // Odd while paused; new epochs ignore feedback from older frames.

    internal void SetCapture(bool accelerated)
    {
        lock (gate) gpu=accelerated;
    }

    internal int DisplayEpoch=>Volatile.Read(ref displayEpoch);

    internal void SetViewerAwake(bool awake)
    {
        lock (gate)
        {
            if (awake==((displayEpoch&1)==0)) return;
            Volatile.Write(ref displayEpoch,displayEpoch+1);
            // Keep the selected resolution/rate. Delay while the viewer was off is not link pressure.
            sendDelay=minimumDelay;
            lastVideo=null;
            Changed();
        }
    }

    internal Plan Next(DesktopVideoFormats available,int buffered=0,bool videoIdle=true)
    {
        lock (gate)
        {
            var oldest=(displayEpoch&1)==0 && waiting.TryPeek(out var first) &&
                first.DisplayEpoch==displayEpoch && !first.Initial ? clock.GetElapsedTime(first.At).TotalMilliseconds : 0;
            bool video=lastVideo is { } last && clock.GetElapsedTime(last).TotalSeconds<1;
            bool congested=buffered>=DesktopTransport.FrameQueueBudget-DesktopTransport.MessageLimit;
            if ((video || preferVideo && congested) && (congested || oldest>145 || sendDelay>Math.Max(92,minimumDelay+48)))
                AdjustBitrate(false);
            if ((congested || oldest>220) && (!video || bitrate<=3_000_000)) Slow(video);
            int cadence=video ? Math.Min(fps,60) : fps;
            // Absorb ordinary propagation delay, but drain stale frames before queuing new work.
            int credits=congested || oldest>180 || sendDelay>130
                ? 2
                : Math.Clamp((int)Math.Ceiling(Math.Max(sendDelay,16)*cadence/1000)+2,3,8);
            bool quiet=videoIdle && !video && !congested && waiting.Count==0;
            return new(Edges[level],cadence,quality,credits,codecs.Plan(available,Edges[level],constrained,bitrate,quiet));
        }
    }

    internal bool CanCapture(Plan plan,int buffered)
    {
        lock (gate)
            return waiting.Count<plan.CreditFrames && outstanding<MaxBytes &&
                buffered<DesktopTransport.FrameQueueBudget-DesktopTransport.MessageLimit &&
                (!preferVideo || !waiting.TryPeek(out var front) || front.Sequence!=1);
    }

    internal bool CanSend(int bytes)
    {
        lock (gate)
            // A large initial/full refresh can exceed the window, but must travel alone.
            return waiting.Count==0 || outstanding+bytes<=MaxBytes;
    }

    internal void Sent(int sequence,int bytes,double millis,bool motion,bool initial,DesktopVideoSample? observation=null,bool continuation=false,int? frameEpoch=null)
    {
        lock (gate)
        {
            long now=clock.GetTimestamp();
            int epoch=frameEpoch ?? displayEpoch;
            waiting.Enqueue((sequence,now,bytes,initial,observation,epoch));
            outstanding+=bytes;
            if (epoch!=displayEpoch || (epoch&1)!=0) return;
            bool video=observation is not null;
            if (observation is { } active)
            {
                lastVideo=now;
                codecs.Started(active);
            }
            // Skip startup and count several patches from one capture as one work sample.
            if (initial || continuation) return;
            samples++;
            workTime=Smooth(workTime,millis,.15);
            payload=Smooth(payload,bytes,.12);
            if (motion && !video)
            {
                if (payload>175*1024 && quality>56) quality--;
                else if (payload<105*1024 && quality<82) quality++;
            }

            bool slow=(!video && workTime>(fps>=60 ? 17 : 1000d/fps*.92)) ||
                sendDelay>115 && (!video || bitrate<=3_000_000) ||
                motion && !video && waiting.Count>=4 && payload>245*1024;
            pressure=slow ? pressure+1 : Math.Max(0,pressure-1);
            if (pressure>=7) { Slow(video); return; }

            double headroom=fps==120 ? 8 : 13;
            bool clear=sendDelay<Math.Max(60,minimumDelay+25);
            if (video && clear && waiting.Count<=3) AdjustBitrate(true);
            bool canGrow=(!motion || workTime<(video ? 11 : 8) && payload<145*1024) && workTime<headroom && clear;
            recovery=canGrow ? recovery+1 : 0;
            if (recovery<32 || clock.GetElapsedTime(lastChange).TotalMilliseconds<1900) return;

            if (fps<60) { fps=fps<30 ? 30 : video && fps<45 ? 45 : 60; Changed(); }
            else if (level<Edges.Length-1)
            {
                double growth=Edges[level+1]/(double)Edges[level];
                if (!motion || workTime*growth*growth<(video ? 17 : 13)) { level++; Changed(); }
            }
            else if (!video && fps<120 && gpu && workTime<8.0 && sendDelay<36 && payload<155*1024)
            { fps=120; Changed(); }
        }
    }

    internal void Presented(int sequence)
    {
        lock (gate)
        {
            if (!waiting.TryPeek(out var first) || first.Sequence!=sequence)
                throw new IOException("远程桌面帧确认顺序无效。");
            waiting.Dequeue();
            outstanding-=first.Bytes;
            if (first.DisplayEpoch!=displayEpoch || (displayEpoch&1)!=0) return;
            double elapsed=clock.GetElapsedTime(first.At).TotalMilliseconds;
            if (first.Initial)
            {
                if (first.Sequence==1 && preferVideo && first.Bytes>=110_000 && elapsed>=110)
                {
                    // A sufficiently large first still image gives a conservative initial throughput estimate.
                    double speed=8000d*first.Bytes/elapsed;
                    SetRate((int)Math.Clamp(speed*.68,3_000_000,bitrate));
                }
                return;
            }
            sendDelay=Smooth(sendDelay,elapsed,.15);
            minimumDelay=minimumDelay==0 ? elapsed : Math.Min(elapsed,minimumDelay+.02);
            if (first.Video is { } video) codecs.Observe(video,first.Bytes,elapsed,bitrate);
        }
    }

    private void AdjustBitrate(bool grow)
    {
        if (clock.GetElapsedTime(lastRate).TotalMilliseconds<(grow ? 2100 : 600)) return;
        int next=grow ? Math.Min(16_000_000,bitrate+1_000_000) : Math.Max(3_000_000,bitrate*3/4);
        if (bitrate==next) return;
        SetRate(next);
    }

    private void SetRate(int next)
    {
        bitrate=next;
        lastRate=clock.GetTimestamp();
        // Favor compression at a low rate, but don't restart the encoder on small rate fluctuations.
        if (next<=8_000_000) constrained=true;
        else if (next>=12_000_000) constrained=false;
    }

    private void Slow(bool video)
    {
        if (clock.GetElapsedTime(lastChange).TotalMilliseconds<(samples>12 ? 840 : 1000)) return;
        if (fps>60) fps=60;
        else if (video && level<=2 && fps>30) fps=30;
        else if (level>0) level--;
        else if (fps>30) fps=30;
        else if (fps>15) fps=15;
        else return;
        Changed();
    }

    private void Changed()
    {
        samples=pressure=recovery=0;
        workTime=payload=0;
        lastChange=clock.GetTimestamp();
    }

    private static double Smooth(double previous,double value,double weight) =>
        previous==0 ? value : (1-weight)*previous+weight*value;
}
