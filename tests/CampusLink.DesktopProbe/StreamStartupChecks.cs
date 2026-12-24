using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CampusLink.App;

internal static class StreamStartupChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        CheckFirewallRules();
        int reads=0;
        Check(await RemoteDesktop.WaitForPairedClient(_=>Task.FromResult(++reads<3 ? 0 : 1),token)==1 && reads==3,
            "do not require another PIN while Sunshine publishes the first pairing");
        Check(await RemoteDesktop.WaitForPairedClient(_=>Task.FromResult(2),token)==2,
            "never retry past ambiguous client registrations");
        var actual=await StreamFirewall.InspectAsync(Profile.DefaultRoot);
        Console.WriteLine("Local read-only firewall check: "+(actual?.ToString() ?? "unavailable"));
        var root=Directory.CreateTempSubdirectory("campuslink-startup-");
        try
        {
            await StreamingDesktopProbe.CheckAppCatalogAsync(root.FullName,token);
            const string prefix="[2026-12-11 16:15:32.024]: Info: ";
            const string found=prefix+"Found H.264 encoder: h264_amf [amdvce]\r\n";
            const string connected=prefix+"CLIENT CONNECTED\r\n";
            string log=Path.Combine(root.FullName,"sunshine.log");
            Task<string?> Hint()=>StreamEncoderHint.ReadAsync(log,Path.Combine(root.FullName,"sunshine.exe"),token);
            Check(await Hint() is null,"first connection");
            await File.WriteAllTextAsync(log,found,token);
            Check(await Hint() is null,"probe without a connection");
            await File.AppendAllTextAsync(log,connected,token);
            Check(await Hint()=="amdvce","reuse a connected AMD backend");
            var config=root.CreateSubdirectory("config");
            var marker=Path.Combine(config.FullName,"encoder_probe_guard.txt");
            await File.WriteAllTextAsync(marker,"amdvce",token);
            Check(await Hint() is null && File.Exists(marker),"leave the driver crash guard to Foundation");
            File.Delete(marker);
            await File.WriteAllTextAsync(log,found.Replace("amdvce","software")+connected,token);
            Check(await Hint() is null,"do not pin software encoding");

            var size=new StreamSourceSize(2560,1600);
            var single=new StreamStartupProbe(size);
            var multi=new StreamStartupProbe(null);
            var otherSize=new StreamStartupProbe(new(1920,1080));
            const string capture=prefix+"Desktop resolution [2560x1600], Desktop format [DXGI]";
            foreach (var probe in new[]{single,multi,otherSize}) probe.Observe(capture);
            Check(single.Result.IsCompletedSuccessfully && await single.Result==size &&
                !multi.Result.IsCompleted && !otherSize.Result.IsCompleted,"single-screen readiness and topology fallback");
            multi.Observe(prefix+"Desktop resolution [1920x1080]");
            const string done=prefix+"[startup] encoder probe 4778 ms (at +6030 ms)";
            multi.Observe(done);
            otherSize.Observe(done);
            Check(await multi.Result is null && await otherSize.Result==size,"ambiguous vs. consistent probe results");
            var late=new StreamStartupProbe(size);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            var waiting=late.WaitForSizeAsync(deadline.Token,token);
            deadline.Cancel();
            Check(await waiting is null,"a late display size must not fail a ready host");
            late.Observe(capture);
            Check(await late.Result is null,"do not change the selected size after fallback");
            using var session=new CancellationTokenSource();
            using var startup=CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            var canceled=new StreamStartupProbe(size).WaitForSizeAsync(startup.Token,session.Token);
            session.Cancel();
            try { await canceled; throw new IOException("Session cancellation was treated as display fallback."); }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { }
            single.Observe(prefix+"CLIENT DISCONNECTED");
            Check(single.ClientDisconnected,"observe a live disconnect after startup");
            single.Observe(prefix+"CLIENT CONNECTED");
            Check(!single.ClientDisconnected,"a replacement client clears the disconnect");

            using var listener=new TcpListener(IPAddress.Loopback,0);
            listener.Start();
            int port=((IPEndPoint)listener.LocalEndpoint).Port;
            Check(await ManagedDesktopHost.PortsOccupiedAsync(port,0,token) &&
                  await ManagedDesktopHost.PortsOccupiedAsync(0,port,token),"detect both conflicting listeners");
            listener.Stop();
            var timer=Stopwatch.StartNew();
            Check(!await ManagedDesktopHost.PortsOccupiedAsync(port,0,token),"closed listener should allow launch");
            Console.WriteLine($"PASS managed stream startup: prior encoder, guarded fallback, capture readiness, free port check {timer.Elapsed.TotalMilliseconds:F1} ms");
        }
        finally { root.Delete(true); }
    }

    private static void CheckFirewallRules()
    {
        const StreamProfiles both=StreamProfiles.Both, home=StreamProfiles.Private;
        var absent=StreamFirewall.Evaluate([]);
        Check(absent==new StreamFirewallState(both,both,0),"both profiles on first use");
        var previous=StreamFirewall.Evaluate([new(6,4,"*",true,false),new(17,4,"*",true,false)]);
        Check(previous==new StreamFirewallState(home,home,0),"private network after public-only authorization");
        var repaired=StreamFirewall.Evaluate([new(6,4,"*",true,false),new(17,4,"*",true,false),
            new(6,2,"48010,47989,47984",true,false),new(17,2,"47998,47999,48000",true,false)]);
        Check(repaired.Missing==0 && !repaired.CanRepair,"do not elevate again after repair");
        Check(StreamFirewall.TcpPorts=="47984,47989,48010" && StreamFirewall.UdpPorts=="47998,47999,48000",
            "only streaming ports, never management");
        var limited=StreamFirewall.Evaluate([new(6,2,"*",false,false),new(17,4,"*",true,true)]);
        Check(!limited.CanRepair && limited.Restricted==both,"respect explicit blocks and scoped rules");
        var partial=StreamFirewall.Evaluate([new(6,6,"47984,47989",true,false),new(17,6,"*",true,false)]);
        Check(partial.Tcp==both && partial.Udp==0,"detect a missing RTSP port");
        var split=StreamFirewall.Evaluate([new(6,6,"47984,47989",true,false),new(6,6,"48010",true,false),
            new(17,6,"47998-48000",true,false)]);
        Check(split.Missing==0,"recognize existing split rules and ranges");
        Check(StreamFirewall.RepairElevated("invalid")==2,"never repair a different account's profile");
    }

    private static void Check(bool ok,string step)
    {
        if (!ok) throw new IOException("Managed stream startup: "+step);
    }
}
