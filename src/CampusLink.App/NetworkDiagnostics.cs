using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed record NetworkCheckResult(Ipv6Issue Issue, bool CloudReachable, IReadOnlyList<Ipv6Adapter> Adapters)
{
    internal bool Ipv6Reachable => Issue == Ipv6Issue.None;
}

internal sealed class NetworkDiagnostics
{
    // IPv6-only TCP; include campus destinations and a numeric fallback in case DNS is unavailable.
    private static readonly string[] Targets = ["mirrors6.tuna.tsinghua.edu.cn", "ipv6.mirrors.ustc.edu.cn", "2620:fe::fe"];
    private static readonly BrowserPairing Online = new(new Uri(BrowserPairing.DefaultService));
    private readonly Ipv6LeaseTracker leases = new();
    private readonly SemaphoreSlim repair = new(1);

    internal async Task<NetworkCheckResult> CheckAsync(CancellationToken token)
    {
        var cloud = Online.CheckServiceAsync(token);
        var direct = CanReachIpv6Async(token);
        var adapters = Task.Run(ReadAdapters, token);
        await Task.WhenAll(cloud, direct, adapters);
        token.ThrowIfCancellationRequested();
        var snapshot = await adapters;
        bool reachable = await direct;
        var issue = snapshot is null && !reachable ? Ipv6Issue.InspectionFailed :
            Ipv6Assessment.Diagnose(reachable, Socket.OSSupportsIPv6, snapshot ?? [],
                leases.Observe(snapshot ?? [], DateTimeOffset.UtcNow));
        return new(issue, await cloud, snapshot ?? []);
    }

    private static async Task<bool> CanReachIpv6Async(CancellationToken token)
    {
        if (!Socket.OSSupportsIPv6) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var pending = Targets.Select(host => ProbeAsync(host, timeout.Token)).ToList();
        while (pending.Count != 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            if (!await done.ConfigureAwait(false)) continue;
            await timeout.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(pending).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    private static async Task<bool> ProbeAsync(string host, CancellationToken token)
    {
        try
        {
            var addresses = IPAddress.TryParse(host, out var address) ? [address] :
                await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetworkV6, token).ConfigureAwait(false);
            addresses = addresses.Where(x => x.AddressFamily == AddressFamily.InterNetworkV6 && !x.IsIPv4MappedToIPv6 &&
                (x.GetAddressBytes()[0] & 0xE0) == 0x20).ToArray();
            if (addresses.Length == 0) return false;
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            socket.DualMode = false;
            await socket.ConnectAsync(addresses, 443, token).ConfigureAwait(false);
            return true;
        }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }

    private static Ipv6Adapter[]? ReadAdapters()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(nic =>
                {
                    var ip = nic.GetIPProperties();
                    return new Ipv6Adapter(nic.Id, nic.Name, nic.Supports(NetworkInterfaceComponent.IPv6),
                        ip.GatewayAddresses.Any(x => x.Address.AddressFamily == AddressFamily.InterNetworkV6 && !x.Address.Equals(IPAddress.IPv6Any)),
                        ip.UnicastAddresses.Where(x => x.Address.AddressFamily == AddressFamily.InterNetworkV6)
                            .Select(x => new Ipv6AddressState(x.Address, x.DuplicateAddressDetectionState,
                                x.PrefixOrigin == PrefixOrigin.Dhcp || x.SuffixOrigin == SuffixOrigin.OriginDhcp,
                                x.AddressPreferredLifetime, x.AddressValidLifetime)).ToArray());
                }).ToArray();
        }
        catch (NetworkInformationException) { return null; }
    }

    internal async Task<string> RenewAsync(Ipv6Adapter selected)
    {
        if (!await repair.WaitAsync(0)) return "另一次续租仍在进行，请稍后重查。";
        try
        {
            var current = await Task.Run(ReadAdapters);
            if (current?.FirstOrDefault(x => x.Id == selected.Id && x.Name == selected.Name) is not { CanRenew: true } adapter)
                return "此网卡已断开或已更名，请重新检测。";
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"))
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                ArgumentList = { "/renew6", adapter.Name }
            });
            if (process is null) return "未能启动 Windows 续租。";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                return process.ExitCode == 0 ? "Windows 已完成续租请求。" : "续租未成功。若网络通过路由器自动分配地址，请重连网络后复查。";
            }
            catch (OperationCanceledException) { return "等待 Windows 续租超时。请稍后手动复查。"; }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return "已取消 Windows 授权，未续租。"; }
        catch (Win32Exception) { return "无法启动 Windows 续租。请在 Windows 设置中检查网络连接。"; }
        finally { repair.Release(); }
    }

    internal static bool OpenSettings(bool proxy)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = proxy ? "ms-settings:network-proxy" : "ms-settings:network-status",
                UseShellExecute = true
            });
            return true;
        }
        catch (Win32Exception) { return false; }
    }
}
