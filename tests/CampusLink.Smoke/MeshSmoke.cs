using CampusLink.Core;

internal static class MeshSmoke
{
    internal static async Task RunProbeAsync(string sandbox,CancellationToken ct)
    {
        var service=new MeshPairing(new Uri(Environment.GetEnvironmentVariable("CAMPUSLINK_TEST_ORIGIN") ?? BrowserPairing.DefaultService));
        var ticket=await service.StartAsync("Windows 房主",null,ct);
        var peers=new Dictionary<string,(BrowserRtc Rtc,BrowserTransfers Engine,TaskCompletionSource<string> Answer,Task Link)>();
        var workspace=new WorkspaceFiles(Path.Combine(sandbox,"mesh-workspace"));
        var received=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var path=Path.Combine(sandbox,"Windows群发.txt");
        await File.WriteAllTextAsync(path,"Windows broadcasts directly",ct);
        Console.WriteLine("CODE "+ticket.Code);
        try
        {
            int after=-1;
            while (peers.Count!=2 || peers.Values.Any(p=>!p.Link.IsCompleted))
            {
                var snapshot=await service.StatusAsync(ticket,after,ct);
                after=snapshot.Revision;
                foreach (var p in snapshot.Pending) await service.DecideAsync(ticket,p.Id,true,ct);
                foreach (var p in snapshot.Peers)
                {
                    bool dial=string.CompareOrdinal(ticket.Id,p.Id)<0;
                    if (!peers.TryGetValue(p.Id,out var peer) && (dial || p.Offer is not null))
                    {
                        var rtc=new BrowserRtc(dial);
                        var engine=new BrowserTransfers(Path.Combine(sandbox,p.Id),workspace:workspace,autoAccept:false,clipboardEnabled:false);
                        engine.IncomingChanged+=row=>{
                            if (row.Status=="waiting") _=Accept(engine,row);
                            if (row.Status=="done") received.TrySetResult(File.ReadAllText(row.Path));
                        };
                        var reply=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                        var link=service.ConnectPeerAsync(ticket,p.Id,rtc,p.Offer,reply.Task,ct);
                        peers[p.Id]=peer=(rtc,engine,reply,Attach(link,engine,rtc,ct));
                    }
                    if (p.Answer is { } answer) peer.Answer?.TrySetResult(answer);
                }
            }
            await Task.WhenAll(peers.Values.Select(p=>p.Link));
            Console.WriteLine("READY");
            await Task.WhenAll(peers.Values.Select(async p=>{
                var item=await p.Engine.PrepareAsync(path,"file",Path.GetFileName(path),ct);
                await p.Engine.SendAsync(item,false,ct);
            }));
            Console.WriteLine("SENT");
            Console.WriteLine("RECEIVED "+await received.Task.WaitAsync(ct));
        }
        finally
        {
            foreach (var p in peers.Values) { p.Engine.Dispose(); p.Rtc.Dispose(); }
            using var leave=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await service.LeaveAsync(ticket,leave.Token); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Net.Http.HttpRequestException) { }
        }

        async Task Accept(BrowserTransfers engine,BrowserIncoming row)
        {
            try { await engine.DecideAsync(row,true); }
            catch (Exception ex) { received.TrySetException(ex); }
        }
    }
    private static async Task Attach(Task link,BrowserTransfers engine,BrowserRtc rtc,CancellationToken ct)
    {
        await link;
        await engine.AttachAsync(rtc,ct);
    }
}
