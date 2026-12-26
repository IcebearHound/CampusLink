namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private readonly TransferActivity activity=new();
    private readonly Dictionary<BrowserIncoming,TransferActivity.Item> incoming=[];
    internal TransferActivity ActivityPanel=>activity;

    private void UpdatePendingCount()
    {
        if (outgoing?.Activity is { } entry)
            entry.Update(entry.Stage,entry.Note,entry.Size,entry.Bytes,sendQueue.Count);
    }

    private void ReportSend(SendJob job,string stage,string note="",long? bytes=null)
    {
        bool progress=stage=="sending" && stage==sendStage;
        sendStage=stage;
        var entry=job.Activity??=activity.Add(job.Name,peerName,true);
        int pending=stage is "done" or "skipped" or "abandoned" ? 0 : sendQueue.Count;
        if (stage is "paused" or "interrupted") bytes??=entry.Bytes;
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
        entry.Controls((pause,cancel,retry,abandon,resume),actions=>
        {
            if (retry) Button(actions,resume ? "继续发送" : "重试发送",RunSending,resume ? "play" : "refresh")
                .SetResourceReference(FrameworkElement.StyleProperty,"Primary");
            if (pause) Button(actions,"暂停发送",()=>pausing?.Cancel(),"pause");
            if (cancel) Button(actions,"取消发送",CancelOutgoing,"close");
            if (abandon) Button(actions,"放弃此项",async ()=>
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
        bool progress=row.Status=="receiving" && entry.Stage==row.Status;
        entry.Update(row.Status,note,row.Size,row.Count);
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
            if (active && row.Status is "receiving" or "paused" or "interrupted")
                Button(actions,"取消接收",()=>Decide(row,false),"close");
            if (row.Status!="done") return;
            if (row.Kind=="file")
                Button(actions,"显示文件",()=>main.Locate(row.Path),"folder");
            if (row.Kind==BrowserTransfers.ClipboardFilesKind)
                Button(actions,"复制文件",()=>CopyClipboardFilesAsync(row),"copy");
            else Button(actions,"另存为",()=>Save(row),"download");
            if (row.Kind=="text") Button(actions,"复制文本",()=>Copy(row),"copy");
            if (row.Kind=="image") Button(actions,"复制图片",()=>Copy(row),"copy");
        });
    }
}
