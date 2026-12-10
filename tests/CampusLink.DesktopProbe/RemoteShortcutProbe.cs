using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using CampusLink.App;

internal static class RemoteShortcutProbe
{
    internal const string DeviceId="0123456701234567012345670123456701234567012345670123456701234567";
    private static readonly Guid AppProperties=new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    internal static async Task RunAsync(CancellationToken token)
    {
        var root=Directory.CreateTempSubdirectory("campuslink-device-shortcut-");
        try
        {
            string executable=Path.Combine(AppContext.BaseDirectory,"CampusLink.exe");
            var target=new RemoteDeviceShortcut(DeviceId,"实验室电脑",executable);
            var other=target with { Mailbox=new string('b',64) };
            if (RemoteDeviceShortcut.Parse([RemoteDeviceShortcut.Switch,DeviceId])!=DeviceId ||
                RemoteDeviceShortcut.Parse([RemoteDeviceShortcut.Switch,DeviceId,"--tray"]) is not null ||
                RemoteDeviceShortcut.Parse([RemoteDeviceShortcut.Switch,"wrong"]) is not null ||
                target.AppId==other.AppId || target.AppId!=(target with { Name="新名字" }).AppId)
                throw new IOException("Shortcut routing must use a single validated paired ID, stable across renames.");

            string path=Path.Combine(root.FullName,"实验室电脑.lnk");
            target.Write(path);
            string start=target.AddToStart(root.FullName);
            string otherStart=other.AddToStart(root.FullName);
            var startFolder=Path.Combine(root.FullName,RemoteDeviceShortcut.StartFolder);
            if (start==otherStart || target.AddToStart(root.FullName)!=start ||
                Directory.GetFiles(startFolder,"*.lnk").Length!=2)
                throw new IOException("The Start menu cannot distinguish same-named devices or recreated duplicate links.");
            var cls=Type.GetTypeFromCLSID(new("00021401-0000-0000-C000-000000000046"),throwOnError:true)!;
            foreach (var (file,id) in new[] { (path,target.AppId), (Path.Combine(startFolder,start+".lnk"),target.AppId),
                (Path.Combine(startFolder,otherStart+".lnk"),other.AppId) })
            {
                var link=Activator.CreateInstance(cls)!;
                try
                {
                    ((IPersistFile)link).Load(file,0);
                    if (RemoteDesktopTaskbar.ReadAppId((RemoteDesktopTaskbar.IPropertyStore)link)!=id)
                        throw new IOException($"The saved Shell Link '{Path.GetFileName(file)}' does not carry the device AppUserModelID.");
                }
                finally { Marshal.ReleaseComObject(link); }
            }
            var wscript=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell",throwOnError:true)!)!;
            try
            {
                var properties=((dynamic)wscript).CreateShortcut(path);
                try
                {
                    string actualExe=properties.TargetPath, actualArguments=properties.Arguments;
                    if (!string.Equals(actualExe,target.Executable,StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"The saved Shell Link targets '{actualExe}' instead of '{target.Executable}'.");
                    if (actualArguments!=target.Arguments)
                        throw new IOException($"The saved Shell Link has arguments '{actualArguments}' instead of '{target.Arguments}'.");
                }
                finally { Marshal.ReleaseComObject(properties); }
            }
            finally { Marshal.ReleaseComObject(wscript); }

            var viewer=new DesktopViewer(target.Name,_=>{},_=>false,()=>{},_=>{},_=>{},_=>{},shortcut:target);
            viewer.Show();
            try { CheckWindowIdentity(new WindowInteropHelper(viewer).Handle,target); }
            finally { viewer.Close(); }

            string pipe="CampusLink.ShortcutProbe."+Guid.NewGuid().ToString("N");
            var received=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var activation=new DesktopActivation(pipe,mailbox=>received.TrySetResult(mailbox));
            using var client=Process.Start(new ProcessStartInfo
            {
                FileName=Path.ChangeExtension(typeof(Program).Assembly.Location,".exe"),
                UseShellExecute=false,CreateNoWindow=true,
                ArgumentList={ "--send-activation",pipe,DeviceId }
            })!;
            await client.WaitForExitAsync(token);
            if (client.ExitCode!=0 || await received.Task.WaitAsync(token)!=DeviceId)
                throw new IOException("The second process did not deliver the exact device activation to the running process.");
            Console.WriteLine("PASS desktop and Start menu links, same-name devices, taskbar relaunch metadata, and cross-process shortcut activation");
        }
        finally { root.Delete(true); }
    }

    internal static void CheckWindowIdentity(nint hwnd,RemoteDeviceShortcut? target)
    {
        var iid=typeof(RemoteDesktopTaskbar.IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(hwnd,in iid,out var store));
        try
        {
            if (ReadProperty(store,5)!=target?.AppId || ReadProperty(store,2)!=target?.Command ||
                ReadProperty(store,3)!=target?.IconResource || ReadProperty(store,4)!=target?.DisplayName)
                throw new IOException("The taskbar window has incorrect device relaunch properties.");
            var prevent=new RemoteDesktopTaskbar.PropertyKey(AppProperties,9);
            store.GetValue(in prevent,out var value);
            try
            {
                if (value.Type!=0) throw new IOException("Windows was told not to pin this device.");
            }
            finally { _=PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    private static string? ReadProperty(RemoteDesktopTaskbar.IPropertyStore store,int pid)
    {
        var key=new RemoteDesktopTaskbar.PropertyKey(AppProperties,(uint)pid);
        store.GetValue(in key,out var value);
        try { return value.Type==31 ? Marshal.PtrToStringUni(value.Value) : null; }
        finally { _=PropVariantClear(ref value); }
    }

    [DllImport("shell32.dll",ExactSpelling=true)]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd,in Guid iid,out RemoteDesktopTaskbar.IPropertyStore store);
    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref RemoteDesktopTaskbar.PropVariant value);
}
