using System.Text;
using System.Text.RegularExpressions;

namespace CampusLink.App;

/// <summary>Reads Foundation's encoder choice from the last connected session, never its display dimensions.</summary>
internal static partial class StreamEncoderHint
{
    internal static async Task<string?> ReadAsync(string logPath,string executable,CancellationToken token)
    {
        // Explicit encoder selection overrides Foundation's interrupted-driver guard. If
        // one exists, let Foundation consume it and choose the next candidate itself.
        if (File.Exists(Path.Combine(Path.GetDirectoryName(executable)!,"config","encoder_probe_guard.txt"))) return null;
        try
        {
            // Read only startup, before Foundation rotates this peer's log. Session logs can be large.
            using var log=new FileStream(logPath,FileMode.Open,FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,4096,useAsync:true);
            byte[] prefix=new byte[(int)Math.Min(log.Length,256*1024)];
            await log.ReadExactlyAsync(prefix,token).ConfigureAwait(false);
            string? encoder=null;
            foreach (Match match in ProbeLines().Matches(Encoding.UTF8.GetString(prefix)))
            {
                if (match.Groups[1].Success) encoder=match.Groups[1].Value;
                else return encoder is "nvenc" or "amdvce" or "quicksync" or "vulkan" ? encoder : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // Hint only.
        return null;
    }

    [GeneratedRegex(@"^\[[^\]\r\n]{1,40}\]: Info: (?:Found H\.264 encoder: [^\s]+ \[([a-z0-9_]+)\]|CLIENT CONNECTED)\r?$",RegexOptions.Multiline)]
    private static partial Regex ProbeLines();
}

/// <summary>A single display needs only one matching capture measurement. With other topologies,
/// keep the whole-probe check so conflicting measurements don't select the wrong aspect ratio.</summary>
internal sealed class StreamStartupProbe(StreamSourceSize? onlyScreen)
{
    private readonly TaskCompletionSource<StreamSourceSize?> capture=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StreamSourceSize? measured;
    private bool ambiguous;
    private volatile bool disconnected;
    internal bool ClientDisconnected=>disconnected;
    internal Task<StreamSourceSize?> Result=>capture.Task;

    internal void Observe(string? line)
    {
        // Only this process's stdout is authoritative; the previous session's file
        // can contain an old disconnect. Keep observing after display detection.
        if (line?.EndsWith("]: Info: CLIENT DISCONNECTED",StringComparison.Ordinal)==true) disconnected=true;
        else if (line?.EndsWith("]: Info: CLIENT CONNECTED",StringComparison.Ordinal)==true) disconnected=false;
        if (capture.Task.IsCompleted) return;
        if (line is null || line.Contains("]: Info: [startup] encoder probe ",StringComparison.Ordinal))
            capture.TrySetResult(ambiguous ? null : measured);
        else if (StreamSourceSize.FromProbeLine(line) is { } size)
        {
            ambiguous|=measured.HasValue && size!=measured.Value;
            measured=size;
            if (!ambiguous && size==onlyScreen) capture.TrySetResult(size);
        }
    }

    // Both listeners are already ready. A late measurement is optional, but
    // ending the session must still abort the launch.
    internal async Task<StreamSourceSize?> WaitForSizeAsync(CancellationToken startup,CancellationToken session)
    {
        try { return await Result.WaitAsync(TimeSpan.FromSeconds(4),startup); }
        catch (TimeoutException) { }
        catch (OperationCanceledException) when (!session.IsCancellationRequested) { }
        capture.TrySetResult(null);
        return null;
    }
}
