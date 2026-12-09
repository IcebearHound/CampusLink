using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private sealed class DesktopTestClock : TimeProvider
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
            await using var incoming=wire.ReadAsync(token).GetAsyncEnumerator();
            var clock=new DesktopTestClock();
            var notices=new List<string>();
            using var remote=new RemoteDesktop(main,notices.Add,clock:clock);
            var tracked=remote.Track(localFiles.Desktop,"测试电脑") ?? throw new IOException("No tracked desktop peer.");
            main.Show();

            remote.Request(tracked);
            Guid first=await Read(DesktopMessage.Request);
            DesktopProtocol.Send(wire,DesktopMessage.Accept,first,[0]);
            await Read(DesktopMessage.Pulse,first);
            var firstViewer=remote.Viewer ?? throw new IOException("No viewer for first request.");
            remote.Request(tracked);
            if (notices.Count!=1 || !notices[0].Contains("请先结束") || remote.Viewer!=firstViewer)
                throw new IOException("A healthy viewer must retain its session.");

            // Retry before the dispatcher can run the next watchdog tick.
            clock.Advance(7);
            remote.Request(tracked);
            var secondViewer=remote.Viewer;
            if (secondViewer is null || secondViewer==firstViewer || firstViewer.IsVisible || main.IsVisible ||
                notices.Count!=2 || !notices[1].Contains("超时"))
                throw new IOException("An expired viewer blocked the retry: "+string.Join(" / ",notices));
            await Read(DesktopMessage.End,first);
            Guid second=await Read(DesktopMessage.Request);
            if (second==first) throw new IOException("The retry reused the expired session ID.");
            DesktopProtocol.Send(wire,DesktopMessage.End,first);
            DesktopProtocol.Send(wire,DesktopMessage.Accept,second,[0]);
            await Read(DesktopMessage.Pulse,second);

            // This time allow the watchdog to end the silent session without a user action.
            clock.Advance(7);
            await Read(DesktopMessage.End,second);
            if (remote.Viewer is not null || secondViewer.IsVisible || !main.IsVisible)
                throw new IOException("The timeout did not close the viewer and restore the workbench.");
            remote.Request(tracked);
            Guid waiting=await Read(DesktopMessage.Request);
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
            if (remote.Viewer is not null || !main.IsVisible)
                throw new IOException("The expired viewer blocked an incoming request.");
            Click(consent,"拒绝");
            await Read(DesktopMessage.Decline,offered);
            Console.WriteLine("PASS Desktop timeout and immediate retry, live-session protection, fresh session IDs, and workbench restoration.");

            async Task<Guid> Read(DesktopMessage expected,Guid? id=null)
            {
                while (await incoming.MoveNextAsync())
                    if (DesktopProtocol.TryRead(incoming.Current,out var kind,out var found) && kind==expected && (id is null || id==found))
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
