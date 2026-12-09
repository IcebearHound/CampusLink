using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using CampusLink.UI;
using Brushes=System.Windows.Media.Brushes;
using Color=System.Windows.Media.Color;
using ShapePath=System.Windows.Shapes.Path;

namespace CampusLink.App;

internal sealed class NearbyRadarView
{
    private readonly TextBlock code, scan, count, visibility;
    private readonly Border empty;
    private readonly RotateTransform spin=new();
    private readonly Ellipse pulse=new();

    internal NearbyRadarView(Panel body)
    {
        var panel=new Grid { Height=156,ClipToBounds=true };
        var hero=new Border
        {
            CornerRadius=new(15), Child=panel, BorderThickness=new(1),
            BorderBrush=Tone(65,141,186,120),
            Background=new LinearGradientBrush(Color.FromRgb(11,22,45),Color.FromRgb(13,51,70),20)
        };
        body.Children.Add(hero);
        var copy=new StackPanel { VerticalAlignment=VerticalAlignment.Center,
            HorizontalAlignment=HorizontalAlignment.Left,Margin=new(18,0,0,0) };
        panel.Children.Add(copy);
        copy.Children.Add(Label("本机发现编号",12,Tone(157,216,248)));
        code=Label("······",39,Brushes.White,FontWeights.SemiBold);
        code.FontFamily=new("Bahnschrift");
        code.Margin=new(0,1,0,7);
        AutomationProperties.SetName(code,"本机发现编号");
        copy.Children.Add(code);
        scan=Label("正在准备扫描",12,Tone(177,238,231));
        var chip=new Border { HorizontalAlignment=HorizontalAlignment.Left, CornerRadius=new(10),
            Padding=new(8,4,8,4),Background=Tone(106,229,218,28),
            BorderThickness=new(1),BorderBrush=Tone(106,229,218,58),Child=scan };
        copy.Children.Add(chip);

        var plate=new Canvas { Width=152,Height=152,HorizontalAlignment=HorizontalAlignment.Right,
            VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,13,0),IsHitTestVisible=false };
        panel.Children.Add(plate);
        DrawRadar(plate);
        hero.Loaded+=(_,_)=>SetMotion(SystemParameters.ClientAreaAnimation);
        hero.Unloaded+=(_,_)=>SetMotion(false);

        var heading=new DockPanel { Margin=new(0,13,0,6) };
        visibility=Label("",12,null);
        visibility.SetResourceReference(TextBlock.ForegroundProperty,"Soft");
        DockPanel.SetDock(visibility,Dock.Right);
        heading.Children.Add(visibility);
        count=Label("附近设备",14,null,FontWeights.SemiBold);
        count.SetResourceReference(TextBlock.ForegroundProperty,"Ink");
        AutomationProperties.SetLiveSetting(count,AutomationLiveSetting.Polite);
        heading.Children.Add(count);
        body.Children.Add(heading);

