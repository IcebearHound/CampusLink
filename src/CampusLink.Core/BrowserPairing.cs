using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CampusLink.Core;

public sealed record BrowserPairTicket(string Code, string Key, long Expires);
public sealed record BrowserPairStatus(string Phase, string? Name, string? Sdp);
public sealed class BrowserCodeNotFound(string message) : IOException(message);

public sealed class BrowserPairing(Uri origin)
{
    public const string DefaultService = "https://campuslink-pairing.campuslink-pairing.workers.dev";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) {
        Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 32768
    };
    public Task<BrowserPairTicket> CreateAsync(string name, string sdp, CancellationToken token) =>
        Post<BrowserPairTicket>("create",new {name,sdp},token);
    public Task<BrowserPairTicket> JoinAsync(string name, string code, CancellationToken token) =>
        Post<BrowserPairTicket>("join",new {name,code},token);

    public async Task<(BrowserPairTicket? Ticket, Device? Legacy)> MatchCodeAsync(string name,string code,
        Func<CancellationToken,Task<Device>>? legacyMatcher,CancellationToken token)
    {
        try { return (await JoinAsync(name,code,token).ConfigureAwait(false),null); }
        // An explicit universal link has no fallback. A claimed room, refusal or
        // service failure must never try a second device using the same digits.
        catch (BrowserCodeNotFound) when (legacyMatcher is not null)
        {
            return (null,await legacyMatcher(token).ConfigureAwait(false));
        }
    }
    public Task<BrowserPairStatus> StatusAsync(BrowserPairTicket ticket,CancellationToken token) =>
        Post<BrowserPairStatus>("status",new {ticket.Code,ticket.Key},token);
    public Task<BrowserPairStatus> DecideAsync(BrowserPairTicket ticket,bool allow,CancellationToken token) =>
        Call("decide",new {ticket.Code,ticket.Key,allow},token);
    public Task<BrowserPairStatus> AnswerAsync(BrowserPairTicket ticket,string sdp,CancellationToken token) =>
        Call("answer",new {ticket.Code,ticket.Key,sdp},token);
    public Task<BrowserPairStatus> CancelAsync(BrowserPairTicket ticket,CancellationToken token) =>
        Call("cancel",new {ticket.Code,ticket.Key},token);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private Task<BrowserPairStatus> Call(string path,object body,CancellationToken token) => Post<BrowserPairStatus>(path,body,token);
    private async Task<T> Post<T>(string path,object body,CancellationToken token)
    {
        using var result = await Client.PostAsJsonAsync(new Uri(origin,"/api/web/"+path),body,Options,token).ConfigureAwait(false);
        var json = await result.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (!result.IsSuccessStatusCode)
        {
            string? reason = null;
            try { using var doc = JsonDocument.Parse(json); if (doc.RootElement.TryGetProperty("error",out var prop)) reason=prop.GetString(); }
            catch (JsonException) { }
            if (path == "join" && result.StatusCode == HttpStatusCode.NotFound)
                throw new BrowserCodeNotFound(reason ?? "配对码已过期或不存在。");
            throw new IOException(reason ?? "配对服务暂不可用，可以改用离线邀请。");
        }
        return JsonSerializer.Deserialize<T>(json,Options) ?? throw new IOException("网页配对服务返回了空结果。");
    }
}

public sealed record BrowserInvitation([property: JsonPropertyName("v")] int Version, string Type,
    Guid Id, string Name, long Expires, string Sdp)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public string Link() => WebInvitationLink.Workspace + "#invite=" + Uri.EscapeDataString(JsonSerializer.Serialize(this,Json));

    public static BrowserInvitation Parse(Uri uri)
    {
        if (!uri.Fragment.StartsWith("#invite=",StringComparison.Ordinal)) throw new FormatException("需要一条手动邀请或应答链接。");
        try
        {
            var v = JsonSerializer.Deserialize<BrowserInvitation>(Uri.UnescapeDataString(uri.Fragment[8..]),Json);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (v is { Version:1, Type:"offer" or "answer", Name.Length:>0 and <=48 } &&
                v.Id != Guid.Empty && v.Expires >= now && v.Expires <= now + 600000 &&
                v.Name == NameFor(v.Name) && WebInvitationLink.IsDataDescription(v.Sdp)) return v;
        }
        catch (JsonException) { }
        throw new FormatException("邀请无效或已过期，请重新发送。");
    }

    public static string NameFor(string value)
    {
        var name = Regex.Replace(value,@"[\p{Cc}\p{Cf}]","").Trim();
        return name.Length > 48 ? name[..48] : name.Length == 0 ? "Windows 设备" : name;
    }
}
