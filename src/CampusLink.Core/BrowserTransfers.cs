using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CampusLink.Core;

public sealed record BrowserOutgoing(Guid Id,Guid Peer,string Kind,string Name,string Path,long Size,string Hash,string? Relative = null);
public sealed class BrowserTransferDeclined(string message) : IOException(message);
public sealed class BrowserIncoming(Guid id, Guid peer, string kind, string name, long size, string hash, string path, string? relative = null)
{
    public Guid Id { get; } = id;
    public Guid Peer { get; } = peer;
    public string Kind { get; } = kind;
    public string Name { get; } = name;
    public long Size { get; } = size;
    public string Hash { get; } = hash;
    public string Path { get; internal set; } = path;
    public string? Relative { get; } = relative;
    public long Count { get; internal set; }
    public string Status { get; internal set; } = "waiting";
    internal bool Accepted, Completed;
    internal long Checkpoint;
    internal FileStream? Stream;
}

/// <summary>Web workspace v1 protocol. One file in each direction; receiver credits bound queued bytes.</summary>
public sealed class BrowserTransfers(string directory, Func<string, string>? cachePayload = null, WorkspaceFiles? workspace = null, bool autoAccept = true, bool clipboardEnabled = true) : IDisposable
{
    public const int Chunk = 16384, WindowBytes = 16 * Chunk;
    public const long MaxFile = 1L << 30, MaxText = 1L << 20, MaxImage = 12L << 20;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Guid session = Guid.NewGuid();
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<Guid,BrowserIncoming> incoming = [];
    private Link? current;
    public Guid? Peer => current?.Peer is { } p && p != Guid.Empty ? p : null;
    public BrowserClipboard? Clipboard => current?.Clipboard;
    public object? Connection => current is { Peer: var p } link && p != Guid.Empty ? link : null;
    public CancellationToken ConnectionClosed => current?.Rtc.Closed ?? new CancellationToken(true);
    public bool SupportsPaths => current?.Paths == true;
    public event Action<BrowserIncoming>? IncomingChanged;
    public event Action<BrowserOutgoing,long>? SentProgress;
    public event Action? Disconnected;

    private sealed class Link(BrowserRtc rtc)
    {
        public BrowserRtc Rtc { get; } = rtc;
        public Guid Peer;
        public BrowserClipboard? Clipboard;
        public bool Paths;
        public readonly TaskCompletionSource<Guid> Hello = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public BrowserIncoming? Receiving;
        public Sending? Sending;
    }
    private sealed class Sending(Guid id)
    {
        public Guid Id { get; } = id;
        public volatile TaskCompletionSource<long>? Reply;
        public volatile string? Expected;
        public volatile IOException? Error;
    }

    public async Task AttachAsync(BrowserRtc rtc,CancellationToken token,TimeSpan? timeout=null)
    {
        await rtc.WaitOpenAsync(token,timeout).ConfigureAwait(false);
        var link = new Link(rtc);
        if (Interlocked.CompareExchange(ref current,link,null) is not null) throw new InvalidOperationException("已有跨平台连接。");
        _ = ReceiveAsync(link);
        try
        {
            Send(link,new {type="hello",version=1,session,clipboard=clipboardEnabled ? 1 : 0,paths=workspace is not null});
            await link.Hello.Task.WaitAsync(TimeSpan.FromSeconds(8),token).ConfigureAwait(false);
        }
        catch { rtc.Dispose(); throw; }
    }

    public static long Limit(string kind) => kind switch { "file" => MaxFile, "text" => MaxText, "image" => MaxImage, _ => 0 };
    public static string SafeName(string name)
    {
        var value = Regex.Replace(name,"[<>:\"/\\\\|?*\\p{Cc}\\p{Cf}]","_").Trim();
        if (Regex.IsMatch(value,@"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
            value = "_" + value;
        value = value[..Math.Min(value.Length,180)].TrimEnd('.',' ');
        return value.Length == 0 ? "CampusLink" : value;
    }

    public async Task<BrowserOutgoing> PrepareAsync(string path,string kind,string name,CancellationToken token,string? relative=null)
    {
        token.ThrowIfCancellationRequested();
        var peer = Peer ?? throw new IOException("请先连接对方设备。");
        if (relative is not null) ReceivePaths.Validate(relative);
        using var file = File.OpenRead(path);
        if (file.Length > Limit(kind) || kind != "file" && file.Length == 0) throw new IOException("超出单项限制：文件 1 GiB，文本 1 MiB，图片 12 MiB。");
        string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file,token).ConfigureAwait(false));
        return new(Guid.NewGuid(),peer,kind,SafeName(name),path,file.Length,hash,relative);
    }

