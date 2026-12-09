using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CampusLink.Core;

/// <summary>Short-lived routing hint; authenticated by comparing the code from the subsequent TLS session.</summary>
public sealed record NearbyBeacon(IPAddress Address, int Port, uint Tag)
{
    public const int PayloadSize = 10;
    public string DeviceNumber => Number(Tag);
    internal static string Number(uint tag) => (tag % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);

    public byte[] Encode()
    {
        var payload = new byte[PayloadSize];
        Address.GetAddressBytes().CopyTo(payload, 0);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4), (ushort)Port);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(6), Tag);
        return payload;
    }

    public static NearbyBeacon? Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != PayloadSize) return null;
        var address = new IPAddress(payload[..4]);
        int port = BinaryPrimitives.ReadUInt16BigEndian(payload[4..]);
        return port >= 1024 && NearbySubnet.IsUnicast(address)
            ? new(address, port, BinaryPrimitives.ReadUInt32BigEndian(payload[6..])) : null;
    }
}

public sealed record NearbySubnet(IPAddress Local, IPAddress Mask)
{
    internal static bool IsUnicast(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] is > 0 and < 224;

    private static uint Bits(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
    internal IPAddress Broadcast
    {
        get
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, Bits(Local) | ~Bits(Mask));
            return new(bytes);
        }
    }

    public bool ContainsPeer(IPAddress address)
    {
        if (!IsUnicast(address) || IPAddress.IsLoopback(address) != IPAddress.IsLoopback(Local) || Local.Equals(address))
            return false;
        uint remote = Bits(address), mask = Bits(Mask), network = Bits(Local) & mask;
        return (remote & mask) == network && (mask >= 0xfffffffe || (remote != network && remote != (network | ~mask)));
    }

    public static NearbySubnet[] Available() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up &&
            n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or
                NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx)
        .Select(n => (n.NetworkInterfaceType, Properties: n.GetIPProperties()))
        // Prefer an active Wi-Fi interface, then an adapter with a gateway over unused virtual LANs.
        .OrderByDescending(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
        .ThenByDescending(n => n.Properties.GatewayAddresses.Any(a => IsUnicast(a.Address)))
        .SelectMany(n => n.Properties.UnicastAddresses)
        .Where(a => IsUnicast(a.Address) && !IPAddress.IsLoopback(a.Address) && a.PrefixLength is > 0 and < 32 &&
            (!OperatingSystem.IsWindows() || a.DuplicateAddressDetectionState is DuplicateAddressDetectionState.Preferred or DuplicateAddressDetectionState.Deprecated))
        .Select(a => new NearbySubnet(a.Address, a.IPv4Mask))
        .DistinctBy(a => a.Local)
        .ToArray();
}

public static class NearbyDiscovery
{
    private static ReadOnlySpan<byte> Header => "CLN1"u8;
    private const int Port = 49272;

    internal static byte[] Datagram(NearbyBeacon beacon) => [.. Header, .. beacon.Encode()];

    internal static NearbyBeacon? ReadDatagram(byte[] packet, IPAddress sender, IReadOnlyList<NearbySubnet> networks) =>
        packet.AsSpan().StartsWith(Header) && NearbyBeacon.Decode(packet.AsSpan(Header.Length)) is { } beacon &&
        beacon.Address.Equals(sender) && networks.Any(n => n.ContainsPeer(sender)) ? beacon : null;

    public static async Task AnnounceAsync(NearbySubnet network, NearbyBeacon beacon, CancellationToken token)
    {
        using var udp = new UdpClient(new IPEndPoint(network.Local, 0)) { EnableBroadcast = true };
        using var interval = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var packet = Datagram(beacon);
        var destination = new IPEndPoint(network.Broadcast, Port);
        do { await udp.SendAsync(packet, destination, token).ConfigureAwait(false); }
        while (await interval.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    public static async Task ScanAsync(IReadOnlyList<NearbySubnet> networks, Action<NearbyBeacon> found, CancellationToken token)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true };
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
        await ReceiveAsync(udp, networks, found, token).ConfigureAwait(false);
    }

    internal static async Task ReceiveAsync(UdpClient udp, IReadOnlyList<NearbySubnet> networks, Action<NearbyBeacon> found,
        CancellationToken token)
    {
        while (true)
        {
            var packet = await udp.ReceiveAsync(token).ConfigureAwait(false);
            if (ReadDatagram(packet.Buffer, packet.RemoteEndPoint.Address, networks) is { } beacon) found(beacon);
        }
    }
}
