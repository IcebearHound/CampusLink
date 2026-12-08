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

            using var tray = new TrayMenu();
            tray.Items.Add("打开 CampusLink");
            tray.Items.Add("显示 / 隐藏小组件");
            tray.Items.Add("退出");
            var position = fixture.PointToScreen(new Point(90,90));
            tray.Show(new Drawing.Point((int)position.X,(int)position.Y));
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var r = tray.Bounds;
                if (tray.Region is null || tray.Region.IsVisible(0,0) || !tray.Region.IsVisible(r.Width/2,r.Height/2))
                    throw new IOException("The tray menu still has square window corners.");
                Capture(r,"tray-dark");
            }
            finally { tray.Close(); }
            Console.WriteLine("PASS real rounded window bounds, theme palettes, safe dismissal, confirmation, and rounded tray menu");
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
            var region = CreateRectRgn(0,0,0,0);
            try
            {
                if (GetWindowRgn(handle,region) == 0 || PtInRegion(region,0,0) ||
                    PtInRegion(region,r.Right-r.Left-1,r.Bottom-r.Top-1) ||
                    !PtInRegion(region,(r.Right-r.Left)/2,(r.Bottom-r.Top)/2))
                    throw new IOException("The dialog window itself has not been clipped to a rounded rectangle.");
            }
            finally { DeleteObject(region); }

            var cancel = Buttons(popup).Single(b => Equals(b.Content,"取消"));
            if (!cancel.IsDefault || !cancel.IsCancel) throw new IOException("Destructive confirmation is not safe by default.");
            Capture(Drawing.Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom),"confirm-"+theme);
            var button = Buttons(popup).Single(b => Equals(b.Content,buttonName) || AutomationProperties.GetName(b) == buttonName);
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            if (await flow.Task.WaitAsync(token) != accept) throw new IOException("Popup returned the wrong confirmation result.");
        }

        void Capture(Drawing.Rectangle area, string name)
        {
            if (captures is null) return;
            using var bitmap = new Drawing.Bitmap(area.Width,area.Height);
            using var graphics = Drawing.Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(area.Location,Drawing.Point.Empty,area.Size);
            bitmap.Save(Path.Combine(captures,name+".png"),Drawing.Imaging.ImageFormat.Png);
        }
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
    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")]
    private static extern bool PtInRegion(nint region, int x, int y);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
}
