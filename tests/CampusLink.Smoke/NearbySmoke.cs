using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using CampusLink.Core;

internal static class NearbySmoke
{
    internal static async Task RunAsync(string sandbox,CancellationToken token)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        token=limit.Token;
        var mask=IPAddress.Parse("255.255.255.0");
        var hostIp=IPAddress.Loopback;
        var guestIp=IPAddress.Parse("127.0.0.2");
        var hostNetwork=new NearbySubnet(hostIp,mask);
        var guestNetwork=new NearbySubnet(guestIp,mask);
        var example=new NearbyBeacon(hostIp,49152,123456);
        var packet=NearbyDiscovery.Datagram(example);
        Check(NearbyBeacon.Decode(example.Encode())==example &&
            example.DeviceNumber=="123456" && NearbyDiscovery.ReadDatagram(packet,hostIp,[guestNetwork])==example &&
            NearbyDiscovery.ReadDatagram(packet,guestIp,[guestNetwork]) is null &&
            NearbyDiscovery.ReadDatagram(packet[..^1],hostIp,[guestNetwork]) is null &&
            NearbyDiscovery.ReadDatagram(packet,hostIp,[new(IPAddress.Parse("192.168.1.4"),mask)]) is null &&
            !hostNetwork.ContainsPeer(IPAddress.Parse("127.0.0.255")) && !hostNetwork.ContainsPeer(hostIp),
            "nearby discovery validates size, sender and subnet without sending device names");

        using (var udp=new UdpClient(new IPEndPoint(guestIp,0)))
        using (var announcement=new UdpClient(new IPEndPoint(hostIp,0)))
        using (var scan=CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var sighting=new TaskCompletionSource<NearbyBeacon>(TaskCreationOptions.RunContinuationsAsynchronously);
            var receive=NearbyDiscovery.ReceiveAsync(udp,[guestNetwork],b=>sighting.TrySetResult(b),scan.Token);
            var destination=(IPEndPoint)udp.Client.LocalEndPoint!;
            await announcement.SendAsync(packet[..^1],destination,token);
            await announcement.SendAsync(packet,destination,token);
            Check(await sighting.Task.WaitAsync(TimeSpan.FromSeconds(4),token)==example,
                "local UDP discovery reads the advertised endpoint and skips malformed datagrams");
            scan.Cancel();
            await Fail<OperationCanceledException>(()=>receive);
        }

        using (var host=new NearbyPairingHost([hostNetwork],hostIp))
        {
            var beacon=new NearbyBeacon(hostIp,host.Port,host.Tag);
            var accept=host.AcceptAsync(token);
            await Fail<AuthenticationException>(async ()=>{using var wrong=await NearbyPairingChannel.ConnectAsync(beacon with {Tag=beacon.Tag^1},guestNetwork,token);});
            using var join=await NearbyPairingChannel.ConnectAsync(beacon,guestNetwork,token);
            using var opened=await accept;
            Check(join.Code==opened.Code && join.Code.Length==9 && join.Code[4]==' ' &&
                join.Code.Where(c=>c!=' ').All(char.IsAsciiDigit),"route tag rejects a different certificate and both screens receive the same code");
            await Fail<InvalidOperationException>(()=>join.SendAsync(new("未批准","未经同意的地址"),token));
            var refused=await Task.WhenAll(opened.ConfirmAsync((_,_)=>Task.FromResult(false),token),
                join.ConfirmAsync(async (_,ct)=>{await Task.Delay(Timeout.InfiniteTimeSpan,ct);return true;},token));
            Check(refused.All(value=>!value),"one side's rejection immediately stops both sides without exchanging network descriptions");
            await Fail<InvalidOperationException>(()=>join.ReceiveAsync(token));
        }

        using var pair=new NearbyPairingHost([hostNetwork],hostIp);
        var incoming=pair.AcceptAsync(token);
        using var client=await NearbyPairingChannel.ConnectAsync(new(hostIp,pair.Port,pair.Tag),guestNetwork,token);
        using var server=await incoming;
        var allow=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientApproval=client.ConfirmAsync((_,_)=>Task.FromResult(true),token);
        var serverApproval=server.ConfirmAsync((_,ct)=>allow.Task.WaitAsync(ct),token);
        await Fail<InvalidOperationException>(()=>client.ReceiveAsync(token));
        Check(!clientApproval.IsCompleted,"one approval alone cannot open WebRTC signaling");
        allow.SetResult(true);
        Check((await Task.WhenAll(clientApproval,serverApproval)).All(value=>value),"both explicit approvals unlock only this local TLS session");
        if (!OperatingSystem.IsWindows()) return;

        using var hostRtc=new BrowserRtc(true,useStun:false);
        using var guestRtc=new BrowserRtc(false,useStun:false);
        using var sender=new BrowserTransfers(Path.Combine(sandbox,"nearby-sender"));
        using var receiver=new BrowserTransfers(Path.Combine(sandbox,"nearby-receiver"),
            workspace:new WorkspaceFiles(Path.Combine(sandbox,"nearby-received-files")));
        await server.SendAsync(new("电脑甲",await hostRtc.LocalDescriptionAsync(true,token)),token);
        var offer=await client.ReceiveAsync(token);
        guestRtc.RemoteDescription(offer.Sdp,true);
        await client.SendAsync(new("电脑乙",await guestRtc.LocalDescriptionAsync(false,token)),token);
        var answer=await server.ReceiveAsync(token);
        hostRtc.RemoteDescription(answer.Sdp,false);
        await Task.WhenAll(sender.AttachAsync(hostRtc,token),receiver.AttachAsync(guestRtc,token));
        var stored=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.IncomingChanged+=row=>{if(row is {Kind:"file",Status:"done"}) stored.TrySetResult(row.Path);};
        string source=Path.Combine(sandbox,"nearby-test.txt");
        await File.WriteAllTextAsync(source,"无需外网的传输",token);
        await sender.SendAsync(await sender.PrepareAsync(source,"file","附近.txt",token),false,token);
        Check(offer.Name=="电脑甲" && answer.Name=="电脑乙" && !offer.Sdp.Contains(" typ srflx") && !answer.Sdp.Contains(" typ srflx") &&
            await File.ReadAllTextAsync(await stored.Task.WaitAsync(token),token)=="无需外网的传输",
            "nearby pairing exchanges SDP over local TLS and delivers a file over host-only WebRTC");
    }

    private static void Check(bool condition,string label)
    {
        if(!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS "+label);
    }

    private static async Task Fail<T>(Func<Task> action) where T:Exception
    {
        try { await action(); }
        catch(T) { return; }
        throw new InvalidOperationException("Expected "+typeof(T).Name);
    }
}
