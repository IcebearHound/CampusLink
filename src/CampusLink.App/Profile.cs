using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace CampusLink.App;

public sealed record SavedWorkbenchGroup(Guid Id, string? Name, List<GroupPairing>? Pairings = null, bool Trusted = false);
public sealed record GroupPairing(string Name, DateTimeOffset At, string? Mailbox = null, bool Paused = false);

public sealed class Preferences
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceName { get; set; }
    public string ReceiveDirectory { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "CampusLink");
    // Keep the 0.7.0 setting interoperable with rollback, including an existing opt-out.
    [JsonPropertyName("WorkspaceDrive")] public bool ShowWorkspaceInThisPc { get; set; } = true;
    public bool TrayOnClose { get; set; } = true;
    public bool WidgetPinned { get; set; } = true;
    [JsonPropertyName("ShareDriveWrites")] public bool ShareFolderWrites { get; set; } = true;
    public bool WidgetShown { get; set; }
    public bool WidgetOnDrag { get; set; } = true;
    public bool WidgetOnReceive { get; set; } = true;
    public WidgetCorner WidgetPosition { get; set; } = WidgetCorner.BottomRight;
    public bool ConfirmRecipient { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FirstRunGuideCompleted { get; set; }
    public string? FileCacheFolder { get; set; }
    public string? ClipboardCacheFolder { get; set; }
    public List<string> PreviousCacheRoots { get; set; } = [];
    public int CacheRetentionDays { get; set; }
    public string? CacheKey { get; set; }
    public WidgetKey? WidgetShowShortcut { get; set; } = WidgetKey.ShowDefault;
    public WidgetKey? WidgetPinShortcut { get; set; } = WidgetKey.PinDefault;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LightTheme { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppearanceMode? Appearance { get; set; }
    public AccentScheme Accent { get; set; }
    public bool CompactNavigation { get; set; }
    public string StartPage { get; set; } = "Workspace";
    public bool KeepClipboardHistory { get; set; } = true;
    public bool HideClipboardPreviews { get; set; }
    public List<SavedWorkbenchGroup> WorkbenchGroups { get; set; } = [];
    public List<QuickAccessItem> QuickAccess { get; set; } = [];
    public bool AutoCheckUpdates { get; set; } = true;
    public bool UpdatePrompts { get; set; } = true;
    public bool ForwardStreamSystemShortcuts { get; set; } = true;
    public DateTimeOffset? LastUpdateCheck { get; set; }
    // Keep settings from an older or newer installation intact when saving this profile.
    [JsonExtensionData] public Dictionary<string,JsonElement>? Unrecognized { get; set; }
}

public sealed record HistoryEntry(Guid Id, string Local, long Size, DateTimeOffset At, bool Temporary = false)
{
    public string StorageLabel => Temporary ? "临时缓存" : "已保存";
}

public sealed class Profile
{
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusLink");
    public string Root { get; }
    public Preferences Settings { get; }
    public List<HistoryEntry> History { get; }
    public bool IsDefault { get; }
    public string CacheKey { get; }

    public Profile(string? directory)
    {
        IsDefault = directory is null;
        Root = directory ?? DefaultRoot;
        Directory.CreateDirectory(Root);
        Settings = Read<Preferences>("settings.json") ?? new() { FirstRunGuideCompleted = false };
        History = Read<List<HistoryEntry>>("received.json") ?? [];
        CacheKey = Settings.CacheKey ?? ReadCacheKey();
        if (CacheKey.Length != 12 || !CacheKey.All(Uri.IsHexDigit))
            throw new JsonException("缓存标识无效。");
        if (Settings.CacheKey is null)
        {
            Settings.CacheKey = CacheKey;
            Save();
        }
    }

    private string ReadCacheKey()
    {
        // Existing cache folders use the old profile certificate's fingerprint prefix.
        // Read it once to retain those paths; new profiles do not create certificates.
        var path=Path.Combine(Root,"identity.dat");
        if (!File.Exists(path)) return Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        byte[] bytes=ProtectedData.Unprotect(File.ReadAllBytes(path),"CampusLink.Windows.Profile.v1"u8.ToArray(),DataProtectionScope.CurrentUser);
        try
        {
            using var certificate=X509CertificateLoader.LoadPkcs12(bytes,"",X509KeyStorageFlags.EphemeralKeySet);
            return certificate.GetCertHashString(HashAlgorithmName.SHA256)[..12];
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private T? Read<T>(string file)
    {
        var path = Path.Combine(Root, file);
        return !File.Exists(path) ? default : JsonSerializer.Deserialize<T>(File.ReadAllBytes(path));
    }

    private void Atomic(string name, byte[] bytes)
    {
        var path = Path.Combine(Root, name);
        var stage = path + ".tmp";
        File.WriteAllBytes(stage, bytes);
        File.Move(stage, path, true);
    }

    public void Save() => Atomic("settings.json", JsonSerializer.SerializeToUtf8Bytes(Settings,
        new JsonSerializerOptions { WriteIndented = true }));

    public void Record(HistoryEntry entry)
    {
        History.RemoveAll(x => x.Id == entry.Id);
        History.Insert(0, entry);
        if (History.Count > 100) History.RemoveRange(100, History.Count - 100);
        Atomic("received.json", JsonSerializer.SerializeToUtf8Bytes(History));
    }

    public void ClearHistory()
    {
        File.Delete(Path.Combine(Root, "received.json"));
        History.Clear();
    }

    public void ForgetReceipts(IReadOnlySet<HistoryEntry> entries)
    {
        var kept = History.Where(item => !entries.Contains(item)).ToList();
        if (kept.Count == History.Count) return;
        if (kept.Count == 0) { ClearHistory(); return; }
        Atomic("received.json", JsonSerializer.SerializeToUtf8Bytes(kept));
        History.RemoveAll(entries.Contains);
    }

    public void ForgetCacheFiles(IReadOnlySet<string> deleted)
    {
        if (History.RemoveAll(x => x.Temporary && deleted.Contains(x.Local)) > 0)
            Atomic("received.json", JsonSerializer.SerializeToUtf8Bytes(History));
    }

    public bool Startup
    {
        get => IsDefault && Registry.CurrentUser.OpenSubKey(StartupKey) is { } key && ReadStartup(key);
        set
        {
            if (!IsDefault) return;
            using var key = Registry.CurrentUser.CreateSubKey(StartupKey);
            if (value) key.SetValue("CampusLink", $"\"{Environment.ProcessPath}\" --tray");
            else key.DeleteValue("CampusLink", false);
        }
    }

    private static bool ReadStartup(RegistryKey key)
    {
        using (key) return key.GetValue("CampusLink") is string;
    }
}
