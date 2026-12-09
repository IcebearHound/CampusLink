using CampusLink.Core;

internal static class KnownDeviceDialSmoke
{
    internal static async Task RunAsync(CancellationToken ct)
    {
        int sent=0,wakes=0;
        var reached=new TaskCompletionSource();
        Task Wake(CancellationToken token) { token.ThrowIfCancellationRequested(); wakes++; return Task.CompletedTask; }
        var shortWait=TimeSpan.FromMilliseconds(10);

        await KnownDeviceDial.SendAsync(_=>{ sent++; reached.SetResult(); return Task.CompletedTask; },
            reached.Task,Wake,true,ct);
        Check(sent==1 && wakes==0,"online peer should not wake");
        var awaitingConsent=new TaskCompletionSource();
        await KnownDeviceDial.SendAsync(_=>{ sent++; return Task.CompletedTask; },awaitingConsent.Task,Wake,false,ct);
        Check(sent==2 && wakes==0,"older online peer must still be able to ask for consent without waking");

        foreach (bool staleSocket in new[] {false,true})
        {
            sent=wakes=0;
            reached=new();
            await KnownDeviceDial.SendAsync(_=>{
                if (++sent==1)
                {
                    if (!staleSocket) throw new KnownDeviceOfflineException();
                    return Task.CompletedTask; // Service delivered, but the sleeping peer did not acknowledge.
                }
                Check(wakes==1,"retry must follow a single wake");
                reached.SetResult();
                return Task.CompletedTask;
            },reached.Task,Wake,true,ct,shortWait,shortWait);
            Check(wakes==1 && sent==2,"wake must resume the pending connection with one retry");
        }

        wakes=0;
        try
        {
            await KnownDeviceDial.SendAsync(_=>throw new InvalidOperationException("local relay failure"),
                awaitingConsent.Task,Wake,true,ct);
            throw new IOException("Expected a local relay failure.");
        }
        catch (InvalidOperationException) { }
        Check(wakes==0,"local signaling failure must not wake any device");

        try
        {
            await KnownDeviceDial.SendAsync(_=>throw new KnownDeviceOfflineException(),
                awaitingConsent.Task,null,false,ct);
            throw new IOException("Expected an offline error when background wake is disabled.");
        }
        catch (KnownDeviceOfflineException) { }
        Check(wakes==0,"background recovery may not wake the computer");

        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(ct);
        sent=0;
        try
        {
            await KnownDeviceDial.SendAsync(_=>{sent++; throw new KnownDeviceOfflineException();},
                awaitingConsent.Task,_=>{cancel.Cancel(); return Task.CompletedTask;},true,cancel.Token,shortWait,shortWait);
            throw new IOException("Expected cancellation while awaiting wake.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(sent==1,"cancel must stop wake polling");
        Console.WriteLine("PASS paired dial: online, older peer, offline, stale socket, single wake, retry, relay error and cancellation");
    }

    private static void Check(bool condition,string message)
    {
        if (!condition) throw new IOException(message);
    }
}
