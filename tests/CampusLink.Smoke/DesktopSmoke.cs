using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using CampusLink.Core;

internal static class DesktopSmoke
{
    // Baseline dimensions fixture, used by the protocol parser only. The WPF probe encodes real frames.
    private static byte[] Dimensions(int width,int height) =>
        [0xff,0xd8,0xff,0xc0,0,8,8,(byte)(height>>8),(byte)height,(byte)(width>>8),(byte)width,1,0xff,0xd9];

    private static byte[] Header(int seq,int count,DesktopRegion box,DesktopPixels format=DesktopPixels.Jpeg)
    {
        var b=new byte[21];
        BinaryPrimitives.WriteInt32LittleEndian(b,seq);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4),count);
        int[] fields=[box.Width,box.Height,box.X,box.Y,box.RegionWidth,box.RegionHeight];
        for (int i=0;i<fields.Length;i++) BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8+2*i),(ushort)fields[i]);
        b[20]=(byte)format;
        return b;
    }

    internal static void ValidateProtocol()
    {
        static void Invalid(Action test)
        {
            try { test(); }
            catch (IOException) { return; }
            throw new InvalidOperationException("Invalid desktop packet was accepted.");
        }
        var box=new DesktopRegion(1920,1080,0,0,1920,1080);
        var small=new DesktopRegion(1920,1080,64,64,128,64);
        var bytes=Dimensions(1920,1080);
        Invalid(()=>new DesktopFrameReader().Start(Header(1,bytes.Length,small)));
        Invalid(()=>new DesktopFrameReader().Start(Header(1,DesktopProtocol.MaxImage+1,box)));
        Invalid(()=>new DesktopFrameReader().Start(Header(1,bytes.Length,box with { RegionWidth=1921 })));
        var reader=new DesktopFrameReader();
        reader.Start(Header(1,bytes.Length,box));
        Invalid(()=>reader.Start(Header(2,bytes.Length,small)));
        if (reader.Read(bytes.AsSpan(0,3)) is not null ||
            reader.Read(bytes.AsSpan(3)) is not { Sequence:1,Region.Full:true })
            throw new InvalidOperationException("Desktop frame did not assemble ordered fragments.");
        reader.Start(Header(2,bytes.Length,small));
        if (reader.Read(Dimensions(128,64)) is not { Sequence:2 })
            throw new InvalidOperationException("Desktop delta failed after a full frame.");
        Invalid(()=>reader.Start(Header(4,bytes.Length,box)));
        Invalid(()=>reader.Start(Header(3,bytes.Length,small,DesktopPixels.Av1)));
        Invalid(()=>reader.Start(Header(3,bytes.Length,small,DesktopPixels.Hevc)));
        var move=new DesktopFrame(3,small,[16,0,0],DesktopPixels.Scroll);
        Invalid(()=>new DesktopFrameReader().Start(Header(1,move.Image.Length,small,DesktopPixels.Scroll)));
        reader.Start(Header(3,move.Image.Length,small,DesktopPixels.Scroll));
        if (reader.Read(move.Image) is not { Format:DesktopPixels.Scroll } scroll || DesktopScroll.Decode(scroll).SourceY!=16)
            throw new IOException("An ordered scroll-only update did not assemble.");
        Invalid(()=>DesktopScroll.Decode(move with { Image=[0xff,0xff,0] }));
        Invalid(()=>DesktopScroll.Decode(move with { Image=[16,0,1] }));
        Invalid(()=>DesktopScroll.Decode(move with { Image=[16,0,0,0] }));
        Invalid(()=>new DesktopFrameReader().Start(Header(1,bytes.Length,box,DesktopPixels.H264))); // uncoded dimensions
        var videoBox=new DesktopRegion(1920,1072,0,0,1920,1072);
        new DesktopFrameReader().Start(Header(1,bytes.Length,videoBox,DesktopPixels.Av1));
        new DesktopFrameReader().Start(Header(1,bytes.Length,videoBox,DesktopPixels.Hevc));
        try
        {
            // Frame OBU before a sequence header; never hand it to Media Foundation.
            new DesktopVideoBounds().Check(new DesktopFrame(1,videoBox,[0x32,0],DesktopPixels.Av1));
            throw new InvalidOperationException("An unconfigured video sequence was accepted.");
        }
        catch (InvalidDataException) { }
        try
        {
            new DesktopVideoBounds().Check(new DesktopFrame(1,videoBox,[0,0,1,0x26,1,0xe0],DesktopPixels.Hevc));
            throw new InvalidOperationException("An HEVC slice without validated parameter sets was accepted.");
        }
        catch (InvalidDataException) { }

        var bad=new DesktopFrameReader();
        bad.Start(Header(1,bytes.Length,box));
        Invalid(()=>bad.Read(Dimensions(1900,1080)));
        DesktopInput input = new(DesktopInputKind.MouseUp,65535,22762,1);
        var forbidden = new DesktopInput(DesktopInputKind.KeyDown, Detail: 255).Encode();
        if (!DesktopInput.TryRead(input.Encode(),out var value) || value!=input || DesktopInput.TryRead(forbidden,out _))
            throw new InvalidOperationException("Desktop input encoding or validation failed.");
        var source=new byte[128*64*4];
        new Random(31).NextBytes(source);
        using var output=new MemoryStream();
        using (var z=new ZLibStream(output,CompressionLevel.Fastest,true)) z.Write(source);
        var lossless=new DesktopFrame(2,small,output.ToArray(),DesktopPixels.LosslessBgr32);
        var restored=new byte[source.Length];
        lossless.DecodeLossless(restored);
        if (!restored.SequenceEqual(source)) throw new IOException("Lossless desktop region changed the source pixels.");
        Invalid(()=> (lossless with { Region=small with { RegionWidth=127 } }).DecodeLossless(new byte[127*64*4]));

        const string composed="中文输入测试：CampusLink，𠮷";
        if (DesktopText.Encode(composed) is not { } utf8 || DesktopText.Read(utf8)!=composed ||
            DesktopText.Read([0xc0,0xaf]) is not null || DesktopText.Encode("\t\r\n") is not null ||
            DesktopText.Encode(new string('文',DesktopText.MaxCharacters+1)) is not null)
            throw new IOException("IME Unicode text encoding or validation failed.");
        if (!LocalWake.TryMac("24-D0-9B-19-AB-04",out var mac) || LocalWake.TryMac("01:22:33:44:55:66",out _))
            throw new IOException("Wake-on-LAN target validation failed.");
        var packet=LocalWake.Packet(mac);
        if (packet.Length!=102 || packet.Take(6).Any(b=>b!=255) ||
            !packet.Skip(6).Chunk(6).All(copy=>copy.SequenceEqual(mac)) ||
            !LocalWake.Broadcast(IPAddress.Parse("192.168.6.100"),IPAddress.Parse("255.255.252.0")).Equals(IPAddress.Parse("192.168.7.255")))
            throw new IOException("Wake-on-LAN packet or local subnet broadcast was wrong.");
        Console.WriteLine("PASS desktop frame and coded-video bounds, lossless pixels, IME input, and local Wake-on-LAN packet");
    }

    internal static async Task CongestionAsync(CancellationToken outer)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(outer);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var token=limit.Token;
        var packets=Channel.CreateUnbounded<byte[]>();
        var full=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int queued=0,sent=0;
        var wire=new DesktopTransport(_=>Volatile.Read(ref queued),(_,packet)=>
        {
            int amount=Interlocked.Add(ref queued,packet.Length);
            if (packet[0]==(byte)DesktopMessage.Pixels && amount>DesktopTransport.FrameQueueBudget)
                throw new IOException($"A video fragment exceeded the queue budget: {amount} bytes.");
            packets.Writer.TryWrite(packet.ToArray());
            // The header plus three max-size pieces fill the queue enough to block the fourth.
            if (Interlocked.Increment(ref sent)==4) full.SetResult();
        });
        wire.Bind(1);
        wire.Open();
        var id=Guid.NewGuid();
        var pixels=new byte[DesktopProtocol.MaxImage];
        new Random(42).NextBytes(pixels);
        var frame=new DesktopFrame(1,new(1920,1080,0,0,1920,1080),pixels,DesktopPixels.LosslessBgr32);
        var writing=Task.Run(()=>frame.Send(wire,id,token),token);
        try
        {
            await full.Task.WaitAsync(token);
            if (writing.IsCompleted) throw new IOException("A burst did not stop at the send budget.");
            DesktopProtocol.Send(wire,DesktopMessage.Pulse,id);
            var reader=new DesktopFrameReader();
            bool pulse=false;
            while (true)
            {
                var packet=await packets.Reader.ReadAsync(token);
                Interlocked.Add(ref queued,-packet.Length);
                if (!DesktopProtocol.TryRead(packet,out var kind,out var received) || received!=id)
                    throw new IOException("The congested frame lost its session ID.");
                if (kind==DesktopMessage.Pulse) pulse=true;
                else if (kind==DesktopMessage.Frame) reader.Start(packet.AsSpan(DesktopProtocol.HeaderSize));
                else if (reader.Read(packet.AsSpan(DesktopProtocol.HeaderSize)) is { } assembled)
                {
                    if (!pulse || !assembled.Image.SequenceEqual(pixels))
                        throw new IOException("A heartbeat waited for the entire frame, or frame bytes were lost.");
                    break;
                }
            }
            await writing.WaitAsync(token);

            // Ending a session must also stop workers stalled behind congestion.
            Volatile.Write(ref queued,DesktopTransport.FrameQueueBudget);
            using var ending=CancellationTokenSource.CreateLinkedTokenSource(token);
            var blocked=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var endingWire=new DesktopTransport(_=> { blocked.TrySetResult(); return queued; },(_,_)=>throw new IOException("Sent after cancellation."));
            endingWire.Bind(2);
            endingWire.Open();
            var stalled=Task.Run(()=>frame.Send(endingWire,id,ending.Token),ending.Token);
            try { await blocked.Task.WaitAsync(token); }
            finally { ending.Cancel(); }
            try { await stalled.WaitAsync(token); throw new IOException("A stalled desktop sender ignored cancellation."); }
            catch (OperationCanceledException) when (stalled.IsCanceled) { }
            finally { endingWire.Stop(); }
        }
        finally
        {
            limit.Cancel();
            wire.Stop();
            try { await writing; }
            catch (OperationCanceledException) { }
        }
        Console.WriteLine("PASS congested desktop frame: bounded fragments, interleaved heartbeat, exact bytes, and cancelable backpressure");
    }

    internal static async Task RecoveryAsync(string root,CancellationToken outer)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(outer);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        var token=limit.Token;
        using var a=new BrowserRtc(true,useStun:false,desktopEnabled:true,desktopVideo:DesktopVideoFormats.H264|DesktopVideoFormats.Hevc,desktopScroll:true);
        using var b=new BrowserRtc(false,useStun:false,desktopEnabled:true,desktopVideo:DesktopVideoFormats.Av1);
        using var filesA=new BrowserTransfers(Path.Combine(root,"repair-a"));
        using var filesB=new BrowserTransfers(Path.Combine(root,"repair-b"),workspace:new(Path.Combine(root,"repair-files")));
        b.RemoteDescription(await a.LocalDescriptionAsync(true,token),true);
        a.RemoteDescription(await b.LocalDescriptionAsync(false,token),false);
        await Task.WhenAll(filesA.AttachAsync(a,token),filesB.AttachAsync(b,token));
        object leftLink=filesA.Connection!,rightLink=filesB.Connection!;
        using var identity=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var left=filesA.Desktop!;
        var right=filesB.Desktop!;
        await Task.WhenAll(left.WaitReadyAsync(token),right.WaitReadyAsync(token));
        if (!left.SupportsRequestReceipt || !right.SupportsRequestReceipt) throw new IOException("Recovery was not negotiated.");

        // Reproduce the stuck request: the far-end desktop reader is dead, but the original
        // native channel still accepts sends and both devices' file connections remain live.
        right.Stop();
        DesktopProtocol.Send(left,DesktopMessage.Request,Guid.NewGuid());
        if (left.Closed.IsCancellationRequested || !right.Closed.IsCancellationRequested ||
            !ReferenceEquals(filesB.Connection,rightLink)) throw new IOException("The split-link fixture did not reproduce.");
        await Repair(filesA,left);
        await ReadReceipt(left,right);
        await Repair(filesB,right);
        await ReadReceipt(right,left);

        var received=new TaskCompletionSource<BrowserIncoming>(TaskCreationOptions.RunContinuationsAsynchronously);
        filesB.IncomingChanged+=item => { if (item.Status=="done") received.TrySetResult(item); };
        string path=Path.Combine(root,"after-desktop-repair.txt");
        await File.WriteAllTextAsync(path,"a live file link",token);
        await filesA.SendAsync(await filesA.PrepareAsync(path,"file","after-desktop-repair.txt",token),false,token);
        var row=await received.Task.WaitAsync(token);
        if (await File.ReadAllTextAsync(row.Path,token)!="a live file link")
            throw new IOException("The existing file channel did not survive desktop recovery.");
        Console.WriteLine("PASS half-open desktop recovery from either peer, retained trust, and uninterrupted file link");

        async Task Repair(BrowserTransfers requester,DesktopTransport previous)
        {
            var oldLeft=left;
            var oldRight=right;
            var readyA=new TaskCompletionSource<DesktopTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyB=new TaskCompletionSource<DesktopTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnA(object link,DesktopTransport next) { if (ReferenceEquals(link,leftLink)) readyA.TrySetResult(next); }
            void OnB(object link,DesktopTransport next) { if (ReferenceEquals(link,rightLink)) readyB.TrySetResult(next); }
            filesA.DesktopReplaced+=OnA;
            filesB.DesktopReplaced+=OnB;
            try
            {
                if (!requester.RepairDesktop(previous)) throw new IOException("Repair request was not sent.");
                left=await readyA.Task.WaitAsync(token);
                right=await readyB.Task.WaitAsync(token);
                await Task.WhenAll(left.WaitReadyAsync(token),right.WaitReadyAsync(token));
                if (left.Generation!=oldLeft.Generation+1 || right.Generation!=left.Generation ||
                    !oldLeft.Closed.IsCancellationRequested || !oldRight.Closed.IsCancellationRequested ||
                    requester.RepairDesktop(previous) || !ReferenceEquals(filesA.Connection,leftLink) ||
                    !ReferenceEquals(filesB.Connection,rightLink) || left.LocalVideo!=(DesktopVideoFormats.H264|DesktopVideoFormats.Hevc) ||
                    right.RemoteVideo!=left.LocalVideo || !right.SupportsTextInput ||
                    !left.LocalScroll || left.RemoteScroll || right.LocalScroll || !right.RemoteScroll)
                    throw new IOException("Desktop repair replaced the file link, lost capabilities, or accepted a stale generation.");
            }
            finally
            {
                filesA.DesktopReplaced-=OnA;
                filesB.DesktopReplaced-=OnB;
            }
        }

        async Task ReadReceipt(DesktopTransport source,DesktopTransport target)
        {
            Guid request=Guid.NewGuid();
            var proof=source.CreateTrustProof(request,identity) ?? throw new IOException("Repaired link lost the trust proof.");
            await using var toTarget=target.ReadAsync(token).GetAsyncEnumerator();
            await using var toSource=source.ReadAsync(token).GetAsyncEnumerator();
            DesktopProtocol.Send(source,DesktopMessage.Request,request,proof);
            if (!await toTarget.MoveNextAsync() || !DesktopProtocol.TryRead(toTarget.Current,out var kind,out var id) ||
                kind!=DesktopMessage.Request || id!=request ||
                target.VerifyTrustProof(id,toTarget.Current.AsSpan(DesktopProtocol.HeaderSize)) is null)
                throw new IOException("Reissued desktop request did not reach the trusted receiver.");
            DesktopProtocol.Send(target,DesktopMessage.RequestReceived,id);
            if (!await toSource.MoveNextAsync() || !DesktopProtocol.TryRead(toSource.Current,out kind,out var receipt) ||
                kind!=DesktopMessage.RequestReceived || receipt!=request)
                throw new IOException("A request receipt did not return on the replacement channel.");
        }
    }

    internal static async Task NativeAsync(string root,CancellationToken token)
    {
        const DesktopVideoFormats legacy=DesktopVideoFormats.H264|DesktopVideoFormats.Av1;
        using var a=new BrowserRtc(true,useStun:false,desktopEnabled:true,desktopVideo:DesktopVideoFormats.All);
        using var b=new BrowserRtc(false,useStun:false,desktopEnabled:true,desktopVideo:legacy) { CanNegotiateDesktopRecovery=false };
        using var filesA=new BrowserTransfers(Path.Combine(root,"desktop-a"),clipboardEnabled:false,desktopClipboardOnly:true,clipboardFiles:true);
        using var filesB=new BrowserTransfers(Path.Combine(root,"desktop-b"),workspace:new(Path.Combine(root,"desktop-shared")),
            clipboardEnabled:false,desktopClipboardOnly:true,clipboardFiles:true);
        b.RemoteDescription(await a.LocalDescriptionAsync(true,token),true);
        a.RemoteDescription(await b.LocalDescriptionAsync(false,token),false);
        await Task.WhenAll(filesA.AttachAsync(a,token),filesB.AttachAsync(b,token));
        var left=filesA.Desktop ?? throw new IOException("Host did not advertise its extra channel.");
        var right=filesB.Desktop ?? throw new IOException("Guest did not advertise its extra channel.");
        await Task.WhenAll(left.WaitReadyAsync(token),right.WaitReadyAsync(token));
        if (!left.SupportsTextInput || !right.SupportsTextInput) throw new IOException("IME text capability was not negotiated.");
        if (left.RemoteVideo!=legacy || right.RemoteVideo!=DesktopVideoFormats.All)
            throw new IOException("Desktop video capabilities were not negotiated independently in each direction.");
        if (left.SupportsRequestReceipt || right.SupportsRequestReceipt || filesA.RepairDesktop(left) || filesB.RepairDesktop(right))
            throw new IOException("A legacy peer incorrectly negotiated recovery.");

        var id=Guid.NewGuid();
        using var identity=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var proof=right.CreateTrustProof(id,identity) ?? throw new IOException("Desktop trust capability was not negotiated.");
        string expected=Convert.ToBase64String(identity.ExportSubjectPublicKeyInfo());
        if (left.VerifyTrustProof(id,proof)!=expected || left.VerifyTrustProof(Guid.NewGuid(),proof) is not null ||
            right.VerifyTrustProof(id,proof) is not null ||
            DesktopTrustProof.Verify(proof,left.LocalChallenge,id,left.RemoteFingerprint!,new byte[32]) is not null)
            throw new IOException("Trusted desktop proof is not bound to request, peer and negotiated DTLS connection.");
        var appProof=right.CreateTrustProof(id,identity,streaming:false,app:true) ??
            throw new IOException("Remote application trust was not negotiated.");
        if (left.VerifyTrustProof(id,appProof,streaming:false,app:true)!=expected ||
            left.VerifyTrustProof(id,appProof) is not null ||
            left.VerifyTrustProof(id,appProof,streaming:true) is not null ||
            left.VerifyTrustProof(id,proof,streaming:false,app:true) is not null ||
            left.VerifyTrustProof(Guid.NewGuid(),appProof,streaming:false,app:true) is not null)
            throw new IOException("Remote application proof is not isolated from desktop or other requests.");
        right.SupportsRemoteAppTrust=false;
        if (right.CreateTrustProof(id,identity,streaming:false,app:true) is not null)
            throw new IOException("A legacy peer must receive the original app request without a proof.");
        proof[^1]^=1;
        if (left.VerifyTrustProof(id,proof) is not null) throw new IOException("Invalid signature was accepted.");
        Console.WriteLine("PASS desktop trust proof bound to the request and DTLS connection");

        var received=new TaskCompletionSource<BrowserIncoming>(TaskCreationOptions.RunContinuationsAsynchronously);
        filesB.IncomingChanged+=item => { if (item.Status=="done") received.TrySetResult(item); };
        var file=Path.Combine(root,"desktop-concurrent.txt");
        const string payload="文件和桌面独立收发";
        await File.WriteAllTextAsync(file,payload,token);
        var sending=filesA.SendAsync(await filesA.PrepareAsync(file,"file","desktop.txt",token),false,token);

        DesktopProtocol.Send(right,DesktopMessage.Request,id);
        await using var controls=left.ReadAsync(token).GetAsyncEnumerator();
        if (!await controls.MoveNextAsync() || !DesktopProtocol.TryRead(controls.Current,out var m,out var s) ||
            m!=DesktopMessage.Request || s!=id) throw new IOException("Remote request did not arrive on the desktop channel.");
        DesktopProtocol.Send(left,DesktopMessage.Accept,id,[1]);
        var hostClip = filesA.Clipboard ?? throw new IOException("Missing room desktop clipboard.");
        var viewerClip = filesB.Clipboard ?? throw new IOException("Missing peer room desktop clipboard.");
        if (hostClip.ManualAvailable || viewerClip.ManualAvailable)
            throw new IOException("Room desktop enabled general clipboard requests.");
        var bindHost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bindViewer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hostClip.Changed += () => { if (hostClip.Automatic) bindHost.TrySetResult(); };
        viewerClip.Changed += () => { if (viewerClip.Automatic) bindViewer.TrySetResult(); };
        hostClip.SetDesktopSession(id);

        // Spread one frame across many native messages; use an opaque fixture to hold chunk boundaries stable.
        var blob=new byte[143021];
        var fixture=Dimensions(1920,1080);
        fixture.AsSpan(0,fixture.Length-2).CopyTo(blob);
        blob[^2]=0xff; blob[^1]=0xd9;
        new DesktopFrame(1,new(1920,1080,0,0,1920,1080),blob).Send(left,id);
        await using var images=right.ReadAsync(token).GetAsyncEnumerator();
        var reader=new DesktopFrameReader();
        bool accepted=false,shown=false;
        while (await images.MoveNextAsync())
        {
            var msg=images.Current;
            if (!DesktopProtocol.TryRead(msg,out m,out s) || s!=id) throw new IOException("Desktop session identity was lost.");
            var body=msg.AsSpan(DesktopProtocol.HeaderSize);
            if (m==DesktopMessage.Accept && body.Length==1 && body[0]==1) accepted=true;
            else if (m==DesktopMessage.Frame && accepted) reader.Start(body);
            else if (m==DesktopMessage.Pixels && accepted)
            {
                if (reader.Read(body) is not { } frame) continue;
                if (!frame.Image.SequenceEqual(blob)) throw new IOException("Desktop fragments did not reassemble.");
                shown=true;
                break;
            }
            else throw new IOException("Unexpected desktop message.");
        }

        if (!shown) throw new IOException("No assembled desktop frame reached the controller.");
        viewerClip.SetDesktopSession(id);
        await Task.WhenAll(bindHost.Task,bindViewer.Task).WaitAsync(TimeSpan.FromSeconds(5),token);
        var synced = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewerClip.Received += (_,_,bytes) => synced.TrySetResult(bytes);
        if (!hostClip.Publish("text","远程会话剪贴板"u8.ToArray()) ||
            !(await synced.Task.WaitAsync(TimeSpan.FromSeconds(5),token)).AsSpan().SequenceEqual("远程会话剪贴板"u8))
            throw new IOException("Room clipboard did not arrive through the paired file channel.");
        await sending.WaitAsync(TimeSpan.FromSeconds(10),token);
        await ClipboardFileSmoke.RunAsync(filesA,filesB,id,root,token);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewerClip.Changed += () => { if (!viewerClip.Active) stopped.TrySetResult(); };
        hostClip.SetDesktopSession(null);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        if (viewerClip.Publish("text","must not sync"u8.ToArray())) throw new IOException("Clipboard still active after remote stop.");
        var row=await received.Task.WaitAsync(TimeSpan.FromSeconds(8),token);
        if (await File.ReadAllTextAsync(row.Path,token)!=payload) throw new IOException("Desktop traffic interfered with file transfer.");
        b.Dispose();
        if (!right.Closed.IsCancellationRequested) throw new IOException("Desktop channel survived its paired connection.");
        Console.WriteLine("PASS native desktop capability, bidirectional messages, concurrent file and disconnect");
    }
}
