using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CampusLink.Core;

public sealed record BrowserFolder(Guid Id,long Size);
public sealed record BrowserOutgoing(Guid Id,Guid Peer,string Kind,string Name,string Path,long Size,string Hash,
    string? Relative = null,BrowserFolder? Group = null,string? Binding = null);
public sealed class BrowserTransferDeclined(string message) : IOException(message);
public sealed class BrowserTransferStopped(string status,string message) : IOException(message)
{
    public string Status { get; } = status;
}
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
    public BrowserFolder? Group { get; internal init; }
    internal WorkspaceFiles? Workspace { get; init; }
    internal string? Binding { get; init; }
    internal BrowserTransfers.FolderApproval? Approval { get; init; }
    public long Count { get; internal set; }
    public long CheckedBytes { get; internal set; }
    internal DateTime? SavedAt { get; set; }
    public string Status { get; internal set; } = "waiting";
    internal bool Accepted, Completed;
    internal long Checkpoint, AttemptBytes;
    internal FileStream? Stream;
}

/// <summary>Web workspace v1 protocol. One file in each direction; receiver credits bound queued bytes.</summary>
public sealed class BrowserTransfers(string directory, Func<string, string>? cachePayload = null, WorkspaceFiles? workspace = null, bool autoAccept = true, bool clipboardEnabled = true, bool rememberDevices = false, bool desktopClipboardOnly = false, bool clipboardFiles = false) : IDisposable
{
    public const int Chunk = 16384, WindowBytes = 16 * Chunk;
    public const long MaxFile = long.MaxValue, MaxText = 1L << 20, MaxImage = 12L << 20;
    public const long ConfirmationBytes = 100_000_000, MaxClipboard = 256L << 20;
    private readonly Dictionary<(Guid Peer, Guid Group),FolderApproval> folders = [];
    internal sealed class FolderApproval(string root,long size,WorkspaceFiles? workspace)
    {
        public readonly string Root = root;
        public readonly long Size = size;
        public readonly WorkspaceFiles? Workspace = workspace;
        public readonly Dictionary<Guid,long> Seen = [];
        public long Total;
        public bool Accepted, Declined;
    }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Guid session = Guid.NewGuid();
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<Guid,BrowserIncoming> incoming = [];
    private Link? current;
    private WorkspaceFiles? receiveWorkspace = workspace;
    internal WorkspaceFiles? ReceiveWorkspace => Volatile.Read(ref receiveWorkspace);

    // Moving a device affects new offers, not transfers already offered or resumed.
    internal void SetReceiveWorkspace(WorkspaceFiles files) => Volatile.Write(ref receiveWorkspace,files);
    public Guid? Peer => current?.Peer is { } p && p != Guid.Empty ? p : null;
    public BrowserClipboard? Clipboard => current?.Clipboard;
    public DesktopTransport? Desktop => current is { DesktopEnabled:true } link ? link.Transport.Desktop : null;
    internal bool UsesBluetooth => current?.Transport is WorkspaceStreamTransport;
    public object? Connection => current is { Peer: var p } link && p != Guid.Empty ? link : null;
    public CancellationToken ConnectionClosed => current?.Transport.Closed ?? new CancellationToken(true);
    public bool SupportsPaths => current?.Paths == true;
    public bool SupportsKnownDevices => current?.KnownDevices==true;
    public event Action<object,KnownRoutePacket>? KnownRouteReceived;
    public bool SendKnownRoute(object connection,KnownRoutePacket packet) =>
        current is { KnownBridge:true } link && ReferenceEquals(connection,link) &&
        packet.IsValid() && TrySend(link,new { type="known-route",packet });

