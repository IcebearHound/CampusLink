using System;
using System.Diagnostics;
using System.IO;
using CampusLink.App;
using CampusLink.Core;

internal static class DesktopVideoProbe
{
    internal static void Run()
    {
        foreach (bool av1 in new[] {false,true})
        foreach (var (width,height) in new[] {(1280,720),(1920,1088),(2560,1600)})
        {
            using var encoder=new DesktopVideoCodec(width,height,true,hardware:av1,av1:av1);
            using var decoder=new DesktopVideoCodec(width,height,false,av1:av1);
            var bounds=new DesktopVideoBounds();
            var format=av1 ? DesktopPixels.Av1 : DesktopPixels.H264;
            var screen=new DesktopRegion(width,height,0,0,width,height);
            var bgr=new byte[width*height*4];
            var decoded=new byte[bgr.Length];
            int bytes=0,count=0;
            double cost=0,error=0;
            for (int k=0;k<120;k++)
            {
                for (int y=0;y<height;y++)
                    for (int x=0;x<width;x++)
                    {
                        int c=((x+k*4)/51+(y+k*3)/85)%10, i=(y*width+x)*4;
                        bgr[i]=(byte)(c*21); bgr[i+1]=(byte)(40+c*18); bgr[i+2]=(byte)(240-c*22);
                    }
                long start=Stopwatch.GetTimestamp();
                byte[]? sample=encoder.Encode(bgr);
                if (sample is null) continue;
                bounds.Check(new DesktopFrame(k+1,screen,sample,format));
                if (!decoder.Decode(sample,decoded)) continue;
                cost+=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                bytes+=sample.Length;
                count++;
                for (int i=0;i<bgr.Length;i+=16)
                    error+=Math.Abs(bgr[i]-decoded[i])+Math.Abs(bgr[i+1]-decoded[i+1])+Math.Abs(bgr[i+2]-decoded[i+2]);
            }
            double mae=error/(count*(bgr.Length/16d)*3);
            Console.WriteLine($"{format} hardware={encoder.Hardware} {width}x{height}: {count}/120 frames, {cost/count:F1} ms mean encode+decode, {bytes*8d/2e6:F2} Mbit/s, RGB MAE {mae:F2}");
            if (count<119 || mae>8) throw new IOException("Codec did not deliver complete, color-correct desktop frames.");
        }
    }

    internal static void VerifySwitching()
    {
        const int width=1280,height=720;
        var region=new DesktopRegion(width,height,0,0,width,height);
        using var encoder=new DesktopVideoEncoder(DesktopVideoFormats.H264|DesktopVideoFormats.Av1);
        using var decoder=new DesktopVideoDecoder();
        var bounds=new DesktopVideoBounds();
        var pixels=new byte[width*height*4];
        Array.Fill(pixels,(byte)72);
        var received=new byte[pixels.Length];

        Frame(false,DesktopPixels.H264);
        Frame(true,DesktopPixels.Av1);
        Frame(false,DesktopPixels.H264);
        Frame(true,DesktopPixels.Av1);
        encoder.Refuse(DesktopVideoFormats.Av1);
        Frame(true,DesktopPixels.H264);
        Console.WriteLine("PASS adaptive H.264/AV1 changes start fresh decodable streams; viewer rejection falls back to H.264");

        void Frame(bool preferAv1,DesktopPixels expected)
        {
            int decoded=0;
            for (int i=0;i<6;i++)
            {
                if (encoder.Encode(region,pixels,preferAv1 ? 7_500_000 : 12_000_000,preferAv1) is not { } frame ||
                    frame.Format!=expected || encoder.Warmup!=(i<3))
                    throw new IOException($"The new stream did not start with the expected format: {expected}.");
                bounds.Check(frame);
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
        if (pacing.Next().PreferAv1) throw new IOException("An unconstrained connection did not start with the low-latency codec.");

        pacing.Sent(1,128*1024,1,false,true);
        time.Advance(40);
        pacing.Presented(1);
        pacing.Sent(2,28*1024,5,true,false,true);
        time.Advance(700);
        Check(pacing.Next(),7_500_000,true);
        pacing.Presented(2);

        int sequence=3;
        for (int i=0;i<80;i++) FastFrame();
        for (int rate=8_500_000;rate<=12_500_000;rate+=1_000_000)
        {
            time.Advance(2100);
            FastFrame();
            Check(pacing.Next(),rate,rate<12_000_000);
        }

        var slowStart=new DesktopPacing(true,time);
        slowStart.Sent(1,125_000,1,false,true);
        time.Advance(200);
        slowStart.Presented(1);
        Check(slowStart.Next(),3_400_000,true);
        Console.WriteLine("PASS codec selection reacts to sustained delivery pressure, preserves AV1 through small rate changes and returns to H.264 with headroom");

        void FastFrame()
        {
            pacing.Sent(sequence,26*1024,5,true,false,true);
            time.Advance(16);
            pacing.Presented(sequence++);
        }
        static void Check(DesktopPacing.Plan plan,int bitrate,bool av1)
        {
            if (plan.Bitrate!=bitrate || plan.PreferAv1!=av1)
                throw new IOException($"Expected {bitrate} bit/s, AV1={av1}; got {plan.Bitrate}, AV1={plan.PreferAv1}.");
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>ticks;
        internal void Advance(int milliseconds)=>ticks+=milliseconds*TimeSpan.TicksPerMillisecond;
    }
}
