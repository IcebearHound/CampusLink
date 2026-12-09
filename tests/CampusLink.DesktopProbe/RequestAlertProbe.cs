using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.App;

internal static class RequestAlertProbe
{
    internal static async Task RunAsync(string? capture, CancellationToken token)
    {
        var workbench = new Window { Title = "CampusLink 请求测试" };
        var requests = new DeviceRequestAlerts(workbench);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        long started = Stopwatch.GetTimestamp();
        var decision = requests.AskAsync("设备连接请求", "「实验室电脑」请求连接。只允许你认识的设备。","允许连接",cancel.Token);
        var pairing = Find("设备连接请求");
        CheckWindow(pairing); // Visible in the call that delivered the request, without a timer or polling.
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var latency = Stopwatch.GetElapsedTime(started);
        if (workbench.IsVisible || decision.IsCompleted || !Contains<TextBlock>(pairing,t=>t.Text.StartsWith("收到于 ")))
            throw new IOException("The request opened its workbench, defaulted to a response, or omitted its arrival time.");
        if (capture is not null)
        {
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(pairing.ActualWidth),(int)Math.Ceiling(pairing.ActualHeight),
                96,96,PixelFormats.Pbgra32);
            bmp.Render(pairing);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using var file = File.Create(capture);
            png.Save(file);
        }
        bool? received = null;
        using var offer = requests.ShowOffer("接收文件请求","「实验室电脑」发来文件：资料.zip · 125 MB。","接收",
            allow=>{ received = allow; return Task.CompletedTask; });
        var transfer = Find("接收文件请求");
        CheckWindow(transfer);
        if (requests.Count != 2 || transfer.Top == pairing.Top)
            throw new IOException("Concurrent requests are not independently accessible.");
        transfer.Close();
        if (received is not null || transfer.WindowState != WindowState.Minimized || requests.Count != 2 ||
            !requests.OpenLatest() || transfer.WindowState != WindowState.Normal)
            throw new IOException("Closing the reminder must keep a pending offer available from the tray.");
        var button = Elements<Button>(transfer).Single(b=>Equals(b.Content,"接收"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (received != true) throw new IOException("The transfer action did not reach its own request.");
        offer.Dispose();

        cancel.Cancel();
        try { await decision; throw new IOException("A canceled request completed with a decision."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        if (requests.Count != 0 || requests.OpenLatest()) throw new IOException("A resolved request remained in the tray.");
        Console.WriteLine($"PASS local delivery to laid-out popup in {latency.TotalMilliseconds:N0} ms; native taskbar window, concurrent reminders, tray restore, decision and withdrawal");
        workbench.Close();
    }

    private static Window Find(string title) => Application.Current.Windows.OfType<Window>().Single(w=>w.Title==title);

    private static void CheckWindow(Window window)
    {
        const int ExtendedStyle = -20, TaskbarAppWindow = 0x40000;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0 || !window.IsVisible || window.Owner is not null || !window.ShowInTaskbar ||
            (GetWindowLong(hwnd, ExtendedStyle) & TaskbarAppWindow) == 0)
            throw new IOException("The request does not have an independent native taskbar entry.");
    }

    private static bool Contains<T>(DependencyObject root, Func<T,bool> match) where T:DependencyObject => Elements<T>(root).Any(match);

    private static System.Collections.Generic.IEnumerable<T> Elements<T>(DependencyObject root) where T:DependencyObject
    {
        if (root is T item) yield return item;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            foreach (var child in Elements<T>(VisualTreeHelper.GetChild(root,i))) yield return child;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint handle, int index);
}
