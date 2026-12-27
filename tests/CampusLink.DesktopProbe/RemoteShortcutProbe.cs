using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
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
            // The test output need not contain a CampusLink apphost beside the probe. Explorer
            // resolves a real executable here, just as it does in the installed application.
            var target=RemoteDeviceShortcut.For(DeviceId,"实验室电脑") ?? throw new IOException("The probe has no executable path.");
            var desktopIcon=Path.Combine(AppContext.BaseDirectory,"Assets","RemoteDesktop.ico");
            var workbenchIcon=Path.Combine(AppContext.BaseDirectory,"Assets","CampusLink.ico");
            if (File.ReadAllBytes(desktopIcon).AsSpan().SequenceEqual(File.ReadAllBytes(workbenchIcon)))
                throw new IOException("The desktop and workbench taskbar icons must be distinct.");
            var other=target with { Mailbox=new string('b',64) };
            if (RemoteDeviceShortcut.Parse([RemoteDeviceShortcut.Switch,DeviceId])!=DeviceId ||
                RemoteDeviceShortcut.Parse([RemoteDeviceShortcut.Switch,DeviceId,"--tray"]) is not null ||
                RemoteDeviceShortcut.Parse([RemoteDeviceShortcut.Switch,"wrong"]) is not null ||
                target.AppId==other.AppId || target.AppId!=(target with { Name="新名字" }).AppId)
                throw new IOException("Shortcut routing must use a single validated paired ID, stable across renames.");

            var entry=new QuickAccessItem(Guid.NewGuid(),QuickAccessKind.RemoteApp,"控制台 · 实验室电脑",DeviceId,"终端","控制台");
            var appTarget=RemoteDeviceShortcut.ForApp(entry) ?? throw new IOException("No app shortcut target.");
            var option=new RemoteAppWindows.Entry(1,"终端","控制台");
            if (RemoteDeviceShortcut.ParseApp([RemoteDeviceShortcut.AppSwitch,entry.Id.ToString("N")])!=entry.Id ||
                RemoteDeviceShortcut.ParseApp([RemoteDeviceShortcut.AppSwitch,Guid.Empty.ToString("N")]) is not null ||
                appTarget.Arguments.Contains(DeviceId,StringComparison.Ordinal) || entry.FindApp([option],restore:true)!=option ||
                entry.FindApp([option,option with { Id=2 }],restore:true) is not null ||
                entry.FindApp([option with { Minimized=true }],restore:false) is not null)
                throw new IOException("An app pin must carry only its local ID and match exactly one eligible window.");

            string path=Path.Combine(root.FullName,"实验室电脑.lnk");
            target.Write(path);
            string start=target.AddToStart(root.FullName);
            string otherStart=other.AddToStart(root.FullName);
            var startFolder=Path.Combine(root.FullName,RemoteDeviceShortcut.StartFolder);
            if (start==otherStart || target.AddToStart(root.FullName)!=start ||
                Directory.GetFiles(startFolder,"*.lnk").Length!=2)
                throw new IOException("The Start menu cannot distinguish same-named devices or recreated duplicate links.");
            string appStart=appTarget.AddToStart(root.FullName);
            string appPath=Path.Combine(root.FullName,"控制台.lnk");
            appTarget.Write(appPath);
            var cls=Type.GetTypeFromCLSID(new("00021401-0000-0000-C000-000000000046"),throwOnError:true)!;
            foreach (var (file,expected) in new[] { (path,target), (Path.Combine(startFolder,start+".lnk"),target),
                (Path.Combine(startFolder,otherStart+".lnk"),other),(appPath,appTarget),
                (Path.Combine(startFolder,appStart+".lnk"),appTarget) })
            {
                var link=Activator.CreateInstance(cls)!;
                try
                {
                    ((IPersistFile)link).Load(file,0);
                    if (WindowTaskbar.ReadAppId((WindowTaskbar.IPropertyStore)link)!=expected.AppId)
                        throw new IOException($"The saved Shell Link '{Path.GetFileName(file)}' does not carry the device AppUserModelID.");
                    var shell=(RemoteDeviceShortcut.IShellLinkW)link;
                    var exe=new StringBuilder(1024);
                    var arguments=new StringBuilder(256);
                    shell.GetPath(exe,exe.Capacity,0,4); // SLGP_RAWPATH: read the stored Unicode target.
                    shell.GetArguments(arguments,arguments.Capacity);
                    var icon=new StringBuilder(1024);
                    shell.GetIconLocation(icon,icon.Capacity,out int index);
                    string expectedIcon=expected.AppShortcut is null ? desktopIcon : expected.Executable;
                    if (index!=0 || !string.Equals(icon.ToString(),expectedIcon,StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"The saved Shell Link uses '{icon},{index}' instead of '{expectedIcon},0'.");
                    if (!string.Equals(exe.ToString(),expected.Executable,StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"The saved Shell Link targets '{exe}' instead of '{expected.Executable}'.");
                    if (arguments.ToString()!=expected.Arguments)
                        throw new IOException($"The saved Shell Link has arguments '{arguments}' instead of '{expected.Arguments}'.");
                }
                finally { Marshal.ReleaseComObject(link); }
            }
            // Keep the HWND relaunch command short independently of the build checkout path.
            var windowTarget=target with { Executable=Path.Combine(root.FullName,"CampusLink.exe") };
            File.Copy(target.Executable,windowTarget.Executable);
            Directory.CreateDirectory(Path.Combine(root.FullName,"Assets"));
            File.Copy(desktopIcon,Path.Combine(root.FullName,"Assets","RemoteDesktop.ico"));
            CheckViewer(windowTarget,canPin:true);
            CheckViewer(target with { Executable=Path.Combine(root.FullName,new string('a',200),"CampusLink.exe") },canPin:false);

            string pipe="CampusLink.ShortcutProbe."+Guid.NewGuid().ToString("N");
            var received=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var appReceived=new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var activation=new DesktopActivation(pipe,mailbox=>received.TrySetResult(mailbox),id=>appReceived.TrySetResult(id));
            using var client=Process.Start(new ProcessStartInfo
            {
                FileName=Path.ChangeExtension(typeof(Program).Assembly.Location,".exe"),
                UseShellExecute=false,CreateNoWindow=true,
                ArgumentList={ "--send-activation",pipe,DeviceId }
            })!;
            await client.WaitForExitAsync(token);
            if (client.ExitCode!=0 || await received.Task.WaitAsync(token)!=DeviceId)
                throw new IOException("The second process did not deliver the exact device activation to the running process.");
            if (!await DesktopActivation.RequestAsync(pipe,app:entry.Id) || await appReceived.Task.WaitAsync(token)!=entry.Id)
                throw new IOException("The pinned app's ID did not reach the running process.");
            var profile=new Profile(Path.Combine(root.FullName,"profile"));
            var state=new RelayState(profile);
            if (!state.SaveQuickAccess([entry]) || new Profile(profile.Root).Settings.QuickAccess is not [var saved] || saved!=entry)
                throw new IOException("The app shortcut did not persist across profile reload.");
            Console.WriteLine("PASS desktop and Start menu links, taskbar relaunch metadata, cross-process device/app activation and persisted pins");
        }
        finally { root.Delete(true); }
    }

    internal static void CheckWorkbench(MainWindow window)
    {
        var icon=Path.Combine(AppContext.BaseDirectory,"Assets","CampusLink.ico");
        if (!File.Exists(icon) || window.Icon?.ToString().Contains("/CampusLink.ico",StringComparison.Ordinal)!=true)
            throw new IOException("The workbench must have the CL icon in WPF and on disk.");
        CheckWindowIdentity(new WindowInteropHelper(window).Handle,"CampusLink.Workbench",
            $"\"{Environment.ProcessPath}\"",icon,"CampusLink",canPin:true);
    }

    private static void CheckViewer(RemoteDeviceShortcut target,bool canPin)
    {
        var viewer=new DesktopViewer(target.Name,_=>{},_=>false,()=>{},_=>{},_=>{},_=>{},shortcut:target);
        viewer.Show();
        try
        {
            if (viewer.Icon?.ToString().Contains("/RemoteDesktop.ico",StringComparison.Ordinal)!=true)
                throw new IOException("The viewer must use the remote desktop icon.");
            var icon=Path.Combine(Path.GetDirectoryName(target.Executable)!,"Assets","RemoteDesktop.ico");
            CheckWindowIdentity(new WindowInteropHelper(viewer).Handle,target.AppId,target.Command,icon,target.DisplayName,canPin);
        }
        finally { viewer.Close(); }
    }

    private static void CheckWindowIdentity(nint hwnd,string appId,string command,string icon,string name,bool canPin)
    {
        var iid=typeof(WindowTaskbar.IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(hwnd,in iid,out var store));
        try
        {
            foreach (var (key,expected) in new[] { (5,appId), (2,canPin ? command : null),
                (3,canPin ? icon+",0" : null), (4,canPin ? name : null) })
            {
                var actual=ReadProperty(store,key);
                if (actual!=expected)
                    throw new IOException($"The taskbar window property {key} is '{actual}' instead of '{expected}'.");
            }
            var prevent=new WindowTaskbar.PropertyKey(AppProperties,9);
            store.GetValue(in prevent,out var value);
            try
            {
                if (canPin ? value.Type!=0 : value.Type!=11)
                    throw new IOException("The taskbar pinning policy does not match whether the window can relaunch.");
            }
            finally { _=PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    private static string? ReadProperty(WindowTaskbar.IPropertyStore store,int pid)
    {
        var key=new WindowTaskbar.PropertyKey(AppProperties,(uint)pid);
        store.GetValue(in key,out var value);
        try { return value.Type==31 ? Marshal.PtrToStringUni(value.Value) : null; }
        finally { _=PropVariantClear(ref value); }
    }

    [DllImport("shell32.dll",ExactSpelling=true)]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd,in Guid iid,out WindowTaskbar.IPropertyStore store);
    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref WindowTaskbar.PropVariant value);
}
