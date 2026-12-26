using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]

namespace CampusLink.Core;

/// <summary>Native WebRTC data channel using the pinned libdatachannel C ABI.</summary>
public sealed partial class BrowserRtc : IWorkspaceTransport
{
    private const string Label = "campuslink.v1";
    private const int TextLimit = 8192;
    private readonly int connection;
    private readonly Channel<(string? Text, byte[]? Data)> inbox = Channel.CreateBounded<(string?, byte[]?)>(
        new BoundedChannelOptions(128) { SingleReader = true });
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource firstCandidate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Native.Candidate candidate;
    private readonly CancellationTokenSource closed = new();
    private readonly Native.State state, gathering, dataChannel;
    private readonly Native.Signal opened, ended;
    private readonly Native.Error error;
    private readonly Native.Message message;
    private readonly object sync = new();
    private readonly List<int> channels = [];
    private int data = -1, disposed;
    public CancellationToken Closed { get; }

    public BrowserRtc(bool host, bool useStun = true, bool desktopEnabled = false, DesktopVideoFormats desktopVideo = DesktopVideoFormats.None,
        bool desktopScroll = false,bool desktopStreaming = false)
    {
        offerer=host;
        if (desktopEnabled) desktopTransport=new(Native.rtcGetBufferedAmount,SendDesktop,route:SelectedAddresses)
            {LocalVideo=desktopVideo,LocalScroll=desktopScroll,LocalStreaming=desktopStreaming};
        Closed=closed.Token;
        state=(_,value,_) => { if(value is 3 or 4 or 5) SignalClose(); };
        gathering=(_,value,_) => { if(value==2) { gathered.TrySetResult(); firstCandidate.TrySetResult(); } };
        candidate=(_,_,_,_) => firstCandidate.TrySetResult();
        dataChannel=(_,id,_) => Attach(id);
        opened=(_,_) => ready.TrySetResult();
        ended=(_,_) => SignalClose();
        error=(_,_,_) => SignalClose();
        message=Receive;
        var server=useStun ? Marshal.StringToCoTaskMemUTF8("stun:stun.l.google.com:19302") : IntPtr.Zero;
        var servers=useStun ? Marshal.AllocHGlobal(IntPtr.Size) : IntPtr.Zero;
        try
        {
            if(useStun) Marshal.WriteIntPtr(servers,server);
            var config=new Native.Configuration { IceServers=servers,IceServerCount=useStun ? 1 : 0,DisableAutoNegotiation=1,MaxMessageSize=65536 };
            connection=Required(Native.rtcCreatePeerConnection(ref config));
        }
        finally { Marshal.FreeHGlobal(servers); Marshal.FreeCoTaskMem(server); }
        try
        {
            Required(Native.rtcSetGatheringStateChangeCallback(connection,gathering));
            Required(Native.rtcSetStateChangeCallback(connection,state));
            Required(Native.rtcSetDataChannelCallback(connection,dataChannel));
            if(host) Attach(Required(Native.rtcCreateDataChannel(connection,Label)));
        }
        catch { Dispose(); throw; }
    }

    private void Attach(int id,bool local=false)
    {
        lock(sync)
        {
            if(disposed!=0) return;
            channels.Add(id);
            var label=new byte[64];
            if (Native.rtcGetDataChannelLabel(id,label,label.Length)<0) { SignalClose(); return; }
            var name=Read(label);
            if (Desktop is { } desktop && AttachDesktop(id,name,desktop,local)) return;
            if(data>=0 || name!=Label)
            { SignalClose(); return; }
            data=id;
            if(Native.rtcSetMessageCallback(id,message)<0 || Native.rtcSetClosedCallback(id,ended)<0 ||
                Native.rtcSetErrorCallback(id,error)<0 || Native.rtcSetOpenCallback(id,opened)<0)
            { SignalClose(); return; }
            if(Native.rtcIsOpen(id)) ready.TrySetResult();
        }
    }

    private unsafe void Receive(int id, IntPtr payload, int size, IntPtr _)
    {
        if (payload==IntPtr.Zero || Volatile.Read(ref disposed)!=0) return;
        if(size<0)
        {
            byte* p=(byte*)payload;
            int len=0;
            while(len<=TextLimit && p[len]!=0) len++;
            if(len>TextLimit || !inbox.Writer.TryWrite((Encoding.UTF8.GetString(new ReadOnlySpan<byte>(p,len)),null))) SignalClose();
        }
        else if(size is 0 or > BrowserClipboard.FrameSize ||
            !inbox.Writer.TryWrite((null,new ReadOnlySpan<byte>((void*)payload,size).ToArray()))) SignalClose();
    }

    public Task<string> LocalDescriptionAsync(bool offer,CancellationToken token) =>
        LocalDescriptionAsync(offer,token,early:false);

