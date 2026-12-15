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
        var root=Directory.CreateTempSubdirectory("campuslink-startup-");
        try
        {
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

    private static void Check(bool ok,string step)
    {
        if (!ok) throw new IOException("Managed stream startup: "+step);
    }
}
