using System.Runtime.InteropServices;
using Drawing=System.Drawing;
using Forms=System.Windows.Forms;

namespace CampusLink.App;

internal sealed partial class MoonlightViewer
{
    // This is the viewer's Windows desktop, not the computer running the game.
    // SDL can keep a video-region clip in absolute mode after focus loss.
    internal sealed class ViewerPointerGuard
    {
        private Drawing.Rectangle? observed;

        internal void Track(nint stream,bool active,bool relative)
        {
            if (!active && observed is null) return;
            if (!GetClipCursor(out var rect)) return;
            var clip=Drawing.Rectangle.FromLTRB(rect.Left,rect.Top,rect.Right,rect.Bottom);
            Drawing.Rectangle client=default;
            if (active)
            {
                NativePoint origin=default;
                if (!GetClientRect(stream,out var size) || !ClientToScreen(stream,ref origin)) return;
                client=new(origin.X,origin.Y,size.Right,size.Bottom);
            }
            if (!ShouldRelease(active,relative,client,Forms.SystemInformation.VirtualScreen,clip,
                GetAsyncKeyState(1)<0 || GetAsyncKeyState(2)<0 || GetAsyncKeyState(4)<0 ||
                GetAsyncKeyState(5)<0 || GetAsyncKeyState(6)<0)) return;

            // ClipCursor has desktop-wide scope and no owner query. A new
            // foreground app may already have replaced the old rectangle.
            if (active && GetForegroundWindow()!=stream) return;
            if (GetClipCursor(out var current) && current==rect && ClipCursor(0)) observed=null;
        }

        internal bool ShouldRelease(bool active,bool relative,Drawing.Rectangle client,
            Drawing.Rectangle desktop,Drawing.Rectangle clip,bool dragging)
        {
            var previous=observed;
            observed=null;
            if (clip==desktop || clip.Width<=0 || clip.Height<=0) return false;
            // After a minimize, HUD activation, Alt+Tab or close, only touch
            // the exact clip seen while our stream owned focus, and only once.
            if (!active)
            {
                if (previous!=clip) return false;
                if (dragging) observed=clip;
                return !dragging;
            }
            if (!MatchesStream(client,clip)) return false;
            observed=clip;
            return !relative && !dragging;
        }

        private static bool MatchesStream(Drawing.Rectangle client,Drawing.Rectangle clip)
        {
            // SDL confines to the client, its centered letterboxed video,
            // or a 1x1 (3x1 over RDP) grab when leaving relative mode.
            if (!client.Contains(clip)) return false;
            bool centered=Math.Abs(clip.Left-client.Left-(client.Right-clip.Right))<=2 &&
                Math.Abs(clip.Top-client.Top-(client.Bottom-clip.Bottom))<=2;
            return centered && (clip.Width==client.Width || clip.Height==client.Height ||
                clip.Width<=3 && clip.Height==1);
        }

        [DllImport("user32.dll")] private static extern bool GetClipCursor(out NativeRect rect);
        [DllImport("user32.dll")] private static extern bool ClipCursor(nint rect);
    }
}
