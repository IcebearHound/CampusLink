using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace CampusLink.Core;

internal interface IWorkspaceTransport : IDisposable
{
    CancellationToken Closed { get; }
    DesktopTransport? Desktop => null;
    void StartDesktop() { }
    Task WaitOpenAsync(CancellationToken token, TimeSpan? timeout);
    IAsyncEnumerable<(string? Text, byte[]? Data)> ReadAsync(CancellationToken token);
    void Send(string value);
    void Send(ReadOnlySpan<byte> value);
}

// The existing workspace messages, framed on the already confirmed Bluetooth TLS stream.
internal sealed class WorkspaceStreamTransport : IWorkspaceTransport
{
    private const int FrameHeaderBytes = sizeof(int);
    // Fit a full file chunk and its length prefix in one TLS plaintext record.
    internal const int FileChunk = 16 * 1024 - FrameHeaderBytes;
    private const int TextLimit = 8192;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Stream stream;
    private readonly CancellationTokenSource closed = new();
    private readonly Channel<byte[]> outbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
    { SingleReader = true, AllowSynchronousContinuations = false });
    private int disposed;

    internal WorkspaceStreamTransport(Stream stream)
    {
        this.stream = stream;
        Closed = closed.Token;
        _ = WriteAsync();
    }

    public CancellationToken Closed { get; }
    public Task WaitOpenAsync(CancellationToken token, TimeSpan? timeout) => Task.CompletedTask;

    public void Send(string value) => Enqueue(Utf8.GetBytes(value), true);
    public void Send(ReadOnlySpan<byte> value) => Enqueue(value, false);

    private void Enqueue(ReadOnlySpan<byte> payload, bool text)
    {
        if (payload.Length == 0 || payload.Length > (text ? TextLimit : BrowserClipboard.FrameSize))
            throw new IOException("蓝牙传输消息大小无效。");
        var frame = new byte[FrameHeaderBytes + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, text ? -payload.Length : payload.Length);
        payload.CopyTo(frame.AsSpan(FrameHeaderBytes));
        if (Closed.IsCancellationRequested || !outbox.Writer.TryWrite(frame))
        {
            Dispose();
            throw new IOException("蓝牙连接已断开或无法继续发送。");
        }
    }

    public async IAsyncEnumerable<(string? Text, byte[]? Data)> ReadAsync([EnumeratorCancellation] CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, Closed);
        var header = new byte[FrameHeaderBytes];
        while (!lifetime.IsCancellationRequested)
        {
            byte[] data;
            int size;
            try
            {
                await stream.ReadExactlyAsync(header, lifetime.Token).ConfigureAwait(false);
                size = BinaryPrimitives.ReadInt32BigEndian(header);
                if (size == 0 || size < -TextLimit || size > BrowserClipboard.FrameSize)
                    throw new IOException("蓝牙传输消息大小无效。");
                data = new byte[Math.Abs(size)];
                await stream.ReadExactlyAsync(data, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Closed.IsCancellationRequested) { yield break; }
            yield return size < 0 ? (Utf8.GetString(data), null) : (null, data);
        }
    }

    private async Task WriteAsync()
    {
        try
        {
            await foreach (var frame in outbox.Reader.ReadAllAsync(Closed).ConfigureAwait(false))
                await stream.WriteAsync(frame, Closed).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        { Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        outbox.Writer.TryComplete();
        closed.Cancel();
        stream.Dispose();
    }
}
