using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace CampusLink.App;

internal sealed record PairingTicket(string Id, string Key, string Qr, string? Code, long Expires)
{
    public DateTimeOffset Ends => DateTimeOffset.FromUnixTimeMilliseconds(Expires);
}
internal sealed record PairingPeer(string Name, string Pin, string? Address, int Port);
internal sealed record PairingStatus(string Phase, PairingPeer? Peer);
internal sealed record ServiceError(string? Error);

internal sealed class PairingService(Uri origin)
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 24 * 1024 };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string DefaultUrl => ReadDefaultUrl();
    private static string ReadDefaultUrl()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "pairing-service.txt");
        return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
    }

    public static Uri ValidateOrigin(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var origin) || origin.Scheme != "https" ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            origin.AbsolutePath != "/" || origin.Host.Length == 0)
            throw new FormatException("请输入 HTTPS 配对服务地址，仅填写域名和可选端口。");
        return origin;
    }

    public Uri Qr(PairingTicket t) => new(origin, "pair/#" + t.Qr);

    public static string NormalizeCode(string value)
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var code = new string(value.ToUpperInvariant().Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray())
            .Replace('O', '0').Replace('I', '1').Replace('L', '1');
        return code.Length == 8 && code.All(alphabet.Contains) ? code : throw new FormatException("请输入监听端显示的 8 位配对码。");
    }

    public Task<PairingTicket> CreateAsync(RelayState state, bool hosting, CancellationToken ct)
    {
        if (!hosting) return CallAsync<PairingTicket>("create", new { role = "join", name = DisplayName(state.Machine), pin = state.LocalPin }, ct);
        var (address, port) = state.ListenEndpoint ?? throw new InvalidOperationException("请先开始监听。");
        var ip = Peer.IPv6(address);
        if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal)
            throw new FormatException("云配对需要对端可达的 IPv6 地址，不能使用回环或链路本地地址。");
        return CallAsync<PairingTicket>("create", new { role = "host", name = DisplayName(state.Machine), pin = state.LocalPin, address, port }, ct);
    }

    private static string DisplayName(string input)
    {
        string cleaned = new(input.Where(c => char.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.Format))
            .Take(60).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "CampusLink 设备" : cleaned;
    }

    public Task<PairingTicket> JoinAsync(RelayState state, string value, CancellationToken ct) =>
        CallAsync<PairingTicket>("join", new { role = "join", name = DisplayName(state.Machine), pin = state.LocalPin, code = NormalizeCode(value) }, ct);

    public Task<PairingStatus> StatusAsync(PairingTicket t, CancellationToken ct) =>
        CallAsync<PairingStatus>("status", new { t.Id, t.Key }, ct);

    public Task<PairingStatus> ApproveAsync(PairingTicket t, string pin, bool allow, CancellationToken ct) =>
        CallAsync<PairingStatus>("approve", new { t.Id, t.Key, pin, allow }, ct);

    public Task<PairingStatus> CancelAsync(PairingTicket t, CancellationToken ct) =>
        CallAsync<PairingStatus>("cancel", new { t.Id, t.Key }, ct);

    private async Task<T> CallAsync<T>(string route, object payload, CancellationToken ct)
    {
        using var response = await Client.PostAsJsonAsync(new Uri(origin, "api/" + route), payload, Json, ct);
        if (!response.IsSuccessStatusCode)
        {
            try
            {
                var data = await response.Content.ReadFromJsonAsync<ServiceError>(Json, ct);
                throw new IOException(data?.Error is { Length: > 0 and <= 160 } message ? message : "配对服务暂不可用。");
            }
            catch (JsonException) { throw new IOException("配对服务暂不可用；可继续使用离线邀请链接。"); }
        }
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new IOException("配对服务返回了空响应。");
    }
}
