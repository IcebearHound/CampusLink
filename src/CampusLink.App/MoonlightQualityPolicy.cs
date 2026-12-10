namespace CampusLink.App;

/// <summary>Changes tiers only after sustained video loss or a long recovery.</summary>
internal sealed class MoonlightQualityPolicy
{
    private static readonly int[] Tiers=[240,180,165,150,144,120,90,60,30];
    private static readonly TimeSpan Dwell=TimeSpan.FromSeconds(30), PoorFor=TimeSpan.FromSeconds(10);
    private readonly TimeProvider clock;
    private readonly int ceiling, lastResolution;
    private int tier;
    private long started, statusSince;
    private bool poor, lastChangeRaised;
    private int recoverySeconds=90;

    internal MoonlightQualityPolicy(uint refreshHz,TimeProvider clock,int lastResolution=0,int maxFps=240)
    {
        this.clock=clock;
        this.lastResolution=lastResolution;
        tier=ceiling=InitialTier(refreshHz,maxFps);
        Started();
    }

    internal int Current => Tiers[tier];
    internal int Resolution { get; private set; }
    internal static int Initial(uint refreshHz,int maxFps=240) => Tiers[InitialTier(refreshHz,maxFps)];

    private static int InitialTier(uint refreshHz,int maxFps)
    {
        // Windows can report fractional 59.94/119.88 Hz modes as 59/119; 0 and 1 mean unspecified.
        uint limit=refreshHz switch { <10 or 59=>60,119=>120,_=>Math.Max(30u,refreshHz) };
        return Array.FindIndex(Tiers,fps=>fps<=limit && fps<=maxFps);
    }

    internal void Started()
    {
        started=statusSince=clock.GetTimestamp();
        poor=false; // Moonlight considers a newly started stream good until it detects video loss.
    }

    internal void ConnectionChanged(bool poor)
    {
        if (this.poor==poor) return;
        this.poor=poor;
        statusSince=clock.GetTimestamp();
    }

    internal bool TryChange()
    {
        long now=clock.GetTimestamp();
        if (clock.GetElapsedTime(started,now)<Dwell) return false;
        var held=clock.GetElapsedTime(statusSince,now);
        if (poor && (tier<Tiers.Length-1 || Resolution<lastResolution) && held>=PoorFor)
        {
            if (lastChangeRaised) recoverySeconds=Math.Min(recoverySeconds*2,360);
            if (tier<Tiers.Length-1) tier++;
            else Resolution++;
            lastChangeRaised=false;
        }
        else if (!poor && (tier>ceiling || Resolution>0) && held>=TimeSpan.FromSeconds(recoverySeconds))
        {
            if (Resolution>0) Resolution--;
            else tier--;
            lastChangeRaised=true;
        }
        else return false;
        Started();
        return true;
    }

    // Moonlight V+ logs these transitions from its video frame-loss monitor (CONN_STATUS_*).
    internal static bool? PoorConnection(string line) =>
        line.EndsWith(" - SDL Info (0): Connection status update: 1",StringComparison.Ordinal) ? true :
        line.EndsWith(" - SDL Info (0): Connection status update: 0",StringComparison.Ordinal) ? false : null;
}
