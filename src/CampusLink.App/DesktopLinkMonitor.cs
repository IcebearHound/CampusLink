using System.Buffers.Binary;

namespace CampusLink.App;

internal readonly record struct DesktopLinkQuality(int Bars,double? LatencyMs,double? JitterMs,int TimeoutCount,int ProbeCount,
    int? ViewerQueueBytes,int? HostQueueBytes);

/// <summary>Short-window measurements on the reliable desktop channel, separate from rendered FPS.</summary>
internal sealed class DesktopLinkMonitor(TimeProvider? time=null)
{
    internal const byte QueueFeature=1<<4;
    private const byte QueueRequest=1;
    private static readonly TimeSpan ProbeDeadline=TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ProbeWindow=TimeSpan.FromSeconds(8);
    private static readonly TimeSpan QueueWindow=TimeSpan.FromSeconds(3);
    private readonly TimeProvider clock=time ?? TimeProvider.System;
    // The RTC reader records replies while the UI samples and expires probes.
    private readonly Lock gate=new();
    private readonly Queue<(long At,double? Millis,int? HostQueue)> probes=[];
    private readonly Queue<(long At,int Bytes)> viewerQueue=[];
    private long? pending;
    private bool hasReply;

    internal void Tick(int queuedBytes)
    {
        using var held=gate.EnterScope();
        long now=clock.GetTimestamp();
        if (pending is { } sent && clock.GetElapsedTime(sent,now)>=ProbeDeadline)
        {
            pending=null;
            probes.Enqueue((now,null,null));
        }
        while (probes.TryPeek(out var probe) && clock.GetElapsedTime(probe.At,now)>=ProbeWindow) probes.Dequeue();
        while (viewerQueue.TryPeek(out var sample) && clock.GetElapsedTime(sample.At,now)>=QueueWindow) viewerQueue.Dequeue();
        if (IsQueueSize(queuedBytes)) viewerQueue.Enqueue((now,queuedBytes));
    }

    internal int StartProbe(Span<byte> body,bool requestQueue)
    {
        using var held=gate.EnterScope();
        if (pending.HasValue) return 0;
        long stamp=clock.GetTimestamp();
        pending=stamp;
        BinaryPrimitives.WriteInt64LittleEndian(body,stamp);
        if (!requestQueue) return sizeof(long);
        body[sizeof(long)]=QueueRequest;
        return sizeof(long)+1;
    }

    internal void CancelProbe() { lock (gate) pending=null; }

    internal bool ReceiveReply(ReadOnlySpan<byte> body)
    {
        using var held=gate.EnterScope();
        if (body.Length is not (sizeof(long) or sizeof(long)+sizeof(int)) || pending is not { } sent ||
            BinaryPrimitives.ReadInt64LittleEndian(body)!=sent) return false;
        long now=clock.GetTimestamp();
        var elapsed=clock.GetElapsedTime(sent,now);
        if (elapsed>=ProbeDeadline) return false; // Keep it pending so Tick counts the timeout once.
        int queued=body.Length==sizeof(long) ? -1 : BinaryPrimitives.ReadInt32LittleEndian(body[sizeof(long)..]);
        pending=null;
        hasReply=true;
        probes.Enqueue((now,elapsed.TotalMilliseconds,IsQueueSize(queued) ? queued : null));
        return true;
    }

    // Old viewers send the timestamp alone and must get exactly those eight bytes back.
    internal static int WriteReply(ReadOnlySpan<byte> request,int queuedBytes,Span<byte> reply)
    {
        if (request.Length==sizeof(long))
        {
            request.CopyTo(reply);
            return sizeof(long);
        }
        if (request.Length!=sizeof(long)+1 || request[sizeof(long)]!=QueueRequest) return 0;
        request[..sizeof(long)].CopyTo(reply);
        BinaryPrimitives.WriteInt32LittleEndian(reply[sizeof(long)..],IsQueueSize(queuedBytes) ? queuedBytes : -1);
        return sizeof(long)+sizeof(int);
    }

    internal DesktopLinkQuality Snapshot()
    {
        using var held=gate.EnterScope();
        long now=clock.GetTimestamp();
        List<double> values=[];
        double? previous=null;
        double variation=0;
        int changes=0, missed=0;
        int? remotePeak=null;
        foreach (var probe in probes)
        {
            if (clock.GetElapsedTime(probe.At,now)>=ProbeWindow) continue;
            if (probe.Millis is { } current)
            {
                values.Add(current);
                if (previous is { } prior) { variation+=Math.Abs(current-prior); changes++; }
                if (probe.HostQueue is { } host && clock.GetElapsedTime(probe.At,now)<QueueWindow)
                    remotePeak=Math.Max(remotePeak ?? 0,host);
            }
            else missed++;
            previous=probe.Millis;
        }
        values.Sort();
        double? rtt=values.Count>0 ? (values[values.Count/2]+values[(values.Count-1)/2])/2 : null;
        double? jitter=changes>0 ? variation/changes : null;
        int? localPeak=null;
        foreach (var sample in viewerQueue)
            if (clock.GetElapsedTime(sample.At,now)<QueueWindow) localPeak=Math.Max(localPeak ?? 0,sample.Bytes);
        int peak=Math.Max(localPeak ?? 0,remotePeak ?? 0);

        // Use the worst available metric: low RTT must not hide a growing send queue or missed probes.
        int queueBars=peak switch { >=256*1024=>1, >=192*1024=>2, >=96*1024=>3, _=>4 };
        int bars=rtt is { } ms
            ? Math.Min(Math.Min(ms switch { <=60=>4,<=120=>3,<=250=>2,_=>1 },
                jitter switch { >60=>1,>30=>2,>12=>3,_=>4 }),Math.Max(1,4-missed))
            : hasReply && missed>0 ? 1 : 0;
        // Real backlog also counts while probes are skipped or have not answered yet.
        if (queueBars<4) bars=bars==0 ? queueBars : Math.Min(bars,queueBars);
        return new(bars,rtt,jitter,missed,values.Count+missed,localPeak,remotePeak);
    }

    private static bool IsQueueSize(int bytes) => bytes is >=0 and <int.MaxValue;
}
