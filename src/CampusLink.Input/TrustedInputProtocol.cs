using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using CampusLink.Core;

namespace CampusLink.App;

// Shared by the viewer and the stand-alone verifier. No unsigned input from
// the ordinary host process is accepted by the persistent authorization path.
internal static class TrustedInputProtocol
{
    internal const string Executable="CampusLink.Input.exe", Policy="devices.txt";
    internal const int KeySize=91, PacketSize=16+8+9+64;
    internal static string Sid { get { using var id=WindowsIdentity.GetCurrent(); return id.User!.Value; } }
    internal static string Folder=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "CampusLink Input "+Sid);
    internal static string Devices=>Path.Combine(Folder,Policy);
    internal static string Pipe(int session)=> "CampusLink.TrustedInput.v1."+Sid+"."+session;

    // Elevated tokens do not always default to Administrators as file owner.
    // Never leave WRITE_DAC implicitly available to the ordinary user token.
    internal static void ProtectOwner(string path)
    {
        var file=new FileInfo(path);
        var security=new FileSecurity();
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null));
        file.SetAccessControl(security);
    }

    // Both elevated dialogs can update the same policy. Read it after local
    // confirmation, not before opening a potentially long-lived dialog.
    internal static void ChangeDevice(string key,bool add)
    {
        using var edit=new FileStream(Devices+".edit",FileMode.OpenOrCreate,FileAccess.Write,
            FileShare.None,1,FileOptions.DeleteOnClose);
        var keys=File.ReadAllLines(Devices).ToList();
        if (keys.Contains(key)==add) return;
        if (add)
        {
            if (keys.Count>=32) throw new IOException();
            keys.Add(key);
        }
        else keys.RemoveAll(k=>k==key);
        string stage=Devices+".new";
        try
        {
            File.WriteAllLines(stage,keys);
            ProtectOwner(stage);
            File.Replace(stage,Devices,null);
        }
        finally { File.Delete(stage); }
    }

    internal static ECDsa OpenVerifier(string identity)
    {
        var key=Convert.FromBase64String(identity);
        // Same canonical P-256 SPKI as DesktopTrustProof.
        byte[] header={0x30,0x59,0x30,0x13,0x06,0x07,0x2a,0x86,0x48,0xce,0x3d,0x02,0x01,0x06,
            0x08,0x2a,0x86,0x48,0xce,0x3d,0x03,0x01,0x07,0x03,0x42,0,4};
        if (key.Length!=KeySize || !key.Take(header.Length).SequenceEqual(header)) throw new CryptographicException();
        byte[] blob=new byte[72];
        Encoding.ASCII.GetBytes("ECS1").CopyTo(blob,0);
        blob[4]=32;
        Buffer.BlockCopy(key,header.Length,blob,8,64);
        using var cng=CngKey.Import(blob,CngKeyBlobFormat.EccPublicBlob);
        return new ECDsaCng(cng);
    }

    private static byte[] Message(Guid session,byte[] packet)
    {
        byte[] domain=Encoding.ASCII.GetBytes("CampusLink trusted stream input v1");
        var result=new byte[domain.Length+16+PacketSize-64];
        domain.CopyTo(result,0);
        session.ToByteArray().CopyTo(result,domain.Length);
        Buffer.BlockCopy(packet,0,result,domain.Length+16,PacketSize-64);
        return result;
    }

#if !NETFRAMEWORK
    internal static byte[] Sign(ECDsa signer,Guid session,Guid grant,long sequence,DesktopInput? input)
    {
        var packet=new byte[PacketSize];
        grant.TryWriteBytes(packet);
        BitConverter.TryWriteBytes(packet.AsSpan(16),sequence);
        if (input is { } value) value.Encode().CopyTo(packet,24);
        else packet[24]=255; // signed idle pulse
        signer.SignData(Message(session,packet),HashAlgorithmName.SHA256).CopyTo(packet,PacketSize-64);
        return packet;
    }
#endif

    internal static bool Verify(ECDsa verifier,Guid session,Guid grant,long expected,byte[] packet,out DesktopInput? input)
    {
        input=null;
        if (session==Guid.Empty || grant==Guid.Empty || packet.Length!=PacketSize ||
            !grant.ToByteArray().SequenceEqual(packet.Take(16)) || BitConverter.ToInt64(packet,16)!=expected) return false;
        byte[] signature=new byte[64];
        Buffer.BlockCopy(packet,PacketSize-64,signature,0,64);
        if (!verifier.VerifyData(Message(session,packet),signature,HashAlgorithmName.SHA256)) return false;
        if (packet[24]==255) return true;
        var body=new byte[9];
        Buffer.BlockCopy(packet,24,body,0,9);
        if (!DesktopInput.TryRead(body,out var parsed)) return false;
        input=parsed;
        return true;
    }
}
