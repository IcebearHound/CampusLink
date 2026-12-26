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
    // A first request is still the original UTF-8 folder. Only an upgraded host echoes
    // After ("" for the first page); subsequent requests use NUL, invalid in file names.
    internal sealed record RemoteListing(string Folder,RemoteFile[] Entries,bool More,string? Error,string? After=null);
    internal readonly record struct WorkspaceRequest(string Folder,string After="")
    {
        internal byte[] Encode() => WorkspacePathEncoding.GetBytes(After.Length==0 ? Folder : Folder+'\0'+After);

        internal static WorkspaceRequest? Decode(ReadOnlySpan<byte> data)
        {
            if (data.Length>4096) return null;
            try
            {
                var value=WorkspacePathEncoding.GetString(data);
                int split=value.IndexOf('\0');
                var folder=split<0 ? value : value[..split];
                var after=split<0 ? "" : value[(split+1)..];
                if (folder.Length!=0) ReceivePaths.Validate(folder);
                if (split>=0)
                {
                    if (after.Contains('/')) return null;
                    ReceivePaths.Validate(after);
                }
                return new(folder,after);
            }
            catch (Exception e) when (e is DecoderFallbackException or IOException) { return null; }
        }
    }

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
                    if (list is not { Folder.Length: <=850, Entries.Length: <= RemoteItemLimit } ||
                        list.After is { Length: >240 }) return true;
                    foreach (var entry in list.Entries)
                    {
                        if (entry is not { Name: not null, Size: null or >=0 } || entry.Name.Contains('/')) return true;
                        ReceivePaths.Validate(list.Folder.Length==0 ? entry.Name : list.Folder+"/"+entry.Name);
                    }
                    s.Viewer?.ReceiveWorkspace(list);
                }
                catch (Exception e) when (e is JsonException or IOException) { }
        }
        else return false;
        return true;
    }

    // Both operations share the host's 200 ms limit. Pace quick local clicks too,
    // especially when a folder arrives almost immediately over the LAN.
    private async Task SendWorkspaceRequest(Session s,DesktopMessage kind,byte[] data)
    {
        while (session==s && s.Phase==Phase.Viewing && s.Workspace && !s.Life.IsCancellationRequested)
        {
            double wait=260-Stopwatch.GetElapsedTime(s.LastWorkspaceRequest).TotalMilliseconds;
            if (s.LastWorkspaceRequest==0 || wait<=0)
            {
                s.LastWorkspaceRequest=Stopwatch.GetTimestamp();
                TrySend(s.Peer,s.Id,kind,data);
                return;
            }
            try { await Task.Delay((int)Math.Ceiling(wait),s.Life.Token); }
            catch (OperationCanceledException) { return; }
        }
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
        if (WorkspaceOwner?.SharedFiles is not { } workspace || WorkspaceRequest.Decode(request.Span) is not { } page) return;
        byte[] packet;
        try { packet=await Task.Run(()=>WorkspacePage(workspace,page),s.Life.Token); }
        catch (OperationCanceledException) { return; }
        if (session==s && s.Workspace && s.Phase==Phase.Hosting && !s.Life.IsCancellationRequested)
            TrySend(s.Peer,s.Id,DesktopMessage.WorkspaceEntries,packet);
    }

    internal static byte[] WorkspacePage(WorkspaceFiles workspace,WorkspaceRequest page)
    {
        var (folder,after)=page;
        RemoteListing list;
        try
        {
            var entries=BrowseVisible(workspace,folder);
            int start=0;
            if (after.Length!=0)
            {
                while (start<entries.Count && entries[start].Name!=after) start++;
                if (start==entries.Count) throw new IOException("目录已更改。");
                start++;
            }
            list=new(folder,entries.Skip(start).Take(RemoteItemLimit).Select(e=>new RemoteFile(e.Name,e.Size)).ToArray(),
                entries.Count-start>RemoteItemLimit,null,after);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { list=new(folder,[],false,"无法读取目标文件夹。",after); }
        var packet=JsonSerializer.SerializeToUtf8Bytes(list);
        while (packet.Length>DesktopTransport.MessageLimit-DesktopProtocol.HeaderSize && list.Entries.Length>0)
        {
            list=list with { Entries=list.Entries[..(list.Entries.Length/2)],More=true };
            packet=JsonSerializer.SerializeToUtf8Bytes(list);
        }
        return packet;
    }
}
