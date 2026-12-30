using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CampusLink.App;
using CampusLink.Core;

internal static class StreamStartupChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        CheckFirewallRules();
        var clean=new DesktopLinkQuality(4,12,2,0,3,0,0);
        Check(RemoteDesktop.EnoughLinkSamples(clean) &&
            !RemoteDesktop.EnoughLinkSamples(clean with { ProbeCount=2 }) &&
            !RemoteDesktop.EnoughLinkSamples(clean with { Bars=3 }) &&
            !RemoteDesktop.EnoughLinkSamples(clean with { Bars=2,TimeoutCount=1 }) &&
            RemoteDesktop.EnoughLinkSamples(clean with { Bars=2,ProbeCount=5 }),
            "only finish early on clean links or after all five results");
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
            await CheckPreparationAsync(root,token);
            await StreamingDesktopProbe.CheckAppCatalogAsync(root.FullName,token);
            const string prefix="[2026-12-11 16:15:32.024]: Info: ";
            const string found=prefix+"Found H.264 encoder: h264_amf [amdvce]\r\n";
            const string connected=prefix+"CLIENT CONNECTED\r\n";
            string log=Path.Combine(root.FullName,"sunshine.log");
            Task<StreamEncoderHint?> Hint()=>StreamEncoderHint.ReadAsync(log,Path.Combine(root.FullName,"sunshine.exe"),token);
            Check(await Hint() is null,"first connection");
            await File.WriteAllTextAsync(log,found,token);
            Check(await Hint() is null,"probe without a connection");
            await File.AppendAllTextAsync(log,connected,token);
            Check(await Hint()==new StreamEncoderHint("amdvce",false),"reuse a connected AMD backend");
            const string hevc=prefix+"Found HEVC encoder: hevc_amf [amdvce]\r\n";
            const string create=prefix+"Creating encoder [hevc_amf], Color coding: SDR\r\n";
            const string frame=prefix+"First video packet sent: frame 1 (key frame)\r\n";
            await File.WriteAllTextAsync(log,create+found+hevc+connected+create,token);
            Check(await Hint() is { SkipAv1:false },"never infer the video format from probe or failed launch");
            await File.AppendAllTextAsync(log,frame,token);
            Check(await Hint() is { Backend:"amdvce",SkipAv1:true },"skip only unused AV1 after a working HEVC stream");
            await File.WriteAllTextAsync(log,found+hevc+connected+create.Replace("hevc","av1")+frame,token);
            Check(await Hint() is { SkipAv1:false },"keep AV1 for an AV1 peer");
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
            var clock=new Program.DesktopTestClock();
            var slow=new StreamStartupProbe(size,clock,preferredEncoder:"amdvce");
            slow.Observe(prefix+"Probing for supported encoders...");
            slow.Observe(prefix+"Trying encoder [amdvce]");
            clock.Advance(1);
            slow.Observe(capture);
            Check(!slow.Result.IsCompleted,"slow SDR capture must not race the saved-host serverinfo timeout");
            slow.Observe(capture);
            Check(slow.Result.IsCompletedSuccessfully && await slow.Result==size,"overlap the final probe pass with launch");
            foreach (var probe in new[]{single,multi,otherSize}) probe.Observe(capture);
            Check(single.Result.IsCompletedSuccessfully && await single.Result==size &&
                !multi.Result.IsCompleted && !otherSize.Result.IsCompleted,"single-screen readiness and topology fallback");
            multi.Observe(prefix+"Desktop resolution [1920x1080]");
            const string done=prefix+"[startup] encoder probe 4778 ms (at +6030 ms)";
            var fallback=new StreamStartupProbe(size,clock);
            fallback.Observe(prefix+"Probing for supported encoders...");
            fallback.Observe(prefix+"Trying encoder [nvenc]");
            clock.Advance(1);
            fallback.Observe(capture);
            fallback.Observe(prefix+"Encoder [nvenc] is not supported on this GPU");
            fallback.Observe(prefix+"Trying encoder [quicksync]");
            fallback.Observe(capture);
            Check(!fallback.Result.IsCompleted,"two rejected GPU candidates are not the SDR and HDR passes of a working encoder");
            fallback.Observe(prefix+"Encoder [quicksync] is not supported on this GPU");
            fallback.Observe(prefix+"Trying encoder [software]");
            fallback.Observe(capture);
            Check(!fallback.Result.IsCompleted,"a new fallback capture alone must not launch the viewer");
            var ready=fallback.WaitForSizeAsync(token,token);
            await Task.Delay(4200,token);
            Check(!ready.IsCompleted,"the optional display deadline must not bypass an ongoing encoder test");
            fallback.Observe(done);
            Check(await ready==size,"a completed fallback encoder should release the viewer");
            Console.WriteLine("PASS rejected GPU captures do not launch Moonlight during encoder fallback");
            multi.Observe(done);
            otherSize.Observe(done);
            Check(await multi.Result is null && await otherSize.Result==size,"ambiguous vs. consistent probe results");
            var late=new StreamStartupProbe(size);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            var waiting=late.WaitForSizeAsync(deadline.Token,token);
            deadline.Cancel();
            Check(await waiting is null,"a late display size must not fail a ready host");
            var stalled=new StreamStartupProbe(size,clock,preferredEncoder:"amdvce");
            stalled.Observe(prefix+"Trying encoder [software]");
            stalled.Observe(capture);
            try
            {
                await stalled.WaitForSizeAsync(deadline.Token,token);
                throw new IOException("An unfinished fallback encoder outlived the startup deadline.");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            var delayed=new StreamStartupProbe(size,clock);
            delayed.Observe(prefix+"Probing for supported encoders...");
            clock.Advance(1);
            delayed.Observe(capture);
            Check(await delayed.WaitForSizeAsync(deadline.Token,token)==size,"retain the verified size on a late final pass");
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
            single.Observe(prefix+"test-peer Ping Timeout");
            single.Observe(prefix+"Stopping streaming session 1 [client_uuid=test, reason=other]");
            Check(!single.ClientDisconnected,"a ping warning or unrelated stop is not a confirmed control timeout");
            single.Observe(prefix+"Stopping streaming session 1 [client_uuid=test, reason=control_timeout]");
            Check(single.ClientDisconnected,"Foundation can stop a timed-out stream without CLIENT DISCONNECTED");
            single.Observe(prefix+"CLIENT CONNECTED");
            Check(!single.ClientDisconnected,"a native reconnect clears the control timeout");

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

    private static async Task CheckPreparationAsync(DirectoryInfo root,CancellationToken token)
    {
        var packages=root.CreateSubdirectory("StreamComponents");
        var component=BundledStreaming.Client;
        string archive=Path.Combine(packages.FullName,component.Archive);
        var bundle=new BundledStreaming(root.FullName,root.FullName);
        var installs=Path.Combine(root.FullName,"stream-components");
        void Package(bool invalid)
        {
            using var zip=ZipFile.Open(archive,ZipArchiveMode.Create);
            zip.CreateEntry(component.Executable);
            zip.CreateEntry("portable.dat");
            zip.CreateEntry("qml/");
            for (int i=0;i<64;i++)
            {
                using var writer=new StreamWriter(zip.CreateEntry($"qml/group-{i%4}/{i}.qml").Open());
                writer.Write(i);
            }
            if (invalid) zip.CreateEntry("../outside.txt");
        }

        Package(invalid:true);
        try
        {
            await bundle.PrepareAsync(component,token,managedClient:true);
            throw new IOException("An invalid ZIP was published.");
        }
        catch (InvalidDataException) { }
        Check(Directory.GetFileSystemEntries(installs).Length==0,"no escaped, partial or staged files after a failed extraction");
        File.Delete(archive);
        Package(invalid:false);
        using var cancel=new CancellationTokenSource();
        cancel.Cancel();
        try
        {
            await bundle.PrepareAsync(component,cancel.Token,managedClient:true);
            throw new IOException("A canceled request installed a component.");
        }
        catch (OperationCanceledException) { }
        Check(Directory.GetFileSystemEntries(installs).Length==0,"no files after cancellation");
        var warm=bundle.WarmManagedClientAsync();
        var path=await bundle.PrepareAsync(component,token,managedClient:true);
        await warm;
        Check(File.Exists(path) && Directory.GetFileSystemEntries(installs).Length==1,"single atomic managed install");
        var previous=Path.Combine(installs,"managed-Moonlight-VPlus-Portable-x64-6.5.11");
        Check(Path.GetDirectoryName(path)==previous,"upgrade must use the previous profile");
        string saved=Path.Combine(previous,"Moonlight Game Streaming Project","Moonlight.ini");
        File.AppendAllText(saved,"\n[hosts]\n1\\hostname=existing\n");
        File.Delete(Path.Combine(previous,BundledStreaming.RevisionFile));
        File.WriteAllText(path,"legacy");
        await bundle.WarmManagedClientAsync();
        Check(new FileInfo(path).Length==0 && File.Exists(Path.Combine(previous,BundledStreaming.RevisionFile)) &&
            File.ReadAllText(saved).Contains("1\\hostname=existing",StringComparison.Ordinal),
            "upgrade the managed executable without discarding pairing state");
        for (int i=0;i<64;i++)
            Check(File.ReadAllText(Path.Combine(Path.GetDirectoryName(path)!,$"qml/group-{i%4}/{i}.qml"))==i.ToString(),
                "parallel ZIP readers must not mix entry data");
        Console.WriteLine("PASS managed preflight, concurrent first use, canceled extraction and rejected ZIP paths");
    }

    internal static async Task CheckLoopbackAsync(CancellationToken token)
    {
        var root=Directory.CreateTempSubdirectory("campuslink-linkcheck-");
        try
        {
            using var a=new BrowserRtc(true,useStun:false,desktopEnabled:true);
            using var b=new BrowserRtc(false,useStun:false,desktopEnabled:true);
            using var left=new BrowserTransfers(root.FullName);
            using var right=new BrowserTransfers(root.FullName);
            b.RemoteDescription(await a.LocalDescriptionAsync(true,token),true);
            a.RemoteDescription(await b.LocalDescriptionAsync(false,token),false);
            await Task.WhenAll(left.AttachAsync(a,token),right.AttachAsync(b,token));
            using var viewer=new RemoteDesktop(new(),_=>{});
            using var host=new RemoteDesktop(new(),_=>{});
            var peer=viewer.Track(left.Desktop,"Host")!;
            // A busy host may not attach its reader until the expired first
            // probe and the still-current retry are both waiting in the inbox.
            bool attached=false;
            var burst=await viewer.CheckLinkAsync(peer,token,quality=>
            {
                if (attached || quality.TimeoutCount!=1) return;
                attached=true;
                host.Track(right.Desktop,"Viewer");
            });
            Check(attached && burst is { TimeoutCount:1,LatencyMs:not null } && !host.SessionActive,
                $"an expired probe must not suppress the coalesced live retry: {burst}");
            Console.WriteLine("PASS delayed reader: retained the real timeout and measured the live retry");
            var timer=Stopwatch.StartNew();
            var sample=await viewer.CheckLinkAsync(peer,token,_=>{});
            Check(sample is { ProbeCount:>=3,LatencyMs:not null } && !viewer.SessionActive && !host.SessionActive,
                "preflight must measure the live channel without requesting control");
            Console.WriteLine($"PASS loopback preflight: {sample!.Value.ProbeCount} results in {timer.ElapsedMilliseconds} ms, {sample.Value.Bars} bars");
            // Both RTC readers remain live while the viewer's UI thread is busy
            // for longer than the one-second probe deadline.
            bool blocked=false;
            var busy=await viewer.CheckLinkAsync(peer,token,_=>
            {
                if (blocked) return;
                blocked=true;
                Thread.Sleep(1150); // Block only after sending, including on immediate recheck.
            });
            Check(blocked && busy is { TimeoutCount:0,ProbeCount:>=3,LatencyMs:not null },
                "a reply that arrived before the deadline must not time out behind a busy dispatcher");
            Console.WriteLine("PASS preflight during a busy dispatcher: no false timeouts");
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
