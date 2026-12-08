using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace CampusLink.App;

/// <summary>Observes the Explorer/desktop drag image, not files or clipboard contents.</summary>
internal sealed class ShellDragMonitor : IDisposable
{
    private readonly DispatcherTimer clock = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(45) };
    private bool pressed, shellSource, dragging;
    private long endedAt;
    private readonly Action<bool> changed;

    public ShellDragMonitor(Action<bool> changed)
    {
        this.changed = changed;
        clock.Tick += (_, _) => Poll();
    }

    public void Enable(bool enable)
    {
        if (enable) { clock.Start(); return; }
        clock.Stop();
        pressed = shellSource = false;
        Finish();
    }

    private void Poll()
    {
        bool down = GetAsyncKeyState(0x01) < 0 || GetAsyncKeyState(0x02) < 0;
        if (down && !pressed)
        {
            if (dragging) Finish();
            shellSource = GetCursorPos(out var point) && IsShell(WindowFromPoint(point));
        }
        pressed = down;
        bool active = down && shellSource && DragImageVisible();
        if (active)
        {
            endedAt = 0;
            if (!dragging) { dragging = true; changed(true); }
        }
        else if (dragging)
        {
            // Let OLE finish delivering Drop after the physical button is released.
            if (endedAt == 0) endedAt = Environment.TickCount64;
            else if (Environment.TickCount64 - endedAt >= 225) Finish();
        }
    }

    private void Finish()
    {
        endedAt = 0;
        if (!dragging) return;
        dragging = false;
        changed(false);
    }

    private static bool DragImageVisible()
    {
        for (nint window = 0; (window = FindWindowEx(0, window, "SysDragImage", null)) != 0;)
            if (IsWindowVisible(window)) return true;
        return false;
    }

    private static bool IsShell(nint window)
    {
        if (window == 0) return false;
        var name = new StringBuilder(64);
        GetClassName(GetAncestor(window, 2), name, name.Capacity); // GA_ROOT
        return name.ToString() is "CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW";
    }

    public void Dispose() => Enable(false);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int size);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string name, string? title);
}
