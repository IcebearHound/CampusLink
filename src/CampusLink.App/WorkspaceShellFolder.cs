using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace CampusLink.App;

/// <summary>A per-user This PC item backed by a normal, writable file-system folder.</summary>
internal sealed class WorkspaceShellFolder(string root, string profileRoot, bool defaultProfile, string profileKey)
{
    private const string ProductId = "{1D3E8C52-6898-4E0F-98AC-9926D785208B}";
    private const string Label = "CampusLink 共享工作区";
    private const string Owner = "CampusLink.Workspace";
    private const string ThisPc = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
    private const string ClassRoot = @"Software\Classes\CLSID\";
    private const string NamespaceRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\";
    private static readonly RegistryView[] Views = [RegistryView.Registry64, RegistryView.Registry32];
    private string Id => defaultProfile ? ProductId : "{1D3E8C52-6898-4E0F-98AD-" + profileKey + "}";
    private string IconPath => Path.Combine(profileRoot, "Shell", "WorkspaceFolder.ico");

    public void SetVisible(bool visible)
    {
        if (!visible) { Remove(Id); return; }
        bool iconChanged = EnsureIcon(), registrationChanged = false;
        foreach (var view in Views)
        {
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,view);
            using var previous = user.OpenSubKey(ClassRoot + Id);
            if (previous is not null && !Equals(previous.GetValue("CampusLinkOwner"), Owner))
                throw new IOException("共享工作区的系统入口已被其他程序占用。");
            using var target = previous?.OpenSubKey(@"Instance\InitPropertyBag");
            using var junction = user.OpenSubKey(NamespaceRoot + Id);
            if (junction is not null && Equals(target?.GetValue("TargetFolderPath"),root))
                continue;

            using var cls = user.CreateSubKey(ClassRoot + Id);
            cls.SetValue("CampusLinkOwner",Owner);
            cls.SetValue("",Label);
            cls.SetValue("InfoTip","CampusLink 的本地共享文件夹");
            cls.SetValue("DescriptionID",3); // SHDID_FS_DIRECTORY
            cls.SetValue("System.IsPinnedToNameSpaceTree",1);
            cls.SetValue("SortOrderIndex",66);
            using (var icon = cls.CreateSubKey("DefaultIcon")) icon.SetValue("",IconPath + ",0");

            // Delegate browsing, drops and storage to Windows' built-in file-system folder.
            using (var server = cls.CreateSubKey("InProcServer32"))
            {
                server.SetValue("",@"%SystemRoot%\System32\shell32.dll",RegistryValueKind.ExpandString);
                server.SetValue("ThreadingModel","Both");
            }
            using (var instance = cls.CreateSubKey("Instance"))
            {
                instance.SetValue("CLSID","{0E5AAE11-A475-4C5B-AB00-C66DE400274E}");
                using var properties = instance.CreateSubKey("InitPropertyBag");
                properties.SetValue("Attributes",0x11);
                properties.SetValue("TargetFolderPath",root);
            }
            using (var folder = cls.CreateSubKey("ShellFolder"))
            {
                folder.SetValue("Attributes",unchecked((int)0xF080004D));
                folder.SetValue("WantsFORPARSING","");
            }
            // Publish the entry only after the delegated file-system folder is ready.
            using (var entry = user.CreateSubKey(NamespaceRoot + Id)) entry.SetValue("",Label);
            registrationChanged = true;
        }
        if (registrationChanged || iconChanged) RefreshThisPc();
    }

    private bool EnsureIcon()
    {
        using var resource = typeof(WorkspaceShellFolder).Assembly.GetManifestResourceStream("CampusLink.WorkspaceFolder.ico")
            ?? throw new IOException("无法读取共享文件夹图标。");
        using var data = new MemoryStream();
        resource.CopyTo(data);
        var bytes = data.ToArray();
        ReceivePaths.CheckChain(IconPath);
        if (File.Exists(IconPath) && File.ReadAllBytes(IconPath).AsSpan().SequenceEqual(bytes)) return false;
        var folder = Path.GetDirectoryName(IconPath)!;
        Directory.CreateDirectory(folder);
        var stage = Path.Combine(folder,Guid.NewGuid().ToString("N") + ".ico");
        try { File.WriteAllBytes(stage,bytes); File.Move(stage,IconPath,true); }
        finally { if (File.Exists(stage)) File.Delete(stage); }
        return true;
    }

    public void Remove() => Remove(Id);

    public static void RemoveDefault() => Remove(ProductId);

    private static void Remove(string id)
    {
        bool changed = false;
        foreach (var view in Views)
        {
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,view);
            using var cls = user.OpenSubKey(ClassRoot + id);
            if (cls is null || !Equals(cls.GetValue("CampusLinkOwner"),Owner)) continue;
            cls.Dispose();
            user.DeleteSubKeyTree(NamespaceRoot + id,false);
            user.DeleteSubKeyTree(ClassRoot + id,false);
            changed = true;
        }
        if (changed) RefreshThisPc();
    }

    private static void RefreshThisPc()
    {
        if (SHParseDisplayName(ThisPc,0,out var id,0,out _) != 0 || id == 0) return;
        try { SHChangeNotify(0x00001000,0,id,0); } // SHCNE_UPDATEDIR, SHCNF_IDLIST
        finally { Marshal.FreeCoTaskMem(id); }
    }

    [DllImport("shell32.dll",CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, nint bind, out nint id, uint mask, out uint attributes);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int change, uint flags, nint item, nint unused);
}
