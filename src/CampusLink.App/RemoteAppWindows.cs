using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing=System.Drawing;

namespace CampusLink.App;

internal static partial class RemoteAppWindows
{
    internal const int Limit=24, CatalogLimit=256, OpenLimit=6, NameLimit=64, TitleLimit=160, IconSize=48, IconBytes=IconSize*IconSize*4;
    internal sealed record Entry(int Id,string App,string Title,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool Minimized=false);
    internal sealed record Target(Entry Entry,nint Handle,uint Process,uint Thread)
    {
        internal bool Exists => GetWindowThreadProcessId(Handle,out uint process)==Thread && process==Process;
        internal bool Shareable => Exists && IsWindowVisible(Handle) && !Cloaked(Handle) && !Protected(Handle);
        internal bool Minimized => IsIconic(Handle);
        internal bool Available => Shareable && !Minimized;

        internal bool OnScreen(Drawing.Rectangle? area) => area is null ||
            (Minimized ? System.Windows.Forms.Screen.FromHandle(Handle).Bounds==area :
                FrameBounds(Handle) is { } bounds && area.Value.Contains(bounds));

        internal Target? Popup(nint hwnd)
        {
            if (hwnd==0 || hwnd==Handle || !Owns(hwnd)) return null;
            return CaptureSurface(hwnd);
        }

        internal Target? ActivePopup(nint foreground) =>
            Popup(foreground) ?? (!IsWindowEnabled(Handle) ? Popup(GetWindow(Handle,6)) : null); // GW_ENABLEDPOPUP

        internal bool Owns(nint hwnd)
        {
            for (;hwnd!=0;hwnd=GetWindow(hwnd,4)) // GW_OWNER
                if (hwnd==Handle) return Exists;
            return false;
        }

        internal void Restore()
        {
            if (Shareable && Minimized) ShowWindowAsync(Handle,9); // SW_RESTORE, without blocking on the app
        }

        internal void Activate()
        {
            if (!Available) return;
            var popup=ActivePopup(GetLastActivePopup(Handle));
            nint window=popup?.Handle ?? Handle;
            if (Foreground!=window && !SetForegroundWindow(window))
                // Windows may reserve activation for the next user click. Raise the
                // selected window so that click can activate it normally.
                _=SetWindowPos(window,0,0,0,0,0,0x4013); // HWND_TOP, no activate/move/size, async
        }
    }

    internal static nint Foreground => GetForegroundWindow();

    internal static Target[] List(nint foreground,bool includeMinimized=false,Drawing.Rectangle? area=null,int limit=Limit)
    {
        var windows=new List<Target>();
        var applications=new Dictionary<uint,string>();
        // EnumWindows follows desktop Z order. Pin the app that was active before the consent prompt.
        Add(foreground);
        EnumWindows((hwnd,_)=> { if (hwnd!=foreground) Add(hwnd); return windows.Count<limit; },0);
        return windows.ToArray();

        void Add(nint hwnd)
        {
            uint thread=GetWindowThreadProcessId(hwnd,out uint pid);
            if (thread==0 || pid==Environment.ProcessId || hwnd==GetShellWindow() ||
                GetAncestor(hwnd,2)!=hwnd || !IsWindowVisible(hwnd) || !includeMinimized && IsIconic(hwnd) ||
                Cloaked(hwnd) || Protected(hwnd)) return;
            long exStyle=GetWindowLong(hwnd,-20);
            // An explicit WS_EX_APPWINDOW is on the taskbar even when the window has an owner.
            if ((exStyle&0x40000)==0 && ((exStyle&(0x80|0x08000000))!=0 || GetWindow(hwnd,4)!=0)) return;
            var text=new StringBuilder(TitleLimit+1);
            if (GetWindowText(hwnd,text,text.Capacity)==0 || text.ToString().Trim() is not {Length:>0} title) return;
            if (!applications.TryGetValue(pid,out var app))
            {
                string? path=ProcessPath(pid);
                app=path is null || string.Equals(Path.GetFileNameWithoutExtension(path),"ApplicationFrameHost",StringComparison.OrdinalIgnoreCase)
                    ? "应用窗口" : Path.GetFileNameWithoutExtension(path);
                if (path is not null && app!="应用窗口")
                    try { if (FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() is {Length:>0} label) app=label; }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (IOException) { }
                applications.Add(pid,app=Clip(app,NameLimit));
            }
            var target=new Target(new(windows.Count+1,app,Clip(title,TitleLimit),IsIconic(hwnd)),hwnd,pid,thread);
            if (target.OnScreen(area)) windows.Add(target);
        }
    }

