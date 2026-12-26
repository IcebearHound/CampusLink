using System.Text.Json;

namespace CampusLink.App;

internal sealed record UsageTotal(
    long SentBytes = 0, long ReceivedBytes = 0, long CompletedBytes = 0,
    long SentFiles = 0, long ReceivedFiles = 0, long OtherItems = 0, long PartialAttempts = 0,
    long NativeVideoBytes = 0, long StreamVideoBytes = 0, long NativeSessions = 0,
    long StreamSessions = 0, long SampledStreams = 0, long HostedSessions = 0, long RemoteSeconds = 0)
{
    public long TransferBytes => SentBytes + ReceivedBytes;
    public long Files => SentFiles + ReceivedFiles;
    public long CompletedItems => Files + OtherItems;
    public long RemoteBytes => NativeVideoBytes + StreamVideoBytes;
    public long Sessions => NativeSessions + StreamSessions;

    public static UsageTotal operator +(UsageTotal a, UsageTotal b) =>
        new(a.SentBytes+b.SentBytes, a.ReceivedBytes+b.ReceivedBytes, a.CompletedBytes+b.CompletedBytes,
            a.SentFiles+b.SentFiles, a.ReceivedFiles+b.ReceivedFiles, a.OtherItems+b.OtherItems, a.PartialAttempts+b.PartialAttempts,
            a.NativeVideoBytes+b.NativeVideoBytes, a.StreamVideoBytes+b.StreamVideoBytes, a.NativeSessions+b.NativeSessions,
            a.StreamSessions+b.StreamSessions, a.SampledStreams+b.SampledStreams, a.HostedSessions+b.HostedSessions, a.RemoteSeconds+b.RemoteSeconds);
}

internal sealed record UsageDay(DateOnly Date, UsageTotal Total);
internal sealed record UsageSnapshot(UsageDay[] Days, UsageTotal Total, bool SaveFailed);

/// <summary>Per-profile daily totals. No peer names, file paths, or contents are saved.</summary>
internal sealed class UsageStatistics
{
    private static readonly JsonSerializerOptions Json = new() { IgnoreReadOnlyProperties = true };
    private readonly string path;
    private readonly TimeProvider clock;
    private readonly object gate = new();
    private readonly Dictionary<DateOnly, UsageTotal> days = [];
    private bool unreadable, saveFailed;
    private int revision;

    internal UsageStatistics(string directory, TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        path = Path.Combine(directory,"usage-v1.json");
        try
        {
            using var input = File.OpenRead(path);
            days = JsonSerializer.Deserialize<Dictionary<DateOnly, UsageTotal>>(input)
                ?? throw new JsonException("统计记录为空。");
            if (days.Values.Any(day => day is null))
            {
                days = [];
                throw new JsonException("统计记录缺少每日汇总。");
            }
        }
        catch (FileNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { unreadable = saveFailed = true; }
    }

    internal DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
    internal int Revision => Volatile.Read(ref revision);

    internal void RecordTransfer(TransferUsage attempt)
    {
        bool completed = attempt.CompletedBytes.HasValue;
        if (!completed && attempt.PayloadBytes == 0) return;
        bool file = completed && attempt.Kind == "file";
        Add(new(SentBytes:attempt.Sending ? attempt.PayloadBytes : 0, ReceivedBytes:attempt.Sending ? 0 : attempt.PayloadBytes,
            CompletedBytes:attempt.CompletedBytes ?? 0, SentFiles:file && attempt.Sending ? 1 : 0,
            ReceivedFiles:file && !attempt.Sending ? 1 : 0, OtherItems:completed && !file ? 1 : 0,
            PartialAttempts:completed ? 0 : 1));
    }

    internal void RecordRemote(DesktopSessionReport report, bool streaming)
    {
        long bytes = (long)Math.Round(report.Bytes ?? 0);
        Add(new(NativeVideoBytes:streaming ? 0 : bytes, StreamVideoBytes:streaming ? bytes : 0,
            NativeSessions:streaming ? 0 : 1, StreamSessions:streaming ? 1 : 0,
            SampledStreams:streaming && report.Bytes.HasValue ? 1 : 0, HostedSessions:report.Hosting ? 1 : 0,
            RemoteSeconds:(long)Math.Round(report.Duration.TotalSeconds)));
    }

    private void Add(UsageTotal delta)
    {
        lock (gate)
        {
            var date = Today;
            days[date] = days.TryGetValue(date,out var current) ? current + delta : delta;
            if (!unreadable)
            {
                try
                {
                    using (var output = File.Create(path+".tmp")) JsonSerializer.Serialize(output,days,Json);
                    File.Move(path+".tmp",path,overwrite:true);
                    saveFailed = false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { saveFailed = true; }
            }
            Interlocked.Increment(ref revision);
        }
    }

    internal UsageSnapshot Read(DateOnly end, int length)
    {
        lock (gate)
        {
            var totals = new UsageDay[length];
            UsageTotal total = new();
            for (int i=0; i<length; i++)
            {
                var date = end.AddDays(i-length+1);
                var day = days.GetValueOrDefault(date) ?? new();
                totals[i] = new(date,day);
                total += day;
            }
            return new(totals,total,saveFailed);
        }
    }

    internal static void ExportDailyCsv(IEnumerable<UsageDay> rows,string file)
    {
        using var output=new StreamWriter(file,false,new System.Text.UTF8Encoding(true));
        output.WriteLine("日期,发送字节,接收字节,完成传输字节,发送文件数,接收文件数,其他成功项,未完成分段,原生画面字节,串流估算字节,原生会话数,串流会话数,有采样的串流会话数,被控会话数,会话总秒数");
        foreach (var (date,t) in rows)
        {
            // Missing sampling is not a zero-byte stream. The last two stream counts expose partial coverage.
            long? stream=t.StreamSessions>0 && t.SampledStreams==0 ? null : t.StreamVideoBytes;
            output.WriteLine(FormattableString.Invariant($"{date:yyyy-MM-dd},{t.SentBytes},{t.ReceivedBytes},{t.CompletedBytes},{t.SentFiles},{t.ReceivedFiles},{t.OtherItems},{t.PartialAttempts},{t.NativeVideoBytes},{stream},{t.NativeSessions},{t.StreamSessions},{t.SampledStreams},{t.HostedSessions},{t.RemoteSeconds}"));
        }
    }
}
