using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static CampusLink.App.TrustedInputProtocol;

namespace CampusLink.App;

// An explicit, local opt-in. The scheduled action has no triggers, arguments,
// network access or password. Never register the (often user-writable) app path.
internal static class TrustedInputSetup
{
    internal const string Switch="--configure-trusted-input";
    private static string TaskName=>"CampusLink Trusted Input "+Sid;
    private static string ProgramPath=>Path.Combine(Folder,Executable);
    internal static bool Enabled=>File.Exists(Devices);
    internal static bool Allows(string key)=>Enabled && File.ReadAllLines(Devices).Contains(key);
    internal static bool NeedsUpdate
    {
        get
        {
            try
            {
                return Enabled && Version.TryParse(FileVersionInfo.GetVersionInfo(ProgramPath).FileVersion,out var installed)
                    && installed<new Version(2,1,6,0);
            }
            catch (Exception ex) when (Expected(ex)) { return false; }
        }
    }

    internal static Task<bool> SetAsync(bool enable,string? deviceKey=null)
    {
        if (!enable && deviceKey is not null) throw new ArgumentException(nameof(deviceKey));
        return ConfigureAsync(deviceKey is not null ? "enroll" : enable ? "enable" : "disable",deviceKey);
    }

    internal static Task<bool> UpdateWorkerAsync()=>ConfigureAsync("refresh",null);

