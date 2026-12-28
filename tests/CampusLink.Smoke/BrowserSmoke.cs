using CampusLink.Core;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

internal static class BrowserSmoke
{
    internal static void ValidateClipboardBinding()
    {
        var left = Guid.NewGuid();
        var right = Guid.NewGuid();
        var pendingA = new Queue<object>();
        var pendingB = new Queue<object>();
        var a = new BrowserClipboard(left,right,pendingA.Enqueue,_ => {},desktop:true);
        var b = new BrowserClipboard(right,left,pendingB.Enqueue,_ => {},desktop:true);
        static void Flush(Queue<object> pending, BrowserClipboard to)
        {
            while (pending.TryDequeue(out var message))
            {
                var json = JsonSerializer.SerializeToElement(message);
                to.Read(json.GetProperty("type").GetString(),json);
            }
        }
        static void Expect(bool ok,string message)
        {
            if (!ok) throw new IOException(message);
        }

        a.Enable(true);
        Flush(pendingA,b);
        var denied = b.IncomingRequest ?? throw new IOException("A unilateral request was not offered for approval.");
        Expect(!a.Active && !b.Active && !b.Publish("text","private"u8.ToArray()),"Unapproved clipboard was readable.");
        b.Respond(denied,false);
        Flush(pendingB,a);
        Expect(a.Declined && !a.Enabled && !b.Enabled && b.IncomingRequest is null,"Decline did not clear the request on both ends.");
        a.Enable(true);
        Flush(pendingA,b);
        b.Respond(denied,true);
        Expect(!b.Active,"Stale approval bound a replacement request.");
        b.Respond(b.IncomingRequest!,true);
        Flush(pendingB,a);
        Expect(a.Active && b.Active && !a.Automatic,"A single approval did not bind both peers.");

        var first = Guid.NewGuid();
        var manualConsent = a.CaptureConsent();
        a.SetDesktopSession(first);
        Flush(pendingA,b);
        b.SetDesktopSession(first);
        Flush(pendingB,a);
        a.PauseDesktopSession(first,true);
        Flush(pendingA,b);
        Expect(a.Active && b.Active && a.CaptureConsent()==manualConsent,"Pausing remote clipboard stopped an independent binding.");
        a.SetDesktopSession(null);
        Flush(pendingA,b);
        b.SetDesktopSession(null);
        Flush(pendingB,a);
        Expect(a.Active && b.Active && a.CaptureConsent()==manualConsent,"Remote session changed an independently approved binding.");
        b.Enable(false);
        Flush(pendingB,a);
        Expect(!a.Enabled && !b.Enabled && a.IncomingRequest is null,"Unbind left unilateral permission behind.");

        var second = Guid.NewGuid();
        a.SetDesktopSession(second);
        Flush(pendingA,b);
        Expect(!a.Active && !b.Active && b.IncomingRequest is null,"A peer's desktop announcement bypassed local authorization.");
        b.SetDesktopSession(Guid.NewGuid());
        Flush(pendingB,a);
        Expect(!a.Active && !b.Active,"Different desktop sessions bound the clipboard.");
        b.SetDesktopSession(second);
        Flush(pendingB,a);
        Expect(a.Automatic && b.Automatic && a.IncomingRequest is null && b.IncomingRequest is null,
            "Matching approved desktop sessions did not auto-bind.");
        var automaticToken = a.TransferToken(a.CaptureConsent()!.Value);
        Expect(b.AuthorizesTransfer(automaticToken,false),"Remote binding did not authorize the same transfer scope on both peers.");
        a.PauseDesktopSession(Guid.NewGuid(),true);
        Expect(a.Active && b.Active,"Pausing another session affected the current clipboard binding.");
        a.PauseDesktopSession(second,true);
        Flush(pendingA,b);
        Expect(!a.Active && !b.Active && !a.Publish("text","paused"u8.ToArray()) && !b.Publish("text","paused"u8.ToArray()),
            "An automatic remote clipboard update was allowed during pause.");
        a.PauseDesktopSession(second,false);
        Flush(pendingA,b);
        Expect(a.Automatic && b.Automatic,"Resuming did not restore the same approved session.");
        b.Enable(false);
        Flush(pendingB,a);
        Expect(!a.Active && !b.Active && !a.AuthorizesTransfer(automaticToken,true),"Explicit unbind did not revoke the remote grant.");
        a.SetDesktopSession(null);
        b.SetDesktopSession(null);
        Flush(pendingA,b);
        Flush(pendingB,a);

        var third = Guid.NewGuid();
        a.SetDesktopSession(third);
        Flush(pendingA,b);
        b.SetDesktopSession(third);
        Flush(pendingB,a);
        Expect(a.Automatic && b.Automatic,"The next desktop session did not get a fresh grant.");
        a.SetDesktopSession(null);
        Flush(pendingA,b);
        Expect(!a.Active && !b.Active && !b.Enabled,"Ending desktop sharing left its automatic binding active.");
        Console.WriteLine("PASS clipboard request, decline, stale approval, unbind, and session-scoped automatic binding");
    }

