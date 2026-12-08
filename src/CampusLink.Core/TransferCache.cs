namespace CampusLink.Core;

/// <summary>Application-owned, single-payload cache entries. Never recursively deletes.</summary>
public static class TransferCache
{
    private const string Prefix = "transfer-";
    public const string PartialName = "transfer.partial";
    public sealed record Cleanup(HashSet<string> Deleted, int Failed);

    public static string NewPayload(string root, string name) =>
        Path.Combine(root, Prefix + Guid.NewGuid().ToString("N"), name);

    public static string Publish(string part, string name)
    {
        var directory = Path.GetDirectoryName(part)!;
        // Browser protocol filenames are wire-compatible across platforms; also apply
        // the stricter Windows receive-path rules before exposing a real shell path.
        string path;
        try { path = ReceivePaths.Resolve(directory, name); }
        catch (IOException) { path = ReceivePaths.Resolve(directory, "CampusLink-" + name); }
        File.SetLastWriteTimeUtc(part, DateTime.UtcNow);
        if (!string.Equals(part, path, StringComparison.OrdinalIgnoreCase)) File.Move(part, path);
        else path = part;
        return path;
    }

    public static bool Contains(string root, string path) =>
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) +
            Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static Cleanup Clean(IEnumerable<string> roots, DateTime? cutoff, string? active, bool legacy = false)
    {
        var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int failures = 0;
        string? activeDirectory = active is null ? null : Path.GetDirectoryName(active);
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                ReceivePaths.CheckChain(root);
                foreach (var directory in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(directory);
                    if ((!legacy && (!name.StartsWith(Prefix, StringComparison.Ordinal) ||
                            !Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out _))) ||
                        (legacy && !Guid.TryParseExact(name, "N", out _)) ||
                        string.Equals(directory, activeDirectory, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        ReceivePaths.CheckChain(directory);
                        var entries = Directory.EnumerateFileSystemEntries(directory).ToArray();
                        if (!legacy && entries.Length > 1) continue;
                        foreach (var path in entries)
                        {
                            if (legacy && (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _) ||
                                Path.GetExtension(path) is not (".partial" or ".zip" or ".clip"))) continue;
                            var attributes = File.GetAttributes(path);
                            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                            if (cutoff is { } time && File.GetLastWriteTimeUtc(path) >= time) continue;
                            File.Delete(path);
                            deleted.Add(path);
                        }
                        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures++; }
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures++; }
        }
        return new(deleted, failures);
    }
}
