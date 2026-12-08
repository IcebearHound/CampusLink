using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    private const int RemoteItemLimit=45;
    private static readonly UTF8Encoding WorkspacePathEncoding=new(false,true);
    internal sealed record RemoteFile(string Name,long? Size);
    internal sealed record RemoteListing(string Folder,RemoteFile[] Entries,bool More,string? Error);

    internal BrowserClipboard? ActiveClipboard => session is { Clipboard:true, Phase:Phase.Viewing or Phase.Hosting } current
        ? current.Peer.Clipboard : null;

    private void SetClipboard(Session s,bool enabled)
    {
        if (session!=s || !s.Clipboard || s.Peer.Clipboard is not { } binding) return;
        s.ClipboardWasEnabled ??= binding.Enabled;
        try { binding.Enable(enabled); }
        catch (IOException) { notify("与目标的剪贴板连接已断开。"); }
        WorkspaceOwner?.RefreshClipboardBinding();
    }

    private void RestoreClipboard(Session s)
    {
        if (s.Peer.Clipboard is { } binding && s.ClipboardWasEnabled is { } before && before!=binding.Enabled)
            try { binding.Enable(before); } catch (IOException) { }
        WorkspaceOwner?.RefreshClipboardBinding();
    }

    private bool FeatureSignal(Session s,DesktopMessage kind,ReadOnlyMemory<byte> body)
    {
        if (kind==DesktopMessage.Features)
        {
            if (s.Phase==Phase.Viewing && body.Length==1 && s.Peer.WakeOffered is null)
            {
                s.Clipboard=(body.Span[0]&1)!=0 && s.Peer.Clipboard is not null;
                s.Workspace=(body.Span[0]&2)!=0;
                s.Peer.WakeOffered=(body.Span[0]&4)!=0;
                s.Peer.WakeChanged?.Invoke(s.Peer.WakeOffered.Value);
                if (s.Clipboard) SetClipboard(s,true);
                s.Viewer?.Features(s.Clipboard,s.Workspace);
            }
        }
        else if (kind==DesktopMessage.WorkspaceList)
        {
            if (s.Phase==Phase.Hosting && s.Workspace && body.Length<=4096 &&
                (s.LastWorkspaceRequest==0 || Stopwatch.GetElapsedTime(s.LastWorkspaceRequest).TotalMilliseconds>=200))
            {
                s.LastWorkspaceRequest=Stopwatch.GetTimestamp();
                _=ReadWorkspace(s,body);
            }
        }
        else if (kind==DesktopMessage.WorkspaceGet)
        {
            if (s.Phase==Phase.Hosting && s.Workspace && body.Length is >0 and <=4096 &&
                (s.LastWorkspaceRequest==0 || Stopwatch.GetElapsedTime(s.LastWorkspaceRequest).TotalMilliseconds>=200))
            {
                s.LastWorkspaceRequest=Stopwatch.GetTimestamp();
                _=OfferWorkspaceFile(s,body);
            }
        }
        else if (kind==DesktopMessage.WorkspaceEntries)
        {
            if (s.Phase==Phase.Viewing && s.Workspace)
                try
                {
                    var list=JsonSerializer.Deserialize<RemoteListing>(body.Span);
                    if (list is { Entries.Length: <= RemoteItemLimit } &&
                        list.Entries.All(x=> x is not null && (x.Size is null or >=0) && x.Name is { Length: >0 and <=255 } &&
                            x.Name is not ("." or "..") && !x.Name.Contains('/') && !x.Name.Contains('\\')))
                        s.Viewer?.ReceiveWorkspace(list);
                }
                catch (JsonException) { }
        }
        else return false;
        return true;
    }

    private void RequestWorkspace(Session s,string folder)
    {
        if (session==s && s.Phase==Phase.Viewing && s.Workspace && folder.Length<=1024)
            TrySend(s.Peer,s.Id,DesktopMessage.WorkspaceList,WorkspacePathEncoding.GetBytes(folder));
    }

    private void RequestFile(Session s,string path)
    {
        if (session==s && s.Phase==Phase.Viewing && s.Workspace && path.Length<=850)
            TrySend(s.Peer,s.Id,DesktopMessage.WorkspaceGet,WorkspacePathEncoding.GetBytes(path));
    }

    private async Task OfferWorkspaceFile(Session s,ReadOnlyMemory<byte> request)
    {
        if (WorkspaceOwner?.SharedFiles is not { } workspace || s.Peer.OfferFile is not { } offer) return;
        try
        {
            var path=WorkspacePathEncoding.GetString(request.Span);
            ReceivePaths.Validate(path);
            var parent=path.LastIndexOf('/') is >=0 and var cut ? path[..cut] : "";
            bool listed=await Task.Run(()=>workspace.Browse(parent).Any(x=>x.Size.HasValue && x.Relative==path),s.Life.Token);
            if (listed && session==s) await offer(path);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private async Task ReadWorkspace(Session s,ReadOnlyMemory<byte> request)
    {
        if (WorkspaceOwner?.SharedFiles is not { } workspace) return;
        string folder;
        try { folder=WorkspacePathEncoding.GetString(request.Span); }
        catch (DecoderFallbackException) { return; }
        if (folder.Length>1024) return;
        RemoteListing list;
        try
        {
            if (folder.Length!=0) ReceivePaths.Validate(folder);
            var entries=await Task.Run(()=>workspace.Browse(folder),s.Life.Token);
            list=new(folder,entries.Take(RemoteItemLimit).Select(e=>new RemoteFile(e.Name,e.Size)).ToArray(),entries.Count>RemoteItemLimit,null);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { list=new(folder,[],false,"无法读取目标文件夹。"); }
        if (session!=s || s.Life.IsCancellationRequested) return;
        var packet=JsonSerializer.SerializeToUtf8Bytes(list);
        while (packet.Length>DesktopTransport.MessageLimit-DesktopProtocol.HeaderSize && list.Entries.Length>0)
        {
            list=list with { Entries=list.Entries[..(list.Entries.Length/2)],More=true };
            packet=JsonSerializer.SerializeToUtf8Bytes(list);
        }
        TrySend(s.Peer,s.Id,DesktopMessage.WorkspaceEntries,packet);
    }
}
