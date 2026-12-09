using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CampusLink.App;

internal static class RemoteAppWindows
{
    internal const int Limit=24, NameLimit=64, TitleLimit=160, IconSize=48, IconBytes=IconSize*IconSize*4;
    internal sealed record Entry(int Id,string App,string Title);
    internal sealed record Target(Entry Entry,nint Handle,uint Process,uint Thread)
    {
        internal bool Exists => GetWindowThreadProcessId(Handle,out uint process)==Thread && process==Process;
        internal bool Available => Exists && IsWindowVisible(Handle) && !IsIconic(Handle) && !Cloaked(Handle) && !Protected(Handle);
    }

    internal static nint Foreground => GetForegroundWindow();

    internal static Target[] List(nint foreground)
    {
        var windows=new List<Target>();
        // EnumWindows follows desktop Z order. Pin the app that was active before the consent prompt.
        Add(foreground);
        EnumWindows((hwnd,_)=> { if (hwnd!=foreground) Add(hwnd); return windows.Count<Limit; },0);
        return windows.ToArray();

        void Add(nint hwnd)
        {
            uint thread=GetWindowThreadProcessId(hwnd,out uint pid);
            if (thread==0 || pid==Environment.ProcessId || hwnd==GetShellWindow() ||
                GetAncestor(hwnd,2)!=hwnd || !IsWindowVisible(hwnd) || IsIconic(hwnd) || Cloaked(hwnd) || Protected(hwnd)) return;
            long exStyle=GetWindowLong(hwnd,-20);
            if ((exStyle&0x80)!=0 || ((exStyle&0x40000)==0 && GetWindow(hwnd,4)!=0)) return;
            var text=new StringBuilder(TitleLimit+1);
            if (GetWindowText(hwnd,text,text.Capacity)==0 || text.ToString().Trim() is not {Length:>0} title) return;
            string? path=ProcessPath(pid);
            string app=string.IsNullOrEmpty(path) || string.Equals(Path.GetFileNameWithoutExtension(path),"ApplicationFrameHost",StringComparison.OrdinalIgnoreCase)
                ? "应用窗口" : Path.GetFileNameWithoutExtension(path);
            if (path is not null && app!="应用窗口")
                try { if (FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() is {Length:>0} label) app=label; }
                catch (System.ComponentModel.Win32Exception) { }
                catch (IOException) { }
            windows.Add(new(new(windows.Count+1,Clip(app,NameLimit),Clip(title,TitleLimit)),hwnd,pid,thread));
        }
    }

    private static string Clip(string text,int length)
    {
        // Don't split a UTF-16 pair in a window title.
        int last=Math.Min(text.Length,length);
        if (last>0 && char.IsHighSurrogate(text[last-1])) last--;
        return last>0 ? text[..last] : "应用窗口";
    }

    internal static byte[]? ReadIcon(Target target)
    {
        if (!target.Available) return null;
        var hwnd=target.Handle;
        // Never block indefinitely on a hung target window and never destroy its borrowed HICON.
        SendMessageTimeout(hwnd,0x7f,1,0,2,80,out var icon); // WM_GETICON, ICON_BIG
        if (icon==0) SendMessageTimeout(hwnd,0x7f,2,0,2,80,out icon); // ICON_SMALL2
        if (icon==0) icon=GetClassLongPtr(hwnd,-14); // GCLP_HICON
        if (icon==0) icon=GetClassLongPtr(hwnd,-34); // GCLP_HICONSM
        if (icon!=0 && TryIconBits(icon) is { } bits) return bits;
        if (ProcessPath(target.Process) is not { } path) return null;
        try
        {
            using var executable=System.Drawing.Icon.ExtractAssociatedIcon(path);
            return executable is null ? null : TryIconBits(executable.Handle);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or ExternalException) { return null; }
    }

