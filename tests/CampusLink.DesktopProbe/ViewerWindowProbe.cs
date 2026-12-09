using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    private static async Task ViewerWindowLayout(string? preview)
    {
        var viewer=new DesktopViewer("窗口布局测试",_=>{},_=>true,()=>{},_=>{},_=>{},_=>{}) { ShowActivated=false };
        viewer.Show();
        try
        {
            await CheckCompact(viewer,null);
            viewer.Features(true,true);
            viewer.Accepted(false,false);
            const int width=1440, height=810;
            var scene=Scene(1);
            scene.Measure(new(width,height));
            scene.Arrange(new(0,0,width,height));
            var frame=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            frame.Render(scene);
            var pixels=new byte[width*height*4];
            frame.CopyPixels(pixels,width*4,0);
            viewer.ShowFrame(new DesktopRegion(width,height,0,0,width,height),pixels,DesktopPixels.H264);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var hwnd=new WindowInteropHelper(viewer).Handle;
            var display=Forms.Screen.FromHandle(hwnd);
            var stage=Elements<Border>(viewer).Single(b=>AutomationProperties.GetName(b)=="远程屏幕");
            var more=Elements<Button>(viewer).Single(b=>Equals(b.Content,"⋯"));
            var exit=Elements<Button>(viewer).Single(b=>Equals(b.Content,"退出全屏"));
            var initial=Bounds();
            var caption=stage.PointToScreen(new(stage.ActualWidth/2,-12));
            if (viewer.WindowStyle!=WindowStyle.SingleBorderWindow || viewer.ResizeMode!=ResizeMode.CanResize ||
                Hit((int)caption.X,(int)caption.Y)!=2 || Hit(initial.Right-2,(initial.Top+initial.Bottom)/2)!=11 || exit.IsVisible)
                throw new IOException("The active viewer must have a draggable native caption and resizable frame.");

            var area=display.WorkingArea;
            if (!SetWindowPos(hwnd,0,area.Left,area.Top,area.Width/2,area.Height,0x14))
                throw new IOException("Could not size the viewer to a half-screen work area.");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var half=Bounds();
            if (half.Right-half.Left!=area.Width/2 || half.Bottom-half.Top!=area.Height ||
                viewer.WindowState!=WindowState.Normal || !more.IsVisible ||
                more.TranslatePoint(new Point(more.ActualWidth,0),stage).X>stage.ActualWidth)
                throw new IOException("The viewer cannot fit a half-screen window.");
            if (preview is not null) await SaveWindow(viewer,Path.ChangeExtension(preview,".half.png"));

            await ClickViewerMenu(viewer,"全屏");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var screen=display.Bounds;
            var full=Bounds();
            if (viewer.WindowState!=WindowState.Maximized || viewer.WindowStyle!=WindowStyle.None ||
                viewer.ResizeMode!=ResizeMode.NoResize || !exit.IsVisible ||
                exit.TranslatePoint(new Point(exit.ActualWidth,0),stage).X>stage.ActualWidth ||
                full.Left!=screen.Left || full.Top!=screen.Top || full.Right!=screen.Right || full.Bottom!=screen.Bottom)
                throw new IOException($"Fullscreen must cover the monitor and offer an exit; got {full}, expected {screen}.");
            if (preview is not null) await SaveWindow(viewer,Path.ChangeExtension(preview,".full.png"));

            exit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (viewer.WindowState!=WindowState.Normal || viewer.ResizeMode!=ResizeMode.CanResize ||
                exit.IsVisible || Bounds()!=half)
                throw new IOException($"Leaving fullscreen did not restore the half-screen bounds; got {Bounds()}, expected {half}.");

            SendMessage(hwnd,0x0112,0xf030,0); // WM_SYSCOMMAND / SC_MAXIMIZE
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (viewer.WindowState!=WindowState.Maximized || viewer.WindowStyle!=WindowStyle.SingleBorderWindow || exit.IsVisible)
                throw new IOException("Native maximize must keep the title bar and stay distinct from fullscreen.");
            await ClickViewerMenu(viewer,"全屏");
            await ClickViewerMenu(viewer,"退出全屏");
            if (viewer.WindowState!=WindowState.Maximized || viewer.WindowStyle!=WindowStyle.SingleBorderWindow || exit.IsVisible)
                throw new IOException("Leaving fullscreen must also restore a previously maximized window.");
            SendMessage(hwnd,0x0112,0xf120,0); // WM_SYSCOMMAND / SC_RESTORE
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (viewer.WindowState!=WindowState.Normal || Bounds()!=half)
                throw new IOException("Native Restore lost the viewer's previous normal bounds.");

            Console.WriteLine("PASS native caption and resize hit testing, half-screen size, fullscreen exit and maximized restore");

            nint Hit(int x,int y) => SendMessage(hwnd,0x0084,0,(nint)((y<<16)|(x&0xffff))); // WM_NCHITTEST
            (int Left,int Top,int Right,int Bottom) Bounds()
            {
                if (!GetWindowRect(hwnd,out var rect)) throw new IOException("Could not read viewer window bounds.");
                return (rect.Left,rect.Top,rect.Right,rect.Bottom);
            }
        }
        finally { viewer.Close(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ViewerRect { public int Left,Top,Right,Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd,out ViewerRect rect);
}
