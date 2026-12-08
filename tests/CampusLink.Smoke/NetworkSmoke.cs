using System.Net;
using CampusLink.Core;
using Dad = System.Net.NetworkInformation.DuplicateAddressDetectionState;

internal static class NetworkSmoke
{
    internal static async Task TestRepairAsync()
    {
        static async Task Scenario(string name, Dhcpv6AdapterStatus[] snapshots, Dhcpv6RepairResult expected,
            Dhcpv6Command[] expectedCommands, int[] expectedDelays, Dhcpv6Command? timeoutOn = null)
        {
            var states = new Queue<Dhcpv6AdapterStatus>(snapshots);
            var commands = new List<Dhcpv6Command>();
            var waits = new List<int>();
            var result = await Dhcpv6Recovery.RunAsync(states.Dequeue, command =>
            {
                commands.Add(command);
                return Task.FromResult(command != timeoutOn);
            }, delay =>
            {
                waits.Add((int)delay.TotalSeconds);
                return Task.CompletedTask;
            });
            if (result != expected || states.Count != 0 || !commands.SequenceEqual(expectedCommands) || !waits.SequenceEqual(expectedDelays))
                throw new InvalidOperationException("Unexpected DHCPv6 recovery sequence: " + name);
        }

        const Dhcpv6AdapterStatus needs = Dhcpv6AdapterStatus.NeedsAddress, ok = Dhcpv6AdapterStatus.HasAddress,
            unavailable = Dhcpv6AdapterStatus.Unavailable;
        const Dhcpv6Command renew = Dhcpv6Command.Renew, release = Dhcpv6Command.Release;
        await Scenario("already healthy", [ok], Dhcpv6RepairResult.AddressReady, [], []);
        await Scenario("straight renewal", [needs, ok], Dhcpv6RepairResult.AddressReady, [renew], [3]);
        await Scenario("stale lease", [needs, needs, needs, ok], Dhcpv6RepairResult.AddressReady, [renew, release, renew], [3, 1, 3]);
        await Scenario("retry budget", [needs, needs, needs, needs, needs, needs],
            Dhcpv6RepairResult.NoAddress, [renew, release, renew, renew], [3, 1, 3, 3]);
        await Scenario("disconnect before release", [needs, unavailable], Dhcpv6RepairResult.AdapterUnavailable, [renew], [3]);
        await Scenario("timeout before release", [needs], Dhcpv6RepairResult.CommandTimedOut, [renew], [], timeoutOn: renew);
        Console.WriteLine("PASS DHCPv6 repair only releases a stale lease, waits for a preferred address and bounds retries");
    }

    internal static void Run()
    {
        var preferred = new Ipv6AddressState(IPAddress.Parse("2001:db8::12"), Dad.Preferred, true, 45, 60);
        var adapter = new Ipv6Adapter("nic", "WLAN 2", true, true, [preferred]);
        var elapsed = new HashSet<string>();
        void Expect(Ipv6Issue expected, params Ipv6Adapter[] adapters)
        {
            var outcome = Ipv6Assessment.Diagnose(false, true, adapters, elapsed);
            if (outcome != expected) throw new InvalidOperationException($"IPv6: expected {expected}, found {outcome}");
        }
        Ipv6Adapter With(Ipv6AddressState address) => adapter with { Addresses = [address] };
        Expect(Ipv6Issue.Disconnected);
        Expect(Ipv6Issue.Disabled, adapter with { Enabled = false });
        Expect(Ipv6Issue.RouteUnreachable, adapter);
        Expect(Ipv6Issue.NoGateway, adapter with { Gateway = false });
        Expect(Ipv6Issue.Duplicate, With(preferred with { State = Dad.Duplicate }));
        Expect(Ipv6Issue.Tentative, With(preferred with { State = Dad.Tentative }));
        Expect(Ipv6Issue.DhcpExpired, With(preferred with { ValidSeconds = 0 }));
        Expect(Ipv6Issue.DhcpDeprecated, With(preferred with { State = Dad.Deprecated }));
        Expect(Ipv6Issue.AddressExpired, With(preferred with { Dhcp = false, PreferredSeconds = 0 }));
        Expect(Ipv6Issue.NoGlobalAddress, With(preferred with { Address = IPAddress.Parse("fe80::12") }));
        Expect(Ipv6Issue.NoGlobalAddress, With(preferred with { Address = IPAddress.Parse("fd00::12") }));
        if (Ipv6Assessment.Diagnose(true, true, [adapter with { Gateway = false }], elapsed) != Ipv6Issue.None ||
            Ipv6Assessment.Diagnose(false, false, [], elapsed) != Ipv6Issue.StackUnavailable)
            throw new InvalidOperationException("IPv6 diagnosis must prioritize the actual TCP result and missing stack.");

        var tracker = new Ipv6LeaseTracker();
        var absent = adapter with { Addresses = [] };
        var now = DateTimeOffset.UtcNow;
        tracker.Observe([adapter], now);
        if (tracker.Observe([absent], now.AddSeconds(20)).Count != 0 ||
            Ipv6Assessment.Diagnose(false, true, [absent], tracker.Observe([absent], now.AddSeconds(61))) != Ipv6Issue.DhcpExpired ||
            tracker.Observe([adapter], now.AddSeconds(62)).Count != 0 ||
            tracker.Observe([absent], now.AddSeconds(100)).Count != 0)
            throw new InvalidOperationException("Missing DHCPv6 address must be reported as expired only after its observed lifetime, until renewal.");
        if (!adapter.CanRenew || (adapter with { Name = "*" }).CanRenew || (adapter with { Name = "/release6" }).CanRenew ||
            (adapter with { Name = "WLAN?" }).CanRenew || (adapter with { Name = "" }).CanRenew)
            throw new InvalidOperationException("DHCPv6 renewal must target exactly one named interface.");
        Console.WriteLine("PASS IPv6 diagnosis covers expiry without renewal, address state, route and targeted adapter validation");
    }
}