    public async Task SendAsync(BrowserOutgoing item,bool retry,CancellationToken token)
    {
        var link = current;
        if (link is null || link.Peer != item.Peer) throw new IOException("请用原工作台重新配对，再继续传输。");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token,link.Rtc.Closed);
        var ct = cts.Token;
        var sending = new Sending(item.Id);
        if (Interlocked.CompareExchange(ref link.Sending,sending,null) is not null) throw new IOException("请等待上一项完成。");
        try
        {
            using var input = File.OpenRead(item.Path);
            if (input.Length != item.Size || Convert.ToHexStringLower(await SHA256.HashDataAsync(input,ct).ConfigureAwait(false)) != item.Hash)
                throw new IOException("源文件已改变，无法续传。请重新选择文件。");
            var offset = await Step("ready",new {type="offer",item.Id,item.Name,item.Size,item.Kind,item.Hash,retry,relative=link.Paths ? item.Relative : null}).ConfigureAwait(false);
            if (offset < 0 || offset > item.Size) throw new IOException("对方返回了无效的续传偏移。");
            SentProgress?.Invoke(item,offset);
            input.Position = offset;
            var buffer = new byte[Chunk];
            while (offset < item.Size)
            {
                long checkpoint = Math.Min(item.Size,offset+WindowBytes);
                while (offset < checkpoint)
                {
                    int count = (int)Math.Min(Chunk,checkpoint-offset);
                    await input.ReadExactlyAsync(buffer.AsMemory(0,count),ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (sending.Error is { } failure) throw failure;
                    link.Rtc.Send(buffer.AsSpan(0,count));
                    offset += count;
                }
                if (await Step("ack",new {type="checkpoint",item.Id,count=offset}).ConfigureAwait(false) != offset)
                    throw new IOException("接收进度不一致。");
                SentProgress?.Invoke(item,offset);
            }
            await Step("done",new {type="finish",item.Id}).ConfigureAwait(false);
        }
        catch
        {
            TrySend(link,new {type=token.IsCancellationRequested ? "cancel" : "interrupt",item.Id});
            throw;
        }
        finally { Interlocked.Exchange(ref link.Sending,null); }

        async Task<long> Step(string expected,object message)
        {
            ct.ThrowIfCancellationRequested();
            if (sending.Error is { } failure) throw failure;
            var reply = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            sending.Expected = expected;
            sending.Reply = reply;
            try
            {
                if (sending.Error is { } immediate) throw immediate;
                Send(link,message);
                return await reply.Task.WaitAsync(TimeSpan.FromSeconds(expected == "ack" ? 25 : 120),ct).ConfigureAwait(false);
            }
            catch (TimeoutException) { throw new IOException("等待对方响应超时。"); }
            finally { sending.Reply = null; sending.Expected = null; }
        }
    }

