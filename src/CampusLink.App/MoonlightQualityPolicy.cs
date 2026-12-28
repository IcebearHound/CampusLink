namespace CampusLink.App;

/// <summary>Backs off for sustained loss or corroborated high-refresh stalls; restores quality slowly.</summary>
internal sealed class MoonlightQualityPolicy
{
    private static readonly int[] Tiers=[240,180,165,150,144,120,90,60,30];
    private static readonly TimeSpan Dwell=TimeSpan.FromSeconds(30), PoorFor=TimeSpan.FromSeconds(10);
    private readonly TimeProvider clock;
    private readonly int lastResolution;
    private readonly bool automatic;
    private readonly int[] levels;
    private long? healthySince, motionSince, lastObservation, stalledSince, clearSince;
    private (int From,int To)? jitterStep;
    private int tier, bitratePenalty;
    private long started, statusSince;
    private bool poor, lastChangeRaised, limitedStart;
    private int recoverySeconds=90;

    internal MoonlightQualityPolicy(uint refreshHz,TimeProvider clock,int lastResolution=0,int maxFps=240,int? startMaxFps=null)
    {
        this.clock=clock;
        this.lastResolution=lastResolution;
        automatic=startMaxFps.HasValue;
        int target=Initial(refreshHz,maxFps);
        // These are negotiated ceilings for congestion control, not the live variable frame rate.
        levels=Tiers.Where(fps=>fps<=target && (!automatic || fps==target || fps is 120 or 60 or 30)).ToArray();
        tier=Array.FindIndex(levels,fps=>fps<=(startMaxFps ?? target));
        limitedStart=automatic && tier>0;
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
        double limit=initial*Math.Pow(.75,bitratePenalty);
        // A high-refresh burst can still congest the path at 75% of Sharp's budget.
        // Each subsequent loss must lower the reduced ceiling as well.
        if (jitterStep is { } step)
            limit=Math.Min(limit,RemoteStreamPreset.Balanced.MaxKbps*Math.Pow(.75,tier-step.To+Resolution));
        return Math.Min(Math.Max(3_000,(int)limit),preset.Bitrate(modes[Resolution],Current));
    }

    internal void ObserveLink(DesktopLinkQuality link,double? sentFps=null)
    {
        long now=clock.GetTimestamp();
        // Control probes can veto a speculative upshift, but shouldn't interrupt good video.
        if (!poor && (link.TimeoutCount>0 || link.JitterMs>20 || link.Bars is 1 or 2))
            statusSince=now;
        if (lastObservation is not { } last || clock.GetElapsedTime(last,now)>TimeSpan.FromSeconds(3))
            healthySince=motionSince=stalledSince=clearSince=null;
        lastObservation=now;
        // Jitter is an eight-second rolling statistic. Require longer than a whole window
        // of concurrent slow, non-idle video. Neither an RTT spike nor low FPS alone is loss.
        if (!poor && jitterStep is null && Current>60 && link is { ProbeCount:>=4,JitterMs:>60 } &&
            sentFps>=12 && sentFps<=Current*.5)
            stalledSince??=now;
        else stalledSince=null;
        if (!poor && sentFps>0 && link is { Bars:>=3,ProbeCount:>=3,TimeoutCount:0,LatencyMs:not null,JitterMs:<=20 })
        {
            healthySince??=now;
            if (limitedStart && link is { Bars:4,LatencyMs:<=35,JitterMs:<=8 }) clearSince??=now;
            else clearSince=null;
            // Don't interrupt a static desktop to offer a refresh rate it isn't using.
            if (sentFps>=Current*.8) motionSince??=now;
            else motionSince=null;
        }
        else healthySince=motionSince=clearSince=null;
    }

    internal void Started()
    {
        ResumeObservations();
        poor=false; // Moonlight considers a newly started stream good until it detects video loss.
    }

    internal void ResumeObservations()
    {
        started=statusSince=clock.GetTimestamp();
        healthySince=motionSince=stalledSince=lastObservation=clearSince=null;
    }

    internal void ConnectionChanged(bool poor)
    {
        if (this.poor==poor) return;
        this.poor=poor;
        healthySince=motionSince=stalledSince=clearSince=null;
        if (poor) limitedStart=false;
        statusSince=clock.GetTimestamp();
    }

    internal bool TryChange(bool allowUpshift=true,bool allowDownshift=true)
    {
        long now=clock.GetTimestamp();
        if (clock.GetElapsedTime(started,now)<Dwell) return false;
        var held=clock.GetElapsedTime(statusSince,now);
        bool stalled=stalledSince is { } since && clock.GetElapsedTime(since,now)>=PoorFor &&
            lastObservation is { } last && clock.GetElapsedTime(last,now)<=TimeSpan.FromSeconds(3);
        if (stalled || (poor && (tier<levels.Length-1 || Resolution<lastResolution) && held>=PoorFor))
        {
            // ABR and variable refresh are already active. A new negotiated ceiling
            // costs a full window replacement, even when the stream is still alive.
            if (!allowDownshift) return false;
            if (lastChangeRaised) recoverySeconds=Math.Min(recoverySeconds*2,360);
            if (stalled)
            {
                // One restart, not a series of 180 -> 165 -> 150 -> 144 restarts.
                // Only confirmed Moonlight loss may take the stream below 60 or resize it.
                int next=Array.IndexOf(levels,Current>120 ? 120 : 60);
                jitterStep=(tier,next);
                tier=next;
            }
            else if (tier<levels.Length-1) tier++;
            else Resolution++;
            bitratePenalty++;
            lastChangeRaised=false;
        }
        else if (allowUpshift && limitedStart && clearSince is { } clear && clock.GetElapsedTime(clear,now)>=Dwell &&
            RecentMotion(now))
        {
            // A poor preflight isn't a failed video tier. On a consistently clear link
            // skip the 30 -> 60 -> 120 -> native sequence of window replacements.
            tier=bitratePenalty=0;
            lastChangeRaised=true;
        }
        else if (allowUpshift && !poor && (tier>0 || Resolution>0) && held>=TimeSpan.FromSeconds(recoverySeconds) && HasRecoveryEvidence(now))
        {
            if (Resolution>0) Resolution--;
            else if (jitterStep is { } step && tier==step.To)
            {
                tier=step.From;
                jitterStep=null;
            }
            else tier--;
            bitratePenalty=Math.Max(0,bitratePenalty-1);
            lastChangeRaised=true;
        }
        else return false;
        limitedStart=false;
        Started();
        return true;
    }

    private bool RecentMotion(long now) => lastObservation is { } last && clock.GetElapsedTime(last,now)<=TimeSpan.FromSeconds(3) &&
        motionSince is { } motion && clock.GetElapsedTime(motion,now)>=TimeSpan.FromSeconds(3);

    private bool HasRecoveryEvidence(long now) => (!automatic && jitterStep is null) ||
        (healthySince is { } since && clock.GetElapsedTime(since,now)>=TimeSpan.FromSeconds(recoverySeconds) &&
         (Resolution>0 ? lastObservation is { } last && clock.GetElapsedTime(last,now)<=TimeSpan.FromSeconds(3) : RecentMotion(now)));

    // Moonlight V+ logs these transitions from its video frame-loss monitor (CONN_STATUS_*).
    internal static bool? PoorConnection(string line) =>
        line.EndsWith(" - SDL Info (0): Connection status update: 1",StringComparison.Ordinal) ? true :
        line.EndsWith(" - SDL Info (0): Connection status update: 0",StringComparison.Ordinal) ? false : null;
}
