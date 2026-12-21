using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace CampusLink.App;

internal sealed class DesktopInputTarget(Drawing.Rectangle monitor)
{
    internal const int InjectionMarker = 0x434c4b42;
    private readonly Drawing.Rectangle desktop = Forms.SystemInformation.VirtualScreen;
    private readonly HashSet<int> keys = [], buttons = [];

    internal static bool CanControl
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    internal void Apply(DesktopInput input,RemoteAppWindows.Target? surface=null,Drawing.Size size=default)
    {
        if (input.Kind == DesktopInputKind.ReleaseAll) { Release(); return; }
        if (surface is not null && (!surface.Available ||
            RemoteAppWindows.Foreground!=surface.Handle && input.Kind!=DesktopInputKind.MouseDown))
        {
            Release();
            return;
        }
        if (input.Kind is DesktopInputKind.KeyDown or DesktopInputKind.KeyUp)
        {
            bool down = input.Kind == DesktopInputKind.KeyDown;
            int code = input.Detail;
            if (!down && !keys.Contains(code)) return;
            // Avoid typing blindly into an application on a monitor that is not shared.
            if (down && surface is null && !ForegroundOnSharedMonitor()) return;
            if (Submit([Key(code,!down)]))
            {
                if (down) keys.Add(code);
                else keys.Remove(code);
            }
            return;
        }

        var area=monitor;
        if (surface is not null)
        {
            if (RemoteAppWindows.CaptureBounds(surface.Handle,size) is not { } current)
            {
                if (input.Kind==DesktopInputKind.MouseUp) Release();
                return;
            }
            area=current;
        }
        int x = area.X + (int)((long)(area.Width-1) * input.X / 65535);
        int y = area.Y + (int)((long)(area.Height-1) * input.Y / 65535);
        if (surface is not null && RemoteAppWindows.WindowAt(new(x,y))!=surface.Handle)
        {
            if (input.Kind==DesktopInputKind.MouseUp) Release();
            return;
        }
        int absX = (int)(((long)(x-desktop.X)*65536+32768) / Math.Max(1,desktop.Width));
        int absY = (int)(((long)(y-desktop.Y)*65536+32768) / Math.Max(1,desktop.Height));
        var move = Mouse(0xc001,0,absX,absY); // pixel-center, absolute virtual-desktop coordinates
        if (input.Kind == DesktopInputKind.Move) Submit([move]);
        else if (input.Kind == DesktopInputKind.Wheel) Submit([move,Mouse(0x800,unchecked((uint)input.Detail))]);
        else
        {
            int button = input.Detail;
            bool down = input.Kind == DesktopInputKind.MouseDown;
            if (buttons.Contains(button) == down) return;
            uint count = SendInput(2,[move,Button(button,down)],Marshal.SizeOf<NativeInput>());
            if (count == 2)
            {
                if (down) buttons.Add(button);
                else buttons.Remove(button);
            }
        }
    }

    internal void TypeText(string text)
    {
        if (!ForegroundOnSharedMonitor()) return;
        var inputs=new NativeInput[text.Length*2];
        for (int i=0;i<text.Length;i++)
        {
            inputs[2*i]=Unicode(text[i],4);
            inputs[2*i+1]=Unicode(text[i],6);
        }
        Submit(inputs);
    }

    private static NativeInput Unicode(char unit,uint flags) =>
        new() { Type=1,Union=new() { Key=new() { Scan=unit,Flags=flags,Extra=InjectionMarker } } };

    public void Release()
    {
        if (keys.Count + buttons.Count == 0) return;
        NativeInput[] inputs = [.. keys.Select(k=>Key(k,true)), .. buttons.Select(b=>Button(b,false))];
        Submit(inputs);
        keys.Clear();
        buttons.Clear();
    }

    private bool ForegroundOnSharedMonitor()
    {
        IntPtr hwnd = GetForegroundWindow();
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        var hMonitor = MonitorFromWindow(hwnd,0);
        return hMonitor != IntPtr.Zero && GetMonitorInfo(hMonitor,ref info) &&
            monitor == Drawing.Rectangle.FromLTRB(info.Left,info.Top,info.Right,info.Bottom);
    }

    internal static string? MonitorIdentity(Forms.Screen screen)
    {
        var display=new DisplayDevice { Size=Marshal.SizeOf<DisplayDevice>() };
        if (!EnumDisplayDevices(screen.DeviceName,0,ref display,1) || string.IsNullOrWhiteSpace(display.Id)) return null;
        return screen.DeviceName+"|"+display.Id+"|"+screen.Bounds.ToString();
    }

