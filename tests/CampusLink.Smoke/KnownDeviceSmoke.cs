using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using CampusLink.Core;

internal static class KnownDeviceSmoke
{
    private const string Fixture="v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n";

    internal static void Crypto()
    {
        using var a=ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var b=ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var first=Device(a,RandomNumberGenerator.GetBytes(32),"设备 A");
        var second=Device(b,RandomNumberGenerator.GetBytes(32),"设备 B");
        var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var message=new KnownSignal(Guid.NewGuid(),"offer",now+60000,Fixture);
        var sealedOffer=KnownDeviceCrypto.Seal(a,second,first.Mailbox,message);
        var envelope=new KnownEnvelope(first.Mailbox,sealedOffer);
        if (!first.IsValid() || !second.IsValid() || KnownDeviceCrypto.Open(b,first,second.Mailbox,envelope,now)!=message ||
            KnownDeviceCrypto.Open(b,first,second.Mailbox,envelope,now+70000) is not null ||
            KnownDeviceCrypto.Open(b,first,first.Mailbox,envelope,now) is not null ||
            KnownDeviceCrypto.Open(b,second,second.Mailbox,envelope,now) is not null)
            throw new IOException("Known device signal is not pinned to a known peer, recipient and expiry.");
        var receipt=message with {Kind="received",Sdp=null};
        var sealedReceipt=KnownDeviceCrypto.Seal(b,first,second.Mailbox,receipt);
        if (KnownDeviceCrypto.Open(a,second,first.Mailbox,new(second.Mailbox,sealedReceipt),now)!=receipt ||
            (receipt with {Sdp=Fixture}).IsValid(now))
            throw new IOException("A reconnect receipt must be authenticated and distinct from a WebRTC answer.");
        string line="candidate:1 1 UDP 123 192.0.2.1 41234 typ host";
        var late=receipt with { Kind="ice",Trickle=true,Candidates=[line] };
        var encrypted=KnownDeviceCrypto.Seal(b,first,second.Mailbox,late);
        if (KnownDeviceCrypto.Open(a,second,first.Mailbox,new(second.Mailbox,encrypted),now) is not
            { Kind:"ice",Candidates:[var candidate] } || candidate!=line ||
            (late with {Trickle=false}).IsValid(now) || (late with {Sdp=Fixture}).IsValid(now) ||
            (late with {Candidates=[line+"\r\na=other"]}).IsValid(now) ||
            (late with {Candidates=Enumerable.Repeat(line,33).ToArray()}).IsValid(now) ||
            (late with {Kind="answer",Sdp=Fixture}).IsValid(now))
            throw new IOException("Supplemental candidates must be authenticated and separate from the original SDP.");
        byte[] tampered=Convert.FromBase64String(sealedOffer);
        tampered[^1]^=1;
        if (KnownDeviceCrypto.Open(b,first,second.Mailbox,envelope with {Sealed=Convert.ToBase64String(tampered)},now) is not null)
            throw new IOException("Tampered historical-device envelope was accepted.");
        if (!LocalWake.SameSubnet(IPAddress.Parse("10.7.2.44"),IPAddress.Parse("10.7.3.22"),IPAddress.Parse("255.255.254.0")) ||
            LocalWake.SameSubnet(IPAddress.Parse("10.7.2.44"),IPAddress.Parse("10.7.3.22"),IPAddress.Parse("255.255.255.0")))
            throw new IOException("Saved wake information was not constrained to the active subnet.");
        var localized=KnownDevice.NormalizeComputer("实验室电脑");
        if (!localized.StartsWith("xn--",StringComparison.Ordinal) || !(first with {Computer=localized}).IsValid() ||
            !(first with {Computer=""}).IsValid() || KnownDevice.NormalizeComputer("host /admin")!="")
            throw new IOException("Optional RDP hostname incorrectly changes the known device identity.");
        Console.WriteLine("PASS encrypted historical-device signaling, Unicode hostnames and local wake eligibility");
    }

    internal static async Task LateCandidatesAsync(string root,CancellationToken token)
    {
        using var left=new BrowserRtc(true,useStun:false,desktopEnabled:true);
        using var right=new BrowserRtc(false,useStun:false,desktopEnabled:true);
        using var a=new BrowserTransfers(root,rememberDevices:true);
        using var b=new BrowserTransfers(root,rememberDevices:true);
        // Hold back all actual addresses to make the second batch necessary, even on loopback.
        static string WithoutRoutes(string sdp)=>string.Join("\r\n",sdp.Split("\r\n")
            .Where(line=>!line.StartsWith("a=candidate:",StringComparison.Ordinal) && line!="a=end-of-candidates"));
        var offer=WithoutRoutes(await left.LocalDescriptionAsync(true,token,early:true));
        right.RemoteDescription(offer,true);
        var answer=WithoutRoutes(await right.LocalDescriptionAsync(false,token,early:true));
        left.RemoteDescription(answer,false);
        var forRight=await left.AdditionalCandidatesAsync(offer,token);
        var forLeft=await right.AdditionalCandidatesAsync(answer,token);
        if (forRight.Length==0 || forLeft.Length==0 ||
            (await left.AdditionalCandidatesAsync(offer+string.Concat(forRight.Select(c=>"a="+c+"\r\n")),token)).Length!=0)
            throw new IOException("Expected each missing route exactly once.");
        right.AddRemoteCandidates(forRight);
        left.AddRemoteCandidates(forLeft);
        await Task.WhenAll(a.AttachAsync(left,token),b.AttachAsync(right,token)).WaitAsync(TimeSpan.FromSeconds(8),token);
        if (a.Peer is null || b.Peer is null || a.Desktop?.SupportsTrust!=true || b.Desktop?.SupportsTrust!=true)
            throw new IOException("Candidate updates did not establish the original authenticated desktop and file link.");
        Console.WriteLine("PASS delayed ICE routes connect the original WebRTC peers with desktop trust intact");
        var routed=new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.KnownRouteReceived+=(_,msg)=>routed.TrySetResult(msg.PacketId);
        var packet=new KnownRoutePacket(Guid.NewGuid(),new string('a',64),new(new string('b',64),new string('A',8400)));
        if (!packet.IsValid() || a.SendKnownRoute(a.Connection!,packet) ||
            !a.SendKnownRoute(a.Connection!,packet with { Envelope=packet.Envelope with { Sealed=new string('A',100) } }) ||
            await routed.Task.WaitAsync(TimeSpan.FromSeconds(3),token)!=packet.PacketId)
            throw new IOException("Oversized optional signaling must not disconnect the working bridge.");
        Console.WriteLine("PASS oversized signaling skips the bridge and leaves its connection usable");
    }

