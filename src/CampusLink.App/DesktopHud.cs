using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed class DesktopHud : Border
{
    internal readonly record struct ViewState(bool Visible,bool Detailed,Point Position);

    private readonly TextBlock stats=new()
    {
        Foreground=Brushes.WhiteSmoke,FontSize=12,FontWeight=FontWeights.SemiBold,
        VerticalAlignment=VerticalAlignment.Center,Margin=new(7,0,5,0),TextTrimming=TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock compactLatency=MetricText(11);
    private readonly TextBlock releaseMouse=new()
    {
        Text="F8 释放鼠标",FontSize=12,FontWeight=FontWeights.SemiBold,Foreground=Brushes.White,
        VerticalAlignment=VerticalAlignment.Center,Margin=new(7,0,2,0),Visibility=Visibility.Collapsed
    };
    internal void ShowGameMouse(bool active)
    {
        releaseMouse.Visibility=active ? Visibility.Visible : Visibility.Collapsed;
        Reposition();
    }
    private readonly StackPanel monitor=new();
    private readonly UniformGrid detailGrid=new() { Columns=3,Margin=new(8,1,8,7),Visibility=Visibility.Collapsed };
    private readonly TextBlock details=new() { LineHeight=19 };
    private readonly StackPanel signal=new()
    {
        Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,
        Background=Brushes.Transparent,Margin=new(0,0,1,0),Visibility=Visibility.Collapsed
    };
    private readonly Border[] bars=new Border[4];
    private readonly TextBlock fps, bandwidth, latency, jitter, timeouts, queue;
    private readonly Thumb grip=new() { Width=23,Height=30,Visibility=Visibility.Collapsed,Cursor=Cursors.SizeAll,
        ToolTip="拖动网络状态 HUD" };
    private readonly TranslateTransform offset=new();
    private readonly bool streaming;
    private StreamPerformance? performance;
    private MenuItem? monitorAction, detailAction, resetAction;
    private FrameworkElement? viewport;
    private string description="";
    private bool expanded, ready, streamPoor, waitingForPeer;
    private Point position=new(0,1);
    private const double Edge=10;
    private static readonly Brush[] colors=
        [Brush(0xA4,0xB1,0xC3),Brush(0xFB,0x71,0x85),Brush(0xFB,0x92,0x3C),Brush(0xFA,0xCC,0x15),Brush(0x4A,0xDE,0x80)];
    private static readonly Brush Subtle=Brush(182,197,217);
    internal readonly Button More=new()
    {
        Content="⋯",FontSize=20,FontWeight=FontWeights.SemiBold,Foreground=Brushes.WhiteSmoke,
        Background=Brushes.Transparent,BorderBrush=Brushes.Transparent,Width=32,Height=30,MinHeight=0,Padding=new(0)
    };
    internal readonly Button EndHungTask=new()
    {
        Content="结束任务…",Foreground=Brushes.White,Background=Brush(155,53,43),
        BorderThickness=new(0),Margin=new(4,2,0,2),Padding=new(8,1,8,1),MinHeight=0,Height=26,
        VerticalAlignment=VerticalAlignment.Top,Visibility=Visibility.Collapsed
    };
    internal ContextMenu Menu { get; }=new();
    internal bool Dragging => grip.IsDragging;
    internal string Text
    {
        set
        {
            if (description==value) return;
            description=value;
            RenderSummary();
        }
    }
    internal ViewState State
    {
        get=>new(monitor.Visibility==Visibility.Visible,expanded,position);
        set
        {
            expanded=value.Detailed;
            position=value.Position;
            monitor.Visibility=value.Visible ? Visibility.Visible : Visibility.Collapsed;
            RefreshMode();
        }
    }

    internal DesktopHud(bool streaming=false)
    {
        this.streaming=streaming;
        AutomationProperties.SetName(stats,"远程桌面监控");
        AttachMenu(this,More,Menu,"远程桌面设置",PlacementMode.Top);
        AutomationProperties.SetName(grip,"拖动网络状态 HUD");
        grip.SetResourceReference(StyleProperty,"DesktopHudGrip");
        for (int i=0;i<bars.Length;i++)
        {
            bars[i]=new Border { Width=3,Height=4+i*3,Margin=new(0,0,2,0),
                VerticalAlignment=VerticalAlignment.Bottom,CornerRadius=new(1) };
            signal.Children.Add(bars[i]);
        }
        signal.ToolTip=details;
        var header=new DockPanel { LastChildFill=true, MinHeight=30 };
        DockPanel.SetDock(signal,Dock.Left);
        DockPanel.SetDock(compactLatency,Dock.Right);
        compactLatency.Foreground=Subtle;
        compactLatency.VerticalAlignment=VerticalAlignment.Center;
        compactLatency.Margin=new(0,0,3,0);
        header.Children.Add(signal);
        header.Children.Add(compactLatency);
        header.Children.Add(stats);
        monitor.Children.Add(header);
        fps=Metric("发送帧率",streaming);
        bandwidth=Metric("串流带宽",streaming);
        latency=Metric("往返延迟");
        jitter=Metric("抖动");
        timeouts=Metric("探测超时");
        queue=Metric("排队 · 本机 / 对方");
        monitor.Children.Add(detailGrid);
        DockPanel.SetDock(More,Dock.Right);
        DockPanel.SetDock(EndHungTask,Dock.Right);
        DockPanel.SetDock(grip,Dock.Left);
        grip.VerticalAlignment=VerticalAlignment.Top;
        More.VerticalAlignment=VerticalAlignment.Top;
        DockPanel.SetDock(releaseMouse,Dock.Right);
        Child=new DockPanel { Children={More,EndHungTask,releaseMouse,grip,monitor} };
        Background=Brush(18,25,38,198);
        BorderBrush=Brush(226,237,255,36);
        BorderThickness=new(1);
        CornerRadius=new(8);
        Margin=new(Edge);
        HorizontalAlignment=HorizontalAlignment.Left;
        VerticalAlignment=VerticalAlignment.Bottom;
        RenderTransform=offset;
        ClipToBounds=true;
        UpdateLink(default);
    }

    internal static void AttachMenu(FrameworkElement surface,Button more,ContextMenu menu,string label,PlacementMode placement)
    {
        AttachRightClick(surface,menu,placement);
        more.ContextMenu=menu;
        AutomationProperties.SetName(menu,label);
        AutomationProperties.SetName(more,label);
        more.ToolTip=label;
        more.Click+=(_,_)=>OpenMenu(more,menu,placement);
        menu.Closed+=(_,_) =>
        {
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
            menu.ClearValue(ContextMenu.PlacementProperty);
            menu.ClearValue(ContextMenu.VerticalOffsetProperty);
        };
    }

    internal static void AttachRightClick(FrameworkElement surface,ContextMenu menu,PlacementMode placement)
    {
        surface.ContextMenu=menu;
        surface.MouseRightButtonUp+=(_,e)=>
        {
            e.Handled=true;
            OpenMenu(surface,menu,placement);
        };
    }

    private static void OpenMenu(FrameworkElement target,ContextMenu menu,PlacementMode placement)
    {
        if (!menu.HasItems) return;
        menu.PlacementTarget=target;
        menu.Placement=placement;
        menu.VerticalOffset=placement==PlacementMode.Top ? -6 : 6;
        menu.IsOpen=true;
    }

    internal MenuItem Action(string name,string icon,Action action,bool initiallyVisible=true)
        => AddAction(Menu,name,icon,action,initiallyVisible);

    internal static MenuItem AddAction(ContextMenu menu,string name,string icon,Action action,bool initiallyVisible=true)
    {
        var item=new MenuItem { Header=name,Icon=new Glyph { Kind=icon,Width=16,Height=16 },
            Visibility=initiallyVisible ? Visibility.Visible : Visibility.Collapsed };
        item.SetResourceReference(Control.ForegroundProperty,"Ink");
        item.Click+=(_,_)=>action();
        menu.Items.Add(item);
        return item;
    }

    internal void AddMonitorActions(string detailGesture="")
    {
        monitorAction=Action("隐藏监控数据","devices",()=>
        {
            State=State with { Visible=!State.Visible };
        },initiallyVisible:ready);
        detailAction=Action("切换为详细 HUD","monitor",ToggleDetails,initiallyVisible:ready);
        detailAction.InputGestureText=detailGesture;
        resetAction=Action("重置 HUD 位置","grip",()=> { position=new(0,1); Reposition(); },initiallyVisible:ready);
        RefreshMode();
    }

    internal void ToggleDetails()
    {
        if (!ready) return;
        State=State with { Visible=true,Detailed=!expanded };
    }

    internal void ShowSignal()
    {
        ready=true;
        signal.Visibility=grip.Visibility=Visibility.Visible;
        if (monitorAction is not null) monitorAction.Visibility=Visibility.Visible;
        if (detailAction is not null) detailAction.Visibility=Visibility.Visible;
        if (resetAction is not null) resetAction.Visibility=Visibility.Visible;
        RefreshMode();
    }

    internal void Attach(FrameworkElement viewport,Action? dragCompleted=null)
    {
        this.viewport=viewport;
        viewport.SizeChanged+=(_,_)=>Reposition();
        SizeChanged+=(_,_)=>Reposition();
        grip.DragDelta+=(_,e)=>
        {
            var range=MovementSpace;
            if (range.Width>0)
                position.X=Math.Clamp(position.X+e.HorizontalChange/range.Width,0,1);
            if (range.Height>0)
                position.Y=Math.Clamp(position.Y+e.VerticalChange/range.Height,0,1);
            Reposition();
        };
        grip.DragCompleted+=(_,_)=>dragCompleted?.Invoke();
        Reposition();
    }

    private Size MovementSpace => viewport is { } area
        ? new(Math.Max(0,area.ActualWidth-ActualWidth-2*Edge),Math.Max(0,area.ActualHeight-ActualHeight-2*Edge))
        : new(0,0);

    private void Reposition()
    {
        double limit=releaseMouse.Visibility==Visibility.Visible ? 398 : 310;
        MaxWidth=viewport is { ActualWidth:>2*Edge } area ? Math.Min(limit,area.ActualWidth-2*Edge) : limit;
        var range=MovementSpace;
        offset.X=position.X*range.Width;
        offset.Y=(position.Y-1)*range.Height;
    }

    private void RefreshMode()
    {
        detailGrid.Visibility=ready && expanded ? Visibility.Visible : Visibility.Collapsed;
        compactLatency.Visibility=ready && !expanded ? Visibility.Visible : Visibility.Collapsed;
        if (monitorAction is not null) monitorAction.Header=State.Visible ? "隐藏监控数据" : "显示监控数据";
        if (detailAction is not null) detailAction.Header=expanded ? "切换为简略 HUD" : "切换为详细 HUD";
        RenderSummary();
        Reposition();
    }

    internal void UpdateStream(StreamPerformance? sample)
    {
        if (performance==sample) return;
        performance=sample;
        fps.Text=Fps(sample);
        bandwidth.Text=Bandwidth(sample);
        RenderSummary();
    }

    internal void SetStreamHealth(bool poor)
    {
        streamPoor=poor;
        RenderSummary();
    }

    internal void UpdateLink(DesktopLinkQuality link,string? channel=null,bool waitingForPeer=false)
    {
        if (this.waitingForPeer!=waitingForPeer)
        {
            this.waitingForPeer=waitingForPeer;
            RenderSummary();
        }
        int litBars=link.Bars;
        string state=litBars switch { 4=>"稳定",3=>"一般",2=>"不稳",1=>"较差",_=>"暂无数据" };
        string title=$"网络质量：{state}（{litBars} 格）";
        if (channel is not null) title+=" · "+channel;
        string timing=$"往返延迟：{Millis(link.LatencyMs)}　抖动：{Millis(link.JitterMs)}";
        string missed=link.ProbeCount>0 ? $"{link.TimeoutCount}/{link.ProbeCount}" : "—";
        string backlog=$"发送排队（近 3 秒采样峰值）：本机 {Size(link.ViewerQueueBytes)} · 对方 {Size(link.HostQueueBytes)}";
        details.Text=$"{title}\n{timing}\n探测超时（近 8 秒）：{missed}\n{backlog}";
        AutomationProperties.SetName(signal,$"{title}，{timing}，探测超时：{missed}，{backlog}");
        compactLatency.Text=latency.Text=Millis(link.LatencyMs);
        jitter.Text=Millis(link.JitterMs);
        timeouts.Text=missed;
        queue.Text=$"{KiB(link.ViewerQueueBytes)} / {KiB(link.HostQueueBytes)} KiB";
        for (int i=0;i<bars.Length;i++)
        {
            bool lit=i<litBars;
            bars[i].Background=colors[lit ? litBars : 0];
            bars[i].Opacity=lit ? 1 : .34;
        }

        static string Millis(double? value) => value is { } ms ? $"{ms:F0} ms" : "—";
        static string KiB(int? value) => value is { } bytes ? $"{bytes/1024d:F0}" : "—";
        static string Size(int? value) => value.HasValue ? KiB(value)+" KiB" : "—";
    }

    private void RenderSummary()
    {
        string summary=streaming && !expanded && performance is not null
            ? $"{Fps(performance)}  ·  {Bandwidth(performance)}" : description;
        stats.Text=waitingForPeer ? "正在等待控制通道恢复…" : streamPoor ? "串流不稳 · "+summary : summary;
        stats.ToolTip=description;
    }

    private TextBlock Metric(string label,bool visible=true)
    {
        var panel=new StackPanel { Margin=new(2,3,4,1),Visibility=visible ? Visibility.Visible : Visibility.Collapsed };
        panel.Children.Add(MetricText(10,label,Subtle));
        var value=MetricText(12,"—");
        value.FontWeight=FontWeights.SemiBold;
        AutomationProperties.SetName(value,label);
        panel.Children.Add(value);
        detailGrid.Children.Add(panel);
        return value;
    }

    private static TextBlock MetricText(int font,string text="",Brush? foreground=null) => new()
    {
        Text=text,FontSize=font,Foreground=foreground ?? Brushes.WhiteSmoke,TextTrimming=TextTrimming.CharacterEllipsis
    };

    private static string Fps(StreamPerformance? sample) => sample?.Fps is { } fps ? $"{fps:F0} FPS" : "— FPS";
    private static string Bandwidth(StreamPerformance? sample) => sample is { } rate ? $"{rate.Kbps/1000d:F2} Mbps" : "— Mbps";

    internal Border FullscreenControls(Action minimize,Action restore,Action close)
    {
        return new Border
        {
            Child=new StackPanel { Orientation=Orientation.Horizontal,Children={
                Button("minimize","最小化",minimize),Button("maximize","退出全屏",restore,"退出全屏（Esc）"),
                Button("close","关闭远程桌面",close)} },
            Background=Background,CornerRadius=CornerRadius,Padding=new(2),Margin=new(10),
            HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top,
            Visibility=Visibility.Collapsed
        };

        static Button Button(string icon,string name,Action action,string? tooltip=null)
        {
            var button=new Button
            {
                Content=new Glyph { Kind=icon,Width=14,Height=14 },Width=34,Height=30,MinHeight=0,Padding=new(0),
                HorizontalContentAlignment=HorizontalAlignment.Center,Foreground=Brushes.WhiteSmoke,
                Background=Brushes.Transparent,BorderBrush=Brushes.Transparent,ToolTip=tooltip ?? name
            };
            AutomationProperties.SetName(button,name);
            button.Click+=(_,_)=>action();
            return button;
        }
    }

    private static Brush Brush(byte red,byte green,byte blue,byte alpha=255)
    {
        var brush=new SolidColorBrush(Color.FromArgb(alpha,red,green,blue));
        brush.Freeze();
        return brush;
    }
}
