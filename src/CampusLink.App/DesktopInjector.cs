using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using CampusLink.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace CampusLink.App;

internal class DesktopInjector(Drawing.Rectangle monitor)
{
    internal const int InjectionMarker = 0x434c4b42;
    private readonly Drawing.Rectangle desktop = Forms.SystemInformation.VirtualScreen;
    private readonly HashSet<int> keys = [], buttons = [];
    private readonly System.Diagnostics.Stopwatch rejected=new();
    private bool releasePending;

    internal static bool CanControl
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    // Only a verified packet reaches this method. Windows can temporarily
    // refuse SendInput during a foreground/desktop transition. Never replay
    // a click or a key press. Release held input first, including on idle
    // pulses, and still fail closed on sustained submission failures.
    internal bool ApplyAuthorized(DesktopInput? input)
    {
        if (releasePending) Release();
        if (releasePending) return Rejected();
        if (!input.HasValue) return true;
        if (!ApplyDesktop(input.Value))
        {
            Release();
            return Rejected();
        }
        return true;

        bool Rejected()
        {
            if (!rejected.IsRunning) rejected.Start();
            return rejected.ElapsedMilliseconds<3000;
        }
    }

    internal bool ApplyDesktop(DesktopInput input)
    {
        if (input.Kind==DesktopInputKind.ReleaseAll) { Release(); return !releasePending; }
        if (input.Kind is DesktopInputKind.KeyDown or DesktopInputKind.KeyUp) return ApplyKey(input,true);
        Position(input,monitor,out int x,out int y);
        return ApplyPointer(input,x,y);
    }

    protected static void Position(DesktopInput input,Drawing.Rectangle area,out int x,out int y)
    {
        x=area.X + (int)((long)(area.Width-1) * input.X / 65535);
        y=area.Y + (int)((long)(area.Height-1) * input.Y / 65535);
    }

    protected bool ApplyKey(DesktopInput input,bool checkMonitor)
    {
        bool down = input.Kind == DesktopInputKind.KeyDown;
        int code = input.Detail;
        if (!down && !keys.Contains(code)) return true;
        // Avoid typing blindly into an application on a monitor that is not shared.
        if (down && checkMonitor && !ForegroundOnSharedMonitor()) return true;
        if (!Submit([Key(code,!down)])) return false;
        if (down) keys.Add(code);
        else keys.Remove(code);
        return true;
    }

    protected bool ApplyPointer(DesktopInput input,int x,int y)
    {
        int absX = (int)(((long)(x-desktop.X)*65536+32768) / Math.Max(1,desktop.Width));
        int absY = (int)(((long)(y-desktop.Y)*65536+32768) / Math.Max(1,desktop.Height));
        var move = Mouse(0xc001,0,absX,absY); // pixel-center, absolute virtual-desktop coordinates
        if (input.Kind == DesktopInputKind.Move) return Submit([move]);
        if (input.Kind == DesktopInputKind.Wheel) return Submit([move,Mouse(0x800,unchecked((uint)input.Detail))]);
        int button = input.Detail;
        bool down = input.Kind == DesktopInputKind.MouseDown;
        if (buttons.Contains(button) == down) return true;
        if (!Submit([move,Button(button,down)])) return false;
        if (down) buttons.Add(button);
        else buttons.Remove(button);
        return true;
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
        new() { Type=1,Union=new() { Key=new() { Scan=unit,Flags=flags,Extra=(IntPtr)InjectionMarker } } };

    public void Release()
    {
        if (keys.Count + buttons.Count == 0) return;
        NativeInput[] inputs = [.. keys.Select(k=>Key(k,true)), .. buttons.Select(b=>Button(b,false))];
        if (!Submit(inputs)) { releasePending=true; return; }
        releasePending=false;
        keys.Clear();
        buttons.Clear();
    }

    private bool ForegroundOnSharedMonitor() => OnMonitor(GetForegroundWindow(),monitor);

    protected static bool OnMonitor(nint hwnd,Drawing.Rectangle area)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        var hMonitor = MonitorFromWindow(hwnd,0);
        return hMonitor != IntPtr.Zero && GetMonitorInfo(hMonitor,ref info) &&
            area == Drawing.Rectangle.FromLTRB(info.Left,info.Top,info.Right,info.Bottom);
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
        return new() { Type=1,Union=new() { Key=new() { VirtualKey=(ushort)code,Flags=extended | (up ? 2u : 0),Extra=(IntPtr)InjectionMarker } } };
    }
    private bool Submit(NativeInput[] inputs)
    {
        if (!SubmitNative(inputs)) return false;
        rejected.Reset();
        return true;
    }

    internal virtual bool SubmitNative(NativeInput[] inputs)=>SendInput((uint)inputs.Length,inputs,Marshal.SizeOf<NativeInput>())==inputs.Length;

    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo
    {
        public uint Size;
        public int Left,Top,Right,Bottom,WorkLeft,WorkTop,WorkRight,WorkBottom;
        public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct NativeInput { public uint Type; public InputUnion Union; }
    [StructLayout(LayoutKind.Explicit)] internal struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyInput Key;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct MouseInput { public int X,Y; public uint Data,Flags,Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] internal struct KeyInput { public ushort VirtualKey,Scan; public uint Flags,Time; public IntPtr Extra; }
    [DllImport("user32.dll",SetLastError=true)] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [DllImport("user32.dll")] protected static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd,uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor,ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint access);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr handle,int index,System.Text.StringBuilder value,int length,out int needed);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr handle);
}
