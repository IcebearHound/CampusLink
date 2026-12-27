using System.Security.Cryptography;
using System.Net;
using System.Threading.Channels;

namespace CampusLink.Core;

/// <summary>Optional Windows-to-Windows stream on an already authenticated WebRTC connection.</summary>
public sealed class DesktopTransport
{
    internal const string Label = "campuslink.desktop.v1";
    internal const string RecoveryLabel = Label + ".";
    public const int MessageLimit = 48 * 1024;
    internal const int FrameQueueBudget = 192 * 1024;
    private readonly Channel<byte[]> inbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(72) { SingleReader = true });
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource closed = new();
    private readonly object frameSendGate = new();
    private readonly Func<int, int> buffered;
    private readonly SendPacket send;
    private readonly Func<(IPAddress? Local,IPAddress? Remote)>? route;
    private int id = -1;

    internal delegate void SendPacket(int channel, ReadOnlySpan<byte> bytes);

    internal DesktopTransport(Func<int, int> buffered, SendPacket send, int generation=0, Guid? challenge=null,
        Func<(IPAddress? Local,IPAddress? Remote)>? route=null)
    {
        this.buffered = buffered;
        this.send = send;
        this.route=route;
        Closed = closed.Token;
        Generation=generation;
        LocalChallenge=challenge ?? Guid.NewGuid();
    }

    public CancellationToken Closed { get; }
    public bool SupportsTextInput { get; internal set; }
    public bool SupportsRemoteApp { get; internal set; }
    public bool SupportsRemoteAppWindows { get; internal set; }
    internal bool SupportsRemoteAppTaskbar { get; set; }
    internal bool SupportsRemoteAppTrust { get; set; }
    public bool SupportsRequestReceipt { get; internal set; }
    internal bool SupportsLockWait { get; set; }
    public bool SupportsLinkCheck { get; internal set; }
    internal int Generation { get; }
    internal DesktopTransport Next(int generation) => new(buffered,send,generation,LocalChallenge,route)
    {
        LocalVideo=LocalVideo,RemoteVideo=RemoteVideo,SupportsTextInput=SupportsTextInput,SupportsLockWait=SupportsLockWait,
        LocalScroll=LocalScroll,RemoteScroll=RemoteScroll,
        LocalStreaming=LocalStreaming,RemoteStreaming=RemoteStreaming,SupportsStreamingClipboard=SupportsStreamingClipboard,
        SupportsStreamPreview=SupportsStreamPreview,
        SupportsRequestReceipt=SupportsRequestReceipt,SupportsRemoteApp=SupportsRemoteApp,SupportsRemoteAppWindows=SupportsRemoteAppWindows,
        SupportsRemoteAppTaskbar=SupportsRemoteAppTaskbar,SupportsRemoteAppTrust=SupportsRemoteAppTrust,SupportsLinkCheck=SupportsLinkCheck,LocalFingerprint=LocalFingerprint,
        RemoteFingerprint=RemoteFingerprint,RemoteChallenge=RemoteChallenge
    };
    public DesktopVideoFormats LocalVideo { get; init; }
    public DesktopVideoFormats RemoteVideo { get; internal set; }
    public bool LocalScroll { get; init; }
    public bool RemoteScroll { get; internal set; }
    public bool LocalStreaming { get; init; }
    public bool RemoteStreaming { get; internal set; }
    public bool SupportsStreamingClipboard { get; internal set; }
    internal bool SupportsStreamPreview { get; set; }
    public (IPAddress? Local,IPAddress? Remote) SelectedAddresses() => Closed.IsCancellationRequested ? default : route?.Invoke() ?? default;

    internal byte[]? LocalFingerprint,RemoteFingerprint;
    internal Guid LocalChallenge { get; }
    internal Guid RemoteChallenge;
    public bool SupportsTrust => LocalFingerprint is not null && RemoteFingerprint is not null && RemoteChallenge!=Guid.Empty;

    public byte[]? CreateTrustProof(Guid request,ECDsa key,bool streaming=false) => CreateTrustProof(request,key,streaming,app:false);
    internal byte[]? CreateTrustProof(Guid request,ECDsa key,bool streaming,bool app) =>
        request!=Guid.Empty && SupportsTrust && (!app || SupportsRemoteAppTrust)
            ? DesktopTrustProof.Sign(key,RemoteChallenge,request,LocalFingerprint!,RemoteFingerprint!,streaming,app) : null;

    public string? VerifyTrustProof(Guid request,ReadOnlySpan<byte> proof,bool streaming=false) => VerifyTrustProof(request,proof,streaming,app:false);
    internal string? VerifyTrustProof(Guid request,ReadOnlySpan<byte> proof,bool streaming,bool app) =>
        request!=Guid.Empty && SupportsTrust && (!app || SupportsRemoteAppTrust)
            ? DesktopTrustProof.Verify(proof,LocalChallenge,request,RemoteFingerprint!,LocalFingerprint!,streaming,app) : null;
    public Task WaitReadyAsync(CancellationToken ct) => ready.Task.WaitAsync(TimeSpan.FromSeconds(8), ct);
    public IAsyncEnumerable<byte[]> ReadAsync(CancellationToken ct) => inbox.Reader.ReadAllAsync(ct);
    public int BufferedBytes => ready.Task.IsCompletedSuccessfully && !Closed.IsCancellationRequested &&
        buffered(Volatile.Read(ref id)) is >= 0 and var amount ? amount : int.MaxValue;

    public void Send(ReadOnlySpan<byte> packet)
    {
        if (packet.Length is 0 or > MessageLimit) throw new ArgumentOutOfRangeException(nameof(packet));
        if (!ready.Task.IsCompletedSuccessfully || Closed.IsCancellationRequested) throw new IOException("远程桌面通道未连接。");
        send(Volatile.Read(ref id), packet);
    }

    // Apply the shared queue budget per packet. Frame fragments may interleave
    // across independent session IDs, and small control messages can still pass.
    internal void SendFramePacket(DesktopMessage kind,Guid session,ReadOnlySpan<byte> body,CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            lock (frameSendGate)
            {
                int amount=BufferedBytes;
                if (amount==int.MaxValue) throw new IOException("远程桌面通道未连接。");
                if (amount<=FrameQueueBudget-DesktopProtocol.HeaderSize-body.Length)
                {
                    DesktopProtocol.Send(this,kind,session,body);
                    return;
                }
            }
            ct.WaitHandle.WaitOne(4);
        }
    }

    internal bool Bind(int channel) => Interlocked.CompareExchange(ref id, channel, -1) == -1;
    internal void Open() => ready.TrySetResult();
    internal void Stop()
    {
        if (!inbox.Writer.TryComplete()) return;
        closed.Cancel();
        ready.TrySetCanceled(Closed);
    }

    internal unsafe void Receive(IntPtr payload, int size)
    {
        if (payload == IntPtr.Zero || size is <= 0 or > MessageLimit ||
            !inbox.Writer.TryWrite(new ReadOnlySpan<byte>((void*)payload, size).ToArray())) Stop();
    }
}