    public async Task<KnownDevice?> ExchangeDeviceAsync(KnownDevice local,CancellationToken token)
    {
        if (current is not {KnownDevices:true} link || !local.IsValid()) return null;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,link.Transport.Closed);
        Send(link,new {type="known-device",device=local});
        return await link.Device.Task.WaitAsync(TimeSpan.FromSeconds(5),linked.Token).ConfigureAwait(false);
    }
    public bool SupportsClipboardFiles => current is { ClipboardFiles:true, Controls:true, Clipboard:not null };
    public bool SupportsControls => current?.Controls == true;
    public event Action<Guid>? ResumeRequested;
    public event Action<Guid>? OutgoingCanceled;
    public event Action<BrowserOutgoing,string>? SentStage;
    public event Action<BrowserIncoming>? IncomingChanged;
    internal event Action<TransferUsage>? UsageSettled;
    public event Action<BrowserOutgoing,long>? SentProgress;
    internal event Action<BrowserOutgoing,long>? Preparing;
    public event Action? Disconnected;
    public event Action<object,bool>? LinkEnded;
    public event Action<object,DesktopTransport>? DesktopReplaced;

    public bool RepairDesktop(DesktopTransport previous)
    {
        if (current is not { DesktopRecovery:true,Transport:BrowserRtc rtc } link || rtc.Closed.IsCancellationRequested ||
            !ReferenceEquals(rtc.Desktop,previous)) return false;
        if (rtc.IsDesktopOfferer) return rtc.RestartDesktop(previous.Generation);
        return TrySend(link,new {type="desktop-reopen",generation=previous.Generation});
    }

    public void SetReconnectPermission(object connection,bool granted)
    {
        if (current is { KnownReconnect:true } link && ReferenceEquals(connection,link))
            TrySend(link,new {type="known-permission",allowed=granted});
    }

    public bool WasClosedByChoice(object connection) => connection is Link { IntentionalClose:true };

    public async Task DisconnectByChoiceAsync()
    {
        if (current is not { } link) return;
        if (link.KnownReconnect)
        {
            link.IntentionalClose=true;
            try
            {
                Send(link,new {type="known-goodbye"});
                await link.Goodbye.Task.WaitAsync(TimeSpan.FromSeconds(1),link.Transport.Closed).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        link.Transport.Dispose();
    }

    private sealed class Link(IWorkspaceTransport transport)
    {
        public IWorkspaceTransport Transport { get; } = transport;
        public Guid Peer;
        public BrowserClipboard? Clipboard;
        public bool DesktopEnabled, DesktopRecovery;
        public bool Paths, Controls, KnownDevices, KnownReconnect, KnownBridge, ClipboardFiles;
        public volatile bool PeerAllowsReconnect, IntentionalClose;
        public readonly TaskCompletionSource Goodbye = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<KnownDevice> Device = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

    public Task AttachAsync(BrowserRtc rtc,CancellationToken token,TimeSpan? timeout=null) =>
        AttachAsync((IWorkspaceTransport)rtc,token,timeout);

    internal async Task AttachAsync(IWorkspaceTransport transport,CancellationToken token,TimeSpan? timeout=null)
    {
        await transport.WaitOpenAsync(token,timeout).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var link = new Link(transport);
        if (Interlocked.CompareExchange(ref current,link,null) is not null) throw new InvalidOperationException("已有跨平台连接。");
        if (transport is BrowserRtc rtc)
            rtc.DesktopReplaced+=wire =>
            {
                if (ReferenceEquals(current,link)) DesktopReplaced?.Invoke(link,wire);
            };
        _ = ReceiveAsync(link);
        try
        {
            bool streaming=transport.Desktop?.LocalStreaming==true;
            Send(link,new {type="hello",version=1,session,clipboard=clipboardEnabled ? 1 : 0,desktopClipboard=transport.Desktop is not null && (clipboardEnabled || desktopClipboardOnly) ? 1 : 0,paths=Volatile.Read(ref receiveWorkspace) is not null,transferControl=1,clipboardFiles=clipboardFiles ? 1 : 0,desktop=transport.Desktop is null ? 0 : 1,desktopText=transport.Desktop is not null,desktopApp=transport.Desktop is not null ? 1 : 0,desktopAppWindows=transport.Desktop is not null ? 1 : 0,desktopAppTaskbar=transport.Desktop is not null ? 1 : 0,desktopAppTrust=transport.Desktop is not null ? 1 : 0,desktopLinkCheck=transport.Desktop is not null ? 1 : 0,desktopRecovery=transport.Desktop is not null && transport is BrowserRtc {CanNegotiateDesktopRecovery:true} ? 1 : 0,desktopVideo=(byte)(transport.Desktop?.LocalVideo ?? DesktopVideoFormats.None),desktopScroll=transport.Desktop?.LocalScroll==true ? 1 : 0,desktopStreaming=streaming ? 1 : 0,desktopStreamClipboard=streaming ? 1 : 0,desktopStreamPreview=streaming ? 1 : 0,desktopLockWait=transport.Desktop is not null ? 1 : 0,desktopChallenge=transport.Desktop?.LocalChallenge,knownDevices=rememberDevices?1:0,knownReconnect=rememberDevices?1:0,knownBridge=rememberDevices?1:0});
            await link.Hello.Task.WaitAsync(TimeSpan.FromSeconds(8),token).ConfigureAwait(false);
        }
        catch { transport.Dispose(); throw; }
    }

    public static bool IsLargeClipboard(string kind) => kind is "clipboard-text" or "clipboard-image";
    internal const string ClipboardFilesKind = "clipboard-files";
    private static bool IsBoundClipboard(string kind) => IsLargeClipboard(kind) || kind == ClipboardFilesKind;
    public static long Limit(string kind) => kind switch
        { "file" or ClipboardFilesKind => MaxFile, "text" => MaxText, "image" => MaxImage, "clipboard-text" or "clipboard-image" => MaxClipboard, _ => 0 };
    public static bool NeedsConsent(long size,BrowserFolder? group = null) => size > ConfirmationBytes || group is not null;
    public string? ClipboardTransferToken(int consent) => Clipboard?.TransferToken(consent);
    public bool CanSendClipboard(string? binding) => SupportsControls && Clipboard?.AuthorizesTransfer(binding,true) == true;
    public static string SafeName(string name)
    {
        var value = Regex.Replace(name,"[<>:\"/\\\\|?*\\p{Cc}\\p{Cf}]","_").Trim();
        if (Regex.IsMatch(value,@"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
            value = "_" + value;
        value = value[..Math.Min(value.Length,180)].TrimEnd('.',' ');
        return value.Length == 0 ? "CampusLink" : value;
    }

    private static bool CanTransferClipboard(Link link,string kind,string? binding,bool outbound) =>
        link.Controls && (kind != ClipboardFilesKind || link.ClipboardFiles) &&
        link.Clipboard?.AuthorizesTransfer(binding,outbound) == true;

    public async Task<BrowserOutgoing> PrepareAsync(string path,string kind,string name,CancellationToken token,string? relative=null,
        BrowserFolder? group=null,string? binding=null)
    {
        token.ThrowIfCancellationRequested();
        using var file = File.OpenRead(path);
        var item = Describe(path,kind,name,token,relative,group,binding);
        string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file,token).ConfigureAwait(false));
        return item with {Hash=hash};
    }

    // For an immediate send, hash once on the same open stream used for transmission.
    // The first "offered" event supplies the sealed offer to retain for retries.
    internal BrowserOutgoing Describe(string path,string kind,string name,CancellationToken token,string? relative=null,
        BrowserFolder? group=null,string? binding=null)
    {
        token.ThrowIfCancellationRequested();
        var peer = Peer ?? throw new IOException("请先连接对方设备。");
        if (relative is not null) ReceivePaths.Validate(relative);
        var file = new FileInfo(path);
        if (Limit(kind) == 0 || file.Length > Limit(kind) || kind != "file" && file.Length == 0 ||
            kind=="clipboard-text" && file.Length <= ConfirmationBytes) throw new IOException("超出传输大小限制。");
        if (NeedsConsent(file.Length,group) && (!SupportsControls || group is not null && !SupportsPaths))
            throw new IOException("对方版本不支持大内容接收确认，请先更新。");
        if (IsBoundClipboard(kind) && (current is not { } link || !CanTransferClipboard(link,kind,binding,true)))
            throw new IOException("剪贴板绑定已解除或对方不支持此格式。");
        return new(Guid.NewGuid(),peer,kind,SafeName(name),path,file.Length,"",relative,group,binding);
    }

    private static async Task<string> Checksum(FileStream file,Action<long> progress,CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1024*1024);
        try
        {
            long last=Environment.TickCount64;
            int n;
            while ((n=await file.ReadAsync(buffer,token).ConfigureAwait(false))>0)
            {
                hash.AppendData(buffer,0,n);
                if (Environment.TickCount64-last<100) continue;
                progress(file.Position);
                last=Environment.TickCount64;
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    public async Task SendAsync(BrowserOutgoing item,bool retry,CancellationToken token,CancellationToken pause = default)
    {
        var link = current;
        if (link is null || link.Peer != item.Peer) throw new IOException("请用原工作台重新配对，再继续传输。");
        if (NeedsConsent(item.Size,item.Group) && (!link.Controls || item.Group is not null && !link.Paths))
            throw new IOException("对方版本不支持大内容接收确认，请先更新。");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token,pause,link.Transport.Closed);
        var ct = cts.Token;
        var sending = new Sending(item.Id);
        if (Interlocked.CompareExchange(ref link.Sending,sending,null) is not null) throw new IOException("请等待上一项完成。");
        bool offered = false, completed = false;
        long attemptBytes = 0;
        try
        {
            using var input = new FileStream(item.Path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
            if (input.Length != item.Size) throw new IOException("源文件大小已改变，请重新选择文件。");
            var hash = await Checksum(input,n=>Preparing?.Invoke(item,n),ct).ConfigureAwait(false);
            if (item.Hash.Length==0) item=item with { Hash=hash };
            else if (hash != item.Hash)
                throw new IOException("源文件已改变，无法续传。请重新选择文件。");
            Check();
            SentStage?.Invoke(item,"offered");
            offered = true;
            var offset = await Step("ready",new {type="offer",item.Id,item.Name,item.Size,item.Kind,item.Hash,retry,
                relative=link.Paths ? item.Relative : null,group=item.Group,binding=item.Binding}).ConfigureAwait(false);
            if (offset < 0 || offset > item.Size) throw new IOException("对方返回了无效的续传偏移。");
            SentProgress?.Invoke(item,offset);
            input.Position = offset;
            int chunkSize = link.Transport is WorkspaceStreamTransport ? WorkspaceStreamTransport.FileChunk : Chunk;
            int windowSize = WindowBytes / Chunk * chunkSize;
            var buffer = new byte[chunkSize];
            while (offset < item.Size)
            {
                long checkpoint = offset + Math.Min(item.Size-offset,windowSize);
                while (offset < checkpoint)
                {
                    int count = (int)Math.Min(chunkSize,checkpoint-offset);
                    await input.ReadExactlyAsync(buffer.AsMemory(0,count),ct).ConfigureAwait(false);
                    Check();
                    link.Transport.Send(buffer.AsSpan(0,count));
                    attemptBytes += count;
                    offset += count;
                }
                if (await Step("ack",new {type="checkpoint",item.Id,count=offset}).ConfigureAwait(false) != offset)
                    throw new IOException("接收进度不一致。");
                SentProgress?.Invoke(item,offset);
            }
            SentStage?.Invoke(item,"checking");
            await Step("done",new {type="finish",item.Id}).ConfigureAwait(false);
            completed = true;
        }
        catch (Exception) when (token.IsCancellationRequested && !link.Transport.Closed.IsCancellationRequested)
        {
            if (offered || retry) TrySend(link,new {type="cancel",item.Id});
            throw new BrowserTransferStopped("canceled","已取消发送。");
        }
        catch (Exception) when (pause.IsCancellationRequested && !link.Transport.Closed.IsCancellationRequested)
        {
            if (offered || retry) TrySend(link,new {type=link.Controls ? "pause" : "interrupt",item.Id});
            throw new BrowserTransferStopped("paused","已暂停发送。");
        }
        catch (Exception ex)
        {
            if (offered && ex is not (BrowserTransferStopped or BrowserTransferDeclined))
                TrySend(link,new {type="interrupt",item.Id});
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref link.Sending,null);
            if (attemptBytes != 0 || completed)
                UsageSettled?.Invoke(new(true,item.Kind,attemptBytes,completed ? item.Size : null));
        }

        void Check()
        {
            ct.ThrowIfCancellationRequested();
            if (sending.Error is { } failure) throw failure;
            if (IsBoundClipboard(item.Kind) && !CanTransferClipboard(link,item.Kind,item.Binding,true))
                throw new IOException("剪贴板绑定已解除。");
        }

        async Task<long> Step(string expected,object message)
        {
            Check();
            var reply = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            sending.Expected = expected;
            sending.Reply = reply;
            try
            {
                if (sending.Error is { } immediate) throw immediate;
                Send(link,message);
                var wait = expected == "ready" && link.Controls ? Timeout.InfiniteTimeSpan :
                    expected == "done" ? TimeSpan.FromMilliseconds(Math.Min(int.MaxValue,120000L + item.Size/1024)) :
                    TimeSpan.FromSeconds(expected == "ack" ? 25 : 120);
                return await reply.Task.WaitAsync(wait,ct).ConfigureAwait(false);
            }
            catch (TimeoutException) { throw new IOException("等待对方响应超时。"); }
            finally { sending.Reply = null; sending.Expected = null; }
        }
    }

    public Task DecideAsync(BrowserIncoming item,bool accept) => DecideAsync(item,accept,onlyWaiting:false);

    public async Task DecideAsync(BrowserIncoming item,bool accept,bool onlyWaiting)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (item.Completed) return;
            if (current is not { } link || link.Peer != item.Peer)
            {
                if (!accept && !onlyWaiting && item.Status is "paused" or "interrupted") Drop(null,item,"canceled");
                return;
            }
            if (onlyWaiting && (link.Receiving != item || item.Status != "waiting")) return;
            if (!accept)
            {
                if (item.Status is not ("waiting" or "receiving" or "paused" or "interrupted")) return;
                bool refuse = item.Status == "waiting";
                if (refuse && item.Approval is { } approval) approval.Declined = true;
                TrySend(link,new {type=refuse ? "skip" : "cancel",item.Id});
                Drop(link,item,refuse ? "skipped" : "canceled");
                return;
            }
            if (link.Receiving != item || item.Status != "waiting") return;
            if (IsBoundClipboard(item.Kind) && !CanTransferClipboard(link,item.Kind,item.Binding,false)) return;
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

    public async Task PauseAsync(BrowserIncoming item)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (current is not { } link || link.Receiving != item || item.Status != "receiving") return;
            TrySend(link,new {type=link.Controls ? "pause" : "interrupt",item.Id});
            Hold(link,item,"paused");
        }
        finally { gate.Release(); }
    }

    public bool CanRetry(BrowserIncoming item) => current is { Controls:true } link && link.Peer == item.Peer &&
        item.Status is "paused" or "interrupted" or "canceled" or "failed" &&
        (!IsBoundClipboard(item.Kind) || CanTransferClipboard(link,item.Kind,item.Binding,false));

    public void RequestRetry(BrowserIncoming item)
    {
        if (CanRetry(item) && current is { } link) TrySend(link,new {type="resume",item.Id});
    }

    public void CancelOutgoing(BrowserOutgoing item)
    {
        if (current is { } link && link.Peer == item.Peer) TrySend(link,new {type="cancel",item.Id});
    }

    private async Task ReceiveAsync(Link link)
    {
        try
        {
            await foreach (var frame in link.Transport.ReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (frame.Text is { } text) await ReceiveText(link,text).ConfigureAwait(false);
                    else if (frame.Data is { Length: BrowserClipboard.FrameSize } clip)
                        link.Clipboard?.Read(clip);
                    else if (link.Receiving is { Stream: { } file } row && frame.Data is { } chunk)
                    {
                        if (chunk.Length > row.Size-row.Count || row.Count-row.Checkpoint + chunk.Length > WindowBytes)
                            throw new IOException("对方发送了超出接收窗口的内容。");
                        try { await file.WriteAsync(chunk).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            TrySend(link,new {type="interrupt",row.Id});
                            Drop(link,row,"failed");
                            continue;
                        }
                        row.Count += chunk.Length;
                        row.AttemptBytes += chunk.Length;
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
                    Hold(link,item,"interrupted");
                }
                link.Clipboard?.Close();
                if (Interlocked.CompareExchange(ref current,null,link) == link)
                {
                    Disconnected?.Invoke();
                    LinkEnded?.Invoke(link,link.KnownReconnect && link.PeerAllowsReconnect && !link.IntentionalClose);
                }
            }
            finally
            {
                gate.Release();
                link.Hello.TrySetException(new IOException("跨平台连接已断开。"));
                link.Transport.Dispose();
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
            if (Number(obj,"desktop") == 1 && link.Transport.Desktop is { } desktop)
            {
                desktop.RemoteVideo=(DesktopVideoFormats)(Number(obj,"desktopVideo")&(int)DesktopVideoFormats.All);
                desktop.RemoteScroll=Number(obj,"desktopScroll")==1;
                desktop.RemoteStreaming=Number(obj,"desktopStreaming")==1;
                desktop.SupportsStreamingClipboard=desktop.LocalStreaming && desktop.RemoteStreaming && Number(obj,"desktopStreamClipboard")==1;
                desktop.SupportsStreamPreview=desktop.LocalStreaming && desktop.RemoteStreaming && Number(obj,"desktopStreamPreview")==1;
                desktop.SupportsRemoteApp=Number(obj,"desktopApp")==1;
                desktop.SupportsRemoteAppWindows=desktop.SupportsRemoteApp && Number(obj,"desktopAppWindows")==1;
                desktop.SupportsRemoteAppTaskbar=desktop.SupportsRemoteAppWindows && Number(obj,"desktopAppTaskbar")==1;
                desktop.SupportsRemoteAppTrust=desktop.SupportsRemoteAppWindows && Number(obj,"desktopAppTrust")==1;
                desktop.SupportsLinkCheck=Number(obj,"desktopLinkCheck")==1;
                desktop.SupportsLockWait=Number(obj,"desktopLockWait")==1;
                desktop.SupportsTextInput = obj.TryGetProperty("desktopText",out var textInput) && textInput.ValueKind==JsonValueKind.True;
                if (Guid.TryParseExact(Value(obj,"desktopChallenge"),"D",out var challenge)) desktop.RemoteChallenge=challenge;
                link.DesktopEnabled=true;
                if (link.Transport is BrowserRtc rtc && rtc.CanNegotiateDesktopRecovery && Number(obj,"desktopRecovery")==1)
                {
                    link.DesktopRecovery=desktop.SupportsRequestReceipt=true;
                    rtc.StartDesktop(recovery:true);
                }
                else link.Transport.StartDesktop();
            }
            link.KnownDevices=rememberDevices && Number(obj,"knownDevices")==1;
            link.KnownReconnect=link.KnownDevices && Number(obj,"knownReconnect")==1;
            link.KnownBridge=link.KnownDevices && Number(obj,"knownBridge")==1;
            link.Peer = other;
            link.Controls = Number(obj,"transferControl") == 1;
            link.ClipboardFiles = clipboardFiles && Number(obj,"clipboardFiles") == 1;
            bool manualClipboard = clipboardEnabled && Number(obj,"clipboard") == 1;
            bool desktopClipboard = (clipboardEnabled || desktopClipboardOnly) && link.DesktopEnabled &&
                Number(obj,"desktopClipboard") == 1;
            if (manualClipboard || desktopClipboard)
            {
                link.Clipboard = new(session, other, message => Send(link,message), bytes => link.Transport.Send(bytes),
                    manualClipboard, desktopClipboard, link.ClipboardFiles && link.Controls);
                link.Clipboard.Changed += () => _ = InvalidateClipboardAsync(link);
            }
            link.Hello.TrySetResult(other);
            return;
        }
        if (type=="desktop-reopen")
        {
            if (link.DesktopRecovery && link.Transport is BrowserRtc rtc &&
                obj.TryGetProperty("generation",out var value) && value.ValueKind==JsonValueKind.Number &&
                value.TryGetInt32(out int generation) && generation>=0)
                rtc.RestartDesktop(generation);
            return;
        }
        if (type=="known-route")
        {
            if (link.KnownBridge && obj.TryGetProperty("packet",out var value))
            {
                try
                {
                    if (value.Deserialize<KnownRoutePacket>(Json) is { } packet && packet.IsValid())
                        KnownRouteReceived?.Invoke(link,packet);
                }
                catch (JsonException) { /* Optional bridge traffic must not interrupt the file connection. */ }
            }
            return;
        }
        if (type=="known-device")
        {
            if (link.KnownDevices && !link.Device.Task.IsCompleted && obj.TryGetProperty("device",out var metadata))
            {
                try
                {
                    if (metadata.Deserialize<KnownDevice>(Json) is { } device && device.IsValid()) link.Device.TrySetResult(device);
                }
                catch (JsonException) { /* Optional metadata must not interrupt the established file connection. */ }
            }
            return;
        }
        if (type is "known-permission" or "known-goodbye" or "known-goodbye-ack")
        {
            if (!link.KnownReconnect) return;
            if (type=="known-permission" && obj.TryGetProperty("allowed",out var allowed))
                link.PeerAllowsReconnect=allowed.ValueKind==JsonValueKind.True;
            else if (type=="known-goodbye")
            {
                link.IntentionalClose=true;
                Send(link,new {type="known-goodbye-ack"});
            }
            else if (type=="known-goodbye-ack") link.Goodbye.TrySetResult();
            return;
        }
        if (type?.StartsWith("clip-",StringComparison.Ordinal) == true)
        {
            link.Clipboard?.Read(type,obj);
            return;
        }
        if (!Guid.TryParseExact(Value(obj,"id"),"D",out var id) || id == Guid.Empty) return;
        if (type == "resume" && link.Controls)
        {
            ResumeRequested?.Invoke(id);
            return;
        }
        if (link.Sending is { } sending && sending.Id == id)
        {
            if (type is "skip" or "cancel" or "interrupt" or "pause")
            {
                IOException fault = type switch {
                    "skip" => new BrowserTransferDeclined("对方拒绝了接收。"),
                    "cancel" => new BrowserTransferStopped("canceled","对方取消了接收。"),
                    "pause" => new BrowserTransferStopped("paused","对方暂停了接收。"),
                    _ => new BrowserTransferStopped("interrupted","对方中断了接收。")
                };
                sending.Error = fault;
                sending.Reply?.TrySetException(fault);
            }
            else if (type == sending.Expected)
                sending.Reply?.TrySetResult(type == "done" ? 0 : Number(obj,"count"));
        }
        if (type == "offer")
        {
            var destination = Volatile.Read(ref receiveWorkspace);
            var name = Value(obj,"name");
            var hash = Value(obj,"hash");
            var kind = Value(obj,"kind");
            var relative = destination is not null && link.Paths && kind == "file" ? Value(obj,"relative") : null;
            if (destination is not null && kind == "file")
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
            string? binding = IsBoundClipboard(kind) ? Value(obj,"binding") : null;
            if ((kind=="clipboard-text" && size <= ConfirmationBytes) ||
                (IsBoundClipboard(kind) && !CanTransferClipboard(link,kind,binding,false)))
            { TrySend(link,new {type="skip",id}); return; }
            incoming.TryGetValue(id,out var old);
            BrowserFolder? group = null;
            FolderApproval? approval = null;
            if (obj.TryGetProperty("group",out var g) && g.ValueKind != JsonValueKind.Null)
            {
                if (g.ValueKind != JsonValueKind.Object || relative is null || relative.IndexOf('/') is not (>0) ||
                    !Guid.TryParseExact(Value(g,"id"),"D",out var groupId) || groupId == Guid.Empty)
                { TrySend(link,new {type="skip",id}); return; }
                long total = Number(g,"size");
                if (total <= ConfirmationBytes || total < size)
                { TrySend(link,new {type="skip",id}); return; }
                group = new(groupId,total);
                var key = (link.Peer,groupId);
                string root = relative.Split('/')[0];
                if (!folders.TryGetValue(key,out approval))
                {
                    if (folders.Count >= 400) { TrySend(link,new {type="skip",id}); return; }
                    folders.Add(key,approval = new(root,total,destination));
                }
                if (approval.Declined || approval.Root != root || approval.Size != total ||
                    (approval.Seen.TryGetValue(id,out var known) ? old is null || known != size :
                        approval.Seen.Count >= 5000 || size > total - approval.Total))
                { TrySend(link,new {type="skip",id}); return; }
                if (approval.Seen.TryAdd(id,size)) approval.Total += size;
            }
            if (old is not null)
            {
                if (!retry || old.Peer != link.Peer || old.Name != name || old.Size != size || old.Hash != hash || old.Kind != kind ||
                    old.Relative != relative || old.Group != group || old.Binding != binding || old.Status == "skipped")
                { TrySend(link,new {type="skip",id}); return; }
                link.Receiving = old;
                if (old.Completed) { TrySend(link,new {type="ready",id,count=size}); return; }
                if (old.Accepted || approval?.Accepted == true || !NeedsConsent(size,group) && autoAccept && destination is not null && old.Kind == "file") AcceptAutomatically(link,old);
                else Change(old,"waiting");
                return;
            }
            if (incoming.Count >= 400)
            {
                var evict = incoming.Values.FirstOrDefault(x => x.Completed || x.Status is "canceled" or "skipped" or "failed");
                if (evict is not null) incoming.Remove(evict.Id);
                else { TrySend(link,new {type="skip",id}); return; }
            }
            var item = new BrowserIncoming(id,link.Peer,kind,name,size,hash,
                cachePayload?.Invoke(kind) ?? Path.Combine(directory,id.ToString("N")+".partial"),relative)
                { Group=group, Approval=approval, Binding=binding, Workspace=approval?.Workspace ?? destination };
            if (cachePayload is null && item.Workspace is { } files && kind == "file")
            {
                try { item.Path = files.NewPart(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { TrySend(link,new {type="interrupt",id}); Change(item,"failed"); return; }
            }
            incoming[id] = item;
            link.Receiving = item;
            if (approval?.Accepted == true || !NeedsConsent(size,group) && autoAccept && destination is not null && kind == "file") AcceptAutomatically(link,item);
            else Change(item,"waiting");
            return;
        }
        if (type == "cancel")
        {
            if (link.Sending?.Id != id) OutgoingCanceled?.Invoke(id);
            if (incoming.TryGetValue(id,out var canceled) && canceled.Peer == link.Peer && !canceled.Completed &&
                canceled.Status is not ("skipped" or "canceled")) Drop(link,canceled,"canceled");
            return;
        }
        if (link.Receiving is not { } r || r.Id != id) return;
        if (type is "interrupt" or "pause")
        {
            if (!r.Completed) Hold(link,r,type == "pause" ? "paused" : "interrupted");
            else link.Receiving = null;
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
            r.CheckedBytes=0;
            Change(r,"checking");
            using (var content=new FileStream(r.Path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true))
            {
                if (r.Size != content.Length || await Checksum(content,n=>
                    { r.CheckedBytes=n; IncomingChanged?.Invoke(r); },CancellationToken.None).ConfigureAwait(false) != r.Hash)
                {
                    content.Dispose();
                    TrySend(link,new {type="interrupt",id});
                    Drop(link,r,"failed");
                    return;
                }
            }
            if (IsBoundClipboard(r.Kind) && !CanTransferClipboard(link,r.Kind,r.Binding,false))
            {
                TrySend(link,new {type="cancel",id});
                Drop(link,r,"canceled");
                return;
            }
            if (r.Workspace is { } files && r.Kind == "file")
            {
                try
                {
                    r.Path = files.PublishFromCache(r.Path, r.Relative ?? r.Name);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TrySend(link,new {type="interrupt",id});
                    Drop(link,r,"failed");
                    return;
                }
                try { r.SavedAt=File.GetLastWriteTimeUtc(r.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            else if (cachePayload is not null)
            {
                try { r.Path = TransferCache.Publish(r.Path, r.Kind == "text" ? r.Name + ".txt" : r.Name); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TrySend(link,new {type="interrupt",id});
                    Drop(link,r,"failed");
                    return;
                }
            }
            r.Completed = true;
            SettleIncoming(r,completed:true);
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
        Send(link,new {type="ready",row.Id,count=row.Count});
        row.Accepted = true;
        if (row.Approval is { } approval) approval.Accepted = true;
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

    private async Task InvalidateClipboardAsync(Link link)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var row in incoming.Values)
            {
                if (row.Peer != link.Peer || row.Status is not ("waiting" or "receiving" or "paused" or "interrupted" or "failed") ||
                    !IsBoundClipboard(row.Kind) || CanTransferClipboard(link,row.Kind,row.Binding,false)) continue;
                TrySend(link,new {type="cancel",row.Id});
                Drop(link,row,"canceled");
            }
        }
        finally { gate.Release(); }
    }

    private void Hold(Link link,BrowserIncoming row,string status)
    {
        link.Receiving = null;
        try { row.Stream?.Dispose(); }
        catch (IOException) { Drop(link,row,"failed"); return; }
        row.Stream = null;
        SettleIncoming(row,completed:false);
        Change(row,status);
    }

    private void Drop(Link? link,BrowserIncoming row,string status)
    {
        if (link?.Receiving == row) link.Receiving = null;
        try { row.Stream?.Dispose(); } catch (IOException) { }
        row.Stream = null;
        SettleIncoming(row,completed:false);
        row.Count = 0;
        row.Accepted = false;
        try { File.Delete(row.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Change(row,status);
    }

    private void SettleIncoming(BrowserIncoming row,bool completed)
    {
        long bytes = row.AttemptBytes;
        row.AttemptBytes = 0;
        if (bytes != 0 || completed)
            UsageSettled?.Invoke(new(false,row.Kind,bytes,completed ? row.Size : null));
    }

    private void Change(BrowserIncoming item,string status) { item.Status=status; IncomingChanged?.Invoke(item); }
    private static string? Value(JsonElement o,string field) => o.TryGetProperty(field,out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static long Number(JsonElement o,string field) => o.TryGetProperty(field,out var p) && p.ValueKind == JsonValueKind.Number &&
        p.TryGetInt64(out var n) ? n : -1L;
    private static void Send(Link link,object data) => link.Transport.Send(JsonSerializer.Serialize(data,Json));
    private static bool TrySend(Link link,object data)
    {
        try { Send(link,data); return true; }
        catch (Exception e) when (e is IOException or InvalidOperationException) { return false; }
    }
    public void Disconnect() => current?.Transport.Dispose();

    public void Dispose()
    {
        Disconnect();
        // The inbox owns final stream disposal; avoid blocking a native callback or the UI.
    }
}
