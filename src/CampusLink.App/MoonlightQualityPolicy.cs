namespace CampusLink.App;

/// <summary>Changes tiers only after sustained video loss or a long recovery.</summary>
internal sealed class MoonlightQualityPolicy
{
    private static readonly int[] Tiers=[240,180,165,150,144,120,90,60,30];
    private static readonly TimeSpan Dwell=TimeSpan.FromSeconds(30), PoorFor=TimeSpan.FromSeconds(10);
    private readonly TimeProvider clock;
    private readonly int lastResolution;
    private readonly bool automatic;
    private readonly int[] levels;
    private long? healthySince, motionSince, lastObservation;
    private int tier, bitratePenalty;
    private long started, statusSince;
    private bool poor, lastChangeRaised;
    private int recoverySeconds=90;

    internal MoonlightQualityPolicy(uint refreshHz,TimeProvider clock,int lastResolution=0,int maxFps=240,int? startMaxFps=null)
    {
        this.clock=clock;
        this.lastResolution=lastResolution;
        automatic=startMaxFps.HasValue;
        int target=Initial(refreshHz,maxFps);
        // Each tier switch reopens the video. Automatic mode needs at most two switches from 60 to native.
        levels=Tiers.Where(fps=>fps<=target && (!automatic || fps==target || fps is 120 or 60 or 30)).ToArray();
        tier=Array.FindIndex(levels,fps=>fps<=(startMaxFps ?? target));
        // Starting at 60 is not a loss event. Retain the full 12/25 Mbps budget for text and motion.
        bitratePenalty=Current==30 && target>30 ? 1 : 0;
        Started();
    }

    internal int Current => levels[tier];
    internal int Resolution { get; private set; }
    internal static int Initial(uint refreshHz,int maxFps=240) => Tiers[InitialTier(refreshHz,maxFps)];

    private static int InitialTier(uint refreshHz,int maxFps)
    {
        // Windows truncates fractional refresh rates, e.g. 179.9 Hz to 179; 0 and 1 mean unspecified.
        long limit=refreshHz<10 ? 60 : Math.Max(30u,refreshHz);
        return Array.FindIndex(Tiers,fps=>fps<=limit+1 && fps<=maxFps);
    }

    internal int Bitrate(RemoteStreamPreset preset,MoonlightDisplay[] modes)
    {
        // Several FPS tiers can hit the same preset cap. Don't restart at the same
        // saturated bitrate just because the next frame rate is slightly lower.
        int initial=preset.Bitrate(modes[0],levels[0]);
        int ceilingKbps=Math.Max(3_000,(int)(initial*Math.Pow(.75,bitratePenalty)));
        return Math.Min(ceilingKbps,preset.Bitrate(modes[Resolution],Current));
    }

    internal void ObserveLink(DesktopLinkQuality link,double? sentFps=null)
    {
        long now=clock.GetTimestamp();
        // Control probes can veto a speculative upshift, but shouldn't interrupt good video.
        if (!poor && (link.TimeoutCount>0 || link.JitterMs>20 || link.Bars is 1 or 2))
            statusSince=now;
        if (!automatic) return;
        if (lastObservation is not { } last || clock.GetElapsedTime(last,now)>TimeSpan.FromSeconds(3))
            healthySince=motionSince=null;
        lastObservation=now;
        if (!poor && sentFps>0 && link is { Bars:>=3,ProbeCount:>=3,TimeoutCount:0,LatencyMs:not null,JitterMs:<=20 })
        {
            healthySince??=now;
            // Don't interrupt a static desktop to offer a refresh rate it isn't using.
            if (sentFps>=Current*.8) motionSince??=now;
            else motionSince=null;
        }
        else healthySince=motionSince=null;
    }

    internal void Started()
    {
        started=statusSince=clock.GetTimestamp();
        healthySince=motionSince=lastObservation=null;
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
        if (poor && (tier<levels.Length-1 || Resolution<lastResolution) && held>=PoorFor)
        {
            if (lastChangeRaised) recoverySeconds=Math.Min(recoverySeconds*2,360);
            if (tier<levels.Length-1) tier++;
            else Resolution++;
            bitratePenalty++;
            lastChangeRaised=false;
        }
        else if (!poor && (tier>0 || Resolution>0) && held>=TimeSpan.FromSeconds(recoverySeconds) && HasRecoveryEvidence(now))
        {
            if (Resolution>0) Resolution--;
            else tier--;
            bitratePenalty=Math.Max(0,bitratePenalty-1);
            lastChangeRaised=true;
        }
        else return false;
        Started();
        return true;
    }

    private bool HasRecoveryEvidence(long now) => !automatic ||
        (healthySince is { } since && clock.GetElapsedTime(since,now)>=TimeSpan.FromSeconds(recoverySeconds) &&
         lastObservation is { } last && clock.GetElapsedTime(last,now)<=TimeSpan.FromSeconds(3) &&
         (Resolution>0 || Current<60 || motionSince is { } motion && clock.GetElapsedTime(motion,now)>=TimeSpan.FromSeconds(3)));

    // Moonlight V+ logs these transitions from its video frame-loss monitor (CONN_STATUS_*).
    internal static bool? PoorConnection(string line) =>
        line.EndsWith(" - SDL Info (0): Connection status update: 1",StringComparison.Ordinal) ? true :
        line.EndsWith(" - SDL Info (0): Connection status update: 0",StringComparison.Ordinal) ? false : null;
}
