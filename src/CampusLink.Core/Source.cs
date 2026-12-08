namespace CampusLink.Core;

public sealed record Source(string Local, string Relative)
{
    public static IReadOnlyList<Source> Collect(IEnumerable<string> paths)
    {
        var items = new List<Source>();
        foreach (var path in paths)
        {
            var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (File.Exists(target))
            {
                if (!File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
                    items.Add(new(target, Path.GetFileName(target)));
            }
            else if (Directory.Exists(target) && !File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
            {
                string name = Path.GetFileName(target);
                if (name.Length == 0) throw new IOException("请选择文件夹，不要发送整个磁盘。");
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
                foreach (var file in Directory.EnumerateFiles(target, "*", options))
                {
                    items.Add(new(file, name + "/" + Path.GetRelativePath(target, file).Replace('\\', '/')));
                    if (items.Count > 10000) throw new IOException("一次最多发送 10,000 个文件。");
                }
            }
            if (items.Count > 10000) throw new IOException("一次最多发送 10,000 个文件。");
        }
        return items;
    }
}
