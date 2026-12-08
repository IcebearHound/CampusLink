using System.Diagnostics;
using System.Globalization;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace CampusLink.App;

internal sealed class DesktopViewer : Window
{
    private readonly Border stage = new() { Background = new SolidColorBrush(Color.FromRgb(12,15,20)), Focusable = true,
        ClipToBounds = true, Visibility = Visibility.Collapsed };
    private readonly Grid video = new() { IsHitTestVisible = false };
    private readonly Image image = new() { Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
    private readonly Canvas pointerLayer = new() { ClipToBounds = true };
    private static readonly Geometry CursorShape = Geometry.Parse("M1,1 L1,19 L6,14 L10,22 L14,20 L10,12 L17,12 Z");
    private readonly TextBlock label = new(), stream = new();
    private readonly Button full, close, textButton;
    private readonly TextBox textInput = new() { MaxLength=DesktopText.MaxCharacters, FontSize=16, MinWidth=190 };
    private readonly DockPanel textPanel = new() { Margin=new(14,0,14,9),Visibility=Visibility.Collapsed };
    private readonly TextBlock textHint = new() { TextWrapping=TextWrapping.Wrap };
    private long lastMove, lastFrame, sampleStarted;
    private int sampleCount;
    private readonly Action<DesktopInput> send;
    private readonly DispatcherTimer moves,activity;
    private readonly HashSet<int> pressed = [], keys = [];
    private DesktopInput? move;
    private WriteableBitmap? bitmap;
    private bool control, canSendText, fullscreen, remotePointerVisible;
    private ushort cursorX,cursorY;
    private WindowState prior;
    private readonly System.Windows.Shapes.Path arrow;

    internal DesktopViewer(Window main, string device, Action<DesktopInput> send, Func<string,bool> sendText, Action stop)
    {
        this.send = send;
        Title = "远程桌面 · " + device;
        Icon = main.Icon;
        Width = 360;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanMinimize;
        ShowInTaskbar = true;
        PopupWindow.ApplyChrome(this);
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
        full = new Button { Content = "全屏", Visibility=Visibility.Collapsed, Margin = new(0,0,7,0) };
        full.Click += (_,_) => ToggleFullscreen();
        textButton=new Button { Content="输入文字…",Visibility=Visibility.Collapsed,Margin=new(0,0,7,0) };
        textButton.Click+=(_,_) =>
        {
            if (textPanel.IsVisible) { CloseTextPanel(); return; }
            textHint.Text="用本机输入法打字，再发送到对方当前的输入框。";
            textPanel.Visibility=Visibility.Visible;
            textInput.Focus();
        };
        buttons.Children.Add(textButton);
        buttons.Children.Add(full);
        close = new Button { Content = "取消请求" };
        close.Click += (_,_) => stop();
        buttons.Children.Add(close);
        var info = new StackPanel { VerticalAlignment=VerticalAlignment.Center, Margin=new(0,0,12,0) };
        label.Text = device+" · 等待同意";
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.FontWeight = FontWeights.SemiBold;
        stream.Text = "对方同意后才会开始共享";
        stream.ToolTip="FPS 是实际绘制的画面更新次数。静止画面不会重复发送；采集、网络和本机绘制都会影响更新率。";
        stream.SetResourceReference(StyleProperty,"Low");
        info.Children.Add(label);
        info.Children.Add(stream);
        bar.Children.Add(info);

        arrow = new System.Windows.Shapes.Path { Data = CursorShape, Stroke = Brushes.Black, Fill = Brushes.White,
            StrokeThickness = 1.25, Visibility = Visibility.Collapsed };
        pointerLayer.Children.Add(arrow);
        video.Children.Add(image);
        video.Children.Add(pointerLayer);
        stage.Child = video;
        var composer=new StackPanel();
        DockPanel.SetDock(textPanel,Dock.Top);
        textPanel.Children.Add(composer);
        textHint.SetResourceReference(StyleProperty,"Low");
        textHint.Margin=new(0,0,0,6);
        composer.Children.Add(textHint);
        var row=new DockPanel();
        composer.Children.Add(row);
        var sendButton=new Button { Content="发送文字",Margin=new(7,0,0,0),IsEnabled=false };
        sendButton.SetResourceReference(StyleProperty,"Primary");
        sendButton.Click+=(_,_) =>
        {
            if (!sendText(textInput.Text)) { textHint.Text="文字未发送。请检查连接后重试。"; return; }
            textInput.Clear();
            CloseTextPanel();
        };
        DockPanel.SetDock(sendButton,Dock.Right);
        row.Children.Add(sendButton);
        row.Children.Add(textInput);
        AutomationProperties.SetName(textInput,"本机输入法文本");
        textInput.TextChanged+=(_,_)=>sendButton.IsEnabled=textInput.Text.Length>0;
        InputMethod.SetIsInputMethodEnabled(textInput,true);
        InputMethod.SetIsInputMethodEnabled(stage,false); // Forward physical keys for the host's own IME.
        root.Children.Add(textPanel);
        root.Children.Add(stage);
        Content = root;
        AutomationProperties.SetName(stage,"远程屏幕");
        RenderOptions.SetBitmapScalingMode(image,BitmapScalingMode.HighQuality);

        moves = new DispatcherTimer(DispatcherPriority.Input,Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        moves.Tick += (_,_) => FlushPosition();
        activity=new(DispatcherPriority.Background,Dispatcher) {Interval=TimeSpan.FromMilliseconds(400)};
        activity.Tick+=(_,_) =>
        {
            if (lastFrame==0 || Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds<1200 || bitmap is null) return;
            stream.Text=$"{bitmap.PixelWidth} × {bitmap.PixelHeight} · 等待新画面";
            lastFrame=0;
        };
        stage.MouseMove += (_,e) =>
        {
            Pointer();
            if (!control || !IsActive || !stage.IsKeyboardFocused || !Point(e,out ushort x,out ushort y)) return;
            move=new(DesktopInputKind.Move,x,y);
            if (Stopwatch.GetElapsedTime(lastMove).TotalMilliseconds>=8) FlushPosition();
        };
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
        StateChanged += (_,_) => { if (WindowState==WindowState.Normal && bitmap is not null) OpenStage(); };
        Closed += (_,_) => { moves.Stop(); activity.Stop(); Release(); };
    }

    internal void Accepted(string name,bool canControl,bool textSupported)
    {
        control = canControl;
        canSendText = canControl && textSupported;
        label.Text = name + (canControl ? " · 键鼠协助" : " · 仅观看");
        stream.Text = "正在接收画面…";
        close.Content = "结束会话";
        if (canControl) moves.Start();
        activity.Start();
    }

    internal void ShowFrame(DesktopRegion region, byte[] pixels)
    {
        if (bitmap is null || bitmap.PixelWidth != region.Width || bitmap.PixelHeight != region.Height)
        {
            bitmap = new(region.Width,region.Height,96,96,PixelFormats.Bgr32,null);
            image.Source = bitmap;
            if (WindowState!=WindowState.Minimized) OpenStage();
            Status(region,null);
        }
        bitmap.WritePixels(new Int32Rect(region.X,region.Y,region.RegionWidth,region.RegionHeight),pixels,region.RegionWidth*4,0);
        long now=Stopwatch.GetTimestamp();
        if (lastFrame==0 || Stopwatch.GetElapsedTime(lastFrame,now).TotalMilliseconds>500)
        { sampleStarted=now; sampleCount=0; Status(region,null); }
        else if (++sampleCount>=4 && Stopwatch.GetElapsedTime(sampleStarted,now).TotalMilliseconds>=750)
        {
            Status(region,sampleCount/Stopwatch.GetElapsedTime(sampleStarted,now).TotalSeconds);
            sampleStarted=now;
            sampleCount=0;
        }
        lastFrame=now;
        Pointer();
    }

    private void OpenStage()
    {
        if (stage.Visibility==Visibility.Visible) return;
        var source=PresentationSource.FromVisual(this) as HwndSource;
        var workArea=SystemParameters.WorkArea;
        if (source?.CompositionTarget is { } target)
        {
            var area=Forms.Screen.FromHandle(source.Handle).WorkingArea;
            var transform=target.TransformFromDevice;
            workArea=new Rect(transform.Transform(new Point(area.Left,area.Top)),transform.Transform(new Point(area.Right,area.Bottom)));
        }
        double centerX=Left+ActualWidth/2, centerY=Top+ActualHeight/2;
        ClearValue(StyleProperty); // Restore native resize and fullscreen chrome once video opens.
        MaxWidth=workArea.Width;
        MaxHeight=workArea.Height;
        MinWidth=Math.Min(530,MaxWidth);
        MinHeight=Math.Min(340,MaxHeight);
        Width=Math.Min(1080,MaxWidth);
        Height=Math.Min(720,MaxHeight);
        SizeToContent=SizeToContent.Manual;
        Left=Math.Max(workArea.Left,Math.Min(centerX-Width/2,workArea.Right-Width));
        Top=Math.Max(workArea.Top,Math.Min(centerY-Height/2,workArea.Bottom-Height));
        ResizeMode=ResizeMode.CanResize;
        stage.Visibility=full.Visibility=Visibility.Visible;
        if (canSendText) textButton.Visibility=Visibility.Visible;
    }

    private void Status(DesktopRegion region,double? fps) =>
        stream.Text=region.Width.ToString(CultureInfo.InvariantCulture)+" × "+region.Height.ToString(CultureInfo.InvariantCulture)+
            (fps is { } rate ? $" · {rate:F0} FPS" : control ? " · 点击画面后操作" : " · 直连共享");

    private void CloseTextPanel()
    {
        textPanel.Visibility=Visibility.Collapsed;
        stage.Focus();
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
        if (e.Key == Key.F11 && full.IsVisible)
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
        Key key=e.Key switch { Key.System=>e.SystemKey,Key.ImeProcessed=>e.ImeProcessedKey,_=>e.Key };
        int vk=KeyInterop.VirtualKeyFromKey(key);
        if (vk is <= 0 or > 254) return;
        if (down) keys.Add(vk);
        else if (!keys.Remove(vk)) return;
        send(new(down ? DesktopInputKind.KeyDown : DesktopInputKind.KeyUp,Detail:vk));
        e.Handled=true;
    }

    private void FlushPosition()
    {
        if (move is not { } position) return;
        move=null;
        lastMove=Stopwatch.GetTimestamp();
        send(position);
    }

    private void Release()
    {
        bool release=pressed.Count!=0 || keys.Count!=0;
        move=null;
        pressed.Clear();
        keys.Clear();
        if (Mouse.Captured==stage) stage.ReleaseMouseCapture();
        if (control && release) send(new(DesktopInputKind.ReleaseAll));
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
