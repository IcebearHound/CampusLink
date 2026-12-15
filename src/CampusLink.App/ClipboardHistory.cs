using System.Security.Cryptography;
using System.Text;

namespace CampusLink.App;

internal sealed record ClipboardRecord(Guid Id, DateTimeOffset At, string Source, string Kind, byte[] Bytes, string Path)
{
    public string[] FilePaths => Encoding.UTF8.GetString(Bytes).Split('\0');

    public DataObject FileCopy()
    {
        var paths = FilePaths;
        foreach (string path in paths)
        {
            ReceivePaths.CheckChain(path);
            if (!File.Exists(path)) throw new FileNotFoundException();
        }
        return ClipboardBridge.FileCopy(paths);
    }
}

internal sealed class ClipboardHistory
{
    private const int MaxItems = 30;
    private const long MaxBytes = 32L << 20;
    private static readonly byte[] Entropy = "CampusLink.ClipboardHistory.v1"u8.ToArray();
    private readonly CacheLocations cache;
    private readonly List<ClipboardRecord> items = [];
    public IReadOnlyList<ClipboardRecord> Items => items;

    public ClipboardHistory(CacheLocations cache)
    {
        this.cache = cache;
        foreach (var (path, id) in Files(out _).OrderByDescending(x => File.GetLastWriteTimeUtc(x.Path)))
        {
            if (items.Any(x => x.Id == id)) continue;
            try
            {
                if (new FileInfo(path).Length > BrowserTransfers.MaxImage + 4096) continue;
                byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(path),Entropy,DataProtectionScope.CurrentUser);
                try
                {
                    using var reader = new BinaryReader(new MemoryStream(raw));
                    var at = new DateTimeOffset(reader.ReadInt64(),TimeSpan.Zero);
                    string source = reader.ReadString();
                    string kind = reader.ReadByte() switch { 1 => "text", 2 => "image", 3 => BrowserTransfers.ClipboardFilesKind, _ => "" };
                    int count = (int)(raw.Length-reader.BaseStream.Position);
                    if (count > 0 && count <= BrowserTransfers.Limit(kind) && source.Length is > 0 and <= 100)
                        items.Add(new(id,at,source,kind,reader.ReadBytes(count),path));
                }
                finally { CryptographicOperations.ZeroMemory(raw); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException) { }
            if (items.Count >= MaxItems || items.Sum(x => (long)x.Bytes.Length) >= MaxBytes) break;
        }
        items.Sort((a,b) => b.At.CompareTo(a.At));
    }

    // Store only local references, never another copy of the transfer. Windows paths cannot contain NUL.
    public void AddFiles(string[] paths, string source) =>
        Add(BrowserTransfers.ClipboardFilesKind, Encoding.UTF8.GetBytes(string.Join('\0',paths)), source);

    public void Add(string kind, byte[] bytes, string source)
    {
        source = new string(source.Where(c => !char.IsControl(c)).Take(100).ToArray());
        if (source.Length == 0) source = "未知来源";
        var newest = items.FirstOrDefault();
        string directory = cache.ClipboardHistoryRoot;
        bool duplicate = newest is not null && newest.Kind == kind && newest.Source == source &&
            string.Equals(directory,Path.GetDirectoryName(newest.Path),StringComparison.OrdinalIgnoreCase) &&
            newest.Bytes.AsSpan().SequenceEqual(bytes);
        Guid id = duplicate ? newest!.Id : Guid.NewGuid();
        string path = Path.Combine(directory,id.ToString("N")+".clip");
        string stage = path + ".tmp";
        ReceivePaths.CheckChain(stage);
        ReceivePaths.CheckChain(path);
        Directory.CreateDirectory(directory);
        var item = new ClipboardRecord(id,DateTimeOffset.UtcNow,source,kind,bytes,path);
        try
        {
            using var plain = new MemoryStream(bytes.Length + 512);
            using var writer = new BinaryWriter(plain,Encoding.UTF8,true);
            writer.Write(item.At.UtcTicks);
            writer.Write(source);
            writer.Write(kind switch
            {
                "text" => (byte)1, "image" => (byte)2, BrowserTransfers.ClipboardFilesKind => (byte)3,
                _ => throw new ArgumentException("未知的剪贴板记录类型。",nameof(kind))
            });
            writer.Write(bytes);
            byte[] secret = plain.ToArray();
            try { File.WriteAllBytes(stage,ProtectedData.Protect(secret,Entropy,DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(secret); }
            File.Move(stage,path,true);
        }
        finally { File.Delete(stage); }
        if (duplicate) items.RemoveAt(0);
        items.Insert(0,item);
        long total = items.Sum(x => (long)x.Bytes.Length);
        while (items.Count > MaxItems || total > MaxBytes)
        {
            total -= items[^1].Bytes.Length;
            Remove(items[^1]);
        }
    }

    public void Remove(ClipboardRecord item)
    {
        ReceivePaths.CheckChain(item.Path);
        File.Delete(item.Path);
        items.RemoveAll(x => x.Id == item.Id);
    }

    public (int Removed, int Failed) Trim(DateTime? cutoff)
    {
        int removed = 0;
        var candidates = Files(out int failures, includeStage:true);
        foreach (var (path, _) in candidates)
        {
            try
            {
                if (cutoff is { } time && File.GetLastWriteTimeUtc(path) >= time) continue;
                ReceivePaths.CheckChain(path);
                File.Delete(path);
                items.RemoveAll(x => string.Equals(x.Path,path,StringComparison.OrdinalIgnoreCase));
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures++; }
        }
        return (removed, failures);
    }

    private List<(string Path, Guid Id)> Files(out int failures, bool includeStage = false)
    {
        var files = new List<(string, Guid)>();
        failures = 0;
        foreach (string directory in cache.ClipboardHistoryRoots())
        {
            try
            {
                ReceivePaths.CheckChain(directory);
                foreach (string path in Directory.EnumerateFiles(directory,"*.clip*"))
                {
                    string name = Path.GetFileName(path);
                    if (name.Length <= 32 || !Guid.TryParseExact(name.AsSpan(0,32),"N",out var id) ||
                        (name[32..] != ".clip" && !(includeStage && name[32..] == ".clip.tmp"))) continue;
                    if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) continue;
                    files.Add((path,id));
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures++; }
        }
        return files;
    }
}
