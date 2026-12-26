using System.Diagnostics;

namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    private sealed record LinkCheck(Peer Peer,Guid Id,DesktopLinkMonitor Monitor);
    private LinkCheck? linkCheck;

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
            var request=new byte[sizeof(long)+1];
            for (int sample=0;sample<8;sample++)
            {
                if (disposed || linkCheck!=check) return null;
                int queued=wire.BufferedBytes;
                check.Monitor.Tick(queued);
                var quality=check.Monitor.Snapshot();
                // Three clean replies are enough for the automatic preset. Keep the
                // full probe window for jitter, queues and outstanding replies.
                if (EnoughLinkSamples(quality)) return quality;
                report(quality);
                if (sample<5 && queued<384*1024)
                {
                    int length=check.Monitor.StartProbe(request,requestQueue:true);
                    if (length>0 && !TrySend(peer,check.Id,DesktopMessage.LinkCheck,request.AsSpan(0,length))) return null;
                }
                // Leave time for the last probe to reach its one-second timeout.
                await Task.Delay(250,ct);
            }
            check.Monitor.Tick(wire.BufferedBytes);
            return check.Monitor.Snapshot();
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { return null; }
        finally { if (linkCheck==check) linkCheck=null; }
    }

    private async Task HandleLinkCheck(Peer peer,Guid id,DesktopMessage kind,ReadOnlyMemory<byte> body)
    {
        if (!peer.Wire.SupportsLinkCheck) return;
        if (kind==DesktopMessage.LinkCheckReply)
        {
            await main.Dispatcher.InvokeAsync(()=>
            {
                if (linkCheck is { } check && check.Peer==peer && check.Id==id)
                    check.Monitor.ReceiveReply(body.Span);
            });
            return;
        }

        // A preflight probe can be answered without opening or granting any remote session.
        int queued=peer.Wire.BufferedBytes;
        if (queued>=384*1024 || (peer.LastLinkCheck!=0 &&
            Stopwatch.GetElapsedTime(peer.LastLinkCheck)<TimeSpan.FromMilliseconds(175))) return;
        Span<byte> reply=stackalloc byte[sizeof(long)+sizeof(int)];
        if (DesktopLinkMonitor.WriteReply(body.Span,queued,reply) is not (>0 and var length)) return;
        peer.LastLinkCheck=Stopwatch.GetTimestamp();
        TrySend(peer,id,DesktopMessage.LinkCheckReply,reply[..length]);
    }
}
