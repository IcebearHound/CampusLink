using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed class DesktopHud : Border
{
    private readonly TextBlock stats=new()
    {
        Foreground=Brushes.WhiteSmoke,FontSize=12,FontWeight=FontWeights.SemiBold,
        VerticalAlignment=VerticalAlignment.Center,Margin=new(7,0,7,0),TextTrimming=TextTrimming.CharacterEllipsis
    };
    private readonly DockPanel monitor=new();
    private readonly TextBlock details=new() { LineHeight=19 };
    private readonly StackPanel signal=new()
    {
        Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,
        Background=Brushes.Transparent,Margin=new(8,0,1,0),Visibility=Visibility.Collapsed
    };
    private const double Inset=12;
    private readonly Border[] bars=new Border[4];
    private readonly Thumb grip=new() { Width=27,Cursor=Cursors.SizeAll,ToolTip="拖动 HUD" };
    private readonly TranslateTransform offset=new();
    private FrameworkElement? host;
    private Point? position;
    internal bool IsDragging => grip.IsDragging;
    internal Point? Position
    {
        get=>position;
        set { position=value; Place(); }
    }
    private static readonly Brush[] colors=
        [Brush(0xA4,0xB1,0xC3),Brush(0xFB,0x71,0x85),Brush(0xFB,0x92,0x3C),Brush(0xFA,0xCC,0x15),Brush(0x4A,0xDE,0x80)];
    internal readonly Button More=new()
    {
        Content="⋯",FontSize=20,FontWeight=FontWeights.SemiBold,Foreground=Brushes.WhiteSmoke,
        Background=Brushes.Transparent,BorderBrush=Brushes.Transparent,Width=36,Padding=new(0)
    };
    internal ContextMenu Menu { get; }=new();
    internal bool MonitorVisible
    {
        get=>monitor.Visibility==Visibility.Visible;
        set=>monitor.Visibility=value ? Visibility.Visible : Visibility.Collapsed;
    }
    internal string Text
    {
        set { stats.Text=value; stats.ToolTip=value; }
    }

    internal DesktopHud()
    {
        AutomationProperties.SetName(stats,"远程桌面监控");
        AttachMenu(this,More,Menu,"远程桌面设置",PlacementMode.Top);
        for (int i=0;i<bars.Length;i++)
        {
            bars[i]=new Border { Width=3,Height=4+i*3,Margin=new(0,0,2,0),
                VerticalAlignment=VerticalAlignment.Bottom,CornerRadius=new(1) };
            signal.Children.Add(bars[i]);
        }
        signal.ToolTip=details;
        DockPanel.SetDock(signal,Dock.Left);
        monitor.Children.Add(signal);
        monitor.Children.Add(stats);
        DockPanel.SetDock(More,Dock.Right);
        var surface=new FrameworkElementFactory(typeof(Border));
        surface.SetValue(Border.BackgroundProperty,Brushes.Transparent);
        var handle=new FrameworkElementFactory(typeof(Glyph));
        handle.SetValue(Glyph.KindProperty,"grip");
        handle.SetValue(WidthProperty,17d);
        handle.SetValue(HeightProperty,17d);
        handle.SetValue(HorizontalAlignmentProperty,HorizontalAlignment.Center);
        handle.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
        handle.SetValue(Control.ForegroundProperty,Brush(164,177,195));
        surface.AppendChild(handle);
        grip.Template=new ControlTemplate(typeof(Thumb)) { VisualTree=surface };
        AutomationProperties.SetName(grip,"拖动 HUD");
        grip.DragDelta+=(_,e)=>DragBy(e.HorizontalChange,e.VerticalChange);
        Child=new DockPanel { Children={More,grip,monitor} };
        Loaded+=(_,_) =>
        {
            if (host is not null) return;
            host=Parent as FrameworkElement;
            if (host is not null) host.SizeChanged+=LayoutChanged;
            Place();
        };
        Unloaded+=(_,_) =>
        {
            if (host is not null) host.SizeChanged-=LayoutChanged;
            host=null;
        };
        SizeChanged+=LayoutChanged;

        Background=Brush(18,25,38,230);
        CornerRadius=new(9);
        Margin=new(Inset);
        RenderTransform=offset;
        HorizontalAlignment=HorizontalAlignment.Left;
        VerticalAlignment=VerticalAlignment.Bottom;
        UpdateLink(default);
    }

    internal void AddPositionAction()
    {
        var reset=Action("重置 HUD 位置","refresh",()=>Position=null);
        Menu.Opened+=(_,_)=>reset.IsEnabled=Position is not null;
    }

    private void LayoutChanged(object sender,SizeChangedEventArgs e) => Place();

    private (double X,double Y) Travel(FrameworkElement parent) =>
        (Math.Max(0,parent.ActualWidth-ActualWidth-2*Inset),Math.Max(0,parent.ActualHeight-ActualHeight-2*Inset));

    private void DragBy(double dx,double dy)
    {
        if (Parent is not FrameworkElement parent || parent.ActualWidth<=0 || parent.ActualHeight<=0) return;
        var p=TranslatePoint(new Point(),parent);
        var (x,y)=Travel(parent);
        Position=new(x>0 ? Math.Clamp((p.X+dx-Inset)/x,0,1) : 0,
            y>0 ? Math.Clamp((p.Y+dy-Inset)/y,0,1) : 0);
    }

    private void Place()
    {
        if (position is { } anchor && Parent is FrameworkElement parent)
        {
            var (x,y)=Travel(parent);
            VerticalAlignment=VerticalAlignment.Top;
            offset.X=x*anchor.X;
            offset.Y=y*anchor.Y;
        }
        else
        {
            VerticalAlignment=VerticalAlignment.Bottom;
            offset.X=offset.Y=0;
        }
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

    internal MenuItem AddMonitorAction(bool initiallyVisible)
    {
        MenuItem item=null!;
        string Label()=>MonitorVisible ? "隐藏监控数据" : "显示监控数据";
        item=Action(Label(),"devices",()=>
        {
            MonitorVisible=!MonitorVisible;
            item.Header=Label();
        },initiallyVisible);
        return item;
    }

    internal void ShowSignal() => signal.Visibility=Visibility.Visible;

    internal void UpdateLink(DesktopLinkQuality link,string? channel=null)
    {
        int litBars=link.Bars;
        string state=litBars switch { 4=>"稳定",3=>"一般",2=>"不稳",1=>"较差",_=>"暂无数据" };
        string title=$"网络质量：{state}（{litBars} 格）";
        if (channel is not null) title+=" · "+channel;
        string timing=$"往返延迟：{Millis(link.LatencyMs)}　抖动：{Millis(link.JitterMs)}";
        string timeouts=link.ProbeCount>0 ? $"{link.TimeoutCount}/{link.ProbeCount}" : "—";
        string queue=$"发送排队（近 3 秒采样峰值）：本机 {Size(link.ViewerQueueBytes)} · 对方 {Size(link.HostQueueBytes)}";
        details.Text=$"{title}\n{timing}\n探测超时（近 8 秒）：{timeouts}\n{queue}";
        AutomationProperties.SetName(signal,$"{title}，{timing}，探测超时：{timeouts}，{queue}");
        for (int i=0;i<bars.Length;i++)
        {
            bool lit=i<litBars;
            bars[i].Background=colors[lit ? litBars : 0];
            bars[i].Opacity=lit ? 1 : .34;
        }

        static string Millis(double? value) => value is { } ms ? $"{ms:F0} ms" : "—";
        static string Size(int? value) => value is { } bytes ? $"{bytes/1024d:F0} KiB" : "—";
    }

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