    private static async Task<bool> ConfigureAsync(string operation,string? deviceKey)
    {
        bool enable=operation!="disable";
        string app=Path.Combine(AppContext.BaseDirectory,"CampusLink.exe");
        if (!UpdateAccess.SamePath(app,Environment.ProcessPath!)) return false;
        var start=new ProcessStartInfo(app)
        {
            UseShellExecute=true,Verb="runas",WorkingDirectory=Environment.SystemDirectory,
            ArgumentList={Switch,Sid,operation}
        };
        if (deviceKey is not null) start.ArgumentList.Add(deviceKey);
        using var process=await Task.Run(()=>Process.Start(start)) ?? throw new IOException();
        await process.WaitForExitAsync();
        if (process.ExitCode==2) return false;
        if (process.ExitCode!=0 || Enabled!=enable) throw new IOException();
        if (enable)
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var pipe=await ConnectAsync(deadline.Token);
            await pipe.WriteAsync(new byte[]{3},deadline.Token);
            var reply=new byte[1];
            await pipe.ReadExactlyAsync(reply,deadline.Token);
            if (reply[0]!=1) throw new IOException();
        }
        return true;
    }

    // The public key selects a local record, never a new grant supplied by the caller.
    internal static IReadOnlyList<StreamGrant> SelectGrants(DesktopTrustedDevices trusted,string? deviceKey) =>
        deviceKey is null ? trusted.StreamGrants : [trusted.FindStream(deviceKey) ?? throw new IOException()];

    internal static int Configure(string account,bool enable,string? deviceKey=null)
    {
        if (DesktopInjector.CanControl || account!=Sid || !DesktopInjector.IsInteractiveDesktop()) return 1;
        try
        {
            UpdateAccess.TrustParent(Path.GetDirectoryName(Folder)!);
            if (Directory.Exists(Folder)) UpdateAccess.TrustedTree(Folder);
            if (!enable)
            {
                if (PopupWindow.AdminConfirmation("关闭管理员自动控制？","将撤销所有设备的管理员自动控制，移除本账户的按需任务和键鼠助手。普通远程桌面信任不变。","关闭并移除").ShowDialog()!=true) return 2;
                Remove();
                return 0;
            }
            if (Enabled) return 1;
            var trusted=new DesktopTrustedDevices(Profile.DefaultRoot);
            var grants=SelectGrants(trusted,deviceKey);
            foreach (var device in grants) using (OpenVerifier(device.Key)) { }
            string list=grants.Count==0 ? "暂无已信任设备。" :
                string.Join("\n",grants.Select(g=>"• "+Label(g.Name)+"  ·  "+g.Key[^13..]));
            if (PopupWindow.AdminConfirmation("启用管理员键鼠？",
                "以下设备连接远程桌面时将自动获得管理员键鼠权限，可以修改系统设置。\n\n"+
                list+"\n\n将为当前账户安装按需运行的键鼠助手，不保存 Windows 密码。可在「远程访问」撤销。","确认设备并启用").ShowDialog()!=true) return 2;
            if (!DesktopInjector.IsInteractiveDesktop() ||
                !grants.SequenceEqual(SelectGrants(new DesktopTrustedDevices(Profile.DefaultRoot),deviceKey))) return 1;

            Install(grants);
            return 0;
        }
        catch (Exception ex) when (Expected(ex)) { return 1; }
    }

    // Replace only the embedded executable. Never rebuild devices.txt from
    // ordinary desktop trust or point the scheduled task at a writable copy.
    internal static int UpdateWorker(string account)
    {
        if (DesktopInjector.CanControl || account!=Sid || !DesktopInjector.IsInteractiveDesktop()) return 1;
        try
        {
            UpdateAccess.TrustedTree(Folder);
            if (!NeedsUpdate) return 1;
            if (PopupWindow.AdminConfirmation("更新管理员键鼠助手？",
                "仅更新本账户的键鼠助手，保留已授权的设备和现有权限。","更新助手").ShowDialog()!=true) return 2;
            if (!DesktopInjector.IsInteractiveDesktop() || DesktopInjector.IsSessionLocked() || !NeedsUpdate) return 1;
            var stage=ProgramPath+"."+Guid.NewGuid().ToString("N")+".new";
            try
            {
                WriteWorker(stage);
                UpdateAccess.TrustedTree(Folder);
                File.Replace(stage,ProgramPath,null);
            }
            finally { File.Delete(stage); }
            return 0;
        }
        catch (Exception ex) when (Expected(ex)) { return 1; }
    }

    private static void WriteWorker(string path)
    {
        using var resource=typeof(TrustedInputSetup).Assembly.GetManifestResourceStream(Executable) ?? throw new IOException();
        var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try
        {
            using (file) resource.CopyTo(file);
            ProtectOwner(path);
        }
        catch { File.Delete(path); throw; }
    }

    private static void Install(IReadOnlyList<StreamGrant> grants)
    {
        if (!Directory.Exists(Folder)) UpdateAccess.CreateProtectedDirectory(Folder,new SecurityIdentifier(Sid));
        UpdateAccess.TrustedTree(Folder);
        if (Directory.EnumerateFileSystemEntries(Folder).Any()) throw new IOException();
        WriteWorker(ProgramPath);
        try
        {
            File.WriteAllLines(Devices,grants.Select(g=>g.Key));
            ProtectOwner(Devices);
            UpdateAccess.TrustedTree(Folder);
            Register();
        }
        catch { File.Delete(Devices); File.Delete(ProgramPath); throw; }
    }

    // Called only by the elevated, locally confirmed session dialog. Never
    // register the desktop app itself, nor import other trusted desktop keys.
    internal static void EnrollConfirmed(string key)
    {
        if (DesktopInjector.CanControl || !DesktopInjector.IsInteractiveDesktop() || DesktopInjector.IsSessionLocked())
            throw new UnauthorizedAccessException();
        using var verifier=OpenVerifier(key);
        var grant=new DesktopTrustedDevices(Profile.DefaultRoot).FindStream(key) ?? throw new IOException();
        UpdateAccess.TrustParent(Path.GetDirectoryName(Folder)!);
        if (!Enabled) { Install([grant]); return; }
        UpdateAccess.TrustedTree(Folder);
        if (!File.Exists(ProgramPath)) throw new IOException();
        ChangeDevice(key,true);
    }

    internal static bool Expected(Exception e)=>e is IOException or UnauthorizedAccessException or CryptographicException or
        Win32Exception or COMException or InvalidOperationException or ArgumentException or FormatException or System.Security.SecurityException
        or TimeoutException or OperationCanceledException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    internal static string Label(string name)=>new(name.Where(c=>!char.IsControl(c) &&
        char.GetUnicodeCategory(c)!=System.Globalization.UnicodeCategory.Format).Take(48).ToArray());

    private static dynamic Scheduler()
    {
        dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true)!)!;
        service.Connect();
        return service;
    }

    private static void Register()
    {
        var definition=Definition();
        // Only administrators and SYSTEM may modify the action. The account
        // can inspect/run it, but cannot change its path, parameters or ACL.
        string security=$"O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;{Sid})";
        Scheduler().GetFolder(@"\").RegisterTaskDefinition(TaskName,definition,2|16,Sid,null,3,security);
    }

    internal static dynamic Definition()
    {
        var definition=Scheduler().NewTask(0);
        definition.RegistrationInfo.Description="CampusLink 可信远程桌面 · 校验已授权设备签名后转发键鼠。可在远程访问设置中移除。";
        definition.Principal.UserId=Sid;
        definition.Principal.LogonType=3; // Interactive token, no stored credentials.
        definition.Principal.RunLevel=1;
        definition.Settings.AllowDemandStart=true;
        definition.Settings.DisallowStartIfOnBatteries=false;
        definition.Settings.StopIfGoingOnBatteries=false;
        definition.Settings.ExecutionTimeLimit="PT0S";
        definition.Settings.MultipleInstances=2;
        var action=definition.Actions.Create(0);
        action.Path=ProgramPath;
        action.WorkingDirectory=Folder;
        return definition;
    }

    private static void Remove()
    {
        var root=Scheduler().GetFolder(@"\");
        try
        {
            var task=root.GetTask(TaskName);
            var actions=task.Definition.Actions;
            if ((int)actions.Count!=1 || !UpdateAccess.SamePath((string)actions[1].Path,ProgramPath)) throw new IOException();
            root.DeleteTask(TaskName,0);
        }
        catch (Exception ex) when (ex.HResult==unchecked((int)0x80070002)) { }
        File.Delete(Devices);
        File.Delete(Devices+".new");
        File.Delete(ProgramPath);
        Directory.Delete(Folder,false);
    }

    internal static async Task<NamedPipeServerStream> ConnectAsync(CancellationToken token)
    {
        using var current=Process.GetCurrentProcess();
        var pipe=StreamInputHelper.CreatePipe(Pipe(current.SessionId));
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            await Task.Run(()=>
            {
                UpdateAccess.TrustedTree(Folder);
                var task=Scheduler().GetFolder(@"\").GetTask(TaskName);
                while ((int)task.State==4)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    Thread.Sleep(100);
                }
                task.Run(null);
            },deadline.Token);
            await pipe.WaitForConnectionAsync(deadline.Token);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out var pid)) throw new IOException();
            using var process=OpenProcess(0x1000,false,pid);
            var path=new StringBuilder(1024);
            int size=path.Capacity;
            if (process.IsInvalid || !QueryFullProcessImageName(process,0,path,ref size) ||
                !UpdateAccess.SamePath(path.ToString(),ProgramPath)) throw new IOException();
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    internal static async Task ChangeAsync(StreamGrant grant,bool add)
    {
        if (!Enabled || Allows(grant.Key)==add) return;
        using var life=new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token=life.Token;
        using var pipe=await ConnectAsync(token);
        byte[] name=Encoding.UTF8.GetBytes(Label(grant.Name));
        byte[] request=add ? [1,..Convert.FromBase64String(grant.Key),(byte)name.Length,..name]
            : [2,..Convert.FromBase64String(grant.Key)];
        await pipe.WriteAsync(request,token);
        byte[] reply=new byte[1];
        if (add)
        {
            await pipe.ReadExactlyAsync(reply,token);
            if (reply[0]!=1) return;
            await pipe.WriteAsync(reply,token);
        }
        await pipe.ReadExactlyAsync(reply,token);
        if (reply[0]!=1 || Allows(grant.Key)!=add) throw new IOException();
    }

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out int pid);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access,bool inherit,int pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process,uint flags,StringBuilder name,ref int size);
}