    internal static bool IsInteractiveDesktop()
    {
        IntPtr handle = OpenInputDesktop(0,false,1);
        if (handle == IntPtr.Zero) return false;
        try
        {
            var name = new System.Text.StringBuilder(32);
            return GetUserObjectInformation(handle,2,name,name.Capacity*2,out _) &&
                string.Equals(name.ToString(),"Default",StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(handle); }
    }

    // OpenInputDesktop can also fail on a UAC prompt. Only WTS can confirm a locked session.
    internal static bool IsSessionLocked()
    {
        const int currentSession=-1, sessionInfoEx=25;
        if (!WTSQuerySessionInformationW(0,currentSession,sessionInfoEx,out var data,out int size)) return false;
        try
        {
            // WTSINFOEXW level 1: the union is 8-byte aligned, then SessionId, State, Flags.
            return size>=20 && Marshal.ReadInt32(data)==1 && Marshal.ReadInt32(data,16)==0;
        }
        finally { WTSFreeMemory(data); }
    }

    [DllImport("wtsapi32.dll")]
    private static extern bool WTSQuerySessionInformationW(nint server,int session,int info,out nint buffer,out int bytes);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint buffer);

    internal static bool ForegroundIsElevated()
    {
        var window=GetForegroundWindow();
        return GetWindowThreadProcessId(window,out uint process)!=0 && IsProcessElevated(process);
    }

    // Query only. In particular, do not infer elevation from a failed input event or a window title.
    internal static bool IsProcessElevated(uint process)
    {
        using var handle=OpenProcess(0x1000,false,process); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle.IsInvalid || !OpenProcessToken(handle,8,out var token)) return false; // TOKEN_QUERY
        using (token)
            return GetTokenInformation(token,20,out uint elevated,sizeof(uint),out _) && elevated!=0; // TokenElevation
    }

    internal static void CursorPosition(Drawing.Rectangle monitor, Span<byte> body)
    {
        NativePoint position = default;
        var visible = GetCursorPos(out position) && monitor.Contains(position.X,position.Y);
        body[0] = visible ? (byte)1 : (byte)0;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(body[1..],visible ? Normalize(position.X-monitor.Left,monitor.Width) : (ushort)0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(body[3..],visible ? Normalize(position.Y-monitor.Top,monitor.Height) : (ushort)0);
    }

    private static ushort Normalize(int position,int size) => (ushort)Math.Clamp((position*65535L + (size-1)/2)/Math.Max(1,size-1),0,65535);

    private static NativeInput Button(int number,bool down) => number switch
    {
        1 => Mouse(down ? 0x02u : 0x04u),
        2 => Mouse(down ? 0x08u : 0x10u),
        3 => Mouse(down ? 0x20u : 0x40u),
        _ => Mouse(down ? 0x80u : 0x100u,(uint)(number-3))
    };
    private static NativeInput Mouse(uint flags,uint data=0,int x=0,int y=0) =>
        new() { Union = new() { Mouse = new() { X=x,Y=y,Flags=flags,Data=data } } };
    private static NativeInput Key(int code,bool up)
    {
        uint extended = code is >= 0x21 and <= 0x2e or 0x5b or 0x5c or 0x5d or 0x6f or 0x90 or 0xa3 or 0xa5 ? 1u : 0;
        return new() { Type=1,Union=new() { Key=new() { VirtualKey=(ushort)code,Flags=extended | (up ? 2u : 0),Extra=InjectionMarker } } };
    }
    private static bool Submit(NativeInput[] inputs) => SendInput((uint)inputs.Length,inputs,Marshal.SizeOf<NativeInput>()) == inputs.Length;

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string RegistryKey;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X,Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo
    {
        public uint Size;
        public int Left,Top,Right,Bottom,WorkLeft,WorkTop,WorkRight,WorkBottom;
        public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeInput { public uint Type; public InputUnion Union; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyInput Key;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X,Y; public uint Data,Flags,Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyInput { public ushort VirtualKey,Scan; public uint Flags,Time; public IntPtr Extra; }
    [DllImport("user32.dll",SetLastError=true)] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window,out uint process);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access,bool inherit,uint process);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token,int kind,
        out uint value,int size,out int required);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd,uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor,ref MonitorInfo info);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool EnumDisplayDevices(string device,uint index,ref DisplayDevice display,uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint access);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr handle,int index,System.Text.StringBuilder value,int length,out int needed);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr handle);
}
