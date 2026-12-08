using System.Buffers.Text;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CampusLink.Core;

public sealed record BrowserPairTicket(string Code, string Key, long Expires, int? Revision = null);
public sealed record BrowserPairStatus(string Phase, string? Name, string? Sdp, int? Revision = null);
public sealed class BrowserCodeNotFound(string message) : IOException(message);

public sealed class BrowserPairing(Uri origin)
{
    public const string DefaultService = "https://campuslink-pairing.campuslink-pairing.workers.dev";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) {
        Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 32768
    };
    public async Task<bool> CheckServiceAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var response = await Client.GetAsync(new Uri(origin, "/api/health"), timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("product", out var product) && product.ValueKind == JsonValueKind.String &&
                product.GetString() == "CampusLink" && json.RootElement.TryGetProperty("protocol", out var protocol) &&
                protocol.ValueKind == JsonValueKind.Number && protocol.TryGetInt32(out int version) && version == 1;
        }
        catch (HttpRequestException) { return false; }
        catch (JsonException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    public Task<BrowserPairTicket> CreateAsync(string name, string sdp, CancellationToken token) =>
        Post<BrowserPairTicket>("create",new {name,sdp},token);
    public Task<BrowserPairTicket> ReserveAsync(string name,CancellationToken token) =>
        Post<BrowserPairTicket>("create",new {name},token);
    public Task<BrowserPairTicket> JoinAsync(string name, string code, CancellationToken token) =>
        Post<BrowserPairTicket>("join",new {name,code},token);

    public Task<BrowserPairStatus> StatusAsync(BrowserPairTicket ticket,CancellationToken token) =>
        Post<BrowserPairStatus>("status",new {ticket.Code,ticket.Key},token);
    public Task<BrowserPairStatus> StatusAsync(BrowserPairTicket ticket,int after,CancellationToken token) =>
        Post<BrowserPairStatus>("status",new {ticket.Code,ticket.Key,after},token);
    public Task<BrowserPairStatus> DecideAsync(BrowserPairTicket ticket,bool allow,CancellationToken token) =>
        Call("decide",new {ticket.Code,ticket.Key,allow},token);
    public Task<BrowserPairStatus> ApproveAsync(BrowserPairTicket ticket,string sdp,CancellationToken token) =>
        Call("decide",new {ticket.Code,ticket.Key,allow=true,sdp},token);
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OfflineAnswerRoute? Direct { get; init; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    internal const int MaxJsonBytes = 48_000;

    public string Link(bool compatible = false)
    {
        var json = JsonSerializer.Serialize(compatible ? this with { Direct = null } : this, Json);
        var plain = "#invite=" + Uri.EscapeDataString(json);
        if (compatible || Encoding.UTF8.GetByteCount(json) > MaxJsonBytes)
            return WebInvitationLink.Workspace + plain;
        using var packed = new MemoryStream();
        using (var zip = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
            zip.Write(Encoding.UTF8.GetBytes(json));
        var compact = WebInvitationLink.PackedPrefix + Base64Url.EncodeToString(packed.GetBuffer().AsSpan(0, (int)packed.Length));
        return WebInvitationLink.Workspace + (compact.Length < plain.Length ? compact : plain);
    }

    public static BrowserInvitation Parse(Uri uri)
    {
        var fragment = uri.Fragment;
        if (!fragment.StartsWith("#invite=",StringComparison.Ordinal) || fragment.Length > WebInvitationLink.MaxInviteFragment)
            throw new FormatException("需要一条有效的手动邀请或应答链接。");
        try
        {
            var v = fragment.StartsWith(WebInvitationLink.PackedPrefix,StringComparison.Ordinal)
                ? Unpack(fragment)
                : JsonSerializer.Deserialize<BrowserInvitation>(Uri.UnescapeDataString(fragment[8..]),Json);
            if (Valid(v)) return v!;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException) { }
        throw new FormatException("邀请无效或已过期，请重新发送。");
    }

    private static BrowserInvitation? Unpack(string fragment)
    {
        if (!WebInvitationLink.IsPacked(fragment)) return null;
        using var input = new MemoryStream(Base64Url.DecodeFromChars(fragment.AsSpan(WebInvitationLink.PackedPrefix.Length)));
        using var zip = new ZLibStream(input, CompressionMode.Decompress);
        var decoded = new byte[MaxJsonBytes + 1];
        var bytes = zip.ReadAtLeast(decoded, decoded.Length, false);
        return bytes < decoded.Length ? JsonSerializer.Deserialize<BrowserInvitation>(decoded.AsSpan(0, bytes), Json) : null;
    }

    internal byte[] AnswerPayload() => JsonSerializer.SerializeToUtf8Bytes(this with { Direct = null }, Json);

    internal static BrowserInvitation? ReadAnswer(ReadOnlySpan<byte> payload)
    {
        var answer = JsonSerializer.Deserialize<BrowserInvitation>(payload, Json);
        return Valid(answer) && answer is { Type: "answer", Direct: null } ? answer : null;
    }

    private static bool Valid(BrowserInvitation? invite)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return invite is { Version: 1, Type: "offer" or "answer", Name.Length: > 0 and <= 48 } &&
            invite.Id != Guid.Empty && invite.Expires >= now && invite.Expires <= now + 600000 &&
            invite.Name == NameFor(invite.Name) && WebInvitationLink.IsDataDescription(invite.Sdp);
    }

    public static string NameFor(string value)
    {
        var name = Regex.Replace(value,@"[\p{Cc}\p{Cf}]","").Trim();
        return name.Length > 48 ? name[..48] : name.Length == 0 ? "Windows 设备" : name;
    }
}
