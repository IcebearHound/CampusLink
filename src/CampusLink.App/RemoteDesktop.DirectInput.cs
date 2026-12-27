namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    // On a verified streaming session only: host advertises its measured
    // screen size; viewer opts in/out (one byte), then sends DesktopInput.
    // This path never opens or forwards anything to the elevated helper.
    private void DirectInputSignal(Session s,ReadOnlySpan<byte> body)
    {
        if (s.AwaitingPin || s.Life.IsCancellationRequested) return;
        if (s.Phase==Phase.Viewing)
        {
            if (StreamSourceSize.Decode(body) is not { } size || s.StreamSource!=size) return;
            s.DirectInputSize=size;
            if (s.StreamViewer is { StreamClosed:false } viewer) OfferDirectInput(s,viewer,size);
            return;
        }
        if (s.Phase!=Phase.Hosting || s.Input is not { } target || s.VerifiedKey is null ||
            s.StreamHost is not { Running:true } || s.AdminInputAvailable) return;
        if (body.Length==1 && body[0]<=1)
        {
            target.Release();
            s.DirectInput=body[0]==1;
            return;
        }
        if (!s.DirectInput || !DesktopInput.TryRead(body,out var input)) return;
        if (input.Kind==DesktopInputKind.ReleaseAll || s.DesktopPaused || s.InputHelper?.Active==true ||
            PeerSilence(s)>SilenceTime || !DesktopInputTarget.IsInteractiveDesktop() ||
            DesktopInputTarget.ForegroundIsElevated())
        {
            target.Release();
            return;
        }
        if (input.Kind is DesktopInputKind.KeyDown or DesktopInputKind.MouseDown)
        {
            s.ActiveApp?.Input?.Release();
            s.ActiveApp=null;
        }
        target.ApplyDirect(input);
    }

    private void OfferDirectInput(Session s,MoonlightViewer viewer,StreamSourceSize size)
    {
        viewer.OfferDirectInput(s.DirectInput,Select);
        if (s.DirectInput) Select(true);

        void Select(bool enabled)
        {
            if (session!=s || s.StreamViewer!=viewer || viewer.StreamClosed) return;
            if (enabled)
            {
                AdvertiseInput(s,false);
                viewer.ShowInputChoice(null,false);
            }
            else viewer.SetDirectInput(size,null);
            s.DirectInput=enabled;
            if (!Send(s,DesktopMessage.StreamDesktopInput,[(byte)(enabled ? 1 : 0)])) return;
            if (enabled) viewer.SetDirectInput(size,Forward);
            else
            {
                if (s.PreferNormalInput) ShowInputChoice(s,viewer);
                AdvertiseInput(s,!viewer.GameMouse);
            }
        }

        void Forward(DesktopInput input)
        {
            if (session!=s || !s.DirectInput || input.Kind!=DesktopInputKind.ReleaseAll &&
                (s.StreamViewer!=viewer || s.DesktopPaused || s.StreamInputBlocked)) return;
            if (s.Peer.Wire.BufferedBytes>96*1024)
            {
                if (input.Kind!=DesktopInputKind.Move) End(s,"网络积压过多，已停止键鼠协助。");
                return;
            }
            Send(s,DesktopMessage.StreamDesktopInput,input.Encode());
        }
    }
}
