using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace CampusLink.Core;

public sealed class NearbyPairingHost : IDisposable
{
    private readonly TcpListener listener;
    private readonly NearbyPairingIdentity identity;
    private readonly bool ownsIdentity;
    private readonly NearbySubnet[] networks;
    public uint Tag => identity.Tag;
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public NearbyPairingHost(NearbySubnet[] networks) : this(networks, IPAddress.Any) { }

    internal NearbyPairingHost(NearbySubnet[] networks, IPAddress bind) : this(networks, bind, new NearbyPairingIdentity(), true) { }

    internal NearbyPairingHost(NearbySubnet[] networks, IPAddress bind, NearbyPairingIdentity identity, bool ownsIdentity = false)
    {
        this.networks = networks;
        this.identity = identity;
        this.ownsIdentity = ownsIdentity;
        listener = new(bind, 0) { ExclusiveAddressUse = true };
        try { listener.Start(4); }
        catch { Dispose(); throw; }
    }

    public async Task<NearbyPairingChannel> AcceptAsync(CancellationToken token)
    {
        while (true)
        {
            var peer = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            var remote = ((IPEndPoint)peer.Client.RemoteEndPoint!).Address;
            var local = ((IPEndPoint)peer.Client.LocalEndPoint!).Address;
            if (!networks.Any(n => n.Local.Equals(local) && n.ContainsPeer(remote)))
            { peer.Dispose(); continue; }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var channel = await NearbyPairingChannel.AcceptStreamAsync(peer.GetStream(), identity, false, timeout.Token).ConfigureAwait(false);
                listener.Stop();
                return channel;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && NearbyPairingChannel.IsLinkError(ex))
            { /* An incomplete TLS handshake or commitment exchange does not consume the invitation. */ }
        }
    }

    public void Dispose() { listener.Stop(); if (ownsIdentity) identity.Dispose(); }
}

internal sealed class NearbyPairingIdentity : IDisposable
{
    internal X509Certificate2 Certificate { get; } = LocalPairingCertificate.Create("CN=CampusLink nearby");
    internal byte[] Fingerprint => Certificate.GetCertHash(HashAlgorithmName.SHA256);
    internal uint Tag => BinaryPrimitives.ReadUInt32BigEndian(Fingerprint);
    public void Dispose() => Certificate.Dispose();
}

public sealed record NearbyDescription(string Name, string Sdp);

/// <summary>One local TLS connection over LAN or Bluetooth, gated by the same displayed code.</summary>
public sealed class NearbyPairingChannel : IDisposable
{
    private static readonly List<SslApplicationProtocol> LanProtocol = [new("campuslink-nearby-v1")];
    private static readonly List<SslApplicationProtocol> BluetoothProtocol = [new("campuslink-bluetooth-v1")];
    private readonly SslStream tls;
    private string? code;
    private bool confirmed;
    private int ownsTls = 1;
    internal bool Bluetooth { get; }
    private bool Host { get; set; }
    public string Code => code ?? throw new InvalidOperationException();

    private NearbyPairingChannel(Stream stream, bool bluetooth) { tls = new(stream); Bluetooth = bluetooth; }
    private List<SslApplicationProtocol> Protocols => Bluetooth ? BluetoothProtocol : LanProtocol;

    internal static bool IsLinkError(Exception ex) => ex is IOException or SocketException or AuthenticationException or OperationCanceledException;

