using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace CampusLink.Core;

public sealed record MeshTicket(string Code, string Id, string Key, bool Owner, long InviteUntil);
public sealed record MeshMember(string Id, string Name, string? Offer = null, string? Answer = null);
public sealed record MeshInvite(string InviteCode, int Revision);
public sealed record MeshSnapshot(int Revision, string State, bool Inviting, MeshMember[] Pending, MeshMember[] Peers,
    string? InviteCode = null, string? FirstJoinedName = null);
public sealed class MeshRequestException(HttpStatusCode status, string message) : IOException(message)
{
    public HttpStatusCode Status { get; } = status;
}

public sealed class MeshPairing(Uri origin)
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) {
        Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 128 * 1024
    };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<MeshTicket> StartAsync(string name, string? code, CancellationToken ct, string[]? joined = null) =>
        code is null ? Post<MeshTicket>("create",new {name},ct) : Post<MeshTicket>("join",new {name,code,joined},ct);
    public Task<MeshSnapshot> StatusAsync(MeshTicket t,int after,CancellationToken ct) =>
        Post<MeshSnapshot>("status",new {t.Code,t.Id,t.Key,after},ct);
    public Task DecideAsync(MeshTicket t,string peer,bool allow,CancellationToken ct) =>
        Post<JsonElement>("decide",new {t.Code,t.Id,t.Key,peer,allow},ct);
    public Task SignalAsync(MeshTicket t,string peer,string type,string sdp,CancellationToken ct) =>
        Post<JsonElement>("signal",new {t.Code,t.Id,t.Key,peer,type,sdp},ct);
    public Task LeaveAsync(MeshTicket t,CancellationToken ct) =>
        Post<JsonElement>("leave",new {t.Code,t.Id,t.Key},ct);
    public Task<MeshInvite> RenewInviteAsync(MeshTicket t,CancellationToken ct) =>
        Post<MeshInvite>("invite",new {t.Code,t.Id,t.Key},ct);

    public async Task ConnectPeerAsync(MeshTicket ticket,string peer,BrowserRtc rtc,string? offer,Task<string> answer,CancellationToken ct)
    {
        bool dial=string.CompareOrdinal(ticket.Id,peer)<0;
        if (!dial) rtc.RemoteDescription(offer ?? throw new IOException("未收到设备的直连邀请。"),true);
        var local=await rtc.LocalDescriptionAsync(dial,ct).ConfigureAwait(false);
        await SignalAsync(ticket,peer,dial ? "offer" : "answer",local,ct).ConfigureAwait(false);
        if (dial) rtc.RemoteDescription(await answer.WaitAsync(ct).ConfigureAwait(false),false);
    }

    private async Task<T> Post<T>(string action,object body,CancellationToken ct)
    {
        using var result=await Client.PostAsJsonAsync(new Uri(origin,"/api/web/mesh"+action),body,Json,ct).ConfigureAwait(false);
        var json=await result.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!result.IsSuccessStatusCode)
        {
            string? reason=null;
            try { using var doc=JsonDocument.Parse(json); if (doc.RootElement.TryGetProperty("error",out var p)) reason=p.GetString(); }
            catch (JsonException) { }
            throw new MeshRequestException(result.StatusCode,reason ?? "房间信令服务暂不可用。");
        }
        return JsonSerializer.Deserialize<T>(json,Json) ?? throw new IOException("房间信令服务没有返回结果。");
    }
}
