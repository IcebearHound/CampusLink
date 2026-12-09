using System.Windows.Media;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace CampusLink.App;

internal static class RemoteDesktopTaskbar
{
    internal const string AppId = "CampusLink.RemoteDesktop";
    private static readonly Guid appProperties = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private static readonly PropertyKey appIdKey = new(appProperties,5);
    private static readonly PropertyKey preventPinningKey = new(appProperties,9);

    internal static ImageSource CampusLinkIcon =>
        BitmapFrame.Create(new Uri("pack://application:,,,/CampusLink;component/Assets/CampusLink.ico"));

    internal static void Separate(Window window,string appId=AppId,ImageSource? icon=null)
    {
        window.Icon = icon ?? BitmapFrame.Create(new Uri("pack://application:,,,/CampusLink;component/Assets/RemoteDesktop.ico"));
        window.SourceInitialized += (_, _) => SetIdentity(new WindowInteropHelper(window).Handle, appId);
    }

    internal static void Clear(Window window) => SetIdentity(new WindowInteropHelper(window).Handle, null);

    private static void SetIdentity(nint hwnd,string? appId)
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
                    // A remote session cannot be relaunched from a pinned shortcut.
                    store.SetValue(in preventPinningKey,new() { Type=11,Value=-1 }); // VT_BOOL
                    nint value=Marshal.StringToCoTaskMemUni(appId);
                    try { store.SetValue(in appIdKey,new() { Type=31,Value=value }); } // VT_LPWSTR
                    finally { Marshal.FreeCoTaskMem(value); }
                }
                else
                {
                    // Window properties are removed with VT_EMPTY before the HWND goes away.
                    store.SetValue(in appIdKey,default);
                    store.SetValue(in preventPinningKey,default);
                }
            }
            finally { Marshal.ReleaseComObject(store); }
        }
        catch (COMException ex) { Debug.WriteLine($"Remote desktop taskbar identity: {ex.Message}"); }
    }

    [StructLayout(LayoutKind.Sequential,Pack=4)]
    private readonly struct PropertyKey(Guid format,uint property)
    {
        private readonly Guid format=format;
        private readonly uint property=property;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        internal ulong Type; // VARTYPE and three reserved WORDs.
        internal nint Value,SecondWord;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        uint GetCount();
        void GetAt(uint index,out PropertyKey key);
        void GetValue(in PropertyKey key,out PropVariant value);
        void SetValue(in PropertyKey key,in PropVariant value);
    }

    [DllImport("shell32.dll",ExactSpelling=true)]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd,in Guid iid,out IPropertyStore store);
}
