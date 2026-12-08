using System.Diagnostics;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.UI;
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
    private readonly TextBlock stats = new(), filesState = new() { TextWrapping=TextWrapping.Wrap };
    private readonly Border hud;
    private readonly Border fileDock;
    private readonly Button fileButton, fileUp, takeFile, clipboardButton, hudButton;
    private readonly ListBox targetFiles = new() { BorderThickness=new(0) };
    private readonly Action<string> listFiles, getFile;
    private readonly Action<bool> syncClipboard;
    private string folder="", route="正在连接";
    private double? measuredLatency, measuredFps;
    private long lastLatency;
    private bool clipboardOn, workspaceAvailable;
    private readonly TextBox textInput = new() { MaxLength=DesktopText.MaxCharacters, FontSize=16, MinWidth=190 };
    private readonly DockPanel textPanel = new() { Margin=new(14,0,14,9),Visibility=Visibility.Collapsed };
    private readonly TextBlock textHint = new() { TextWrapping=TextWrapping.Wrap };
    private long lastMove, lastFrame, sampleStarted;
    private int sampleCount;
    private DesktopPixels activeFormat;
    private readonly Action<DesktopInput> send;
    private readonly DispatcherTimer moves,activity;
    private readonly HashSet<int> pressed = [], keys = [];
    private DesktopInput? move;
    private WriteableBitmap? bitmap;
    private bool control, canSendText, fullscreen, remotePointerVisible;
    private ushort cursorX,cursorY;
    private WindowState prior;
    private Rect priorBounds;
    private WindowStyle priorStyle;
    private ResizeMode priorMode;
    private Size priorLimit;
    private readonly System.Windows.Shapes.Path arrow;

    internal DesktopViewer(Window main, string device, Action<DesktopInput> send, Func<string,bool> sendText, Action stop,
        Action<string> listFiles,Action<string> getFile,Action<bool> syncClipboard)
    {
        this.send = send;
        this.listFiles=listFiles;
        this.getFile=getFile;
        this.syncClipboard=syncClipboard;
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
        var bar = new StackPanel { Margin = new(14,10,14,8) };
        DockPanel.SetDock(bar,Dock.Top);
        root.Children.Add(bar);
        var buttons = new WrapPanel { Margin=new(0,7,0,0) };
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
        Glyph.SetIcon(textButton,"clipboard");
        Glyph.SetIcon(full,"maximize");
        hudButton=new Button { Content="HUD",Visibility=Visibility.Collapsed,Margin=new(0,0,7,0),ToolTip="显示或隐藏网络监控" };
        Glyph.SetIcon(hudButton,"devices");
        clipboardButton=new Button { Content="同步剪贴板",Margin=new(0,0,7,0),Visibility=Visibility.Collapsed };
        Glyph.SetIcon(clipboardButton,"clipboard");
        clipboardButton.Click+=(_,_)=>{ clipboardOn=!clipboardOn; syncClipboard(clipboardOn); UpdateClipboardButton(); };
        fileButton=new Button { Content="目标文件",Margin=new(0,0,7,0),Visibility=Visibility.Collapsed };
        Glyph.SetIcon(fileButton,"folder");
        fileButton.Click+=(_,_)=> {
            fileDock!.Visibility=fileDock.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (fileDock.Visibility==Visibility.Visible) Navigate(folder);
        };
        buttons.Children.Add(hudButton);
        buttons.Children.Add(clipboardButton);
        buttons.Children.Add(fileButton);
        buttons.Children.Add(textButton);
        buttons.Children.Add(full);
        close = new Button { Content = "取消请求" };
        close.Click += (_,_) => stop();
        buttons.Children.Add(close);
        var info = new StackPanel { VerticalAlignment=VerticalAlignment.Center, Margin=new(0,0,12,0) };
        label.Text = device+" · 等待同意";
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.FontWeight = FontWeights.SemiBold;
        label.FontSize = 17;
        stream.Text = "对方同意后才会开始共享";
        stream.ToolTip="FPS 是实际绘制的画面更新次数。静止画面不会重复发送；采集、网络和本机绘制都会影响更新率。";
        stream.SetResourceReference(StyleProperty,"Low");
        info.Children.Add(label);
        info.Children.Add(stream);
        bar.Children.Add(info);
        bar.Children.Add(buttons);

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
        var workspaceBar=new StackPanel { Margin=new(12) };
        workspaceBar.Children.Add(MainWindow.CardHeading("目标共享文件","folder"));
        filesState.SetResourceReference(StyleProperty,"Low");
        workspaceBar.Children.Add(filesState);
        var fileActions=new WrapPanel { Margin=new(0,8,0,8) };
        workspaceBar.Children.Add(fileActions);
        fileUp=new Button { Content="上一级",Margin=new(0,0,6,0) };
        fileUp.Click+=(_,_)=>Navigate(folder.LastIndexOf('/') is >=0 and var cut ? folder[..cut] : "");
        var fileRefresh=new Button { Content="刷新" };
        Glyph.SetIcon(fileUp,"arrow");
        Glyph.SetIcon(fileRefresh,"history");
        fileRefresh.Click+=(_,_)=>Navigate(folder);
        takeFile=new Button {Content="接收",IsEnabled=false,Margin=new(12,8,12,12),HorizontalContentAlignment=HorizontalAlignment.Center};
        takeFile.SetResourceReference(StyleProperty,"Primary");
        Glyph.SetIcon(takeFile,"download");
        takeFile.Click+=(_,_)=>OpenTarget(fetch:true);
        fileActions.Children.Add(fileUp);
        fileActions.Children.Add(fileRefresh);
        var column=new DockPanel();
        DockPanel.SetDock(takeFile,Dock.Bottom);
        column.Children.Add(takeFile);
        DockPanel.SetDock(workspaceBar,Dock.Top);
        column.Children.Add(workspaceBar);
        targetFiles.Margin=new(8,0,8,10);
        targetFiles.SetResourceReference(Control.BackgroundProperty,"Inset");
        targetFiles.SetResourceReference(Control.ForegroundProperty,"Ink");
        targetFiles.SetResourceReference(ItemsControl.ItemTemplateProperty,"RemoteWorkspaceEntry");
        AutomationProperties.SetName(targetFiles,"目标共享文件");
        targetFiles.SelectionChanged+=(_,_)=>takeFile.IsEnabled=targetFiles.SelectedItem is TargetRow {File.Size: not null};
        targetFiles.MouseDoubleClick+=(_,_)=>OpenTarget(fetch:false);
        targetFiles.KeyDown+=(_,e)=> { if (e.Key==Key.Enter) { OpenTarget(fetch:true); e.Handled=true; } };
        column.Children.Add(targetFiles);
        fileDock=new Border { Width=240,Child=column,Visibility=Visibility.Collapsed };
        fileDock.SetResourceReference(Border.BackgroundProperty,"Inset");
        DockPanel.SetDock(fileDock,Dock.Right);
        root.Children.Add(fileDock);

        var viewport=new Grid();
        viewport.Children.Add(stage);
        stats.Foreground=Brushes.WhiteSmoke;
        stats.FontSize=12;
        stats.FontWeight=FontWeights.SemiBold;
        AutomationProperties.SetName(stats,"远程桌面网络监控");
        hud=new Border { Child=stats,Visibility=Visibility.Collapsed, Background=new SolidColorBrush(Color.FromArgb(220,18,25,38)),
            CornerRadius=new(8),Padding=new(10,5,10,5),Margin=new(12),HorizontalAlignment=HorizontalAlignment.Left,
            VerticalAlignment=VerticalAlignment.Bottom,IsHitTestVisible=false };
        hud.ToolTip="RTT 为远程桌面消息往返时间。静止画面不会重复刷新。";
        hudButton.Click+=(_,_)=>hud.Visibility=hud.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        viewport.Children.Add(hud);
        root.Children.Add(viewport);
        RenderHud();
        Content = root;
        AutomationProperties.SetName(stage,"远程屏幕");
        RenderOptions.SetBitmapScalingMode(image,BitmapScalingMode.HighQuality);

        moves = new DispatcherTimer(DispatcherPriority.Input,Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        moves.Tick += (_,_) => FlushPosition();
        activity=new(DispatcherPriority.Background,Dispatcher) {Interval=TimeSpan.FromMilliseconds(400)};
        activity.Tick+=(_,_) =>
        {
            if (lastLatency!=0 && Stopwatch.GetElapsedTime(lastLatency).TotalSeconds>4)
            { lastLatency=0; measuredLatency=null; RenderHud(); }
            if (lastFrame==0 || Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds<1200 || bitmap is null) return;
            stream.Text="直连保持 · 画面静止";
            lastFrame=0;
            measuredFps=null;
            RenderHud();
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

    internal void ShowFrame(DesktopRegion region, byte[] pixels,DesktopPixels format=DesktopPixels.Jpeg)
    {
        if (region.Full) activeFormat=format;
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
        stage.Visibility=full.Visibility=hud.Visibility=hudButton.Visibility=Visibility.Visible;
        if (workspaceAvailable && Width>=880 && fileDock.Visibility!=Visibility.Visible)
        {
            fileDock.Visibility=Visibility.Visible;
            Navigate(folder);
        }
        if (canSendText) textButton.Visibility=Visibility.Visible;
    }

    private void Status(DesktopRegion region,double? fps)
    {
        stream.Text=control ? "点击画面后操作" : "仅观看 · 直连共享";
        measuredFps=fps;
        RenderHud();
    }

    internal void NetworkSample(string? address,double? milliseconds)
    {
        route=address is null ? "WebRTC 直连" : address+" 直连";
        measuredLatency=milliseconds;
        lastLatency=milliseconds.HasValue ? Stopwatch.GetTimestamp() : 0;
        RenderHud();
    }

    private void RenderHud()
    {
        var parts=new List<string>{ route };
        if (route!="正在连接") parts.Add(measuredLatency is { } ms ? $"RTT {ms:F0} ms" : "RTT —");
        if (bitmap is not null)
        {
            parts.Add($"{bitmap.PixelWidth} × {bitmap.PixelHeight}");
            if (activeFormat==DesktopPixels.Av1) parts.Add("AV1");
            else if (activeFormat==DesktopPixels.H264) parts.Add("H.264");
            if (measuredFps is { } fps) parts.Add($"{fps:F0} FPS");
        }
        stats.Text=string.Join("  ·  ",parts);
    }

    internal void Features(bool clipboard,bool workspace)
    {
        clipboardOn=clipboard;
        workspaceAvailable=workspace;
        clipboardButton.Visibility=clipboard ? Visibility.Visible : Visibility.Collapsed;
        fileButton.Visibility=workspace ? Visibility.Visible : Visibility.Collapsed;
        UpdateClipboardButton();
        if (workspace)
        {
            fileDock.Visibility=stage.Visibility==Visibility.Visible && Math.Max(ActualWidth,Width)>=880
                ? Visibility.Visible : Visibility.Collapsed;
            if (fileDock.Visibility==Visibility.Visible) Navigate("");
        }
    }

    private void UpdateClipboardButton()
    {
        clipboardButton.ToolTip=clipboardOn ? "暂停自动同步新复制的内容" : "恢复双向剪贴板同步";
        clipboardButton.Content=clipboardOn ? "剪贴板同步" : "恢复剪贴板";
    }

    private sealed record TargetRow(RemoteDesktop.RemoteFile File)
    {
        public string Title => File.Name;
        public string Icon => File.Size.HasValue ? "file" : "folder";
        public string Detail => File.Size is { } size ? FileSize.Format(size) : "";
    }

    private void Navigate(string next)
    {
        folder=next;
        targetFiles.ItemsSource=null;
        fileUp.IsEnabled=next.Length!=0;
        filesState.Text="正在读取目标文件夹…";
        listFiles(next);
    }

    private void OpenTarget(bool fetch)
    {
        if (targetFiles.SelectedItem is not TargetRow { File: var entry }) return;
        string path=folder.Length==0 ? entry.Name : folder+"/"+entry.Name;
        if (entry.Size is null) Navigate(path);
        else if (fetch)
        {
            getFile(path);
            filesState.Text="已请求接收「"+entry.Name+"」。进度见传输记录。";
        }
    }

    internal void ReceiveWorkspace(RemoteDesktop.RemoteListing listing)
    {
        if (!string.Equals(folder,listing.Folder,StringComparison.Ordinal)) return;
        targetFiles.ItemsSource=listing.Entries.Select(f=>new TargetRow(f)).ToArray();
        string path=folder.Length==0 ? "根目录" : folder;
        filesState.Text=listing.Error is not null ? "目标文件夹不可用，请刷新。" :
            path+(listing.More ? " · 仅显示前 "+listing.Entries.Length+" 项" : " · "+listing.Entries.Length+" 项");
    }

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
            priorStyle=WindowStyle; priorMode=ResizeMode;
            priorLimit=new(MaxWidth,MaxHeight);
            priorBounds=prior==WindowState.Normal ? new(Left,Top,ActualWidth,ActualHeight) : RestoreBounds;
            WindowState=WindowState.Normal;
            WindowStyle=WindowStyle.None;
            ResizeMode=ResizeMode.NoResize;
            MaxWidth=MaxHeight=double.PositiveInfinity;
            WindowState=WindowState.Maximized;
        }
        else
        {
            WindowState=WindowState.Normal;
            WindowStyle=priorStyle;
            ResizeMode=priorMode;
            MaxWidth=priorLimit.Width;
            MaxHeight=priorLimit.Height;
            if (!priorBounds.IsEmpty)
            {
                Left=priorBounds.Left; Top=priorBounds.Top;
                Width=priorBounds.Width; Height=priorBounds.Height;
            }
            WindowState=prior;
        }
        fullscreen=!fullscreen;
        full.Content=fullscreen ? "退出全屏" : "全屏";
        if (control) stage.Focus();
    }
}
