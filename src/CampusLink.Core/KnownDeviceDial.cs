using System.Net.NetworkInformation;

namespace CampusLink.Core;

/// <summary>Delivers a user-initiated paired offer, waking the peer once if its mailbox is unreachable.</summary>
internal static class KnownDeviceDial
{
    internal static async Task SendAsync(Func<CancellationToken,Task> post,Task peerReached,
        Func<CancellationToken,Task>? wake,bool expectsReceipt,CancellationToken ct,
        TimeSpan? receiptWindow=null,TimeSpan? retryInterval=null)
    {
        bool delivered=false;
        try { await post(ct); delivered=true; }
        catch (KnownDeviceOfflineException) when (wake is not null) { }

        if (wake is null || peerReached.IsCompleted ||
            delivered && (!expectsReceipt || await Reached(peerReached,receiptWindow ?? TimeSpan.FromSeconds(6),ct))) return;

        ct.ThrowIfCancellationRequested();
        if (peerReached.IsCompleted) return;
        try { await wake(ct); }
        catch (Exception ex) when (ex is IOException or NetworkInformationException)
        {
            if (delivered) return; // The connection might still be awaiting a reply; don't replace that with a Wake-on-LAN error.
            throw new IOException("对方未在线。"+ex.Message,ex);
        }

        using var window=CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(TimeSpan.FromSeconds(34));
        try
        {
            while (!await Reached(peerReached,retryInterval ?? TimeSpan.FromSeconds(4),window.Token))
            {
                try
                {
                    await post(window.Token);
                    if (!expectsReceipt) return;
                }
                catch (KnownDeviceOfflineException) { }
            }
            return;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

        ct.ThrowIfCancellationRequested();
        if (!peerReached.IsCompleted)
            throw new IOException("已发送局域网唤醒信号，但对方仍未上线。请确认两台电脑在同一局域网、对方支持网络唤醒且 CampusLink 正在运行。");
    }

    private static async Task<bool> Reached(Task peerReached,TimeSpan wait,CancellationToken ct)
    {
        try { await peerReached.WaitAsync(wait,ct); return true; }
        catch (TimeoutException) { return false; }
    }
}
