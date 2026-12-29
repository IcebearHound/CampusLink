namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    // 2.0.4 closes the media process after an acknowledgement. New peers
    // gate the existing encoder instead; never send this mode to an old host.
    internal const byte StreamPauseFeature=1<<6;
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
        if (s.AwaitingPin || body.Length!=1 || body[0]>PauseVideo) return;
        if (s.Phase==Phase.Viewing)
        {
            if (body[0]==0) s.PauseAck?.TrySetResult();
            return;
        }
        if (s.Phase!=Phase.Hosting) return;
        if (body[0]!=1)
        {
            if (body[0]==PauseVideo)
            {
                if (s.MediaPaused || s.HostVideoGate is not { Ready:true } gate) return;
                gate.SetPaused(true);
            }
            else if (s.HostVideoGate?.Paused==true) return;
            s.MediaPaused=true;
            s.PreviewHost?.Stop();
            if (s.InputHelper is { Active:false } pending) pending.Stop();
            s.RefreshInputMenu?.Invoke();
            if (body[0]==0) Send(s,DesktopMessage.ViewerDisplay,[0]);
        }
        else if (s.MediaPaused)
        {
            s.MediaPaused=false;
            if (s.HostVideoGate is { Paused:true } gate) gate.SetPaused(false);
            else s.MediaResumed=clock.GetTimestamp();
            s.RefreshInputMenu?.Invoke();
            StartTrustedInput(s);
        }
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

    private async Task<bool> PauseMediaAsync(Session s,MoonlightViewer viewer,CancellationToken token)
    {
        var ack=s.PauseAck=new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (!Send(s,DesktopMessage.ViewerDisplay,[0])) return false;
            await ack.Task.WaitAsync(TimeSpan.FromSeconds(3),token);
            if (session==s && !viewer.StreamClosed && viewer.Minimized)
            {
                viewer.SetAdminInput(null,null);
                token.ThrowIfCancellationRequested();
                s.MediaPaused=true;
                s.StreamViewer=null;
                ShowStreamRequest(s,"正在恢复串流…",minimized:true);
                viewer.RequestStreamClose();
                viewer.Dismiss();
                return true;
            }
        }
        catch (TimeoutException) { } // Keep the live stream if the host didn't confirm.
        finally { s.PauseAck=null; }
        if (session==s) Send(s,DesktopMessage.ViewerDisplay,[1]);
        return false;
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
