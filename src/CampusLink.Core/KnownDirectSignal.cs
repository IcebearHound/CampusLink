using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace CampusLink.Core;

// Only bounded encrypted signaling envelopes travel here, never files or remote input.
public sealed class KnownDirectSignal : IDisposable
{
    private readonly TcpListener listener;
    private static readonly TimeSpan Budget=TimeSpan.FromSeconds(3);
    private readonly SemaphoreSlim readers=new(8);
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public KnownDirectSignal(int port, IPAddress? bind=null)
    {
        listener=new(bind ?? (Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any),port);
        listener.ExclusiveAddressUse=true;
        if (bind is null && Socket.OSSupportsIPv6) listener.Server.DualMode=true;
        try { listener.Start(8); }
        catch { listener.Stop(); throw; }
    }

    public async Task ListenAsync(Action<KnownRoutePacket> receive,CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client=await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                if (!readers.Wait(0)) { client.Dispose(); continue; }
                _=ReadAsync(client,receive,token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
    }

    private async Task ReadAsync(TcpClient client,Action<KnownRoutePacket> receive,CancellationToken token)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Budget);
        using (client)
        try
        {
            var stream=client.GetStream();
            var prefix=new byte[4];
            await stream.ReadExactlyAsync(prefix,limit.Token).ConfigureAwait(false);
            int size=BinaryPrimitives.ReadInt32BigEndian(prefix);
            if (size is <=0 or >KnownDeviceCrypto.MaxEnvelope) return;
            var frame=new byte[size];
            await stream.ReadExactlyAsync(frame,limit.Token).ConfigureAwait(false);
            if (JsonSerializer.Deserialize<KnownRoutePacket>(frame,KnownDeviceCrypto.Json) is { } packet && packet.IsValid())
                receive(packet);
        }
        catch (Exception ex) when (ex is IOException or SocketException or JsonException or OperationCanceledException) { }
        finally { readers.Release(); }
    }

    public static async Task<bool> SendAsync(KnownDirectRoute route,KnownRoutePacket packet,CancellationToken token)
    {
        if (!route.IsValid() || !packet.IsValid()) return false;
        byte[] body=JsonSerializer.SerializeToUtf8Bytes(packet,KnownDeviceCrypto.Json);
        if (body.Length>KnownDeviceCrypto.MaxEnvelope) return false;
        byte[] frame=new byte[4+body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame,body.Length);
        body.CopyTo(frame,4);
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Budget);
        var sent=await Task.WhenAll(route.Addresses.Distinct().Select(async address=>
        {
            var ip=IPAddress.Parse(address);
            using var client=new TcpClient(ip.AddressFamily);
            try
            {
                await client.ConnectAsync(ip,route.Port,limit.Token).ConfigureAwait(false);
                await client.GetStream().WriteAsync(frame,limit.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { return false; }
        })).ConfigureAwait(false);
        return sent.Any(success=>success);
    }

    public void Dispose()=>listener.Stop();
}
