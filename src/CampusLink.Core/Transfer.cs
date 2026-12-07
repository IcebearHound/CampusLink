using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace CampusLink.Core;

public enum Conflict { Rename, Skip, Replace }
public enum Phase { Queued, Checking, Waiting, Sending, Receiving, Verifying, Done, Canceled, Interrupted, Refused, Failed }
public sealed record Source(string Local, string Relative)
{
    public static IReadOnlyList<Source> Collect(IEnumerable<string> paths)
    {
        var items = new List<Source>();
        foreach (var path in paths)
        {
            var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (File.Exists(target))
            {
                if (!File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
                    items.Add(new(target, Path.GetFileName(target)));
            }
            else if (Directory.Exists(target) && !File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
            {
                string name = Path.GetFileName(target);
                if (name.Length == 0) throw new IOException("请选择文件夹，不要发送整个磁盘。");
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
                foreach (var file in Directory.EnumerateFiles(target, "*", options))
                {
                    items.Add(new(file, name + "/" + Path.GetRelativePath(target, file).Replace('\\', '/')));
                    if (items.Count > 10000) throw new IOException("一次最多发送 10,000 个文件。");
                }
            }
            if (items.Count > 10000) throw new IOException("一次最多发送 10,000 个文件。");
        }
        return items;
    }
}
public sealed record TransferUpdate(Guid Id, string Name, bool Sending, long Size, long Bytes, double Speed,
    Phase Phase, string? Detail = null, string? Local = null);
public sealed record ReceiveOffer(Guid Id, string Relative, long Size, bool Exists);
public sealed record CompletedFile(Guid Id, string Local, long Size);

public sealed class Transfer(Peer peer, Func<string> destination,
    Func<ReceiveOffer, CancellationToken, Task<Conflict?>> approve, Action<TransferUpdate> publish)
{
    private sealed class Outbound
    {
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource<Packet> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<Packet> Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Inbound(Packet offer, string root, string part, Conflict conflict, FileStream file) : IDisposable
    {
        public readonly Packet Offer = offer;
        public readonly string Root = root, Part = part;
        public readonly Conflict Conflict = conflict;
        public readonly FileStream File = file;
        public readonly long StartAt = file.Length;
        public readonly Stopwatch Run = Stopwatch.StartNew();
        public long LastReport = -150;
        public void Dispose() => File.Dispose();
    }

    private readonly ConcurrentDictionary<Guid, Outbound> outgoing = new();
    private readonly ConcurrentQueue<CompletedFile> completed = new();
    private readonly SemaphoreSlim sendQueue = new(1, 1);
    private readonly SemaphoreSlim incomingGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> decisions = new();
    private Inbound? incoming;

    public CompletedFile? FindReceived(Guid id) => completed.FirstOrDefault(x => x.Id == id && File.Exists(x.Local));

    public async Task<bool> SendAsync(Source source, Guid id, CancellationToken batch = default)
    {
        var task = new Outbound();
        if (!outgoing.TryAdd(id, task)) return false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(batch, task.Stop.Token, peer.Closed);
        var ct = lifetime.Token;
        long size = 0, sent = 0;
        bool entered = false, offered = false;
        void Report(Phase p, string? detail = null, double speed = 0) =>
            publish(new(id, source.Relative, true, size, sent, speed, p, detail, source.Local));
        try
        {
            Report(Phase.Queued);
            await sendQueue.WaitAsync(ct);
            entered = true;
            await using var file = new FileStream(source.Local, FileMode.Open, FileAccess.Read, FileShare.Read, Wire.Chunk,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            size = file.Length;
            Report(Phase.Checking);
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
            Report(Phase.Waiting);
            await peer.SendAsync(new("offer", id, Size: size, Path: source.Relative, Hash: hash));
            offered = true;
            var reply = await task.Answer.Task.WaitAsync(TimeSpan.FromMinutes(2), ct);
            if (reply.Type != "accept") { Report(Phase.Refused, reply.Text); return false; }
            if (reply.Offset > size) throw new IOException("对端返回无效的续传偏移。");
            sent = file.Position = reply.Offset;
            var timer = Stopwatch.StartNew();
            long last = -500;
            var buffer = new byte[Wire.Chunk];
            while (sent < size)
            {
                if (task.Receipt.Task.IsCompletedSuccessfully)
                {
                    Report(Phase.Failed, task.Receipt.Task.Result.Text ?? "对端提前结束传输。");
                    return false;
                }
                int read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - sent)), ct);
                if (read == 0) throw new IOException("源文件在传输中被修改。");
                ct.ThrowIfCancellationRequested();
                await peer.SendAsync(new("chunk", id, Offset: sent), buffer.AsMemory(0, read));
                sent += read;
                if (timer.ElapsedMilliseconds - last >= 150)
                {
                    Report(Phase.Sending, speed: (sent - reply.Offset) / Math.Max(.1, timer.Elapsed.TotalSeconds));
                    last = timer.ElapsedMilliseconds;
                }
            }
            ct.ThrowIfCancellationRequested();
            Report(Phase.Verifying);
            await peer.SendAsync(new("finish", id));
            var receipt = await task.Receipt.Task.WaitAsync(TimeSpan.FromMinutes(15), ct);
            if (receipt.Type != "done") { Report(Phase.Failed, receipt.Text); return false; }
            Report(Phase.Done);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
            bool canceled = task.Stop.IsCancellationRequested || batch.IsCancellationRequested;
            if (offered && !peer.Closed.IsCancellationRequested)
            {
                try { await peer.SendAsync(new("cancel", id)); }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
            Report(canceled ? Phase.Canceled : peer.Closed.IsCancellationRequested ? Phase.Interrupted : Phase.Failed,
                canceled ? null : peer.Closed.IsCancellationRequested ? "重连后可继续" : ex is TimeoutException ? "等待对端响应超时。" : "无法读取文件或完成传输。");
            return false;
        }
        finally
        {
            if (entered) sendQueue.Release();
            outgoing.TryRemove(id, out _);
        }
    }

    public async Task CancelAsync(Guid id)
    {
        if (outgoing.TryGetValue(id, out var job)) { job.Stop.Cancel(); return; }
        if (decisions.TryGetValue(id, out var decision)) decision.Cancel();
        await incomingGate.WaitAsync();
        try
        {
            if (incoming is { } active && active.Offer.Id == id)
            {
                EndIncoming(active, Phase.Canceled, remove: true);
                await peer.SendAsync(new("cancel", id));
            }
        }
        finally { incomingGate.Release(); }
    }

    public void CancelAll()
    {
        foreach (var id in outgoing.Keys.Concat(decisions.Keys)) _ = CancelAsync(id);
        if (incoming is { } job) _ = CancelAsync(job.Offer.Id);
    }

    public async Task<bool> HandleAsync(Packet packet, byte[] data)
    {
        var id = packet.Id;
        switch (packet.Type)
        {
            case "offer":
                if (id == Guid.Empty || !Invitation.IsPin(packet.Hash) || packet.Path is null)
                    throw new InvalidDataException("无效文件邀请。");
                if (!decisions.IsEmpty || incoming is not null)
                    await peer.SendAsync(new("refuse", id, Text: "对端正在接收其他文件。"));
                else
                    _ = ReceiveOfferAsync(packet);
                return true;
            case "accept":
            case "refuse":
                if (outgoing.TryGetValue(id, out var pending)) pending.Answer.TrySetResult(packet);
                return true;
            case "done":
            case "error":
                if (outgoing.TryGetValue(id, out var job)) job.Receipt.TrySetResult(packet);
                return true;
            case "cancel":
                if (outgoing.TryGetValue(id, out var canceled)) canceled.Stop.Cancel();
                if (decisions.TryGetValue(id, out var decision)) decision.Cancel();
                await incomingGate.WaitAsync();
                try { if (incoming is { } transfer && transfer.Offer.Id == id) EndIncoming(transfer, Phase.Canceled, remove: true); }
                finally { incomingGate.Release(); }
                return true;
            case "chunk":
            case "finish":
                await ProcessAsync(packet, data);
                return true;
            default:
                return false;
        }
    }

    public async Task DisconnectAsync()
    {
        foreach (var d in decisions.Values) d.Cancel();
        await incomingGate.WaitAsync();
        try { if (incoming is { } active) EndIncoming(active, Phase.Interrupted, "等待发送方续传"); }
        finally { incomingGate.Release(); }
    }

    private async Task ReceiveOfferAsync(Packet offer)
    {
        var id = offer.Id;
        using var ct = CancellationTokenSource.CreateLinkedTokenSource(peer.Closed);
        ct.CancelAfter(TimeSpan.FromSeconds(110));
        if (!decisions.TryAdd(id, ct)) return;
        try
        {
            string root = destination();
            string path = ReceivePaths.Resolve(root, offer.Path!);
            Conflict? decision = await approve(new(id, offer.Path!, offer.Size, Path.Exists(path)), ct.Token);
            if (decision is null or Conflict.Skip)
            {
                await peer.SendAsync(new("refuse", id, Text: "对端未接收此文件。"));
                return;
            }
            await incomingGate.WaitAsync(ct.Token);
            try
            {
                var part = ReceivePaths.Staged(root, peer.Device.Pin, id, offer.Hash!);
                var file = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, Wire.Chunk,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                try
                {
                    if (file.Length > offer.Size) file.SetLength(0);
                    if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace < offer.Size - file.Length)
                        throw new IOException("磁盘剩余空间不足。");
                    file.Position = file.Length;
                    incoming = new(offer, root, part, decision.Value, file);
                }
                catch { await file.DisposeAsync(); throw; }
                await peer.SendAsync(new("accept", id, Offset: file.Length));
                publish(new(id, offer.Path!, false, offer.Size, file.Length, 0, Phase.Receiving));
            }
            finally { incomingGate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException or ArgumentException)
        {
            if (!peer.Closed.IsCancellationRequested)
            {
                try { await peer.SendAsync(new("refuse", id, Text: ex is OperationCanceledException ? "接收请求已取消或超时。" : "接收路径不可用、文件名无效或磁盘空间不足。")); }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
        finally { decisions.TryRemove(id, out _); }
    }

    private async Task ProcessAsync(Packet p, byte[] data)
    {
        Inbound? verify = null;
        await incomingGate.WaitAsync();
        try
        {
            if (incoming is not { } active || active.Offer.Id != p.Id)
                return; // A chunk can be in flight when the receiving user cancels.
            try
            {
                if (p.Type == "finish")
                {
                    if (active.File.Position != active.Offer.Size) throw new IOException("文件不完整。");
                    verify = active;
                }
                else
                {
                    if (data.Length == 0 || p.Offset != active.File.Position || data.Length > active.Offer.Size - p.Offset)
                        throw new IOException("文件分块偏移或大小无效。");
                    await active.File.WriteAsync(data, peer.Closed);
                    if (active.Run.ElapsedMilliseconds - active.LastReport >= 150)
                    {
                        active.LastReport = active.Run.ElapsedMilliseconds;
                        publish(new(p.Id, active.Offer.Path!, false, active.Offer.Size, active.File.Position,
                            (active.File.Position - active.StartAt) / Math.Max(.1, active.Run.Elapsed.TotalSeconds), Phase.Receiving));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                EndIncoming(active, Phase.Failed, "写入失败或收到了无效的文件分块。", remove: true);
                await peer.SendAsync(new("error", p.Id, Text: "对端无法完成写入。"));
            }
        }
        finally { incomingGate.Release(); }
        // Verify outside the read loop so large files do not stall heartbeats and inbound control messages.
        if (verify is not null) _ = VerifyAsync(verify);
    }

    private async Task VerifyAsync(Inbound active)
    {
        // Verification owns the stream; cancellation/disconnection waits before changing its state.
        await incomingGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(incoming, active)) return;
            var p = active.Offer;
            publish(new(p.Id, p.Path!, false, p.Size, p.Size, 0, Phase.Verifying));
            try
            {
                await active.File.FlushAsync(peer.Closed);
                active.File.Position = 0;
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(active.File, peer.Closed));
                if (!string.Equals(hash, p.Hash, StringComparison.OrdinalIgnoreCase)) throw new IOException("SHA-256 校验失败。");
                active.Dispose();
                string target = ReceivePaths.Resolve(active.Root, p.Path!);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                target = ReceivePaths.Resolve(active.Root, p.Path!);
                if (active.Conflict == Conflict.Rename && Path.Exists(target)) target = ReceivePaths.Unique(target);
                MarkExternalFile(active.Part);
                File.Move(active.Part, target, active.Conflict == Conflict.Replace);
                incoming = null;
                completed.Enqueue(new(p.Id, target, p.Size));
                if (completed.Count > 1200) completed.TryDequeue(out _);
                publish(new(p.Id, p.Path!, false, p.Size, p.Size, 0, Phase.Done, Local: target));
                await peer.SendAsync(new("done", p.Id));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException)
            {
                if (!ReferenceEquals(incoming, active)) return;
                EndIncoming(active, peer.Closed.IsCancellationRequested ? Phase.Interrupted : Phase.Failed,
                    ex is IOException && ex.Message.StartsWith("SHA-256") ? ex.Message : "文件未能校验或保存。", remove: !peer.Closed.IsCancellationRequested);
                if (!peer.Closed.IsCancellationRequested)
                {
                    try { await peer.SendAsync(new("error", p.Id, Text: "对端未能校验或保存文件。")); }
                    catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
                }
            }
        }
        finally { incomingGate.Release(); }
    }

    private static void MarkExternalFile(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Preserve Windows' external-file warning where the destination volume supports alternate data streams.
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private void EndIncoming(Inbound active, Phase state, string? detail = null, bool remove = false)
    {
        incoming = null;
        long bytes = 0;
        if (active.File.CanRead) bytes = active.File.Length;
        active.Dispose();
        if (remove)
        {
            try { File.Delete(active.Part); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        publish(new(active.Offer.Id, active.Offer.Path!, false, active.Offer.Size, bytes, 0, state, detail));
    }
}
