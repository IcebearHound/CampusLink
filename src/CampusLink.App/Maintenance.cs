using System.Diagnostics;
using System.Text.Json;

namespace CampusLink.App;

internal sealed record UpdatePlan(Guid Id, bool Rollback, int ParentPid, long ParentStarted, string? Profile, string Version);
internal sealed record UpdateResult(bool Success, string Message);
internal sealed record PreparedUpdate(PortableWorkspace Workspace, Guid Id, bool Rollback, Version Version,
    ProtectedMaintenance.Session? ProtectedSession = null);

internal static class Maintenance
{
    private const string Ready = "ready";
    private const string Result = "result.json";
    private const string Runner = "runner";
    public static Version Version { get; } = new(typeof(App).Assembly.GetName().Version!.ToString(3));
    public static PortableWorkspace Current { get; } = new(AppContext.BaseDirectory);

    public static async Task<PreparedUpdate> PrepareAsync(UpdateOffer? offer, string? profile, IProgress<double>? progress, CancellationToken ct)
    {
        var workspace = Current;
        var installed = new Version(PortableInstall.Inspect(workspace.Install).Version);
        if (installed != Version) throw new IOException("程序与便携包清单版本不一致。请重新解压便携包。");
        if (File.Exists(workspace.Journal)) throw new IOException("有一项更新尚未完成。");
        Version target = offer?.Version ?? workspace.AvailableRollback() ?? throw new IOException("没有可回撤的上一个版本。");
        if (offer is null ? target >= installed : target <= installed) throw new IOException("目标版本与更新方式不符。");
        if (UpdateAccess.NeedsElevation(workspace))
        {
            var session = await ProtectedMaintenance.AuthorizeAsync(workspace, target, offer is null, profile, progress, ct);
            return new(workspace, Guid.Empty, offer is null, target, session);
        }
        workspace.EnsureOwned(create: true);
        using var gate = workspace.Lock();
        if (File.Exists(workspace.Journal)) throw new IOException("有一项更新尚未完成。");
        Guid id = Guid.NewGuid();
        string job = workspace.Job(id);
        Directory.CreateDirectory(job);
        try
        {
            if (offer is not null)
            {
                string package = Path.Combine(job, "update.zip");
                await UpdateFeed.DownloadAsync(offer, package, progress, ct).ConfigureAwait(false);
                await PortableInstall.ExtractAsync(package, Path.Combine(job, "next"), target, ct).ConfigureAwait(false);
                File.Delete(package);
            }
            ct.ThrowIfCancellationRequested();
            PortableInstall.Clone(workspace.Install, Path.Combine(job, Runner));
            ct.ThrowIfCancellationRequested();
            return new(workspace, id, offer is null, target);
        }
        catch
        {
            PortableWorkspace.DeleteOwnedTree(job);
            throw;
        }
    }

    public static void Abandon(PreparedUpdate job)
    {
        if (job.ProtectedSession is { } session) { session.Dispose(); return; }
        job.Workspace.EnsureOwned();
        PortableWorkspace.DeleteOwnedTree(job.Workspace.Job(job.Id));
    }

