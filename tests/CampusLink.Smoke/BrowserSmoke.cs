using CampusLink.Core;

internal static class BrowserSmoke
{
    private static TaskCompletionSource<BrowserIncoming> Receive(BrowserTransfers service)
    {
        var done=new TaskCompletionSource<BrowserIncoming>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.IncomingChanged += row =>
        {
            if(row.Status=="waiting") _=Task.Run(async () => {
                try { await service.DecideAsync(row,true); }
                catch(Exception e){ done.TrySetException(e); }
            });
            if(row.Status=="done") done.TrySetResult(row);
        };
        return done;
    }

    internal static async Task RunNativeAsync(string sandbox,CancellationToken token)
    {
        using var host=new BrowserRtc(true);
        using var guest=new BrowserRtc(false);
        using var a=new BrowserTransfers(Path.Combine(sandbox,"rtc-a"));
        using var b=new BrowserTransfers(Path.Combine(sandbox,"rtc-b"));
        guest.RemoteDescription(await host.LocalDescriptionAsync(true,token),true);
        host.RemoteDescription(await guest.LocalDescriptionAsync(false,token),false);
        await Task.WhenAll(a.AttachAsync(host,token),b.AttachAsync(guest,token));
        var file=new byte[703517];
        new Random(42).NextBytes(file);
        var path=Path.Combine(sandbox,"native-browser-test.bin");
        await File.WriteAllBytesAsync(path,file,token);
        var received=Receive(b);
        await a.SendAsync(await a.PrepareAsync(path,"file","跨平台.bin",token),false,token);
        var result=await received.Task.WaitAsync(TimeSpan.FromSeconds(8),token);
        var contents=await File.ReadAllBytesAsync(result.Path,token);
        if(!file.SequenceEqual(contents))
            throw new InvalidOperationException("Native WebRTC transfer contents differ.");
        Console.WriteLine("PASS native WebRTC ICE/DTLS/SCTP, explicit consent, and windowed file integrity");
    }

    internal static async Task RunProbeAsync(string sandbox,bool cloud,bool join,CancellationToken token)
    {
        using var host=new BrowserRtc(!join);
        using var transfers=new BrowserTransfers(Path.Combine(sandbox,"browser-probe"));
        BrowserPairTicket? ticket=null;
        BrowserPairing? service=null;
        if(join)
        {
            Console.WriteLine("WAIT");
            var input=await Console.In.ReadLineAsync(token) ?? throw new IOException("Browser invite was not provided.");
            var invite=BrowserInvitation.Parse(WebInvitationLink.Parse(input));
            if(invite.Type!="offer") throw new IOException("Expected a browser invite.");
            host.RemoteDescription(invite.Sdp,true);
            var sdp=await host.LocalDescriptionAsync(false,token);
            Console.WriteLine("LINK "+(invite with { Type="answer",Name="Windows 原生测试",Sdp=sdp }).Link());
        }
        else if(cloud)
        {
            var description=await host.LocalDescriptionAsync(true,token);
            service=new(new Uri(Environment.GetEnvironmentVariable("CAMPUSLINK_TEST_ORIGIN") ?? BrowserPairing.DefaultService));
            ticket=await service.CreateAsync("Windows 原生测试",description,token);
            Console.WriteLine("CODE "+ticket.Code);
            while(true)
            {
                var state=await service.StatusAsync(ticket,token);
                if(state.Phase=="requested") await service.DecideAsync(ticket,true,token);
                if(state.Phase=="answered" && state.Sdp is { } answer) { host.RemoteDescription(answer,false); break; }
                await Task.Delay(1000,token);
            }
        }
        else
        {
            var description=await host.LocalDescriptionAsync(true,token);
            var offer=new BrowserInvitation(1,"offer",Guid.NewGuid(),"Windows 原生测试",DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),description);
            Console.WriteLine("LINK "+offer.Link());
            var input=await Console.In.ReadLineAsync(token) ?? throw new IOException("Browser answer was not provided.");
            var answer=BrowserInvitation.Parse(WebInvitationLink.Parse(input));
            if(answer.Type!="answer" || answer.Id!=offer.Id) throw new IOException("Browser answer id mismatch.");
            host.RemoteDescription(answer.Sdp,false);
        }
        await transfers.AttachAsync(host,token);
        if(ticket is not null && service is not null) await service.CancelAsync(ticket,token);
        Console.WriteLine("READY");
        var receive=Receive(transfers);
        var bytes=Enumerable.Repeat((byte)37,708001).ToArray();
        var path=Path.Combine(sandbox,"native-offer.bin");
        await File.WriteAllBytesAsync(path,bytes,token);
        await transfers.SendAsync(await transfers.PrepareAsync(path,"file","native-offer.bin",token),false,token);
        var back=await receive.Task.WaitAsync(TimeSpan.FromSeconds(30),token);
        if(back.Kind!="text" || await File.ReadAllTextAsync(back.Path,token)!="来自浏览器的文本")
            throw new IOException("Browser clipboard contents differ.");
        Console.WriteLine("DONE");
    }
}
