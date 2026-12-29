using System.Globalization;
using System.Runtime.InteropServices;

namespace CampusLink.Core;

/// <summary>Durable workspace files. Incomplete copies stay out of the visible folder.</summary>
public sealed class WorkspaceFiles(string root)
{
    private static readonly StringComparer Names=StringComparer.Create(CultureInfo.CurrentCulture,
        CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
    public string Root { get; } = Path.GetFullPath(root);
    public string RemovedRoot => Root + "-removed";
    internal string StagingRoot => Root + "-parts";
    private readonly object gate = new();
    private readonly Dictionary<string, (long Length, DateTime Written)> observed = new(StringComparer.OrdinalIgnoreCase);

    public void Open()
    {
        ReceivePaths.CheckChain(Root);
        Directory.CreateDirectory(Root);
    }

    public IReadOnlyList<WorkspaceEntry> Browse(string folder)
    {
        if (folder.Length == 0) Open();
        return EnumerateFolder(folder,CancellationToken.None).OrderBy(e=>e.Size.HasValue).ThenBy(e=>e.Name,Names).ToArray();
    }

    // Search walks the same visible entries as Browse, without creating roots,
    // sorting every folder or retaining a second index of the user's files.
    public IEnumerable<WorkspaceEntry> EnumerateFolder(string folder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (folder.Length == 0) ReceivePaths.CheckChain(Root);
        var directory = folder.Length == 0 ? Root : ReceivePaths.Resolve(Root, folder);
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
        {
            token.ThrowIfCancellationRequested();
            var relative = folder.Length == 0 ? item.Name : folder + "/" + item.Name;
            try { ReceivePaths.Validate(relative); }
            catch (IOException) { continue; }
            WorkspaceEntry entry;
            try
            {
                entry = item is FileInfo file
                    ? new(item.Name, relative, file.Length)
                    : new(item.Name, relative, null);
            }
            catch (FileNotFoundException) { continue; } // Renamed or deleted during enumeration.
            catch (DirectoryNotFoundException) { continue; }
            yield return entry;
        }
    }

    public Source BrowseFile(string relative)
    {
        var path = ReceivePaths.Resolve(Root, relative);
        if (!File.Exists(path)) throw new FileNotFoundException();
        return new(path, relative);
    }

    public string MoveToRemoved(string relative) => MoveToRemoved(relative, null);
    public string MoveToRemoved(WorkspaceEntry entry) => MoveToRemoved(entry.Relative, entry);

    private string MoveToRemoved(string relative, WorkspaceEntry? expected)
    {
        lock (gate)
        {
            var path = ReceivePaths.Resolve(Root, relative);
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("无法移除重解析点。");
            bool isFolder = (attributes & FileAttributes.Directory) != 0;
            if (expected is not null && (isFolder != (expected.Size is null) ||
                !isFolder && new FileInfo(path).Length != expected.Size ||
                expected.Written is { } written && File.GetLastWriteTimeUtc(path)!=written))
                throw new IOException("所选文件已变化，请刷新后重试。");
            var destination = ReceivePaths.Resolve(RemovedRoot, Path.GetFileName(path));
            Directory.CreateDirectory(RemovedRoot);
            var target = Path.Exists(destination) ? ReceivePaths.Unique(destination) : destination;
            ReceivePaths.CheckChain(RemovedRoot);
            if (isFolder) Directory.Move(path, target);
            else File.Move(path, target);
            return target;
        }
    }

    public string NewPart()
    {
        ReceivePaths.CheckChain(StagingRoot);
        Directory.CreateDirectory(StagingRoot);
        return Path.Combine(StagingRoot, Guid.NewGuid().ToString("N") + ".partial");
    }

    public string PublishFromCache(string part, string relative)
    {
        if (string.Equals(Path.GetPathRoot(part), Path.GetPathRoot(Root), StringComparison.OrdinalIgnoreCase))
        {
            MarkExternalFile(part);
            return Publish(part, relative);
        }
        // A cross-volume move can expose a partial copy. Stage on the workspace volume first.
        var local = NewPart();
        try
        {
            File.Copy(part, local);
            MarkExternalFile(local);
            var path = Publish(local, relative);
            DeletePart(part);
            return path;
        }
        finally { DeletePart(local); }
    }

    private static void MarkExternalFile(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Keep Windows' external-file warning where the workspace supports alternate streams.
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private static void DeletePart(string part)
    {
        try { File.Delete(part); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public string Publish(string part, string relative)
    {
        lock (gate)
        {
            var path = ReceivePaths.Resolve(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            path = ReceivePaths.Resolve(Root, relative);
            // A different process can create the destination between the check and move.
            for (int attempt = 0; attempt < 100; attempt++)
            {
                var target = Path.Exists(path) ? ReceivePaths.Unique(path) : path;
                try { File.Move(part, target); }
                catch (IOException) when (Path.Exists(target) && File.Exists(part)) { continue; }
                observed[target] = Stamp(target);
                return target;
            }
            throw new IOException("同名文件正在被其他程序保存，请重试。");
        }
    }

    public string? Relative(string path)
    {
        var relative = Path.GetRelativePath(Root, path).Replace('\\', '/');
        return relative is "." or ".." || relative.StartsWith("../", StringComparison.Ordinal) ||
            Path.IsPathRooted(relative) ? null : relative;
    }

    public Task<IReadOnlyList<Source>> ImportAsync(string[] paths, IProgress<(int Saved, int Total)>? progress = null) =>
        ImportAsync(paths,progress,null,CancellationToken.None);

    internal async Task<IReadOnlyList<Source>> ImportAsync(string[] paths, IProgress<(int Saved, int Total)>? progress,
        IProgress<(string File,long Count,long Size)>? copying,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new List<Source>();
        var candidates = Source.Collect(paths);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        progress?.Report((0,candidates.Count));
        void Report()
        {
            if (result.Count != candidates.Count && clock.ElapsedMilliseconds < 90) return;
            progress?.Report((result.Count,candidates.Count));
            clock.Restart();
        }
        foreach (var item in candidates)
        {
            token.ThrowIfCancellationRequested();
            ReceivePaths.CheckChain(item.Local);
            if (Relative(item.Local) is { } existing)
            {
                result.Add(new(item.Local, existing));
                Report();
                continue;
            }
            var stage = NewPart();
            try
            {
                // Preserve alternate streams (including Windows download metadata).
                await Task.Run(() =>
                {
                    if (!OperatingSystem.IsWindows() || copying is null) { File.Copy(item.Local,stage); return; }
                    long last=-100;
                    uint ReportCopy(long size,long count,long streamSize,long streamCount,uint stream,uint reason,
                        nint source,nint target,nint data)
                    {
                        if (token.IsCancellationRequested) return 1; // PROGRESS_CANCEL
                        if (Environment.TickCount64-last>=100 || count==size)
                        {
                            copying.Report((item.Relative,count,size));
                            last=Environment.TickCount64;
                        }
                        return 0;
                    }
                    if (!CopyFileEx(item.Local,stage,ReportCopy,0,0,1))
                    {
                        int error=Marshal.GetLastWin32Error();
                        token.ThrowIfCancellationRequested();
                        throw new IOException(new System.ComponentModel.Win32Exception(error).Message);
                    }
                },token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var path = Publish(stage, item.Relative);
                result.Add(new(path, Relative(path)!));
                Report();
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }
        return result;
    }

    private delegate uint CopyProgress(long total,long transferred,long streamSize,long streamTransferred,
        uint streamNumber,uint reason,nint source,nint target,nint data);

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern bool CopyFileEx(string from,string to,CopyProgress progress,nint data,nint cancel,uint flags);

    // Called for Explorer notifications, including whole trees moved into the drive.
    public IReadOnlyList<Source> TakeChanges(IEnumerable<string> changed, List<string>? locked = null)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in changed)
        {
            if (Relative(path) is not { } name || name.Split('/').Any(x => x.StartsWith('.') || x.StartsWith('~'))) continue;
            if (Directory.Exists(path))
            {
                try
                {
                    ReceivePaths.CheckChain(path);
                    foreach (var source in Source.Collect([path])) files.Add(source.Local);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            else files.Add(path);
        }
        var result = new List<Source>();
        foreach (var file in files)
        {
            lock (gate)
            {
                try
                {
                    var relative = Relative(file);
                    if (relative is null || relative.Split('/').Any(x => x.StartsWith('.') || x.StartsWith('~'))) continue;
                    ReceivePaths.Resolve(Root, relative);
                    if (!File.Exists(file)) { observed.Remove(file); continue; }
                    if ((File.GetAttributes(file) & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.Temporary)) != 0) continue;
                    var stamp = Stamp(file);
                    if (observed.TryGetValue(file, out var previous) && previous == stamp) continue;
                    try { using var ready = File.OpenRead(file); }
                    catch (IOException ex) when (locked is not null && (ex.HResult & 0xFFFF) is 32 or 33)
                    { locked.Add(file); continue; }
                    observed[file] = stamp;
                    result.Add(new(file, relative));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return result;
    }

    public void PruneAbandonedParts(DateTime cutoff)
    {
        try
        {
            ReceivePaths.CheckChain(StagingRoot);
            foreach (var file in Directory.EnumerateFiles(StagingRoot, "*.partial"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _) ||
                    File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint) ||
                    File.GetLastWriteTimeUtc(file) >= cutoff) continue;
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static (long, DateTime) Stamp(string path)
    {
        var info = new FileInfo(path);
        return (info.Length, info.LastWriteTimeUtc);
    }
}

public sealed record WorkspaceEntry(string Name, string Relative, long? Size)
{
    internal DateTime? Written { get; init; }
}
