using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private const int LeftWin=0x5b, RightWin=0x5c, Tab=0x09, LeftAlt=0xa4;
    private const int ProbeMarker=0x434c5151;

    private static async Task KeyboardProbe(CancellationToken token)
    {
        if (!DesktopInputTarget.IsInteractiveDesktop()) throw new IOException("Run this probe on an unlocked Windows desktop.");
        var local=new List<int>();
        KeyboardObserver observe=(code,message,data) =>
        {
            if (code==0 && Marshal.ReadIntPtr(data,16)==ProbeMarker)
            {
                int vk=Marshal.ReadInt32(data);
                local.Add((Marshal.ReadInt32(data,8)&0x80)==0 ? vk : -vk);
                // Record events that would reach Windows without opening any shell UI in the probe.
                if (vk is LeftWin or RightWin or Tab or LeftAlt) return 1;
            }
            return NextKeyboardHook(0,code,message,data);
        };
        nint observer=InstallKeyboardHook(13,observe,GetCurrentModule(0),0);
        if (observer==0) throw new IOException("Could not install the keyboard probe observer.");
        var inputs=new List<DesktopInput>();
        var mouse=new List<DesktopInputKind>();
        NativePoint? originalCursor=null;
        DesktopViewer? viewer=null;
        try
        {
            viewer=await ShowViewer(false);
            var stage=RemoteStage(viewer);
            if (!stage.Focus()) throw new IOException("Could not focus the view-only stage.");
            await Keys(LeftWin,Tab,-Tab,-LeftWin);
            Assert([LeftWin,Tab,-Tab,-LeftWin],[]);

            var viewOnly=viewer;
            viewer=await ShowViewer(true);
            viewOnly.Close();
            stage=RemoteStage(viewer);
            PressMenu(viewer,"全屏");
            if (!stage.IsKeyboardFocused) throw new IOException("Could not focus the control stage.");
            await Keys(LeftWin,-LeftWin,RightWin,Tab,-Tab,-RightWin,LeftAlt,Tab,-Tab,-LeftAlt,'G','G',-'G');
            Assert([], [LeftWin,-LeftWin,RightWin,Tab,-Tab,-RightWin,LeftAlt,Tab,-Tab,-LeftAlt,'G','G',-'G']);

            await Keys(0x1b,-0x1b); // Local Escape must still exit fullscreen.
            Assert([0x1b,-0x1b],[]);
            if (viewer.WindowState==WindowState.Maximized) throw new IOException("Escape did not exit fullscreen.");
            await Keys(LeftWin,'R',-'R',-LeftWin);
            Assert([],[LeftWin,'R',-'R',-LeftWin]);
            await Keys(0x7a,-0x7a);
            Assert([0x7a,-0x7a],[]);
            if (viewer.WindowState!=WindowState.Maximized) throw new IOException("F11 did not toggle fullscreen.");

            await Keys(LeftWin);
            Assert([],[LeftWin]);
            PressMenu(viewer,"输入文字…");
            var box=Elements<TextBox>(viewer).Single();
            if (!box.IsKeyboardFocused || !inputs.SequenceEqual([new DesktopInput(DesktopInputKind.ReleaseAll)]))
                throw new IOException("Moving focus to local text did not release the remote modifier.");
            inputs.Clear();
            if (!stage.Focus()) throw new IOException("Could not restore stage focus.");
            await Keys(LeftWin,-LeftWin); // A held key's repeat/up cannot restart it on refocus.
            Assert([],[]);
            if (!box.Focus()) throw new IOException("Could not restore local text focus.");
            await Keys(LeftWin,Tab,-Tab,-LeftWin,'G',-'G');
            Assert([LeftWin,Tab,-Tab,-LeftWin,'G',-'G'],[]);
            if (!box.Text.Equals("g",StringComparison.OrdinalIgnoreCase))
                throw new IOException("Local text input was not restored.");
            if (!stage.Focus()) throw new IOException("Could not focus the stage for the display power test.");
            var point=stage.PointToScreen(new(stage.ActualWidth*.72,stage.ActualHeight*.56));
            if (!ReadGroupProbeCursor(out var saved) || !SetGroupProbeCursor((int)point.X,(int)point.Y))
                throw new IOException("The mouse probe could not enter the remote stage.");
            originalCursor=saved;
            await Keys(LeftWin);
            Assert([],[LeftWin]);
            await MouseButtons(2); // Hold left down across display off.
            AssertMouse(DesktopInputKind.MouseDown);
            NotifyDisplayPower(viewer,0);
            if (!inputs.SequenceEqual([new DesktopInput(DesktopInputKind.ReleaseAll)]) || !stage.IsKeyboardFocused)
                throw new IOException("Display off did not release the remote modifier while retaining viewer focus.");
            inputs.Clear();
            await Keys(LeftWin,-LeftWin,Tab,-Tab);
            Assert([Tab,-Tab],[]);
            await MouseButtons(4,2,4);
            AssertMouse();
            NotifyDisplayPower(viewer,1);
            await Keys(LeftWin,-LeftWin);
            Assert([LeftWin,-LeftWin],[]);
            await MouseButtons(2,4,0x800);
            AssertMouse();
            Press(viewer,"恢复键鼠控制");
            await Keys(LeftWin,-LeftWin);
            Assert([],[LeftWin,-LeftWin]);
            await MouseButtons(2,4,0x800);
            AssertMouse(DesktopInputKind.MouseDown,DesktopInputKind.MouseUp,DesktopInputKind.Wheel);
            Console.WriteLine("PASS native keyboard and mouse: display off releases holds; wake inputs stay local; both resume after confirmation");
        }
        finally
        {
            viewer?.Close();
            if (originalCursor is { } pos) SetGroupProbeCursor(pos.X,pos.Y);
            RemoveKeyboardHook(observer);
            GC.KeepAlive(observe);
        }

        async Task<DesktopViewer> ShowViewer(bool control)
        {
            var view=new DesktopViewer("键盘测试",input =>
            {
                if (input.Kind is DesktopInputKind.KeyDown or DesktopInputKind.KeyUp or DesktopInputKind.ReleaseAll) inputs.Add(input);
                else if (input.Kind is DesktopInputKind.MouseDown or DesktopInputKind.MouseUp or DesktopInputKind.Wheel) mouse.Add(input.Kind);
            },_=>true,()=>{},_=>{},_=>{},_=>{});
            view.Accepted(control,true);
            view.Show();
            view.ShowFrame(new DesktopRegion(64,36,0,0,64,36),new byte[64*36*4]);
            view.Activate();
            var handle=new WindowInteropHelper(view).Handle;
            if (GetForegroundWindow()!=handle) Console.WriteLine("Click the 键盘测试 viewer window to run the keyboard probe.");
            while (GetForegroundWindow()!=handle) await Task.Delay(50,token);
            return view;
        }

        static Border RemoteStage(DesktopViewer view) =>
            Elements<Border>(view).Single(x=>AutomationProperties.GetName(x)=="远程屏幕");

        static void PressMenu(DesktopViewer view,string caption) =>
            Elements<Button>(view).Single(x=>Equals(x.Content,"⋯")).ContextMenu.Items.OfType<MenuItem>()
                .Single(x=>Equals(x.Header,caption)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        async Task Keys(params int[] transitions)
        {
            var batch=transitions.Select(value =>
            {
                int vk=Math.Abs(value);
                uint flags=(vk is LeftWin or RightWin ? 1u : 0u) | (value<0 ? 2u : 0u);
                return new ProbeInput { Type=1,Data=new() { Key=new() { Vk=(ushort)vk,Flags=flags,Extra=ProbeMarker } } };
            }).ToArray();
            if (InjectKeyboard((uint)batch.Length,batch,Marshal.SizeOf<ProbeInput>())!=batch.Length)
                throw new IOException("Windows declined the keyboard probe input.");
            await Task.Delay(100,token);
        }

        async Task MouseButtons(params uint[] flags)
        {
            if (viewer is null || GetForegroundWindow()!=new WindowInteropHelper(viewer).Handle)
                throw new IOException("The mouse probe viewer is no longer active.");
            foreach (uint action in flags)
            {
                var input=new ProbeInput { Type=0,Data=new() { Mouse=new() { Flags=action,Data=action==0x800 ? 120u : 0 } } };
                if (InjectKeyboard(1,[input],Marshal.SizeOf<ProbeInput>())!=1)
                    throw new IOException("Windows declined the mouse probe input.");
                await Task.Delay(40,token);
            }
        }

        void AssertMouse(params DesktopInputKind[] expected)
        {
            if (!mouse.SequenceEqual(expected)) throw new IOException("Mouse route mismatch: "+string.Join(", ",mouse));
            mouse.Clear();
        }

        void Assert(int[] expectedLocal,int[] expectedRemote)
        {
            var expected=expectedRemote.Select(v=>new DesktopInput(v<0 ? DesktopInputKind.KeyUp : DesktopInputKind.KeyDown,Detail:Math.Abs(v)));
            if (!local.SequenceEqual(expectedLocal) || !inputs.SequenceEqual(expected))
                throw new IOException($"Keyboard route mismatch. Local: {string.Join(", ",local)}; remote: {string.Join(", ",inputs)}");
            local.Clear();
            inputs.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProbeInput { public uint Type; public ProbeInputUnion Data; }
    [StructLayout(LayoutKind.Explicit)]
    private struct ProbeInputUnion
    {
        [FieldOffset(0)] public ProbeKey Key;
        [FieldOffset(0)] public ProbeMouse Mouse;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProbeKey { public ushort Vk,Scan; public uint Flags,Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProbeMouse { public int X,Y; public uint Data,Flags,Time; public nint Extra; }
    private delegate nint KeyboardObserver(int code,nint message,nint data);
    [DllImport("user32.dll",EntryPoint="SendInput")]
    private static extern uint InjectKeyboard(uint count,ProbeInput[] input,int size);
    [DllImport("user32.dll",EntryPoint="SetWindowsHookExW")]
    private static extern nint InstallKeyboardHook(int type,KeyboardObserver callback,nint module,uint thread);
    [DllImport("user32.dll",EntryPoint="CallNextHookEx")]
    private static extern nint NextKeyboardHook(nint hook,int code,nint message,nint data);
    [DllImport("user32.dll",EntryPoint="UnhookWindowsHookEx")]
    private static extern bool RemoveKeyboardHook(nint hook);
    [DllImport("kernel32.dll",EntryPoint="GetModuleHandleW")]
    private static extern nint GetCurrentModule(nint name);
}