    internal static async Task RelayAsync(Uri origin,string root,CancellationToken outer)
    {
        using var timer=CancellationTokenSource.CreateLinkedTokenSource(outer);
        timer.CancelAfter(TimeSpan.FromSeconds(50));
        var ct=timer.Token;
        using var a=ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var b=ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] asKey=RandomNumberGenerator.GetBytes(32), bsKey=RandomNumberGenerator.GetBytes(32);
        var first=Device(a,asKey,"历史设备 A");
        var second=Device(b,bsKey,"历史设备 B");

        // First pairing learns metadata on the existing data connection without uploading it to the relay.
        using (var host=new BrowserRtc(true,useStun:false))
        using (var guest=new BrowserRtc(false,useStun:false))
        using (var left=new BrowserTransfers(root,rememberDevices:true))
        using (var right=new BrowserTransfers(root,rememberDevices:true))
        {
            guest.RemoteDescription(await host.LocalDescriptionAsync(true,ct),true);
            host.RemoteDescription(await guest.LocalDescriptionAsync(false,ct),false);
            await Task.WhenAll(left.AttachAsync(host,ct),right.AttachAsync(guest,ct));
            var fromRight=left.ExchangeDeviceAsync(first,ct);
            var fromLeft=right.ExchangeDeviceAsync(second,ct);
            if (await fromRight is not { } savedRight || savedRight.Mailbox!=second.Mailbox || !savedRight.Networks.SequenceEqual(second.Networks) ||
                await fromLeft is not { } savedLeft || savedLeft.PublicKey!=first.PublicKey || savedLeft.RdpPort!=first.RdpPort)
                throw new IOException("Initial pairing did not exchange usable wake and RDP information.");
            Console.WriteLine("PASS first native pairing learns the address, MAC, RDP port and saved peer key");
        }

        var inboxA=Channel.CreateUnbounded<KnownEnvelope>();
        var inboxB=Channel.CreateUnbounded<KnownEnvelope>();
        var clientA=new KnownDeviceRelay(origin,Convert.ToHexStringLower(asKey));
        var clientB=new KnownDeviceRelay(origin,Convert.ToHexStringLower(bsKey));
        var receiverA=clientA.ListenAsync(msg=>inboxA.Writer.TryWrite(msg),ct);
        var receiverB=clientB.ListenAsync(msg=>inboxB.Writer.TryWrite(msg),ct);
        try
        {
            await Task.WhenAll(clientA.WaitAsync(ct),clientB.WaitAsync(ct));
            using var host=new BrowserRtc(true,useStun:false);
            using var guest=new BrowserRtc(false,useStun:false);
            using var left=new BrowserTransfers(root,rememberDevices:true);
            using var right=new BrowserTransfers(root,rememberDevices:true);
            long expires=DateTimeOffset.UtcNow.AddSeconds(70).ToUnixTimeMilliseconds();
            var offer=new KnownSignal(Guid.NewGuid(),"offer",expires,await host.LocalDescriptionAsync(true,ct));
            await clientA.SendAsync(second.Mailbox,KnownDeviceCrypto.Seal(a,second,first.Mailbox,offer),ct);
            var received=KnownDeviceCrypto.Open(b,first,second.Mailbox,await inboxB.Reader.ReadAsync(ct),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (received!=offer) throw new IOException("Saved-device offer was not authenticated by the receiver.");
            guest.RemoteDescription(received!.Sdp!,true);
            var answer=offer with {Kind="answer",Sdp=await guest.LocalDescriptionAsync(false,ct)};
            await clientB.SendAsync(first.Mailbox,KnownDeviceCrypto.Seal(b,first,second.Mailbox,answer),ct);
            var reply=KnownDeviceCrypto.Open(a,second,first.Mailbox,await inboxA.Reader.ReadAsync(ct),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (reply!=answer) throw new IOException("Saved-device answer was not delivered over the encrypted relay.");
            host.RemoteDescription(reply!.Sdp!,false);
            await Task.WhenAll(left.AttachAsync(host,ct),right.AttachAsync(guest,ct));
            if (left.Peer is null || right.Peer is null) throw new IOException("Saved devices did not establish a fresh direct connection.");
            Console.WriteLine("PASS a fresh direct connection after disconnect, negotiated by saved identities without re-entering a code");
        }
        finally
        {
            timer.Cancel();
            await Task.WhenAll(receiverA,receiverB);
        }
    }

    private static KnownDevice Device(ECDiffieHellman key,byte[] secret,string name) =>
        new(name,name.EndsWith('A') ? "Fixture-A" : "Fixture-B",KnownDeviceCrypto.Mailbox(secret),
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),3390,[new("192.0.2.21","24D09B19AB04")]);
}
