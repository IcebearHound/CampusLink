using System.ComponentModel;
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
    private readonly MenuItem full, close, textAction, fileAction, clipboardAction;
    private readonly MenuItem? transferAction;
    private readonly MenuItem? appAction;
    private readonly DesktopHud hud=new();
    private readonly StackPanel lockPanel=new() { Margin=new(18,12,18,4),Visibility=Visibility.Collapsed };
    private readonly TextBlock? appStatus;
    private readonly Border? appCover;
    private readonly Button? showDesktop,restoreApp;
    private AppPause? appPause;
    private readonly bool isApp;
    internal bool AppIsPaused => appPause is not null;
    private readonly Border desktopCover;
    private bool hostPaused, tiled;
    private readonly TextBlock filesState = new() { TextWrapping=TextWrapping.Wrap };
    private readonly Border fileDock;
    private readonly Border fullscreenChrome;
    private readonly Button fileUp, takeFile;
    private readonly ListBox targetFiles = new() { BorderThickness=new(0) };
    private readonly Action<string> listFiles, getFile;
    private readonly Action<bool> syncClipboard;
    private string folder="", pending="正在联系对方电脑…";
    private double? measuredFps;
    private bool clipboardAvailable, clipboardOn, workspaceAvailable;
    private readonly TextBox textInput = new() { MaxLength=DesktopText.MaxCharacters, FontSize=16, MinWidth=100 };
    private readonly DockPanel textPanel = new() { Margin=new(12,0,12,59),Visibility=Visibility.Collapsed,
        VerticalAlignment=VerticalAlignment.Bottom,HorizontalAlignment=HorizontalAlignment.Left,MaxWidth=535 };
    private readonly TextBlock textHint = new() { TextWrapping=TextWrapping.Wrap };
    private long lastMove, lastFrame, sampleStarted;
    private int sampleCount;
    private DesktopPixels activeFormat;
    private readonly Action<DesktopInput> send;
    private readonly Action? focusApp;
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
    internal bool CanForwardInput=>control && DisplayAwake==true && !inputPaused && !hostPaused;
    private DesktopInput? move;
    private WriteableBitmap? bitmap;
    private bool control, canSendText, fullscreen, remotePointerVisible;
    private ushort cursorX,cursorY;
    private WindowState prior;
    private Rect priorBounds;
    private readonly System.Windows.Shapes.Path arrow;

    internal DesktopViewer(string device, Action<DesktopInput> send, Func<string,bool> sendText, Action stop,
        Action<string> listFiles,Action<string> getFile,Action<bool> syncClipboard,
        (string Title,string Id,ImageSource Icon)? app=null,bool streaming=false,Action? openApps=null,Action? focusApp=null,
        RemoteDeviceShortcut? shortcut=null,Action<Window>? openTransfer=null,RemoteAppTaskbar? taskbar=null,
        bool reconnecting=false)
    {
        this.send = send;
        this.focusApp=focusApp;
        this.listFiles=listFiles;
        this.getFile=getFile;
        this.syncClipboard=syncClipboard;
        isApp=app is not null;
        Title = app is { } remote ? remote.Title+" · 远程应用" :
            (streaming ? "远程桌面 · " : "备用远程桌面 · ")+device;
        Width = streaming ? 416 : 360;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanMinimize;
        ShowInTaskbar = true;
        if (app is { } taskbarIdentity) RemoteDesktopTaskbar.Separate(this,taskbarIdentity.Id,taskbarIdentity.Icon,shortcut);
        else RemoteDesktopTaskbar.Separate(this,shortcut:shortcut);
        PopupWindow.ApplyChrome(this);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty,"Panel");
        SetResourceReference(ForegroundProperty,"Ink");
        SetResourceReference(FontFamilyProperty,"BodyFont");

        var root = new DockPanel();
        root.SetResourceReference(Panel.BackgroundProperty,"Panel");
        if (openTransfer is not null)
            transferAction=hud.Action("文件传输","transfer",()=>openTransfer(this),initiallyVisible:false);
        fileAction = hud.Action("显示目标文件","folder",()=>
        {
            var show=fileDock!.Visibility!=Visibility.Visible;
            SetFileDock(show);
        },initiallyVisible:false);
        clipboardAction = hud.Action("暂停剪贴板同步","clipboard",()=>
        {
            clipboardOn=!clipboardOn;
            syncClipboard(clipboardOn);
            UpdateClipboardAction();
        },initiallyVisible:false);
        textAction = hud.Action("输入文字…","clipboard",()=>
        {
            if (textPanel.Visibility==Visibility.Visible) { CloseTextPanel(); return; }
            textHint.Text="用本机输入法打字，再发送到对方当前的输入框。";
            textPanel.Visibility=Visibility.Visible;
            textInput.Focus();
        },initiallyVisible:false);
        full = hud.Action("全屏","maximize",ToggleFullscreen,initiallyVisible:false);
        full.InputGestureText="F11";
        hud.Action("最小化","minimize",()=>WindowState=WindowState.Minimized);
        hud.AddMonitorActions();
        if (openApps is not null) appAction=hud.Action("打开远程应用…","window",openApps,initiallyVisible:false);
        hud.Menu.Items.Add(new Separator());
        close=hud.Action(reconnecting ? "结束会话" : "取消请求","close",stop);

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

        if (taskbar is not null)
        {
            DockPanel.SetDock(taskbar,Dock.Bottom);
            root.Children.Add(taskbar);
        }
        var viewport=new Grid();
        if (streaming)
        {
            var progress=new ProgressBar { IsIndeterminate=true,Height=4,Margin=new(0,14,0,0) };
            progress.SetResourceReference(ForegroundProperty,"Accent");
            var cancel=new Button { Content=reconnecting ? "结束会话" : "取消",MinWidth=70,Padding=new(10,4,10,4) };
            cancel.Click+=(_,_)=>stop();
            DockPanel.SetDock(cancel,Dock.Right);
            var header=new DockPanel { Children={cancel,
                MainWindow.CardHeading(reconnecting ? "正在恢复远程桌面" : "正在连接远程桌面","monitor")} };
            lockPanel.Margin=new(0,12,0,0);
            var waiting=new StackPanel { Margin=new(18,16,18,61),Children={header,lockPanel,progress} };
            hud.Margin=new(18,0,18,14);
            viewport.Children.Add(waiting);
        }
        else
        {
            DockPanel.SetDock(lockPanel,Dock.Top);
            root.Children.Add(lockPanel);
        }
        viewport.Children.Add(stage);
        viewport.Children.Add(textPanel);
        if (app is not null)
        {
            appStatus=new TextBlock { Text="正在接收应用画面…",FontSize=14,TextWrapping=TextWrapping.Wrap,
                Margin=new(14,10,14,10),Foreground=Brushes.WhiteSmoke };
            AutomationProperties.SetLiveSetting(appStatus,AutomationLiveSetting.Polite);
            showDesktop=new Button { Content="查看远程桌面",Visibility=Visibility.Collapsed,Margin=new(0,0,0,8) };
            showDesktop.Click+=(_,_)=>activateDesktop?.Invoke();
            restoreApp=new Button { Content="恢复应用",Visibility=Visibility.Collapsed,Margin=new(14,0,14,10) };
            restoreApp.SetResourceReference(StyleProperty,"Primary");
            restoreApp.Click+=(_,_)=>RequestAppRestore();
            viewport.Background=stage.Background;
            viewport.MouseLeftButtonUp+=(_,e)=> { if (RequestAppRestore()) e.Handled=true; };
            appCover=new Border { Child=new StackPanel { Children={appStatus,showDesktop,restoreApp} },CornerRadius=new(7),Background=hud.Background,
                Margin=new(14),HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center };
            viewport.Children.Add(appCover);
        }
        else
        {
            viewport.Children.Add(hud);
            hud.Attach(viewport);
        }
        resumeInput.SetResourceReference(StyleProperty,"Primary");
        resumeInput.Click+=(_,_) =>
        {
            if (!resumeInput.IsVisible || DisplayAwake!=true) return;
            inputPaused=false;
            UpdateInputResume();
            stage.Focus();
        };
        viewport.Children.Add(resumeInput);
        desktopCover=new Border
        {
            Visibility=Visibility.Collapsed,CornerRadius=new(7),Background=hud.Background,Padding=new(14),
            HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,
            Child=new TextBlock { Text=SecureDesktopText,Foreground=Brushes.WhiteSmoke,TextWrapping=TextWrapping.Wrap }
        };
        viewport.Children.Add(desktopCover);
        root.Children.Add(viewport);
        RenderHud();
        fullscreenChrome=hud.FullscreenControls(()=>SystemCommands.MinimizeWindow(this),()=>
        {
            ToggleFullscreen();
            hud.More.Focus();
        },()=>SystemCommands.CloseWindow(this));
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
        resumeInput.Visibility=control && inputPaused && !AppIsPaused && DisplayAwake==true && stage.Visibility==Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) RemoteDesktopTaskbar.Clear(this);
    }

    internal void WaitingForPeer(bool received) =>
        SetPending(received ? "对方已收到 · 等待回应…" : "请求已发送 · 等待回应…");

    internal void SetPending(string status)
    {
        lockPanel.Visibility=Visibility.Collapsed;
        pending=status;
        RenderHud();
    }

    internal void WaitingForUnlock(int port,string? target,Action login)
    {
        SetPending("目标电脑已锁屏 · 等待解锁…");
        lockPanel.Children.Clear();
        var text=new TextBlock { TextWrapping=TextWrapping.Wrap,Text="对方在 1 分钟内解锁后，连接请求会自动继续。\n"+
            (target is not null ? $"Windows 登录地址：{target}" :
                port==0 ? "目标电脑未启用 Windows 远程桌面。" : "当前网络地址不支持 Windows 登录。") };
        lockPanel.Children.Add(text);
        if (target is not null)
        {
            var button=new Button { Content="使用 Windows 登录",HorizontalAlignment=HorizontalAlignment.Left,Margin=new(0,10,0,0) };
            button.SetResourceReference(StyleProperty,"Primary");
            button.Click+=(_,_)=>login();
            lockPanel.Children.Add(button);
        }
        lockPanel.Visibility=Visibility.Visible;
    }

    internal void UseNativeFrame()
    {
        ClearValue(StyleProperty);
        WindowStyle=WindowStyle.SingleBorderWindow;
        ResizeMode=ResizeMode.CanResize;
    }

    internal void Accepted(bool canControl,bool textSupported)
    {
        lockPanel.Visibility=Visibility.Collapsed;
        control = canControl;
        canSendText = canControl && textSupported;
        pending="正在接收画面…";
        close.Header="结束会话";
        if (transferAction is not null) transferAction.Visibility=Visibility.Visible;
        UpdateInputResume();
        RenderHud();
        if (canControl) moves.Start();
        activity.Start();
    }

    internal const string SecureDesktopText="Windows 正在显示受保护的系统界面，请在目标电脑上处理。返回桌面后会自动继续。";

    internal void DesktopPaused(bool paused)
    {
        if (paused) Release();
        hostPaused=paused;
        desktopCover.Visibility=paused ? Visibility.Visible : Visibility.Collapsed;
        image.Opacity=paused ? 0 : 1;
    }

    private Action? activateDesktop;

    internal void AppPaused(AppPause reason=AppPause.Hidden,Action? returnToDesktop=null)
    {
        if (appCover is null || appStatus is null) return;
        Release();
        hostPaused=true;
        appPause=reason;
        image.Opacity=0;
        Pointer();
        UpdateInputResume();
        appStatus.Text=reason switch
        {
            AppPause.SecureDesktop=>SecureDesktopText,
            AppPause.SystemPopup=>returnToDesktop is null ? "Windows 暂时无法捕获此系统弹窗，请在目标电脑上处理。"
                : "系统弹窗无法在应用窗口内显示，可到仍在连接的远程桌面处理。",
            AppPause.OutsideScreen=>"目标窗口已移出共享屏幕，返回后会自动继续。",
            AppPause.Minimized=>focusApp is null ? "目标应用已最小化，在对方电脑还原后会继续显示。" :
                "目标应用已最小化。单击任意黑屏区域即可恢复。",
            _=>"目标窗口暂不可见，恢复后将继续播放。"
        };
        if (restoreApp is not null)
            restoreApp.Visibility=reason==AppPause.Minimized && focusApp is not null ? Visibility.Visible : Visibility.Collapsed;
        if (showDesktop is not null)
        {
            activateDesktop=reason==AppPause.SystemPopup ? returnToDesktop : null;
            showDesktop.Visibility=activateDesktop is null ? Visibility.Collapsed : Visibility.Visible;
        }
        appCover.Visibility=Visibility.Visible;
    }

    private bool RequestAppRestore()
    {
        if (appPause!=AppPause.Minimized || focusApp is null || DisplayAwake!=true) return false;
        focusApp();
        appStatus!.Text="正在还原目标应用…";
        return true;
    }

    internal void TileApp(Rect bounds)
    {
        tiled=true;
        WindowStartupLocation=WindowStartupLocation.Manual;
        SizeToContent=SizeToContent.Manual;
        if (WindowState==WindowState.Maximized) WindowState=WindowState.Normal;
        MinWidth=Math.Min(240,bounds.Width);
        MinHeight=Math.Min(180,bounds.Height);
        Left=bounds.Left;
        Top=bounds.Top;
        Width=bounds.Width;
        Height=bounds.Height;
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
            if (hostPaused)
            {
                hostPaused=false;
                appPause=null;
                UpdateInputResume();
            }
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
        // Use the actual Windows caption and resize frame so the shell can Snap the viewer.
        UseNativeFrame();
        if (!tiled)
        {
            MinWidth=Math.Min(440,workArea.Width);
            MinHeight=Math.Min(280,workArea.Height);
        }
        if (!tiled && isApp && bitmap is { } captured)
        {
            SizeToContent=SizeToContent.Manual;
            var dpi=VisualTreeHelper.GetDpi(this);
            double w=captured.PixelWidth/dpi.DpiScaleX,h=captured.PixelHeight/dpi.DpiScaleY;
            double scale=Math.Min(1,Math.Min((workArea.Width*.92-16)/w,(workArea.Height*.9-40)/h));
            Width=Math.Clamp(w*scale+16,MinWidth,workArea.Width);
            Height=Math.Clamp(h*scale+40,MinHeight,workArea.Height);
        }
        else if (!tiled)
        {
            Width=Math.Min(1080,workArea.Width);
            Height=Math.Min(720,workArea.Height);
        }
        SizeToContent=SizeToContent.Manual;
        if (!tiled)
        {
            Left=Math.Max(workArea.Left,Math.Min(centerX-Width/2,workArea.Right-Width));
            Top=Math.Max(workArea.Top,Math.Min(centerY-Height/2,workArea.Bottom-Height));
        }
        stage.Visibility=full.Visibility=Visibility.Visible;
        UpdateInputResume();
        hud.ShowSignal();
        fileAction.Visibility=workspaceAvailable ? Visibility.Visible : Visibility.Collapsed;
        clipboardAction.Visibility=clipboardAvailable ? Visibility.Visible : Visibility.Collapsed;
        if (workspaceAvailable && Width>=880 && fileDock.Visibility!=Visibility.Visible)
        {
            SetFileDock(true);
        }
        if (canSendText) textAction.Visibility=Visibility.Visible;
        if (appAction is not null) appAction.Visibility=Visibility.Visible;
    }

    private void UpdateFrameRate(double? fps)
    {
        measuredFps=fps;
        RenderHud();
    }

    internal void UpdateLink(DesktopLinkQuality link) => hud.UpdateLink(link);

    private void RenderHud()
    {
        if (control && DisplayAwake is null)
        {
            hud.Text="无法检测本机显示状态 · 键鼠已暂停";
            return;
        }
        if (bitmap is null)
        {
            hud.Text=pending;
            return;
        }
        var parts=new List<string>{ $"{bitmap.PixelWidth} × {bitmap.PixelHeight}" };
        if (activeFormat==DesktopPixels.Av1) parts.Add("AV1");
        else if (activeFormat==DesktopPixels.H264) parts.Add("H.264");
        else if (activeFormat==DesktopPixels.Hevc) parts.Add("H.265");
        if (measuredFps is { } fps) parts.Add($"{fps:F0} FPS");
        hud.Text=string.Join("  ·  ",parts);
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
            focusApp?.Invoke();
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
