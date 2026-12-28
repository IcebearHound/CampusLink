using System.Diagnostics;

namespace CampusLink.App;

// Two local manual-reset events, unique to one managed process. Only the
// display state crosses the authenticated desktop channel, never their names.
internal sealed class StreamVideoGate : IDisposable
{
    internal const string Variable="CAMPUSLINK_VIDEO_PAUSE";
    private readonly EventWaitHandle pause,ready;
    internal bool Ready=>ready.WaitOne(0);
    internal bool Paused { get; private set; }

    internal StreamVideoGate(ProcessStartInfo command)
    {
        string name=@"Local\CampusLink.Video."+Guid.NewGuid().ToString("N");
        pause=new(false,EventResetMode.ManualReset,name);
        ready=new(false,EventResetMode.ManualReset,name+".ready");
        command.Environment[Variable]=name;
    }

    internal void SetPaused(bool value)
    {
        if (value) pause.Set();
        else pause.Reset();
        Paused=value;
    }

    public void Dispose()
    {
        pause.Dispose();
        ready.Dispose();
    }
}
