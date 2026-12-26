using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace CampusLink.App;

internal static class UpdateAccess
{
    private const string Receipt = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{867FCA6B-31DF-45E5-A079-6A612FE8DD1B}_is1";
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Installer = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.AuthenticatedUserSid, null);
    private const FileSystemRights Replace = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes |
        FileSystemRights.WriteExtendedAttributes;
    private const FileSystemRights Modify = Replace | FileSystemRights.WriteData | FileSystemRights.AppendData;

    internal static bool NeedsElevation(PortableWorkspace ws)
    {
        // An atomic directory swap needs rights on its parent as well as DELETE
        // on the directory itself. Do not infer this from membership in Administrators.
        if (Denied(Path.GetDirectoryName(ws.Install)!, 4) || Denied(ws.Install, 0x10000)) return true;
        if (Directory.Exists(ws.Root) && Denied(ws.Root, 6)) return true;
        if (Directory.Exists(ws.Previous) && Denied(ws.Previous, 0x10000)) return true;
        return Directory.Exists(ws.Root) && Denied(Path.Combine(ws.Root, "update.lock"), 2);
    }

    private static bool Denied(string path, uint access)
    {
        using var handle = OpenPath(path, access, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        int error = Marshal.GetLastPInvokeError();
        return handle.IsInvalid && error is 5 or 1314;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenPath(string name, uint access, uint sharing, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    internal static string GetRegisteredInstall()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hklm.OpenSubKey(Receipt);
        if (key?.GetValue("InstallLocation") is not string location || !Path.IsPathFullyQualified(location))
            throw new IOException("旧版受保护安装缺少更新助手。请用新版安装包安装一次，设置和接收文件会保留。");
        var ws = new PortableWorkspace(location);
        string uninstaller = Path.Combine(Sidecar(ws), "unins000.exe");
        if (key.GetValue("UninstallString") is not string command || !SamePath(command.Trim('"'), uninstaller) ||
            !File.Exists(uninstaller))
            throw new IOException("找不到这份 CampusLink 的安装记录。请使用新版安装包修复。");
        return ws.Install;
    }

    internal static string Broker(PortableWorkspace ws) => Path.Combine(Sidecar(ws), "maintenance");
    private static string Sidecar(PortableWorkspace ws) =>
        Path.Combine(Path.GetDirectoryName(ws.Install)!, "." + Path.GetFileName(ws.Install) + ".setup");

    internal static string TrustedBroker(PortableWorkspace ws)
    {
        if (!SamePath(ws.Install, GetRegisteredInstall()) || !File.Exists(Path.Combine(Broker(ws), PortableInstall.Executable)))
            throw new IOException("该受保护安装没有新版更新助手。请用新版安装包安装一次，设置和接收文件会保留。");
        TrustedTree(Broker(ws));
        return Path.Combine(Broker(ws), PortableInstall.Executable);
    }

    internal static void TrustParent(string path)
    {
        ReceivePaths.CheckChain(path);
        bool leaf = true;
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
        {
            Trusted(dir.GetAccessControl(), leaf ? Modify : dir.Parent is null
                ? FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
                : Replace);
            leaf = false;
        }
    }

    internal static void TrustedTree(string path)
    {
        TrustParent(path);
        Visit(new DirectoryInfo(path));
        static void Visit(DirectoryInfo dir)
        {
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw Unsafe();
                if (entry is DirectoryInfo child)
                {
                    Trusted(child.GetAccessControl(), Modify);
                    Visit(child);
                }
                else Trusted(((FileInfo)entry).GetAccessControl(), Modify);
            }
        }
    }

    internal static void CreateWorkspace(PortableWorkspace ws)
    {
        TrustParent(Path.GetDirectoryName(ws.Install)!);
        ReceivePaths.CheckChain(ws.Root);
        if (!Directory.Exists(ws.Root))
        {
            CreateProtectedDirectory(ws.Root,Users);
            ws.EnsureOwned(create: true, initializedRoot: true);
        }
        TrustedTree(ws.Root);
        ws.EnsureOwned();
    }

    internal static void CreateProtectedDirectory(string path,SecurityIdentifier reader)
    {
        var security = new DirectorySecurity();
        security.SetOwner(Admins);
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { Admins, System, reader })
            security.AddAccessRule(new FileSystemAccessRule(sid, sid == reader ? FileSystemRights.ReadAndExecute : FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }

    private static void Trusted(FileSystemSecurity security, FileSystemRights checkedRights)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !TrustedSid(owner)) throw Unsafe();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (rule.FileSystemRights & checkedRights) != 0 && !TrustedSid((SecurityIdentifier)rule.IdentityReference))
                throw Unsafe();
    }

    private static bool TrustedSid(SecurityIdentifier sid) => sid == Admins || sid == System || sid == Installer;
    private static IOException Unsafe() => new("无法确认受保护的更新目录只允许管理员写入；未修改程序。可使用新版安装包重装。");
    internal static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
}
