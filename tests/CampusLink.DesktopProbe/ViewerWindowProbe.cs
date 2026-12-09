using System;
using System.ComponentModel;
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
using CampusLink.UI;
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
            string[] buttonNames=["最小化","退出全屏","关闭远程桌面"];
            var controls=buttonNames.Select(name=>Elements<Button>(viewer).Single(b=>AutomationProperties.GetName(b)==name)).ToArray();
            var initial=Bounds();
            var caption=stage.PointToScreen(new(stage.ActualWidth/2,-12));
            if (viewer.WindowStyle!=WindowStyle.SingleBorderWindow || viewer.ResizeMode!=ResizeMode.CanResize ||
                Hit((int)caption.X,(int)caption.Y)!=2 || Hit(initial.Right-2,(initial.Top+initial.Bottom)/2)!=11 ||
                controls.Any(button=>button.IsVisible))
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
            var fileHeading=Elements<TextBlock>(viewer).Single(t=>t.Text=="目标共享文件");
            var closeCorner=controls[2].TranslatePoint(new(controls[2].ActualWidth,controls[2].ActualHeight),viewer);
            var controlPositions=controls.Select(b=>b.TranslatePoint(new(0,0),viewer).X).ToArray();
            if (viewer.WindowState!=WindowState.Maximized || viewer.WindowStyle!=WindowStyle.None ||
                viewer.ResizeMode!=ResizeMode.NoResize || controls.Any(button=>!button.IsVisible ||
                    button.Content is not Glyph glyph || glyph.ActualWidth>=16 || glyph.ActualHeight>=16) ||
                full.Left!=screen.Left || full.Top!=screen.Top || full.Right!=screen.Right || full.Bottom!=screen.Bottom)
                throw new IOException($"Fullscreen must cover the monitor and show compact window controls; got {full}, expected {screen}.");
            if (viewer.ActualWidth-closeCorner.X is <0 or >24 ||
                closeCorner.Y>fileHeading.TranslatePoint(new(0,0),viewer).Y ||
                !(controlPositions[0]<controlPositions[1] && controlPositions[1]<controlPositions[2]))
                throw new IOException("The window controls must be ordered −, □, × in the top right, clear of the files pane.");
            if (preview is not null) await SaveWindow(viewer,Path.ChangeExtension(preview,".full.png"));

            InvokeButton(viewer,"最小化");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (viewer.WindowState!=WindowState.Minimized || !viewer.ShowInTaskbar)
                throw new IOException("The fullscreen minimize button did not keep a restorable window.");
            SendMessage(hwnd,0x0112,0xf120,0); // WM_SYSCOMMAND / SC_RESTORE
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (viewer.WindowState!=WindowState.Maximized || Bounds()!=full || controls.Any(b=>!b.IsVisible))
                throw new IOException("Restoring from the taskbar must resume fullscreen.");

            InvokeButton(viewer,"退出全屏");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (viewer.WindowState!=WindowState.Normal || viewer.ResizeMode!=ResizeMode.CanResize ||
                controls.Any(b=>b.IsVisible) || Bounds()!=half)
                throw new IOException($"Leaving fullscreen did not restore the half-screen bounds; got {Bounds()}, expected {half}.");

            SendMessage(hwnd,0x0112,0xf030,0); // WM_SYSCOMMAND / SC_MAXIMIZE
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (viewer.WindowState!=WindowState.Maximized || viewer.WindowStyle!=WindowStyle.SingleBorderWindow || controls.Any(b=>b.IsVisible))
                throw new IOException("Native maximize must keep the title bar and stay distinct from fullscreen.");
            await ClickViewerMenu(viewer,"全屏");
            await ClickViewerMenu(viewer,"退出全屏");
            if (viewer.WindowState!=WindowState.Maximized || viewer.WindowStyle!=WindowStyle.SingleBorderWindow || controls.Any(b=>b.IsVisible))
                throw new IOException("Leaving fullscreen must also restore a previously maximized window.");
            SendMessage(hwnd,0x0112,0xf120,0); // WM_SYSCOMMAND / SC_RESTORE
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (viewer.WindowState!=WindowState.Normal || Bounds()!=half)
                throw new IOException("Native Restore lost the viewer's previous normal bounds.");

            await ClickViewerMenu(viewer,"全屏");
            bool closing=false;
            CancelEventHandler cancel=(_,e)=>closing=e.Cancel=true;
            viewer.Closing+=cancel;
            try
            {
                InvokeButton(viewer,"关闭远程桌面");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (!closing || !viewer.IsVisible || Bounds()!=full)
                    throw new IOException("The fullscreen close button must use the cancellable window close path.");
            }
            finally { viewer.Closing-=cancel; }

            Console.WriteLine("PASS fullscreen minimize, restore and close controls, native resize and half-screen bounds");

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
