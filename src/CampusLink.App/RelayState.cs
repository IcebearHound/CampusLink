using System.Collections.ObjectModel;
using System.ComponentModel;

namespace CampusLink.App;

// Desktop preferences and saved-file history do not depend on a pairing session.
public sealed class RelayState(Profile profile) : INotifyPropertyChanged
{
    private string page = "Workspace";
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? Notice;
    public event Action<HistoryEntry>? FileReceived;
    public ObservableCollection<HistoryEntry> Received { get; } = new(profile.History.Where(x => File.Exists(x.Local)));
    // The inbox is a receipt log. Unlike drag sources it also includes moved or unavailable files.
    internal IReadOnlyList<HistoryEntry> RecentReceipts => profile.History;
    public Preferences Options => profile.Settings;
    public string Machine => BrowserInvitation.NameFor(Options.DeviceName ?? Environment.MachineName);
    public string DataDirectory => profile.Root;
    internal UsageStatistics Usage { get; } = new(profile.Root);
    internal WorkspaceFiles Workspace { get; } = new(Path.Combine(profile.Root, "shared-workspace"));
    internal string CacheKey => profile.CacheKey;
    internal bool IsDefaultProfile => profile.IsDefault;
    public bool HasReceived => Received.Count > 0;
    public string ReceivedCount => HasReceived ? $"{Received.Count} 项可拖出" : "等待文件";
    public string Page { get => page; set { page = value; Change(nameof(Page), nameof(PageTitle), nameof(PageDescription)); } }
    public string PageTitle => page switch { "Connect" => "设备", "Clipboard" => "剪贴板", "Inbox" => "最近接收", "Usage" => "统计", "Settings" => "设置", _ => "工作台" };
    public string PageDescription => page switch
    {
        "Connect" => "邀请新设备，或重新连接信任的电脑。",
        "Clipboard" => "在已连接的设备之间共享剪贴板。",
        "Usage" => "查看本机的文件传输与远程会话用量。",
        "Settings" => "偏好保存在这台电脑上。",
        "Inbox" => "查找这台电脑最近收到的文件，最多保留 100 条记录。",
        _ => "拖到设备组直接发送，或先存到本机。"
    };
    internal void RenameDevice(string value)
    {
        string name=BrowserInvitation.NameFor(string.IsNullOrWhiteSpace(value) ? Environment.MachineName : value);
        if (name==Machine) return;
        var previous=Options.DeviceName;
        Options.DeviceName=name==Environment.MachineName ? null : name;
        try { profile.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Options.DeviceName=previous;
            Say("无法保存本机名称，请检查本机设置目录的写入权限。");
            return;
        }
        Change(nameof(Machine));
    }
    public string ReceiveDirectory => Options.ReceiveDirectory;
    public bool TrayOnClose { get => Options.TrayOnClose; set { Options.TrayOnClose = value; Save(); Change(nameof(TrayOnClose)); } }
    public bool WidgetPinned { get => Options.WidgetPinned; set { Options.WidgetPinned = value; Save(); Change(nameof(WidgetPinned)); } }
    public bool WidgetOnDrag { get => Options.WidgetOnDrag; set { Options.WidgetOnDrag = value; Save(); Change(nameof(WidgetOnDrag)); } }
    public bool WidgetOnReceive { get => Options.WidgetOnReceive; set { Options.WidgetOnReceive = value; Save(); Change(nameof(WidgetOnReceive)); } }
    public WidgetCorner WidgetPosition
    {
        get => Enum.IsDefined(Options.WidgetPosition) ? Options.WidgetPosition : WidgetCorner.BottomRight;
        set => SetPreference(WidgetPosition, value, v => Options.WidgetPosition = v);
    }
    public bool ConfirmRecipient
    {
        get => Options.ConfirmRecipient;
        set => SetPreference(ConfirmRecipient, value, v => Options.ConfirmRecipient = v);
    }
    public AccentScheme Accent
    {
        get => Enum.IsDefined(Options.Accent) ? Options.Accent : AccentScheme.Blue;
        set => SetPreference(Accent, value, v => Options.Accent = v);
    }
    public bool CompactNavigation
    {
        get => Options.CompactNavigation;
        set => SetPreference(CompactNavigation, value, v => Options.CompactNavigation = v);
    }
    public string StartPage
    {
        get => Options.StartPage is "Connect" or "Clipboard" or "Inbox" or "Usage" or "Activity" ? Options.StartPage : "Workspace";
        set => SetPreference(StartPage, value, v => Options.StartPage = v);
    }
    public bool KeepClipboardHistory
    {
        get => Options.KeepClipboardHistory;
        set => SetPreference(KeepClipboardHistory, value, v => Options.KeepClipboardHistory = v);
    }
    public bool HideClipboardPreviews
    {
        get => Options.HideClipboardPreviews;
        set => SetPreference(HideClipboardPreviews, value, v => Options.HideClipboardPreviews = v);
    }

