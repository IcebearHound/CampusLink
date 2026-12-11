namespace CampusLink.App;

internal readonly record struct DesktopSessionSample(double At, double? Fps, double? Mbps, double? Latency);

internal sealed record DesktopSessionReport(string Peer, RemoteDesktop.Mode Mode, bool Hosting, DateTimeOffset Started,
    TimeSpan Duration, string Outcome, int Width, int Height, double? AverageFps, double? AverageMbps, double? Bytes,
    double MediaSampleSeconds, double? AverageLatency, double[] QualitySeconds, DesktopSessionSample[] Trend);

/// <summary>Measures one authorized session, independent of viewer windows and streaming FPS switches.</summary>
internal sealed class DesktopSessionMetrics(TimeProvider clock, bool streaming)
{
    private const int TrendLimit = 180;
    private const double StreamSampleLifetime = 2.5;
    private readonly object gate = new();
    private readonly long start = clock.GetTimestamp();
    private readonly DateTimeOffset started = clock.GetLocalNow();
    private readonly Queue<DesktopSessionSample> trend = new(TrendLimit);
    private readonly double[] qualitySeconds = new double[5];
    private long nativeBytes, nativeFrames, previousBytes, previousFrames;
    private double last, streamAt, bitrateSeconds, streamBytes, fpsSeconds, frameEstimate, latencySeconds, latencyTotal;
    private int width, height;
    private StreamPerformance? stream;
    private bool finished;

    internal void NativeFrame(DesktopFrame frame, bool sent)
    {
        lock (gate)
        {
            if (finished) return;
            nativeBytes += frame.Image.Length;
            if (sent) nativeFrames++;
            width = frame.Region.Width;
            height = frame.Region.Height;
        }
    }

    internal void Presented()
    {
        lock (gate)
        {
            if (!finished) nativeFrames++;
        }
    }

    internal void UpdateStream(StreamPerformance sample)
    {
        lock (gate)
        {
            if (finished) return;
            stream = sample;
            streamAt = clock.GetElapsedTime(start).TotalSeconds;
            width = sample.Width;
            height = sample.Height;
        }
    }

    internal StreamPerformance? LiveStream
    {
        get
        {
            lock (gate) return finished ? null : FreshStream(clock.GetElapsedTime(start).TotalSeconds);
        }
    }

    internal void Sample(DesktopLinkQuality link)
    {
        lock (gate)
        {
            if (!finished) TakeSample(clock.GetElapsedTime(start).TotalSeconds, link);
        }
    }

    internal DesktopSessionReport Finish(string peer, RemoteDesktop.Mode mode, bool hosting, string outcome, DesktopLinkQuality link)
    {
        lock (gate)
        {
            var duration = clock.GetElapsedTime(start);
            TakeSample(duration.TotalSeconds, link);
            finished = true;
            var seconds = duration.TotalSeconds;
            var bytes = streaming ? bitrateSeconds > 0 ? streamBytes : (double?)null : nativeBytes;
            double? averageFps = streaming ? Divide(frameEstimate, fpsSeconds) : Divide(nativeFrames, seconds);
            double? averageMbps = bytes is { } total ? Divide(total * 8e-6, streaming ? bitrateSeconds : seconds) : null;
            return new(peer, mode, hosting, started, duration, outcome, width, height, averageFps, averageMbps, bytes,
                bitrateSeconds, Divide(latencyTotal, latencySeconds), (double[])qualitySeconds.Clone(), trend.ToArray());
        }
    }

    private void TakeSample(double now, DesktopLinkQuality link)
    {
        var elapsed = now - last;
        if (elapsed <= 0) return;
        // A suspended dispatcher is an unobserved interval, not a long period of good quality.
        var observed = Math.Min(elapsed, StreamSampleLifetime);
        qualitySeconds[link.Bars] += observed;
        qualitySeconds[0] += elapsed - observed;
        if (link.LatencyMs is { } latency)
        {
            latencyTotal += latency * observed;
            latencySeconds += observed;
        }

        double? fps = null, mbps = null;
        if (streaming)
        {
            if (FreshStream(now) is { } sample)
            {
                var covered = Math.Min(observed, now - Math.Max(last, streamAt - 1));
                if (covered > 0)
                {
                    mbps = sample.Kbps / 1000d;
                    bitrateSeconds += covered;
                    streamBytes += sample.Kbps * 125d * covered;
                    fps = sample.Fps;
                    if (fps is { } rate)
                    {
                        fpsSeconds += covered;
                        frameEstimate += rate * covered;
                    }
                }
            }
        }
        else
        {
            fps = (nativeFrames - previousFrames) / elapsed;
            mbps = (nativeBytes - previousBytes) * 8e-6 / elapsed;
            previousFrames = nativeFrames;
            previousBytes = nativeBytes;
        }
        // Do not let a tiny final interval dominate the chart's scale.
        if (elapsed >= .2 || trend.Count == 0)
        {
            if (trend.Count == TrendLimit) trend.Dequeue();
            trend.Enqueue(new(now, fps, mbps, link.LatencyMs));
        }
        last = now;
    }

    private StreamPerformance? FreshStream(double now) => now-streamAt<=StreamSampleLifetime ? stream : null;

    private static double? Divide(double value, double seconds) => seconds > 0 ? value / seconds : null;
}
