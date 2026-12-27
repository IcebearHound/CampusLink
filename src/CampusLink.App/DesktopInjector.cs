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

    internal static bool CanControl
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    internal void ApplyDesktop(DesktopInput input)
    {
        if (input.Kind==DesktopInputKind.ReleaseAll) { Release(); return; }
        if (input.Kind is DesktopInputKind.KeyDown or DesktopInputKind.KeyUp) { ApplyKey(input,true); return; }
        DesktopPosition(input,out int x,out int y);
        ApplyPointer(input,x,y);
    }

    protected void DesktopPosition(DesktopInput input,out int x,out int y) => Position(input,monitor,out x,out y);

    protected static void Position(DesktopInput input,Drawing.Rectangle area,out int x,out int y)
    {
        x=area.X + (int)((long)(area.Width-1) * input.X / 65535);
        y=area.Y + (int)((long)(area.Height-1) * input.Y / 65535);
    }

    protected void ApplyKey(DesktopInput input,bool checkMonitor)
    {
        bool down = input.Kind == DesktopInputKind.KeyDown;
        int code = input.Detail;
        if (!down && !keys.Contains(code)) return;
        // Avoid typing blindly into an application on a monitor that is not shared.
        if (down && checkMonitor && !ForegroundOnSharedMonitor()) return;
        if (Submit([Key(code,!down)]))
        {
            if (down) keys.Add(code);
            else keys.Remove(code);
        }
    }

    protected void ApplyPointer(DesktopInput input,int x,int y)
    {
        int absX = (int)(((long)(x-desktop.X)*65536+32768) / Math.Max(1,desktop.Width));
        int absY = (int)(((long)(y-desktop.Y)*65536+32768) / Math.Max(1,desktop.Height));
        var move = Mouse(0xc001,0,absX,absY); // pixel-center, absolute virtual-desktop coordinates
        if (input.Kind == DesktopInputKind.Move) Submit([move]);
        else ApplyPointerAction(input,move);
    }

    protected void ApplyPointerAction(DesktopInput input) => ApplyPointerAction(input,null);

    private void ApplyPointerAction(DesktopInput input,NativeInput? move)
    {
        bool SendAction(NativeInput action) => move is { } position ? Submit([position,action]) : Submit([action]);
        if (input.Kind == DesktopInputKind.Wheel) SendAction(Mouse(0x800,unchecked((uint)input.Detail)));
        else
        {
            int button = input.Detail;
            bool down = input.Kind == DesktopInputKind.MouseDown;
            if (buttons.Contains(button) == down) return;
            if (SendAction(Button(button,down)))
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
        new() { Type=1,Union=new() { Key=new() { Scan=unit,Flags=flags,Extra=(IntPtr)InjectionMarker } } };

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
    private static bool Submit(NativeInput[] inputs) => SendInput((uint)inputs.Length,inputs,Marshal.SizeOf<NativeInput>()) == inputs.Length;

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
    [DllImport("user32.dll")] protected static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd,uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor,ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint access);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr handle,int index,System.Text.StringBuilder value,int length,out int needed);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr handle);
}
