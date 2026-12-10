using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CampusLink.UI;

namespace CampusLink.App;

internal static class DesktopReportView
{
    private static readonly Color[] QualityColors=
        [Color.FromRgb(91,105,130),Color.FromRgb(251,113,133),Color.FromRgb(251,146,60),Color.FromRgb(250,204,70),Color.FromRgb(79,220,168)];
    private static readonly string[] QualityLabels=["无采样","较差","不稳","一般","稳定"];
    private static readonly Color Cyan=Color.FromRgb(94,224,246), Lilac=Color.FromRgb(177,154,255), Lime=QualityColors[4];
    private static readonly Brush Muted=Ink(Color.FromRgb(185,204,225)), Surface=Ink(Color.FromRgb(18,28,48));
    private static readonly Brush Rule=Ink(Color.FromRgb(49,65,92));

    internal static PopupWindow Create(DesktopSessionReport report, Window owner, bool activate)
    {
        double width=Math.Min(842,SystemParameters.WorkArea.Width-22);
        bool compact=width<660;
        bool owned=owner.IsVisible && owner.WindowState!=WindowState.Minimized;
        var window=new PopupWindow("远程会话报告",width,owned ? owner : null)
        {
            Icon=owner.Icon, ShowInTaskbar=!owned, ShowActivated=activate,
            MaxHeight=SystemParameters.WorkArea.Height-20
        };
        var body=new StackPanel { Margin=new(18,6,18,16) };
        var scroll=new ScrollViewer { Content=body, VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        scroll.SetResourceReference(FrameworkElement.StyleProperty,"PageScroller");
        window.Content=scroll;
        body.Children.Add(Header(report));

        string fpsLabel=report.Hosting || report.Mode==RemoteDesktop.Mode.Streaming ? "发送帧率" : "画面更新帧率";
        var metrics=new UniformGrid { Columns=compact ? 2 : 4, Margin=new(0,9,-6,10) };
        body.Children.Add(metrics);
        metrics.Children.Add(Metric("会话时长",Duration(report.Duration),"clock",Cyan));
        metrics.Children.Add(Metric("平均帧率",Format(report.AverageFps,"0.0"," FPS"),"monitor",Cyan,fpsLabel));
        metrics.Children.Add(Metric("平均带宽",Format(report.AverageMbps,"0.00"," Mbps"),"transfer",Lilac));
        metrics.Children.Add(Metric("总流量",report.Bytes is { } bytes ? (report.Mode==RemoteDesktop.Mode.Streaming ? "≈ " : "")+
            FileSize.Format((long)Math.Min(bytes,long.MaxValue/2)) : "—","download",Lilac));

        var trendTitle=MainWindow.CardHeading("会话趋势","history");
        trendTitle.Margin=new(0,3,0,5);
        body.Children.Add(trendTitle);
        var charts=new UniformGrid { Columns=compact ? 1 : 3, Margin=new(0,0,-6,0) };
        double start=Math.Max(0,report.Duration.TotalSeconds-180);
        if (report.Trend is [{ At:var oldest },..] && oldest>start+2) start=oldest-1;
        charts.Children.Add(Chart(report,start,fpsLabel,"FPS",Cyan,sample=>sample.Fps));
        charts.Children.Add(Chart(report,start,"带宽","Mbps",Lilac,sample=>sample.Mbps));
        charts.Children.Add(Chart(report,start,"往返延迟","ms",Lime,sample=>sample.Latency));
        body.Children.Add(charts);
        var range=Label($"时间轴：{Duration(TimeSpan.FromSeconds(start))} – {Duration(report.Duration)}",11);
        range.Margin=new(1,0,0,10);
        body.Children.Add(range);
        body.Children.Add(Network(report));

        var footer=new DockPanel { Margin=new(0,10,0,0) };
        var done=new Button { Content="完成", MinWidth=84, VerticalAlignment=VerticalAlignment.Center };
        done.SetResourceReference(FrameworkElement.StyleProperty,"Primary");
        Glyph.SetIcon(done,"check");
        done.Click+=(_,_)=>window.Close();
        DockPanel.SetDock(done,Dock.Right);
        footer.Children.Add(done);
        var note=Label(report.Mode==RemoteDesktop.Mode.Streaming
            ? $"Sunshine 发送帧率和 UDP 带宽来自实测采样；流量按采样累计估算（覆盖 {report.MediaSampleSeconds:0.#} 秒）。网络质量为 CampusLink 控制通道。"
            : "带宽和流量统计完整画面的压缩负载。静止桌面减少画面更新，帧率可能自然降低。",11);
        note.Margin=new(1,0,10,0);
        note.VerticalAlignment=VerticalAlignment.Center;
        footer.Children.Add(note);
        body.Children.Add(footer);
        return window;
    }

    private static Border Header(DesktopSessionReport report)
    {
        var grid=new Grid();
        var glow=new Border { Background=new RadialGradientBrush(Color.FromArgb(116,86,110,253),Colors.Transparent)
            { Center=new(.8,.2), GradientOrigin=new(.8,.2), RadiusX=.42, RadiusY=1.2 }, IsHitTestVisible=false };
        grid.Children.Add(glow);
        var pane=new StackPanel { Margin=new(20,12,20,13) };
        grid.Children.Add(pane);
        var banner=new TextBlock { Text="CAMPUSLINK  /  SESSION REPORT", FontFamily=new("Consolas"),
            FontSize=11, FontWeight=FontWeights.Bold, Foreground=Ink(Cyan) };
        pane.Children.Add(banner);
        var peer=new TextBlock { Text=report.Peer, FontSize=30, FontWeight=FontWeights.SemiBold,
            TextTrimming=TextTrimming.CharacterEllipsis, Foreground=Brushes.White, Margin=new(0,3,0,2), ToolTip=report.Peer };
        AutomationProperties.SetHeadingLevel(peer,AutomationHeadingLevel.Level1);
        pane.Children.Add(peer);
        var mode=report.Mode switch { RemoteDesktop.Mode.App=>"远程应用", RemoteDesktop.Mode.Streaming=>"Moonlight 串流", _=>"原生远程桌面" };
        var resolution=report.Width>0 ? $"　·　{report.Width} × {report.Height}" : "";
        pane.Children.Add(Label($"{mode}　·　{(report.Hosting ? "共享端" : "观看端")}{resolution}　·　{report.Started:MM-dd HH:mm}",12,Muted));
        pane.Children.Add(Label(report.Outcome,12,Muted));
        var header=new Border
        {
            Child=grid, CornerRadius=new(13), ClipToBounds=true,
            Background=new LinearGradientBrush(Color.FromRgb(17,35,61),Color.FromRgb(33,27,63),14),
            BorderBrush=Rule, BorderThickness=new(1)
        };
        if (SystemParameters.ClientAreaAnimation)
            header.Loaded+=(_,_)=>pane.BeginAnimation(UIElement.OpacityProperty,new DoubleAnimation(.65,1,TimeSpan.FromMilliseconds(270)));
        return header;
    }

    private static Border Metric(string title, string value, string icon, Color color, string? hint=null)
    {
        var content=new StackPanel();
        var label=new StackPanel { Orientation=Orientation.Horizontal };
        label.Children.Add(new Glyph { Kind=icon, Width=15, Height=15, Foreground=Ink(color), Margin=new(0,0,6,0) });
        label.Children.Add(Label(title,12,Muted));
        content.Children.Add(label);
        content.Children.Add(new TextBlock { Text=value, FontSize=22, FontWeight=FontWeights.SemiBold, Foreground=Brushes.White,
            TextTrimming=TextTrimming.CharacterEllipsis, ToolTip=value, Margin=new(0,4,0,0) });
        if (hint is not null) content.Children.Add(Label(hint,11,Muted));
        return Tile(content);
    }

    private static Border Chart(DesktopSessionReport report,double start,string title,string unit,Color color,
        Func<DesktopSessionSample,double?> select)
    {
        var data=report.Trend.Where(sample=>sample.At>=start).Select(sample=>(sample.At,Value:select(sample))).ToArray();
        double? peak=data.Max(sample=>sample.Value);
        var panel=new StackPanel();
        panel.Children.Add(Label(title,13,Ink(color)));
        if (peak is { } max)
        {
            var plot=new Plot(data,start,report.Duration.TotalSeconds,max,color) { Height=65, Margin=new(0,6,0,2) };
            AutomationProperties.SetName(plot,$"{title}趋势，峰值 {max:F1} {unit}");
            panel.Children.Add(plot);
            panel.Children.Add(Label($"峰值 {max:F1} {unit}",11,Muted));
        }
        else
        {
            panel.Children.Add(new TextBlock { Text="暂无采样", Height=73, Margin=new(0,22,0,0), Foreground=Muted, FontSize=12 });
        }
        return Tile(panel);
    }

    private static Border Network(DesktopSessionReport report)
    {
        var box=new StackPanel();
        var measured=report.QualitySeconds.Skip(1).Sum();
        double? score=measured>0 ? report.QualitySeconds.Select((time,bars)=>time*bars).Sum()/measured : null;
        var heading=new DockPanel();
        var rtt=Label("平均往返延迟  "+Format(report.AverageLatency,"0"," ms"),12,Muted);
        DockPanel.SetDock(rtt,Dock.Right);
        heading.Children.Add(rtt);
        heading.Children.Add(Label("链路质量  "+Format(score,"0.0"," / 4"),14,Brushes.White));
        box.Children.Add(heading);

        var bar=new Grid { Height=7, Margin=new(0,8,0,7) };
        var legend=new WrapPanel();
        box.Children.Add(bar);
        box.Children.Add(legend);
        for (int i=QualityLabels.Length-1;i>=0;i--)
        {
            var seconds=report.QualitySeconds[i];
            if (seconds<=0) continue;
            string label=$"{QualityLabels[i]} {(seconds<.1 ? "<0.1" : seconds.ToString("0.#"))}s";
            int column=bar.ColumnDefinitions.Count;
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width=new(seconds,GridUnitType.Star) });
            var segment=new Border { Background=Ink(QualityColors[i]), CornerRadius=new(2), Margin=new(0,0,1,0), ToolTip=label };
            Grid.SetColumn(segment,column);
            bar.Children.Add(segment);
            var dot=Label("●  "+label,11,Ink(QualityColors[i]));
            dot.Margin=new(0,0,12,0);
            legend.Children.Add(dot);
        }
        if (legend.Children.Count==0) legend.Children.Add(Label("暂无采样",11,Muted));
        return Tile(box);
    }

    private static Border Tile(UIElement content) => new()
    {
        Child=content, Background=Surface, BorderBrush=Rule, BorderThickness=new(1), CornerRadius=new(10),
        Margin=new(0,0,6,5), Padding=new(12,9,12,9)
    };

    private static TextBlock Label(string text,int size,Brush? color=null)
    {
        var label=new TextBlock { Text=text, FontSize=size, TextWrapping=TextWrapping.Wrap };
        if (color is null) label.SetResourceReference(TextBlock.ForegroundProperty,"Soft");
        else label.Foreground=color;
        return label;
    }

    private static string Duration(TimeSpan time) => time.TotalMinutes<1
        ? $"{time.TotalSeconds:0.0} s" : $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    private static string Format(double? value,string format,string unit) => value is { } number ? number.ToString(format)+unit : "—";

    private static SolidColorBrush Ink(Color color)
    {
        var brush=new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private sealed class Plot((double At,double? Value)[] data,double start,double end,double max,Color color) : FrameworkElement
    {
        private readonly Pen line=new(Ink(color),1.8);
        private static readonly Pen Guide=new(Rule,1);
        private readonly LinearGradientBrush fill=new(Color.FromArgb(100,color.R,color.G,color.B),
            Color.FromArgb(8,color.R,color.G,color.B),90);

        protected override void OnRender(DrawingContext drawing)
        {
            if (ActualWidth<5 || ActualHeight<5) return;
            var width=ActualWidth-4;
            var height=ActualHeight-4;
            for (int i=0;i<=3;i++)
            {
                var y=2+height*i/3;
                drawing.DrawLine(Guide,new(2,y),new(2+width,y));
            }
            var segment=new List<Point>();
            double? last=null;
            foreach (var (at,value) in data)
            {
                if (value is null || at-last>2.8) PaintSegment();
                if (value is { } metric)
                    segment.Add(new(2+width*Math.Clamp((at-start)/Math.Max(.1,end-start),0,1),
                        2+height*(1-metric/Math.Max(.01,max))));
                last=at;
            }
            PaintSegment();

            void PaintSegment()
            {
                if (segment.Count==0) return;
                if (segment.Count>=2)
                {
                    var area=new StreamGeometry();
                    using (var shape=area.Open())
                    {
                        shape.BeginFigure(new(segment[0].X,2+height),true,true);
                        shape.PolyLineTo(segment,true,false);
                        shape.LineTo(new(segment[^1].X,2+height),true,false);
                    }
                    drawing.DrawGeometry(fill,null,area);
                    for (int i=1;i<segment.Count;i++) drawing.DrawLine(line,segment[i-1],segment[i]);
                }
                drawing.DrawEllipse(line.Brush,null,segment[^1],2,2);
                segment.Clear();
            }
        }
    }
}
