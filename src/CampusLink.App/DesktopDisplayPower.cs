using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace CampusLink.App;

// Windows display power for this interactive session is independent of window focus.
internal sealed class DesktopDisplayPower : IDisposable
{
    private static readonly Guid SessionDisplayStatus=new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    private static readonly Guid ConsoleDisplayState=new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private readonly HwndSource source;
    private readonly Action<bool> changed;
    private readonly bool observeConsole;
    private readonly nint sessionRegistration,consoleRegistration;
    private bool sessionOff,consoleOff;

    internal DesktopDisplayPower(HwndSource source,Action<bool> changed)
    {
        this.source=source;
        this.changed=changed;
        observeConsole=OnPhysicalConsole;
        source.AddHook(PowerMessage);
        sessionRegistration=RegisterPowerSettingNotification(source.Handle,in SessionDisplayStatus,0);
        if (observeConsole) consoleRegistration=RegisterPowerSettingNotification(source.Handle,in ConsoleDisplayState,0);
    }

    internal bool Registered=>sessionRegistration!=0 || consoleRegistration!=0;

    internal static bool OnPhysicalConsole
    {
        get
        {
            using var current=Process.GetCurrentProcess();
            return (uint)current.SessionId==WTSGetActiveConsoleSessionId();
        }
    }

    private nint PowerMessage(nint hwnd,int message,nint wParam,nint lParam,ref bool handled)
    {
        // POWERBROADCAST_SETTING: GUID, DWORD payload length, DWORD display state.
        if (message!=0x218 || wParam!=0x8013 || lParam==0 || Marshal.ReadInt32(lParam,16)!=4) return 0;
        int state=Marshal.ReadInt32(lParam,20);
        if (state is not (0 or 1 or 2)) return 0;
        bool wasOff=sessionOff || consoleOff;
        var setting=Marshal.PtrToStructure<Guid>(lParam);
        // Dim is visible. A wake notification must not override another source that still says off.
        if (setting==SessionDisplayStatus) sessionOff=state==0;
        else if (observeConsole && setting==ConsoleDisplayState) consoleOff=state==0;
        bool off=sessionOff || consoleOff;
        if (wasOff!=off) changed(!off);
        return 0;
    }

    public void Dispose()
    {
        if (sessionRegistration!=0) UnregisterPowerSettingNotification(sessionRegistration);
        if (consoleRegistration!=0) UnregisterPowerSettingNotification(consoleRegistration);
        if (!source.IsDisposed) source.RemoveHook(PowerMessage);
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("user32.dll")]
    private static extern nint RegisterPowerSettingNotification(nint window,in Guid setting,uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnregisterPowerSettingNotification(nint registration);
}
