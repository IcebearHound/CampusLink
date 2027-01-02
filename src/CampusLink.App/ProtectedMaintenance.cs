using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace CampusLink.App;

// The installed broker runs twice: the ordinary instance owns the user session
// and starts CampusLink; only the second instance can change protected files.
internal static class ProtectedMaintenance
{
    private const string PipePrefix = "CampusLink.Maintenance.v1.";
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(45);
    private static readonly UTF8Encoding Utf8 = new(false);

    internal sealed class Session(Process supervisor) : IDisposable
    {
        public void Commit()
        {
            supervisor.StandardInput.WriteLine("apply");
            supervisor.StandardInput.Close();
            supervisor.Dispose();
        }

        public void Dispose()
        {
            supervisor.StandardInput.Close(); // EOF before commit cancels without changing the installation.
            supervisor.Dispose();
        }
    }

    public static async Task<Session> AuthorizeAsync(PortableWorkspace ws, Version target, bool rollback,
        string? profile, IProgress<double>? progress, CancellationToken ct)
    {
        string executable = UpdateAccess.TrustedBroker(ws);
        using var parent = Process.GetCurrentProcess();
        var start = Command(executable, "--maintenance-supervise", target.ToString(), rollback ? "rollback" : "update",
            parent.Id.ToString(), parent.StartTime.ToUniversalTime().Ticks.ToString(), profile ?? "");
        start.RedirectStandardInput = start.RedirectStandardOutput = true;
        start.StandardOutputEncoding = Utf8;
        var process = Process.Start(start) ?? throw new IOException("无法启动独立更新助手。");
        var session = new Session(process);
        try
        {
            progress?.Report(-1);
            while (true)
            {
                var message = await process.StandardOutput.ReadLineAsync(ct);
                if (message == "ready") return session;
                if (message == "authorized") { progress?.Report(100); continue; }
                if (message == "cancelled") throw new OperationCanceledException("已取消管理员授权，当前版本继续运行。");
                if (message?.StartsWith("error:", StringComparison.Ordinal) == true) throw new IOException(message[6..]);
                throw new IOException("更新助手未能准备更新，当前版本不受影响。");
            }
        }
        catch { session.Dispose(); throw; }
    }