    private static Target? CaptureSurface(nint hwnd,bool requireAvailable=true)
    {
        uint thread=GetWindowThreadProcessId(hwnd,out uint pid);
        var surface=new Target(new(0,"",""),hwnd,pid,thread);
        return thread!=0 && (!requireAvailable || surface.Available) ? surface : null;
    }

    // These prompts may appear on the normal desktop, separate from the app's HWND.
    // Identify the Windows binaries, not window titles supplied by an arbitrary app.
    internal static Target? SystemPrompt(nint hwnd)
    {
        if (hwnd==0 || !IsWindowVisible(hwnd)) return null;
        _=GetWindowThreadProcessId(hwnd,out uint process);
        if (ProcessPath(process) is not { } path) return null;
        var windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var system=Path.Combine(windows,"System32");
        var systemApps=Path.Combine(windows,"SystemApps")+Path.DirectorySeparatorChar;
        if (string.Equals(path,Path.Combine(system,"consent.exe"),StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path,Path.Combine(system,"NetworkUXBroker.exe"),StringComparison.OrdinalIgnoreCase) ||
            IsSystemApp("Microsoft.Windows.OOBENetworkConnectionFlow","OOBENetworkConnectionFlow.exe") ||
            IsSystemApp("Microsoft.Windows.OOBENetworkCaptivePortal","OOBENetworkCaptivePortal.exe"))
            return CaptureSurface(hwnd,requireAvailable:false);
        if (string.Equals(path,Path.Combine(system,"ShellHost.exe"),StringComparison.OrdinalIgnoreCase) &&
            WindowClass(hwnd)=="ControlCenterWindow" ||
            IsSystemApp("ShellExperienceHost","ShellExperienceHost.exe") &&
            WindowClass(hwnd)=="Windows.UI.Core.CoreWindow")
            return CaptureSurface(hwnd,requireAvailable:false);
        return null;

        bool IsSystemApp(string package,string executable) =>
            path.StartsWith(systemApps+package+"_",StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetFileName(path),executable,StringComparison.OrdinalIgnoreCase);
    }

    // WGC's optional compositor pass can include intersecting foreign tool windows.
    // Only turn it on while editing the foreground app, and only with its popups or IME UI above it.
    internal static bool CanIncludeSecondaryWindows(Target target)
    {
        if (Foreground!=target.Handle || FrameBounds(target.Handle) is not { } bounds) return false;
        bool found=false;
        for (nint window=GetWindow(target.Handle,3);window!=0;window=GetWindow(window,3)) // GW_HWNDPREV
        {
            if (!IsWindowVisible(window) || Cloaked(window) || FrameBounds(window) is not { } popup ||
                !bounds.IntersectsWith(popup)) continue;
            if ((GetWindowLong(window,-16)&unchecked((int)0x80000000))==0 && (GetWindowLong(window,-20)&0x80)==0) continue;
            if (Protected(window) || !target.Owns(window) && !IsImePopup(window,target.Process)) return false;
            found=true;
        }
        return found;
    }

