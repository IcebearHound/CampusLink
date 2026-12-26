namespace CampusLink.App;

// One V+ process. Only the stderr reader updates this state; the UI must see
// the quit before considering host inactivity, even while SDL is cleaning up.
internal sealed class MoonlightExit(TimeProvider clock)
{
    private long? interrupted;
    private bool terminated;
    private volatile bool localQuit;
    internal bool LocalQuit => localQuit;

    internal void Observe(string line,bool videoStarted)
    {
        if (videoStarted)
            interrupted=null;
        else if (line.Contains(" - SDL Warn (0): Connection interrupted (error ",StringComparison.Ordinal))
            interrupted=clock.GetTimestamp();
        else if (line.Contains(" - SDL Error (0): Connection terminated: ",StringComparison.Ordinal))
            terminated=true;
        else if (line.EndsWith(" - SDL Info (0): Quit event received",StringComparison.Ordinal))
        {
            // V+ 6.5.11 also emits SDL_QUIT on failure. Its own reconnect loop
            // only quits before its 60 s deadline when cancelled locally.
            if (!terminated && (interrupted is not { } start || clock.GetElapsedTime(start)<TimeSpan.FromSeconds(60)))
                localQuit=true;
        }
    }
}

// Scoped to one approved desktop, not one Moonlight process. Only positive host
// evidence counts: missing telemetry, zero FPS and an idle desktop are all normal.
internal sealed class StreamRecovery(TimeProvider clock)
{
    internal const int Limit=3;
    internal int Attempts { get; private set; }
    private long started=clock.GetTimestamp();
    private long? activeSince,lastActive,firstInactive,lastInactive;

    internal void Started()
    {
        started=clock.GetTimestamp();
        activeSince=lastActive=firstInactive=lastInactive=null;
    }

    internal void Active()
    {
        long now=clock.GetTimestamp();
        firstInactive=lastInactive=null;
        if (activeSince is null || lastActive is not { } previous || clock.GetElapsedTime(previous,now)>TimeSpan.FromSeconds(3))
            activeSince=now;
        lastActive=now;
        if (activeSince is { } since && clock.GetElapsedTime(since,now)>=TimeSpan.FromSeconds(30))
            Attempts=0;
    }

    internal void Inactive()
    {
        long now=clock.GetTimestamp();
        // Old feedback can still be in flight while changing FPS or reconnecting.
        if (lastActive is null && clock.GetElapsedTime(started,now)<TimeSpan.FromSeconds(8)) return;
        activeSince=null;
        if (lastInactive is not { } previous || clock.GetElapsedTime(previous,now)>TimeSpan.FromSeconds(2.5))
            firstInactive=now;
        lastInactive=now;
    }

    internal bool Disconnected => firstInactive is { } first && lastInactive is { } last &&
        clock.GetElapsedTime(first,last)>=TimeSpan.FromMilliseconds(750) &&
        clock.GetElapsedTime(last)<=TimeSpan.FromSeconds(2.5);

    internal TimeSpan NextRetry()
    {
        if (Attempts>=Limit) throw new IOException("画面重连 3 次仍未恢复。请检查网络后重新连接远程桌面。");
        return TimeSpan.FromMilliseconds(Attempts++ switch { 0=>250, 1=>1000, _=>2500 });
    }
}
