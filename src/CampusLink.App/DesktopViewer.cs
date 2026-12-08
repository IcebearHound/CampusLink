using System.Globalization;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace CampusLink.App;

internal sealed class DesktopViewer : Window
{
    private readonly Border stage = new() { Background = new SolidColorBrush(Color.FromRgb(12,15,20)), Focusable = true, ClipToBounds = true };
    private readonly Grid video = new() { IsHitTestVisible = false };
    private readonly Image image = new() { Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
    private readonly Canvas pointerLayer = new() { ClipToBounds = true };
    private static readonly Geometry CursorShape = Geometry.Parse("M1,1 L1,19 L6,14 L10,22 L14,20 L10,12 L17,12 Z");
    private readonly TextBlock message = new() { Text = "正在等待对方同意…", Foreground = Brushes.WhiteSmoke,
        FontSize = 17, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap, Margin = new(26), IsHitTestVisible = false };
    private readonly TextBlock label = new(), stream = new();
    private readonly Button full, close;
    private readonly Action<DesktopInput> send;
    private readonly DispatcherTimer moves;
    private readonly HashSet<int> pressed = [];
    private DesktopInput? move;
    private WriteableBitmap? bitmap;
    private bool control, fullscreen, remotePointerVisible;
    private ushort cursorX,cursorY;
    private WindowState prior;
    private readonly System.Windows.Shapes.Path arrow;

    internal DesktopViewer(Window main, string device, Action<DesktopInput> send, Action stop)
    {
        this.send = send;
        Title = "远程桌面 · " + device;
        Icon = main.Icon;
        Width = 1080; Height = 720; MinWidth = 530; MinHeight = 340;
        MaxWidth = Math.Max(530,SystemParameters.WorkArea.Width);
        MaxHeight = Math.Max(340,SystemParameters.WorkArea.Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty,"Panel");
        SetResourceReference(ForegroundProperty,"Ink");
        SetResourceReference(FontFamilyProperty,"BodyFont");

        var root = new DockPanel();
        root.SetResourceReference(Panel.BackgroundProperty,"Panel");
        var bar = new DockPanel { Margin = new(14,9,14,9) };
        DockPanel.SetDock(bar,Dock.Top);
        root.Children.Add(bar);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(buttons,Dock.Right);
        bar.Children.Add(buttons);
        full = new Button { Content = "全屏", IsEnabled = false, Margin = new(0,0,7,0) };
        full.Click += (_,_) => ToggleFullscreen();
        buttons.Children.Add(full);
        close = new Button { Content = "取消请求" };
        close.Click += (_,_) => Close();
        buttons.Children.Add(close);
        var info = new StackPanel { VerticalAlignment=VerticalAlignment.Center, Margin=new(0,0,12,0) };
        label.Text = device+" · 等待同意";
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.FontWeight = FontWeights.SemiBold;
        stream.Text = "对方同意后才会开始共享";
        stream.SetResourceReference(StyleProperty,"Low");
        info.Children.Add(label);
        info.Children.Add(stream);
        bar.Children.Add(info);

        arrow = new System.Windows.Shapes.Path { Data = CursorShape, Stroke = Brushes.Black, Fill = Brushes.White,
            StrokeThickness = 1.25, Visibility = Visibility.Collapsed };
        pointerLayer.Children.Add(arrow);
        video.Children.Add(image);
        video.Children.Add(pointerLayer);
        video.Children.Add(message);
        stage.Child = video;
        root.Children.Add(stage);
        Content = root;
        AutomationProperties.SetName(stage,"远程屏幕");
        RenderOptions.SetBitmapScalingMode(image,BitmapScalingMode.HighQuality);

        moves = new DispatcherTimer(DispatcherPriority.Input,Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        moves.Tick += (_,_) => FlushPosition();
        stage.MouseMove += (_,e) => { Pointer(); if (control && IsActive && stage.IsKeyboardFocused && Point(e,out ushort x,out ushort y)) move = new(DesktopInputKind.Move,x,y); };
        stage.MouseEnter += (_,_) => Pointer();
        stage.MouseLeave += (_,_) => { if (Mouse.Captured != stage) move=null; Pointer(); };
        stage.PreviewMouseDown += (_,e) => Button(e,true);
        stage.PreviewMouseUp += (_,e) => Button(e,false);
        stage.PreviewMouseWheel += (_,e) =>
        {
            if (!control || !IsActive || !stage.IsKeyboardFocused || !Point(e,out ushort x,out ushort y)) return;
            move = null;
            send(new(DesktopInputKind.Wheel,x,y,Math.Clamp(e.Delta,-1200,1200)));
            e.Handled = true;
        };
        stage.LostMouseCapture += (_,_) => { if (pressed.Count != 0) Release(); };
        stage.LostKeyboardFocus += (_,_) => Release();
        stage.SizeChanged += (_,_) => Pointer();
        PreviewKeyDown += (_,e) => KeyEvent(e,true);
        PreviewKeyUp += (_,e) => KeyEvent(e,false);
        Deactivated += (_,_) => Release();
        Closed += (_,_) => { moves.Stop(); Release(); stop(); };
    }

    internal void Accepted(string name,bool canControl)
    {
        control = canControl;
        label.Text = name + (canControl ? " · 键鼠协助" : " · 仅观看");
        stream.Text = "已获同意 · 正在接收画面";
        message.Text = "正在加载远程屏幕…";
        close.Content = "结束会话";
        if (canControl) moves.Start();
    }

    internal void ShowFrame(DesktopRegion region, byte[] pixels)
    {
        if (bitmap is null || bitmap.PixelWidth != region.Width || bitmap.PixelHeight != region.Height)
        {
            bitmap = new(region.Width,region.Height,96,96,PixelFormats.Bgr32,null);
            image.Source = bitmap;
            message.Visibility = Visibility.Collapsed;
            full.IsEnabled = true;
            stream.Text = region.Width.ToString(CultureInfo.InvariantCulture)+" × "+region.Height.ToString(CultureInfo.InvariantCulture)+
                (control ? " · 点击画面后操作" : " · 直连共享");
        }
        bitmap.WritePixels(new Int32Rect(region.X,region.Y,region.RegionWidth,region.RegionHeight),pixels,region.RegionWidth*4,0);
        Pointer();
    }

    internal void MoveRemotePointer(bool visible,ushort x,ushort y)
    {
        remotePointerVisible=visible; cursorX=x; cursorY=y; Pointer();
    }

    private Rect DisplayBounds
    {
        get
        {
            if (bitmap is null || stage.ActualWidth <= 0 || stage.ActualHeight <= 0) return Rect.Empty;
            double scale = Math.Min(stage.ActualWidth / bitmap.PixelWidth,stage.ActualHeight / bitmap.PixelHeight);
            double w = scale*bitmap.PixelWidth, h = scale*bitmap.PixelHeight;
            return new((stage.ActualWidth-w)/2,(stage.ActualHeight-h)/2,w,h);
        }
    }

    private void Pointer()
    {
        var bounds = DisplayBounds;
        bool local = control && bounds.Contains(Mouse.GetPosition(stage));
        if (remotePointerVisible && !local && !bounds.IsEmpty)
        {
            Canvas.SetLeft(arrow,bounds.X + cursorX/65535d*bounds.Width);
            Canvas.SetTop(arrow,bounds.Y + cursorY/65535d*bounds.Height);
            arrow.Visibility = Visibility.Visible;
        }
        else arrow.Visibility = Visibility.Collapsed;
    }

    private bool Point(MouseEventArgs e,out ushort x,out ushort y)
    {
        x=y=0;
        var bounds=DisplayBounds;
        var p=e.GetPosition(stage);
        if (bounds.IsEmpty || (!bounds.Contains(p) && Mouse.Captured!=stage)) return false;
        x=(ushort)Math.Clamp(Math.Round((p.X-bounds.X)*65535/bounds.Width),0,65535);
        y=(ushort)Math.Clamp(Math.Round((p.Y-bounds.Y)*65535/bounds.Height),0,65535);
        return true;
    }

    private void Button(MouseButtonEventArgs e,bool down)
    {
        if (!control || !Point(e,out ushort x,out ushort y)) return;
        int button=e.ChangedButton switch { MouseButton.Left=>1, MouseButton.Right=>2, MouseButton.Middle=>3, MouseButton.XButton1=>4, _=>5 };
        if (down)
        {
            stage.Focus();
            stage.CaptureMouse();
            pressed.Add(button);
        }
        else if (!pressed.Remove(button)) return;
        move = null;
        send(new(down ? DesktopInputKind.MouseDown : DesktopInputKind.MouseUp,x,y,button));
        if (!down && pressed.Count==0) stage.ReleaseMouseCapture();
        e.Handled=true;
    }

    private void KeyEvent(KeyEventArgs e,bool down)
    {
        if (e.Key == Key.F11 && full.IsEnabled)
        {
            if (down && !e.IsRepeat) ToggleFullscreen();
            e.Handled=true;
            return;
        }
        if (e.Key == Key.Escape && fullscreen)
        {
            if (down && !e.IsRepeat) ToggleFullscreen();
            e.Handled=true;
            return;
        }
        if (!control || !stage.IsKeyboardFocused || bitmap is null) return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk=KeyInterop.VirtualKeyFromKey(key);
        if (vk is <= 0 or > 254) return;
        send(new(down ? DesktopInputKind.KeyDown : DesktopInputKind.KeyUp,Detail:vk));
        e.Handled=true;
    }

    private void FlushPosition()
    {
        if (move is not { } position) return;
        move=null;
        send(position);
    }

    private void Release()
    {
        move=null;
        pressed.Clear();
        if (Mouse.Captured==stage) stage.ReleaseMouseCapture();
        if (control) send(new(DesktopInputKind.ReleaseAll));
    }

    private void ToggleFullscreen()
    {
        if (!fullscreen)
        {
            prior=WindowState;
            WindowState=WindowState.Normal;
            WindowStyle=WindowStyle.None;
            ResizeMode=ResizeMode.NoResize;
            MaxWidth=MaxHeight=double.PositiveInfinity;
            WindowState=WindowState.Maximized;
        }
        else
        {
            WindowState=WindowState.Normal;
            WindowStyle=WindowStyle.SingleBorderWindow;
            ResizeMode=ResizeMode.CanResize;
            MaxWidth=Math.Max(530,SystemParameters.WorkArea.Width);
            MaxHeight=Math.Max(340,SystemParameters.WorkArea.Height);
            WindowState=prior;
        }
        fullscreen=!fullscreen;
        full.Content=fullscreen ? "退出全屏" : "全屏";
        if (control) stage.Focus();
    }
}
