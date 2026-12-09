using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace CampusLink.App;

/// <summary>Actionable requests have their own taskbar windows, independent of the workbench.</summary>
internal sealed class DeviceRequestAlerts(Window workbench)
{
    private readonly List<PopupWindow> pending = [];
    internal event Action? Changed;
    internal int Count => pending.Count;
    internal bool Contains(Window window) => window is PopupWindow popup && pending.Contains(popup);

    internal bool OpenLatest()
    {
        if (pending.LastOrDefault() is not { } window) return false;
        DesktopActivation.Show(window);
        return true;
    }

    internal PopupWindow Create(string title, out StackPanel body, double width = 465)
    {
        var screen = SystemParameters.WorkArea;
        var window = new PopupWindow(title, Math.Min(width, screen.Width), owner: null)
        {
            Icon = workbench.Icon, ShowInTaskbar = true, ShowActivated = false, Topmost = true,
            ResizeMode = ResizeMode.CanMinimize, MaxHeight = screen.Height - 24,
            // Stagger concurrent requests so their title bars stay individually selectable.
            WindowStartupLocation = pending.Count == 0 ? WindowStartupLocation.CenterScreen : WindowStartupLocation.Manual
        };
        if (pending.LastOrDefault() is { } last)
        {
            window.Left = Math.Clamp(last.Left + 28, screen.Left, screen.Right - window.Width);
            window.Top = Math.Clamp(last.Top + 48, screen.Top, Math.Max(screen.Top, screen.Bottom - 330));
        }
        var frame = new StackPanel { Margin = new(22,4,22,18) };
        var stamp = new TextBlock { Text = $"收到于 {DateTime.Now:HH:mm:ss}", Margin = new(0,0,0,9) };
        stamp.SetResourceReference(FrameworkElement.StyleProperty, "Low");
        frame.Children.Add(stamp);
        frame.Children.Add(body = new StackPanel());
        window.Content = new ScrollViewer { Content = frame, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return window;
    }

    internal void Show(PopupWindow window)
    {
        pending.Add(window);
        window.Activated += (_, _) =>
        {
            Flash(window, 0);
            window.Topmost = false;
        };
        window.Closed += (_, _) =>
        {
            Flash(window, 0);
            pending.Remove(window);
            Changed?.Invoke();
        };
        window.Show();
        if (!window.IsActive) Flash(window, 2 | 12); // FLASHW_TRAY | FLASHW_TIMERNOFG
        Changed?.Invoke();
    }

    internal async Task<bool> AskAsync(string title, string detail, string accept, CancellationToken token,
        string reject = "拒绝")
    {
        token.ThrowIfCancellationRequested();
        var window = Create(title, out var body);
        Detail(body, detail);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions = Actions(body);
        Button(actions, reject, () => decision.TrySetResult(false));
        Button(actions, accept, () => decision.TrySetResult(true), primary: true);
        window.Closed += (_, _) => decision.TrySetResult(false);
        Show(window);
        try { return await decision.Task.WaitAsync(token); }
        finally { if (window.IsVisible) window.Close(); }
    }

    internal Offer ShowOffer(string title, string detail, string accept, Func<bool, Task> decide)
    {
        var window = Create(title, out var body);
        Detail(body, detail);
        var offer = new Offer(window);
        var actions = Actions(body);
        Button(actions, "拒绝", () => _ = Decide(false));
        Button(actions, accept, () => _ = Decide(true), primary: true);
        Show(window);
        return offer;

        async Task Decide(bool allow)
        {
            if (!actions.IsEnabled) return;
            actions.IsEnabled = false;
            try { await decide(allow); }
            finally { actions.IsEnabled = true; }
        }
    }

    internal sealed class Offer : IDisposable
    {
        private PopupWindow? window;
        internal Offer(PopupWindow window)
        {
            this.window = window;
            window.Closing += (_, e) =>
            {
                if (this.window is null || Application.Current.Dispatcher.HasShutdownStarted) return;
                e.Cancel = true;
                window.WindowState = WindowState.Minimized;
            };
            window.Closed += (_, _) => this.window = null;
        }

        public void Dispose()
        {
            var current = window;
            window = null;
            current?.Close();
        }
    }

    internal static void Detail(Panel body, string text) =>
        body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });

    internal static WrapPanel Actions(Panel body)
    {
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0,12,0,0) };
        body.Children.Add(actions);
        return actions;
    }

    internal static Button Button(Panel actions, string text, Action click, bool primary = false)
    {
        var button = new Button { Content = text, Margin = new(8,0,0,0) };
        if (primary) button.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
        button.Click += (_, _) => click();
        actions.Children.Add(button);
        return button;
    }

    private static void Flash(Window window, uint flags)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return;
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Handle = handle, Flags = flags };
        _ = FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        internal uint Size;
        internal nint Handle;
        internal uint Flags, Count, Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
