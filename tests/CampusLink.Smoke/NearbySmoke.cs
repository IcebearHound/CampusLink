using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.IO.Pipes;
using System.Security.Authentication;
using CampusLink.Core;

internal static class NearbySmoke
{
    internal static async Task RunAsync(string sandbox,CancellationToken token)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(40));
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

        // Three listening endpoints can receive the other two announcements
        // concurrently. Different source aliases keep the self-filter active.
        var localAddresses=new[] { hostIp,guestIp,IPAddress.Parse("127.0.0.3") };
        var nodes=localAddresses.Select(ip=>new UdpClient(new IPEndPoint(ip,0))).ToArray();
        using (var discovery=CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var seen=nodes.Select(_=>new ConcurrentDictionary<uint,NearbyBeacon>()).ToArray();
            var receiving=nodes.Select((node,i)=>NearbyDiscovery.ReceiveAsync(node,[new(localAddresses[i],mask)],
                beacon=>seen[i].TryAdd(beacon.Tag,beacon),discovery.Token)).ToArray();
            try
            {
                for (int i=0;i<nodes.Length;i++)
                {
                    var advertisement=NearbyDiscovery.Datagram(new(localAddresses[i],49152,(uint)i));
                    foreach (var destination in nodes)
                        await nodes[i].SendAsync(advertisement,(IPEndPoint)destination.Client.LocalEndPoint!,token);
                }
                var deadline=DateTime.UtcNow.AddSeconds(4);
                while (seen.Any(sightings=>sightings.Count<2) && DateTime.UtcNow<deadline) await Task.Delay(25,token);
                Check(seen.Select((sightings,i)=>sightings.Count==2 && !sightings.ContainsKey((uint)i)).All(x=>x),
                    "three scanning and advertising devices discover both other endpoints and ignore themselves");
            }
            finally
            {
                discovery.Cancel();
                foreach (var receive in receiving) await Fail<OperationCanceledException>(()=>receive);
                foreach (var node in nodes) node.Dispose();
            }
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
        await BluetoothTransport(sandbox,token);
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

        if (NearbyBluetoothSession.LocalCandidates(offer.Sdp) is not null && NearbyBluetoothSession.LocalCandidates(answer.Sdp) is not null)
        {
            using var lanOffer=new BrowserRtc(true,useStun:false);
            using var lanAnswer=new BrowserRtc(false,useStun:false);
            Check((await Task.WhenAll(
                NearbyBluetoothSession.NegotiateAsync(server,true,()=>lanOffer,[],new("电脑甲",true),token),
                NearbyBluetoothSession.NegotiateAsync(client,false,()=>lanAnswer,[],new("电脑乙",true),token))).All(transfer=>!transfer.Bluetooth),
                "both peers use IP when host-only WebRTC opens");
        }
    }

    private static async Task BluetoothTransport(string sandbox,CancellationToken token)
    {
        using var identity=new NearbyPairingIdentity();
        string pipe="campuslink-nearby-"+Guid.NewGuid().ToString("N");
        // Exercise the entire Bluetooth application protocol on a non-IP duplex stream.
        using var hostPipe=new NamedPipeServerStream(pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous,65536,65536);
        using var guestPipe=new NamedPipeClientStream(".",pipe,PipeDirection.InOut,PipeOptions.Asynchronous);
        await Task.WhenAll(hostPipe.WaitForConnectionAsync(token),guestPipe.ConnectAsync(token));
        var accepting=NearbyPairingChannel.AcceptStreamAsync(hostPipe,identity,true,token);
        using var guest=await NearbyPairingChannel.ConnectStreamAsync(guestPipe,identity.Tag,true,token);
        using var host=await accepting;
        Check(host.Bluetooth && guest.Bluetooth && host.Code==guest.Code,"Bluetooth pairing derives equal codes without IP");
        await Fail<InvalidOperationException>(()=>NearbyBluetoothSession.ExchangePreferenceAsync(guest,new("访客",true),token));
        await Fail<InvalidOperationException>(()=>Task.FromResult(host.TakeBluetoothTransport()));
        Check((await Task.WhenAll(host.ConfirmAsync((_,_)=>Task.FromResult(true),token),
            guest.ConfirmAsync((_,_)=>Task.FromResult(true),token))).All(value=>value),
            "both screens must approve before the Bluetooth transport is usable");

        var preferences=await Task.WhenAll(
            NearbyBluetoothSession.ExchangePreferenceAsync(host,new("主机",true),token),
            NearbyBluetoothSession.ExchangePreferenceAsync(guest,new("访客",true),token));
        Check(preferences[0].Name=="访客" && preferences[1].Name=="主机" && preferences.All(p=>p.PreferLan),
            "Bluetooth peers exchange names and transfer preferences after approval");
        await Task.WhenAll(
            Fail<IOException>(()=>NearbyBluetoothSession.NegotiateAsync(host,true,()=>throw new IOException("network unavailable"),[],new("主机",true),token)),
            Fail<IOException>(()=>NearbyBluetoothSession.NegotiateAsync(guest,false,DoNotUseIp,[],new("访客",true),token)));
        Check(true,"failed IP checks end the attempt without switching either peer to Bluetooth files");

        await Task.WhenAll(
            Fail<IOException>(()=>NearbyBluetoothSession.NegotiateAsync(host,true,DoNotUseIp,[],new("主机",true),token)),
            Fail<IOException>(()=>NearbyBluetoothSession.NegotiateAsync(guest,false,DoNotUseIp,[],new("访客",false),token)));
        Check(true,"one peer alone cannot switch a pairing to Bluetooth file transfer");

        var manual=await Task.WhenAll(
            NearbyBluetoothSession.NegotiateAsync(host,true,DoNotUseIp,[],new("主机",false),token),
            NearbyBluetoothSession.NegotiateAsync(guest,false,DoNotUseIp,[],new("访客",false),token));
        Check(manual[0] is { PeerName:"访客",Bluetooth:true } && manual[1] is { PeerName:"主机",Bluetooth:true },
            "both peers can explicitly opt in to Bluetooth files without an IP path");

        const string local="a=candidate:1 1 UDP 1 10.20.30.40 50000 typ host";
        const string ula="a=candidate:2 1 UDP 1 fd00::1234 50001 typ host";
        const string publicHost="a=candidate:3 1 UDP 1 8.8.8.8 50003 typ host";
        const string routedV6A="a=candidate:4 1 UDP 1 2001:db8:10::1 50004 typ host";
        const string routedV6B="a=candidate:4 1 UDP 1 2001:db8:20::2 50004 typ host";
        const string relay="a=candidate:5 1 UDP 1 192.168.1.4 50005 typ relay";
        const string mapped="a=candidate:6 1 UDP 1 ::ffff:192.168.1.5 50005 typ host";
        Check(NearbyBluetoothSession.LocalCandidates(string.Join('\n',local,ula,publicHost,routedV6A,routedV6B,relay,mapped))==
            string.Join('\n',local,ula,routedV6A,routedV6B) &&
            NearbyBluetoothSession.LocalCandidates(publicHost) is null &&
            NearbyBluetoothSession.LocalCandidates(publicHost,address=>address.Equals(IPAddress.Parse("8.8.8.8")))==publicHost,
            "Bluetooth pairing keeps routable IPv6 host candidates in different subnets, without opening public IPv4 or relays");

        using var sender=new BrowserTransfers(Path.Combine(sandbox,"radio-sender"),
            workspace:new WorkspaceFiles(Path.Combine(sandbox,"radio-sender-files")));
        using var receiver=new BrowserTransfers(Path.Combine(sandbox,"radio-receiver"),
            workspace:new WorkspaceFiles(Path.Combine(sandbox,"radio-receiver-files")));
        var hostTransport=host.TakeBluetoothTransport();
        var guestTransport=guest.TakeBluetoothTransport();
        host.Dispose();
        guest.Dispose();
        await Task.WhenAll(sender.AttachAsync(hostTransport,token),receiver.AttachAsync(guestTransport,token));
        Check(sender.Desktop is null && receiver.Desktop is null && sender.Clipboard is not null && receiver.Clipboard is not null,
            "Bluetooth exposes file and clipboard support without advertising remote desktop");
        await Task.WhenAll(
            Send(sender,receiver,"radio-outgoing.bin",new Random(201).NextBytes),
            Send(receiver,sender,"radio-incoming.bin",new Random(202).NextBytes));
        Check(true,"multi-window binary files travel in both directions on the confirmed Bluetooth transport");
        var disconnected=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Disconnected+=()=>disconnected.TrySetResult();
        sender.Disconnect();
        await disconnected.Task.WaitAsync(token);
        Check(receiver.Peer is null,"closing Bluetooth disconnects the peer");

        async Task Send(BrowserTransfers from,BrowserTransfers to,string name,Action<byte[]> fill)
        {
            var done=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            to.IncomingChanged+=row=>{if(row is {Kind:"file",Status:"done"} && row.Name==name) done.TrySetResult(row.Path);};
            var checkpoints=new List<long>();
            from.SentProgress+=(_,offset)=>checkpoints.Add(offset);
            byte[] bytes=new byte[BrowserTransfers.WindowBytes+BrowserTransfers.Chunk+37];
            fill(bytes);
            string source=Path.Combine(sandbox,name);
            await File.WriteAllBytesAsync(source,bytes,token);
            await from.SendAsync(await from.PrepareAsync(source,"file",name,token),false,token);
            if (!checkpoints.SequenceEqual(new long[] { 0,16*(16*1024-4),bytes.Length }))
                throw new IOException("Bluetooth file credits did not use whole TLS-sized frames.");
            if (!(await File.ReadAllBytesAsync(await done.Task.WaitAsync(token),token)).AsSpan().SequenceEqual(bytes))
                throw new IOException("Bluetooth file was not received intact.");
        }

        static BrowserRtc DoNotUseIp() => throw new InvalidOperationException("This negotiation must not start ICE.");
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