    private static async Task<T> WithResponse<T>(string request, string status, string json,
        Func<BrowserPairing, Task<T>> call, CancellationToken token)
    {
        var socket=new TcpListener(IPAddress.Loopback,0);
        socket.Start();
        var root=new Uri("http://127.0.0.1:"+((IPEndPoint)socket.LocalEndpoint).Port);
        var respond=Task.Run(async () => {
            using var client=await socket.AcceptTcpClientAsync(token);
            using var stream=client.GetStream();
            using var reader=new StreamReader(stream,Encoding.ASCII,leaveOpen:true);
            string? line;
            if(await reader.ReadLineAsync(token)!=request)
                throw new IOException("Unexpected pairing service request.");
            while((line=await reader.ReadLineAsync(token)) is { Length:>0 }) {}
            var body=Encoding.UTF8.GetBytes(json);
            var headers=Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers,token);
            await stream.WriteAsync(body,token);
        },token);
        try { return await call(new BrowserPairing(root)); }
        finally { socket.Stop(); await respond; }
    }

    internal static async Task TestCodeRoutingAsync(CancellationToken token)
    {
        Task<BrowserPairTicket> WithStatus(string status, string json) =>
            WithResponse("POST /api/web/join HTTP/1.1", status, json, p => p.JoinAsync("验证端","0123ABCD",token), token);

        var ticket=await WithStatus("200 OK", """{"code":"0123ABCD","key":"fixture","expires":90000}""");
        if(ticket.Code!="0123ABCD") throw new IOException("Pairing service returned an unexpected code.");
        foreach(string status in new[] { "404 Not Found","409 Conflict","503 Unavailable" })
        {
            try
            {
                await WithStatus(status, """{"error":"配对不可用"}""");
                throw new InvalidOperationException("Unexpected success for "+status);
            }
            catch(IOException ex) when(ex.Message=="配对不可用") { }
        }
        Console.WriteLine("PASS codes use only WebRTC signaling, including expired and unavailable rooms");
    }

    internal static async Task TestServiceHealthAsync(CancellationToken token)
    {
        foreach (var (status, payload, reachable) in new[]
        {
            ("200 OK", """{"product":"CampusLink","protocol":1}""", true),
            ("200 OK", "<html>Sign in to Wi-Fi</html>", false),
            ("200 OK", """{"product":"CampusLink","protocol":2}""", false),
            ("200 OK", """{"product":"Other","protocol":1}""", false),
            ("503 Unavailable", """{"product":"CampusLink","protocol":1}""", false)
        })
        {
            if (await WithResponse("GET /api/health HTTP/1.1", status, payload, p => p.CheckServiceAsync(token), token) != reachable)
                throw new IOException("Pairing health check misclassified a response: " + payload);
        }
        Console.WriteLine("PASS Cloudflare health requires the correct CampusLink service, not a captive portal or generic HTTPS response");
    }

    private static TaskCompletionSource<BrowserIncoming> Receive(BrowserTransfers service)
    {
        var done=new TaskCompletionSource<BrowserIncoming>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.IncomingChanged += row =>
        {
            if (row.Kind == "file" && row.Status == "waiting" && !BrowserTransfers.NeedsConsent(row.Size,row.Group))
                done.TrySetException(new IOException("A small shared file waited for confirmation."));
            if (row.Kind is "text" or "image" && row.Status=="waiting") _=Task.Run(async () => {
                try
                {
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
        using var host=new BrowserRtc(true,desktopEnabled:true);
        using var guest=new BrowserRtc(false);
        var workspace = new WorkspaceFiles(Path.Combine(sandbox, "shared-b"));
        workspace.Open();
        using var a=new BrowserTransfers(Path.Combine(sandbox,"rtc-a"),workspace:new(Path.Combine(sandbox,"shared-a")),clipboardFiles:true);
        var fileCache = Path.Combine(sandbox,"file-cache");
        var clipCache = Path.Combine(sandbox,"clip-cache");
        using var b=new BrowserTransfers(Path.Combine(sandbox,"rtc-b"),kind =>
            TransferCache.NewPayload(kind == "file" ? fileCache : clipCache, TransferCache.PartialName),workspace);
        guest.RemoteDescription(await host.LocalDescriptionAsync(true,token),true);
        host.RemoteDescription(await guest.LocalDescriptionAsync(false,token),false);
        await Task.WhenAll(a.AttachAsync(host,token),b.AttachAsync(guest,token));
        if (a.Desktop is not null || b.Desktop is not null) throw new IOException("A peer without the desktop capability should keep the original connection.");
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
        var existing = Path.Combine(workspace.Root,"项目","文档","跨平台.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        await File.WriteAllTextAsync(existing,"保留原文件",token);
        var received=Receive(b);
        await a.SendAsync(await a.PrepareAsync(path,"file","跨平台.bin",token,"项目/文档/跨平台.bin"),false,token);
        var result=await received.Task.WaitAsync(TimeSpan.FromSeconds(8),token);
        var contents=await File.ReadAllBytesAsync(result.Path,token);
        if (!file.SequenceEqual(contents) || workspace.Relative(result.Path) != "项目/文档/跨平台 (2).bin" ||
            await File.ReadAllTextAsync(existing,token) != "保留原文件" || workspace.TakeChanges([result.Path]).Count != 0)
            throw new InvalidOperationException("Shared file content, folder path, collision safety or echo suppression failed.");
        await File.AppendAllTextAsync(result.Path,"本地改动",token);
        if (workspace.TakeChanges([result.Path]).Single().Relative != "项目/文档/跨平台 (2).bin")
            throw new InvalidOperationException("Local workspace edit was not recognized.");
        var clipResult = await toB.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        if (!clipData.SequenceEqual(clipResult))
            throw new IOException("Windowed clipboard stream corrupted the clipboard or concurrent file.");
        clipboardB.Publish("text","复制到另一端"u8.ToArray());
        var back = await toA.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        if (back.Kind != "text" || Encoding.UTF8.GetString(back.Data) != "复制到另一端" || !clipboardA.CanApply(back.Revision))
            throw new IOException("Clipboard did not synchronize in the reverse direction.");
        if (a.SupportsClipboardFiles || b.SupportsClipboardFiles)
            throw new IOException("Clipboard files negotiated with an older peer.");
        try
        {
            await a.PrepareAsync(path,BrowserTransfers.ClipboardFilesKind,"跨平台.bin",token,
                binding:a.ClipboardTransferToken(clipboardA.CaptureConsent()!.Value));
            throw new InvalidOperationException("Clipboard files were prepared for an older peer.");
        }
        catch (IOException) { }
        await TestControlledNativeTransfers(a,b,workspace,path,sandbox,token);
        var disabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clipboardA.Changed += () => { if (!clipboardA.Active) disabled.TrySetResult(); };
        clipboardB.Enable(false);
        await disabled.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        if (clipboardA.CanApply(back.Revision)) throw new IOException("Unbind left a stale update applicable.");
        Console.WriteLine("PASS native WebRTC automatic share, nested path, keep both, content integrity, no echo, and local edits");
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
        var stale = TransferCache.NewPayload(fileCache,"old.partial");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale,"old");
        File.SetLastWriteTimeUtc(stale,DateTime.UtcNow.AddDays(-8));
        var unrelated = Path.Combine(fileCache,"User document.txt");
        File.WriteAllText(unrelated,"ordinary file");
        var scheduled = await b.CleanCacheAsync(active => TransferCache.Clean([fileCache,clipCache],DateTime.UtcNow.AddDays(-7),active));
        if (!scheduled.Deleted.SetEquals([stale]) || result.Status != "done" || !File.Exists(result.Path) ||
            !File.Exists(clip.Path) || !File.Exists(saved) || !File.Exists(unrelated))
            throw new InvalidOperationException("Age cleanup touched the wrong files or left stale transfer state.");
        var manual = await b.CleanCacheAsync(active => TransferCache.Clean([fileCache,clipCache],null,active));
        if (!manual.Deleted.SetEquals([clip.Path]) || clip.Status != "expired" || !File.Exists(source) ||
            !File.Exists(saved) || !File.Exists(result.Path) || !File.Exists(unrelated))
            throw new InvalidOperationException("Manual cleanup did not preserve non-cache copies.");
        Console.WriteLine("PASS separate file/clipboard cache, 7-day expiration, manual cleanup and preserved source/saved copies");
    }

    private static async Task TestControlledNativeTransfers(BrowserTransfers a,BrowserTransfers b,WorkspaceFiles workspace,
        string small,string sandbox,CancellationToken token)
    {
        async Task<BrowserIncoming> Wait(Guid id,string status,Func<Task> action)
        {
            var changed = new TaskCompletionSource<BrowserIncoming>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChange(BrowserIncoming row) { if (id == row.Id && row.Status == status) changed.TrySetResult(row); }
            b.IncomingChanged += OnChange;
            try
            {
                await action();
                return await changed.Task.WaitAsync(TimeSpan.FromSeconds(10),token);
            }
            finally { b.IncomingChanged -= OnChange; }
        }

        var sentUsage = new System.Collections.Concurrent.ConcurrentQueue<TransferUsage>();
        var receivedUsage = new System.Collections.Concurrent.ConcurrentQueue<TransferUsage>();
        a.UsageSettled += sentUsage.Enqueue;
        b.UsageSettled += receivedUsage.Enqueue;
        var big = Path.Combine(sandbox,"confirmation-boundary.bin");
        using (var file = File.Create(big)) file.SetLength(BrowserTransfers.ConfirmationBytes+1);
        var item = await a.PrepareAsync(big,"file","confirmation-boundary.bin",token);
        Task send = Task.CompletedTask;
        var offered = await Wait(item.Id,"waiting",() => { send=a.SendAsync(item,false,token); return Task.CompletedTask; });
        if (send.IsCompleted || File.Exists(offered.Path) || File.Exists(Path.Combine(workspace.Root,item.Name)))
            throw new IOException("The sender streamed a large file before approval.");
        await b.DecideAsync(offered,false);
        try { await send; throw new IOException("A declined transfer succeeded."); }
        catch (BrowserTransferDeclined) { }

        var batch = new BrowserFolder(Guid.NewGuid(),(1L<<43)+7);
        var grouped = await a.PrepareAsync(small,"file","part.bin",token,"big-folder/part.bin",batch);
        using var pause = new CancellationTokenSource();
        void PauseAtCheckpoint(BrowserOutgoing row,long offset)
        { if (row.Id == grouped.Id && offset >= BrowserTransfers.WindowBytes) pause.Cancel(); }
        a.SentProgress += PauseAtCheckpoint;
        var pending = await Wait(grouped.Id,"waiting",() =>
        { send=a.SendAsync(grouped,false,token,pause.Token); return Task.CompletedTask; });
        var paused = await Wait(grouped.Id,"paused",() => b.DecideAsync(pending,true));
        try { await send; throw new IOException("A paused transfer did not stop."); }
        catch (BrowserTransferStopped ex) when (ex.Status=="paused") { }
        a.SentProgress -= PauseAtCheckpoint;
        if (pending.Group != batch || paused.Count != BrowserTransfers.WindowBytes || !b.CanRetry(paused))
            throw new IOException("The folder scope or retained download checkpoint was lost.");
        var moved = new WorkspaceFiles(Path.Combine(sandbox,"group-after-move"));
        b.SetReceiveWorkspace(moved);
        var request = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.ResumeRequested += id => { if (id == grouped.Id) request.TrySetResult(); };
        b.RequestRetry(paused);
        await request.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        var done = await Wait(grouped.Id,"done",() => a.SendAsync(grouped,true,token));
        var received = await File.ReadAllBytesAsync(done.Path,token);
        var original = await File.ReadAllBytesAsync(small,token);
        if (!received.AsSpan().SequenceEqual(original) || workspace.Relative(done.Path)!="big-folder/part.bin")
            throw new IOException("A resumed file changed content or workspace after the device moved.");
        a.UsageSettled -= sentUsage.Enqueue;
        b.UsageSettled -= receivedUsage.Enqueue;
        if (!sentUsage.SequenceEqual(new TransferUsage[]
            {
                new(true,"file",BrowserTransfers.WindowBytes,null),
                new(true,"file",grouped.Size-BrowserTransfers.WindowBytes,grouped.Size)
            }) || !receivedUsage.SequenceEqual(sentUsage.Select(x => x with { Sending = false })))
            throw new IOException("Usage must ignore declined offers, count only new bytes on resume and complete the file once.");
        Console.WriteLine("PASS transfer usage: declined, paused and successfully resumed file");
        var batchPart=await a.PrepareAsync(small,"file","next.bin",token,"big-folder/next.bin",batch);
        var nextPart=await Wait(batchPart.Id,"done",()=>a.SendAsync(batchPart,false,token));
        if (workspace.Relative(nextPart.Path)!="big-folder/next.bin")
            throw new IOException("A previously offered folder was split across workspaces.");
        var newFile=await a.PrepareAsync(small,"file","new-after-move.bin",token);
        var newReceived=await Wait(newFile.Id,"done",()=>a.SendAsync(newFile,false,token));
        if (moved.Relative(newReceived.Path)!=newFile.Name)
            throw new IOException("A newly offered file ignored the device's new workspace.");
        Console.WriteLine("PASS workspace move preserves paused file and folder scopes; new offers use the new group");

        var consent = a.Clipboard!.CaptureConsent()!.Value;
        var clip = await a.PrepareAsync(big,"clipboard-text","large-clipboard.txt",token,binding:a.ClipboardTransferToken(consent));
        var clipOffer = await Wait(clip.Id,"waiting",() => { send=a.SendAsync(clip,false,token); return Task.CompletedTask; });
        if (File.Exists(clipOffer.Path)) throw new IOException("Large clipboard storage opened before acceptance.");
        await b.DecideAsync(clipOffer,false);
        try { await send; throw new IOException("A rejected large clipboard transfer succeeded."); }
        catch (BrowserTransferDeclined) { }
        byte[] png=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/9HFkzgAAAABJRU5ErkJggg==");
        var fixture=Path.Combine(sandbox,"clipboard-screenshot.png");
        await File.WriteAllBytesAsync(fixture,png,token);
        var screenshot=await a.PrepareAsync(fixture,"clipboard-image","screenshot.png",token,binding:a.ClipboardTransferToken(consent));
        var screenshotOffer=await Wait(screenshot.Id,"waiting",()=>{ send=a.SendAsync(screenshot,false,token); return Task.CompletedTask; });
        if (File.Exists(screenshotOffer.Path)) throw new IOException("An oversized-pixel PNG bypassed clipboard confirmation.");
        await b.DecideAsync(screenshotOffer,true);
        await send;
        var savedScreenshot=await File.ReadAllBytesAsync(screenshotOffer.Path,token);
        if (!savedScreenshot.AsSpan().SequenceEqual(png)) throw new IOException("The confirmed screenshot did not retain its bytes.");
        File.Delete(screenshotOffer.Path); // This negotiated fixture is not part of the separate cache-cleanup case.
        Console.WriteLine("PASS native large file, folder and clipboard consent; screenshot overflow and resumable files");
        var giant=Path.Combine(sandbox,"beyond-limit.bin");
        const long length=(1L<<30)+37;
        using (var file=File.Create(giant)) { file.Position=length-1; file.WriteByte(47); }
        var test=a.Describe(giant,"file","beyond-limit.bin",token);
        bool full=Environment.GetEnvironmentVariable("CAMPUSLINK_LARGE_FILE")=="1";
        long progress=0;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
        void Track(BrowserOutgoing row,long n)
        {
            if (row.Id!=test.Id) return;
            progress=n;
            if (!full && n>0) stop.Cancel();
        }
        a.SentProgress+=Track;
        var requestFile=await Wait(test.Id,"waiting",()=>{ send=a.SendAsync(test,false,stop.Token); return Task.CompletedTask; });
        if (requestFile.Size!=length || File.Exists(requestFile.Path)) throw new IOException("Unexpected size or premature storage access.");
        if (full)
        {
            await b.DecideAsync(requestFile,true);
            await send;
            using var file=File.OpenRead(requestFile.Path);
            file.Position=length-1;
            if (file.Length!=length || file.ReadByte()!=47 || progress!=length || requestFile.Count!=length)
                throw new IOException("Progress or content truncated after 1 GiB.");
            Console.WriteLine($"PASS native send and receive {progress} bytes, verified last byte");
        }
        else
        {
            await Wait(test.Id,"canceled",()=>b.DecideAsync(requestFile,true));
            try { await send; throw new IOException("Canceled send completed."); }
            catch (BrowserTransferStopped ex) when (ex.Status=="canceled") { }
            if (progress<=0 || requestFile.Count!=0 || File.Exists(requestFile.Path) || !File.Exists(giant))
                throw new IOException("Cancellation failed to discard only the partial file.");
            Console.WriteLine("PASS native file beyond 1 GiB, checkpoint progress, cancel and partial cleanup");
        }
        a.SentProgress-=Track;
    }

    internal static async Task RunProbeAsync(string sandbox,bool cloud,bool join,CancellationToken token)
    {
        using var host=new BrowserRtc(!join);
        var workspace = new WorkspaceFiles(Path.Combine(sandbox,"browser-share"));
        using var transfers=new BrowserTransfers(Path.Combine(sandbox,"browser-probe"),workspace:workspace);
        BrowserPairTicket? ticket=null;
        BrowserPairing? service=null;
        if(cloud && join)
        {
            var api=new BrowserPairing(new Uri(Environment.GetEnvironmentVariable("CAMPUSLINK_TEST_ORIGIN") ?? BrowserPairing.DefaultService));
            Console.WriteLine("WAIT");
            var code=await Console.In.ReadLineAsync(token) ?? throw new IOException("Browser code was not provided.");
            var joined=await api.JoinAsync("Windows 原生测试",code,token);
            int after=joined.Revision ?? -1;
            while(true)
            {
                var state=await api.StatusAsync(joined,after,token);
                if(state.Phase=="approved" && state.Sdp is { } offer)
                {
                    host.RemoteDescription(offer,true);
                    await api.AnswerAsync(joined,await host.LocalDescriptionAsync(false,token),token);
                    break;
                }
                after=state.Revision ?? throw new IOException("Expected a revision from the pairing service.");
            }
        }
        else if(join)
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
            var description=host.LocalDescriptionAsync(true,token);
            service=new(new Uri(Environment.GetEnvironmentVariable("CAMPUSLINK_TEST_ORIGIN") ?? BrowserPairing.DefaultService));
            ticket=await service.ReserveAsync("Windows 原生测试",token);
            Console.WriteLine("CODE "+ticket.Code);
            int after=ticket.Revision ?? -1;
            while(true)
            {
                var state=await service.StatusAsync(ticket,after,token);
                if(state.Phase=="requested") await service.ApproveAsync(ticket,await description,token);
                if(state.Phase=="answered" && state.Sdp is { } answer) { host.RemoteDescription(answer,false); break; }
                after=state.Revision ?? throw new IOException("Expected a revision from the pairing service.");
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
        var inbound = Receive(transfers);
        Console.WriteLine("READY");
        var clipboard = transfers.Clipboard ?? throw new IOException("Browser did not advertise clipboard binding.");
        var back = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        clipboard.Received += (_,kind,payload) => { if (kind == "text") back.TrySetResult(payload); };
        var bytes=Enumerable.Repeat((byte)37,708001).ToArray();
        var path=Path.Combine(sandbox,"native-offer.bin");
        await File.WriteAllBytesAsync(path,bytes,token);
        await transfers.SendAsync(await transfers.PrepareAsync(path,"file","native-offer.bin",token,"Windows/项目/native-offer.bin"),false,token);
        var shared = await inbound.Task.WaitAsync(TimeSpan.FromSeconds(20),token);
        if (workspace.Relative(shared.Path) != "网页/嵌套/回传.txt" ||
            await File.ReadAllTextAsync(shared.Path,token) != "browser file")
            throw new IOException("Browser file did not land in the Windows workspace.");
        clipboard.Enable(true);
        Console.WriteLine("SHARED");
        if(Encoding.UTF8.GetString(await back.Task.WaitAsync(TimeSpan.FromSeconds(30),token)) != "来自浏览器的文本")
            throw new IOException("Browser clipboard contents differ.");
        clipboard.Publish("text","来自 Windows 的自动同步"u8.ToArray());
        await Console.In.ReadLineAsync(token);
        Console.WriteLine("DONE");
    }
}
