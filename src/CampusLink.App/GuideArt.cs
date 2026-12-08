using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using CampusLink.UI;
using static CampusLink.App.NetworkCheckPanel;

namespace CampusLink.App;

internal static class GuideArt
{
    internal static FrameworkElement Scene(int step)
    {
        var canvas = Field();
        if (step == 0)
        {
            Trail(canvas, "M 44,140 C 91,140 88,84 131,84 C 179,84 178,140 221,140");
            Node(canvas, 43, 140, "monitor", "本机");
            Node(canvas, 132, 84, "link", "IPv6", true);
            Node(canvas, 221, 140, "external", "公网");
            Text(canvas, "DIRECT ROUTE", 132, 232, 11, "Accent");
        }
        else if (step == 1)
        {
            Trail(canvas, "M 63,109 L 202,109");
            Node(canvas, 48, 109, "monitor", "这台电脑");
            Node(canvas, 132, 109, "qr", "扫码／链接", true);
            Node(canvas, 217, 109, "phone", "另一台设备");
            Pill(canvas, "check", "配对后加密直连", 56, 184, 152, 34);
        }
        else
        {
            Trail(canvas, "M 60,107 C 107,107 92,185 201,185");
            Node(canvas, 60, 95, "widget", "小组件", true);
            Pill(canvas, "check", "登录时启动", 108, 45, 129, 34);
            Pill(canvas, "grip", "Ctrl + Alt + W", 108, 89, 129, 34);
            Pill(canvas, "link", "Ctrl + Alt + T", 108, 133, 129, 34);
            Text(canvas, "可用快捷键以右侧设置为准", 132, 224, 12, "Soft");
        }
        return Scale(canvas);
    }

    internal static Canvas Field()
    {
        var canvas = new Canvas { Width = 264, Height = 262 };
        foreach (var (x, y, size) in new[] { (132d, 122d, 238d), (132d, 122d, 187d), (132d, 122d, 134d) })
        {
            var ring = new Ellipse { Width = size, Height = size, StrokeThickness = 1, IsHitTestVisible = false };
            if (size != 238) ring.StrokeDashArray = new DoubleCollection { 1, 5 };
            ring.SetResourceReference(Shape.StrokeProperty, "HeroLine");
            Place(canvas, ring, x - size / 2, y - size / 2);
        }
        return canvas;
    }

    internal static FrameworkElement Scale(Canvas canvas) =>
        new Viewbox { Child = canvas, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, MaxHeight = 304 };

    internal static void Place(Canvas canvas, UIElement item, double x, double y)
    {
        Canvas.SetLeft(item, x);
        Canvas.SetTop(item, y);
        canvas.Children.Add(item);
    }

    internal static void Trail(Canvas canvas, string data)
    {
        var line = new System.Windows.Shapes.Path { Data = Geometry.Parse(data), StrokeThickness = 1.6,
            StrokeDashArray = new DoubleCollection { 2, 4 }, StrokeStartLineCap = PenLineCap.Round,
            StrokeDashCap = PenLineCap.Round, IsHitTestVisible = false };
        line.SetResourceReference(Shape.StrokeProperty, "Accent");
        if (SystemParameters.ClientAreaAnimation)
            line.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(700)));
        Place(canvas, line, 0, 0);
    }

    private static void Node(Canvas canvas, double x, double y, string icon, string name, bool primary = false)
    {
        double size = primary ? 62 : 49;
        var symbol = new Glyph { Kind = icon, Width = primary ? 26 : 21, Height = primary ? 26 : 21 };
        symbol.SetResourceReference(Control.ForegroundProperty, primary ? "AccentInk" : "Accent");
        var box = Box(size, size, primary ? "Accent" : "Panel", primary ? "Accent" : "HeroLine");
        box.Child = symbol;
        Place(canvas, box, x - size / 2, y - size / 2);
        Text(canvas, name, x, y + size / 2 + 8, 12, "Ink");
    }

    internal static Border Box(double width, double height, string fill, string stroke)
    {
        var box = new Border { Width = width, Height = height, CornerRadius = new(12), BorderThickness = new(1) };
        box.SetResourceReference(Border.BackgroundProperty, fill);
        box.SetResourceReference(Border.BorderBrushProperty, stroke);
        return box;
    }

    internal static Border Pill(Canvas canvas, string icon, string label, double x, double y, double width, double height)
    {
        var box = Box(width, height, "Panel", "HeroLine");
        var stack = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center };
        var image = new Glyph { Kind = icon, Width = 16, Height = 16, Margin = new(0, 0, 7, 0) };
        image.SetResourceReference(Control.ForegroundProperty, "Accent");
        stack.Children.Add(image);
        var text = Copy(label, 12, "Ink", true);
        text.VerticalAlignment = VerticalAlignment.Center;
        stack.Children.Add(text);
        box.Child = stack;
        Place(canvas, box, x, y);
        return box;
    }

    internal static void Text(Canvas canvas, string label, double center, double y, double size, string brush)
    {
        var text = Copy(label, size, brush, true);
        text.Width = Math.Min(240, 2 * Math.Min(center, 264 - center));
        text.TextAlignment = TextAlignment.Center;
        Place(canvas, text, center - text.Width / 2, y);
    }
}

