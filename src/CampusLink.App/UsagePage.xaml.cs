using System.Globalization;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Threading;

namespace CampusLink.App;

public partial class UsagePage : UserControl
{
    private const int ChartHeight = 104;
    private readonly UsageStatistics statistics;
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private int length = 7, seenRevision = -1;
    private string metric = "transfer";
    private DateOnly seenDate;
    private sealed record Detail(string Label,string Value);
    private static string Bytes(long n) => FileSize.Format(n);
    private static string Count(long n,string unit) => $"{n:N0} {unit}";

    internal UsagePage(UsageStatistics statistics)
    {
        this.statistics = statistics;
        InitializeComponent();
        Loaded += (_,_) => { Render(); refresh.Start(); };
        Unloaded += (_,_) => refresh.Stop();
        refresh.Tick += (_,_) =>
        {
            if (seenRevision != statistics.Revision || seenDate != statistics.Today) Render();
        };
    }

    private void SelectRange(object sender,RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag }) return;
        length = int.Parse(tag,CultureInfo.InvariantCulture);
        if (IsLoaded) Render();
    }

    private void SelectMetric(object sender,RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag }) return;
        metric = tag;
        if (IsLoaded) Render();
    }

    private void Render()
    {
        seenRevision = statistics.Revision;
        seenDate = statistics.Today;
        var snapshot = statistics.Read(seenDate,length);
        var total = snapshot.Total;
        RangeLabel.Text = $"{snapshot.Days[0].Date:yyyy.MM.dd} — {seenDate:yyyy.MM.dd}  ·  本机";
        TrafficValue.Text = Bytes(total.TransferBytes);
        TrafficNote.Text = "含未完成分段";
        CompletedValue.Text = Bytes(total.CompletedBytes);
        CompletedNote.Text = "仅计算成功的条目";
        FilesValue.Text = Count(total.Files,"个");
        FilesNote.Text = "不含剪贴板文件包";
        RemoteValue.Text = total.StreamSessions > 0 && total.SampledStreams == 0 && total.NativeSessions == 0
            ? "—" : (total.SampledStreams > 0 ? "≈ " : "") + Bytes(total.RemoteBytes);
        TrafficValue.ToolTip = Count(total.TransferBytes,"字节");
        CompletedValue.ToolTip = Count(total.CompletedBytes,"字节");
        RemoteNote.Text = Count(total.Sessions,"次会话");

        TransferDetails.ItemsSource = new Detail[]
        {
            new("发送", $"{Bytes(total.SentBytes)} · {Count(total.SentFiles,"个文件")}"),
            new("接收", $"{Bytes(total.ReceivedBytes)} · {Count(total.ReceivedFiles,"个文件")}"),
            new("成功传输", Count(total.CompletedItems,"项")),
            new("其中非普通文件", Count(total.OtherItems,"项")),
            new("未完成的有流量分段", Count(total.PartialAttempts,"次"))
        };
        string stream = total.SampledStreams > 0 ? $"≈ {Bytes(total.StreamVideoBytes)}"
            : total.StreamSessions > 0 ? "无采样" : Bytes(0);
        RemoteDetails.ItemsSource = new Detail[]
        {
            new("操控 / 被控", $"{total.Sessions-total.HostedSessions:N0} / {total.HostedSessions:N0} 次"),
            new("累计会话时长", Duration(total.RemoteSeconds)),
            new("原生画面", $"{Bytes(total.NativeVideoBytes)} · {Count(total.NativeSessions,"次")}"),
            new("串流画面", $"{stream} · {Count(total.StreamSessions,"次")}"),
            new("有流量采样的串流", Count(total.SampledStreams,"次"))
        };
        SaveNotice.Visibility = snapshot.SaveFailed ? Visibility.Visible : Visibility.Collapsed;
        DrawTrend(snapshot.Days);
    }

    private static string Duration(long seconds)
    {
        var duration = TimeSpan.FromSeconds(seconds);
        if (duration.TotalHours >= 1) return $"{(long)duration.TotalHours:N0} 小时 {duration.Minutes} 分";
        if (duration.TotalMinutes >= 1) return $"{duration.Minutes} 分 {duration.Seconds} 秒";
        return Count(duration.Seconds,"秒");
    }

    private void DrawTrend(UsageDay[] days)
    {
        (string Title, Func<UsageTotal,long> Select, Func<long,string> Format) definition = metric switch
        {
            "completed" => ("完成传输大小", t => t.CompletedBytes, Bytes),
            "files" => ("文件数量", t => t.Files, n => Count(n,"个")),
            "remote" => ("远程画面流量", t => t.RemoteBytes, Bytes),
            _ => ("传输流量", t => t.TransferBytes, Bytes)
        };
        var (title,select,format) = definition;
        ChartTitle.Text = $"{title} · 每日趋势";
        long peak = days.Max(d => select(d.Total));
        string prefix = metric == "remote" && days.Any(d => d.Total.SampledStreams > 0) ? "约 " : "";
        ChartPeak.Text = peak == 0 ? "" : $"单日最高  {prefix}{format(peak)}";
        EmptyChart.Visibility = peak == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyChart.Text = metric == "remote" && days.Any(d => d.Total.StreamSessions > d.Total.SampledStreams)
            ? "没有可绘制的流量；有些串流会话未采样" : "这个时段没有该指标的记录";
        AutomationProperties.SetName(Chart, peak == 0 ? $"{title}：这段时间没有记录" : $"{title}：单日最高 {format(peak)}");
        Chart.Children.Clear();
        Chart.ColumnDefinitions.Clear();
        ChartDates.Children.Clear();
        ChartDates.ColumnDefinitions.Clear();
        bool week = days.Length == 7;
        int ticks = week ? 7 : 5;
        for (int c=0; c<(week ? 7 : 8); c++) ChartDates.ColumnDefinitions.Add(new());
        for (int j=0; j<ticks; j++)
        {
            int i = (int)Math.Round(j*(days.Length-1d)/(ticks-1));
            var stamp = new TextBlock
            {
                Text = days[i].Date.ToString("M/d",CultureInfo.InvariantCulture), FontSize = 11,
                HorizontalAlignment = !week && j==0 ? HorizontalAlignment.Left
                    : !week && j==ticks-1 ? HorizontalAlignment.Right : HorizontalAlignment.Center
            };
            stamp.SetResourceReference(StyleProperty,"Low");
            Grid.SetColumn(stamp,week ? j : Math.Clamp(2*j-1,0,6));
            Grid.SetColumnSpan(stamp,week ? 1 : 2);
            ChartDates.Children.Add(stamp);
        }
        if (peak == 0) return;
        for (int i=0; i<days.Length; i++)
        {
            Chart.ColumnDefinitions.Add(new());
            var day = days[i];
            long value = select(day.Total);
            string qualifier = metric == "remote" && day.Total.SampledStreams > 0 ? "约 " : "";
            string point = format(value);
            if (metric == "remote" && day.Total.NativeSessions == 0 && day.Total.StreamSessions > 0 && day.Total.SampledStreams == 0)
                point = "无流量采样";
            var slot = new Grid { Background = Brushes.Transparent, ToolTip = $"{day.Date:yyyy.MM.dd}  ·  {qualifier}{point}" };
            if (metric == "remote" && day.Total.StreamSessions > day.Total.SampledStreams)
                slot.ToolTip += "（部分串流无采样）";
            if (value != 0)
            {
                var bar = new Border
                {
                    CornerRadius = new(days.Length <= 30 ? 2 : 0),
                    MaxWidth = 30, Margin = new(days.Length <= 30 ? 2 : .5,0,days.Length <= 30 ? 2 : .5,0),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Height = Math.Max(2,ChartHeight * (double)value / peak)
                };
                bar.SetResourceReference(Border.BackgroundProperty,"Accent");
                slot.Children.Add(bar);
            }
            Grid.SetColumn(slot,i);
            Chart.Children.Add(slot);
        }
    }
}
