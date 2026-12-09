using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Controls.Primitives;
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
    private readonly MenuItem full, close, textAction, fileAction, clipboardAction, monitorAction;
    private readonly TextBlock? appStatus;
    private readonly Border? appCover;
    private readonly TextBlock stats = new(), filesState = new() { TextWrapping=TextWrapping.Wrap };
    private readonly StackPanel monitor = new() { Orientation=Orientation.Horizontal };
    private readonly TextBlock signalDetails = new() { LineHeight=19 };
    private readonly StackPanel signal = new() { Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Background=Brushes.Transparent };
    private readonly Border[] signalBars = new Border[4];
    private static readonly Brush[] SignalColors=
    [
        SignalBrush(0xA4,0xB1,0xC3), // 未测得
        SignalBrush(0xFB,0x71,0x85), // 红
        SignalBrush(0xFB,0x92,0x3C), // 橙
        SignalBrush(0xFA,0xCC,0x15), // 黄
        SignalBrush(0x4A,0xDE,0x80)  // 绿
    ];
    private readonly Border fileDock;
    private readonly Border fullscreenChrome;
    private readonly Button fileUp, takeFile;
    private readonly ListBox targetFiles = new() { BorderThickness=new(0) };
    private readonly Action<string> listFiles, getFile;
    private readonly Action<bool> syncClipboard;
    private string folder="", pending="正在联系对方电脑…";
    private double? measuredFps;
    private bool clipboardAvailable, clipboardOn, workspaceAvailable, monitorVisible=true;
    private readonly TextBox textInput = new() { MaxLength=DesktopText.MaxCharacters, FontSize=16, MinWidth=100 };
    private readonly DockPanel textPanel = new() { Margin=new(12,0,12,59),Visibility=Visibility.Collapsed,
        VerticalAlignment=VerticalAlignment.Bottom,HorizontalAlignment=HorizontalAlignment.Left,MaxWidth=535 };
    private readonly TextBlock textHint = new() { TextWrapping=TextWrapping.Wrap };
    private long lastMove, lastFrame, sampleStarted;
    private int sampleCount;
    private DesktopPixels activeFormat;
    private readonly Action<DesktopInput> send;
    private readonly DispatcherTimer moves,activity;
    private readonly HashSet<int> pressed = [], keys = [];
    private DesktopKeyboardCapture? keyboard;
    private DesktopDisplayPower? displayPower;
    internal bool? DisplayAwake { get; private set; }=true;
    internal event Action<bool>? DisplayPowerChanged;
    private readonly Button resumeInput=new()
    {
        Content="恢复键鼠控制",Visibility=Visibility.Collapsed,
        HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center
    };
    private bool inputPaused;
    internal bool CanForwardInput=>control && DisplayAwake==true && !inputPaused;
    private DesktopInput? move;
    private WriteableBitmap? bitmap;
    private bool control, canSendText, fullscreen, remotePointerVisible;
    private ushort cursorX,cursorY;
    private WindowState prior;
    private Rect priorBounds;
    private readonly System.Windows.Shapes.Path arrow;

    internal DesktopViewer(string device, Action<DesktopInput> send, Func<string,bool> sendText, Action stop,
        Action<string> listFiles,Action<string> getFile,Action<bool> syncClipboard,
        (string Title,string Id,ImageSource Icon)? app=null)
    {
        this.send = send;
        this.listFiles=listFiles;
        this.getFile=getFile;
        this.syncClipboard=syncClipboard;
        Title = app is { } remote ? remote.Title+" · 远程应用" : "远程桌面 · " + device;
        Width = 360;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanMinimize;
        ShowInTaskbar = true;
        if (app is { } taskbar) RemoteDesktopTaskbar.Separate(this,taskbar.Id,taskbar.Icon);
        else RemoteDesktopTaskbar.Separate(this);
        PopupWindow.ApplyChrome(this);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty,"Panel");
        SetResourceReference(ForegroundProperty,"Ink");
        SetResourceReference(FontFamilyProperty,"BodyFont");

        var root = new DockPanel();
        root.SetResourceReference(Panel.BackgroundProperty,"Panel");
        var menu = new ContextMenu { Placement=PlacementMode.Top,VerticalOffset=-6 };
        AutomationProperties.SetName(menu,"远程桌面设置");
        fileAction = MenuAction(menu,"显示目标文件","folder",()=>
        {
            var show=fileDock!.Visibility!=Visibility.Visible;
            SetFileDock(show);
        },initiallyVisible:false);
        clipboardAction = MenuAction(menu,"暂停剪贴板同步","clipboard",()=>
        {
            clipboardOn=!clipboardOn;
            syncClipboard(clipboardOn);
            UpdateClipboardAction();
        },initiallyVisible:false);
        textAction = MenuAction(menu,"输入文字…","clipboard",()=>
        {
            if (textPanel.Visibility==Visibility.Visible) { CloseTextPanel(); return; }
            textHint.Text="用本机输入法打字，再发送到对方当前的输入框。";
            textPanel.Visibility=Visibility.Visible;
            textInput.Focus();
        },initiallyVisible:false);
        full = MenuAction(menu,"全屏","maximize",ToggleFullscreen,initiallyVisible:false);
        full.InputGestureText="F11";
        MenuAction(menu,"最小化","minimize",()=>WindowState=WindowState.Minimized);
        monitorAction=MenuAction(menu,"隐藏监控数据","devices",()=>
        {
            monitorVisible=!monitorVisible;
            monitor.Visibility=monitorVisible ? Visibility.Visible : Visibility.Collapsed;
            monitorAction!.Header=monitorVisible ? "隐藏监控数据" : "显示监控数据";
        },initiallyVisible:false);
        menu.Items.Add(new Separator());
        close=MenuAction(menu,"取消请求","close",stop);
        var more = new Button { Content="⋯",FontSize=20,FontWeight=FontWeights.SemiBold,
            Foreground=Brushes.WhiteSmoke,Background=Brushes.Transparent,BorderBrush=Brushes.Transparent,
            Width=36,Padding=new(0),ToolTip="远程桌面设置",ContextMenu=menu };
        AutomationProperties.SetName(more,"远程桌面设置");
        more.Click+=(_,_)=> { menu.PlacementTarget=more; menu.IsOpen=true; };

        arrow = new System.Windows.Shapes.Path { Data = CursorShape, Stroke = Brushes.Black, Fill = Brushes.White,
            StrokeThickness = 1.25, Visibility = Visibility.Collapsed };
        pointerLayer.Children.Add(arrow);
        video.Children.Add(image);
        video.Children.Add(pointerLayer);
        stage.Child = video;
        var composer=new StackPanel { MinWidth=230 };
        var composerCard=new Border { Child=composer };
        composerCard.SetResourceReference(StyleProperty,"Card");
        textPanel.Children.Add(composerCard);
        textHint.SetResourceReference(StyleProperty,"Low");
        textHint.Margin=new(0,0,0,6);
        composer.Children.Add(textHint);
        var row=new DockPanel();
        composer.Children.Add(row);
        var sendButton=new Button { Content="发送文字",Margin=new(7,0,0,0),IsEnabled=false };
        sendButton.SetResourceReference(StyleProperty,"Primary");
        sendButton.Click+=(_,_) =>
        {
            if (!CanForwardInput) { textHint.Text="键鼠已暂停。请先在画面中点「恢复键鼠控制」。"; return; }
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
        // Keep the HUD and local text input usable beside the files pane in a narrow window.
        root.SizeChanged+=(_,e)=>fileDock.MaxWidth=Math.Max(0,e.NewSize.Width-260);

        var viewport=new Grid();
        viewport.Children.Add(stage);
        stats.Foreground=Brushes.WhiteSmoke;
        stats.FontSize=12;
        stats.FontWeight=FontWeights.SemiBold;
        stats.VerticalAlignment=VerticalAlignment.Center;
        stats.Margin=new(7,0,7,0);
        AutomationProperties.SetName(stats,"远程桌面监控");
        for (int i=0;i<signalBars.Length;i++)
        {
            var bar=new Border { Width=3,Height=4+i*3,Margin=new(0,0,2,0),
                VerticalAlignment=VerticalAlignment.Bottom,CornerRadius=new(1) };
            signalBars[i]=bar;
            signal.Children.Add(bar);
        }
        signal.Visibility=Visibility.Collapsed;
        signal.Margin=new(8,0,1,0);
        signal.ToolTip=signalDetails;
        monitor.Children.Add(signal);
        monitor.Children.Add(stats);
        var hudRow=new StackPanel { Orientation=Orientation.Horizontal };
        hudRow.Children.Add(monitor);
        hudRow.Children.Add(more);
        var hud=new Border { Child=hudRow,Background=new SolidColorBrush(Color.FromArgb(230,18,25,38)),
            CornerRadius=new(9),Margin=new(12),HorizontalAlignment=HorizontalAlignment.Left,
            VerticalAlignment=VerticalAlignment.Bottom };
        viewport.Children.Add(textPanel);
        if (app is not null)
        {
            appStatus=new TextBlock { Text="正在接收应用画面…",FontSize=14,TextWrapping=TextWrapping.Wrap,
                Margin=new(14,10,14,10),Foreground=Brushes.WhiteSmoke };
            AutomationProperties.SetLiveSetting(appStatus,AutomationLiveSetting.Polite);
            appCover=new Border { Child=appStatus,CornerRadius=new(7),Background=hud.Background,
                Margin=new(14),HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center };
            viewport.Children.Add(appCover);
        }
        else viewport.Children.Add(hud);
        resumeInput.SetResourceReference(StyleProperty,"Primary");
        resumeInput.Click+=(_,_) =>
        {
            if (!resumeInput.IsVisible || DisplayAwake!=true) return;
            inputPaused=false;
            UpdateInputResume();
            stage.Focus();
        };
        viewport.Children.Add(resumeInput);
        root.Children.Add(viewport);
        UpdateLink(default);
        RenderHud();
        var minimizeFullscreen=FullscreenButton("minimize","最小化");
        minimizeFullscreen.Command=SystemCommands.MinimizeWindowCommand;
        var exitFullscreen=FullscreenButton("maximize","退出全屏","退出全屏（Esc）");
        exitFullscreen.Click+=(_,_) =>
        {
            ToggleFullscreen();
            more.Focus();
        };
        var closeFullscreen=FullscreenButton("close","关闭远程桌面");
        closeFullscreen.Command=SystemCommands.CloseWindowCommand;
        fullscreenChrome=new Border
        {
            Child=new StackPanel { Orientation=Orientation.Horizontal,Children={minimizeFullscreen,exitFullscreen,closeFullscreen} },
            Background=hud.Background,CornerRadius=hud.CornerRadius,Padding=new(2),Margin=new(10),
            HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top,
            Visibility=Visibility.Collapsed
        };
        Content = new Grid { Children={root,fullscreenChrome} };
        AutomationProperties.SetName(stage,app is null ? "远程屏幕" : "远程应用画面");
        RenderOptions.SetBitmapScalingMode(image,BitmapScalingMode.HighQuality);

        moves = new DispatcherTimer(DispatcherPriority.Input,Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        moves.Tick += (_,_) => FlushPosition();
        activity=new(DispatcherPriority.Background,Dispatcher) {Interval=TimeSpan.FromMilliseconds(400)};
        activity.Tick+=(_,_) =>
        {
            if (lastFrame==0 || Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds<1200 || bitmap is null) return;
            lastFrame=0;
            measuredFps=null;
            RenderHud();
        };
        stage.MouseMove += (_,e) =>
        {
            Pointer();
            if (!CanForwardInput || !IsActive || !stage.IsKeyboardFocused || !Point(e,out ushort x,out ushort y)) return;
            move=new(DesktopInputKind.Move,x,y);
            if (Stopwatch.GetElapsedTime(lastMove).TotalMilliseconds>=8) FlushPosition();
        };
        stage.MouseEnter += (_,_) => Pointer();
        stage.MouseLeave += (_,_) => { if (Mouse.Captured != stage) move=null; Pointer(); };
        stage.PreviewMouseDown += (_,e) => Button(e,true);
        stage.PreviewMouseUp += (_,e) => Button(e,false);
        stage.PreviewMouseWheel += (_,e) =>
        {
            if (!CanForwardInput || !IsActive || !stage.IsKeyboardFocused || !Point(e,out ushort x,out ushort y)) return;
            move = null;
            send(new(DesktopInputKind.Wheel,x,y,Math.Clamp(e.Delta,-1200,1200)));
            e.Handled = true;
        };
        stage.LostMouseCapture += (_,_) => { if (pressed.Count != 0) Release(); };
        stage.GotKeyboardFocus += (_,_) =>
        {
            if (!control || bitmap is null) return;
            keyboard ??= new(Dispatcher,new WindowInteropHelper(this).Handle,HasRemoteKeyboardFocus,
                vk=>vk==0x7a || (vk==0x1b && (fullscreen || textPanel.IsVisible)),SendKey);
            stage.ToolTip=keyboard.TryInstall() ? null : "未能接管 Windows 快捷键。请切换焦点后重试。";
        };
        stage.LostKeyboardFocus += (_,_) => Release();
        stage.SizeChanged += (_,_) => Pointer();
        PreviewKeyDown += (_,e) => KeyEvent(e,true);
        PreviewKeyUp += (_,e) => KeyEvent(e,false);
        Deactivated += (_,_) => Release();
        StateChanged += (_,_) => { if (WindowState==WindowState.Normal && bitmap is not null) OpenStage(); };
        Closed += (_,_) => { displayPower?.Dispose(); keyboard?.Dispose(); moves.Stop(); activity.Stop(); Release(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd=new WindowInteropHelper(this).Handle;
        displayPower=new DesktopDisplayPower(HwndSource.FromHwnd(hwnd),OnDisplayPowerChanged);
        if (!displayPower.Registered) DisplayAwake=null;
    }

    private void OnDisplayPowerChanged(bool awake)
    {
        if (DisplayAwake==awake) return;
        DisplayAwake=awake;
        if (!awake)
        {
            inputPaused=true; // The local wake click or key must never rearm remote input.
            Release();
        }
        UpdateInputResume();
        RenderHud();
        DisplayPowerChanged?.Invoke(awake);
    }

    private void UpdateInputResume() =>
        resumeInput.Visibility=control && inputPaused && DisplayAwake==true && stage.Visibility==Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) RemoteDesktopTaskbar.Clear(this);
    }

    internal void WaitingForPeer(bool received)
    {
        pending=received ? "对方已收到 · 等待回应…" : "请求已发送 · 等待回应…";
        RenderHud();
    }

    internal void Accepted(bool canControl,bool textSupported)
    {
        control = canControl;
        canSendText = canControl && textSupported;
        pending="正在接收画面…";
        close.Header="结束会话";
        UpdateInputResume();
        RenderHud();
        if (canControl) moves.Start();
        activity.Start();
    }

    internal void AppPaused()
    {
        if (appCover is null || appStatus is null) return;
        image.Opacity=0;
        appStatus.Text="目标窗口暂不可见，恢复后将继续播放。";
        appCover.Visibility=Visibility.Visible;
    }

    internal void ShowFrame(DesktopRegion region, byte[] pixels,DesktopPixels format=DesktopPixels.Jpeg)
    {
        if (region.Full) activeFormat=format;
        if (bitmap is null || bitmap.PixelWidth != region.Width || bitmap.PixelHeight != region.Height)
        {
            bitmap = new(region.Width,region.Height,96,96,PixelFormats.Bgr32,null);
            image.Source = bitmap;
            if (WindowState!=WindowState.Minimized) OpenStage();

        }
        bitmap.WritePixels(new Int32Rect(region.X,region.Y,region.RegionWidth,region.RegionHeight),pixels,region.RegionWidth*4,0);
        FrameDrawn();
    }

    internal unsafe void ShowScroll(DesktopScroll update)
    {
        var target=update.Target;
        if (bitmap is null || bitmap.PixelWidth!=target.Width || bitmap.PixelHeight!=target.Height)
            throw new IOException("没有可复用的远程桌面画面。");
        bitmap.Lock();
        try
        {
            int stride=bitmap.BackBufferStride;
            update.Apply(new Span<byte>((void*)bitmap.BackBuffer,stride*target.Height),stride);
            Mark(target);
            foreach (var patch in update.Patches) Mark(patch.Region);
        }
        finally { bitmap.Unlock(); }
        FrameDrawn();
        void Mark(DesktopRegion rect)=>bitmap.AddDirtyRect(new(rect.X,rect.Y,rect.RegionWidth,rect.RegionHeight));
    }

    private void FrameDrawn()
    {
        long now=Stopwatch.GetTimestamp();
        if (lastFrame==0 || Stopwatch.GetElapsedTime(lastFrame,now).TotalMilliseconds>500)
        { sampleStarted=now; sampleCount=0; UpdateFrameRate(null); }
        else if (++sampleCount>=4 && Stopwatch.GetElapsedTime(sampleStarted,now).TotalMilliseconds>=750)
        {
            UpdateFrameRate(sampleCount/Stopwatch.GetElapsedTime(sampleStarted,now).TotalSeconds);
            sampleStarted=now;
            sampleCount=0;
        }
        lastFrame=now;
        if (appCover is not null)
        {
            image.Opacity=1;
            appCover.Visibility=Visibility.Collapsed;
        }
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
        ClearValue(StyleProperty);
        // Use the actual Windows caption and resize frame so the shell can Snap the viewer.
        WindowStyle=WindowStyle.SingleBorderWindow;
        MinWidth=Math.Min(440,workArea.Width);
        MinHeight=Math.Min(280,workArea.Height);
        if (appStatus is not null && bitmap is { } captured)
        {
            SizeToContent=SizeToContent.Manual;
            var dpi=VisualTreeHelper.GetDpi(this);
            double w=captured.PixelWidth/dpi.DpiScaleX,h=captured.PixelHeight/dpi.DpiScaleY;
            double scale=Math.Min(1,Math.Min((workArea.Width*.92-16)/w,(workArea.Height*.9-40)/h));
            Width=Math.Clamp(w*scale+16,MinWidth,workArea.Width);
            Height=Math.Clamp(h*scale+40,MinHeight,workArea.Height);
        }
        else
        {
            Width=Math.Min(1080,workArea.Width);
            Height=Math.Min(720,workArea.Height);
        }
        SizeToContent=SizeToContent.Manual;
        Left=Math.Max(workArea.Left,Math.Min(centerX-Width/2,workArea.Right-Width));
        Top=Math.Max(workArea.Top,Math.Min(centerY-Height/2,workArea.Bottom-Height));
        ResizeMode=ResizeMode.CanResize;
        stage.Visibility=full.Visibility=monitorAction.Visibility=Visibility.Visible;
        UpdateInputResume();
        signal.Visibility=Visibility.Visible;
        fileAction.Visibility=workspaceAvailable ? Visibility.Visible : Visibility.Collapsed;
        clipboardAction.Visibility=clipboardAvailable ? Visibility.Visible : Visibility.Collapsed;
        if (workspaceAvailable && Width>=880 && fileDock.Visibility!=Visibility.Visible)
        {
            SetFileDock(true);
        }
        if (canSendText) textAction.Visibility=Visibility.Visible;
    }

    private static MenuItem MenuAction(ContextMenu menu,string name,string icon,Action action,bool initiallyVisible=true)
    {
        var item=new MenuItem { Header=name,Icon=new Glyph { Kind=icon,Width=16,Height=16 },
            Visibility=initiallyVisible ? Visibility.Visible : Visibility.Collapsed };
        item.SetResourceReference(Control.ForegroundProperty,"Ink");
        item.Click+=(_,_)=>action();
        menu.Items.Add(item);
        return item;
    }

    private static Button FullscreenButton(string icon,string name,string? tooltip=null)
    {
        var button=new Button
        {
            Content=new Glyph { Kind=icon,Width=14,Height=14 },Width=34,Height=30,MinHeight=0,Padding=new(0),
            HorizontalContentAlignment=HorizontalAlignment.Center,Foreground=Brushes.WhiteSmoke,
            Background=Brushes.Transparent,BorderBrush=Brushes.Transparent,ToolTip=tooltip ?? name
        };
        AutomationProperties.SetName(button,name);
        return button;
    }

    private void UpdateFrameRate(double? fps)
    {
        measuredFps=fps;
        RenderHud();
    }

    internal void UpdateLink(DesktopLinkQuality link)
    {
        int bars=link.Bars;
        string state=bars switch { 4=>"稳定",3=>"一般",2=>"不稳",1=>"较差",_=>"暂无数据" };
        string title=$"网络质量：{state}（{bars} 格）";
        string timing=$"往返延迟：{Millis(link.LatencyMs)}　抖动：{Millis(link.JitterMs)}";
        string timeouts=link.ProbeCount>0 ? $"{link.TimeoutCount}/{link.ProbeCount}" : "—";
        string queue=$"发送排队（近 3 秒采样峰值）：本机 {Size(link.ViewerQueueBytes)} · 对方 {Size(link.HostQueueBytes)}";
        signalDetails.Text=$"{title}\n{timing}\n探测超时（近 8 秒）：{timeouts}\n{queue}";
        AutomationProperties.SetName(signal,$"{title}，{timing}，探测超时：{timeouts}，{queue}");
        for (int i=0;i<signalBars.Length;i++)
        {
            bool lit=i<bars;
            signalBars[i].Background=SignalColors[lit ? bars : 0];
            signalBars[i].Opacity=lit ? 1 : .34;
        }

        static string Millis(double? value) => value is { } ms ? $"{ms:F0} ms" : "—";
        static string Size(int? value) => value is { } bytes ? $"{bytes/1024d:F0} KiB" : "—";
    }

    private static Brush SignalBrush(byte red,byte green,byte blue)
    {
        var brush=new SolidColorBrush(Color.FromRgb(red,green,blue));
        brush.Freeze();
        return brush;
    }

    private void RenderHud()
    {
        if (control && DisplayAwake is null)
        {
            stats.Text="无法检测本机显示状态 · 键鼠已暂停";
            return;
        }
        if (bitmap is null)
        {
            stats.Text=pending;
            return;
        }
        var parts=new List<string>{ $"{bitmap.PixelWidth} × {bitmap.PixelHeight}" };
        if (activeFormat==DesktopPixels.Av1) parts.Add("AV1");
        else if (activeFormat==DesktopPixels.H264) parts.Add("H.264");
        else if (activeFormat==DesktopPixels.Hevc) parts.Add("H.265");
        if (measuredFps is { } fps) parts.Add($"{fps:F0} FPS");
        stats.Text=string.Join("  ·  ",parts);
    }

    internal void Features(bool clipboard,bool workspace)
    {
        clipboardAvailable=clipboardOn=clipboard;
        workspaceAvailable=workspace;
        bool displaying=stage.Visibility==Visibility.Visible;
        clipboardAction.Visibility=displaying && clipboard ? Visibility.Visible : Visibility.Collapsed;
        fileAction.Visibility=displaying && workspace ? Visibility.Visible : Visibility.Collapsed;
        UpdateClipboardAction();
        if (displaying && workspace && Math.Max(ActualWidth,Width)>=880) SetFileDock(true);
    }

    private void SetFileDock(bool show)
    {
        fileDock.Visibility=show ? Visibility.Visible : Visibility.Collapsed;
        fileAction.Header=show ? "隐藏目标文件" : "显示目标文件";
        if (show) Navigate(folder);
    }

    private void UpdateClipboardAction() =>
        clipboardAction.Header=clipboardOn ? "暂停剪贴板同步" : "恢复剪贴板同步";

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
        bool local = CanForwardInput && bounds.Contains(Mouse.GetPosition(stage));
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
        if (!CanForwardInput || !Point(e,out ushort x,out ushort y)) return;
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
        if (e.Key == Key.Escape && textPanel.Visibility==Visibility.Visible)
        {
            if (down && !e.IsRepeat) CloseTextPanel();
            e.Handled=true;
            return;
        }
        if (e.Key == Key.F11 && full.Visibility==Visibility.Visible)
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
        // The native route owns key transitions when available. In the fallback leave Win
        // local instead of letting the Start menu react on both computers.
        if (keyboard is { Installed:true } || !HasRemoteKeyboardFocus()) return;
        Key key=e.Key switch { Key.System=>e.SystemKey,Key.ImeProcessed=>e.ImeProcessedKey,_=>e.Key };
        int vk=KeyInterop.VirtualKeyFromKey(key);
        if (vk is <=0 or >254 or 0x5b or 0x5c || down && e.IsRepeat && !keys.Contains(vk)) return;
        SendKey(vk,down);
        e.Handled=true;
    }

    private bool HasRemoteKeyboardFocus() => CanForwardInput && IsActive && stage.IsKeyboardFocused && bitmap is not null;

    private void SendKey(int vk,bool down)
    {
        if (!CanForwardInput) return;
        if (down) keys.Add(vk);
        else if (!keys.Remove(vk)) return;
        send(new(down ? DesktopInputKind.KeyDown : DesktopInputKind.KeyUp,Detail:vk));
    }

    private void FlushPosition()
    {
        if (move is not { } position) return;
        move=null;
        if (!CanForwardInput) return;
        lastMove=Stopwatch.GetTimestamp();
        send(position);
    }

    private void Release()
    {
        keyboard?.Reset();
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
            priorBounds=prior==WindowState.Normal ? new(Left,Top,ActualWidth,ActualHeight) : RestoreBounds;
            WindowState=WindowState.Normal;
            WindowStyle=WindowStyle.None;
            ResizeMode=ResizeMode.NoResize;
            WindowState=WindowState.Maximized;
        }
        else
        {
            WindowState=WindowState.Normal;
            WindowStyle=WindowStyle.SingleBorderWindow;
            ResizeMode=ResizeMode.CanResize;
            if (!priorBounds.IsEmpty)
            {
                Left=priorBounds.Left; Top=priorBounds.Top;
                Width=priorBounds.Width; Height=priorBounds.Height;
            }
            WindowState=prior;
        }
        fullscreen=!fullscreen;
        fullscreenChrome.Visibility=fullscreen ? Visibility.Visible : Visibility.Collapsed;
        // Leave room for the overlaid controls even when the file pane is open.
        fileDock.Padding=fullscreen ? new(0,36,0,0) : new(0);
        full.Header=fullscreen ? "退出全屏" : "全屏";
        if (control) stage.Focus();
    }
}
