using System.Windows.Media;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace CampusLink.App;

internal static class RemoteDesktopTaskbar
{
    internal const string AppId = "CampusLink.RemoteDesktop";
    private const int RelaunchCommandCapacity=260; // The HWND property includes its terminating NUL.
    private static readonly Guid appProperties = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private static readonly PropertyKey commandKey = new(appProperties,2);
    private static readonly PropertyKey iconKey = new(appProperties,3);
    private static readonly PropertyKey nameKey = new(appProperties,4);
    private static readonly PropertyKey appIdKey = new(appProperties,5);
    private static readonly PropertyKey preventPinningKey = new(appProperties,9);

    private static readonly Uri iconUri=new("pack://application:,,,/CampusLink;component/Assets/CampusLink.ico");
    internal static ImageSource CampusLinkIcon => BitmapFrame.Create(iconUri);

    internal static void Separate(Window window,string appId=AppId,ImageSource? icon=null,RemoteDeviceShortcut? shortcut=null)
    {
        window.Icon = icon ?? CampusLinkIcon;
        window.SourceInitialized += (_, _) => SetIdentity(new WindowInteropHelper(window).Handle, appId,shortcut);
    }

    // SDL owns the visible caption and taskbar button, not the WPF overlay.
    // WM_SETICON borrows the HICONs. Keep one pair alive across stream restarts.
    private static class StreamIcons
    {
        internal static readonly System.Drawing.Icon Small=Load(System.Windows.Forms.SystemInformation.SmallIconSize);
        internal static readonly System.Drawing.Icon Large=Load(System.Windows.Forms.SystemInformation.IconSize);

        private static System.Drawing.Icon Load(System.Drawing.Size size)
        {
            using var source=Application.GetResourceStream(iconUri)!.Stream;
            return new(source,size);
        }
    }

    internal static void BrandStream(nint hwnd,RemoteDeviceShortcut? shortcut=null)
    {
        const uint SetIcon=0x80, AbortIfHung=2;
        _=SendMessageTimeout(hwnd,SetIcon,0,StreamIcons.Small.Handle,AbortIfHung,100,out _);
        _=SendMessageTimeout(hwnd,SetIcon,1,StreamIcons.Large.Handle,AbortIfHung,100,out _);
        SetIdentity(hwnd,AppId,shortcut);
    }

    internal static void SetShortcut(Window window,RemoteDeviceShortcut shortcut) =>
        SetIdentity(new WindowInteropHelper(window).Handle,shortcut.AppId,shortcut);

    internal static void Clear(Window window) => SetIdentity(new WindowInteropHelper(window).Handle,null);

    private static void SetIdentity(nint hwnd,string? appId,RemoteDeviceShortcut? shortcut=null)
    {
        var iid=typeof(IPropertyStore).GUID;
        if (hwnd==0) return;
        try
        {
            Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(hwnd,in iid,out var store));
            try
            {
                if (appId is not null)
                {
                    // For long portable paths, the Start menu link still works: it stores the path and arguments separately.
                    if (shortcut is null || !TrySetRelaunch(store,shortcut))
                        store.SetValue(in preventPinningKey,new() { Type=11,Value=-1 }); // VT_BOOL
                    else store.SetValue(in preventPinningKey,default);
                    // Set the ID last: Explorer refreshes the taskbar entry when it changes.
                    SetAppId(store,shortcut?.AppId ?? appId);
                }
                else
                {
                    // Window properties are removed with VT_EMPTY before the HWND goes away.
                    store.SetValue(in appIdKey,default);
                    store.SetValue(in preventPinningKey,default);
                    store.SetValue(in commandKey,default);
                    store.SetValue(in iconKey,default);
                    store.SetValue(in nameKey,default);
                }
            }
            finally { Marshal.ReleaseComObject(store); }
        }
        catch (COMException ex) { Debug.WriteLine($"Remote desktop taskbar identity: {ex.Message}"); }
    }

    private static bool TrySetRelaunch(IPropertyStore store,RemoteDeviceShortcut shortcut)
    {
        if (shortcut.Command.Length>=RelaunchCommandCapacity) return false;
        try
        {
            SetString(store,commandKey,shortcut.Command);
            SetString(store,iconKey,shortcut.IconResource);
            SetString(store,nameKey,shortcut.DisplayName);
            return true;
        }
        catch (ArgumentException ex)
        {
            // Some shell builds reject long commands below MAX_PATH. Keep the live
            // window and its device ID; the Start menu shortcut is still usable.
            Debug.WriteLine($"Remote desktop relaunch metadata: {ex.Message}");
            store.SetValue(in commandKey,default);
            store.SetValue(in iconKey,default);
            store.SetValue(in nameKey,default);
            return false;
        }
    }

    internal static void SetAppId(IPropertyStore store,string appId) => SetString(store,appIdKey,appId);

    internal static string? ReadAppId(IPropertyStore store)
    {
        store.GetValue(in appIdKey,out var value);
        try { return value.Type==31 ? Marshal.PtrToStringUni(value.Value) : null; }
        finally { _=PropVariantClear(ref value); }
    }

    private static void SetString(IPropertyStore store,PropertyKey key,string text)
    {
        nint value=Marshal.StringToCoTaskMemUni(text);
        try { store.SetValue(in key,new() { Type=31,Value=value }); } // VT_LPWSTR
        finally { Marshal.FreeCoTaskMem(value); }
    }

    [StructLayout(LayoutKind.Sequential,Pack=4)]
    internal readonly struct PropertyKey(Guid format,uint property)
    {
        private readonly Guid format=format;
        private readonly uint property=property;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropVariant
    {
        internal ulong Type; // VARTYPE and three reserved WORDs.
        internal nint Value,SecondWord;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        uint GetCount();
        void GetAt(uint index,out PropertyKey key);
        void GetValue(in PropertyKey key,out PropVariant value);
        void SetValue(in PropertyKey key,in PropVariant value);
        void Commit();
    }

    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint hwnd,uint message,nint wParam,nint lParam,uint flags,uint timeout,out nint result);
    [DllImport("shell32.dll",ExactSpelling=true)]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd,in Guid iid,out IPropertyStore store);
    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
