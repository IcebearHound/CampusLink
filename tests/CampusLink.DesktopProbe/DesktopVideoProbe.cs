using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static class DesktopVideoProbe
{
    internal static void Run(string? only=null)
    {
        const int frames=120,fps=60,frameTicks=10_000_000/fps;
        var sizes=only=="--compare" ? new[] {(1920,1072)} : new[] {(1280,720),(1920,1072),(2560,1600)};
        var rates=only=="--compare" ? new[] {4_000_000,8_000_000} : new[] {8_000_000};
        foreach (int rate in rates)
        foreach (var format in new[] {DesktopPixels.H264,DesktopPixels.Hevc,DesktopPixels.Av1})
        foreach (var (width,height) in sizes)
        {
            if (only=="--hevc" && format!=DesktopPixels.Hevc) continue;
            using var encoder=OpenEncoder(width,height,format,rate);
            using var decoder=new DesktopVideoCodec(width,height,false,format:format);
            var bounds=new DesktopVideoBounds();
            var screen=new DesktopRegion(width,height,0,0,width,height);
            var bgr=new byte[width*height*4];
            var decoded=new byte[bgr.Length];
            int bytes=0,count=0;
            double cost=0,error=0;
            var times=new double[frames];
            var sentAt=new long[frames];
            var sourceIndices=new int[frames];
            int sent=0;
            using var clock=new DesktopFrameClock(CancellationToken.None);
            long start=Stopwatch.GetTimestamp();
            for (int k=0;k<frames;k++)
            {
                for (int y=0;y<height;y++)
                    for (int x=0;x<width;x++)
                    {
                        int c=((x+k*4)/51+(y+k*3)/85)%10, i=(y*width+x)*4;
                        bgr[i]=(byte)(c*21); bgr[i+1]=(byte)(40+c*18); bgr[i+2]=(byte)(240-c*22);
                    }
                clock.Wait(k*(1000d/fps)-Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                sentAt[k]=Stopwatch.GetTimestamp();
                byte[]? sample=encoder.Encode(bgr);
                if (sample is null) continue;
                bounds.Check(new DesktopFrame(k+1,screen,sample,format));
                bytes+=sample.Length;
                sourceIndices[sent++]=k;
                if (!decoder.Decode(sample,decoded,out long pts)) continue;
                int source=(int)Math.Round((double)pts/frameTicks);
                if (source<0 || source>=sent) throw new IOException("A decoder sample referenced an unknown source timestamp.");
                int original=sourceIndices[source];
                double elapsed=Stopwatch.GetElapsedTime(sentAt[original]).TotalMilliseconds;
                cost+=elapsed;
                times[count++]=elapsed;
                for (int i=0;i<bgr.Length;i+=16)
                {
                    int x=i/4%width,y=i/4/width,c=((x+original*4)/51+(y+original*3)/85)%10;
                    error+=Math.Abs(c*21-decoded[i])+Math.Abs(40+c*18-decoded[i+1])+Math.Abs(240-c*22-decoded[i+2]);
                }
            }
            double mae=error/(count*(bgr.Length/16d)*3);
            Array.Sort(times,0,count);
            double p95=count>0 ? times[(int)Math.Ceiling(count*.95)-1] : double.NaN;
            Console.WriteLine($"{format} hardware={encoder.Hardware} {width}x{height} target {rate/1e6:F0} Mbit/s: {count}/{frames} frames, {cost/count:F1} ms mean / {p95:F1} ms p95 input-to-pixels, {bytes*8d*fps/frames/1e6:F2} Mbit/s at {fps} fps, RGB MAE {mae:F2}");
            if (count<frames-2 || mae>8) throw new IOException("Codec did not deliver complete, color-correct desktop frames.");
        }
    }

    private static DesktopVideoCodec OpenEncoder(int width,int height,DesktopPixels format,int rate)
    {
        try { return new(width,height,true,rate,hardware:true,format:format); }
        catch (Exception ex) when (format==DesktopPixels.H264 && DesktopVideoCodec.Unavailable(ex)) { return new(width,height,true,rate); }
    }

    internal static void VerifySwitching()
    {
        const int width=1280,height=720;
        var region=new DesktopRegion(width,height,0,0,width,height);
        using var encoder=new DesktopVideoEncoder(DesktopVideoFormats.All);
        using var decoder=new DesktopVideoDecoder();
        var bounds=new DesktopVideoBounds();
        var pixels=new byte[width*height*4];
        Array.Fill(pixels,(byte)72);
        var received=new byte[pixels.Length];

        Frame(DesktopVideoFormats.H264,DesktopPixels.H264);
        Frame(DesktopVideoFormats.Hevc,DesktopPixels.Hevc);
        Frame(DesktopVideoFormats.Av1,DesktopPixels.Av1);
        Frame(DesktopVideoFormats.H264,DesktopPixels.H264);
        Frame(DesktopVideoFormats.Av1,DesktopPixels.Av1);
        encoder.Refuse(DesktopVideoFormats.Av1);
        Frame(DesktopVideoFormats.Av1,DesktopPixels.H264);
        encoder.Refuse(DesktopVideoFormats.H264);
        Frame(DesktopVideoFormats.H264,DesktopPixels.Hevc);
        encoder.Refuse(DesktopVideoFormats.Hevc);
        if (encoder.Encode(region,pixels,8_000_000,DesktopVideoFormats.Hevc) is not null)
            throw new IOException("An unsupported format was encoded instead of falling back to still images.");
        Console.WriteLine("PASS H.264/H.265/AV1 switch with valid headers and pixels; rejection falls back through available formats");

        void Frame(DesktopVideoFormats request,DesktopPixels expected)
        {
            int decoded=0;
            for (int i=0;i<6;i++)
            {
                if (encoder.Encode(region,pixels,8_000_000,request) is not { } frame ||
                    frame.Format!=expected || encoder.Warmup!=(i<3))
                    throw new IOException($"The new stream did not start with the expected format: {expected}.");
                bounds.Check(frame);
                if (expected==DesktopPixels.Hevc && i==0)
                {
                    // Validate the coded size before dispatching access units to Media Foundation.
                    bool rejected=false;
                    try
                    {
                        new DesktopVideoBounds().Check(frame with {Region=region with {Width=width-16,RegionWidth=width-16}});
                    }
                    catch (InvalidDataException) { rejected=true; }
                    if (!rejected) throw new IOException("An HEVC stream with a mismatched coded size was accepted.");
                }
                if (decoder.Decode(frame,received)) decoded++;
                else if (decoded>0 || i>=2)
                    throw new IOException($"{expected} did not decode within the viewer's startup allowance.");
            }
            if (Math.Abs(received[0]-72)>8) throw new IOException($"{expected} did not recover the expected pixels.");
        }
    }

    internal static void VerifyRatePolicy()
    {
        var time=new ManualClock();
        var pacing=new DesktopPacing(true,time);
        const DesktopVideoFormats legacy=DesktopVideoFormats.H264|DesktopVideoFormats.Av1;
        if (pacing.Next(legacy).Video.Format!=DesktopVideoFormats.H264)
            throw new IOException("An unconstrained older client did not start with H.264.");
        var unmeasured=new DesktopVideoSample(DesktopVideoFormats.None,0,0);

        pacing.Sent(1,128*1024,1,false,true);
        time.Advance(40);
        pacing.Presented(1);
        pacing.Sent(2,28*1024,5,true,false,unmeasured);
        time.Advance(700);
        Check(pacing.Next(legacy),7_500_000,true);
        pacing.Presented(2);

        int sequence=3;
        for (int i=0;i<80;i++) FastFrame();
        for (int rate=8_500_000;rate<=12_500_000;rate+=1_000_000)
        {
            time.Advance(2100);
            FastFrame();
            Check(pacing.Next(legacy),rate,rate<12_000_000);
        }

        var slowStart=new DesktopPacing(true,time);
        slowStart.Sent(1,125_000,1,false,true);
        time.Advance(200);
        slowStart.Presented(1);
        Check(slowStart.Next(legacy),3_400_000,true);

        var burst=new DesktopPacing(true,time);
        time.Advance(1000);
        var congested=burst.Next(legacy,160*1024);
        Check(congested,7_500_000,true);
        if (congested.CreditFrames!=2 || burst.CanCapture(congested,160*1024))
            throw new IOException("A saturated send queue did not throttle newly captured frames.");
        burst.Sent(1,640*1024,1,false,true);
        if (burst.CanSend(512*1024) || !burst.CanSend(384*1024))
            throw new IOException("The frame budget did not include the next frame's bytes.");
        burst.Presented(1);
        if (!burst.CanSend(DesktopProtocol.MaxImage))
            throw new IOException("A large refresh cannot drain on its own.");
        VerifyActiveMotionCodec();
        VerifyMeasuredChoice();
        Console.WriteLine("PASS stable motion codec under congestion; between-burst sampling, scoring and fallback");

        void FastFrame()
        {
            pacing.Sent(sequence,26*1024,5,true,false,unmeasured);
            time.Advance(16);
            pacing.Presented(sequence++);
        }
        static void Check(DesktopPacing.Plan plan,int bitrate,bool av1)
        {
            var expected=av1 ? DesktopVideoFormats.Av1 : DesktopVideoFormats.H264;
            if (plan.Video.Bitrate!=bitrate || plan.Video.Format!=expected)
                throw new IOException($"Expected {bitrate} bit/s, {expected}; got {plan.Video}.");
        }
    }

    private static void VerifyActiveMotionCodec()
    {
        var time=new ManualClock();
        var pacing=new DesktopPacing(true,time);
        bool reducedBitrate=false,changedSize=false;
        for (int frame=1;frame<=360;frame++)
        {
            int buffered=frame is >=40 and <=250 ? DesktopTransport.FrameQueueBudget : 0;
            var plan=pacing.Next(DesktopVideoFormats.All,buffered);
            if (plan.Video.Format!=DesktopVideoFormats.H264)
                throw new IOException($"Continuous motion switched H.264 to {plan.Video.Format} on frame {frame}.");
            reducedBitrate|=plan.Video.Bitrate<10_000_000;
            changedSize|=plan.Edge!=1920;
            pacing.Sent(frame,28*1024,8,true,frame==1,new(plan.Video.Format,plan.Video.Trial,8));
            time.Advance(16);
            pacing.Presented(frame);
        }
        if (!reducedBitrate || !changedSize) throw new IOException("Codec stickiness disabled congestion rate or size adjustment.");
    }

    private static void VerifyMeasuredChoice()
    {
        const DesktopVideoFormats all=DesktopVideoFormats.All;
        foreach (bool tight in new[] {false,true})
        {
            var choice=new DesktopCodecChoice();
            int rate=tight ? 4_000_000 : 12_000_000;
            for (int trial=0;trial<3;trial++)
            {
                var plan=choice.Plan(all,1920,tight,rate,quiet:true);
                choice.Started(new(plan.Format,plan.Trial,5));
                var (bytes,delay)=plan.Format switch
                {
                    DesktopVideoFormats.H264=>(25_000,17d),
                    DesktopVideoFormats.Hevc=>(15_000,22d),
                    DesktopVideoFormats.Av1=>(12_000,34d),
                    _=>throw new IOException("No codec was selected for the trial.")
                };
                for (int i=0;i<(trial==0 ? 24 : 12);i++) choice.Observe(new(plan.Format,plan.Trial,5),bytes,delay,rate);
                if (choice.Plan(all,1920,tight,rate).Format!=plan.Format)
                    throw new IOException("A completed sample caused a mid-burst restart.");
            }
            var winner=choice.Plan(all,1920,tight,rate,quiet:true);
            if (winner.Format!=(tight ? DesktopVideoFormats.Hevc : DesktopVideoFormats.H264))
                throw new IOException($"Latency/size policy selected {winner.Format} in an unexpected scenario.");
            if (choice.Plan(all,1280,!tight,7_500_000,quiet:true).Format!=winner.Format)
                throw new IOException("A profile change restarted the completed trial.");
            if (choice.Plan(DesktopVideoFormats.Av1,1280,tight,rate).Format!=DesktopVideoFormats.Av1)
                throw new IOException("The policy did not fall back immediately when a codec became unavailable.");
        }

        var drifting=new DesktopCodecChoice();
        var baseline=drifting.Plan(all,1920,false,10_000_000);
        drifting.Started(new(baseline.Format,baseline.Trial,5));
        for (int i=0;i<24;i++) drifting.Observe(new(baseline.Format,baseline.Trial,5),20_000,12,10_000_000);
        var alternate=drifting.Plan(all,1920,false,10_000_000,quiet:true);
        var resized=drifting.Plan(all,1280,true,7_500_000);
        if (alternate.Format!=DesktopVideoFormats.Hevc || resized.Format!=alternate.Format || resized.Trial==alternate.Trial)
            throw new IOException("An in-progress test didn't keep the active codec and invalidate its old samples.");
        for (int i=0;i<24;i++) drifting.Observe(new(resized.Format,resized.Trial,5),18_000,12,7_500_000);
        if (drifting.Plan(all,1280,true,7_500_000,quiet:true).Format!=DesktopVideoFormats.Av1)
            throw new IOException("Profile drift resurrected a completed codec trial.");
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>ticks;
        internal void Advance(int milliseconds)=>ticks+=milliseconds*TimeSpan.TicksPerMillisecond;
    }
}
