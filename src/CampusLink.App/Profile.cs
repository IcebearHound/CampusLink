using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace CampusLink.App;

public sealed class Preferences
{
    public string ReceiveDirectory { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "CampusLink");
    public List<Device> Devices { get; set; } = [];
    public string? LastDevice { get; set; }
    public string? ListenAddress { get; set; }
    public int Port { get; set; } = 48620;
    public bool AutoAccept { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public bool TrayOnClose { get; set; } = true;
    public bool WidgetPinned { get; set; } = true;
    public bool WidgetShown { get; set; }
    public bool WidgetOnDrag { get; set; } = true;
    public bool WidgetOnReceive { get; set; } = true;
    public string? FileCacheFolder { get; set; }
    public string? ClipboardCacheFolder { get; set; }
    public List<string> PreviousCacheRoots { get; set; } = [];
    public int CacheRetentionDays { get; set; }
    public WidgetKey? WidgetShowShortcut { get; set; } = WidgetKey.ShowDefault;
    public WidgetKey? WidgetPinShortcut { get; set; } = WidgetKey.PinDefault;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LightTheme { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppearanceMode? Appearance { get; set; }
    public bool ClipText { get; set; } = true;
    public bool ClipImage { get; set; } = true;
    public bool ClipFiles { get; set; }
    public int ClipDirection { get; set; }
    public string? PairingService { get; set; }
    public bool AutoCheckUpdates { get; set; } = true;
    public bool UpdatePrompts { get; set; } = true;
    public DateTimeOffset? LastUpdateCheck { get; set; }
}

public sealed record HistoryEntry(Guid Id, string Local, long Size, DateTimeOffset At, bool Temporary = false)
{
    public string StorageLabel => Temporary ? "临时缓存" : "已保存";
}

public sealed class Profile
{
    private static readonly byte[] Entropy = "CampusLink.Windows.Profile.v1"u8.ToArray();
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public string Root { get; }
    public Preferences Settings { get; }
    public List<HistoryEntry> History { get; }
    public X509Certificate2 Identity { get; }
    public string Pin { get; }
    public bool IsDefault { get; }

    public Profile(string? directory)
    {
        IsDefault = directory is null;
        Root = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusLink");
        Directory.CreateDirectory(Root);
        Settings = Read<Preferences>("settings.json") ?? new();
        History = Read<List<HistoryEntry>>("received.json") ?? [];
        var identity = Path.Combine(Root, "identity.dat");
        if (File.Exists(identity))
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(identity), Entropy, DataProtectionScope.CurrentUser);
            try { Identity = X509CertificateLoader.LoadPkcs12(bytes, "", X509KeyStorageFlags.UserKeySet); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        else
        {
            using var cert = Peer.NewIdentity();
            var bytes = cert.Export(X509ContentType.Pfx, "");
            try
            {
                Atomic("identity.dat", ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser));
                Identity = X509CertificateLoader.LoadPkcs12(bytes, "", X509KeyStorageFlags.UserKeySet);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        Pin = Peer.Pin(Identity);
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
