using System.Security.Cryptography;
using System.Text;

namespace CampusLink.App;

internal sealed record ClipboardRecord(Guid Id, DateTimeOffset At, string Source, string Kind, byte[] Bytes);

internal sealed class ClipboardHistory
{
    private const int MaxItems = 30;
    private const long MaxBytes = 32L << 20;
    private static readonly byte[] Entropy = "CampusLink.ClipboardHistory.v1"u8.ToArray();
    private readonly string directory;
    private readonly List<ClipboardRecord> items = [];
    public IReadOnlyList<ClipboardRecord> Items => items;

    public ClipboardHistory(string profile)
    {
        directory = Path.Combine(profile,"clipboard-history");
        if (!Directory.Exists(directory)) return;
        foreach (string path in Directory.EnumerateFiles(directory,"*.clip").OrderByDescending(File.GetLastWriteTimeUtc))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path),"N",out var id)) continue;
            try
            {
                if (new FileInfo(path).Length > BrowserTransfers.MaxImage + 4096) continue;
                byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(path),Entropy,DataProtectionScope.CurrentUser);
                try
                {
                    using var reader = new BinaryReader(new MemoryStream(raw));
                    var at = new DateTimeOffset(reader.ReadInt64(),TimeSpan.Zero);
                    string source = reader.ReadString();
                    string kind = reader.ReadByte() switch { 1 => "text", 2 => "image", _ => "" };
                    int count = (int)(raw.Length-reader.BaseStream.Position);
                    if (count > 0 && count <= BrowserTransfers.Limit(kind) && source.Length is > 0 and <= 100)
                        items.Add(new(id,at,source,kind,reader.ReadBytes(count)));
                }
                finally { CryptographicOperations.ZeroMemory(raw); }
            }
            catch (Exception ex) when (ex is IOException or CryptographicException or ArgumentException) { }
            if (items.Count >= MaxItems || items.Sum(x => (long)x.Bytes.Length) >= MaxBytes) break;
        }
        items.Sort((a,b) => b.At.CompareTo(a.At));
    }

    public void Add(string kind, byte[] bytes, string source)
    {
        source = new string(source.Where(c => !char.IsControl(c)).Take(100).ToArray());
        if (source.Length == 0) source = "未知来源";
        var newest = items.FirstOrDefault();
        bool duplicate = newest is not null && newest.Kind == kind && newest.Source == source && newest.Bytes.AsSpan().SequenceEqual(bytes);
        var item = new ClipboardRecord(duplicate ? newest!.Id : Guid.NewGuid(),DateTimeOffset.UtcNow,source,kind,bytes);
        Directory.CreateDirectory(directory);
        string stage = PathFor(item.Id) + ".tmp";
        try
        {
            using var plain = new MemoryStream(bytes.Length + 512);
            using var writer = new BinaryWriter(plain,Encoding.UTF8,true);
            writer.Write(item.At.UtcTicks);
            writer.Write(source);
            writer.Write(kind == "text" ? (byte)1 : (byte)2);
            writer.Write(bytes);
            byte[] secret = plain.ToArray();
            try { File.WriteAllBytes(stage,ProtectedData.Protect(secret,Entropy,DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(secret); }
            File.Move(stage,PathFor(item.Id),true);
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
        File.Delete(PathFor(item.Id));
        items.RemoveAll(x => x.Id == item.Id);
    }

    public void Clear()
    {
        if (Directory.Exists(directory))
            foreach (string path in Directory.EnumerateFiles(directory,"*.clip*"))
                if (Guid.TryParseExact(Path.GetFileName(path).Split('.')[0],"N",out _) &&
                    (path.EndsWith(".clip",StringComparison.Ordinal) || path.EndsWith(".clip.tmp",StringComparison.Ordinal)))
                    File.Delete(path);
        items.Clear();
    }

    private string PathFor(Guid id) => Path.Combine(directory,id.ToString("N") + ".clip");
}
