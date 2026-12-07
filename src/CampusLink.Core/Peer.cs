using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace CampusLink.Core;

public sealed record Device(string Name, string Pin, string Address, int Port);
public sealed record Invitation(string Address, int Port, string Pin, string Secret)
{
    private const string Prefix = "CL1";
    public override string ToString() => $"{Prefix}|{Address}|{Port}|{Pin}|{Secret}";
    public static bool IsPin(string? value) => value?.Length == 64 && value.All(Uri.IsHexDigit);
    public static Invitation Parse(string value)
    {
        var p = value.Trim().Split('|');
        if (p.Length != 5 || p[0] != Prefix || !int.TryParse(p[2], out int port) ||
            port is <= 0 or > 65535 || !IsPin(p[3]) || p[4].Length != 32 || !p[4].All(Uri.IsHexDigit))
            throw new FormatException("请粘贴完整的 CampusLink 配对邀请。");
        Peer.IPv6(p[1]);
        return new(p[1], port, p[3].ToUpperInvariant(), p[4].ToUpperInvariant());
    }
}

public sealed class PairingGate(TimeProvider? clock = null)
{
    private readonly object sync = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private string? secret;
    private DateTimeOffset expires;
    private int errors;
    private DateTimeOffset cooldown;

    public TimeSpan Remaining
    {
        get
        {
            lock (sync)
            {
                var now = time.GetUtcNow();
                return secret is not null && now < expires ? expires - now : TimeSpan.Zero;
            }
        }
    }

    public string Issue()
    {
        lock (sync)
        {
            if (time.GetUtcNow() < cooldown) throw new InvalidOperationException("配对尝试过多。请等待 30 秒。");
            secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            expires = time.GetUtcNow().AddMinutes(2);
            errors = 0;
            return secret;
        }
    }

    public void Invalidate() { lock (sync) secret = null; }

    public bool Consume(string? candidate)
    {
        lock (sync)
        {
            if (secret is null || time.GetUtcNow() >= expires || candidate is null) return false;
            if (candidate.Length == secret.Length && CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(candidate), Encoding.ASCII.GetBytes(secret)))
            {
                secret = null;
                return true;
            }
            if (++errors >= 5)
            {
                secret = null;
                cooldown = time.GetUtcNow().AddSeconds(30);
            }
            return false;
        }
    }
}

public sealed class Peer : IAsyncDisposable
{
    private readonly TcpClient tcp;
    private readonly SslStream stream;
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource closed = new();
    public CancellationToken Closed { get; }
    public Device Device { get; }
    public string Encryption => stream.SslProtocol.ToString();

    private Peer(TcpClient tcp, SslStream stream, Device device)
    {
        this.tcp = tcp; this.stream = stream; Device = device; Closed = closed.Token;
    }

    public static IPAddress IPv6(string value)
    {
        if (!IPAddress.TryParse(value.Trim().Trim('[', ']'), out var ip) ||
            ip.AddressFamily != AddressFamily.InterNetworkV6 || ip.IsIPv4MappedToIPv6 ||
            ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6Multicast || (ip.IsIPv6LinkLocal && ip.ScopeId == 0))
            throw new FormatException("请输入可用的 IPv6 地址。链路本地地址需要加本机接口号（%数字）。");
        return ip;
    }

