namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    // Bit 6 and ViewerDisplay [0] meant "close Moonlight" in 2.0.4.
    // Neither advertise nor request that mode. Mixed versions without a
    // video gate keep streaming, just as they did before pause negotiation.
    internal const byte LivePauseFeature=1<<7;
    internal const byte PauseVideo=2;

    private void UpdateViewerDisplay(Session s)
    {
        if (session!=s || s.Phase!=Phase.Viewing || s.Viewer is not { } viewer) return;
        bool pause=viewer.WindowState==WindowState.Minimized || viewer.DisplayAwake==false;
        if (s.MediaPaused==pause) return;
        s.MediaPaused=pause;
        Send(s,DesktopMessage.ViewerDisplay,[(byte)(pause ? 0 : 1)]);
    }

    private void StreamDisplay(Session s,ReadOnlySpan<byte> body)
    {
        if (s.AwaitingPin || s.Phase!=Phase.Hosting || body is not [1 or PauseVideo] ||
            s.HostVideoGate is not { Ready:true } gate) return;
        bool pause=body[0]==PauseVideo;
        if (s.MediaPaused==pause) return;
        gate.SetPaused(pause);
        s.MediaPaused=pause;
        if (pause)
        {
            UpdateHungTask(s,paused:true);
            s.PreviewHost?.Stop();
            if (s.InputHelper is { Active:false } pending) pending.Stop();
        }
        else StartTrustedInput(s);
        s.RefreshInputMenu?.Invoke();
    }

    private void UpdateLiveVideo(Session s,MoonlightViewer viewer,MoonlightQualityPolicy quality,bool minimized)
    {
        if (session!=s || s.StreamViewer!=viewer || viewer.StreamClosed ||
            s.StreamProcess is not { } process) return;
        // Moonlight signals readiness only after receiving its first keyframe.
        // Its normal startup timeout must still work if minimized during launch.
        bool pause=minimized && process.VideoGate.Ready;
        if (s.MediaPaused==pause) return;
        process.VideoGate.SetPaused(pause);
        s.MediaPaused=pause;
        // Time with no pictures is neither sustained loss nor evidence for a
        // higher tier. Require fresh observations before changing the session.
        if (!pause) quality.ResumeObservations();
        Send(s,DesktopMessage.ViewerDisplay,[pause ? PauseVideo : (byte)1]);
    }

    private static async Task WaitForRestoreAsync(DesktopViewer window,CancellationToken token)
    {
        while (window.WindowState==WindowState.Minimized)
        {
            var restored=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object? sender,EventArgs args)=>restored.TrySetResult();
            window.StateChanged+=Changed;
            try { await restored.Task.WaitAsync(token); }
            finally { window.StateChanged-=Changed; }
        }
    }
}
