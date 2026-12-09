using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CampusLink.App;
using CampusLink.Core;
using Windows.Networking;
using Windows.Networking.Sockets;

internal static class NearbySocketProbe
{
    internal static async Task RunAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        using var identity = new NearbyPairingIdentity();
        // RFCOMM and TCP both expose WinRT StreamSocket. Loopback exercises the
        // production Bluetooth stream adapter and TLS handshake without a second radio.
        using var listener = new StreamSocketListener();
        var accepted = new TaskCompletionSource<StreamSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.ConnectionReceived += (_, e) => accepted.TrySetResult(e.Socket);
        var loopback = new HostName("127.0.0.1");
        await listener.BindEndpointAsync(loopback,"").AsTask(token);
        using var outbound = new StreamSocket();
        await outbound.ConnectAsync(loopback,listener.Information.LocalPort).AsTask(token);
        using var inbound = await accepted.Task.WaitAsync(token);

        var accept = NearbyPairingChannel.AcceptStreamAsync(new NearbyBluetooth.RadioStream(inbound),identity,true,token);
        using var join = await NearbyPairingChannel.ConnectStreamAsync(new NearbyBluetooth.RadioStream(outbound),identity.Tag,true,token);
        using var host = await accept;
        if (host.Code != join.Code) throw new IOException("Nearby Bluetooth codes did not match.");

        var confirmHost = host.ConfirmAsync((_,_) => Task.FromResult(true),token);
        var confirmJoin = join.ConfirmAsync((_,_) => Task.FromResult(true),token);
        if (!await confirmHost || !await confirmJoin) throw new IOException("Nearby Bluetooth confirmation failed.");
        Console.WriteLine("PASS WinRT StreamSocket carries the Bluetooth TLS handshake and both code confirmations");
    }
}
