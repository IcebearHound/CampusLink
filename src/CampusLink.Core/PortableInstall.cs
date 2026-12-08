using System.IO.Compression;
using System.Text.Json;

namespace CampusLink.Core;

public sealed record InstallManifest(string Product, string Version, string[] Files);

public static class PortableInstall
{
    public const string ManifestName = ".campuslink-install.json";
    public const string Executable = "CampusLink.exe";
    private const string Product = "CampusLink.Windows";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static InstallManifest Inspect(string root)
    {
        ReceivePaths.CheckChain(root);
        string manifestPath = Path.Combine(root, ManifestName);
        var manifestFile = new FileInfo(manifestPath);
        if (!manifestFile.Exists || manifestFile.Length > 512 * 1024 || IsLink(manifestPath))
            throw new IOException("请先把新版便携包完整解压到独立、可写的文件夹。");
        var m = JsonSerializer.Deserialize<InstallManifest>(File.ReadAllBytes(manifestPath), Json);
        if (m?.Product != Product || !Version.TryParse(m.Version, out var version) ||
            version.Build < 0 || version.Revision >= 0 || m.Files is not { Length: > 0 and <= 3000 })
            throw new InvalidDataException("便携包清单无效。");
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestName };
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in m.Files)
        {
            if (string.IsNullOrEmpty(relative) || !files.Add(relative)) throw new InvalidDataException("便携包清单含有重复文件。");
            ReceivePaths.Resolve(root, relative);
            for (int i = relative.LastIndexOf('/'); i > 0; i = relative.LastIndexOf('/', i - 1)) dirs.Add(relative[..i]);
        }
        if (!files.Contains(Executable)) throw new InvalidDataException("便携包缺少可执行文件。");
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.TryPop(out var folder))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("更新目录包含链接，不能原地更新。");
                string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    if (!dirs.Contains(relative)) throw new IOException("程序目录内有非安装内容；请先移出这些文件。");
                    stack.Push(path);
                }
                else if (!files.Remove(relative)) throw new IOException("程序目录内有非安装内容；请先移出这些文件。");
            }
        }
        if (files.Count != 0) throw new IOException("程序目录缺少文件。请重新解压便携包。");
        return m;
    }

    public static async Task ExtractAsync(string zip, string target, Version release, CancellationToken ct)
    {
        if (Path.Exists(target)) throw new IOException("暂存目录已存在。");
        ReceivePaths.CheckChain(Path.GetDirectoryName(target)!);
        Directory.CreateDirectory(target);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        using var archive = ZipFile.OpenRead(zip);
        if (archive.Entries.Count is < 1 or > 3300) throw new InvalidDataException("更新包文件数量异常。");
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var relative = entry.FullName;
            if (relative.Length == 0 || relative.Contains('\\') || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("更新包包含不受支持的文件路径。");
            bool directory = relative.EndsWith('/');
            if (directory) relative = relative[..^1];
            if (!names.Add(relative)) throw new InvalidDataException("更新包有重复文件。");
            var output = ReceivePaths.Resolve(target, relative);
            if (directory) { Directory.CreateDirectory(output); continue; }
            if (entry.Length < 0 || entry.Length > 512L * 1024 * 1024 - total)
                throw new InvalidDataException("更新包展开后过大。");
            total += entry.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await using var source = entry.Open();
            await using var dest = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true);
            var buffer = new byte[128 * 1024];
            long remaining = entry.Length;
            for (int n; (n = await source.ReadAsync(buffer, ct)) != 0;)
            {
                remaining -= n;
                if (remaining < 0) throw new InvalidDataException("ZIP 声明的文件大小不符。");
                await dest.WriteAsync(buffer.AsMemory(0, n), ct);
            }
            if (remaining != 0) throw new InvalidDataException("ZIP 文件不完整。");
        }
        if (Version.Parse(Inspect(target).Version) != release) throw new InvalidDataException("更新包版本与发行版不一致。");
    }

    public static void Clone(string source, string destination)
    {
        var manifest = Inspect(source);
        if (Path.Exists(destination)) throw new IOException("启动器目录已存在。");
        Directory.CreateDirectory(destination);
        foreach (var relative in manifest.Files.Append(ManifestName))
        {
            var dest = ReceivePaths.Resolve(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(ReceivePaths.Resolve(source, relative), dest);
        }
    }

    public static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}

