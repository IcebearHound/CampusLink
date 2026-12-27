using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32;

namespace CampusLink.App;

// A link carries only the paired device ID. The running app resolves it against the local profile.
internal sealed record RemoteDeviceShortcut(string Mailbox,string Name,string Executable,Guid? AppShortcut=null)
{
    internal const string Switch="--open-remote-desktop";
    internal const string AppSwitch="--open-remote-app";
    internal const string Label="快捷入口…";
    internal const string StartFolder="CampusLink 远程电脑";
    internal string AppId => AppShortcut is { } app ? "CampusLink.RemoteApp."+app.ToString("N") : WindowTaskbar.DesktopId+"."+Mailbox;
    internal string Arguments => AppShortcut is { } app ? AppSwitch+" "+app.ToString("N") : Switch+" "+Mailbox;
    internal string Command => "\""+Executable+"\" "+Arguments;
    internal string DisplayName => (AppShortcut is null ? "远程桌面 · " : "远程应用 · ")+Name;
    internal string IconPath => AppShortcut is null
        ? Path.Combine(Path.GetDirectoryName(Executable)!,"Assets","RemoteDesktop.ico") : Executable;
    private string Filename
    {
        get
        {
            var invalid=Path.GetInvalidFileNameChars();
            var text=DisplayName;
            if (AppShortcut is not null && text.Length>105) text=text[..(char.IsHighSurrogate(text[104]) ? 104 : 105)];
            return new string(text.Select(c=>invalid.Contains(c) ? ' ' : c).ToArray()).TrimEnd('.',' ');
        }
    }

    internal static RemoteDeviceShortcut? For(string? mailbox,string name) =>
        KnownDeviceCrypto.IsAddress(mailbox) && Environment.ProcessPath is { } executable
            ? new(mailbox!,name,executable) : null;

    internal static string? Parse(string[] args) =>
        args is [Switch,var mailbox] && KnownDeviceCrypto.IsAddress(mailbox) ? mailbox : null;

    internal static RemoteDeviceShortcut? ForApp(QuickAccessItem item) =>
        item is { Kind:QuickAccessKind.RemoteApp } && item.Id!=Guid.Empty && For(item.Mailbox,item.Name) is { } device
            ? device with { AppShortcut=item.Id } : null;

    internal static Guid? ParseApp(string[] args) =>
        args is [AppSwitch,var id] && Guid.TryParseExact(id,"N",out var parsed) && parsed!=Guid.Empty ? parsed : null;

    internal bool Save(Window owner)
    {
        var dialog=new SaveFileDialog
        {
            Title=AppShortcut is null ? "创建远程桌面快捷方式" : "创建远程应用快捷方式",
            InitialDirectory=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            FileName=Filename+".lnk",Filter="Windows 快捷方式 (*.lnk)|*.lnk",DefaultExt=".lnk"
        };
        if (dialog.ShowDialog(owner)!=true) return false;
        if (!Path.GetExtension(dialog.FileName).Equals(".lnk",StringComparison.OrdinalIgnoreCase))
            throw new IOException("快捷方式的文件名必须以 .lnk 结尾。");
        Write(dialog.FileName);
        return true;
    }

    internal string AddToStart(string programs)
    {
        if (string.IsNullOrEmpty(programs)) throw new IOException("无法访问开始菜单。");
        var folder=Directory.CreateDirectory(Path.Combine(programs,StartFolder)).FullName;
        for (int i=1;;i++)
        {
            string label=i==1 ? Filename : $"{Filename} ({i})";
            string path=Path.Combine(folder,label+".lnk");
            if (Directory.Exists(path) || File.Exists(path) && !IsOwnLink(path)) continue;
            Write(path);
            return label;
        }
    }

    private bool IsOwnLink(string path)
    {
        var link=new ShellLink();
        try
        {
            ((IPersistFile)link).Load(path,0);
            return WindowTaskbar.ReadAppId((WindowTaskbar.IPropertyStore)link)==AppId;
        }
        catch (COMException) { return false; }
        finally { Marshal.ReleaseComObject(link); }
    }

    internal void Write(string path)
    {
        var link=new ShellLink();
        try
        {
            var shell=(IShellLinkW)link;
            shell.SetPath(Executable);
            shell.SetArguments(Arguments);
            shell.SetWorkingDirectory(Path.GetDirectoryName(Executable)!);
            shell.SetIconLocation(IconPath,0);
            shell.SetDescription(DisplayName);
            var store=(WindowTaskbar.IPropertyStore)link;
            WindowTaskbar.SetAppId(store,AppId);
            store.Commit();
            ((IPersistFile)link).Save(path,true);
        }
        finally { Marshal.ReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellLinkW
    {
        // Unused getters keep their vtable slots.
        void GetPath([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder path,int capacity,nint findData,uint flags);
        void GetIDList(); void SetIDList(); void GetDescription();
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory();
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments,int capacity);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(); void SetHotkey(); void GetShowCmd(); void SetShowCmd();
        void GetIconLocation([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder path,int capacity,out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path,int index);
        void SetRelativePath(); void Resolve();
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
