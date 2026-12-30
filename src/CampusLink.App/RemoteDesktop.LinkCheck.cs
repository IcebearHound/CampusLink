using System.Diagnostics;

namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    private sealed record LinkCheck(Peer Peer,Guid Id,DesktopLinkMonitor Monitor)
    {
        internal readonly TaskCompletionSource<DesktopLinkQuality> Finished=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private volatile LinkCheck? linkCheck;

    internal static bool EnoughLinkSamples(DesktopLinkQuality quality) =>
        quality is { Bars:4,ProbeCount:>=3,TimeoutCount:0 } or { ProbeCount:>=5 };

    internal async Task<DesktopLinkQuality?> CheckLinkAsync(Peer peer,CancellationToken token,Action<DesktopLinkQuality> report)
    {
        var wire=peer.Wire;
        if (disposed || !wire.SupportsLinkCheck || wire.Closed.IsCancellationRequested) return null;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(token,wire.Closed);
        var ct=stop.Token;
        var check=linkCheck=new(peer,Guid.NewGuid(),new DesktopLinkMonitor());
        try
        {
            await wire.WaitReadyAsync(ct).WaitAsync(TimeSpan.FromSeconds(1),ct);
            // A just-finished check can be restarted before the responder's
            // 175 ms rate limit has elapsed. Space the first probe as well.
            if (peer.LastLinkProbe!=0)
            {
                var cooldown=TimeSpan.FromMilliseconds(250)-Stopwatch.GetElapsedTime(peer.LastLinkProbe);
                if (cooldown>TimeSpan.Zero) await Task.Delay(cooldown,ct);
            }
            var request=new byte[sizeof(long)+1];
            for (int sample=0;;sample++)
            {
                if (disposed || linkCheck!=check) return null;
                int queued=wire.BufferedBytes;
                DesktopLinkQuality quality;
                int length;
                lock (check)
                {
                    check.Monitor.Tick(queued);
                    quality=check.Monitor.Snapshot();
                    if (sample==8 || EnoughLinkSamples(quality)) return quality;
                    length=sample<5 && queued<384*1024 ? check.Monitor.StartProbe(request,requestQueue:true) : 0;
                }
                if (length>0)
                {
                    if (!TrySend(peer,check.Id,DesktopMessage.LinkCheck,request.AsSpan(0,length))) return null;
                    peer.LastLinkProbe=Stopwatch.GetTimestamp();
                }
                report(quality);
                // Keep the cadence and timeout accounting, but don't hold the final
                // result for another quarter of a second after the reply arrives.
                var finished=check.Finished.Task;
                await Task.WhenAny(finished,Task.Delay(250,ct));
                ct.ThrowIfCancellationRequested();
                if (finished.IsCompleted && !disposed && linkCheck==check) return await finished;
            }
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { return null; }
        finally { if (linkCheck==check) linkCheck=null; }
    }

    private void HandleLinkCheck(Peer peer,Guid id,DesktopMessage kind,ReadOnlySpan<byte> body)
    {
        if (!peer.Wire.SupportsLinkCheck) return;
        if (kind==DesktopMessage.LinkCheckReply)
        {
            // Measure at receipt, not when WPF gets around to painting the dialog.
            if (linkCheck is { } check && check.Peer==peer && check.Id==id)
                lock (check)
                {
                    if (!check.Monitor.ReceiveReply(body)) return;
                    var quality=check.Monitor.Snapshot();
                    if (EnoughLinkSamples(quality)) check.Finished.TrySetResult(quality);
                }
            return;
        }

        // A preflight probe can be answered without opening or granting any remote session.
        int queued=peer.Wire.BufferedBytes;
        long now=Stopwatch.GetTimestamp();
        if (queued>=384*1024 || now<peer.NextLinkReply) return;
        Span<byte> reply=stackalloc byte[sizeof(long)+sizeof(int)];
        if (DesktopLinkMonitor.WriteReply(body,queued,reply) is not (>0 and var length)) return;
        // An ordered channel can deliver an expired probe and its live retry
        // together. Allow a burst of two, then refill one reply every 175 ms.
        peer.NextLinkReply=Math.Max(now,peer.NextLinkReply+Stopwatch.Frequency*175/1000);
        TrySend(peer,id,DesktopMessage.LinkCheckReply,reply[..length]);
    }
}
