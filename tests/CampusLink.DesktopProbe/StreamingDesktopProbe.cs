using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CampusLink.App;
using CampusLink.Core;

internal static class StreamingDesktopProbe
{
    internal static async Task RunAsync(string? preview,CancellationToken token)
    {
        Check(RemoteDesktop.StreamAddress(IPAddress.Parse("2001:db8::10"))=="[2001:db8::10]:47989","IPv6 endpoint formatting");
        Check(RemoteDesktop.StreamAddress(IPAddress.Parse("192.168.4.6"))=="192.168.4.6:47989","LAN endpoint formatting");
        Check(RemoteDesktop.StreamAddress(IPAddress.Parse("198.51.100.20")) is null &&
            RemoteDesktop.StreamAddress(IPAddress.Parse("fe80::1%3")) is null,"Unsupported endpoints must not be launched");
        CheckBlocker(false,true,true,"192.168.4.6","本机");
        CheckBlocker(true,false,true,"192.168.4.6","对方未报告串流能力");
        CheckBlocker(true,true,false,"192.168.4.6","无法验证设备身份");
        CheckBlocker(true,true,true,"198.51.100.20","当前网络路径");
        CheckBlocker(true,true,true,"192.168.4.6","通道已断开",closed:true);
        Check(ManagedDesktopHost.DecodePin("0012"u8)=="0012" && ManagedDesktopHost.DecodePin("1 22"u8) is null &&
            ManagedDesktopHost.DecodePin("12345"u8) is null,"Pairing PIN wire parser");
        var command=new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false,CreateNoWindow=true};
        if (Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            command.ArgumentList.Add(typeof(StreamingDesktopProbe).Assembly.Location);
        command.ArgumentList.Add("--managed-stream-child");
        using (var owned=ManagedDesktopProcess.Start(command))
        using (var observer=Process.GetProcessById(owned.Process.Id))
        {
            var exited=observer.WaitForExitAsync(token);
            Check(!exited.IsCompleted,"The process fixture was not running before closing the streaming job.");
            owned.Dispose();
            await exited.WaitAsync(TimeSpan.FromSeconds(5),token);
        }
        var root=Directory.CreateTempSubdirectory("campuslink-stream-probe-");
        var main=new Window {Width=360,Height=175};
        try
        {
            await CheckAppCatalogAsync(root.FullName,token);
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
            var notice=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var remote=new RemoteDesktop(main,message=>notice.TrySetResult(message),grants);
            var tracked=remote.Track(localFiles.Desktop,"流式测试电脑")!;
            var wire=peerFiles.Desktop!;
            Check(BrowserWorkspace.StreamingBlocker(localFiles,tracked) is null,
                "The peer did not negotiate the new capability on the existing link.");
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
            if (preview is not null)
            {
                window.UpdateLayout();
                var capture=new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth),(int)Math.Ceiling(window.ActualHeight),
                    96,96,PixelFormats.Pbgra32);
                capture.Render(window);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(capture));
                using var file=File.Create(preview);
                png.Save(file);
            }
            DesktopProtocol.Send(wire,DesktopMessage.RequestReceived,id,[1]);
            while (!Elements<TextBlock>(window).Any(text=>text.Text.Contains("对方已允许",StringComparison.Ordinal)))
                await Task.Delay(10,token);
            DesktopProtocol.Send(wire,DesktopMessage.StreamReady,Guid.NewGuid(),[0]);
            window.Close();
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var stop,out var stoppedId) &&
                stop==DesktopMessage.End && stoppedId==id && localFiles.Peer is not null,
                "Closing the streaming request must end that session without disconnecting files.");

            remote.Request(tracked,streaming:true);
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var request,out id) && request==DesktopMessage.StreamRequest,
                "The controller could not resend a streaming request.");
            DesktopProtocol.Send(wire,DesktopMessage.Decline,id);
            Check((await notice.Task.WaitAsync(token)).Contains("对方拒绝了请求",StringComparison.Ordinal),
                "A declined streaming request must not be shown as an unsupported peer.");

            remote.Request(tracked);
            Check(await inbox.MoveNextAsync() &&
                DesktopProtocol.TryRead(inbox.Current,out var native,out _) && native==DesktopMessage.Request,
                "The original button did not keep the original protocol.");
            Console.WriteLine("PASS streaming availability guidance, scoped trust, request/receipt, cancel and decline without disconnecting files");
        }
        finally
        {
            main.Close();
            if (Path.GetDirectoryName(root.FullName)==Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
                root.Delete(true);
        }
    }

    private static void CheckBlocker(bool local,bool remote,bool trust,string address,string expected,bool closed=false)
    {
        var wire=new DesktopTransport(_=>0,(_,_)=>{},route:()=>(null,IPAddress.Parse(address)))
        {
            LocalStreaming=local,RemoteStreaming=remote,LocalFingerprint=new byte[32],RemoteFingerprint=new byte[32],
            RemoteChallenge=trust ? Guid.NewGuid() : Guid.Empty
        };
        if (closed) wire.Stop();
        var peer=new RemoteDesktop.Peer(wire,"测试电脑",null,null,null,null,null);
        Check(RemoteDesktop.StreamingBlocker(peer)?.Contains(expected,StringComparison.Ordinal)==true,
            "Incorrect streaming guidance: "+expected);
    }

    private static async Task CheckAppCatalogAsync(string root,CancellationToken token)
    {
        string folder=Directory.CreateDirectory(Path.Combine(root,"existing-stream-host")).FullName;
        string catalog=Path.Combine(folder,"apps.json");
        string clients=Path.Combine(folder,"clients.json");
        await File.WriteAllTextAsync(catalog,"""{"apps":[{"name":"Desktop"}]}""",token);
        await File.WriteAllTextAsync(clients,"existing pairings",token);
        await ManagedDesktopHost.WriteConfigurationAsync(folder,token);

        using var document=JsonDocument.Parse(await File.ReadAllTextAsync(catalog,token));
        var json=document.RootElement;
        Check(json.GetProperty("env").ValueKind==JsonValueKind.Object,
            "Foundation Sunshine cannot load the applications without an env object.");
        var apps=json.GetProperty("apps");
        var command=MoonlightStream.Command(Path.Combine(folder,"Moonlight.exe"),"192.168.1.2:47989",
            pair:false,MoonlightQuality.Adaptive,statistics:false);
        Check(apps.GetArrayLength()==1 && apps[0].GetProperty("name").GetString()==command.ArgumentList.Last() &&
            !apps[0].TryGetProperty("cmd",out _) && !apps[0].TryGetProperty("detached",out _) &&
            json.GetProperty("default-apps-seen").EnumerateArray().Any(item=>item.GetString()=="big-screen"),
            "The managed host must expose only the desktop Moonlight requests, without a launch command.");
        Check(await File.ReadAllTextAsync(clients,token)=="existing pairings",
            "Repairing the catalog must not replace existing pairings.");
        var config=await File.ReadAllLinesAsync(Path.Combine(folder,"sunshine.conf"),token);
        Check(config.Contains("file_apps = "+catalog.Replace('\\','/')),
            "Sunshine must load the repaired catalog.");
        Check(config.Contains("display_device_prep = no_operation") &&
            config.Contains("resolution_change = no_operation") &&
            config.Contains("refresh_rate_change = no_operation") &&
            config.Contains("hdr_prep = no_operation"),
            "The managed Foundation host must leave the physical display mode alone when Moonlight connects.");
        Console.WriteLine("PASS Sunshine desktop app catalog, existing pairings, and unchanged host display mode");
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
