namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private readonly TransferActivity activity=new();
    private readonly Dictionary<BrowserIncoming,TransferActivity.Item> incoming=[];
    internal TransferActivity ActivityPanel=>activity;
    internal bool WorkspaceBusy => saving;

    internal bool InUse(WorkspaceFiles files,WorkspaceEntry[] entries)
    {
        var chosen=entries.Select(e=>e.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Uses(SendJob job)
        {
            if (job.Activity?.Stage=="canceled" || job.Binding is not null) return false;
            if (job.SourcePath is null) return true; // Legacy folder archive, possibly still being built.
            for (var path=files.Relative(job.SourcePath);path is not null;)
            {
                if (chosen.Contains(path)) return true;
                int slash=path.LastIndexOf('/');
                if (slash<0) break;
                path=path[..slash];
            }
            return false;
        }
        return outgoing is not null && Uses(outgoing) || sendQueue.Any(Uses) ||
            AllRoomPeers.Any(p=>p.Upload?.Jobs.Any(Uses)==true);
    }

    private void ListQueued(IEnumerable<SendJob> jobs,List<SendJob> queue,string device,RoomUpload? upload=null)
    {
        foreach (var job in jobs)
        {
            if (job.Binding is not null) continue;
            var entry=job.Activity=activity.Add(job.Name,device,true);
            entry.Update("queued");
            entry.Controls("queued",actions=>Button(actions,"取消排队",()=>
            {
                if (entry.Stage!="queued" || !queue.Remove(job)) return;
                entry.Update("canceled");
                entry.Controls(null);
                if (upload is null) UpdatePendingCount();
                else if (upload.Current?.Activity is { } current)
                    current.Update(current.Stage,current.Note,current.Size,current.Bytes,Math.Max(0,queue.Count-1));
            },"close"));
        }
    }

    private static void RemoveQueued(List<SendJob> jobs,BrowserFolder? group=null)
    {
        jobs.RemoveAll(job=>
        {
            if (group is not null && job.Group!=group || job.Activity is not { Stage:"queued" } entry) return false;
            entry.Update("canceled");
            entry.Controls(null);
            return true;
        });
    }

    private static string FolderWarning(SendJob job,List<SendJob> queue) =>
        job.Group is not null && queue.Any(next=>next!=job && next.Group==job.Group)
            ? "同一文件夹中尚未发送的项目也会取消。" : "";

    private void UpdatePendingCount()
    {
        if (outgoing?.Activity is { } entry)
            entry.Update(entry.Stage,entry.Note,entry.Size,entry.Bytes,sendQueue.Count);
    }

    private void ReportSend(SendJob job,string stage,string note="",long? bytes=null)
    {
        bool progress=stage is "sending" or "preparing" && stage==sendStage;
        sendStage=stage;
        var entry=job.Activity??=activity.Add(job.Name,peerName,true);
        entry.Peer=job.Peer;
        if (!progress) entry.Cancel=()=>{ if (outgoing==job) CancelOutgoing(); };
        int pending=stage is "done" or "skipped" or "abandoned" ? 0 : sendQueue.Count;
        if (stage is "paused" or "interrupted" && entry.Stage!="preparing") bytes??=entry.Bytes;
        entry.Update(stage,note,job.Item?.Size,bytes,pending);
        if (stage is "done" or "skipped" or "abandoned") entry.Controls(null);
        else if (!progress) UpdateSendControls();
    }

    private void UpdateSendControls()
    {
        if (outgoing is not { Activity: { } entry } job) return;
        bool pause=sending is not null && sendStage!="checking";
        bool cancel=pause || sendStage is "paused" or "interrupted";
        bool retry=sending is null && transfers.Peer==job.Peer &&
            (sendStage!="canceled" || transfers.SupportsControls) &&
            (job.Binding is null || transfers.CanSendClipboard(job.Binding));
        bool abandon=sending is null;
        bool resume=sendStage=="paused";
        if (sendStage=="canceled")
        {
            entry.ForgetNote=FolderWarning(job,sendQueue);
            entry.Forget=()=>
            {
                if (outgoing!=job || sending is not null) return;
                SkipFolder(job.Group);
                outgoing=null;
                Refresh();
                _=RunSending();
            };
        }
        entry.Controls((pause,cancel,retry,abandon,resume),actions=>
        {
            if (retry) Button(actions,resume ? "继续发送" : "重试发送",RunSending,resume ? "play" : "refresh")
                .SetResourceReference(FrameworkElement.StyleProperty,"Primary");
            if (pause) Button(actions,"暂停发送",()=>pausing?.Cancel(),"pause");
            if (cancel) Button(actions,"取消发送",CancelOutgoing,"close");
            if (abandon && (sendStage!="canceled" || sendQueue.Count>0)) Button(actions,"放弃此项",async ()=>
            {
                if (outgoing!=job || sending is not null) return;
                CancelOutgoing();
                SkipFolder(job.Group);
                outgoing=null;
                ReportSend(job,"abandoned");
                Refresh();
                await RunSending();
            },"trash").SetResourceReference(FrameworkElement.StyleProperty,"Caution");
        });
    }

    private void ReportIncoming(BrowserIncoming row,BrowserTransfers engine)
    {
        if (row.Status=="expired")
        {
            roomOffers.Remove(row);
            if (incoming.Remove(row,out var old)) activity.Remove(old);
            return;
        }
        if (!incoming.TryGetValue(row,out var entry))
        {
            string source=roomOffers.TryGetValue(row,out var member) ? member.Name : peerName;
            entry=activity.Add(row.Relative ?? row.Name,source,false);
            entry.Peer=row.Peer;
            incoming.Add(row,entry);
        }
        string note="";
        if (row.Status=="waiting" && row.Group is { } group)
            note=$"整个文件夹：{row.Relative?.Split('/')[0]} · {FileSize.Format(group.Size)}";
        if (row.Status=="done" && row.Kind=="file")
        {
            if (entry.Stage!="done")
                main.RecordReceived(roomOffers.ContainsKey(row) ? Guid.NewGuid() : row.Id,row.Path,row.Size,notify:true);
            string actual=Path.GetFileName(row.Path);
            if (actual!=Path.GetFileName(row.Relative ?? row.Name)) note="已保存为："+actual;
        }
        if (row.Status=="failed") note="无法保存或校验文件，请检查剩余空间和写入权限后重试。";
        bool progress=row.Status is "receiving" or "checking" && entry.Stage==row.Status;
        if (row.Status=="receiving" && !progress) entry.Cancel=()=>_ = Decide(row,false);
        entry.Update(row.Status,note,row.Size,row.Status=="checking" ? row.CheckedBytes : row.Count);
        if (progress) return;
        bool canRetry=engine.CanRetry(row);
        bool active=engine.Peer==row.Peer;
        entry.Controls((row.Status,canRetry,active),actions=>
        {
            if (row.Status=="waiting")
            {
                Button(actions,row.Kind==BrowserTransfers.ClipboardFilesKind ? "接收并复制" :
                    row.Group is null ? "接收" : "接收文件夹",()=>RespondToTransfer(row,true),"download")
                    .SetResourceReference(FrameworkElement.StyleProperty,"Primary");
                Button(actions,"拒绝",()=>RespondToTransfer(row,false),"close");
            }
            if (row.Status=="receiving") Button(actions,"暂停接收",()=>RunReceiveAction(()=>engine.PauseAsync(row)),"pause");
            if (canRetry) Button(actions,row.Status=="paused" ? "继续接收" : "重试接收",()=>engine.RequestRetry(row),
                row.Status=="paused" ? "play" : "refresh");
            if (row.Status is "receiving" or "paused" or "interrupted")
                Button(actions,"取消接收",()=>Decide(row,false),"close");
            if (row.Status!="done") return;
            if (row.Kind=="file")
            {
                Button(actions,"显示文件",()=>main.Locate(row.Path),"folder");
                if (row.Workspace is not null && row.SavedAt is not null)
                    Button(actions,"移除文件",()=>RemoveReceived(row,entry),"trash");
            }
            if (row.Kind==BrowserTransfers.ClipboardFilesKind)
                Button(actions,"复制文件",()=>CopyClipboardFilesAsync(row),"copy");
            else Button(actions,"另存为",()=>Save(row),"download");
            if (row.Kind=="text") Button(actions,"复制文本",()=>Copy(row),"copy");
            if (row.Kind=="image") Button(actions,"复制图片",()=>Copy(row),"copy");
        });
    }

    private async Task RemoveReceived(BrowserIncoming row,TransferActivity.Item entry)
    {
        if (row.Workspace is not { } files || files.Relative(row.Path) is not { } relative) return;
        var selected=new WorkspaceEntry(Path.GetFileName(row.Path),relative,row.Size) { Written=row.SavedAt };
        if (!WorkspaceRemoval.Confirm(main,"移出本机工作区？",[selected])) return;
        var result=await main.RemoveWorkspaceItemsAsync(files,[selected]);
        if (result is null) { main.ToastMessage("请先完成或取消正在进行的文件操作。"); return; }
        if (result.Value.Failed!=0) { main.ToastMessage("文件已更改或正在使用，请在工作区核对。"); return; }
        entry.Update("done","已从本机工作区移除，可从「已移除文件」找回。",row.Size);
        entry.Controls(null);
    }
}