    internal static async Task<NearbyPairingChannel> AcceptStreamAsync(Stream stream, NearbyPairingIdentity identity, bool bluetooth, CancellationToken token)
    {
        var link = new NearbyPairingChannel(stream, bluetooth);
        try
        {
            await link.tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = identity.Certificate, ApplicationProtocols = link.Protocols,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, AllowRenegotiation = false, AllowTlsResume = false
            }, token).ConfigureAwait(false);
            await link.ExchangeCodeAsync(identity.Fingerprint, true, token).ConfigureAwait(false);
            return link;
        }
        catch { link.Dispose(); throw; }
    }

    public static async Task<NearbyPairingChannel> ConnectAsync(NearbyBeacon beacon, NearbySubnet network, CancellationToken token)
    {
        if (!network.ContainsPeer(beacon.Address)) throw new IOException("该设备不在本机的 IPv4 局域网上。请让两台电脑接入同一 Wi-Fi 或热点。");
        var socket = new TcpClient(new IPEndPoint(network.Local, 0));
        try
        {
            await socket.ConnectAsync(beacon.Address, beacon.Port, token).ConfigureAwait(false);
            return await ConnectStreamAsync(socket.GetStream(), beacon.Tag, false, token).ConfigureAwait(false);
        }
        catch { socket.Dispose(); throw; }
    }

    internal static async Task<NearbyPairingChannel> ConnectStreamAsync(Stream stream, uint tag, bool bluetooth, CancellationToken token)
    {
        var link = new NearbyPairingChannel(stream, bluetooth);
        try
        {
            byte[]? fingerprint = null;
            await link.tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "campuslink-nearby", ApplicationProtocols = link.Protocols,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, AllowRenegotiation = false, AllowTlsResume = false,
                CertificateChainPolicy = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck },
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    fingerprint = cert?.GetCertHash(HashAlgorithmName.SHA256);
                    return fingerprint is not null && BinaryPrimitives.ReadUInt32BigEndian(fingerprint) == tag;
                }
            }, token).ConfigureAwait(false);
            await link.ExchangeCodeAsync(fingerprint!, false, token).ConfigureAwait(false);
            return link;
        }
        catch { link.Dispose(); throw; }
    }

    private async Task ExchangeCodeAsync(byte[] fingerprint, bool host, CancellationToken token)
    {
        Host = host;
        if (tls.NegotiatedApplicationProtocol != Protocols[0]) throw new AuthenticationException("不是 CampusLink 附近配对连接。");

        // Commit before either side reveals its nonce, so a relay cannot pick its nonce after learning both inputs.
        var local = RandomNumberGenerator.GetBytes(32);
        var other = new byte[32];
        var commitment = new byte[32];
        await Exchange(Commit(local,host),commitment).ConfigureAwait(false);
        await Exchange(local,other).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(commitment, Commit(other, !host)))
            throw new AuthenticationException("附近配对验证失败，请重新查找。");

        byte[] transcript = host ? [.. fingerprint, .. local, .. other] : [.. fingerprint, .. other, .. local];
        var digits = BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(transcript)) % 100_000_000;
        code = digits.ToString("D8", CultureInfo.InvariantCulture).Insert(4, " ");
        byte[] Commit(byte[] nonce, bool server) => SHA256.HashData([.. fingerprint, server ? (byte)1 : (byte)0, .. nonce]);

        async Task Exchange(byte[] send, byte[] receive)
        {
            // LAN v1 keeps its wire ordering. On Bluetooth use one writer at a time.
            if (!Bluetooth || host)
            {
                await tls.WriteAsync(send,token).ConfigureAwait(false);
                await tls.ReadExactlyAsync(receive,token).ConfigureAwait(false);
            }
            else
            {
                await tls.ReadExactlyAsync(receive,token).ConfigureAwait(false);
                await tls.WriteAsync(send,token).ConfigureAwait(false);
            }
        }
    }

    public async Task<bool> ConfirmAsync(Func<string, CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
        var theirs = ReadDecisionAsync(pending.Token);
        try
        {
            var ours = confirm(Code, pending.Token);
            if (await Task.WhenAny(theirs, ours).ConfigureAwait(false) == theirs && !await theirs.ConfigureAwait(false))
                return false;
            bool allow = await ours.ConfigureAwait(false);
            await tls.WriteAsync(new byte[] { allow ? (byte)1 : (byte)0 }, token).ConfigureAwait(false);
            return confirmed = allow && await theirs.ConfigureAwait(false);
        }
        finally
        {
            pending.Cancel();
            try { await theirs.ConfigureAwait(false); }
            catch (Exception ex) when (IsLinkError(ex)) { }
        }
    }

    private async Task<bool> ReadDecisionAsync(CancellationToken token)
    {
        var flag = new byte[1];
        await tls.ReadExactlyAsync(flag, token).ConfigureAwait(false);
        return flag[0] == 1;
    }

    public async Task SendAsync(NearbyDescription description, CancellationToken token)
    {
        await SendMessageAsync(description, token).ConfigureAwait(false);
    }

    internal async Task SendMessageAsync<T>(T message, CancellationToken token)
    {
        RequireConfirmed();
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length > BrowserInvitation.MaxJsonBytes) throw new IOException("附近配对消息过大。");
        var size = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(size, payload.Length);
        await tls.WriteAsync(size, token).ConfigureAwait(false);
        await tls.WriteAsync(payload, token).ConfigureAwait(false);
    }

    public async Task<NearbyDescription> ReceiveAsync(CancellationToken token)
    {
        var description = await ReceiveMessageAsync<NearbyDescription>(token).ConfigureAwait(false);
        if (!WebInvitationLink.IsDataDescription(description.Sdp)) throw new IOException("附近配对应答无效。");
        return description with { Name = BrowserInvitation.NameFor(description.Name) };
    }

    internal async Task<T> ReceiveMessageAsync<T>(CancellationToken token) where T : class
    {
        RequireConfirmed();
        var size = new byte[sizeof(int)];
        await tls.ReadExactlyAsync(size, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(size);
        if (length is <= 0 or > BrowserInvitation.MaxJsonBytes) throw new IOException("附近配对应答无效。");
        var payload = new byte[length];
        await tls.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload) ?? throw new IOException("附近配对应答无效。");
    }

    internal async Task<T> ExchangeMessageAsync<T>(T local,CancellationToken token) where T : class
    {
        if (Host)
        {
            await SendMessageAsync(local,token).ConfigureAwait(false);
            return await ReceiveMessageAsync<T>(token).ConfigureAwait(false);
        }
        var peer=await ReceiveMessageAsync<T>(token).ConfigureAwait(false);
        await SendMessageAsync(local,token).ConfigureAwait(false);
        return peer;
    }

    private void RequireConfirmed()
    {
        if (!confirmed) throw new InvalidOperationException("请先核对并确认验证码。");
    }

    internal WorkspaceStreamTransport TakeBluetoothTransport()
    {
        RequireConfirmed();
        if (!Bluetooth || Interlocked.Exchange(ref ownsTls, 0) == 0) throw new InvalidOperationException();
        return new(tls);
    }

    public void Dispose() { if (Interlocked.Exchange(ref ownsTls, 0) != 0) tls.Dispose(); }
}
