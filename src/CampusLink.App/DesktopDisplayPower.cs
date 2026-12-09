using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace CampusLink.App;

// Windows display power for this interactive session is independent of window focus.
internal sealed class DesktopDisplayPower : IDisposable
{
    private static readonly Guid SessionDisplayStatus=new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    private readonly HwndSource source;
    private readonly Action<bool> changed;
    private readonly nint registration;

    internal DesktopDisplayPower(HwndSource source,Action<bool> changed)
    {
        this.source=source;
        this.changed=changed;
        source.AddHook(PowerMessage);
        registration=RegisterPowerSettingNotification(source.Handle,in SessionDisplayStatus,0);
    }

    internal bool Registered=>registration!=0;

    private nint PowerMessage(nint hwnd,int message,nint wParam,nint lParam,ref bool handled)
    {
        // POWERBROADCAST_SETTING: GUID, DWORD payload length, DWORD display state.
        if (message==0x218 && wParam==0x8013 && lParam!=0 &&
            Marshal.PtrToStructure<Guid>(lParam)==SessionDisplayStatus && Marshal.ReadInt32(lParam,16)==4)
        {
            int state=Marshal.ReadInt32(lParam,20);
            if (state is 0 or 1 or 2) changed(state!=0); // Dim is still visible.
        }
        return 0;
    }

    public void Dispose()
    {
        if (registration!=0) UnregisterPowerSettingNotification(registration);
        if (!source.IsDisposed) source.RemoveHook(PowerMessage);
    }

    [DllImport("user32.dll")]
    private static extern nint RegisterPowerSettingNotification(nint window,in Guid setting,uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnregisterPowerSettingNotification(nint registration);
}
