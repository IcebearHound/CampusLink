using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Drawing=System.Drawing;

namespace CampusLink.App;

// Optional StreamAdminInput extension. Only the host selects a task. The
// response signs a one-use offer, not a PID or a command. Even a one-time
// controller must prove it owns the identity from the desktop handshake.
internal sealed record HungTaskOffer(RemoteAppWindows.HungTask Target,Guid Grant,long Since)
{
    internal const byte Marker=0xfe;
    internal const int ReplySize=2+16+16+64;
    private readonly Guid nonce=Guid.NewGuid();
    internal byte[] Encode()
    {
        var button=Target.EndButton;
        byte[] packet=[Marker,1,..Grant.ToByteArray(),..nonce.ToByteArray(),..new byte[8],..Encoding.UTF8.GetBytes(Target.Name)];
        int i=34;
        foreach (int value in new[]{button.Left,button.Top,button.Width,button.Height})
        {
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(i),checked((ushort)value));
            i+=2;
        }
        return packet;
    }

    private static byte[] Message(Guid session,ReadOnlySpan<byte> offer)=>
        [.."CampusLink confirm hung task v1"u8,..session.ToByteArray(),..offer];

    internal static byte[] Confirm(Guid session,byte[] offer,ECDsa signer)=>
        [Marker,2,..offer.AsSpan(2,32),..signer.SignData(Message(session,offer),HashAlgorithmName.SHA256)];

    internal bool Verified(Guid session,ReadOnlySpan<byte> reply,ECDsa verifier)
    {
        if (reply.Length!=ReplySize || reply[0]!=Marker || reply[1]!=2 ||
            new Guid(reply[2..18])!=Grant || new Guid(reply[18..34])!=nonce) return false;
        return verifier.VerifyData(Message(session,Encode()),reply[34..],HashAlgorithmName.SHA256);
    }
}

internal sealed partial class RemoteDesktop
{
    private bool CanOfferTask(Session s)=>session==s && s.Phase==Phase.Hosting && s.Streaming &&
        !s.Life.IsCancellationRequested && !s.AwaitingPin && s.StreamHost is { Running:true } &&
        !s.DesktopPaused && !s.MediaPaused && !s.InputVideoInactive &&
        !s.AutoInputStopped && s.AdminInputAvailable && s.InputHelper is { Active:true } &&
        s.VerifiedKey is not null && s.SharedArea.HasValue && PeerSilence(s)<=SilenceTime;

    private void UpdateHungTask(Session s,bool paused)
    {
        var old=s.HungTask;
        var target=!paused && CanOfferTask(s) ? RemoteAppWindows.CurrentHungTask(s.SharedArea!.Value) : null;
        if (target is null)
        {
            if (old is null) return;
            s.HungTask=null;
            TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,[HungTaskOffer.Marker,0]);
            return;
        }
        var grant=s.InputHelper!.Grant;
        if (old?.Target==target && old.Grant==grant && clock.GetElapsedTime(old.Since)<TimeSpan.FromSeconds(30)) return;
        s.HungTask=new(target,grant,clock.GetTimestamp());
        Send(s,DesktopMessage.StreamAdminInput,s.HungTask.Encode());
    }

    private void ConfirmEndTask(Session s,ReadOnlySpan<byte> reply)
    {
        if (!CanOfferTask(s) || s.HungTask is not { } offer || s.InputHelper!.Grant!=offer.Grant ||
            s.VerifiedKey is not { } key || s.SharedArea is not { } screen ||
            s.InputHelper.Automatic && !CanAutoControl(key) || clock.GetElapsedTime(offer.Since)>=TimeSpan.FromSeconds(30)) return;
        try
        {
            using var verifier=TrustedInputProtocol.OpenVerifier(key);
            if (!offer.Verified(s.Id,reply,verifier)) return;
        }
        catch (CryptographicException) { return; }
        s.HungTask=null;
        bool ended=CanOfferTask(s) && DesktopInputTarget.IsInteractiveDesktop() && !SessionLocked() &&
            System.Windows.Forms.Screen.PrimaryScreen?.Bounds==screen && offer.Target.TryEnd(screen);
        TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,[HungTaskOffer.Marker,ended ? (byte)0 : (byte)3]);
    }

    private void ShowHungTask(Session s,MoonlightViewer viewer,ReadOnlySpan<byte> body)
    {
        if (s.ViewerGrant==Guid.Empty || Trusted is null) return;
        if (body is [_,0 or 3])
        {
            viewer.SetHungTask(null);
            if (body[1]==3) notify("窗口已变化或 Windows 不允许结束任务，请重新检查画面。");
            return;
        }
        if (body.Length is <43 or >234 || body[1]!=1 || new Guid(body[2..18])!=s.ViewerGrant ||
            s.DesktopPaused || s.MediaPaused || viewer.Minimized) return;
        var packet=body.ToArray();
        var name=TrustedInputSetup.Label(Encoding.UTF8.GetString(body[42..]));
        if (name.Length==0) return;
        var region=new Drawing.Rectangle(Read(34),Read(36),Read(38),Read(40));
        int Read(int offset)=>BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(offset));
        viewer.SetHungTask(name,region,()=>
        {
            if (session!=s || s.StreamViewer!=viewer || s.ViewerGrant!=new Guid(packet.AsSpan(2,16)) ||
                s.DesktopPaused || s.MediaPaused || viewer.Minimized || PeerSilence(s)>SilenceTime) return;
            try
            {
                using var signer=Trusted.OpenSigningKey();
                Send(s,DesktopMessage.StreamAdminInput,HungTaskOffer.Confirm(s.Id,packet,signer));
            }
            catch (Exception ex) when (TrustedInputSetup.Expected(ex)) { notify("未能验证设备身份，未结束任务。"); }
        });
    }
}
