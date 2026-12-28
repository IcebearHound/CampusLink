using System.Runtime.InteropServices;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private readonly Dictionary<BrowserIncoming,(BrowserClipboard Live,int Consent,uint Sequence)> filePasteOnArrival = [];
    private readonly Dictionary<BrowserIncoming,string[]> clipboardFileCopies = [];
    private readonly HashSet<BrowserIncoming> preparingFileCopies = [];

    internal Task ShareClipboardFilesAsync(string[] paths,BrowserClipboard live,int consent)
    {
        if (closed || live != ClipboardBinding || live.CaptureConsent() != consent) return Task.CompletedTask;
        if (!ClipboardEngine.SupportsClipboardFiles)
        {
            if (live.Automatic) main.ToastMessage("两端都需要更新 Windows 版 CampusLink 才能复制文件。");
            return Task.CompletedTask;
        }
        string name = paths.Length == 1 ? BrowserTransfers.SafeName(Path.GetFileName(paths[0])) : $"{paths.Length} 个文件";
        return QueueClipboardAsync(BrowserTransfers.ClipboardFilesKind,name,consent,Stage,
            () => main.RecordClipboardFiles(paths,"本机"));

        async Task Stage(string path,CancellationToken token)
        {
            long total=await Task.Run(()=>ClipboardFileBatch.Measure(paths),token);
            if (closed || live!=ClipboardBinding || live.CaptureConsent()!=consent) throw new OperationCanceledException();
            // Ordinary Ctrl+C should not silently stage gigabytes on a bound computer.
            if (total>BrowserTransfers.MaxClipboard && !await main.Requests.AskAsync("发送复制的大文件？",
                $"要将「{name}」发给「{ClipboardPeerName}」吗？本机会先生成约 {FileSize.Format(total)} 的临时文件。对方仍需确认接收。",
                "准备发送",token,"不发送")) throw new OperationCanceledException();
            if (closed || live!=ClipboardBinding || live.CaptureConsent()!=consent) throw new OperationCanceledException();
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
            var item=activity.Add(name,ClipboardPeerName,true);
            item.Peer=ClipboardEngine.Peer ?? Guid.Empty;
            item.Cancel=stop.Cancel;
            item.Update("packing",size:total,bytes:0);
            item.Controls("packing",actions=>Button(actions,"取消打包",()=>item.Cancel?.Invoke(),"close"));
            var progress=new Progress<long>(count=>
            {
                if (item.Cancel is not null) item.Update("packing",size:total,bytes:Math.Min(total,count));
            });
            try
            {
                await Task.Run(()=>ClipboardFileBatch.Pack(path,paths,stop.Token,progress),stop.Token);
                stop.Token.ThrowIfCancellationRequested();
            }
            finally { item.Cancel=null; activity.Remove(item); }
        }
    }

    private void TrackClipboardFileOffer(BrowserIncoming row)
    {
        if (row.Status == "done" && filePasteOnArrival.Remove(row,out var approval))
            _ = CopyClipboardFilesAsync(row,approval);
        else if (row.Status is "failed" or "canceled" or "skipped" or "expired")
        {
            filePasteOnArrival.Remove(row);
            clipboardFileCopies.Remove(row);
        }
    }

    private async Task CopyClipboardFilesAsync(BrowserIncoming row,(BrowserClipboard Live,int Consent,uint Sequence)? approval = null)
    {
        if (closed || row.Status != "done" || !preparingFileCopies.Add(row)) return;
        clipboardWrites++;
        try
        {
            uint sequence = approval?.Sequence ?? ClipboardBridge.Sequence;
            bool CanApply() => !closed && row.Status == "done" && ClipboardBridge.Sequence == sequence &&
                (approval is not { } grant || ClipboardBinding == grant.Live && grant.Live.CaptureConsent() == grant.Consent);

            if (main.CacheCleaning)
            {
                if (!closed) main.ToastMessage("到传输记录点「复制文件」，再到目标文件夹粘贴。");
                return;
            }
            if (!clipboardFileCopies.TryGetValue(row,out var paths) || !paths.All(File.Exists))
            {
                var root = cache.Root(true);
                string sender = roomOffers.TryGetValue(row,out var source) ? source.Name : peerName;
                paths = await Task.Run(() => ClipboardFileBatch.Unpack(row.Path,root));
                if (closed || row.Status != "done") return;
                clipboardFileCopies[row] = paths;
                // A newer copy blocks automatic paste, not the history of this accepted transfer.
                main.RecordClipboardFiles(paths,"对方 · " + sender);
            }
            var content = ClipboardBridge.FileCopy(paths);
            for (int attempt=0; CanApply(); attempt++)
            {
                try
                {
                    Clipboard.SetDataObject(content,true);
                    main.ToastMessage("文件已复制。请到目标文件夹按 Ctrl+V。");
                    return;
                }
                catch (ExternalException) when (attempt < 4) { await Task.Delay(40 * (attempt+1)); }
            }
            if (!closed) main.ToastMessage("剪贴板已变化。可在剪贴板记录中点「复制文件」。");
        }
        catch (Exception ex) when (Expected(ex))
        { if (!closed) main.ToastMessage("无法复制收到的文件：" + Message(ex)); }
        finally
        {
            clipboardWrites--;
            preparingFileCopies.Remove(row);
        }
    }
}
