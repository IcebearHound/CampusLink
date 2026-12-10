using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace CampusLink.App;

// WPF keyboard events arrive too late to prevent Windows from handling shell shortcuts.
internal sealed class DesktopKeyboardCapture : IDisposable
{
    private readonly Dispatcher dispatcher;
    private readonly nint window;
    private readonly Func<bool> hasFocus;
    private readonly Func<int,bool> isLocalKey;
    private readonly Action<int,bool> forward;
    private readonly bool allowRepeat;
    private readonly KeyboardHook callback;
    private readonly Dictionary<int,int> captured = [];
    private nint hook;
    private int generation;

    internal DesktopKeyboardCapture(Dispatcher dispatcher,nint window,Func<bool> hasFocus,
        Func<int,bool> isLocalKey,Action<int,bool> forward,bool allowRepeat=true)
    {
        this.dispatcher=dispatcher;
        this.window=window;
        this.hasFocus=hasFocus;
        this.isLocalKey=isLocalKey;
        this.forward=forward;
        this.allowRepeat=allowRepeat;
        callback=OnKey;
    }

    internal bool Installed => hook!=0;

    internal bool TryInstall(bool prioritize=false)
    {
        if (!Installed || prioritize)
        {
            var next=SetWindowsHookEx(13,callback,GetModuleHandle(0),0); // WH_KEYBOARD_LL
            if (next!=0)
            {
                if (Installed) UnhookWindowsHookEx(hook);
                hook=next;
            }
        }
        return Installed;
    }

    // Keep ownership of suppressed physical presses until their up event, even across focus changes.
    // ReleaseAll already ends these presses remotely; repeats must not restart them on refocus.
    internal void Reset() => generation++;

    private bool IsTarget() => hasFocus() && GetForegroundWindow()==window;

    private nint OnKey(int code,nint message,nint data)
    {
        if (code==0 && (int)message is 0x100 or 0x101 or 0x104 or 0x105)
        {
            var key=Marshal.PtrToStructure<KeyboardEvent>(data);
            int vk=key.VirtualKey;
            bool down=(key.Flags&0x80)==0; // LLKHF_UP
            bool fromRemote=(key.Flags&0x10)!=0 && key.Extra==DesktopInputTarget.InjectionMarker;
            if (!fromRemote && vk is >0 and <=254 and not 0xe7) // VK_PACKET carries local Unicode, not a physical key.
            {
                if (captured.TryGetValue(vk,out int owner))
                {
                    if (!down) captured.Remove(vk);
                    if (owner==generation && IsTarget() && (!down || allowRepeat)) Queue(vk,down,owner);
                    return 1;
                }
                // Do not take over an auto-repeat whose initial press was delivered locally.
                if (down && IsTarget() && !isLocalKey(vk) && GetAsyncKeyState(vk)>=0)
                {
                    captured.Add(vk,generation);
                    Queue(vk,true,generation);
                    return 1;
                }
            }
        }
        return CallNextHookEx(0,code,message,data);
    }

    private void Queue(int vk,bool down,int owner)
    {
        // Keep transport work out of the Windows hook and discard queued events on focus loss.
        _=dispatcher.InvokeAsync(() =>
        {
            if (Installed && owner==generation && IsTarget()) forward(vk,down);
        },DispatcherPriority.Input);
    }

    public void Dispose()
    {
        if (!Installed) return;
        UnhookWindowsHookEx(hook);
        hook=0;
        captured.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardEvent
    {
        public int VirtualKey,ScanCode;
        public uint Flags,Time;
        public nint Extra;
    }

    private delegate nint KeyboardHook(int code,nint message,nint data);
    [DllImport("user32.dll",EntryPoint="SetWindowsHookExW")]
    private static extern nint SetWindowsHookEx(int type,KeyboardHook callback,nint module,uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook,int code,nint message,nint data);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll",EntryPoint="GetModuleHandleW")] private static extern nint GetModuleHandle(nint name);
}