    // Only saved peers that negotiate a second, authenticated candidate batch may
    // start with interface addresses. One-shot invitations still need the full SDP.
    internal async Task<string> LocalDescriptionAsync(bool offer,CancellationToken token,bool early)
    {
        token.ThrowIfCancellationRequested();
        if (early) Required(Native.rtcSetLocalCandidateCallback(connection,candidate));
        Required(Native.rtcSetLocalDescription(connection,offer ? "offer" : "answer"));
        try { await (early ? firstCandidate : gathered).Task.WaitAsync(TimeSpan.FromSeconds(5),token).ConfigureAwait(false); }
        catch(TimeoutException) { /* An interface candidate may already have been gathered. */ }
        token.ThrowIfCancellationRequested();
        var sdp=ReadLocalDescription();
        if (Desktop is { } desktop) desktop.LocalFingerprint=DesktopTrustProof.Fingerprint(sdp);
        return sdp;
    }

    private string ReadLocalDescription()
    {
        var buffer=new byte[12001];
        if(Native.rtcGetLocalDescription(connection,buffer,buffer.Length)<0) throw new IOException("无法读取 WebRTC 邀请。");
        var sdp=Read(buffer);
        if(!WebInvitationLink.IsDataDescription(sdp) || !sdp.Contains("a=candidate:",StringComparison.Ordinal))
            throw new IOException("未找到可用的 WebRTC 网络地址。请检查网络后再试。");
        return sdp;
    }

    internal async Task<string[]> AdditionalCandidatesAsync(string initial,CancellationToken token)
    {
        try { await gathered.Task.WaitAsync(TimeSpan.FromSeconds(5),token).ConfigureAwait(false); }
        catch (TimeoutException) { }
        // A winning link cancels signaling but keeps the RTC. A losing one may already be disposed.
        lock (sync)
        {
            token.ThrowIfCancellationRequested();
            if (disposed!=0 || ready.Task.IsCompleted || Closed.IsCancellationRequested) return [];
            return Candidates(ReadLocalDescription()).Except(Candidates(initial),StringComparer.Ordinal).Take(32).ToArray();
        }
        static IEnumerable<string> Candidates(string sdp) => sdp.Split('\n',StringSplitOptions.TrimEntries)
            .Where(line=>line.StartsWith("a=candidate:",StringComparison.Ordinal)).Select(line=>line[2..]);
    }

    internal void AddRemoteCandidates(string[] candidates)
    {
        // There is only one data m-line. Never replace the negotiated SDP or its trust fingerprint.
        lock (sync)
        {
            if (disposed!=0 || ready.Task.IsCompleted || Closed.IsCancellationRequested) return;
            foreach (var line in candidates)
                Native.rtcAddRemoteCandidate(connection,line,IntPtr.Zero);
        }
    }

    public void RemoteDescription(string sdp,bool offer)
    {
        if(!WebInvitationLink.IsDataDescription(sdp)) throw new FormatException("不是有效的 WebRTC 数据邀请。");
        Required(Native.rtcSetRemoteDescription(connection,sdp,offer ? "offer" : "answer"));
        if (Desktop is { } desktop) desktop.RemoteFingerprint=DesktopTrustProof.Fingerprint(sdp);
    }