internal sealed class DragPractice
{
    private const string TrainingFile = "CampusLink.Guide.Sample";
    private readonly Border sample, target, practiceTarget;
    private readonly TextBlock hint;
    private readonly Button run;
    private Point press;
    internal FrameworkElement Art { get; }
    internal StackPanel Controls { get; } = new();

    internal DragPractice()
    {
        var canvas = GuideArt.Field();
        GuideArt.Trail(canvas, "M 95,84 C 155,84 155,151 163,170");
        target = GuideArt.Box(126, 77, "Tint", "Accent");
        var dropIcon = new Glyph { Kind = "upload", Width = 31, Height = 31 };
        dropIcon.SetResourceReference(Control.ForegroundProperty, "Accent");
        target.Child = dropIcon;
        GuideArt.Place(canvas, target, 100, 159);
        GuideArt.Text(canvas, "练习工作区", 164, 240, 12, "Accent");
        sample = GuideArt.Pill(canvas, "file", "练习文件", 18, 67, 99, 34);
        sample.Cursor = Cursors.Hand;
        sample.PreviewMouseLeftButtonDown += (_, e) => press = e.GetPosition(sample);
        sample.PreviewMouseMove += (_, e) =>
        {
            var moved = e.GetPosition(sample) - press;
            if (e.LeftButton == MouseButtonState.Pressed &&
                (Math.Abs(moved.X) >= SystemParameters.MinimumHorizontalDragDistance || Math.Abs(moved.Y) >= SystemParameters.MinimumVerticalDragDistance))
                DragDrop.DoDragDrop(sample, new DataObject(TrainingFile, true), DragDropEffects.Copy);
        };
        Art = GuideArt.Scale(canvas);

        practiceTarget = new Border { CornerRadius = new(12), BorderThickness = new(1), Padding = new(14),
            Margin = new(0, 0, 0, 12) };
        practiceTarget.SetResourceReference(Border.BackgroundProperty, "Inset");
        practiceTarget.SetResourceReference(Border.BorderBrushProperty, "HeroLine");
        var body = new StackPanel();
        body.Children.Add(Copy("练习区", 17, "Ink", true));
        hint = Copy(Instructions, 13, "Soft");
        hint.Margin = new(0, 5, 0, 0);
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
        body.Children.Add(hint);
        practiceTarget.Child = body;
        Controls.Children.Add(practiceTarget);
        var actions = new WrapPanel();
        Controls.Children.Add(actions);
        run = Button(actions, "播放拖拽演示", "transfer", Demo);
        Button(actions, "重置练习", "history", () => Paint(false));
        var footer = Copy("传出已收到的文件：打开小组件，从收件列表拖到资源管理器或桌面。", 13, "Soft");
        footer.Margin = new(0, 9, 0, 0);
        Controls.Children.Add(footer);
        EnableDrop(target);
        EnableDrop(practiceTarget);
    }

    private static bool Accepted(DragEventArgs e) => e.Data.GetDataPresent(TrainingFile, false) || FileDrop.CanAccept(e);

    private void EnableDrop(Border box)
    {
        box.AllowDrop = true;
        box.DragOver += (_, e) =>
        {
            e.Effects = Accepted(e) ? DragDropEffects.Copy : DragDropEffects.None;
            if (e.Effects == DragDropEffects.Copy) box.SetResourceReference(Border.BackgroundProperty, "SuccessFill");
            e.Handled = true;
        };
        box.DragLeave += (_, _) => box.SetResourceReference(Border.BackgroundProperty, box == target ? "Tint" : "Inset");
        box.Drop += (_, e) =>
        {
            e.Effects = Accepted(e) ? DragDropEffects.Copy : DragDropEffects.None;
            if (e.Effects == DragDropEffects.Copy) Paint(true);
            e.Handled = true;
        };
    }

    private const string Instructions = "把左侧练习文件拖到这里，也可以从资源管理器拖一个文件试试。练习不会读取、保存或发送文件。";
    private readonly TranslateTransform motion = new();

    private void Demo()
    {
        if (!SystemParameters.ClientAreaAnimation) { Paint(true); return; }
        Paint(false);
        run.IsEnabled = false;
        sample.RenderTransform = motion;
        var duration = TimeSpan.FromMilliseconds(630);
        var y = new DoubleAnimation(0, 115, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } };
        y.Completed += (_, _) => Paint(true);
        motion.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, 96, duration) { EasingFunction = y.EasingFunction });
        motion.BeginAnimation(TranslateTransform.YProperty, y);
    }

    private void Paint(bool success)
    {
        motion.BeginAnimation(TranslateTransform.XProperty, null);
        motion.BeginAnimation(TranslateTransform.YProperty, null);
        run.IsEnabled = true;
        (target.Child as Glyph)!.Kind = success ? "check" : "upload";
        target.SetResourceReference(Border.BackgroundProperty, success ? "SuccessFill" : "Tint");
        practiceTarget.SetResourceReference(Border.BackgroundProperty, success ? "SuccessFill" : "Inset");
        hint.Text = success ? "练习成功。正式使用时，文件会进入共享工作区；刚才没有保存或发送任何内容。" : Instructions;
    }
}
