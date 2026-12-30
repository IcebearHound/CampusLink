using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    internal sealed class DesktopTestClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        internal void Advance(int seconds) => Interlocked.Add(ref ticks,TimeSpan.FromSeconds(seconds).Ticks);
    }

    private static async Task DesktopTimeoutRetry(CancellationToken token)
    {
        var root=Directory.CreateTempSubdirectory("campuslink-desktop-timeout-");
        var main=new Window { Title="CampusLink timeout test",Width=420,Height=240 };
        try
        {
            using var local=new BrowserRtc(true,useStun:false,desktopEnabled:true);
            using var peer=new BrowserRtc(false,useStun:false,desktopEnabled:true);
            using var localFiles=new BrowserTransfers(root.FullName);
            using var peerFiles=new BrowserTransfers(root.FullName);
            peer.RemoteDescription(await local.LocalDescriptionAsync(true,token),true);
            local.RemoteDescription(await peer.LocalDescriptionAsync(false,token),false);
            await Task.WhenAll(localFiles.AttachAsync(local,token),peerFiles.AttachAsync(peer,token));
            var wire=peerFiles.Desktop ?? throw new IOException("No desktop channel.");
            await wire.WaitReadyAsync(token);
            await using var original=wire.ReadAsync(token).GetAsyncEnumerator();
            var incoming=original;
            var clock=new DesktopTestClock();
            var notices=new List<string>();
            using var remote=new RemoteDesktop(main,notices.Add,clock:clock);
            var tracked=remote.Track(localFiles.Desktop,"测试电脑",repair:localFiles.RepairDesktop) ?? throw new IOException("No tracked desktop peer.");
            var replacement=Channel.CreateUnbounded<DesktopTransport>();
            localFiles.DesktopReplaced+=(_,next)=>main.Dispatcher.InvokeAsync(() =>
            {
                var previous=tracked;
                tracked=remote.Track(next,"测试电脑",repair:localFiles.RepairDesktop)!;
                remote.ResumeAfterRepair(previous,tracked);
            });
            peerFiles.DesktopReplaced+=(_,next)=>replacement.Writer.TryWrite(next);
            main.Show();

            // A mixed result is not a silent lane. Use the original transport.
            remote.Request(tracked,RemoteDesktop.Mode.Screen,preflight:new(2,42,null,2,3,0,0));
            Guid first=await Read(DesktopMessage.Request);
            DesktopProtocol.Send(wire,DesktopMessage.Accept,first,[0]);
            DesktopProtocol.Send(wire,DesktopMessage.Features,first,[DesktopLinkMonitor.QueueFeature]);
            var firstViewer=remote.Viewer ?? throw new IOException("No viewer for first request.");
            await VerifyLinkProbe(first,firstViewer,215*1024,busyUi:true);

            // Stretch a partial frame across the silence deadline, with no host heartbeat.
            clock.Advance(4);
            var header=new byte[21];
            BinaryPrimitives.WriteInt32LittleEndian(header,1);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4),100_000);
            foreach (int offset in new[] {8,10,16,18})
                BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(offset),256);
            DesktopProtocol.Send(wire,DesktopMessage.Frame,first,header);
            DesktopProtocol.Send(wire,DesktopMessage.Pixels,first,new byte[32_000]);
            // An ordered probe reply confirms that the reader processed the fragment.
            await VerifyLinkProbe(first,firstViewer,260*1024);
            clock.Advance(4);
            remote.Request(tracked);
            if (notices.Count!=1 || !notices[0].Contains("请先结束") || remote.Viewer!=firstViewer)
                throw new IOException("An incomplete but progressing frame was mistaken for a dead session.");
            firstViewer.WindowState=WindowState.Minimized;
            remote.Request(tracked);
            if (notices.Count!=1 || remote.Viewer!=firstViewer || firstViewer.WindowState==WindowState.Minimized)
                throw new IOException("A minimized viewer should restore without a competing-session warning.");
            Console.WriteLine("PASS valid frame fragments keep the desktop alive across the silence deadline.");

            // Retry before the dispatcher can run the next watchdog tick; the old lane
            // is still carrying the unfinished frame, but the file connection is live.
            var previousFileLink=localFiles.Connection;
            clock.Advance(7);
            remote.Request(tracked);
            var old=wire;
            wire=await NextWire();
            await using var secondIncoming=wire.ReadAsync(token).GetAsyncEnumerator();
            incoming=secondIncoming;
            Guid second=await Read(DesktopMessage.Request);
            var secondViewer=remote.Viewer;
            if (secondViewer is null || secondViewer==firstViewer || firstViewer.IsVisible || !main.IsVisible ||
                second==first || !old.Closed.IsCancellationRequested || !ReferenceEquals(localFiles.Connection,previousFileLink) ||
                !notices.Any(n=>n.Contains("超时")) || !notices.Any(n=>n.Contains("重建远程桌面通道")))
                throw new IOException("An expired viewer blocked the retry: "+string.Join(" / ",notices));
            DesktopProtocol.Send(wire,DesktopMessage.End,first);
            DesktopProtocol.Send(wire,DesktopMessage.Accept,second,[0]);
            await VerifyLinkProbe(second,secondViewer,hostQueue:null);
            Console.WriteLine("PASS negotiated host queue and legacy RTT-only probe over the desktop channel.");

            // This time allow the watchdog to end the silent session without a user action.
            clock.Advance(7);
            await Read(DesktopMessage.End,second);
            if (remote.Viewer is not null || secondViewer.IsVisible || !main.IsVisible)
                throw new IOException("The timeout did not close the viewer and restore the workbench.");
            remote.Request(tracked);
            wire=await NextWire();
            await using var thirdIncoming=wire.ReadAsync(token).GetAsyncEnumerator();
            incoming=thirdIncoming;
            Guid waiting=await Read(DesktopMessage.Request);
            var waitingViewer=remote.Viewer ?? throw new IOException("No viewer waiting for a receipt.");
            if (!HasStatus(waitingViewer,"正在联系对方电脑…")) throw new IOException("The viewer falsely said the peer was responding.");
            DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,waiting);
            while (!HasStatus(waitingViewer,"对方已收到 · 等待回应…")) await Task.Delay(15,token);
            clock.Advance(30);
            remote.Request(tracked);
            await Read(DesktopMessage.End,waiting);
            Guid third=await Read(DesktopMessage.Request);
            if (third==waiting) throw new IOException("An expired approval wait blocked a new request.");
            DesktopProtocol.Send(wire,DesktopMessage.Accept,third,[0]);
            await Read(DesktopMessage.Pulse,third);
            Guid competing=Guid.NewGuid();
            DesktopProtocol.Send(wire,DesktopMessage.Request,competing);
            await Read(DesktopMessage.Decline,competing);
            if (remote.Viewer is null) throw new IOException("An incoming request replaced a healthy viewer.");

            clock.Advance(7);
            Guid offered=Guid.NewGuid();
            DesktopProtocol.Send(wire,DesktopMessage.Request,offered);
            await Read(DesktopMessage.End,third);
            var consent=await WaitWindow("远程协助请求",token);
            await Read(DesktopMessage.RequestReceived,offered);
            if (remote.Viewer is not null || !main.IsVisible)
                throw new IOException("The expired viewer blocked an incoming request.");
            Click(consent,"拒绝");
            await Read(DesktopMessage.Decline,offered);
            Guid badProof=Guid.NewGuid();
            DesktopProtocol.Send(wire,DesktopMessage.Request,badProof,new byte[155]);
            await Read(DesktopMessage.Decline,badProof);
            if (incoming.Current.Length!=DesktopProtocol.HeaderSize+1 || incoming.Current[^1]!=1)
                throw new IOException("An invalid stored proof was silently discarded or treated as ordinary consent.");
            Console.WriteLine("PASS Desktop timeout and immediate retry, confirmed delivery, trust rejection and workbench restoration.");

            // Leave both file links up, but swallow the whole first desktop request. A missing
            // receipt must reopen only the desktop lane and reissue exactly one fresh request.
            remote.Request(tracked);
            Guid lost=await Read(DesktopMessage.Request);
            var unanswered=remote.Viewer!;
            clock.Advance(9);
            var repairedWire=await NextWire();
            await using var repaired=repairedWire.ReadAsync(token).GetAsyncEnumerator();
            Guid restored=await ReadUsing(repaired,DesktopMessage.Request);
            if (restored==lost || !ReferenceEquals(localFiles.Connection,previousFileLink) || unanswered.IsVisible)
                throw new IOException("Lost desktop delivery did not retry on a new session and the original file link.");
            DesktopProtocol.Send(repairedWire,DesktopMessage.Accept,restored,[0]);
            await ReadUsing(repaired,DesktopMessage.Pulse,restored);
            if (remote.Viewer is not { } recovered || !HasStatus(recovered,"正在接收画面…"))
                throw new IOException("The retried request did not proceed into the viewer.");
            Console.WriteLine("PASS a missing receipt repairs the desktop lane and retries without reconnecting files.");

            DesktopProtocol.Send(repairedWire,DesktopMessage.End,restored);
            while (remote.SessionActive) await Task.Delay(15,token);
            // The peer reads neither probe. The check itself must never open a
            // viewer, reset the channel, or ask the peer to share its desktop.
            var silent=await remote.CheckLinkAsync(tracked,token,_=>{});
            if (silent is not { LatencyMs:null,TimeoutCount:2,ProbeCount:2 } || remote.SessionActive ||
                repairedWire.Closed.IsCancellationRequested || replacement.Reader.TryPeek(out _))
                throw new IOException("Silent preflight changed the session or failed to count both missed probes.");
            remote.Request(tracked,RemoteDesktop.Mode.Screen,preflight:silent);
            // The test clock is frozen: the normal 8 s delivery timeout cannot help here.
            if (remote.SessionActive) throw new IOException("The request was queued on the unresponsive desktop lane.");
            var freshWire=await NextWire();
            await using var fresh=freshWire.ReadAsync(token).GetAsyncEnumerator();
            Guid freshId=await ReadUsing(fresh,DesktopMessage.Request);
            if (!repairedWire.Closed.IsCancellationRequested || !ReferenceEquals(localFiles.Connection,previousFileLink))
                throw new IOException("Preflight repair did not replace just the failed desktop channel.");
            DesktopProtocol.Send(freshWire,DesktopMessage.Accept,freshId,[0]);
            await ReadUsing(fresh,DesktopMessage.Pulse,freshId);
            Console.WriteLine("PASS two unanswered probes repair the desktop lane on connect without waiting for a missing receipt.");

            async Task<DesktopTransport> NextWire()
            {
                var next=await replacement.Reader.ReadAsync(token);
                await next.WaitReadyAsync(token);
                return next;
            }

            async Task VerifyLinkProbe(Guid id,DesktopViewer viewer,int? hostQueue,bool busyUi=false)
            {
                await Read(DesktopMessage.Probe,id);
                byte[] body=incoming.Current[DesktopProtocol.HeaderSize..];
                int expected=hostQueue.HasValue ? 9 : 8;
                if (body.Length!=expected || (hostQueue.HasValue && body[8]!=1))
                    throw new IOException("The viewer did not negotiate the expected probe format.");
                var reply=new byte[hostQueue.HasValue ? 12 : 8];
                body.AsSpan(0,8).CopyTo(reply);
                if (hostQueue is { } bytes) BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan(8),bytes);
                DesktopProtocol.Send(wire,DesktopMessage.ProbeReply,id,reply);
                if (busyUi)
                {
                    // Hold this test's dispatcher until the ordered reader has
                    // processed our reply and echoed the following probe.
                    DesktopProtocol.Send(wire,DesktopMessage.Probe,id,body);
                    var echo=Task.Run(()=>Read(DesktopMessage.ProbeReply,id),token);
                    if (!echo.Wait(TimeSpan.FromSeconds(2),token))
                    {
                        await echo; // Drain the enumerator with the dispatcher running before disposal.
                        throw new IOException("The active probe exchange waited for the viewer dispatcher.");
                    }
                    clock.Advance(1);
                    Console.WriteLine("PASS active-session probes in both directions while the dispatcher is blocked.");
                }
                string queue=hostQueue is { } queued ? $"对方 {queued/1024} KiB" : "对方 —";
                var signal=Elements<StackPanel>(viewer).Single(panel=>AutomationProperties.GetName(panel).StartsWith("网络质量：",StringComparison.Ordinal));
                if (signal.ToolTip is not TextBlock tip) throw new IOException("The viewer has no network details.");
                while (!tip.Text.Contains(" ms",StringComparison.Ordinal) ||
                    !tip.Text.Contains(queue,StringComparison.Ordinal)) await Task.Delay(15,token);
                if (hostQueue.HasValue && tip.Text.Contains("4 格",StringComparison.Ordinal))
                    throw new IOException("The negotiated queue did not affect the viewer signal.");
            }

            static bool HasStatus(DesktopViewer viewer,string value) => Elements<TextBlock>(viewer).Any(t=>t.Text==value);

            Task<Guid> Read(DesktopMessage expected,Guid? id=null) => ReadUsing(incoming,expected,id);

            static async Task<Guid> ReadUsing(IAsyncEnumerator<byte[]> reader,DesktopMessage expected,Guid? id=null)
            {
                while (await reader.MoveNextAsync())
                    if (DesktopProtocol.TryRead(reader.Current,out var kind,out var found) && kind==expected && (id is null || id==found))
                        return found;
                throw new IOException("Desktop channel closed while waiting for "+expected+".");
            }
        }
        finally
        {
            main.Close();
            Directory.Delete(root.FullName,true);
        }
    }
}
