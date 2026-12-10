using System.Security.Cryptography;

namespace CampusLink.Core;

/// <summary>Proof of a remembered device key, bound to one DTLS connection and one request.</summary>
internal static class DesktopTrustProof
{
    private const int PublicKeyBytes=91, SignatureBytes=64;
    internal static byte[] Sign(ECDsa key,Guid challenge,Guid request,byte[] local,byte[] remote,bool streaming=false,bool app=false)
    {
        byte[] publicKey=key.ExportSubjectPublicKeyInfo();
        if (publicKey.Length!=PublicKeyBytes) throw new CryptographicException("Expected a P-256 desktop key.");
        byte[] signature=key.SignData(Message(challenge,request,local,remote,streaming,app),HashAlgorithmName.SHA256);
        if (signature.Length!=SignatureBytes) throw new CryptographicException("Unexpected desktop signature size.");
        return [..publicKey,..signature];
    }

    internal static string? Verify(ReadOnlySpan<byte> proof,Guid challenge,Guid request,byte[] controller,byte[] host,bool streaming=false,bool app=false)
    {
        if (proof.Length!=PublicKeyBytes+SignatureBytes) return null;
        try
        {
            using var key=ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(proof[..PublicKeyBytes],out int read);
            if (read!=PublicKeyBytes || key.KeySize!=256 || key.ExportParameters(false).Curve.Oid.Value!="1.2.840.10045.3.1.7" ||
                !key.VerifyData(Message(challenge,request,controller,host,streaming,app),proof[PublicKeyBytes..],HashAlgorithmName.SHA256)) return null;
            return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        }
        catch (CryptographicException) { return null; }
    }

    private static byte[] Message(Guid challenge,Guid request,byte[] controller,byte[] host,bool streaming,bool app)
    {
        ReadOnlySpan<byte> domain=app ? "CampusLink remote app v1"u8 :
            streaming ? "CampusLink streaming desktop v1"u8 : "CampusLink desktop control v1"u8;
        var bytes=new byte[domain.Length+32+64];
        domain.CopyTo(bytes);
        challenge.TryWriteBytes(bytes.AsSpan(domain.Length,16));
        request.TryWriteBytes(bytes.AsSpan(domain.Length+16,16));
        controller.CopyTo(bytes,domain.Length+32);
        host.CopyTo(bytes,domain.Length+64);
        return bytes;
    }

    internal static byte[]? Fingerprint(string sdp)
    {
        const string prefix="a=fingerprint:sha-256 ";
        string? normalized=null;
        foreach (string raw in sdp.Split('\n'))
        {
            var line=raw.TrimEnd('\r');
            if (!line.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)) continue;
            string value=line[prefix.Length..].Replace(":", "",StringComparison.Ordinal).ToUpperInvariant();
            if (value.Length!=64 || !value.All(Uri.IsHexDigit) || (normalized is not null && normalized!=value)) return null;
            normalized=value;
        }
        return normalized is null ? null : Convert.FromHexString(normalized);
    }
}