    public async Task WaitOpenAsync(CancellationToken token,TimeSpan? timeout=null)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token,Closed);
        try { await ready.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(35),limit.Token).ConfigureAwait(false); }
        catch(TimeoutException) { throw new IOException("连接超时。请让两台设备接入同一 Wi-Fi 再试。"); }
        catch(OperationCanceledException) when(!token.IsCancellationRequested)
        { throw new IOException("对方已断开或 IPv6 / IPv4 路径不可达。"); }
    }

    public string? AddressFamilyLabel()
    {
        var pair=SelectedAddresses();
        return (pair.Local?.AddressFamily,pair.Remote?.AddressFamily) switch {
            (AddressFamily.InterNetworkV6,AddressFamily.InterNetworkV6) => "IPv6",
            (AddressFamily.InterNetwork,AddressFamily.InterNetwork) => "IPv4",
            _ => null
        };
    }

    internal (IPAddress? Local,IPAddress? Remote) SelectedAddresses()
    {
        var local=new byte[512];
        var remote=new byte[512];
        if(Native.rtcGetSelectedCandidatePair(connection,local,local.Length,remote,remote.Length)<0) return default;
        return (Address(local),Address(remote));

        static IPAddress? Address(byte[] bytes)
        {
            var parts=Read(bytes).Split(' ',StringSplitOptions.RemoveEmptyEntries);
            return parts.Length>=5 && IPAddress.TryParse(parts[4],out var ip) ? ip : null;
        }
    }

    internal IAsyncEnumerable<(string? Text, byte[]? Data)> ReadAsync(CancellationToken token) => inbox.Reader.ReadAllAsync(token);
    internal void Send(string value)
    {
        // A signaling envelope that fits the relay may exceed the file channel's
        // text limit. Reject it here instead of causing a healthy bridge to close.
        if (Encoding.UTF8.GetByteCount(value)>TextLimit) throw new IOException("直连消息过大。");
        Required(Native.rtcSendText(OpenChannel(),value,-1));
    }
    IAsyncEnumerable<(string? Text, byte[]? Data)> IWorkspaceTransport.ReadAsync(CancellationToken token) => ReadAsync(token);
    void IWorkspaceTransport.Send(string value) => Send(value);
    void IWorkspaceTransport.Send(ReadOnlySpan<byte> value) => Send(value);
    DesktopTransport? IWorkspaceTransport.Desktop => Desktop;
    void IWorkspaceTransport.StartDesktop() => StartDesktop();
    internal unsafe void Send(ReadOnlySpan<byte> value)
    {
        fixed(byte* bytes=value) Required(Native.rtcSendBinary(OpenChannel(),bytes,value.Length));
    }
    private int OpenChannel() => !Closed.IsCancellationRequested && data>=0 ? data : throw new IOException("跨平台连接已断开。");
    private static int Required(int result) => result>=0 ? result : throw new IOException($"WebRTC 操作失败（{result}）。");
    private static string Read(byte[] bytes)
    {
        int end=Array.IndexOf(bytes,(byte)0);
        return Encoding.UTF8.GetString(bytes.AsSpan(0,end<0 ? bytes.Length : end));
    }
    private void SignalClose()
    {
        if(inbox.Writer.TryComplete()) closed.Cancel();
        Desktop?.Stop();
    }
    public void Dispose()
    {
        int[] ids;
        DesktopBinding? desktop;
        lock(sync)
        {
            if(disposed!=0) return;
            disposed=1;
            ids=channels.ToArray();
            desktop=desktopBinding;
        }
        SignalClose();
        foreach(var id in ids) Native.rtcDeleteDataChannel(id);
        Native.rtcDeletePeerConnection(connection);
        GC.KeepAlive(desktop);
        GC.KeepAlive(this);
    }

    private static partial class Native
    {
        private const string Dll="datachannel.dll";
        [StructLayout(LayoutKind.Sequential)]
        internal struct Configuration
        {
            public IntPtr IceServers;
            public int IceServerCount;
            public IntPtr ProxyServer,BindAddress;
            public int CertificateType;
            public IntPtr CertificatePemFile,KeyPemFile,KeyPemPass;
            public int IceTransportPolicy;
            public byte EnableIceTcp,EnableIceUdpMux,DisableAutoNegotiation,ForceMediaTransport;
            public ushort PortRangeBegin,PortRangeEnd;
            public int Mtu,MaxMessageSize;
            public byte DisableFingerprintVerification;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void State(int id,int value,IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Candidate(int id,IntPtr candidate,IntPtr mid,IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Signal(int id,IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Error(int id,IntPtr error,IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Message(int id,IntPtr message,int size,IntPtr user);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcCreatePeerConnection(ref Configuration config);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcDeletePeerConnection(int pc);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcSetGatheringStateChangeCallback(int pc,State cb);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcSetLocalCandidateCallback(int pc,Candidate cb);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcAddRemoteCandidate(int pc,
            [MarshalAs(UnmanagedType.LPUTF8Str)]string candidate,IntPtr mid);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcSetStateChangeCallback(int pc,State cb);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcSetDataChannelCallback(int pc,State cb);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcCreateDataChannel(int pc,[MarshalAs(UnmanagedType.LPUTF8Str)]string label);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcDeleteDataChannel(int id);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcGetDataChannelLabel(int id,[Out]byte[] label,int size);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool rtcIsOpen(int id);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcSetOpenCallback(int id,Signal cb);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcSetClosedCallback(int id,Signal cb);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcSetErrorCallback(int id,Error cb);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcSetMessageCallback(int id,Message cb);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcSetLocalDescription(int pc,[MarshalAs(UnmanagedType.LPUTF8Str)]string type);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcSetRemoteDescription(int pc,
            [MarshalAs(UnmanagedType.LPUTF8Str)]string sdp,[MarshalAs(UnmanagedType.LPUTF8Str)]string type);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcGetLocalDescription(int pc,[Out]byte[] value,int size);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int rtcGetSelectedCandidatePair(int pc,[Out]byte[] local,int localSize,
            [Out]byte[] remote,int remoteSize);
        [DllImport(Dll,EntryPoint="rtcSendMessage",CallingConvention=CallingConvention.Cdecl)]
        internal static extern int rtcSendText(int id,[MarshalAs(UnmanagedType.LPUTF8Str)]string value,int negativeSize);
        [DllImport(Dll,EntryPoint="rtcSendMessage",CallingConvention=CallingConvention.Cdecl)]
        internal static unsafe extern int rtcSendBinary(int id,byte* value,int size);
    }
}