    public static void Start(PreparedUpdate prepared, string? profile)
    {
        if (prepared.ProtectedSession is { } session) { session.Commit(); return; }
        var ws = prepared.Workspace;
        using var gate = ws.Lock();
        var parent = Process.GetCurrentProcess();
        var plan = new UpdatePlan(prepared.Id, prepared.Rollback, Environment.ProcessId, parent.StartTime.ToUniversalTime().Ticks,
            profile, prepared.Version.ToString());
        using (var f = new FileStream(ws.Journal, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(f, plan);
        try
        {
            using var p = Process.Start(Command(Path.Combine(ws.Job(plan.Id), Runner), "--maintenance", ws.Install, plan.Id.ToString("N")))
                ?? throw new IOException("未能启动独立更新进程。");
        }
        catch { File.Delete(ws.Journal); throw; }
    }

    public static async Task RunHelperAsync(string installation, Guid id)
    {
        var workspace = new PortableWorkspace(installation);
        string job = workspace.Job(id);
        try
        {
            workspace.EnsureOwned();
            if (!SamePath(Path.Combine(job, Runner), AppContext.BaseDirectory))
                throw new IOException("不是本次更新的独立启动进程。");
            var plan = ReadPlan(workspace, id);
            using var gate = workspace.Lock();
            using (var parent = ExistingProcess(plan.ParentPid, plan.ParentStarted))
                if (parent is not null)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await parent.WaitForExitAsync(deadline.Token);
                }
            bool success = await workspace.SwitchAsync(id, plan.Rollback, () => ProbeAsync(workspace, plan));
            var result = new UpdateResult(success, success
                ? (plan.Rollback ? $"已回撤到 v{plan.Version}。" : $"已更新到 v{plan.Version}。")
                : "新版本未能启动，已恢复到更新前的版本。");
            PublishResult(workspace, job, result);
            if (!success) StartApp(workspace, plan, false).Dispose();
        }
        catch (Exception ex) when (Expected(ex))
        {
            // If files were locked before the swap, this restarts the untouched app.
            // If no valid install exists, preserve both the journal and the job for recovery.
            try
            {
                var plan = ReadPlan(workspace, id);
                PortableInstall.Inspect(workspace.Install);
                if (!Directory.Exists(Path.Combine(job, "held")) && !Directory.Exists(Path.Combine(job, "older")))
                {
                    PublishResult(workspace, job, new(false, "更新未完成；原版本不受影响。请关闭占用程序目录的窗口后重试。"));
                    if (ExistingProcess(plan.ParentPid, plan.ParentStarted) is null) StartApp(workspace, plan, false).Dispose();
                }
                else PopupWindow.Notice("CampusLink 更新恢复", $"更新未完成。保留以下恢复目录中的文件：\n{job}");
            }
            catch (Exception error) when (Expected(error)) { PopupWindow.Notice("CampusLink 更新恢复", $"更新中断。请保留此恢复目录：\n{job}"); }
        }
    }

    private static async Task<bool> ProbeAsync(PortableWorkspace ws, UpdatePlan plan)
    {
        using var child = StartApp(ws, plan, true);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(35);
        string ready = Path.Combine(ws.Job(plan.Id), Ready);
        while (!child.HasExited && DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                if (File.Exists(ready) && !PortableInstall.IsLink(ready) && File.ReadAllText(ready) == plan.Id.ToString("N"))
                    return true;
            }
            catch (IOException) { /* The app can be in the middle of writing the readiness marker. */ }
            await Task.Delay(250);
        }
        if (!child.HasExited)
        {
            child.Kill();
            await child.WaitForExitAsync();
        }
        return false;
    }

    private static Process StartApp(PortableWorkspace ws, UpdatePlan plan, bool probe)
    {
        var info = Command(ws.Install, probe ? "--maintenance-probe" : "--maintenance-result",
            plan.Id.ToString("N"), Environment.ProcessId.ToString());
        if (plan.Profile is not null) { info.ArgumentList.Add("--profile"); info.ArgumentList.Add(plan.Profile); }
        return Process.Start(info) ?? throw new IOException("未能重新启动 CampusLink。");
    }

    private static void PublishResult(PortableWorkspace workspace, string job, UpdateResult result)
    {
        File.WriteAllText(Path.Combine(job, Result), JsonSerializer.Serialize(result));
        File.Delete(workspace.Journal);
    }

    public static void ReadyForProbe(Guid id)
    {
        Current.EnsureOwned();
        var plan = ReadPlan(Current, id);
        if (plan.Version != Version.ToString() || PortableInstall.Inspect(Current.Install).Version != plan.Version)
            throw new IOException("重启版本与更新计划不符。");
        File.WriteAllText(Path.Combine(Current.Job(id), Ready), id.ToString("N"));
    }

    public static async Task<UpdateResult?> CollectAsync(Guid id, int parentPid)
    {
        Current.EnsureOwned();
        string job = Current.Job(id);
        if (!Directory.Exists(job)) return null;
        ReceivePaths.CheckChain(job);
        using var helper = ExistingProcess(parentPid, null);
        if (helper is not null)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await helper.WaitForExitAsync(deadline.Token);
        }
        string path = Path.Combine(job, Result);
        if (!File.Exists(path) || PortableInstall.IsLink(path) || File.Exists(Current.Journal)) return null;
        var result = JsonSerializer.Deserialize<UpdateResult>(File.ReadAllText(path));
        PortableWorkspace.DeleteOwnedTree(job);
        return result;
    }

    private static UpdatePlan ReadPlan(PortableWorkspace ws, Guid id)
    {
        if (!File.Exists(ws.Journal) || PortableInstall.IsLink(ws.Journal) || new FileInfo(ws.Journal).Length > 32_768)
            throw new IOException("更新计划不可用。");
        var plan = JsonSerializer.Deserialize<UpdatePlan>(File.ReadAllText(ws.Journal));
        return plan?.Id == id ? plan : throw new IOException("更新计划与安装目录不符。");
    }

    private static ProcessStartInfo Command(string folder, params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(folder, PortableInstall.Executable))
        { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        return info;
    }

    private static Process? ExistingProcess(int id, long? started)
    {
        if (id <= 0 || id == Environment.ProcessId) return null;
        try
        {
            var process = Process.GetProcessById(id);
            if (!process.HasExited && (started is null || process.StartTime.ToUniversalTime().Ticks == started)) return process;
            process.Dispose();
        }
        catch (ArgumentException) { }
        return null;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    public static bool Expected(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException
        or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or System.Net.Http.HttpRequestException;
}