    public async Task DecideAsync(BrowserIncoming item,bool accept)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (current is not { } link || link.Receiving != item || item.Completed) return;
            if (!accept)
            {
                TrySend(link,new {type=item.Accepted ? "cancel" : "skip",item.Id});
                Drop(link,item,"canceled");
                return;
            }
            try { Accept(link,item); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                TrySend(link,new {type="interrupt",item.Id});
                Drop(link,item,"failed");
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task ReceiveAsync(Link link)
    {
        try
        {
            await foreach (var frame in link.Rtc.ReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (frame.Text is { } text) await ReceiveText(link,text).ConfigureAwait(false);
                    else if (frame.Data is { Length: BrowserClipboard.FrameSize } clip)
                        link.Clipboard?.Read(clip);
                    else if (link.Receiving is { Stream: { } file } row && frame.Data is { } chunk)
                    {
                        if (row.Count + chunk.Length > row.Size || row.Count + chunk.Length - row.Checkpoint > WindowBytes)
                            throw new IOException("对方发送了超出接收窗口的内容。");
                        await file.WriteAsync(chunk).ConfigureAwait(false);
                        row.Count += chunk.Length;
                    }
                }
                finally { gate.Release(); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        { link.Hello.TrySetException(new IOException("无法读取跨平台连接。",ex)); }
        finally
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (link.Receiving is { } item && !item.Completed)
                {
                    item.Stream?.Dispose();
                    item.Stream = null;
                    Change(item,"interrupted");
                }
                link.Clipboard?.Close();
                if (Interlocked.CompareExchange(ref current,null,link) == link) Disconnected?.Invoke();
            }
            finally
            {
                gate.Release();
                link.Hello.TrySetException(new IOException("跨平台连接已断开。"));
                link.Rtc.Dispose();
            }
        }
    }

    private async Task ReceiveText(Link link,string text)
    {
        using var document = JsonDocument.Parse(text);
        var obj = document.RootElement;
        if (obj.ValueKind != JsonValueKind.Object) throw new IOException("无效传输消息。");
        string? type = Value(obj,"type");
        if (link.Peer == Guid.Empty)
        {
            if (type != "hello" || Number(obj,"version") != 1 || !Guid.TryParseExact(Value(obj,"session"),"D",out var other) ||
                other == Guid.Empty || other == session) throw new IOException("对方协议不兼容。");
            link.Paths = obj.TryGetProperty("paths",out var paths) && paths.ValueKind == JsonValueKind.True;
            link.Peer = other;
            if (clipboardEnabled && Number(obj,"clipboard") == 1)
                link.Clipboard = new(session, other, message => Send(link,message), bytes => link.Rtc.Send(bytes));
            link.Hello.TrySetResult(other);
            return;
        }
        if (type?.StartsWith("clip-",StringComparison.Ordinal) == true)
        {
            link.Clipboard?.Read(type,obj);
            return;
        }
        if (!Guid.TryParseExact(Value(obj,"id"),"D",out var id) || id == Guid.Empty) return;
        if (link.Sending is { } sending && sending.Id == id)
        {
            if (type is "skip" or "cancel" or "interrupt")
            {
                var fault = type switch {
                    "skip" => new BrowserTransferDeclined("对方跳过了接收。"),
                    "cancel" => new BrowserTransferDeclined("对方取消了接收。"),
                    _ => new IOException("对方中断了接收。")
                };
                sending.Error = fault;
                sending.Reply?.TrySetException(fault);
            }
            else if (type == sending.Expected)
                sending.Reply?.TrySetResult(type == "done" ? 0 : Number(obj,"count"));
        }
        if (type == "offer")
        {
            var name = Value(obj,"name");
            var hash = Value(obj,"hash");
            var kind = Value(obj,"kind");
            var relative = workspace is not null && link.Paths && kind == "file" ? Value(obj,"relative") : null;
            if (workspace is not null && kind == "file")
            {
                try { ReceivePaths.Validate(relative ?? name ?? ""); }
                catch (IOException) { TrySend(link,new {type="skip",id}); return; }
            }
            var size = Number(obj,"size");
            bool retry = obj.TryGetProperty("retry",out var prop) && prop.ValueKind == JsonValueKind.True;
            if (link.Receiving is not null || name is null || SafeName(name) != name || hash is null ||
                !Regex.IsMatch(hash,"^[0-9a-f]{64}$") || kind is null || Limit(kind) == 0 ||
                size < 0 || size > Limit(kind) || kind != "file" && size == 0)
            { TrySend(link,new {type="skip",id}); return; }
            if (incoming.TryGetValue(id,out var old))
            {
                if (!retry || old.Peer != link.Peer || old.Name != name || old.Size != size || old.Hash != hash || old.Kind != kind || old.Relative != relative)
                { TrySend(link,new {type="skip",id}); return; }
                link.Receiving = old;
                if (old.Completed) { TrySend(link,new {type="ready",id,count=size}); return; }
                if (old.Accepted || autoAccept && workspace is not null && old.Kind == "file") AcceptAutomatically(link,old);
                else Change(old,"waiting");
                return;
            }
            if (incoming.Count >= 400)
            {
                var evict = incoming.Values.FirstOrDefault(x => x.Completed);
                if (evict is not null) incoming.Remove(evict.Id);
                else { TrySend(link,new {type="skip",id}); return; }
            }
            var item = new BrowserIncoming(id,link.Peer,kind,name,size,hash,
                cachePayload?.Invoke(kind) ?? Path.Combine(directory,id.ToString("N")+".partial"),relative);
            if (cachePayload is null && workspace is not null && kind == "file")
            {
                try { item.Path = workspace.NewPart(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { TrySend(link,new {type="interrupt",id}); Change(item,"failed"); return; }
            }
            incoming[id] = item;
            link.Receiving = item;
            if (autoAccept && workspace is not null && kind == "file") AcceptAutomatically(link,item);
            else Change(item,"waiting");
            return;
        }
        if (link.Receiving is not { } r || r.Id != id) return;
        if (type == "cancel") { if (!r.Completed) Drop(link,r,"canceled"); else link.Receiving=null; return; }
        if (type == "interrupt")
        {
            link.Receiving = null;
            if (!r.Completed) { r.Stream?.Dispose(); r.Stream=null; Change(r,"interrupted"); }
            return;
        }
        if (type == "checkpoint" && r.Stream is not null)
        {
            if (Number(obj,"count") != r.Count || r.Count <= r.Checkpoint) throw new IOException("无效接收进度。");
            r.Checkpoint = r.Count;
            Change(r,"receiving");
            TrySend(link,new {type="ack",id,count=r.Count});
        }
        if (type != "finish") return;
        if (!r.Completed && r.Stream is { } stream)
        {
            stream.Dispose();
            r.Stream = null;
            Change(r,"checking");
            using (var content=File.OpenRead(r.Path))
            {
                if (r.Size != content.Length || Convert.ToHexStringLower(await SHA256.HashDataAsync(content).ConfigureAwait(false)) != r.Hash)
                {
                    content.Dispose();
                    TrySend(link,new {type="interrupt",id});
                    Drop(link,r,"failed");
                    return;
                }
            }
            if (workspace is not null && r.Kind == "file")
            {
                try
                {
                    r.Path = workspace.PublishFromCache(r.Path, r.Relative ?? r.Name);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TrySend(link,new {type="interrupt",id});
                    Drop(link,r,"failed");
                    return;
                }
            }
            else if (cachePayload is not null)
                r.Path = TransferCache.Publish(r.Path, r.Kind == "text" ? r.Name + ".txt" : r.Name);
            r.Completed = true;
            Change(r,"done");
        }
        if (r.Completed) { link.Receiving=null; TrySend(link,new {type="done",id}); }
    }

    private void AcceptAutomatically(Link link, BrowserIncoming item)
    {
        try { Accept(link,item); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            TrySend(link,new {type="interrupt",item.Id});
            Drop(link,item,"failed");
        }
    }

    private void Accept(Link link,BrowserIncoming row)
    {
        if (row.Stream is not null) return;
        ReceivePaths.CheckChain(row.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(row.Path)!);
        var file = new FileStream(row.Path,FileMode.OpenOrCreate,FileAccess.Write,FileShare.None,65536,true);
        row.Stream = file;
        if (file.Length != row.Count) { file.SetLength(0); row.Count = 0; }
        file.Position = row.Count;
        row.Checkpoint = row.Count;
        row.Accepted = true;
        Send(link,new {type="ready",row.Id,count=row.Count});
        Change(row,"receiving");
    }

    public async Task<TransferCache.Cleanup> CleanCacheAsync(Func<string?, TransferCache.Cleanup> clean)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var result = clean(current?.Receiving?.Path);
            foreach (var item in incoming.Values.Where(x => result.Deleted.Contains(x.Path)).ToArray())
            {
                incoming.Remove(item.Id);
                Change(item, "expired");
            }
            return result;
        }
        finally { gate.Release(); }
    }

    private void Drop(Link link,BrowserIncoming row,string status)
    {
        link.Receiving = null;
        row.Stream?.Dispose();
        row.Stream = null;
        incoming.Remove(row.Id);
        try { File.Delete(row.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Change(row,status);
    }

    private void Change(BrowserIncoming item,string status) { item.Status=status; IncomingChanged?.Invoke(item); }
    private static string? Value(JsonElement o,string field) => o.TryGetProperty(field,out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static long Number(JsonElement o,string field) => o.TryGetProperty(field,out var p) && p.ValueKind == JsonValueKind.Number &&
        p.TryGetInt64(out var n) ? n : -1L;
    private static void Send(Link link,object data) => link.Rtc.Send(JsonSerializer.Serialize(data,Json));
    private static void TrySend(Link link,object data) { try { Send(link,data); } catch (Exception e) when (e is IOException or InvalidOperationException) { } }
    public void Disconnect() => current?.Rtc.Dispose();

    public void Dispose()
    {
        Disconnect();
        // The inbox owns final stream disposal; avoid blocking a native callback or the UI.
    }
}
