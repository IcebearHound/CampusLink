using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using static CampusLink.App.TrustedInputProtocol;

namespace CampusLink.App;

internal static partial class TrustedInputSetup
{
    private static Version BundledVersion => typeof(TrustedInputSetup).Assembly.GetName().Version!;
    private static Stream EmbeddedWorker() =>
        typeof(TrustedInputSetup).Assembly.GetManifestResourceStream(Executable) ?? throw new IOException();

    // One check per primary desktop launch, never on a timer or a connection.
    // A reconnect can arrive before the updater has finished releasing the files.
    private static Task Startup { get; set; } = Task.CompletedTask;
    internal static void StartUpgrade(Task maintenance, Action<string> notify) =>
        Startup = FinishUpgradeAsync(maintenance, notify);

    private static async Task FinishUpgradeAsync(Task maintenance, Action<string> notify)
    {
        try
        {
            await maintenance;
            if (!NeedsUpgrade(Folder, BundledVersion)) return;
            // A machine update starts the ordinary desktop for its health check.
            // Let the already-elevated broker finish the same transaction first.
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            while (File.Exists(Maintenance.Current.Journal))
                await Task.Delay(200, deadline.Token);
            if (Application.Current is not App { Quitting: false } || !NeedsUpgrade(Folder, BundledVersion)) return;
            bool updated = DesktopInjector.CanControl
                ? await ConfigureAsync("refresh", null)
                : await Task.Run(() => UpdateWorker(Sid) == 0);
            if (!updated || NeedsUpgrade(Folder, BundledVersion)) throw new IOException();
        }
        catch (Exception ex) when (Expected(ex))
        {
            notify("管理员键鼠未完成更新，原有授权已保留。下次启动 CampusLink 时会重试。");
        }
    }

    internal static int UpdateWorker(string account)
    {
        if (DesktopInjector.CanControl || account != Sid) return 1;
        try
        {
            SyncProtectedWorker(BundledVersion, EmbeddedWorker);
            return 0;
        }
        catch (Exception ex) when (Expected(ex)) { return 1; }
    }

    // The broker is installed once by Setup, so its own embedded worker can
    // be years older. Read the validated release as data; never load or run
    // the new desktop assembly with the broker's administrator token.
    internal static void SyncMachineRelease(PortableWorkspace ws, Version target)
    {
        var version = new Version(target.Major, target.Minor, target.Build, 0);
        if (!NeedsUpgrade(Folder, version)) return;
        UpdateAccess.TrustedTree(ws.Install);
        SyncProtectedWorker(version, () => ReleaseWorker(Path.Combine(ws.Install, "CampusLink.dll")));
    }

    internal static Stream ReleaseWorker(string assembly)
    {
        using var file = File.OpenRead(assembly);
        using var image = new PEReader(file);
        var metadata = image.GetMetadataReader();
        var directory = image.PEHeaders.CorHeader?.ResourcesDirectory ?? throw new InvalidDataException();
        foreach (var handle in metadata.ManifestResources)
        {
            var resource = metadata.GetManifestResource(handle);
            if (!resource.Implementation.IsNil || !metadata.StringComparer.Equals(resource.Name, Executable)) continue;
            if (resource.Offset > directory.Size - 4) throw new InvalidDataException();
            var reader = image.GetSectionData(directory.RelativeVirtualAddress)
                .GetReader((int)resource.Offset, directory.Size - (int)resource.Offset);
            int size = reader.ReadInt32();
            if (size <= 0 || size > reader.RemainingBytes) throw new InvalidDataException();
            return new MemoryStream(reader.ReadBytes(size), writable: false);
        }
        throw new InvalidDataException("发行包缺少管理员键鼠组件。");
    }

    private static void SyncProtectedWorker(Version version, Func<Stream> open)
    {
        if (!Enabled) return;
        UpdateAccess.TrustedTree(Folder);
        UpgradeWorker(Folder, version, path =>
        {
            using var source = open();
            WriteWorker(path, source);
            UpdateAccess.TrustedTree(Folder);
        });
    }

    // Only a previously installed policy qualifies. Never reconstruct it from
    // ordinary desktop trust, and don't downgrade a newer shared worker on rollback.
    internal static bool NeedsUpgrade(string folder, Version version)
    {
        if (!File.Exists(Path.Combine(folder, Policy))) return false;
        var path = Path.Combine(folder, Executable);
        return !File.Exists(path) || FileVersion(path) < version;
    }

    private static Version FileVersion(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return new(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
    }

    internal static void UpgradeWorker(string folder, Version version, Action<string> stageWorker)
    {
        if (!NeedsUpgrade(folder, version)) return;
        string path = Path.Combine(folder, Executable);
        string stage = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            stageWorker(stage);
            if (FileVersion(stage) != version) throw new IOException("管理员键鼠与发行版本不一致。");
            // Serialize with grant edits; recheck after staging in case a
            // concurrent removal or another install won the race.
            using var edit = new FileStream(Path.Combine(folder, Policy + ".edit"), FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            if (!NeedsUpgrade(folder, version)) return;
            // On shutdown Windows may hold the old image briefly after the
            // previous desktop closed its pipe. Never terminate another session.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(path)) File.Replace(stage, path, null);
                    else File.Move(stage, path);
                    return;
                }
                catch (IOException ex) when (attempt < 25 && (ex.HResult & 0xffff) is 32 or 33 or 1175)
                { Thread.Sleep(100); }
            }
        }
        finally { File.Delete(stage); }
    }
}
