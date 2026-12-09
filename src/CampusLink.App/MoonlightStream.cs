using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace CampusLink.App;

internal readonly record struct SunshineTarget(string Host,int Port)
{
    internal const int DefaultPort=47989;

    internal static bool TryParse(string input,out SunshineTarget target)
    {
        target=default;
        string host=input.Trim();
        if (host.Length is 0 or >261) return false;
        int port=DefaultPort;
        if (host.StartsWith('['))
        {
            int close=host.IndexOf(']');
            if (close<0 || !TryIpv6(host[1..close],out var literal)) return false;
            if (host.Length>close+1 && (host[close+1]!=':' || !TryPort(host[(close+2)..],out port))) return false;
            target=new(literal.ToString(),port);
            return true;
        }
        if (TryIpv6(host,out var ipv6))
        {
            target=new(ipv6.ToString(),port);
            return true;
        }
        int colon=host.IndexOf(':');
        if (colon>=0)
        {
            if (!TryPort(host[(colon+1)..],out port)) return false;
            host=host[..colon];
        }
        string[] labels=host.TrimEnd('.').Split('.');
        if (host.Length>253 || host.EndsWith("..",StringComparison.Ordinal) || labels.Length<2 ||
            labels[^1].All(char.IsAsciiDigit) || labels.Any(label=>label.Length is 0 or >63 ||
                !char.IsAsciiLetterOrDigit(label[0]) || !char.IsAsciiLetterOrDigit(label[^1]) ||
                label.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='-'))) return false;
        target=new(host.ToLowerInvariant(),port);
        return true;
    }

    internal async Task<IPAddress?> ResolveAsync(CancellationToken token)
    {
        if (TryIpv6(Host,out var literal)) return literal;
        try
        {
            return (await Dns.GetHostAddressesAsync(Host,AddressFamily.InterNetworkV6,token))
                .FirstOrDefault(UsableIpv6);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        { return null; }
    }

    internal async Task CheckControlPortAsync(IPAddress address,CancellationToken token)
    {
        using var socket=new Socket(AddressFamily.InterNetworkV6,SocketType.Stream,ProtocolType.Tcp);
        await socket.ConnectAsync(address,Port,token);
    }

    internal string MoonlightAddress(IPAddress address) => FormattableString.Invariant($"[{address}]:{Port}");

    private static bool TryPort(string value,out int port) =>
        int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out port) && port is >=1029 and <=65514;

    private static bool TryIpv6(string value,out IPAddress address)
    {
        address=IPAddress.IPv6None;
        if (value.Contains('%') || !IPAddress.TryParse(value,out var ip) || !UsableIpv6(ip)) return false;
        address=ip;
        return true;
    }

    private static bool UsableIpv6(IPAddress ip) =>
        ip.AddressFamily==AddressFamily.InterNetworkV6 && ip.ScopeId==0 && !ip.IsIPv4MappedToIPv6 &&
        !ip.IsIPv6LinkLocal && !ip.IsIPv6Multicast &&
        (IPAddress.IsLoopback(ip) || ip.GetAddressBytes().AsSpan(0,12).IndexOfAnyExcept((byte)0)>=0);
}

internal enum MoonlightQuality { Stable, Sharp, Smooth, ClientSettings }

internal static class MoonlightStream
{
    internal static string? FindInstalled() =>
        new[] { Environment.SpecialFolder.ProgramFiles,Environment.SpecialFolder.ProgramFilesX86 }
            .Select(folder=>Environment.GetFolderPath(folder))
            .Where(folder=>folder.Length>0)
            .Select(folder=>Path.Combine(folder,"Moonlight Game Streaming","Moonlight.exe"))
            .FirstOrDefault(File.Exists);

    internal static ProcessStartInfo Command(string executable,string address,bool pair,MoonlightQuality quality,bool statistics)
    {
        var start=new ProcessStartInfo(executable) { UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(executable)! };
        start.ArgumentList.Add(pair ? "pair" : "stream");
        if (!pair)
        {
            string[] settings=quality switch
            {
                MoonlightQuality.Stable=>["--1080","--fps","60","--bitrate","15000"],
                MoonlightQuality.Sharp=>["--1440","--fps","60","--bitrate","30000"],
                MoonlightQuality.Smooth=>["--1440","--fps","120","--bitrate","50000"],
                _=>[]
            };
            foreach (string setting in settings) start.ArgumentList.Add(setting);
            if (settings.Length>0)
                foreach (string setting in new[] { "--video-codec","auto","--video-decoder","hardware",
                    "--vsync","--frame-pacing","--no-hdr","--no-yuv444" }) start.ArgumentList.Add(setting);
            start.ArgumentList.Add("--absolute-mouse");
            start.ArgumentList.Add("--no-quit-after");
            start.ArgumentList.Add(statistics ? "--performance-overlay" : "--no-performance-overlay");
        }
        start.ArgumentList.Add(address);
        if (!pair) start.ArgumentList.Add("Desktop");
        return start;
    }
}
