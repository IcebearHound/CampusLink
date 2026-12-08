using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CampusLink.Core;

public sealed record Ipv6AddressState(IPAddress Address, DuplicateAddressDetectionState State,
    bool Dhcp, long PreferredSeconds, long ValidSeconds)
{
    public bool Global => Address.AddressFamily == AddressFamily.InterNetworkV6 && (Address.GetAddressBytes()[0] & 0xE0) == 0x20;
    public bool Expired => ValidSeconds == 0 || State == DuplicateAddressDetectionState.Invalid;
    public bool Deprecated => PreferredSeconds == 0 || State == DuplicateAddressDetectionState.Deprecated;
    public bool Preferred => !Expired && !Deprecated && State == DuplicateAddressDetectionState.Preferred;
}

public sealed record Ipv6Adapter(string Id, string Name, bool Enabled, bool Gateway, IReadOnlyList<Ipv6AddressState> Addresses)
{
    // ipconfig accepts wildcards in adapter names; never let a targeted renewal match another interface.
    public bool CanRenew => Enabled && !string.IsNullOrWhiteSpace(Name) && Name[0] is not ('/' or '-') &&
        !Name.Any(c => c is '*' or '?' or '"' || char.IsControl(c) || c == '\\');
}

public enum Ipv6Issue { None, StackUnavailable, Disconnected, Disabled, Duplicate, Tentative, DhcpExpired, DhcpDeprecated, AddressExpired, NoGlobalAddress, NoGateway, RouteUnreachable, InspectionFailed }

public static class Ipv6Assessment
{
    public static Ipv6Issue Diagnose(bool reachable, bool supported, IReadOnlyList<Ipv6Adapter> adapters,
        IReadOnlySet<string> elapsedLeases)
    {
        if (reachable) return Ipv6Issue.None;
        if (!supported) return Ipv6Issue.StackUnavailable;
        if (adapters.Count == 0) return Ipv6Issue.Disconnected;
        var enabled = adapters.Where(x => x.Enabled).ToArray();
        if (enabled.Length == 0) return Ipv6Issue.Disabled;
        var addresses = enabled.SelectMany(x => x.Addresses).Where(x => x.Global).ToArray();
        if (addresses.Any(x => x.Preferred))
            return enabled.Any(x => x.Gateway && x.Addresses.Any(a => a.Global && a.Preferred))
                ? Ipv6Issue.RouteUnreachable : Ipv6Issue.NoGateway;
        if (addresses.Any(x => x.State == DuplicateAddressDetectionState.Duplicate)) return Ipv6Issue.Duplicate;
        if (addresses.Any(x => x.State == DuplicateAddressDetectionState.Tentative)) return Ipv6Issue.Tentative;
        if (addresses.Any(x => x.Dhcp && x.Expired) || enabled.Any(x => elapsedLeases.Contains(x.Id))) return Ipv6Issue.DhcpExpired;
        if (addresses.Any(x => x.Dhcp && x.Deprecated)) return Ipv6Issue.DhcpDeprecated;
        if (addresses.Any(x => x.Expired || x.Deprecated)) return Ipv6Issue.AddressExpired;
        return Ipv6Issue.NoGlobalAddress;
    }
}

/// <summary>Retains finite DHCPv6 lifetimes returned by Windows across rechecks in this process.</summary>
public sealed class Ipv6LeaseTracker
{
    private readonly Dictionary<string, DateTimeOffset> deadlines = new();

    public IReadOnlySet<string> Observe(IReadOnlyList<Ipv6Adapter> adapters, DateTimeOffset now)
    {
        var elapsed = new HashSet<string>();
        foreach (var adapter in adapters.Where(x => x.Enabled))
        {
            var leases = adapter.Addresses.Where(x => x.Global && x.Dhcp && !x.Expired).ToArray();
            if (leases.Length != 0)
            {
                long longest = leases.Max(x => x.ValidSeconds);
                if (longest >= uint.MaxValue) deadlines.Remove(adapter.Id);
                else deadlines[adapter.Id] = now.AddSeconds(longest);
            }
            else if (deadlines.TryGetValue(adapter.Id, out var deadline) && deadline <= now)
                elapsed.Add(adapter.Id);
        }
        return elapsed;
    }
}