    private void SetPreference<T>(T previous, T value, Action<T> assign,
        [System.Runtime.CompilerServices.CallerMemberName] string property = "")
    {
        if (EqualityComparer<T>.Default.Equals(previous, value)) return;
        assign(value);
        try { profile.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            assign(previous);
            Say("未能保存更改，已恢复原设置。请检查配置目录的写入权限。");
        }
        Change(property);
    }
    public AppearanceMode Appearance
    {
        get => Options.Appearance is { } mode && Enum.IsDefined(mode) ? mode : Options.LightTheme switch
        {
            true => AppearanceMode.Light,
            false => AppearanceMode.Dark,
            null => AppearanceMode.System
        };
        set
        {
            if (value == Appearance) return;
            Options.Appearance = value;
            // Keep the explicit preference readable if the user rolls back to an older version.
            Options.LightTheme = value == AppearanceMode.System ? null : value == AppearanceMode.Light;
            Save();
            Change(nameof(Appearance));
        }
    }
    public bool Startup
    {
        get => profile.Startup;
        set
        {
            try { profile.Startup = value; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("无法修改当前用户的开机启动设置。"); }
            Change(nameof(Startup));
        }
    }

    private void Change(params string[] properties)
    {
        foreach (var p in properties) PropertyChanged?.Invoke(this, new(p));
    }

    public void Say(string message) => Notice?.Invoke(message);
    public void Save()
    {
        try { profile.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("无法保存本地设置。"); }
    }

    internal bool TrySetStreamSystemShortcuts(bool enabled)
    {
        bool previous=Options.ForwardStreamSystemShortcuts;
        if (enabled==previous) return true;
        Options.ForwardStreamSystemShortcuts=enabled;
        try { profile.Save(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Options.ForwardStreamSystemShortcuts=previous;
            return false;
        }
    }

    internal bool SaveQuickAccess(List<QuickAccessItem> items)
    {
        var previous=Options.QuickAccess;
        Options.QuickAccess=items;
        try { profile.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Options.QuickAccess=previous;
            Say("无法保存快捷访问。请检查本机设置目录的写入权限。");
            return false;
        }
        return true;
    }

    public void SetReceiveDirectory(string dir)
    {
        Options.ReceiveDirectory = dir;
        Save();
        Change(nameof(ReceiveDirectory));
    }

    public void ClearReceived()
    {
        ForgetReceipts(RecentReceipts.ToHashSet());
    }

    internal void ForgetReceipts(IReadOnlySet<HistoryEntry> entries)
    {
        try { profile.ForgetReceipts(entries); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("无法清除接收记录。"); return; }
        foreach (var item in Received.Where(entries.Contains).ToArray()) Received.Remove(item);
        Change(nameof(HasReceived), nameof(ReceivedCount), nameof(RecentReceipts));
    }

    internal void ForgetCacheFiles(IReadOnlySet<string> deleted)
    {
        try { profile.ForgetCacheFiles(deleted); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("缓存已清理，但无法更新磁盘上的接收记录。"); }
        foreach (var entry in Received.Where(x => x.Temporary && deleted.Contains(x.Local)).ToArray()) Received.Remove(entry);
        Change(nameof(HasReceived), nameof(ReceivedCount), nameof(RecentReceipts));
    }

    internal void RecordReceived(Guid id,string path,long size,bool temporary=false,bool notify=false)
    {
        var entry = new HistoryEntry(id,path,size,DateTimeOffset.Now,temporary);
        try { profile.Record(entry); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("已保存文件，但无法更新接收记录。"); }
        foreach (var old in Received.Where(x => x.Id == entry.Id).ToArray()) Received.Remove(old);
        Received.Insert(0,entry);
        if (Received.Count > 100) Received.RemoveAt(100);
        Change(nameof(HasReceived),nameof(ReceivedCount),nameof(RecentReceipts));
        if (notify) FileReceived?.Invoke(entry);
    }
}

internal static class FileSize
{
    public static string Format(double bytes) => bytes < 1024 ? $"{bytes:0} B" :
        bytes < 1 << 20 ? $"{bytes / 1024:0.#} KiB" : bytes < 1 << 30 ? $"{bytes / (1 << 20):0.#} MiB" : $"{bytes / (1 << 30):0.##} GiB";
}