        var emptyCopy=new StackPanel();
        var hint=Label("等待设备出现",13,null,FontWeights.SemiBold);
        hint.SetResourceReference(TextBlock.ForegroundProperty,"Ink");
        emptyCopy.Children.Add(hint);
        var detail=Label("只显示已打开附近配对的设备。",12,null);
        detail.Margin=new(0,2,0,0);
        detail.SetResourceReference(TextBlock.ForegroundProperty,"Soft");
        emptyCopy.Children.Add(detail);
        empty=new Border { CornerRadius=new(10),BorderThickness=new(1),Padding=new(11,8,11,9),Child=emptyCopy };
        empty.SetResourceReference(Border.BackgroundProperty,"Inset");
        empty.SetResourceReference(Border.BorderBrushProperty,"Line");
        body.Children.Add(empty);
    }

    internal void SetCode(string value) => code.Text=value;

    internal void Update(int found,string availability,string? connecting)
    {
        Set(scan,connecting ?? "正在扫描 · 蓝牙优先");
        Set(visibility,availability);
        Set(count,found==0 ? "附近设备" : $"附近设备 · {found} 台");
        empty.Visibility=found==0 && connecting is null ? Visibility.Visible : Visibility.Collapsed;

        static void Set(TextBlock label,string value)
        {
            if (label.Text!=value) label.Text=value;
        }
    }

    internal static void Reveal(UIElement item)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var move=new TranslateTransform();
        item.RenderTransform=move;
        move.BeginAnimation(TranslateTransform.YProperty,new DoubleAnimation(6,0,TimeSpan.FromMilliseconds(215))
            { EasingFunction=new CubicEase { EasingMode=EasingMode.EaseOut },FillBehavior=FillBehavior.Stop });
        item.BeginAnimation(UIElement.OpacityProperty,new DoubleAnimation(.24,1,TimeSpan.FromMilliseconds(170))
            { FillBehavior=FillBehavior.Stop });
    }

    private void DrawRadar(Canvas surface)
    {
        var glow=new RadialGradientBrush(Color.FromArgb(52,85,228,220),Color.FromArgb(0,85,228,220));
        Place(new Ellipse { Fill=glow },142);
        var grid=Tone(151,223,242,42);
        for (int size=36;size<=132;size+=32)
            Place(new Ellipse { Stroke=grid,StrokeThickness=1 },size);
        surface.Children.Add(new Line { X1=10,X2=142,Y1=76,Y2=76,Stroke=grid });
        surface.Children.Add(new Line { X1=76,X2=76,Y1=10,Y2=142,Stroke=grid });

        var sweep=new Canvas { Width=152,Height=152,RenderTransform=spin };
        spin.CenterX=spin.CenterY=76;
        surface.Children.Add(sweep);
        const int bands=12;
        for (int band=0;band<bands;band++)
        {
            var from=Edge(-96+band*8,66);
            var to=Edge(-88+band*8,66);
            var figure=new PathFigure { StartPoint=new(76,76),IsClosed=true };
            figure.Segments.Add(new LineSegment(from,true));
            figure.Segments.Add(new ArcSegment(to,new Size(66,66),0,false,SweepDirection.Clockwise,true));
            sweep.Children.Add(new ShapePath { Data=new PathGeometry([figure]),
                Fill=Tone(113,250,228,(byte)(3+band*band/2)) });
        }
        var end=Edge(0,66);
        sweep.Children.Add(new Line { X1=76,Y1=76,X2=end.X,Y2=end.Y,
            Stroke=Tone(148,248,232,178),StrokeThickness=1.35 });
        pulse.Stroke=Tone(142,247,228,126);
        pulse.StrokeThickness=1.1;
        pulse.RenderTransformOrigin=new(.5,.5);
        Place(pulse,34);
        Place(new Ellipse { Fill=Tone(220,255,251) },7);

        void Place(FrameworkElement element,int size)
        {
            element.Width=element.Height=size;
            Canvas.SetLeft(element,76-size/2d);
            Canvas.SetTop(element,76-size/2d);
            surface.Children.Add(element);
        }
        static Point Edge(double angle,double radius)
        {
            double radians=angle*Math.PI/180;
            return new(76+radius*Math.Sin(radians),76-radius*Math.Cos(radians));
        }
    }

    private void SetMotion(bool animate)
    {
        if (!animate)
        {
            spin.BeginAnimation(RotateTransform.AngleProperty,null);
            pulse.BeginAnimation(UIElement.OpacityProperty,null);
            pulse.RenderTransform=null;
            pulse.Opacity=.45;
            spin.Angle=45;
            return;
        }
        spin.BeginAnimation(RotateTransform.AngleProperty,new DoubleAnimation(45,405,TimeSpan.FromSeconds(5))
            { RepeatBehavior=RepeatBehavior.Forever });
        var scale=new ScaleTransform();
        pulse.RenderTransform=scale;
        var cadence=TimeSpan.FromSeconds(2.4);
        foreach (var property in new[]{ScaleTransform.ScaleXProperty,ScaleTransform.ScaleYProperty})
            scale.BeginAnimation(property,new DoubleAnimation(.32,1.45,cadence) { RepeatBehavior=RepeatBehavior.Forever });
        pulse.BeginAnimation(UIElement.OpacityProperty,new DoubleAnimation(.8,0,cadence)
            { RepeatBehavior=RepeatBehavior.Forever });
    }

    private static SolidColorBrush Tone(byte r,byte g,byte b,byte a=255) => new(Color.FromArgb(a,r,g,b));
    private static TextBlock Label(string text,double size,Brush? ink,FontWeight? weight=null)
    {
        var label=new TextBlock { Text=text,FontSize=size,FontWeight=weight ?? FontWeights.Normal };
        if (ink is not null) label.Foreground=ink;
        return label;
    }
}
