using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace CampusLink.App;

internal sealed class DesktopInputTarget(Drawing.Rectangle monitor) : DesktopInjector(monitor)
{
    // The compatibility surface sends normalized desktop coordinates, not
    // relative motion. Use the physical pixel directly, without a second
    // virtual-desktop scaling pass or a synthesized absolute mouse move.
    internal void ApplyDirect(DesktopInput input)
    {
        if (input.Kind is DesktopInputKind.KeyDown or DesktopInputKind.KeyUp or DesktopInputKind.ReleaseAll)
        {
            ApplyDesktop(input);
            return;
        }
        DesktopPosition(input,out int x,out int y);
        if (!SetCursorPos(x,y) || !GetCursorPos(out var actual) || actual.X!=x || actual.Y!=y)
        {
            // Respect a real foreground clip. Never click at a different
            // location or leave a pressed button down on failure.
            if (input.Kind==DesktopInputKind.MouseUp) Release();
            return;
        }
        if (input.Kind!=DesktopInputKind.Move) ApplyPointerAction(input);
    }

    internal void Apply(DesktopInput input,RemoteAppWindows.Target? surface=null,Drawing.Size size=default)
    {
        if (input.Kind == DesktopInputKind.ReleaseAll) { Release(); return; }
        if (surface is null) { ApplyDesktop(input); return; }
        if (!surface.Available ||
            RemoteAppWindows.Foreground!=surface.Handle && input.Kind!=DesktopInputKind.MouseDown)
        {
            Release();
            return;
        }
        if (input.Kind is DesktopInputKind.KeyDown or DesktopInputKind.KeyUp) { ApplyKey(input,false); return; }
        if (RemoteAppWindows.CaptureBounds(surface.Handle,size) is not { } area)
        {
            if (input.Kind==DesktopInputKind.MouseUp) Release();
            return;
        }
        Position(input,area,out int x,out int y);
        if (RemoteAppWindows.WindowAt(new(x,y))!=surface.Handle)
        {
            if (input.Kind==DesktopInputKind.MouseUp) Release();
            return;
        }
        ApplyPointer(input,x,y);
    }

    internal static string? MonitorIdentity(Forms.Screen screen)
    {
        var display=new DisplayDevice { Size=Marshal.SizeOf<DisplayDevice>() };
        if (!EnumDisplayDevices(screen.DeviceName,0,ref display,1) || string.IsNullOrWhiteSpace(display.Id)) return null;
        return screen.DeviceName+"|"+display.Id+"|"+screen.Bounds.ToString();
    }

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
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window,out uint process);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access,bool inherit,uint process);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token,int kind,
        out uint value,int size,out int required);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool EnumDisplayDevices(string device,uint index,ref DisplayDevice display,uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x,int y);
}
