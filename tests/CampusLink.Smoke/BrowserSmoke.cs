using CampusLink.Core;
using System.Net;
using System.Net.Sockets;
using System.Text;

internal static class BrowserSmoke
{
    internal static async Task TestCodeRoutingAsync(CancellationToken token)
    {
        int legacyCalls=0;
        var legacy=new Device("旧版","fixture","2001:db8::1",48620);
        Task<Device> Fallback(CancellationToken _) { legacyCalls++; return Task.FromResult(legacy); }

        async Task<(BrowserPairTicket? Ticket, Device? Legacy)> WithStatus(string code,string json,bool allow)
        {
            var socket=new TcpListener(IPAddress.Loopback,0);
            socket.Start();
            var root=new Uri("http://127.0.0.1:"+((IPEndPoint)socket.LocalEndpoint).Port);
            var respond=Task.Run(async () => {
                using var client=await socket.AcceptTcpClientAsync(token);
                using var stream=client.GetStream();
                using var reader=new StreamReader(stream,Encoding.ASCII,leaveOpen:true);
                string? line;
                while((line=await reader.ReadLineAsync(token)) is { Length:>0 }) {}
                var body=Encoding.UTF8.GetBytes(json);
                var headers=Encoding.ASCII.GetBytes($"HTTP/1.1 {code}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers,token);
                await stream.WriteAsync(body,token);
            },token);
            try { return await new BrowserPairing(root).MatchCodeAsync("验证端","0123ABCD",allow ? Fallback : null,token); }
            finally { socket.Stop(); await respond; }
        }

        var modern=await WithStatus("200 OK","""{"code":"0123ABCD","key":"fixture","expires":90000}""",true);
        var old=await WithStatus("404 Not Found","""{"error":"配对码不存在"}""",true);
        if(modern.Ticket?.Code!="0123ABCD" || modern.Legacy is not null || old.Legacy!=legacy || old.Ticket is not null || legacyCalls!=1)
            throw new IOException("Automatic mode selection for typed codes failed.");
        foreach(var (status,allow) in new[] { ("404 Not Found",false),("409 Conflict",true),("503 Unavailable",true) })
        {
            try
            {
                await WithStatus(status,"""{"error":"配对不可用"}""",allow);
                throw new InvalidOperationException("Unexpected fallback for "+status);
            }
            catch(IOException) when(legacyCalls==1) { }
        }
        Console.WriteLine("PASS explicit links never fall back; typed codes use legacy only when the universal room is missing");
    }

    private static TaskCompletionSource<BrowserIncoming> Receive(BrowserTransfers service, Func<BrowserIncoming,Task>? beforeAccept = null)
    {
        var done=new TaskCompletionSource<BrowserIncoming>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.IncomingChanged += row =>
        {
            if(row.Status=="waiting") _=Task.Run(async () => {
                try
                {
                    if (beforeAccept is not null) await beforeAccept(row);
                    await service.DecideAsync(row,true);
                }
                catch(Exception e){ done.TrySetException(e); }
            });
            if(row.Status=="done") done.TrySetResult(row);
        };
        return done;
    }

    internal static async Task RunNativeAsync(string sandbox,CancellationToken token)
    {
        using var host=new BrowserRtc(true);
        using var guest=new BrowserRtc(false);
        using var a=new BrowserTransfers(Path.Combine(sandbox,"rtc-a"));
        var fileCache = Path.Combine(sandbox,"file-cache");
        var clipCache = Path.Combine(sandbox,"clip-cache");
        using var b=new BrowserTransfers(Path.Combine(sandbox,"rtc-b"), kind =>
            TransferCache.NewPayload(kind == "file" ? fileCache : clipCache, TransferCache.PartialName));
        guest.RemoteDescription(await host.LocalDescriptionAsync(true,token),true);
        host.RemoteDescription(await guest.LocalDescriptionAsync(false,token),false);
        await Task.WhenAll(a.AttachAsync(host,token),b.AttachAsync(guest,token));
        var clipboardA = a.Clipboard ?? throw new IOException("Host clipboard capability was not negotiated.");
        var clipboardB = b.Clipboard ?? throw new IOException("Guest clipboard capability was not negotiated.");
        var boundA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var boundB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clipboardA.Changed += () => { if (clipboardA.Active) boundA.TrySetResult(); };
        clipboardB.Changed += () => { if (clipboardB.Active) boundB.TrySetResult(); };
        var toA = new TaskCompletionSource<(int Revision,string Kind,byte[] Data)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var toB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        clipboardA.Received += (rev,kind,data) => toA.TrySetResult((rev,kind,data));
        clipboardB.Received += (_,_,data) => toB.TrySetResult(data);
        clipboardA.Enable(true);
        clipboardA.Publish("text","should not send"u8.ToArray());
        if (clipboardA.Active || clipboardB.Active) throw new IOException("Clipboard started without both devices consenting.");
        clipboardB.Enable(true);
        await Task.WhenAll(boundA.Task,boundB.Task).WaitAsync(TimeSpan.FromSeconds(5),token);
        var file=new byte[703517];
        new Random(42).NextBytes(file);
        var clipData = Enumerable.Repeat((byte)65,BrowserTransfers.WindowBytes + 51).ToArray();
        clipboardA.Publish("text",clipData);
        var path=Path.Combine(sandbox,"native-browser-test.bin");
        await File.WriteAllBytesAsync(path,file,token);
        var received=Receive(b, async row =>
        {
            if (row.Kind != "file") return;
            var folder = Path.GetDirectoryName(row.Path)!;
            Directory.CreateDirectory(folder);
            File.WriteAllText(row.Path, "active cache fixture");
            var result = await b.CleanCacheAsync(active => TransferCache.Clean([fileCache, clipCache], null, active));
            if (result.Failed != 0 || result.Deleted.Contains(row.Path) || !File.Exists(row.Path))
                throw new IOException("Cleanup did not protect the active receiver.");
            File.Delete(row.Path);
        });
        await a.SendAsync(await a.PrepareAsync(path,"file","跨平台.bin",token),false,token);
        var result=await received.Task.WaitAsync(TimeSpan.FromSeconds(8),token);
        var contents=await File.ReadAllBytesAsync(result.Path,token);
        if(!file.SequenceEqual(contents) || Path.GetFileName(result.Path) != "跨平台.bin" ||
            !TransferCache.Contains(fileCache,result.Path))
            throw new InvalidOperationException("Native WebRTC file was not published at its verified shell path.");
        Console.WriteLine("PASS native WebRTC consent, file integrity, active cache protection and original drag-out name");

        var clipResult = await toB.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        if (!clipData.SequenceEqual(clipResult))
            throw new IOException("Windowed clipboard stream corrupted the clipboard or concurrent file.");
        clipboardB.Publish("text","复制到另一端"u8.ToArray());
        var back = await toA.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        if (back.Kind != "text" || Encoding.UTF8.GetString(back.Data) != "复制到另一端" || !clipboardA.CanApply(back.Revision))
            throw new IOException("Clipboard did not synchronize in the reverse direction.");
        var disabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clipboardA.Changed += () => { if (!clipboardA.Active) disabled.TrySetResult(); };
        clipboardB.Enable(false);
        await disabled.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        if (clipboardA.CanApply(back.Revision)) throw new IOException("Unbind left a stale update applicable.");
        Console.WriteLine("PASS native WebRTC ICE/DTLS/SCTP, explicit consent, and windowed file integrity");
        Console.WriteLine("PASS two-sided clipboard bind, multi-window clipboard alongside file, reverse update, unbind");
        // Add only a completion listener; the original receiver already accepts new offers.
        var clipboard = new TaskCompletionSource<BrowserIncoming>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.IncomingChanged += row => { if (row.Kind == "text" && row.Status == "done") clipboard.TrySetResult(row); };
        var source = Path.Combine(sandbox,"clipboard-fixture.txt");
        await File.WriteAllTextAsync(source,"传过去，也能清理。",token);
        await a.SendAsync(await a.PrepareAsync(source,"text","剪贴板文本",token),false,token);
        var clip = await clipboard.Task.WaitAsync(TimeSpan.FromSeconds(8),token);
        if(!TransferCache.Contains(clipCache,clip.Path) || await File.ReadAllTextAsync(clip.Path,token) != "传过去，也能清理。")
            throw new InvalidOperationException("Clipboard content used the wrong cache.");
        var saved = Path.Combine(sandbox,"saved-copy.bin");
        File.Copy(result.Path,saved);
        File.SetLastWriteTimeUtc(result.Path,DateTime.UtcNow.AddDays(-8));
        var unrelated = Path.Combine(fileCache,"User document.txt");
        File.WriteAllText(unrelated,"ordinary file");
        var scheduled = await b.CleanCacheAsync(active => TransferCache.Clean([fileCache,clipCache],DateTime.UtcNow.AddDays(-7),active));
        if (!scheduled.Deleted.SetEquals([result.Path]) || result.Status != "expired" ||
            !File.Exists(clip.Path) || !File.Exists(saved) || !File.Exists(unrelated))
            throw new InvalidOperationException("Age cleanup touched the wrong files or left stale transfer state.");
        var manual = await b.CleanCacheAsync(active => TransferCache.Clean([fileCache,clipCache],null,active));
        if (!manual.Deleted.SetEquals([clip.Path]) || clip.Status != "expired" || !File.Exists(source) ||
            !File.Exists(saved) || !File.Exists(unrelated))
            throw new InvalidOperationException("Manual cleanup did not preserve non-cache copies.");
        Console.WriteLine("PASS separate file/clipboard cache, 7-day expiration, manual cleanup and preserved source/saved copies");
    }

    internal static async Task RunProbeAsync(string sandbox,bool cloud,bool join,CancellationToken token)
    {
        using var host=new BrowserRtc(!join);
        using var transfers=new BrowserTransfers(Path.Combine(sandbox,"browser-probe"));
        BrowserPairTicket? ticket=null;
        BrowserPairing? service=null;
        if(join)
        {
            Console.WriteLine("WAIT");
            var input=await Console.In.ReadLineAsync(token) ?? throw new IOException("Browser invite was not provided.");
            var invite=BrowserInvitation.Parse(WebInvitationLink.Parse(input));
            if(invite.Type!="offer") throw new IOException("Expected a browser invite.");
            host.RemoteDescription(invite.Sdp,true);
            var sdp=await host.LocalDescriptionAsync(false,token);
            Console.WriteLine("LINK "+(invite with { Type="answer",Name="Windows 原生测试",Sdp=sdp }).Link());
        }
        else if(cloud)
        {
            var description=await host.LocalDescriptionAsync(true,token);
            service=new(new Uri(Environment.GetEnvironmentVariable("CAMPUSLINK_TEST_ORIGIN") ?? BrowserPairing.DefaultService));
            ticket=await service.CreateAsync("Windows 原生测试",description,token);
            Console.WriteLine("CODE "+ticket.Code);
            while(true)
            {
                var state=await service.StatusAsync(ticket,token);
                if(state.Phase=="requested") await service.DecideAsync(ticket,true,token);
                if(state.Phase=="answered" && state.Sdp is { } answer) { host.RemoteDescription(answer,false); break; }
                await Task.Delay(1000,token);
            }
        }
        else
        {
            var description=await host.LocalDescriptionAsync(true,token);
            var offer=new BrowserInvitation(1,"offer",Guid.NewGuid(),"Windows 原生测试",DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),description);
            Console.WriteLine("LINK "+offer.Link());
            var input=await Console.In.ReadLineAsync(token) ?? throw new IOException("Browser answer was not provided.");
            var answer=BrowserInvitation.Parse(WebInvitationLink.Parse(input));
            if(answer.Type!="answer" || answer.Id!=offer.Id) throw new IOException("Browser answer id mismatch.");
            host.RemoteDescription(answer.Sdp,false);
        }
        await transfers.AttachAsync(host,token);
        if(ticket is not null && service is not null) await service.CancelAsync(ticket,token);
        Console.WriteLine("READY");
        var clipboard = transfers.Clipboard ?? throw new IOException("Browser did not advertise clipboard binding.");
        var back = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        clipboard.Received += (_,kind,payload) => { if (kind == "text") back.TrySetResult(payload); };
        clipboard.Enable(true);
        var bytes=Enumerable.Repeat((byte)37,708001).ToArray();
        var path=Path.Combine(sandbox,"native-offer.bin");
        await File.WriteAllBytesAsync(path,bytes,token);
        await transfers.SendAsync(await transfers.PrepareAsync(path,"file","native-offer.bin",token),false,token);
        if(Encoding.UTF8.GetString(await back.Task.WaitAsync(TimeSpan.FromSeconds(30),token)) != "来自浏览器的文本")
            throw new IOException("Browser clipboard contents differ.");
        clipboard.Publish("text","来自 Windows 的自动同步"u8.ToArray());
        await Console.In.ReadLineAsync(token);
        Console.WriteLine("DONE");
    }
}
