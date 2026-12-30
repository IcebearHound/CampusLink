using System.Text;
using System.Text.RegularExpressions;

namespace CampusLink.App;

/// <summary>Reuse only the backend and codec proven by this peer's previous session, never its dimensions.</summary>
internal sealed partial record StreamEncoderHint(string Backend,bool SkipAv1)
{
    internal static async Task<StreamEncoderHint?> ReadAsync(string logPath,string executable,CancellationToken token)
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
            string? encoder=null,hevc=null;
            string? connectedBackend=null;
            bool usingHevc=false;
            foreach (Match match in ProbeLines().Matches(Encoding.UTF8.GetString(prefix)))
            {
                var groups=match.Groups;
                if (groups["backend"].Success)
                {
                    encoder=groups["backend"].Value;
                    hevc=null;
                }
                else if (groups["hevc"].Success && groups["device"].Value==encoder) hevc=groups["hevc"].Value;
                else if (groups["connected"].Success)
                {
                    if (encoder is not ("nvenc" or "amdvce" or "quicksync" or "vulkan")) return null;
                    connectedBackend=encoder;
                    usingHevc=false;
                }
                else if (connectedBackend is not null && groups["codec"].Success) usingHevc=groups["codec"].Value==hevc;
                else if (connectedBackend is not null && groups["video"].Success) return new(connectedBackend,usingHevc);
            }
            if (connectedBackend is not null) return new(connectedBackend,false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // Hint only.
        return null;
    }

    [GeneratedRegex(@"^\[[^\]\r\n]{1,40}\]: Info: (?:Found H\.264 encoder: \S+ \[(?<backend>[a-z0-9_]+)\]|"+
        @"Found HEVC encoder: (?<hevc>\w+) \[(?<device>[a-z0-9_]+)\]|(?<connected>CLIENT CONNECTED)|"+
        @"Creating encoder \[(?<codec>\w+)\],[^\r\n]*|(?<video>First video packet sent:)[^\r\n]*)\r?$",RegexOptions.Multiline)]
    private static partial Regex ProbeLines();
}

/// <summary>Only overlap Moonlight startup with a proven encoder on a single matching display.</summary>
internal sealed class StreamStartupProbe(StreamSourceSize? onlyScreen,TimeProvider? time=null,string? preferredEncoder=null)
{
    private readonly TimeProvider clock=time ?? TimeProvider.System;
    private readonly TaskCompletionSource<StreamSourceSize?> capture=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StreamSourceSize? measured;
    private long? probeStarted;
    private volatile bool testingEncoder;
    private bool waitForCompletion;
    private bool ambiguous;
    private volatile bool singleMatch;
    private volatile bool disconnected;
    internal bool ClientDisconnected=>disconnected;
    internal Task<StreamSourceSize?> Result=>capture.Task;

    internal void Observe(string? line)
    {
        // Only this process's stdout is authoritative; the previous session's file
        // can contain an old disconnect. Keep observing after display detection.
        // On UDP control loss Foundation can log the session stop instead of
        // CLIENT DISCONNECTED. A ping warning by itself is not a session stop.
        if (line is not null)
        {
            if (line.EndsWith("]: Info: CLIENT CONNECTED",StringComparison.Ordinal)) disconnected=false;
            else if (line.EndsWith("]: Info: CLIENT DISCONNECTED",StringComparison.Ordinal) ||
                line.EndsWith(", reason=control_timeout]",StringComparison.Ordinal) &&
                line.Contains("]: Info: Stopping streaming session ",StringComparison.Ordinal)) disconnected=true;
        }
        if (capture.Task.IsCompleted) return;
        if (line is null || line.Contains("]: Info: [startup] encoder probe ",StringComparison.Ordinal))
            capture.TrySetResult(ambiguous ? null : measured);
        else if (line.EndsWith("]: Info: Probing for supported encoders...",StringComparison.Ordinal))
            probeStarted=clock.GetTimestamp();
        else if (line.Contains("]: Info: Trying encoder [",StringComparison.Ordinal))
        {
            // Even a rejected encoder can log a perfectly matching desktop
            // size. Two different candidates are not an SDR/HDR pair.
            testingEncoder=true;
            waitForCompletion|=preferredEncoder is null ||
                !line.EndsWith($"Trying encoder [{preferredEncoder}]",StringComparison.Ordinal);
        }
        else if (StreamSourceSize.FromProbeLine(line) is { } size)
        {
            // V+ gives a saved host 2 s for serverinfo, then sleeps 3 s before retrying.
            // On a slow GPU the first SDR capture can precede readiness by several
            // seconds. Overlap the client with the final (HDR) pass instead.
            bool slowFirstPass=measured is null && probeStarted is { } start &&
                clock.GetElapsedTime(start)>=TimeSpan.FromMilliseconds(600);
            ambiguous|=measured.HasValue && size!=measured.Value;
            measured=size;
            singleMatch=!ambiguous && size==onlyScreen;
            if (!waitForCompletion && !slowFirstPass && singleMatch) capture.TrySetResult(size);
        }
    }

    // A missing display measurement is optional. A known in-progress
    // encoder test is not: the HTTP listeners open before it can serve video.
    internal async Task<StreamSourceSize?> WaitForSizeAsync(CancellationToken startup,CancellationToken session)
    {
        try { return await Result.WaitAsync(TimeSpan.FromSeconds(4),startup); }
        catch (TimeoutException)
        {
            if (testingEncoder) return await Result.WaitAsync(startup);
        }
        catch (OperationCanceledException) when (!session.IsCancellationRequested && !testingEncoder) { }
        capture.TrySetResult(singleMatch ? onlyScreen : null);
        return await Result;
    }
}
