using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CampusLink.Core;

internal static class LocalPairingCertificate
{
    internal static X509Certificate2 Create(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var now = DateTimeOffset.UtcNow;
        var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddMinutes(10));
        if (!OperatingSystem.IsWindows()) return certificate;
        // Schannel needs a CNG key rather than an ephemeral key. The temporary key is deleted on dispose.
        using (certificate)
        {
            var pfx = certificate.Export(X509ContentType.Pkcs12);
            try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet); }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }
    }
}