    public static async Task SuperviseAsync(Version target, bool rollback, int parentId, long born, string? profile)
    {
        var ws = new PortableWorkspace(UpdateAccess.GetRegisteredInstall());
        string executable = UpdateAccess.TrustedBroker(ws);
        if (!UpdateAccess.SamePath(AppContext.BaseDirectory, UpdateAccess.Broker(ws))) return;
        using var parent = Process.GetProcessById(parentId);
        if (parent.StartTime.ToUniversalTime().Ticks != born ||
            !UpdateAccess.SamePath(parent.MainModule?.FileName ?? "", Path.Combine(ws.Install, PortableInstall.Executable)))
            throw new IOException("更新请求与当前运行的 CampusLink 不符。");

        Guid id = Guid.NewGuid();
        var security = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        using var pipe = NamedPipeServerStreamAcl.Create(PipePrefix + id.ToString("N"), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
        // Attach to stdin before showing UAC; losing the desktop cancels the request.
        var consent = Task.Run(Console.ReadLine);
        var elevated = Command(executable, "--maintenance-privileged", id.ToString("N"), target.ToString(), rollback ? "rollback" : "update");
        // Limit the optional component to this primary desktop's account.
        if (!rollback && profile is null && TrustedInputSetup.Enabled) elevated.ArgumentList.Add(user.Value);
        elevated.UseShellExecute = true;
        elevated.Verb = "runas";
        using var broker = StartElevated(elevated);
        if (consent.IsCompleted) return;
        Console.WriteLine("authorized");
        using var connect = new CancellationTokenSource(StartupTimeout);
        var connected = pipe.WaitForConnectionAsync(connect.Token);
        var brokerExited = broker.WaitForExitAsync(connect.Token);
        if (await Task.WhenAny(connected, brokerExited, consent) == consent) return;
        if (!connected.IsCompletedSuccessfully && brokerExited.IsCompletedSuccessfully)
            throw new IOException("管理员更新助手未能启动。");
        await connected;
        using var reader = new StreamReader(pipe, Utf8, leaveOpen: true);
        using var writer = new StreamWriter(pipe, Utf8, leaveOpen: true) { AutoFlush = true };
        using var preparation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var prepared = reader.ReadLineAsync(preparation.Token).AsTask();
        if (await Task.WhenAny(prepared, consent) == consent) return;
        var reply = await prepared;
        if (reply != "ready")
        {
            Console.WriteLine(reply?.StartsWith("error:", StringComparison.Ordinal) == true ? reply : "error:管理员助手未能准备更新。");
            return;
        }
        Console.WriteLine("ready");
        if (await consent != "apply") return;
        // The medium-integrity supervisor, not the admin process, waits for the
        // desktop to exit and starts the candidate in the original user session.
        using var exit = new CancellationTokenSource(StartupTimeout);
        try { await parent.WaitForExitAsync(exit.Token); }
        catch (OperationCanceledException)
        {
            PopupWindow.Notice("CampusLink 更新", "CampusLink 未能退出，未替换任何程序文件。");
            return;
        }
        await writer.WriteLineAsync("apply");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        Process? candidate = null;
        try
        {
            var command = await reader.ReadLineAsync(deadline.Token);
            if (command == "probe")
            {
                bool healthy = false;
                try
                {
                    if (Version.Parse(PortableInstall.Inspect(ws.Install).Version) == target)
                    {
                        candidate = StartDesktop(ws, profile);
                        healthy = await HasWindowAsync(candidate, deadline.Token);
                    }
                }
                catch (Exception ex) when (Maintenance.Expected(ex)) { }
                if (!healthy) await StopCandidateAsync(candidate);
                await writer.WriteLineAsync(healthy ? "healthy" : "restore");
                command = await reader.ReadLineAsync(deadline.Token);
            }
            if (command == "done") return;
            if (command == "restored" && !File.Exists(ws.Journal))
            {
                StartDesktop(ws, profile).Dispose();
                PopupWindow.Notice("CampusLink 更新", "更新未完成，已恢复原版本。");
                return;
            }
            ShowRecovery(ws);
        }
        catch (Exception ex) when (Maintenance.Expected(ex)) { ShowRecovery(ws); }
        finally { candidate?.Dispose(); }
    }

    public static async Task ApplyAsync(Guid id, Version target, bool rollback, string? inputAccount)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return;
        var ws = new PortableWorkspace(UpdateAccess.GetRegisteredInstall());
        if (!UpdateAccess.SamePath(AppContext.BaseDirectory, UpdateAccess.Broker(ws))) return;
        // Limit writes and deletes to the machine-registered install and its
        // admin-only sibling. Do not consume any user-supplied package, path or plan.
        _ = UpdateAccess.TrustedBroker(ws);
        using var pipe = new NamedPipeClientStream(".", PipePrefix + id.ToString("N"), PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var connect = new CancellationTokenSource(StartupTimeout);
        await pipe.ConnectAsync(connect.Token);
        using var reader = new StreamReader(pipe, Utf8, leaveOpen: true);
        using var writer = new StreamWriter(pipe, Utf8, leaveOpen: true) { AutoFlush = true };
        string job = ws.Job(id);
        bool ownsJob = false, journal = false, applying = false;
        try
        {
            UpdateAccess.TrustedTree(ws.Install);
            var current = Version.Parse(PortableInstall.Inspect(ws.Install).Version);
            if (rollback ? target >= current : target <= current) throw new IOException("更新或回撤的目标版本不符。");
            UpdateAccess.CreateWorkspace(ws);
            using var gate = ws.Lock();
            if (File.Exists(ws.Journal)) throw new IOException("有一项更新尚未完成。");
            if (Path.Exists(job)) throw new IOException("更新暂存目录已存在。");
            Directory.CreateDirectory(job);
            ownsJob = true;

            using var stage = new CancellationTokenSource(TimeSpan.FromMinutes(9));
            // EOF cancels the GitHub download. The only command that allows the
            // swap is accepted after the broker has completed stage and sent ready.
            var decision = reader.ReadLineAsync(stage.Token).AsTask();
            var prepare = PrepareAsync();
            if (await Task.WhenAny(prepare, decision) == decision && !decision.IsFaulted)
            {
                stage.Cancel();
                try { await prepare; } catch (Exception ex) when (Maintenance.Expected(ex)) { }
                return;
            }
            await prepare;
            using (var file = new FileStream(ws.Journal, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                journal = true;
                JsonSerializer.Serialize(file, new { id, version = target.ToString(), rollback, protectedInstall = true });
            }
            await writer.WriteLineAsync("ready");
            if (await decision != "apply") return;
            applying = true;
            bool success = await ws.SwitchAsync(id, rollback, async () =>
            {
                await writer.WriteLineAsync("probe");
                using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(65));
                return await reader.ReadLineAsync(probe.Token) == "healthy";
            });
            // Do not update an alternate account used to approve UAC.
            if (success && !rollback && inputAccount == identity.User!.Value)
            {
                try { TrustedInputSetup.SyncMachineRelease(ws, target); }
                catch (Exception ex) when (TrustedInputSetup.Expected(ex) || ex is BadImageFormatException or InvalidDataException)
                {
                    // The new desktop checks again after the journal clears.
                    // Keep its working install and the old grants on failure.
                    Trace.TraceWarning("Administrator input update: {0}", ex.Message);
                }
            }
            File.Delete(ws.Journal);
            journal = false;
            // The installed app doesn't need write permission to report success
            // or to remove the downloaded package/previous operation's files.
            PortableWorkspace.DeleteOwnedTree(job);
            ownsJob = false;
            await writer.WriteLineAsync(success ? "done" : "restored");

            async Task PrepareAsync()
            {
                if (rollback)
                {
                    if (ws.AvailableRollback() != target) throw new IOException("上一版本已改变，未执行回撤。");
                    return;
                }
                var offer = await UpdateFeed.FindForMachineAsync(target, stage.Token);
                string zip = Path.Combine(job, "update.zip");
                await UpdateFeed.DownloadAsync(offer, zip, null, stage.Token, machineTrust: true);
                await PortableInstall.ExtractAsync(zip, Path.Combine(job, "next"), target, stage.Token);
                File.Delete(zip);
            }
        }
        catch (Exception ex) when (Maintenance.Expected(ex))
        {
            if (applying && journal && !Directory.Exists(Path.Combine(job, "held")) && !Directory.Exists(Path.Combine(job, "older")))
            {
                try
                {
                    _ = PortableInstall.Inspect(ws.Install);
                    File.Delete(ws.Journal);
                    journal = false;
                    await writer.WriteLineAsync("restored");
                    return;
                }
                catch (Exception error) when (Maintenance.Expected(error)) { }
            }
            try { await writer.WriteLineAsync("error:" + ex.Message.Replace('\n', ' ').Replace('\r', ' ')); }
            catch (Exception error) when (Maintenance.Expected(error)) { }
        }
        finally
        {
            if (journal && !applying)
                try { File.Delete(ws.Journal); journal = false; }
                catch (Exception error) when (Maintenance.Expected(error)) { }
            if (ownsJob && !journal)
                try { PortableWorkspace.DeleteOwnedTree(job); }
                catch (Exception error) when (Maintenance.Expected(error)) { }
        }
    }

    private static async Task<bool> HasWindowAsync(Process child, CancellationToken ct)
    {
        var end = DateTimeOffset.UtcNow.AddSeconds(35);
        do
        {
            child.Refresh();
            if (child.HasExited) return false;
            if (IsDesktopWindow(child))
            {
                await Task.Delay(400, ct);
                child.Refresh();
                return !child.HasExited && IsDesktopWindow(child);
            }
            await Task.Delay(200, ct);
        } while (DateTimeOffset.UtcNow < end);
        return false;
    }

    private static bool IsDesktopWindow(Process process)
    {
        var hwnd = process.MainWindowHandle;
        if (hwnd == IntPtr.Zero || process.MainWindowTitle != "CampusLink") return false;
        // An older desktop can show a native single-instance error dialog with
        // that same caption. Only the actual WPF main window counts as healthy.
        var type = new StringBuilder(256);
        return GetWindowClass(hwnd, type, type.Capacity) > 0 &&
            type.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal);
    }

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowClass(IntPtr window, StringBuilder name, int size);

