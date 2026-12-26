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

    public Task ListenAsync(Action<KnownRoutePacket> receive,CancellationToken token) =>
        ListenAsync((packet,_)=>{ receive(packet); return Task.CompletedTask; },token);

    internal async Task ListenAsync(Func<KnownRoutePacket,ReplyPath,Task> receive,CancellationToken token)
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

    private async Task ReadAsync(TcpClient client,Func<KnownRoutePacket,ReplyPath,Task> receive,CancellationToken token)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Budget);
        using (client)
        try
        {
            var stream=client.GetStream();
            if (await ReadPacketAsync(stream,limit.Token).ConfigureAwait(false) is { } packet)
                await receive(packet,new(stream)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or JsonException or OperationCanceledException) { }
        finally { readers.Release(); }
    }

    private static async Task<KnownRoutePacket?> ReadPacketAsync(NetworkStream stream,CancellationToken token)
    {
        var prefix=new byte[4];
        await stream.ReadExactlyAsync(prefix,token).ConfigureAwait(false);
        int size=BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (size is <=0 or >KnownDeviceCrypto.MaxEnvelope) return null;
        var frame=new byte[size];
        await stream.ReadExactlyAsync(frame,token).ConfigureAwait(false);
        var packet=JsonSerializer.Deserialize<KnownRoutePacket>(frame,KnownDeviceCrypto.Json);
        return packet?.IsValid()==true ? packet : null;
    }

    private static byte[]? Frame(KnownRoutePacket packet)
    {
        if (!packet.IsValid()) return null;
        byte[] body=JsonSerializer.SerializeToUtf8Bytes(packet,KnownDeviceCrypto.Json);
        if (body.Length>KnownDeviceCrypto.MaxEnvelope) return null;
        byte[] frame=new byte[4+body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame,body.Length);
        body.CopyTo(frame,4);
        return frame;
    }

    // Keep the return path of the authenticated invitation. The initiator may have
    // changed networks or be behind a firewall that prevents a reverse TCP connection.
    internal sealed class ReplyPath(NetworkStream stream)
    {
        private readonly SemaphoreSlim writer=new(1);
        internal bool Open
        {
            get
            {
                try { return !stream.Socket.Poll(0,SelectMode.SelectRead) || stream.Socket.Available>0; }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return false; }
            }
        }

        internal async Task<bool> SendAsync(KnownRoutePacket packet,CancellationToken token)
        {
            if (Frame(packet) is not { } frame) return false;
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(Budget);
            try
            {
                await writer.WaitAsync(limit.Token).ConfigureAwait(false);
                try { await stream.WriteAsync(frame,limit.Token).ConfigureAwait(false); }
                finally { writer.Release(); }
                return true;
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            { return false; }
        }
    }

    public static Task<bool> SendAsync(KnownDirectRoute route,KnownRoutePacket packet,CancellationToken token) =>
        SendAsync(route,packet,null,token);

    internal static async Task<bool> SendAsync(KnownDirectRoute route,KnownRoutePacket packet,
        Action<KnownRoutePacket>? reply,CancellationToken token)
    {
        if (!route.IsValid() || Frame(packet) is not { } frame) return false;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Budget);
        var sent=await Task.WhenAll(route.Addresses.Distinct().Select(async address=>
        {
            var ip=IPAddress.Parse(address);
            var client=new TcpClient(ip.AddressFamily);
            bool reading=false;
            try
            {
                await client.ConnectAsync(ip,route.Port,limit.Token).ConfigureAwait(false);
                await client.GetStream().WriteAsync(frame,limit.Token).ConfigureAwait(false);
                if (reply is not null)
                {
                    reading=true;
                    _=ReadRepliesAsync(client,packet,reply,token);
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { return false; }
            finally { if (!reading) client.Dispose(); }
        })).ConfigureAwait(false);
        return sent.Any(success=>success);
    }

    private static async Task ReadRepliesAsync(TcpClient client,KnownRoutePacket request,Action<KnownRoutePacket> reply,
        CancellationToken token)
    {
        using (client)
        try
        {
            // The dial lifetime covers consent too. No forwarding or unrelated envelopes on this stream.
            var stream=client.GetStream();
            for (int i=0;i<3;i++)
            {
                var packet=await ReadPacketAsync(stream,token).ConfigureAwait(false);
                if (packet is null || packet.To!=request.Envelope.From || packet.Envelope.From!=request.To) break;
                reply(packet);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or JsonException or OperationCanceledException) { }
    }

    public void Dispose()=>listener.Stop();
}