public sealed class PortableWorkspace
{
    private const string Owner = "installation.txt";
    public string Install { get; }
    public string Root { get; }
    public string Previous => Path.Combine(Root, "previous");
    public string Journal => Path.Combine(Root, "pending.json");

    public PortableWorkspace(string install)
    {
        Install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(install));
        var parent = Path.GetDirectoryName(Install) ?? throw new IOException("不能从磁盘根目录原地更新。");
        Root = Path.Combine(parent, "." + Path.GetFileName(Install) + ".campuslink");
    }

    public void EnsureOwned(bool create = false, bool initializedRoot = false)
    {
        ReceivePaths.CheckChain(Root);
        var signature = Path.Combine(Root, Owner);
        if (create && (initializedRoot || !Directory.Exists(Root)))
        {
            Directory.CreateDirectory(Root);
            using var file = new FileStream(signature, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(file);
            writer.Write(Install);
        }
        if (!File.Exists(signature) || PortableInstall.IsLink(signature) ||
            new FileInfo(signature).Length > 4096 || !string.Equals(File.ReadAllText(signature), Install, StringComparison.OrdinalIgnoreCase))
            throw new IOException("旁边的更新目录不属于本安装，未修改任何文件。");
    }

    public string Job(Guid id) => Path.Combine(Root, "job-" + id.ToString("N"));
    public FileStream Lock()
    {
        EnsureOwned();
        string name = Path.Combine(Root, "update.lock");
        if (File.Exists(name) && PortableInstall.IsLink(name)) throw new IOException("无效的更新锁文件。");
        return new FileStream(name, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    public Version? AvailableRollback()
    {
        if (!Directory.Exists(Root) || !Directory.Exists(Previous) || File.Exists(Journal)) return null;
        EnsureOwned();
        return Version.Parse(PortableInstall.Inspect(Previous).Version);
    }

    // Callers hold the workspace lock. After the switch, the old installation stays
    // intact until the replacement process confirms that it reached its UI.
    public async Task<bool> SwitchAsync(Guid id, bool rollback, Func<Task<bool>> startAndCheck)
    {
        EnsureOwned();
        var job = Job(id);
        ReceivePaths.CheckChain(job);
        string target = rollback ? Previous : Path.Combine(job, "next");
        string held = Path.Combine(job, "held");
        string older = Path.Combine(job, "older");
        var current = Version.Parse(PortableInstall.Inspect(Install).Version);
        var candidate = Version.Parse(PortableInstall.Inspect(target).Version);
        if (rollback ? candidate >= current : candidate <= current) throw new IOException("更新包的版本方向无效。");
        if (!rollback && Directory.Exists(Previous)) PortableInstall.Inspect(Previous);
        if (Path.Exists(held) || Path.Exists(older)) throw new IOException("发现未完成的更新，请保留备份并退出重试。");
        Directory.Move(Install, held);
        bool switched = false;
        try
        {
            Directory.Move(target, Install);
            switched = true;
            if (!await startAndCheck()) throw new IOException("新版本未完成启动检查。");
        }
        catch
        {
            if (switched) Directory.Move(Install, target);
            Directory.Move(held, Install);
            return false;
        }
        // Install is healthy. Replace the old backup only now.
        if (!rollback)
        {
            if (Directory.Exists(Previous)) Directory.Move(Previous, older);
            Directory.Move(held, Previous);
            DeleteOwnedTree(older);
        }
        else DeleteOwnedTree(held);
        return true;
    }

    public static void DeleteOwnedTree(string root)
    {
        if (!Directory.Exists(root)) return;
        ReceivePaths.CheckChain(root);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("更新清理拒绝跟随链接。");
            if (attrs.HasFlag(FileAttributes.Directory)) DeleteOwnedTree(path); else File.Delete(path);
        }
        Directory.Delete(root);
    }
}
