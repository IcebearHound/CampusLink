using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.App;
using Drawing = System.Drawing;

internal static class PopupProbe
{
    internal static async Task RunAsync(string? captures, CancellationToken token)
    {
        if (captures is not null) Directory.CreateDirectory(captures);
        var fixture = new Window
        {
            Title = "CampusLink popup fixture", Width = 700, Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true,
            Background = new SolidColorBrush(Color.FromRgb(71,104,156))
        };
        fixture.Show();
        try
        {
            await CheckConfirmation(false, "light", "关闭窗口");
            Application.Current.Resources.MergedDictionaries[0] = new ResourceDictionary
            { Source = new("pack://application:,,,/CampusLink;component/Palettes/Dark.xaml") };
            await CheckConfirmation(true, "dark", "移除");
            var anchor = new Button { Content = "共享文件", Width = 175, Height = 40 };
            fixture.Content = anchor;
            var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
            var first = new MenuItem { Header = "保存文件" };
            menu.Items.Add(first);
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "移出本机共享区" });
            anchor.ContextMenu = menu;
            menu.IsOpen = true;
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                first.Focus();
                if (VisualTreeHelper.GetChild(menu,0) is not Border { CornerRadius.TopLeft: 10 })
                    throw new IOException("The WPF menu did not pick up the rounded popup surface.");
                if (captures is not null)
                {
                    var preview = new RenderTargetBitmap((int)Math.Ceiling(menu.ActualWidth),(int)Math.Ceiling(menu.ActualHeight),96,96,PixelFormats.Pbgra32);
                    preview.Render(menu);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(preview));
                    using var file = File.Create(Path.Combine(captures,"context-dark.png"));
                    png.Save(file);
                }
            }
            finally { menu.IsOpen = false; }

            Console.WriteLine("PASS real rounded window bounds, corner pixels in both palettes, safe dismissal and confirmation");
        }
        finally { fixture.Close(); }

        async Task CheckConfirmation(bool accept, string theme, string buttonName)
        {
            const string title = "移出本机共享区？";
            var flow = fixture.Dispatcher.InvokeAsync(() => PopupWindow.Confirm(fixture,title,
                "文件将从共享区移除。保留原文件；已接收的文件不受影响。","移除"));
            Window? popup;
            while ((popup = fixture.OwnedWindows.Cast<Window>().SingleOrDefault(w => w.Title == title && w.IsVisible)) is null)
                await Task.Delay(15,token);

            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var handle = new WindowInteropHelper(popup).Handle;
            if (!GetWindowRect(handle,out var r)) throw new IOException("Cannot read popup window bounds.");
            int width = r.Right-r.Left, height = r.Bottom-r.Top;
            using var bitmap = new Drawing.Bitmap(width,height);
            var region = CreateRectRgn(0,0,0,0);
            try
            {
                int shape = GetWindowRgn(handle,region);
                bool first = PtInRegion(region,0,0), last = PtInRegion(region,width-1,height-1);
                if (shape == 0 || first || last || !PtInRegion(region,width/2,height/2))
                    throw new IOException($"The {theme} dialog ({width}×{height}) was not clipped to a rounded rectangle: region {shape}, corners {first}/{last}.");

                // WPF layout can be idle before the desktop compositor presents its frame.
                DwmFlush();
                using (var graphics = Drawing.Graphics.FromImage(bitmap))
                    graphics.CopyFromScreen(r.Left,r.Top,0,0,bitmap.Size);

                var line = ((SolidColorBrush)popup.FindResource("Line")).Color;
                var panel = ((SolidColorBrush)popup.FindResource("Panel")).Color;
                var radius = (CornerRadius)popup.FindResource("PopupCornerRadius");
                int extent = (int)Math.Ceiling(radius.TopLeft * VisualTreeHelper.GetDpi(popup).DpiScaleX);
                if (!Matches(bitmap.GetPixel(width/2,extent),panel,panel))
                    throw new IOException($"The {theme} dialog panel is not visible in the screen capture.");

                foreach (int left in new[] { 0,width-extent })
                foreach (int top in new[] { 0,height-extent })
                for (int y = top; y < top+extent; y++)
                for (int x = left; x < left+extent; x++)
                {
                    if (!PtInRegion(region,x,y)) continue;
                    var pixel = bitmap.GetPixel(x,y);
                    if (!Matches(pixel,line,panel))
                        throw new IOException($"The {theme} dialog exposes unpainted pixels inside its rounded edge at ({x},{y}): {pixel}.");
                }

                int inset = extent/5;
                if (PtInRegion(region,inset,inset) || PtInRegion(region,width-1-inset,inset) ||
                    PtInRegion(region,inset,height-1-inset) || PtInRegion(region,width-1-inset,height-1-inset))
                    throw new IOException("The native window clips to a shallower curve than the visible border.");
            }
            finally { DeleteObject(region); }

            var cancel = Buttons(popup).Single(b => Equals(b.Content,"取消"));
            if (!cancel.IsDefault || !cancel.IsCancel) throw new IOException("Destructive confirmation is not safe by default.");
            if (captures is not null)
                bitmap.Save(Path.Combine(captures,$"confirm-{theme}.png"),Drawing.Imaging.ImageFormat.Png);
            var button = Buttons(popup).Single(b => Equals(b.Content,buttonName) || AutomationProperties.GetName(b) == buttonName);
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            if (await flow.Task.WaitAsync(token) != accept) throw new IOException("Popup returned the wrong confirmation result.");
        }

        static bool Matches(Drawing.Color pixel, Color first, Color second) =>
            Between(pixel.R,first.R,second.R) && Between(pixel.G,first.G,second.G) && Between(pixel.B,first.B,second.B);

        static bool Between(byte actual, byte first, byte second) =>
            actual >= Math.Min(first,second)-4 && actual <= Math.Max(first,second)+4;
    }

    private static System.Collections.Generic.IEnumerable<Button> Buttons(DependencyObject root)
    {
        if (root is Button button) yield return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Buttons(VisualTreeHelper.GetChild(root,i))) yield return child;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out WindowRect rect);
    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(nint window, nint region);
    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")]
    private static extern bool PtInRegion(nint region, int x, int y);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
}