    private static async Task StopCandidateAsync(Process? process)
    {
        if (process is null || process.HasExited) return;
        process.Kill();
        await process.WaitForExitAsync();
    }

    private static Process StartDesktop(PortableWorkspace ws, string? profile)
    {
        var start = Command(Path.Combine(ws.Install, PortableInstall.Executable));
        if (profile is not null) { start.ArgumentList.Add("--profile"); start.ArgumentList.Add(profile); }
        return Process.Start(start) ?? throw new IOException("未能重新打开 CampusLink。");
    }

    private static ProcessStartInfo Command(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        return start;
    }

    private static Process StartElevated(ProcessStartInfo start)
    {
        // The Shell does not accept a custom ProcessStartInfo.Environment block.
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(pair => pair.Key is string key && (key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("PATH", StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(pair => (string)pair.Key, pair => pair.Value as string, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string key in env.Keys) Environment.SetEnvironmentVariable(key, null);
            Environment.SetEnvironmentVariable("PATH", Environment.GetFolderPath(Environment.SpecialFolder.System));
            Environment.SetEnvironmentVariable("DOTNET_EnableDiagnostics", "0");
            return Process.Start(start) ?? throw new IOException("无法启动管理员更新助手。");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_EnableDiagnostics", null);
            Environment.SetEnvironmentVariable("PATH", null);
            foreach (var (key, value) in env) Environment.SetEnvironmentVariable(key, value);
        }
    }

    private static void ShowRecovery(PortableWorkspace ws) =>
        PopupWindow.Notice("CampusLink 更新恢复", $"更新中断。请保留此更新目录供恢复：\n{ws.Root}");

    internal static bool Valid(string raw, string operation, out Version version)
    {
        version = null!;
        if (!Version.TryParse(raw, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0 || raw != parsed.ToString(3) ||
            operation is not ("update" or "rollback")) return false;
        version = parsed;
        return true;
    }

    internal static bool Cancelled(Exception ex) => ex is Win32Exception { NativeErrorCode: 1223 };
}