    public static string Pin(X509Certificate cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    public static X509Certificate2 NewIdentity()
    {
        using var key = RSA.Create(3072);
        var request = new CertificateRequest("CN=CampusLink", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2")
        }, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
    }

    public static async Task<Peer> ConnectAsync(Device device, string? secret, X509Certificate2 identity, string name, CancellationToken ct)
    {
        var tcp = new TcpClient(AddressFamily.InterNetworkV6) { NoDelay = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await tcp.ConnectAsync(IPv6(device.Address), device.Port, deadline.Token);
            return await AuthenticateAsync(tcp, false, device.Pin, secret, identity, name, null, null, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { tcp.Dispose(); throw new TimeoutException("连接超时。请确认对端正在监听，并检查 IPv6 地址、端口与入站规则。"); }
        catch { tcp.Dispose(); throw; }
    }

    public static Task<Peer> AcceptAsync(TcpClient tcp, X509Certificate2 identity, string name,
        Func<string, Device?> trusted, PairingGate gate, Func<Device, CancellationToken, Task<bool>> approve, CancellationToken ct)
        => AuthenticateAsync(tcp, true, null, null, identity, name, pin => trusted(pin) is not null,
            async (device, code, token) => gate.Consume(code) && await approve(device, token), ct);

    private static async Task<Peer> AuthenticateAsync(TcpClient tcp, bool server, string? targetPin, string? secret,
        X509Certificate2 identity, string name, Func<string, bool>? trusted,
        Func<Device, string?, CancellationToken, Task<bool>>? approve, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
        {
            if (cert is null) return false;
            using var candidate = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
            if (DateTime.UtcNow < candidate.NotBefore.ToUniversalTime() || DateTime.UtcNow >= candidate.NotAfter.ToUniversalTime()) return false;
            // The inbound TLS handshake proves possession of a key, not permission. Only auth frames are read before the gate.
            return server || (Invitation.IsPin(targetPin) && string.Equals(Pin(candidate), targetPin, StringComparison.OrdinalIgnoreCase));
        });
        try
        {
            if (server)
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = identity, ClientCertificateRequired = true, AllowRenegotiation = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, token);
            else
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "CampusLink", ClientCertificates = new X509CertificateCollection { identity },
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
                    AllowRenegotiation = false, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, token);

            if (tls.RemoteCertificate is not { } remote)
                throw new AuthenticationException("对端未提供设备证书。");
            var pin = Pin(remote);
            var endpoint = (IPEndPoint)tcp.Client.RemoteEndPoint!;
            var port = server ? ((IPEndPoint)tcp.Client.LocalEndPoint!).Port : endpoint.Port;
            // A link-local scope ID belongs to the receiving machine, not the machine that issued an invitation.
            deadline.CancelAfter(TimeSpan.FromSeconds(95));
            if (server)
            {
                var (request, _) = await Wire.ReadAsync(tls, token);
                if (request.Type != "auth") throw new AuthenticationException("设备尚未认证。");
                var device = new Device(CleanName(request.Text), pin, endpoint.Address.ToString(),
                    request.Size is > 0 and <= 65535 ? (int)request.Size : port);
                if (!trusted!(pin) && !await approve!(device, request.Hash, token))
                {
                    await Wire.WriteAsync(tls, new("denied"), default, token);
                    throw new AuthenticationException("邀请已过期、无效或未获批准。");
                }
                await Wire.WriteAsync(tls, new("ready", Text: name), default, token);
                return new(tcp, tls, device);
            }
            await Wire.WriteAsync(tls, new("auth", Text: name, Hash: secret), default, token);
            var (response, _) = await Wire.ReadAsync(tls, token);
            if (response.Type != "ready") throw new AuthenticationException("对端未批准配对，或邀请已失效。");
            return new(tcp, tls, new Device(CleanName(response.Text), pin, endpoint.Address.ToString(), endpoint.Port));
        }
        catch
        {
            await tls.DisposeAsync();
            tcp.Dispose();
            throw;
        }
    }

    private static string CleanName(string? name) => name is { Length: > 0 and <= 100 } && !name.Any(char.IsControl) ? name : "未知设备";

    public async Task SendAsync(Packet packet, ReadOnlyMemory<byte> data = default, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, Closed);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await writer.WaitAsync(deadline.Token);
        try { await Wire.WriteAsync(stream, packet, data, deadline.Token); }
        catch { Close(); throw; }
        finally { writer.Release(); }
    }

    public async Task RunAsync(Func<Packet, byte[], Task> handle)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(Closed);
        var heartbeat = BeatAsync(end.Token);
        try
        {
            while (!Closed.IsCancellationRequested)
            {
                using var read = CancellationTokenSource.CreateLinkedTokenSource(end.Token);
                read.CancelAfter(TimeSpan.FromSeconds(35));
                var (p, data) = await Wire.ReadAsync(stream, read.Token);
                if (p.Type == "ping") await SendAsync(new("pong"));
                else if (p.Type != "pong") await handle(p, data);
            }
        }
        finally
        {
            end.Cancel();
            Close();
            await heartbeat;
        }
    }

    private async Task BeatAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            while (await timer.WaitForNextTickAsync(ct)) await SendAsync(new("ping"), ct: ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    public void Close()
    {
        closed.Cancel();
        tcp.Dispose();
    }

    public ValueTask DisposeAsync() { Close(); return stream.DisposeAsync(); }
}
