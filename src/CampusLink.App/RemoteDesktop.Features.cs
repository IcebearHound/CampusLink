using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    private const int RemoteItemLimit=45;
    private const byte ClipboardFeature=1, ClipboardPauseFeature=1<<5;
    private static readonly UTF8Encoding WorkspacePathEncoding=new(false,true);
    internal sealed record RemoteFile(string Name,long? Size);
    internal sealed record RemoteListing(string Folder,RemoteFile[] Entries,bool More,string? Error);

    private void SetClipboard(Session s,bool enabled)
    {
        if (session!=s || !s.Clipboard || s.Peer.Clipboard is not { } clipboard) return;
        if (!s.PeerSupportsClipboardPause) { SetClipboardSession(s,enabled); return; }
        try { clipboard.PauseDesktopSession(s.Id,!enabled); }
        catch (IOException) { }
    }

    private bool FeatureSignal(Session s,DesktopMessage kind,ReadOnlyMemory<byte> body)
    {
        if (kind==DesktopMessage.Features)
        {
            if (s.Phase==Phase.Viewing && body.Length==1 && !s.FeaturesReceived)
            {
                s.FeaturesReceived=true;
                s.PeerReportsQueue=(body.Span[0]&DesktopLinkMonitor.QueueFeature)!=0;
                s.PeerSupportsClipboardPause=(body.Span[0]&ClipboardPauseFeature)!=0;
                s.Clipboard=(body.Span[0]&ClipboardFeature)!=0 && s.Peer.Clipboard is not null;
                s.Workspace=(body.Span[0]&2)!=0;
                if ((body.Span[0]&8)!=0)
                {
                    s.Peer.WakeOffered=(body.Span[0]&4)!=0;
                    s.Peer.WakeChanged?.Invoke(s.Peer.WakeOffered.Value);
                }
                if (!s.Clipboard) SetClipboardSession(s,false);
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
            bool listed=await Task.Run(()=>BrowseVisible(workspace,parent).Any(x=>x.Size.HasValue && x.Relative==path),s.Life.Token);
            if (listed && session==s) await offer(path);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static IReadOnlyList<WorkspaceEntry> BrowseVisible(WorkspaceFiles workspace,string folder)
    {
        if (folder.Length!=0)
        {
            var path=ReceivePaths.Resolve(workspace.Root,folder);
            for (var parent=new DirectoryInfo(path); parent is not null &&
                !string.Equals(parent.FullName,Path.TrimEndingDirectorySeparator(workspace.Root),StringComparison.OrdinalIgnoreCase); parent=parent.Parent)
                if ((parent.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint))!=0)
                    throw new IOException("目标路径不在可共享的文件夹中。");
        }
        return workspace.Browse(folder);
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
            var entries=await Task.Run(()=>BrowseVisible(workspace,folder),s.Life.Token);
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
