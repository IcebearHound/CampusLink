namespace CampusLink.Core;

public static class ReceivePaths
{
    private static readonly string[] Devices = ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"];
    private const string Staging = ".campuslink-parts";

    public static string Resolve(string root, string relative)
    {
        if (relative.Length is 0 or > 850) throw new IOException("文件相对路径过长或为空。");
        var parts = relative.Split('/');
        foreach (var part in parts)
        {
            var stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (part.Length is 0 or > 240 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => c < 32 || "<>:\"\\|?*".Contains(c)) ||
                part.Equals(Staging, StringComparison.OrdinalIgnoreCase) || Devices.Contains(stem) ||
                (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789¹²³".Contains(stem[3])))
                throw new IOException("对端文件名包含不安全的路径或 Windows 保留名称。");
        }
        root = Path.GetFullPath(root);
        CheckChain(root);
        var dir = root;
        foreach (var part in parts)
        {
            dir = Path.Combine(dir, part);
            RejectLink(dir);
        }
        if (!dir.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !Path.EndsInDirectorySeparator(root))
            throw new IOException("文件不能写入接收目录之外。");
        return dir;
    }

    public static string Staged(string root, string pin, Guid id, string hash)
    {
        if (!Invitation.IsPin(pin) || !Invitation.IsPin(hash) || id == Guid.Empty) throw new IOException("文件身份无效。");
        root = Path.GetFullPath(root);
        CheckChain(root);
        string dir = Path.Combine(root, Staging);
        RejectLink(dir);
        Directory.CreateDirectory(dir);
        RejectLink(dir);
        string file = Path.Combine(dir, $"{pin[..32]}-{id:N}-{hash}.partial");
        RejectLink(file);
        return file;
    }

    public static void CheckChain(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
            RejectLink(current.FullName);
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("接收路径不能经过符号链接或重解析点。");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    public static string Unique(string destination)
    {
        string parent = Path.GetDirectoryName(destination)!;
        string name = Path.GetFileNameWithoutExtension(destination), ext = Path.GetExtension(destination);
        for (int i = 2; i < 10_000; i++)
        {
            string candidate = Path.Combine(parent, $"{name} ({i}){ext}");
            if (!Path.Exists(candidate)) return candidate;
        }
        throw new IOException("无法生成不冲突的文件名。");
    }
}
