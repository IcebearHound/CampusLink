using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using CampusLink.App;

// Explicit opt-in on a disposable, interactive Windows desktop. Unlike the
// protocol fixtures this drives the actual portable releases over localhost.
internal static class VideoPauseProbe
{
    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint hwnd,uint message,nint wParam,nint lParam);

    internal static async Task RunAsync(CancellationToken token)
    {
        var root=Directory.CreateTempSubdirectory("CampusLink-Video-");
        try
        {
            var packages=root.CreateSubdirectory("StreamComponents");
            foreach (var component in new[] { BundledStreaming.Host,BundledStreaming.Client })
                File.Copy(Path.Combine("artifacts","stream-components",component.Archive),Path.Combine(packages.FullName,component.Archive));
            var bundle=new BundledStreaming(root.FullName,root.FullName);
            string server=await bundle.PrepareAsync(BundledStreaming.Host,token);
            string client=await bundle.PrepareAsync(BundledStreaming.Client,token,managedClient:true);
            using var host=await ManagedDesktopHost.StartAsync(root.FullName,server,
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),token,loopbackOnly:true);
            const string address="127.0.0.1:47989";
            Console.WriteLine("Loopback host running; pairing");
            string pin=RandomNumberGenerator.GetInt32(1000,10000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var pair=MoonlightStream.Command(client,address,true,MoonlightQuality.Adaptive,false);
            pair.ArgumentList.Add("--pin");
            pair.ArgumentList.Add(pin);
            using (var pairing=ManagedDesktopProcess.Start(pair))
            {
                if (!await host.ConfirmPinAsync(pin,"Loopback",token)) throw new IOException("No successful pairing.");
                while (await host.ClientCountAsync(token)==0) await Task.Delay(100,token);
                while (!pairing.Process.HasExited)
                {
                    await Task.Delay(500,token);
                    pairing.Process.Refresh();
                    if (!pairing.Process.HasExited && pairing.Process.MainWindowHandle is var dialog && dialog!=0)
                    {
                        // Dismiss only this process's pairing-success dialog.
                        PostMessage(dialog,0x100,0x1b,1);
                        PostMessage(dialog,0x101,0x1b,0);
                    }
                }
                if (pairing.Process.ExitCode!=0) throw new IOException("Pairing failed.");
            }
            Console.WriteLine("Paired; waiting for decoded keyframe");
            var command=MoonlightStream.ManagedCommand(client,address,new(new(1280,720),30),30,4000,false);
            foreach (var arg in new[] { "--video-decoder","software","--video-codec","H.264" })
                command.ArgumentList.Add(arg);
            using var viewer=ManagedDesktopProcess.Start(command);
            viewer.Process.ErrorDataReceived+=(_,e)=>
            {
                if (e.Data is not { } line) return;
                foreach (string stage in new[] { "Starting RTSP", "Failed to start", "Failed to connect",
                    "Connection terminated", "Failed to initialize", "No audio", "No video", "Unable to start" })
                    if (line.Contains(stage,StringComparison.OrdinalIgnoreCase)) Console.WriteLine($"Viewer: {stage}");
            };
            viewer.Process.BeginErrorReadLine();
            while (!viewer.VideoGate.Ready && !viewer.Process.HasExited) await Task.Delay(50,token);
            if (!host.VideoGate.Ready || !viewer.VideoGate.Ready) throw new IOException("Native video gates unavailable.");

            async Task<(long Id,long Frames)> Snapshot()
            {
                var data=await host.PerformanceSnapshotAsync(token);
                var session=data.GetProperty("sessions").EnumerateArray().Single(s=>
                    s.GetProperty("active").GetBoolean() && !s.GetProperty("control_only").GetBoolean());
                return (session.GetProperty("session_id").GetInt64(),
                    session.GetProperty("host_latency").GetProperty("frames_total").GetInt64());
            }

            await Task.Delay(1000,token);
            var initial=await Snapshot();
            if (initial.Frames<=0) throw new IOException("Missing video telemetry.");
            viewer.VideoGate.SetPaused(true);
            host.VideoGate.SetPaused(true);
            await Task.Delay(500,token); // Drain outstanding encoder submissions.
            var paused=await Snapshot();
            Console.WriteLine($"Paused at frame {paused.Frames}; crossing the 10 second UDP timeout");
            await Task.Delay(12000,token);
            if (initial.Id!=paused.Id || paused!=await Snapshot() || viewer.Process.HasExited || !viewer.VideoGate.Ready)
                throw new IOException("The video kept running or the native session ended.");
            var elapsed=Stopwatch.StartNew();
            viewer.VideoGate.SetPaused(false);
            host.VideoGate.SetPaused(false);
            var resumed=await Snapshot();
            while (resumed==paused && elapsed.ElapsedMilliseconds<2000)
            {
                await Task.Delay(20,token);
                resumed=await Snapshot();
            }
            if (resumed.Id!=paused.Id || resumed.Frames<=paused.Frames || viewer.Process.HasExited || !viewer.VideoGate.Ready)
                throw new IOException("No video recovery in the original session.");
            Console.WriteLine($"PASS same native session, no new frames for 12 s; next host frame observed after {elapsed.ElapsedMilliseconds} ms");
        }
        catch
        {
            // Report only known diagnostics, never publish pairing data or raw logs.
            foreach (var log in root.GetFiles("sunshine.log",SearchOption.AllDirectories))
            {
                string text=await File.ReadAllTextAsync(log.FullName);
                foreach (string stage in new[] { "Unable to find display", "No displays", "Failed to initialize",
                    "Failed to create", "No working encoder", "Unable to find any", "CLIENT CONNECTED",
                    "CLIENT DISCONNECTED", "Desktop Duplication", "Using encoder", "Encoder failed" })
                    if (text.Contains(stage,StringComparison.OrdinalIgnoreCase)) Console.WriteLine($"Host: {stage}");
            }
            throw;
        }
        finally
        {
            // The job handles close before Windows unloads the libraries.
            for (int i=0;root.Exists;i++)
            {
                try { root.Delete(true); break; }
                catch (IOException) when (i<20) { await Task.Delay(100); }
                catch (UnauthorizedAccessException) when (i<20) { await Task.Delay(100); }
            }
        }
    }
}
