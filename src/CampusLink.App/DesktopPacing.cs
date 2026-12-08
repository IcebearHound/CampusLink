using System.Diagnostics;

namespace CampusLink.App;

/// <summary>Trades image size and JPEG quality for responsive delivery before reducing the frame cadence.</summary>
internal sealed class DesktopPacing
{
    internal readonly record struct Plan(int Edge,int Fps,int MotionQuality,int CreditFrames);
    private static readonly int[] Edges=[960,1280,1600,1920,2560];
    private const int MaxBytes=1024*1024;
    private readonly object gate=new();
    private readonly Queue<(int Sequence,long At,int Bytes)> waiting=[];
    private int level=Edges.Length-1, fps=60, quality=77, outstanding, samples, pressure, recovery;
    private double sendDelay, workTime, payload;
    private long lastChange=Stopwatch.GetTimestamp();
    private bool gpu;

    internal void SetCapture(bool accelerated)
    {
        lock (gate) gpu=accelerated;
    }

    internal Plan Next()
    {
        lock (gate)
        {
            var oldest=waiting.TryPeek(out var first) ? Stopwatch.GetElapsedTime(first.At).TotalMilliseconds : 0;
            if (oldest>220) Slow();
            // Absorb ordinary propagation delay, but drain stale frames before queuing new work.
            int credits=oldest>180 || sendDelay>130
                ? 2
                : Math.Clamp((int)Math.Ceiling(Math.Max(sendDelay,16)*fps/1000)+2,3,8);
            return new(Edges[level],fps,quality,credits);
        }
    }

    internal bool CanCapture(Plan plan,int buffered)
    {
        lock (gate)
            return waiting.Count<plan.CreditFrames && outstanding<MaxBytes && buffered<256*1024;
    }

    internal void Sent(int sequence,int bytes,double millis,bool motion,bool initial)
    {
        lock (gate)
        {
            waiting.Enqueue((sequence,Stopwatch.GetTimestamp(),bytes));
            outstanding+=bytes;
            // A resolution change begins with a full refresh. It should not train the steady-motion controller.
            if (initial) return;
            samples++;
            workTime=Smooth(workTime,millis,.15);
            payload=Smooth(payload,bytes,.12);
            if (motion)
            {
                if (payload>175*1024 && quality>56) quality--;
                else if (payload<105*1024 && quality<82) quality++;
            }

            bool slow=workTime>(fps>=60 ? 17 : 1000d/fps*.92) || sendDelay>115 ||
                motion && waiting.Count>=4 && payload>245*1024;
            pressure=slow ? pressure+1 : Math.Max(0,pressure-1);
            if (pressure>=7) { Slow(); return; }

            double headroom=fps==120 ? 8 : 13;
            bool canGrow=(!motion || workTime<8 && payload<145*1024) && workTime<headroom && sendDelay<55;
            recovery=canGrow ? recovery+1 : 0;
            if (recovery<32 || Stopwatch.GetElapsedTime(lastChange).TotalMilliseconds<1900) return;

            if (fps<60) { fps=fps<30 ? 30 : 60; Changed(); }
            else if (level<Edges.Length-1)
            {
                double growth=Edges[level+1]/(double)Edges[level];
                if (!motion || workTime*growth*growth<13) { level++; Changed(); }
            }
            else if (fps<120 && gpu && workTime<8.0 && sendDelay<36 && payload<155*1024)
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
            sendDelay=Smooth(sendDelay,Stopwatch.GetElapsedTime(first.At).TotalMilliseconds,.15);
        }
    }

    private void Slow()
    {
        if (Stopwatch.GetElapsedTime(lastChange).TotalMilliseconds<(samples>12 ? 840 : 1000)) return;
        if (fps>60) fps=60;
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
        lastChange=Stopwatch.GetTimestamp();
    }

    private static double Smooth(double previous,double value,double weight) =>
        previous==0 ? value : (1-weight)*previous+weight*value;
}
