using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Text.Json;

namespace CampusLink.Core;

public sealed class KnownDeviceOfflineException() : IOException("对方未在线。请确认对方的 CampusLink 已启动，并可访问配对服务。");

/// <summary>Transports only opaque, authenticated reconnection envelopes.</summary>
public sealed class KnownDeviceRelay(Uri origin,string secret)
{
    private static readonly HttpClient Http=new(new HttpClientHandler {AllowAutoRedirect=false}) {
        Timeout=TimeSpan.FromSeconds(12),MaxResponseContentBufferSize=8192
    };
    private static readonly HttpMessageInvoker WebSocketHttp=new(new SocketsHttpHandler {AllowAutoRedirect=false});
    private volatile TaskCompletionSource ready=Ready();
    private volatile TaskCompletionSource retryNow=Ready();
    private static TaskCompletionSource Ready() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal event Action? RouteAvailable;
    internal bool IsReady => ready.Task.IsCompletedSuccessfully;
    internal void RetryNow() => retryNow.TrySetResult();
    public Task WaitAsync(CancellationToken ct) => ready.Task.WaitAsync(TimeSpan.FromSeconds(12),ct);

    public async Task SendAsync(string destination,string envelope,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,new Uri(origin,"/api/known/send"));
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",secret);
        request.Content=JsonContent.Create(new {to=destination,@sealed=envelope});
        using var response=await Http.SendAsync(request,ct).ConfigureAwait(false);
        if (response.StatusCode==HttpStatusCode.NotFound) throw new KnownDeviceOfflineException();
        if (response.StatusCode==HttpStatusCode.TooManyRequests) throw new IOException("连接请求过多，请稍后再试。");
        if (!response.IsSuccessStatusCode) throw new IOException("历史设备信令暂不可用。也可使用离线配对。");
    }

    public async Task ListenAsync(Action<KnownEnvelope> receive,CancellationToken ct)
    {
        int retry=2;
        while (!ct.IsCancellationRequested)
        {
            using var ws=new ClientWebSocket();
            ws.Options.SetRequestHeader("Authorization","Bearer "+secret);
            ws.Options.KeepAliveInterval=TimeSpan.FromSeconds(45);
            ws.Options.KeepAliveTimeout=TimeSpan.FromSeconds(15);
            void Rebind(object? sender,EventArgs args)
            {
                RetryNow();
                try { ws.Abort(); }
                catch (ObjectDisposedException) { }
                RouteAvailable?.Invoke();
            }
            NetworkChange.NetworkAddressChanged+=Rebind;
            try
            {
                try
                {
                    await SubscribeAsync(ws,ct).ConfigureAwait(false);
                    retry=2;
                    ready.TrySetResult();
                    RouteAvailable?.Invoke();
                    await ReceiveAsync(ws,receive,ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or OperationCanceledException) { }
                finally { if (ready.Task.IsCompletedSuccessfully) ready=Ready(); }
                if (ct.IsCancellationRequested) return;
                // Stay subscribed to network changes during the backoff as well.
                // Expediting a manual retry must never abort a working subscription.
                try
                {
                    await retryNow.Task.WaitAsync(TimeSpan.FromSeconds(retry),ct).ConfigureAwait(false);
                    retry=2;
                }
                catch (TimeoutException) { retry=Math.Min(60,retry*2); }
                catch (OperationCanceledException) { return; }
                retryNow=Ready();
            }
            finally { NetworkChange.NetworkAddressChanged-=Rebind; }
        }
    }

    private async Task SubscribeAsync(ClientWebSocket ws,CancellationToken ct)
    {
        var uri=new UriBuilder(new Uri(origin,"/api/known/socket")) {
            Scheme=origin.Scheme=="https" ? "wss" : "ws",Port=origin.IsDefaultPort ? -1 : origin.Port
        };
        using var connect=CancellationTokenSource.CreateLinkedTokenSource(ct);
        connect.CancelAfter(TimeSpan.FromSeconds(9));
        await ws.ConnectAsync(uri.Uri,WebSocketHttp,connect.Token).ConfigureAwait(false);
    }

    private static async Task ReceiveAsync(ClientWebSocket ws,Action<KnownEnvelope> receive,CancellationToken ct)
    {
        byte[] bytes=new byte[KnownDeviceCrypto.MaxEnvelope];
        int used=0;
        while (!ct.IsCancellationRequested)
        {
            var part=await ws.ReceiveAsync(bytes.AsMemory(used),ct).ConfigureAwait(false);
            if (part.MessageType!=WebSocketMessageType.Text) break;
            used+=part.Count;
            if (part.EndOfMessage)
            {
                try
                {
                    var value=JsonSerializer.Deserialize<KnownEnvelope>(bytes.AsSpan(0,used),KnownDeviceCrypto.Json);
                    if (value is not null && KnownDeviceCrypto.IsAddress(value.From)) receive(value);
                }
                catch (JsonException) { }
                used=0;
            }
            else if (used==bytes.Length) break;
        }
    }
}