    private static byte[]? TryIconBits(nint icon)
    {
        try
        {
            var image=Imaging.CreateBitmapSourceFromHIcon(icon,Int32Rect.Empty,BitmapSizeOptions.FromWidthAndHeight(IconSize,IconSize));
            var converted=new FormatConvertedBitmap(image,PixelFormats.Bgra32,null,0);
            var pixels=new byte[IconBytes];
            converted.CopyPixels(pixels,IconSize*4,0);
            return pixels;
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException) { return null; }
    }

    internal static BitmapSource BadgedIcon(byte[]? pixels)
    {
        var cl=BitmapFrame.Create(new Uri("pack://application:,,,/CampusLink;component/Assets/CampusLink.png"));
        ImageSource? app=pixels?.Length==IconBytes
            ? BitmapSource.Create(IconSize,IconSize,96,96,PixelFormats.Bgra32,null,pixels,IconSize*4)
            : null;
        var visual=new DrawingVisual();
        using (var dc=visual.RenderOpen())
        {
            if (app is not null) dc.DrawImage(app,new Rect(1,1,45,45));
            else
            {
                dc.DrawRoundedRectangle(Brushes.SlateGray,null,new Rect(2,5,43,35),7,7);
                dc.DrawRoundedRectangle(Brushes.WhiteSmoke,null,new Rect(6,13,35,23),3,3);
            }
            dc.DrawRoundedRectangle(Brushes.White,null,new Rect(26,26,22,22),5,5);
            dc.DrawImage(cl,new Rect(27,27,20,20));
        }
        var output=new RenderTargetBitmap(IconSize,IconSize,96,96,PixelFormats.Pbgra32);
        output.Render(visual);
        output.Freeze();
        return output;
    }

    private static string? ProcessPath(uint pid)
    {
        var process=OpenProcess(0x1000,false,pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process==0) return null;
        try
        {
            var path=new StringBuilder(1024);
            int length=path.Capacity;
            return QueryFullProcessImageName(process,0,path,ref length) ? path.ToString() : null;
        }
        finally { CloseHandle(process); }
    }

    internal static System.Drawing.Rectangle ClientCrop(nint hwnd,int width,int height)
    {
        var whole=new System.Drawing.Rectangle(0,0,width,height);
        // Custom title bars drawn in the client area remain intact. Only trim a native frame
        // when DWM and the capture item agree on the source bounds.
        if (DwmGetWindowBounds(hwnd,9,out var outer,16)!=0 || outer.Right-outer.Left!=width || outer.Bottom-outer.Top!=height ||
            !GetClientRect(hwnd,out var client)) return whole;
        var point=new System.Drawing.Point();
        if (!ClientToScreen(hwnd,ref point)) return whole;
        var crop=System.Drawing.Rectangle.Intersect(whole,new(point.X-outer.Left,point.Y-outer.Top,client.Right,client.Bottom));
        return crop.IsEmpty ? whole : crop;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left,Top,Right,Bottom; }
    [DllImport("dwmapi.dll",EntryPoint="DwmGetWindowAttribute")]
    private static extern int DwmGetWindowBounds(nint hwnd,int attr,out Bounds bounds,int size);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd,out Bounds bounds);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd,ref System.Drawing.Point point);

    private static bool Cloaked(nint hwnd) => DwmGetWindowAttribute(hwnd,14,out int cloaked,sizeof(int))==0 && cloaked!=0;
    private static bool Protected(nint hwnd) => GetWindowDisplayAffinity(hwnd,out uint affinity) && affinity!=0;

    private delegate bool EnumWindow(nint hwnd,nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback,nint data);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd,uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd,uint ident);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetWindowLong(nint hwnd,int index);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint GetClassLongPtr(nint hwnd,int index);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetWindowText(nint hwnd,StringBuilder title,int max);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint SendMessageTimeout(nint hwnd,uint msg,nint wp,nint lp,uint flags,uint timeout,out nint result);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint hwnd,out uint affinity);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd,int attr,out int value,int size);
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access,bool inherit,uint pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] private static extern bool QueryFullProcessImageName(nint process,uint flags,StringBuilder path,ref int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
