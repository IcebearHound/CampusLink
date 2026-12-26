using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CampusLink.Core;

public sealed record DeviceNetwork(string Address,string Mac);
public sealed record KnownDevice(string Name,string Computer,string Mailbox,string PublicKey,int RdpPort,DeviceNetwork[] Networks,
    bool ReconnectReceipt=false,KnownDirectRoute? Direct=null,bool ParallelReconnect=false,bool TrickleReconnect=false)
{
    public bool IsValid() => Name is {Length:>0 and <=48} && Name==BrowserInvitation.NameFor(Name) &&
        Computer is {Length:<=253} && (Computer.Length==0 || string.Equals(Computer,NormalizeComputer(Computer),StringComparison.OrdinalIgnoreCase)) &&
        KnownDeviceCrypto.IsAddress(Mailbox) && KnownDeviceCrypto.IsKey(PublicKey) && RdpPort is >=0 and <=65535 &&
        Networks is {Length:<=6} && Networks.All(net=>net?.Address is {Length:<=15} &&
            IPAddress.TryParse(net.Address,out var ip) && ip.AddressFamily==AddressFamily.InterNetwork &&
            !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && net.Mac is {Length:12} && LocalWake.TryMac(net.Mac,out _)) && (Direct is null || Direct.IsValid());

    // An optional RDP hostname must never make the paired identity unusable.
    public static string NormalizeComputer(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        try
        {
            string ascii=new IdnMapping {UseStd3AsciiRules=true}.GetAscii(value.TrimEnd('.')).ToLowerInvariant();
            return ascii.Length<=253 && Uri.CheckHostName(ascii)==UriHostNameType.Dns &&
                ascii.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '.') ? ascii : "";
        }
        catch (ArgumentException) { return ""; }
    }
}

public sealed record KnownDirectRoute(string[] Addresses,int Port)
{
    public bool IsValid() => Port is >0 and <=65535 && Addresses is {Length:>0 and <=8} &&
        Addresses.All(value=>value is {Length:>0 and <=45} && IPAddress.TryParse(value,out var ip) && Usable(ip));

    public static bool Usable(IPAddress ip) => !IPAddress.IsLoopback(ip) &&
        (ip.AddressFamily==AddressFamily.InterNetwork
            ? !ip.Equals(IPAddress.Any) && ip.GetAddressBytes()[0] is >0 and <224
            : ip.AddressFamily==AddressFamily.InterNetworkV6 && ip.ScopeId==0 &&
                ((ip.GetAddressBytes()[0]&0xe0)==0x20 || ip.IsIPv6UniqueLocal));
}

// The bridge can route this header, but only the destination can open the end-to-end envelope.
public sealed record KnownRoutePacket(Guid PacketId,string To,KnownEnvelope Envelope,int Hops=3)
{
    public bool IsValid() => PacketId!=Guid.Empty && Hops is >=0 and <=3 &&
        KnownDeviceCrypto.IsAddress(To) && Envelope is { Sealed.Length: >36 and <=27000 } &&
        KnownDeviceCrypto.IsAddress(Envelope.From) && To!=Envelope.From;
}

public sealed record KnownSignal(Guid Id,string Kind,long Expires,string? Sdp=null,bool Automatic=false,bool Receipt=false,
    bool GroupRoute=false,bool FastLocal=false,bool ReplyOnSocket=false,bool Trickle=false,string[]? Candidates=null)
{
    public bool IsValid(long now) =>
        Id!=Guid.Empty && Expires>=now && Expires<=now+120_000 &&
        (Kind=="ice" ? Trickle && Sdp is null && Candidates is { Length:>0 and <=32 } &&
            Candidates.All(c=>c is { Length:<=1024 } && c.StartsWith("candidate:",StringComparison.Ordinal) &&
                !c.Any(char.IsControl)) :
            Candidates is null && (Kind is "offer" or "answer" ? WebInvitationLink.IsDataDescription(Sdp) :
                Kind is "deny" or "busy" or "cancel" or "received" && Sdp is null));
}
public sealed record KnownEnvelope(string From,string Sealed);

public static class KnownDeviceCrypto
{
    public const int MaxEnvelope=28000;
    private const int MaxCiphertext=27000;
    internal static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private static readonly byte[] Domain="CampusLink known device v1"u8.ToArray();

    public static string Mailbox(byte[] secret) => Convert.ToHexStringLower(SHA256.HashData(secret));
    public static bool IsAddress(string? value) => value is {Length:64} && value.All(c=>c is >= 'a' and <= 'f' or >= '0' and <= '9');

    internal static bool IsKey(string? value)
    {
        if (value is not {Length:124}) return false;
        try { using var key=ReadKey(value); return true; }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }

    public static string Seal(ECDiffieHellman local,KnownDevice remote,string from,KnownSignal signal)
    {
        byte[] message=JsonSerializer.SerializeToUtf8Bytes(signal,Json);
        if (4*((message.Length+28+2)/3)>MaxCiphertext) throw new IOException("重连信令过大。");
        byte[] outbox=new byte[message.Length+28];
        RandomNumberGenerator.Fill(outbox.AsSpan(0,12));
        using var encryption=Cipher(local,remote);
        encryption.Encrypt(outbox.AsSpan(0,12),message,outbox.AsSpan(28),outbox.AsSpan(12,16),Route(from,remote.Mailbox));
        return Convert.ToBase64String(outbox);
    }

    public static KnownSignal? Open(ECDiffieHellman local,KnownDevice remote,string to,KnownEnvelope envelope,long now)
    {
        if (remote.Mailbox!=envelope.From || envelope.Sealed is not {Length:>36 and <=MaxCiphertext}) return null;
        try
        {
            byte[] box=Convert.FromBase64String(envelope.Sealed);
            if (box.Length<=28) return null;
            byte[] plain=new byte[box.Length-28];
            using var encryption=Cipher(local,remote);
            encryption.Decrypt(box.AsSpan(0,12),box.AsSpan(28),box.AsSpan(12,16),plain,Route(envelope.From,to));
            var msg=JsonSerializer.Deserialize<KnownSignal>(plain,Json);
            return msg?.IsValid(now)==true ? msg : null;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException or ArgumentException) { return null; }
    }

    private static byte[] Route(string from,string to) => Encoding.ASCII.GetBytes(from+":"+to);

    private static ECDiffieHellman ReadKey(string value)
    {
        var remote=ECDiffieHellman.Create();
        try
        {
            byte[] bytes=Convert.FromBase64String(value);
            remote.ImportSubjectPublicKeyInfo(bytes,out int read);
            if (read!=bytes.Length || remote.KeySize!=256 || remote.ExportParameters(false).Curve.Oid.Value!="1.2.840.10045.3.1.7")
                throw new CryptographicException("无效的设备公钥。");
            return remote;
        }
        catch { remote.Dispose(); throw; }
    }

    private static AesGcm Cipher(ECDiffieHellman local,KnownDevice remote)
    {
        using var key=ReadKey(remote.PublicKey);
        using var peer=key.PublicKey;
        byte[] secret=local.DeriveKeyFromHash(peer,HashAlgorithmName.SHA256,Domain,null);
        try { return new AesGcm(secret,16); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
