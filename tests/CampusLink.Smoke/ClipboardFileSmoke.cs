using CampusLink.Core;

internal static class ClipboardFileSmoke
{
    internal static async Task RunAsync(BrowserTransfers a,BrowserTransfers b,Guid session,string root,CancellationToken token)
    {
        if (!a.SupportsClipboardFiles || !b.SupportsClipboardFiles) throw new IOException("Clipboard file capability not negotiated.");
        var first=Path.Combine(root,"第一份");
        var second=Path.Combine(root,"第二份");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        var paths = new[] { Path.Combine(first,"报告 😀.txt"),Path.Combine(second,"报告 😀.txt") };
        var bytes = new byte[BrowserTransfers.WindowBytes + 37];
        new Random(41).NextBytes(bytes);
        await File.WriteAllBytesAsync(paths[0],bytes,token);
        await File.WriteAllBytesAsync(paths[1],[],token);
        var batch=Path.Combine(root,"clipboard-file-batch");
        ClipboardFileBatch.Pack(batch,paths,token);
        if (new FileInfo(batch).Length!=ClipboardFileBatch.Measure(paths)) throw new IOException("Clipboard file package size mismatch.");
        if (Environment.GetEnvironmentVariable("CAMPUSLINK_LARGE_FILE")=="1")
        {
            string big=Path.Combine(first,"beyond-clipboard.bin"),archive=Path.Combine(root,"large.clip");
            using (var file=File.Create(big)) file.SetLength(BrowserTransfers.MaxClipboard+1);
            ClipboardFileBatch.Pack(archive,[big],token);
            var unpacked=ClipboardFileBatch.Unpack(archive,Path.Combine(root,"large-extracted")).Single();
            if (new FileInfo(unpacked).Length!=BrowserTransfers.MaxClipboard+1 ||
                new FileInfo(archive).Length>BrowserTransfers.Limit(BrowserTransfers.ClipboardFilesKind))
                throw new IOException("Large clipboard files were truncated.");
            Console.WriteLine("PASS clipboard file packing beyond 256 MiB and extraction");
        }

        foreach (var (sender,receiver) in new[] { (a,b),(b,a) })
        {
            var outgoing=await Prepare(sender);
            var offer=Observe(receiver,outgoing.Id,"waiting");
            var complete=Observe(receiver,outgoing.Id,"done");
            var sending=sender.SendAsync(outgoing,false,token);
            var row=await offer;
            if (File.Exists(row.Path) || sending.IsCompleted)
                throw new IOException("Clipboard files began transferring before the receiver accepted.");
            await receiver.DecideAsync(row,true,onlyWaiting:true);
            await sending;
            row=await complete;
            var copied=ClipboardFileBatch.Unpack(row.Path,Path.Combine(root,"clipboard-extracted"));
            if (copied.Length!=2 || copied[0]==copied[1] || copied.Any(x=>Path.GetFileName(x)!="报告 😀.txt") ||
                !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(copied[0])) || new FileInfo(copied[1]).Length!=0)
                throw new IOException("The copied files lost their name, bytes, or empty-file entry.");
        }

        var pending=await Prepare(a);
        var waiting=Observe(b,pending.Id,"waiting");
        var canceled=Observe(b,pending.Id,"canceled");
        var transfer=a.SendAsync(pending,false,token);
        await waiting;
        a.Clipboard!.PauseDesktopSession(session,true);
        try { await transfer; throw new InvalidOperationException("Transfer continued after clipboard pause."); }
        catch (BrowserTransferStopped ex) when (ex.Status=="canceled") { }
        if (File.Exists((await canceled).Path) || a.Clipboard.Active || b.Clipboard!.Active)
            throw new IOException("Clipboard pause left an active offer or payload.");
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Clipboard.Changed += OnResume;
        a.Clipboard.PauseDesktopSession(session,false);
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
        b.Clipboard.Changed -= OnResume;

        // Reject unsafe or incomplete received batches before exposing any path to Windows.
        using (var output=File.Open(batch,FileMode.Append)) output.WriteByte(0);
        var rejected=Path.Combine(root,"invalid-clipboard");
        try
        {
            ClipboardFileBatch.Unpack(batch,rejected);
            throw new InvalidOperationException("Trailing data was accepted in a clipboard batch.");
        }
        catch (IOException) { }
        if (Directory.EnumerateFiles(rejected,"*",SearchOption.AllDirectories).Any())
            throw new IOException("A failed file batch left a partially exposed copy.");
        Console.WriteLine("PASS remote clipboard file approval, both directions, duplicate names, empty file, pause and malformed batch");

        void OnResume() { if (b.Clipboard.Active) resumed.TrySetResult(); }

        Task<BrowserOutgoing> Prepare(BrowserTransfers sender)
        {
            int consent=sender.Clipboard!.CaptureConsent()!.Value;
            return sender.PrepareAsync(batch,BrowserTransfers.ClipboardFilesKind,"2 个文件",token,
                binding:sender.ClipboardTransferToken(consent));
        }

        async Task<BrowserIncoming> Observe(BrowserTransfers receiver,Guid id,string stage)
        {
            var observed=new TaskCompletionSource<BrowserIncoming>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Listen(BrowserIncoming row) { if (row.Id==id && row.Status==stage) observed.TrySetResult(row); }
            receiver.IncomingChanged += Listen;
            try { return await observed.Task.WaitAsync(TimeSpan.FromSeconds(10),token); }
            finally { receiver.IncomingChanged -= Listen; }
        }
    }
}