    private static bool IsImePopup(nint hwnd,uint appProcess)
    {
        if (!WindowClass(hwnd).StartsWith("Microsoft.IME.UIManager.CandidateWindow.",StringComparison.Ordinal)) return false;
        _=GetWindowThreadProcessId(hwnd,out uint process);
        if (process==appProcess) return true;
        var windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return ProcessPath(process) is { } path &&
            (path.StartsWith(Path.Combine(windows,"System32","InputMethod")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path,Path.Combine(windows,"System32","ctfmon.exe"),StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.Combine(windows,"SystemApps","MicrosoftWindows.Client.CBS_"),StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetFileName(path),"TextInputHost.exe",StringComparison.OrdinalIgnoreCase));
    }

    private static string WindowClass(nint hwnd)
    {
        var windowClass=new StringBuilder(128);
        GetClassName(hwnd,windowClass,windowClass.Capacity);
        return windowClass.ToString();
    }

    internal static Drawing.Rectangle? FrameBounds(nint hwnd) =>
        DwmGetWindowBounds(hwnd,9,out var bounds,16)==0 && bounds.Right>bounds.Left && bounds.Bottom>bounds.Top
            ? Drawing.Rectangle.FromLTRB(bounds.Left,bounds.Top,bounds.Right,bounds.Bottom) : null;

    internal static Drawing.Rectangle? CaptureBounds(nint hwnd,Drawing.Size size)
    {
        if (FrameBounds(hwnd) is { } frame && frame.Size==size) return frame;
        if (GetWindowRect(hwnd,out var rect) && rect.Right-rect.Left==size.Width && rect.Bottom-rect.Top==size.Height)
            return new Drawing.Rectangle(new(rect.Left,rect.Top),size);
        return null;
    }

    internal static nint WindowAt(Drawing.Point point) => GetAncestor(WindowFromPoint(point),2);

    internal static bool IsFullscreenPopup(nint hwnd,Drawing.Rectangle? area) =>
        area is { } shared && hwnd!=0 && hwnd!=GetShellWindow() &&
        (GetWindowLong(hwnd,-16)&unchecked((int)0x80000000))!=0 && !Cloaked(hwnd) &&
        FrameBounds(hwnd) is { } bounds && bounds.Contains(shared);

    private static string Clip(string text,int length)
    {
        // Don't split a UTF-16 pair in a window title.
        int last=Math.Min(text.Length,length);
        if (last>0 && char.IsHighSurrogate(text[last-1])) last--;
        return last>0 ? text[..last] : "应用窗口";
    }

    internal static byte[]? ReadIcon(Target target)
    {
        if (!target.Shareable) return null;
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
        // Use the native 20 px frame rather than scaling the ICO's first (16 px) frame.
        var badge=WindowTaskbar.DesktopIcon.Decoder!.Frames.Single(frame=>frame.PixelWidth==20);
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
            dc.DrawImage(badge,new Rect(27,27,20,20));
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
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd,out Bounds bounds);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd,ref System.Drawing.Point point);

    private static bool Cloaked(nint hwnd) => DwmGetWindowAttribute(hwnd,14,out int cloaked,sizeof(int))==0 && cloaked!=0;
    private static bool Protected(nint hwnd) => GetWindowDisplayAffinity(hwnd,out uint affinity) && affinity!=0;

    private delegate bool EnumWindow(nint hwnd,nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback,nint data);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd,uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd,uint ident);
    [DllImport("user32.dll")] private static extern nint GetLastActivePopup(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd,int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd,nint after,int x,int y,int width,int height,uint flags);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Drawing.Point point);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(nint hwnd,StringBuilder name,int max);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetWindowLong(nint hwnd,int index);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint GetClassLongPtr(nint hwnd,int index);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetWindowText(nint hwnd,StringBuilder title,int max);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint SendMessageTimeout(nint hwnd,uint msg,nint wp,nint lp,uint flags,uint timeout,out nint result);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint hwnd,out uint affinity);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd,int attr,out int value,int size);
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access,bool inherit,uint pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] private static extern bool QueryFullProcessImageName(nint process,uint flags,StringBuilder path,ref int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
