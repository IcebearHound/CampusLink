using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private sealed class LinkClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        internal void Step(int ms) => ticks+=TimeSpan.FromMilliseconds(ms).Ticks;
    }

    private static void DesktopLinkPolicy()
    {
        var clock=new LinkClock();
        var link=new DesktopLinkMonitor(clock);
        var request=new byte[9];
        var reply=new byte[12];
        void Check(bool ok,string what)
        {
            if (!ok) throw new IOException("Desktop network quality: "+what);
        }
        DesktopLinkQuality Sample(int ms,int? queue=null)
        {
            link.Tick(0);
            int length=link.StartProbe(request,queue.HasValue);
            int response=DesktopLinkMonitor.WriteReply(request.AsSpan(0,length),queue ?? 0,reply);
            Check(length==(queue.HasValue ? 9 : 8) && response==(queue.HasValue ? 12 : 8),"probe size must match the peer's capability");
            Check(reply.AsSpan(0,8).SequenceEqual(request.AsSpan(0,8)),"the echoed timestamp changed");
            clock.Step(ms);
            Check(link.ReceiveReply(reply.AsSpan(0,response)),"matching reply rejected");
            Check(!link.ReceiveReply(reply.AsSpan(0,response)),"duplicate reply accepted");
            var result=link.Snapshot();
            clock.Step(1000-ms);
            return result;
        }

        Check(link.Snapshot().Bars==0,"no data must not show a healthy link");
        Check(Sample(10) is { Bars:4,LatencyMs:10,JitterMs:null,HostQueueBytes:null },"a fast legacy reply must work without host queue data");
        Check(Sample(54) is { Bars:2,LatencyMs:32,JitterMs:44 },"jitter alone must degrade a link with low median RTT");
        clock.Step(8000);
        Check(Sample(24,215*1024) is { Bars:2,LatencyMs:24,HostQueueBytes:215*1024 },"host queue alone must degrade a low-RTT link");
        Check(Sample(25,0).Bars==2,"a brief queue dip must not immediately erase a recent backlog");
        clock.Step(3000);
        Check(Sample(24,0) is { Bars:4,HostQueueBytes:0 },"the short queue window must recover after the backlog clears");

        link.Tick(400*1024);
        Check(link.Snapshot() is { Bars:1,TimeoutCount:0,ViewerQueueBytes:400*1024 },"local congestion must count even when the probe is skipped");
        clock.Step(4000);
        link.Tick(0);
        Check(link.Snapshot().TimeoutCount==0,"a skipped probe was counted as a timeout");
        for (int i=1;i<=3;i++)
        {
            int length=link.StartProbe(request,requestQueue:false);
            Check(length==8 && link.StartProbe(new byte[9],requestQueue:false)==0,"overlapping probes");
            BinaryPrimitives.WriteInt64LittleEndian(reply,BinaryPrimitives.ReadInt64LittleEndian(request)+1);
            Check(!link.ReceiveReply(reply.AsSpan(0,8)),"an unmatched timestamp was accepted");
            request.AsSpan(0,8).CopyTo(reply);
            clock.Step(1000);
            Check(!link.ReceiveReply(reply.AsSpan(0,8)),"late reply below the timeout metric");
            link.Tick(0);
            var result=link.Snapshot();
            Check(result.TimeoutCount==i && result.Bars==4-i,"confirmed timeouts must lower the signal");
        }
        clock.Step(8000);
        Check(Sample(24,0) is { Bars:4,TimeoutCount:0 },"expired timeouts must not affect the recovered link");
        clock.Step(8000);
        Check(link.Snapshot() is { Bars:0,LatencyMs:null,ProbeCount:0,HostQueueBytes:null },"stale readings must not stay on the HUD");

        link=new DesktopLinkMonitor(clock);
        Check(Sample(321).Bars==1,"RTT alone can still lower the signal");
        link=new DesktopLinkMonitor(clock);
        Check(link.StartProbe(request,requestQueue:false)==8,"could not reserve the first probe");
        link.CancelProbe();
        clock.Step(1000);
        link.Tick(int.MaxValue);
        Check(link.Snapshot() is { Bars:0,ProbeCount:0,ViewerQueueBytes:null },"a failed send and unavailable queue must not appear as network measurements");
        Check(link.StartProbe(request,requestQueue:false)==8,"could not retry a cancelled probe");
        clock.Step(1000);
        link.Tick(0);
        Check(link.Snapshot() is { Bars:0,TimeoutCount:1,ProbeCount:1 },"a never-confirmed peer must stay gray");
        Console.WriteLine("PASS link-quality policy: latency, jitter, timeout, local/host backlog, expiry, legacy probes and recovery.");
        CheckStreamingFrameRate();
        CheckSessionMetrics();
    }

    private static void CheckSessionMetrics()
    {
        var clock=new LinkClock();
        var native=new DesktopSessionMetrics(clock,streaming:false);
        native.NativeFrame(new(1,new(640,480,0,0,640,480),new byte[100_000]),sent:false);
        native.Presented();
        clock.Step(1000);
        native.Sample(new(4,20,null,0,1,null,null));
        native.NativeFrame(new(2,new(640,480,0,0,640,480),new byte[150_000]),sent:false);
        clock.Step(1000);
        var report=native.Finish("fixture",RemoteDesktop.Mode.Screen,false,"done",new(2,100,null,0,1,null,null));
        if (report is not { Bytes:250_000, AverageFps:.5, AverageMbps:1, Width:640, Height:480, AverageLatency:60 } ||
            report.QualitySeconds[4]!=1 || report.QualitySeconds[2]!=1 || report.Trend.Length!=2)
            throw new IOException("Native totals must count media bytes independently of successfully presented frames.");

        using var data=JsonDocument.Parse("""
            {"sessions":[
                {"active":false,"control_only":false},
                {"active":true,"control_only":true},
                {"active":true,"control_only":false,"width":1920,"height":1080,"fps":120,"bitrate_kbps":30000,
                 "measured_bitrate_kbps":8000,"host_latency":{"frames_total":48,"recent_fps":48.5}}
            ]}
            """);
        var sample=StreamPerformance.FromSunshine(data.RootElement);
        if (sample is not { Kbps:8000, Fps:48.5, Width:1920, Height:1080 } ||
            StreamPerformance.Decode(sample.Value.Encode())!=sample || StreamPerformance.Decode([1,2,3]) is not null)
            throw new IOException("Sunshine metrics must use observed rates and preserve them through the remote data channel.");
        using var invalid=JsonDocument.Parse("""{"sessions":[{"active":true,"control_only":false,"width":1920,"height":1080,"bitrate_kbps":30000}]}""");
        if (StreamPerformance.FromSunshine(invalid.RootElement) is not null)
            throw new IOException("A configured bitrate cannot be used as an observed rate.");

        var stream=new DesktopSessionMetrics(clock,streaming:true);
        stream.UpdateStream(sample.Value);
        clock.Step(1000);
        stream.Sample(default);
        if (stream.LiveStream!=sample) throw new IOException("The HUD lost a fresh stream sample.");
        clock.Step(3500);
        stream.Sample(default); // e.g. Moonlight is switching to a new FPS tier.
        if (stream.LiveStream is not null) throw new IOException("The HUD must clear stale stream values.");
        stream.UpdateStream(sample.Value with { Kbps=4000, Fps=31.5 });
        clock.Step(1000);
        var result=stream.Finish("fixture",RemoteDesktop.Mode.Streaming,true,"done",default);
        if (result is not { Bytes:1_500_000, AverageFps:40, AverageMbps:6, MediaSampleSeconds:2 } ||
            result.Duration.TotalSeconds!=5.5 || result.Trend[1].Mbps is not null)
            throw new IOException("A stale streaming sample filled a gap or an FPS switch reset the totals.");
        Console.WriteLine("PASS session metrics: native frame accounting, measured Sunshine samples, and missing intervals across streaming restarts.");
    }

    private static void CheckStreamingFrameRate()
    {
        var clock=new LinkClock();
        var rate=new MoonlightQualityPolicy(165,clock);
        void Check(bool ok,string what)
        {
            if (!ok) throw new IOException("Streaming FPS policy: "+what);
        }

        Check(MoonlightQualityPolicy.PoorConnection("00:00:12 - SDL Info (0): Connection status update: 1")==true &&
            MoonlightQualityPolicy.PoorConnection("00:00:22 - SDL Info (0): Connection status update: 0")==false &&
            MoonlightQualityPolicy.PoorConnection("Stream discussion: Connection status update: 1") is null,"unexpected loss status");
        var modes=MoonlightStream.ManagedResolutions(new(new(3840,2160),165),null,RemoteStreamPreset.Sharp);
        int Kbps()=>rate.Bitrate(RemoteStreamPreset.Sharp,modes);
        Check(Kbps()==80_000,"manual sharp mode must retain its initial cap");
        clock.Step(30_000);
        rate.ConnectionChanged(true);
        clock.Step(9000);
        Check(!rate.TryChange() && rate.Current==165,"brief congestion should stay at the current tier");
        rate.ConnectionChanged(false);
        rate.ConnectionChanged(true);
        clock.Step(10_000);
        Check(rate.TryChange() && rate.Current==150,"sustained loss should lower one tier");
        Check(Kbps()==60_000,"a saturated 4K launch must reduce the requested bitrate on a loss-driven restart");
        rate.ConnectionChanged(true);
        clock.Step(29_000);
        Check(!rate.TryChange(),"a downgrade must wait for the dwell period");
        clock.Step(1000);
        Check(rate.TryChange() && rate.Current==144,"continued loss should lower the next tier after the dwell");
        Check(Kbps()==45_000,"the second downgrade must continue to relieve pressure");
        clock.Step(90_000);
        rate.ObserveLink(new(3,70,25,0,8,0,0));
        Check(!rate.TryChange(),"jitter should defer recovery without lowering FPS");
        clock.Step(89_000);
        Check(!rate.TryChange(),"recovery should require 90 seconds");
        clock.Step(1000);
        Check(rate.TryChange() && rate.Current==150 && Kbps()==60_000,"a stable stream should recover one tier and its bitrate");
        rate.ConnectionChanged(true);
        clock.Step(30_000);
        Check(rate.TryChange() && rate.Current==144,"loss after a raise should lower the rate again");
        clock.Step(179_000);
        Check(!rate.TryChange(),"a failed raise must increase the recovery wait");
        clock.Step(1000);
        Check(rate.TryChange() && rate.Current==150,"the doubled recovery wait should expire");
        clock.Step(180_000);
        Check(rate.TryChange() && rate.Current==165,"should recover to the display's original tier");
        clock.Step(180_000);
        Check(!rate.TryChange(),"must never raise above the display's original tier");
        var low=new MoonlightQualityPolicy(60,clock,lastResolution:2);
        foreach (int resolution in new[] { 0,1,2 })
        {
            low.ConnectionChanged(true);
            clock.Step(30_000);
            Check(low.TryChange() && low.Current==30 && low.Resolution==resolution,
                "Only continued loss at 30 FPS should downscale the resolution.");
        }
        foreach (int resolution in new[] { 1,0 })
        {
            clock.Step(90_000);
            Check(low.TryChange() && low.Current==30 && low.Resolution==resolution,
                "Recovery should restore the source resolution before raising FPS.");
        }
        var weak=RemoteStreamPreset.SlowStart;
        var adaptive=new MoonlightQualityPolicy(165,clock,2,weak.MaxFps,weak.StartMaxFps);
        var good=new DesktopLinkQuality(4,3,1,0,8,0,0);
        void Observe(int seconds,DesktopLinkQuality link,double? fps)
        {
            for (int i=0;i<seconds;i++) { clock.Step(1000); adaptive.ObserveLink(link,fps); }
        }
        Observe(95,good,null);
        Check(adaptive.Current==30 && !adaptive.TryChange(),"no upgrade on good control RTT alone");
        Observe(89,good,30);
        Observe(1,good with {TimeoutCount=1},30);
        Observe(89,good,30);
        Check(!adaptive.TryChange(),"a probe timeout should reset the healthy video window");
        clock.Step(20_000);
        adaptive.ObserveLink(good,30);
        Check(!adaptive.TryChange(),"a gap in observations is not sustained recovery");
        Observe(90,good,30);
        Check(adaptive.TryChange() && adaptive.Current==60 && adaptive.Bitrate(weak,modes)<=12_000,
            "a weak automatic start should recover to 60 FPS within its conservative bitrate ceiling");
        adaptive.ConnectionChanged(true);
        clock.Step(30_000);
        Check(adaptive.TryChange() && adaptive.Current==30 && adaptive.Bitrate(weak,modes)<=9_000,
            "video loss after recovery should reduce load again");
        var cautious=RemoteStreamPreset.Recommend(null);
        adaptive=new MoonlightQualityPolicy(180,clock,2,cautious.MaxFps,cautious.StartMaxFps);
        Observe(95,good,6);
        Check(adaptive.Current==60 && !adaptive.TryChange(),"an idle desktop should not reopen its video for high refresh");
        Observe(5,good,60);
        Check(adaptive.TryChange() && adaptive.Current==120 && adaptive.Bitrate(cautious,modes)==12_000,"busy stable video should move to 120 FPS without spending more bitrate");
        Observe(91,good,119);
        Check(adaptive.TryChange() && adaptive.Current==180 && adaptive.Bitrate(cautious,modes)==12_000,"shortcut connections should be able to reach 180 FPS");
        adaptive.ConnectionChanged(true);
        clock.Step(30_000);
        Check(adaptive.TryChange() && adaptive.Current==120 && adaptive.Bitrate(cautious,modes)==9_000,"failed high refresh must back off FPS and bitrate together");
        Observe(91,good,119);
        Check(!adaptive.TryChange(),"failed high-refresh trial should not immediately repeat");
        Observe(90,good,119);
        Check(adaptive.TryChange() && adaptive.Current==180,"stable video should recover after the longer wait");
        Console.WriteLine("PASS streaming FPS tiers, 180 Hz recovery, idle suppression and loss-driven bitrate backoff");
    }
}
