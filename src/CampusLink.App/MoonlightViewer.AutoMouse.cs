using System.Runtime.InteropServices;
using System.Windows.Interop;
using Forms=System.Windows.Forms;

namespace CampusLink.App;

internal sealed partial class MoonlightViewer
{
    private readonly MenuItem autoMouse=new()
    {
        Header="自动切换游戏鼠标",IsCheckable=true,Visibility=Visibility.Collapsed,
        ToolTip="游戏锁定鼠标时使用相对移动，释放后恢复桌面鼠标。手动切换会暂停自动识别。"
    };
    private bool? pointerLocked;
    private bool autoMousePaused;
    private long autoMousePending, nextAutoMouse;

    internal void SetPointerLock(bool? locked)
    {
        pointerLocked=locked;
        autoMouse.Visibility=locked.HasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void PauseAutoMouse()
    {
        autoMousePaused=true;
        nextAutoMouse=Environment.TickCount64+300;
    }

    private void TrackAutoMouse(bool streamActive)
    {
        long now=Environment.TickCount64;
        if (autoMousePending!=0)
        {
            // A native toggle is not idempotent. Never repeat one that V+ did not acknowledge.
            if (now-autoMousePending>2500)
            {
                autoMousePending=0;
                autoMouse.IsChecked=false;
                ShowMouseHint(true,"自动切换未确认，请在 ⋯ 中手动切换游戏鼠标。");
            }
            return;
        }
        if (directInput || !AutoMouse || pointerLocked is not { } locked || hud.Menu.IsOpen || hud.Dragging ||
            desktopCover.IsVisible || inputNotice.IsVisible || IsIconic(stream)) return;
        if (autoMousePaused)
        {
            // Ctrl+Alt+Shift+Z releases capture without changing mouse mode.
            // A short click may fall between tracking ticks. In relative mode
            // the local pointer disappears again once SDL has recaptured it.
            if (streamActive && PointerOverStream() && (GetAsyncKeyState(1)<0 ||
                GameMouse && now>=nextAutoMouse && StreamPointerLock.CursorHidden())) autoMousePaused=false;
            return;
        }
        if (locked==GameMouse || now<nextAutoMouse || GetAsyncKeyState(1)<0 || GetAsyncKeyState(2)<0 ||
            GetAsyncKeyState(0x10)<0 || GetAsyncKeyState(0x11)<0 || GetAsyncKeyState(0x12)<0 ||
            GetAsyncKeyState(0x4d)<0) return;

        // A one-time administrator grant must not be lost to an automatic switch.
        // A trusted helper can resume when the game returns to desktop input.
        if (sendSurface is not null && !automaticAdmin) return;
        if (!streamActive)
        {
            if (automaticAdmin && CanSendSurface && PointerOverStream()) _=SetForegroundWindow(stream);
            return;
        }
        if (locked && !PointerOverStream()) return;
        if (GetForegroundWindow()!=stream) return;
        autoMousePending=now;
        nextAutoMouse=now+1200;
        PostMouseToggle(stream);
    }

    private bool PointerOverStream()
    {
        var point=Forms.Cursor.Position;
        var window=RemoteAppWindows.WindowAt(point);
        if (window!=stream && !(automaticAdmin && window==new WindowInteropHelper(this).Handle)) return false;
        NativePoint origin=default;
        return ClientToScreen(stream,ref origin) && GetClientRect(stream,out var bounds) &&
            point.X>=origin.X && point.X<origin.X+bounds.Right && point.Y>=origin.Y && point.Y<origin.Y+bounds.Bottom;
    }

    // Send only V+'s fixed mouse-mode command to our SDL window. Do not use
    // global SendInput: a focus change must never type into another application.
    private static void PostMouseToggle(nint window)
    {
        ReadOnlySpan<int> keys=[0x11,0x12,0x10,0x4d]; // Ctrl+Alt+Shift+M
        int pressed=0;
        foreach (int key in keys)
        {
            if (!PostMessage(window,0x100,key,1 | (MapVirtualKey(key,0)<<16))) break;
            pressed++;
        }
        while (pressed>0)
        {
            int key=keys[--pressed];
            _=PostMessage(window,0x101,key,unchecked((int)0xc0000001) | (MapVirtualKey(key,0)<<16));
        }
    }

    [DllImport("user32.dll",EntryPoint="MapVirtualKeyW")] private static extern int MapVirtualKey(int key,int type);
}
