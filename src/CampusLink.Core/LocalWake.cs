using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CampusLink.Core;

public static class LocalWake
{
    public static bool TryMac(string text,out byte[] address)
    {
        string hex=text.Trim().Replace(":", "",StringComparison.Ordinal).Replace("-", "",StringComparison.Ordinal);
        address=[];
        if (hex.Length!=12 || !hex.All(Uri.IsHexDigit)) return false;
        var candidate=Convert.FromHexString(hex);
        if ((candidate[0]&1)!=0 || candidate.All(b=>b==0)) return false;
        address=candidate;
        return true;
    }

    internal static byte[] Packet(byte[] address)
    {
        var bytes=new byte[102];
        bytes.AsSpan(0,6).Fill(0xff);
        for (int i=6;i<bytes.Length;i+=6) address.CopyTo(bytes,i);
        return bytes;
    }

    internal static IPAddress Broadcast(IPAddress address,IPAddress mask)
    {
        var value=address.GetAddressBytes();
        var bits=mask.GetAddressBytes();
        return new([..value.Select((part,i)=>(byte)(part|~bits[i]))]);
    }

    /// <summary>Use the saved MAC of the remote adapter only on the corresponding local subnet.</summary>
    public static async Task WakeKnownAsync(IReadOnlyList<DeviceNetwork> networks,CancellationToken ct)
    {
        bool sent=false;
        var tried=new HashSet<(IPAddress Source,string Mac)>();
        foreach (var (binding,_,saved) in OnLocalSubnet(networks))
        {
            ct.ThrowIfCancellationRequested();
            if (!tried.Add((binding.Address,saved.Mac))) continue;
            if (!TryMac(saved.Mac,out var mac)) continue;
            try
            {
                using var socket=new UdpClient(new IPEndPoint(binding.Address,0)) {EnableBroadcast=true};
                await socket.SendAsync(Packet(mac),new IPEndPoint(Broadcast(binding.Address,binding.IPv4Mask),9),ct).ConfigureAwait(false);
                sent=true;
            }
            catch (SocketException) { }
            if (tried.Count>=6) break;
        }
        if (!sent) throw new IOException("无法通过匹配的网卡发送唤醒信号。请接入相同局域网后重试。");
    }

    public static IPAddress? NearbyAddress(IReadOnlyList<DeviceNetwork> networks) =>
        OnLocalSubnet(networks).Select(row=>row.Remote).FirstOrDefault();

    private static IEnumerable<(UnicastIPAddressInformation Binding,IPAddress Remote,DeviceNetwork Saved)> OnLocalSubnet(IReadOnlyList<DeviceNetwork> networks)
    {
        foreach (var binding in NetworkInterface.GetAllNetworkInterfaces()
            .Where(a=>a.OperationalStatus==OperationalStatus.Up &&
                a.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .SelectMany(a=>a.GetIPProperties().UnicastAddresses)
            .Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork && a.PrefixLength is >0 and <31))
            foreach (var saved in networks)
                if (IPAddress.TryParse(saved.Address,out var remote) && SameSubnet(binding.Address,remote,binding.IPv4Mask))
                    yield return (binding,remote,saved);
    }

    internal static bool SameSubnet(IPAddress local,IPAddress remote,IPAddress mask) =>
        remote.AddressFamily==AddressFamily.InterNetwork && !remote.Equals(local) &&
        Broadcast(local,mask).Equals(Broadcast(remote,mask));

    // Do not forward across the Internet or configure the router/firewall.
    public static async Task<int> SendAsync(string mac,CancellationToken ct)
    {
        if (!TryMac(mac,out var address)) throw new FormatException("请输入目标电脑的 6 字节网卡地址（MAC）。");
        var bytes=Packet(address);
        int sent=0;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus!=OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            foreach(var part in adapter.GetIPProperties().UnicastAddresses)
            {
                if (part.Address.AddressFamily!=AddressFamily.InterNetwork || part.PrefixLength is <= 0 or >= 31) continue;
                try
                {
                    using var socket=new UdpClient(new IPEndPoint(part.Address,0)) { EnableBroadcast=true };
                    await socket.SendAsync(bytes,new IPEndPoint(Broadcast(part.Address,part.IPv4Mask),9),ct).ConfigureAwait(false);
                    sent++;
                }
                catch (SocketException) { } // Other active local adapters can still reach the configured target.
                if (sent>=4) return sent;
            }
        }
        if (sent==0) throw new IOException("没有可发送唤醒信号的局域网 IPv4 网卡。");
        return sent;
    }
}
