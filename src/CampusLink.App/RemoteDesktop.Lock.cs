using System.Buffers.Binary;

namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    // RequestReceived extension, negotiated in hello. The peer never supplies a hostname or command.
    private const byte LockedReceipt=2;
    internal Func<bool> SessionLocked { get; init; }=DesktopInputTarget.IsSessionLocked;
    internal Func<int> LoginPort { get; init; }=KnownDevicesStore.RdpPort;

    private bool WaitForUnlock(Peer peer,Guid id,string key,bool streaming)
    {
        if (disposed || peer.Wire.Closed.IsCancellationRequested || !peer.Wire.SupportsLockWait ||
            !SessionLocked()) return false;
        if (session is { } current && !EndIfExpired(current))
        {
            if (current.Peer!=peer || current.Id!=id) TrySend(peer,id,DesktopMessage.Decline);
            return true;
        }
        var s=session=new(peer,id,Phase.WaitingUnlock,clock.GetTimestamp(),streaming ? Mode.Streaming : Mode.Screen)
            { VerifiedKey=key };
        Span<byte> receipt=stackalloc byte[3];
        receipt[0]=LockedReceipt;
        BinaryPrimitives.WriteUInt16LittleEndian(receipt[1..],(ushort)LoginPort());
        if (Send(s,DesktopMessage.RequestReceived,receipt)) _=Watch(s);
        return true;
    }

    private void ResumeUnlockedRequest(Session s)
    {
        if (SessionLocked() || !DesktopInputTarget.IsInteractiveDesktop()) return;
        // Re-enter normal admission: re-read grants, ask for consent if needed and check the display.
        End(s,send:false);
        if (!TrySend(s.Peer,s.Id,DesktopMessage.RequestReceived)) return;
        try
        {
            if (s.Streaming) OfferStream(s.Peer,s.Id,s.VerifiedKey!);
            else Offer(s.Peer,s.Id,s.VerifiedKey,false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            if (session is { } failed && failed.Id==s.Id) End(failed,decline:true);
            else TrySend(s.Peer,s.Id,DesktopMessage.Decline);
        }
    }

    private void RequestReceipt(Session s,ReadOnlyMemory<byte> body)
    {
        if (session!=s || s.Phase!=Phase.Requesting || !s.RequestSent) return;
        if (body.Length==3 && body.Span[0]==LockedReceipt && !s.RequestReceived)
        {
            s.TargetLocked=s.RequestReceived=true;
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            int port=BinaryPrimitives.ReadUInt16LittleEndian(body.Span[1..]);
            var target=WindowsRemoteLogin.LiveTarget(s.Peer.Wire.SelectedAddresses().Remote,port);
            s.Viewer?.WaitingForUnlock(port,target,()=>
            {
                if (session!=s || !s.TargetLocked || target is null || s.Peer.Wire.Closed.IsCancellationRequested) return;
                End(s);
                WindowsRemoteLogin.Show(main,target,null);
            });
            return;
        }
        if (s.TargetLocked)
        {
            if (!body.IsEmpty) return;
            s.TargetLocked=s.RequestReceived=false;
        }
        if (s.Streaming) StreamSignal(s,DesktopMessage.RequestReceived,body);
        else Signal(s,DesktopMessage.RequestReceived,body);
    }
}
