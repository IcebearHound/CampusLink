namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    // Streaming peers acknowledge ViewerDisplay before we close the media
    // process. Older hosts would mistake the pause for a lost video session.
    internal const byte StreamPauseFeature=1<<6;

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
        if (s.AwaitingPin || body.Length!=1 || body[0]>1) return;
        bool pause=body[0]==0;
        if (s.Phase==Phase.Viewing)
        {
            if (pause) s.PauseAck?.TrySetResult();
            return;
        }
        if (s.Phase!=Phase.Hosting) return;
        if (pause)
        {
            s.MediaPaused=true;
            s.PreviewHost?.Stop();
            if (s.InputHelper is { Active:false } pending) pending.Stop();
            s.RefreshInputMenu?.Invoke();
            Send(s,DesktopMessage.ViewerDisplay,[0]);
        }
        else if (s.MediaPaused)
        {
            s.MediaPaused=false;
            s.MediaResumed=clock.GetTimestamp();
            s.RefreshInputMenu?.Invoke();
        }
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
