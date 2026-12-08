namespace CampusLink.Core;

public enum Dhcpv6AdapterStatus { Unavailable, NeedsAddress, HasAddress }
public enum Dhcpv6RepairResult { AddressReady, NoAddress, AdapterUnavailable, CommandTimedOut, Failed }
public enum Dhcpv6Command { Renew, Release }

public static class Dhcpv6Recovery
{
    public static async Task<Dhcpv6RepairResult> RunAsync(Func<Dhcpv6AdapterStatus> inspect,
        Func<Dhcpv6Command, Task<bool>> run, Func<TimeSpan, Task> wait)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var before = inspect();
            if (before != Dhcpv6AdapterStatus.NeedsAddress) return Result(before);
            if (!await run(Dhcpv6Command.Renew).ConfigureAwait(false)) return Dhcpv6RepairResult.CommandTimedOut;
            await wait(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            var after = inspect();
            if (after != Dhcpv6AdapterStatus.NeedsAddress) return Result(after);

            // A renewal request can finish while Windows still has no address. Release only once,
            // after normal renewal failed to recover a preferred address on this specific interface.
            if (attempt == 0)
            {
                if (!await run(Dhcpv6Command.Release).ConfigureAwait(false)) return Dhcpv6RepairResult.CommandTimedOut;
                await wait(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
        return Dhcpv6RepairResult.NoAddress;
    }

    private static Dhcpv6RepairResult Result(Dhcpv6AdapterStatus state) => state == Dhcpv6AdapterStatus.HasAddress
        ? Dhcpv6RepairResult.AddressReady : Dhcpv6RepairResult.AdapterUnavailable;
}
