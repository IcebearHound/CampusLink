using System.Net;
using System.Net.Sockets;

namespace CampusLink.Core;

internal static class NearbyBluetoothSession
{
    internal sealed record Preference(string Name, bool PreferLan, string[]? IPv4 = null);
    internal sealed record Transfer(string PeerName, bool Bluetooth);
    internal sealed record NetworkPath(string? Sdp);
    private sealed record Ready(bool Lan);

    internal static async Task<Preference> ExchangePreferenceAsync(NearbyPairingChannel link, Preference local, CancellationToken token)
    {
        var peer = await link.ExchangeMessageAsync(local,token).ConfigureAwait(false);
        return peer with { Name = BrowserInvitation.NameFor(peer.Name) };
    }

    internal static async Task<Transfer> NegotiateAsync(NearbyPairingChannel link, bool host, Func<BrowserRtc> rtc,
        IReadOnlyList<NearbySubnet> networks, Preference local, CancellationToken token)
    {
        var peer = await ExchangePreferenceAsync(link,local,token).ConfigureAwait(false);
        if (local.PreferLan != peer.PreferLan)
            throw new IOException("两端选了不同的传输方式。请重新配对，在两端同时勾选或取消「仅用蓝牙传文件」。若有一端还用 1.8.8，请先更新。");
        if (!local.PreferLan) return new(peer.Name,true);
        if (!await TryLanAsync(link,host,rtc,networks,peer,token).ConfigureAwait(false))
            throw new IOException("未建立 IP 直连。请确认两端 IPv6 或局域网可互通。若只传文件，重新配对时请两端都勾选「仅用蓝牙传文件」。");
        return new(peer.Name,false);
    }

    private static async Task<bool> TryLanAsync(NearbyPairingChannel link, bool host, Func<BrowserRtc> rtc,
        IReadOnlyList<NearbySubnet> networks, Preference peerPreference, CancellationToken token)
    {
        var peerAddresses=(peerPreference.IPv4 ?? []).Take(32).Select(s=>IPAddress.TryParse(s,out var ip) ? ip : null)
            .OfType<IPAddress>().ToArray();
        bool LocalSubnetAddress(IPAddress ip) => networks.Any(n=>n.Local.Equals(ip) && peerAddresses.Any(n.ContainsPeer));
        bool PeerSubnetAddress(IPAddress ip) => peerAddresses.Contains(ip) && networks.Any(n=>n.ContainsPeer(ip));
        bool candidates;
        if (host)
        {
            var offer = await LocalAsync(true).ConfigureAwait(false);
            await link.SendMessageAsync(new NetworkPath(offer),token).ConfigureAwait(false);
            var answer = await link.ReceiveMessageAsync<NetworkPath>(token).ConfigureAwait(false);
            candidates = offer is not null && SetRemote(answer.Sdp,false);
        }
        else
        {
            var offer = await link.ReceiveMessageAsync<NetworkPath>(token).ConfigureAwait(false);
            var answer = SetRemote(offer.Sdp,true) ? await LocalAsync(false).ConfigureAwait(false) : null;
            await link.SendMessageAsync(new NetworkPath(answer),token).ConfigureAwait(false);
            candidates = answer is not null;
        }
        bool open = false;
        if (candidates)
        {
            try
            {
                await rtc().WaitOpenAsync(token,TimeSpan.FromSeconds(7)).ConfigureAwait(false);
                var pair = rtc().SelectedAddresses();
                open = pair.Local is { } local && pair.Remote is { } remote &&
                    (IsDirectAddress(local) && IsDirectAddress(remote) ||
                    networks.Any(n=>n.Local.Equals(local) && n.ContainsPeer(remote)) && peerAddresses.Contains(remote));
            }
            catch (IOException) { /* Both sides report failure before closing the pairing channel. */ }
        }

        // Both peers must commit to the same transport. A local ICE success alone cannot cut over.
        var peer = await link.ExchangeMessageAsync(new Ready(open),token).ConfigureAwait(false);
        return open && peer.Lan;

        async Task<string?> LocalAsync(bool offer)
        {
            try { return LocalCandidates(await rtc().LocalDescriptionAsync(offer,token).ConfigureAwait(false),LocalSubnetAddress); }
            catch (Exception ex) when (WebRtcUnavailable(ex)) { return null; }
        }

        bool SetRemote(string? sdp,bool offer)
        {
            if (sdp is null || !WebInvitationLink.IsDataDescription(sdp) || LocalCandidates(sdp,PeerSubnetAddress) is not { } local) return false;
            try { rtc().RemoteDescription(local,offer); return true; }
            catch (Exception ex) when (WebRtcUnavailable(ex)) { return false; }
        }
    }

    private static bool WebRtcUnavailable(Exception ex) => ex is IOException or FormatException or DllNotFoundException or BadImageFormatException;

    // Bluetooth authenticates the peer without IP. Let ICE check IPv6 host routes across
    // subnets, while keeping the existing IPv4 restrictions and excluding STUN/TURN.
    internal static string? LocalCandidates(string sdp,Func<IPAddress,bool>? sharedSubnet=null)
    {
        var lines = sdp.Split('\n');
        bool any = false;
        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            if (line.StartsWith("a=candidate:",StringComparison.Ordinal))
            {
                var parts = line.TrimEnd('\r').Split(' ',StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 8 || parts[6] != "typ" || parts[7] != "host" ||
                    !IPAddress.TryParse(parts[4],out var address) ||
                    !IsDirectAddress(address) && sharedSubnet?.Invoke(address)!=true) continue;
                any = true;
            }
            kept.Add(line);
        }
        return any ? string.Join('\n',kept) : null;
    }

    private static bool IsDirectAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork ? bytes[0] switch
        {
            10 => true,
            100 => bytes[1] is >= 64 and <= 127,
            169 => bytes[1] == 254,
            172 => bytes[1] is >= 16 and <= 31,
            192 => bytes[1] == 168,
            _ => false
        } : address.IsIPv6LinkLocal || address.ScopeId==0 &&
            ((bytes[0] & 0xfe) == 0xfc || (bytes[0] & 0xe0) == 0x20);
    }
}
