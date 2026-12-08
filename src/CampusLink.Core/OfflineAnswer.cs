using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace CampusLink.Core;

public sealed record OfflineAnswerRoute(string[] Addresses, int Port, string Fingerprint);
public enum OfflineAnswerResult { Unavailable, Accepted, Rejected }

/// <summary>One short-lived, invitation-pinned, IPv6-only route for offline WebRTC answers.</summary>
public sealed class OfflineAnswerListener : IDisposable
{
    private const byte Pending = 1, Accepted = 2, Rejected = 3;
    private const int MaxAddresses = 3;
    private static readonly List<SslApplicationProtocol> Protocols = [new("campuslink-offline-v1")];
    private readonly TcpListener listener;
    private readonly X509Certificate2 identity;
    public OfflineAnswerRoute Route { get; }

    private OfflineAnswerListener(TcpListener listener, X509Certificate2 identity, string[] addresses)
    {
        this.listener = listener;
        this.identity = identity;
        Route = new(addresses, ((IPEndPoint)listener.LocalEndpoint).Port, identity.GetCertHashString(HashAlgorithmName.SHA256));
    }

    public static OfflineAnswerListener? TryStart()
    {
        if (!Socket.OSSupportsIPv6) return null;
        try
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(Usable)
                .Distinct()
                .OrderBy(a => a.IsIPv6UniqueLocal)
                .Take(MaxAddresses)
                .Select(a => a.ToString())
                .ToArray();
            return addresses.Length == 0 ? null : Open(IPAddress.IPv6Any, addresses);
        }
        catch (Exception ex) when (ex is SocketException or NetworkInformationException or CryptographicException)
        { return null; }
    }

    internal static OfflineAnswerListener Open(IPAddress bind, string[] addresses)
    {
        var listener = new TcpListener(bind, 0);
        try
        {
            listener.Server.DualMode = false;
            listener.ExclusiveAddressUse = true;
            listener.Start(4);
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=CampusLink offline", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            var now = DateTimeOffset.UtcNow;
            var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddMinutes(10));
            if (OperatingSystem.IsWindows())
            {
                // Schannel cannot use an ephemeral private key from CreateSelfSigned.
                // UserKeySet without PersistKeySet removes the temporary key when the cert is disposed.
                using var ephemeral = certificate;
                var pfx = ephemeral.Export(X509ContentType.Pkcs12);
                try { certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet); }
                finally { CryptographicOperations.ZeroMemory(pfx); }
            }
            return new(listener, certificate, addresses);
        }
        catch
        {
            listener.Stop();
            throw;
        }
    }

    private static bool Usable(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 &&
        ((address.GetAddressBytes()[0] & 0xe0) == 0x20 || address.IsIPv6UniqueLocal);

    public async Task<OfflineAnswerRequest> ReceiveAsync(BrowserInvitation offer, CancellationToken token)
    {
        while (true)
        {
            var peer = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            SslStream? tls = null;
            bool delivered = false;
            try
            {
                tls = new SslStream(peer.GetStream());
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = identity, ApplicationProtocols = Protocols,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    AllowRenegotiation = false, AllowTlsResume = false
                }, timeout.Token).ConfigureAwait(false);
                var lengthBytes = new byte[sizeof(int)];
                await tls.ReadExactlyAsync(lengthBytes, timeout.Token).ConfigureAwait(false);
                var length = BinaryPrimitives.ReadInt32BigEndian(lengthBytes);
                if (length is <= 0 or > BrowserInvitation.MaxJsonBytes) continue;
                var payload = new byte[length];
                await tls.ReadExactlyAsync(payload, timeout.Token).ConfigureAwait(false);
                var answer = BrowserInvitation.ReadAnswer(payload);
                if (answer is null || answer.Id != offer.Id || answer.Expires != offer.Expires) continue;
                await tls.WriteAsync(new byte[] { Pending }, timeout.Token).ConfigureAwait(false);
                listener.Stop();
                delivered = true;
                return new OfflineAnswerRequest(peer, tls, answer);
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (LinkError(ex) || ex is JsonException or InvalidOperationException))
            { /* Invalid or disconnected clients do not consume the invitation. */ }
            finally
            {
                if (!delivered) { tls?.Dispose(); peer.Dispose(); }
            }
            token.ThrowIfCancellationRequested();
        }
    }

    public static async Task<OfflineAnswerResult> TrySendAsync(BrowserInvitation offer, BrowserInvitation answer,
        Action onPending, CancellationToken token)
    {
        if (offer.Direct is not { Addresses.Length: > 0 and <= MaxAddresses, Port: >= 1024 and <= 65535, Fingerprint.Length: 64 } route)
            return OfflineAnswerResult.Unavailable;
        if (!route.Fingerprint.All(Uri.IsHexDigit)) return OfflineAnswerResult.Unavailable;
        var pin = Convert.FromHexString(route.Fingerprint);
        var payload = answer.AnswerPayload();
        if (payload.Length > BrowserInvitation.MaxJsonBytes) return OfflineAnswerResult.Unavailable;
        foreach (var value in route.Addresses.Distinct())
        {
            if (!IPAddress.TryParse(value, out var address) || !Usable(address)) continue;
            var (result, delivered) = await SendToAsync(new(address, route.Port), pin, payload, onPending, token,
                TimeSpan.FromSeconds(route.Addresses.Length == 1 ? 3 : 1.5)).ConfigureAwait(false);
            if (delivered) return result; // An acknowledged answer should never be submitted a second time.
        }
        return OfflineAnswerResult.Unavailable;
    }

    internal static async Task<(OfflineAnswerResult Result, bool Delivered)> SendToAsync(IPEndPoint endpoint, byte[] pin,
        byte[] payload, Action onPending, CancellationToken token, TimeSpan latencyBudget)
    {
        bool delivered = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(latencyBudget);
            using var peer = new TcpClient(AddressFamily.InterNetworkV6);
            await peer.ConnectAsync(endpoint.Address, endpoint.Port, timeout.Token).ConfigureAwait(false);
            using var tls = new SslStream(peer.GetStream());
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "campuslink-offline", ApplicationProtocols = Protocols,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false, AllowTlsResume = false,
                CertificateChainPolicy = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck },
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null &&
                    CryptographicOperations.FixedTimeEquals(pin, cert.GetCertHash(HashAlgorithmName.SHA256))
            }, timeout.Token).ConfigureAwait(false);
            var length = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(length,payload.Length);
            await tls.WriteAsync(length, timeout.Token).ConfigureAwait(false);
            await tls.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
            var status = new byte[1];
            await tls.ReadExactlyAsync(status, timeout.Token).ConfigureAwait(false);
            if (status[0] != Pending) return (OfflineAnswerResult.Unavailable, false);
            delivered = true;
            onPending();
            await tls.ReadExactlyAsync(status, token).ConfigureAwait(false);
            return (status[0] switch
            {
                Accepted => OfflineAnswerResult.Accepted,
                Rejected => OfflineAnswerResult.Rejected,
                _ => OfflineAnswerResult.Unavailable
            }, true);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && LinkError(ex))
        { return (OfflineAnswerResult.Unavailable, delivered); }
    }

    private static bool LinkError(Exception ex) => ex is IOException or SocketException or AuthenticationException or OperationCanceledException;

    public void Dispose()
    {
        listener.Stop();
        identity.Dispose();
    }

    public sealed class OfflineAnswerRequest : IDisposable
    {
        private readonly TcpClient peer;
        private readonly SslStream tls;
        public BrowserInvitation Answer { get; }

        internal OfflineAnswerRequest(TcpClient peer, SslStream tls, BrowserInvitation answer)
        { this.peer = peer; this.tls = tls; Answer = answer; }

        public async Task RespondAsync(bool allow, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(1));
            try { await tls.WriteAsync(new byte[] { allow ? Accepted : Rejected }, deadline.Token).ConfigureAwait(false); }
            catch (Exception ex) when (!token.IsCancellationRequested && LinkError(ex))
            { /* The approved WebRTC session can still open; the guest also has the manual reply. */ }
        }

        public void Dispose() { tls.Dispose(); peer.Dispose(); }
    }
}
