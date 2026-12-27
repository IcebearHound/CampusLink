using System.Runtime.InteropServices;
using Drawing=System.Drawing;
using Forms=System.Windows.Forms;

namespace CampusLink.App;

// Sample only the shared desktop. Neither the foreground app nor the cursor
// coordinates leave the host; the viewer needs just the stable lock state.
internal sealed class StreamPointerLock
{
    private bool? published;
    private int consecutive;
    private nint foreground;

    internal bool? Observe(bool locked,nint window)
    {
        // Don't finish counting a background game's samples in a different
        // window, or make the new desktop wait for the in-game debounce.
        if (foreground!=window)
        {
            foreground=window;
            consecutive=0;
            if (published==true && !locked) return published=false;
        }
        if (published==locked) { consecutive=0; return null; }
        // 125 ms per sample: ignore a brief warp or a cursor flashed between frames.
        int required=locked ? 3 : published is null ? 1 : 5;
        if (++consecutive<required) return null;
        consecutive=0;
        return published=locked;
    }

    internal static bool CursorHidden()
    {
        var cursor=new CursorInfo { Size=Marshal.SizeOf<CursorInfo>() };
        return GetCursorInfo(ref cursor) && cursor.Hidden;
    }

    internal static bool Sample(Drawing.Rectangle screen,nint window)
    {
        var cursor=new CursorInfo { Size=Marshal.SizeOf<CursorInfo>() };
        Drawing.Point origin=default;
        if (window==0 || !GetCursorInfo(ref cursor) || !GetClipCursor(out var clip) ||
            !GetClientRect(window,out var client) || !ClientToScreen(window,ref origin)) return false;
        var area=new Drawing.Rectangle(origin.X,origin.Y,client.Right,client.Bottom);
        return LooksLocked(screen,area,Forms.SystemInformation.VirtualScreen,clip.Bounds,cursor.Position,
            cursor.Hidden) && RemoteAppWindows.WindowAt(cursor.Position)==window && !DesktopInputTarget.ForegroundIsElevated();
    }

    internal static bool LooksLocked(Drawing.Rectangle screen,Drawing.Rectangle client,Drawing.Rectangle desktop,
        Drawing.Rectangle clip,Drawing.Point pointer,bool hidden)
    {
        if (client.Width<160 || client.Height<120 || !screen.Contains(pointer) || !client.Contains(pointer)) return false;
        bool centered=Math.Abs(pointer.X-client.Left-client.Width/2)<=3 &&
            Math.Abs(pointer.Y-client.Top-client.Height/2)<=3;
        // ClipCursor defaults to the entire virtual desktop, which on one
        // monitor is also a borderless game's client rect. That alone is not a lock.
        if (clip!=desktop && client.Contains(clip) && clip.Contains(pointer))
            return hidden || centered && clip.Width<=2 && clip.Height<=2;
        // Some engines warp to the centre every frame instead of clipping.
        return hidden && centered;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size,Flags;
        public nint Handle;
        public Drawing.Point Position;
        public readonly bool Hidden=>Flags==0 || Flags==1 && Handle==0;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left,Top,Right,Bottom;
        public readonly Drawing.Rectangle Bounds=>Drawing.Rectangle.FromLTRB(Left,Top,Right,Bottom);
    }
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window,out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window,ref Drawing.Point point);
}
