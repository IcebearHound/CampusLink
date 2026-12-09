using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CampusLink.App;
using CampusLink.Core;

internal static class StreamingDesktopProbe
{
    internal static async Task RunAsync(CancellationToken token)
    {
        Check(RemoteDesktop.StreamAddress(IPAddress.Parse("2001:db8::10"))=="[2001:db8::10]:47989","IPv6 endpoint formatting");
        Check(RemoteDesktop.StreamAddress(IPAddress.Parse("192.168.4.6"))=="192.168.4.6:47989","LAN endpoint formatting");
        Check(RemoteDesktop.StreamAddress(IPAddress.Parse("198.51.100.20")) is null &&
            RemoteDesktop.StreamAddress(IPAddress.Parse("fe80::1%3")) is null,"Unsupported endpoints must not be launched");
        Check(ManagedDesktopHost.DecodePin("0012"u8)=="0012" && ManagedDesktopHost.DecodePin("1 22"u8) is null &&
            ManagedDesktopHost.DecodePin("12345"u8) is null,"Pairing PIN wire parser");
        var root=Directory.CreateTempSubdirectory("campuslink-stream-probe-");
        var main=new Window {Width=360,Height=175};
        try
        {
            var grants=new DesktopTrustedDevices(root.FullName);
            grants.Trust(new("device","设备","screen",false));
            Check(grants.StreamGrants.Count==0,"Native view-only trust automatically granted streaming control");
            grants.TrustStream(new("device","设备"));
            grants=new(root.FullName);
            Check(grants.StreamGrants.Count==1 && grants.Grants.Single().Control==false,"The two scopes did not persist independently");
            grants.RevokeStream("device");
            Check(grants.StreamGrants.Count==0 && grants.Find("device") is not null,"Revoking streaming also removed native trust");

            using var local=new BrowserRtc(true,useStun:false,desktopEnabled:true,desktopStreaming:true);
            using var peer=new BrowserRtc(false,useStun:false,desktopEnabled:true,desktopStreaming:true);
            using var localFiles=new BrowserTransfers(root.FullName);
            using var peerFiles=new BrowserTransfers(root.FullName);
            peer.RemoteDescription(await local.LocalDescriptionAsync(true,token),true);
            local.RemoteDescription(await peer.LocalDescriptionAsync(false,token),false);
            await Task.WhenAll(localFiles.AttachAsync(local,token),peerFiles.AttachAsync(peer,token));
            using var remote=new RemoteDesktop(main,_=>{},grants);
            var tracked=remote.Track(localFiles.Desktop,"流式测试电脑")!;
            var wire=peerFiles.Desktop!;
            Check(RemoteDesktop.StreamCapable(tracked),"The peer did not negotiate the new capability on the existing link.");
            var address=RemoteDesktop.StreamAddress(tracked.Wire.SelectedAddresses().Remote);
            Check(address is not null,"The established peer has no usable direct endpoint.");
            await using var inbox=wire.ReadAsync(token).GetAsyncEnumerator();
            remote.Request(tracked,streaming:true);
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var kind,out _) && kind==DesktopMessage.StreamRequest,
                "The new entry did not use the encrypted desktop lane.");
            DesktopProtocol.TryRead(inbox.Current,out _,out var id);
            byte[] proof=inbox.Current[DesktopProtocol.HeaderSize..];
            Check(wire.VerifyTrustProof(id,proof,streaming:true) is not null &&
                wire.VerifyTrustProof(id,proof) is null &&
                wire.VerifyTrustProof(Guid.NewGuid(),proof,streaming:true) is null,
                "A streaming proof was accepted for another scope or request.");
            DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,id);
            var window=Application.Current.Windows.Cast<Window>().Single(w=>w.Title=="新版远程桌面 · 流式测试电脑");
            while (!Elements<TextBlock>(window).Any(text=>text.Text.Contains("对方已收到",StringComparison.Ordinal)))
                await Task.Delay(10,token);
            DesktopProtocol.Send(wire,DesktopMessage.StreamReady,Guid.NewGuid(),[0]);
            window.Close();
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var stop,out var stoppedId) &&
                stop==DesktopMessage.End && stoppedId==id && localFiles.Peer is not null,
                "Closing the streaming request must end that session without disconnecting files.");
            remote.Request(tracked);
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var native,out _) && native==DesktopMessage.Request,
                "The original button did not keep the original protocol.");
            Console.WriteLine("PASS streaming capability and route, scoped device trust, request/receipt and cancellation without disconnecting files");
        }
        finally
        {
            main.Close();
            if (Path.GetDirectoryName(root.FullName)==Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
                root.Delete(true);
        }
    }

    private static void Check(bool condition,string message)
    { if (!condition) throw new IOException(message); }

    private static System.Collections.Generic.IEnumerable<T> Elements<T>(DependencyObject root) where T:DependencyObject
    {
        for (int index=0;index<VisualTreeHelper.GetChildrenCount(root);index++)
        {
            var child=VisualTreeHelper.GetChild(root,index);
            if (child is T match) yield return match;
            foreach (var nested in Elements<T>(child)) yield return nested;
        }
    }
}
