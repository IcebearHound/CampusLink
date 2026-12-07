using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace CampusLink.App;

public sealed record WidgetKey(int Modifiers, int Key)
{
    public static WidgetKey ShowDefault { get; } = new(3, 'W');
    public static WidgetKey PinDefault { get; } = new(3, 'T');
    public bool IsValid => Modifiers is 3 or 5 or 6 or 7 &&
        Key is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or (>= 0x70 and <= 0x7a);
}

internal sealed class WidgetShortcuts : IDisposable
{
    private readonly HwndSource source;
    private readonly Action<bool> invoke;
    private readonly Dictionary<bool, (int Id, WidgetKey Key)> active = [];
    private bool disposed;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    public WidgetShortcuts(Action<bool> invoke)
    {
        this.invoke = invoke;
        // A message-only HWND does not depend on the main window ever being shown.
        source = new HwndSource(new HwndSourceParameters("CampusLink.WidgetShortcuts") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        source.AddHook(Handle);
    }

    public bool Active(bool pin, WidgetKey? key) => key is not null && active.TryGetValue(pin, out var entry) && entry.Key == key;

    public string? TryChange(bool pin, WidgetKey? key)
    {
        if (key is { IsValid: false }) return "请选择有效的修饰键和按键。";
        if (Active(pin, key)) return null;
        var previous = active.GetValueOrDefault(pin);
        if (key is null)
        {
            if (previous.Id != 0) UnregisterHotKey(source.Handle, previous.Id);
            active.Remove(pin);
            return null;
        }
        int first = pin ? 2111 : 2101;
        int next = previous.Id == first ? first + 1 : first;
        // Register the replacement before releasing the working shortcut.
        if (!RegisterHotKey(source.Handle, next, (uint)key.Modifiers | 0x4000, (uint)key.Key))
            return Marshal.GetLastWin32Error() == 1409 ? "此组合已被其他程序或 Windows 占用。" : "Windows 无法启用这个快捷键。";
        if (previous.Id != 0) UnregisterHotKey(source.Handle, previous.Id);
        active[pin] = (next, key);
        return null;
    }

    private IntPtr Handle(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0312 || disposed) return IntPtr.Zero;
        foreach (var (pin, entry) in active)
        {
            var payload = (long)lParam;
            if ((int)wParam != entry.Id || ((payload >> 16) & 0xffff) != entry.Key.Key ||
                (payload & 0xf) != entry.Key.Modifiers) continue;
            handled = true;
            _ = source.Dispatcher.BeginInvoke(new Action(() => invoke(pin)));
            break;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (!source.IsDisposed)
        {
            foreach (var entry in active.Values) UnregisterHotKey(source.Handle, entry.Id);
            source.RemoveHook(Handle);
            source.Dispose();
        }
        active.Clear();
    }
}
