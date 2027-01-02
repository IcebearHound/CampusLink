using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace CampusLink.App;

// Moonlight owns decoding and normal input. Only an explicit, session-scoped
// administrator grant turns the click-through viewport into an input surface.
internal sealed partial class MoonlightViewer : Window
{
    private const int StyleIndex=-16, WindowChrome=0x00cf0000;
    private const int MaximizedStyle=0x01000000, PopupStyle=unchecked((int)0x80000000);
    private const int HudKey=0x53, ReleaseMouseKey=0x77; // F8
    private const string SettingsHint="远程桌面设置 · Ctrl+Alt+Shift+S 切换简略 / 详细 HUD";
    private readonly nint stream;
    private readonly DesktopHud hud=new(streaming:true);
    private readonly DispatcherTimer tracking;
    private readonly Action<bool> focusChanged;
    private readonly DesktopKeyboardCapture keys;
    private readonly ViewerPointerGuard pointerGuard=new();
    private readonly MenuItem full;
    private readonly MenuItem gameMouse;
    private readonly MenuItem downshift;
    private readonly MenuItem upshift;
    private readonly Border fullscreenControls;
    private readonly Border desktopCover;
    private readonly Border inputNotice;
    private readonly Border mouseHint;
    private readonly DispatcherTimer hintTimer=new() { Interval=TimeSpan.FromSeconds(6) };
    private DesktopDisplayPower? power;
    private WindowPlacement placement;
    private int originalStyle;
    private bool fullscreen, focused, streamForeground, closed;
    private bool minimized;
    internal event Action<bool>? MinimizedChanged;

    internal MoonlightViewer(nint stream,string title,bool clipboard,Action<bool> syncClipboard,
        Action<bool> focusChanged,Action stop,Action displayOff,Func<bool> getSystemShortcuts,Func<bool,bool> setSystemShortcuts,
        WindowState initialState=WindowState.Normal,
        ViewState? priorView=null,bool clipboardEnabled=true,Action? openApps=null,Action<Window>? openTransfer=null,
        bool initialGameMouse=false,RemoteDeviceShortcut? shortcut=null)
    {
        this.stream=stream;
        this.focusChanged=focusChanged;
        Title=title;
        Icon=WindowTaskbar.DesktopIcon;
        WindowStyle=WindowStyle.None;
        ResizeMode=ResizeMode.NoResize;
        WindowStartupLocation=WindowStartupLocation.Manual;
        ShowActivated=false;
        ShowInTaskbar=false;
        AllowsTransparency=true;
        Background=Brushes.Transparent;
        Width=Height=1;
        new WindowInteropHelper(this).Owner=stream;
        _=SetWindowText(stream,title);
        WindowTaskbar.BrandStream(stream,shortcut);
        EnsureWindowedFrame();
        if (priorView is { } prior && prior.Placement.Length!=0) _=SetWindowPlacement(stream,prior.Placement);
        else if (initialState==WindowState.Maximized) _=ShowWindow(stream,3); // SW_MAXIMIZE
        else if (initialState==WindowState.Minimized) MinimizeStream();
        hud.Text="已连接 · 等待画面…";
        hud.More.ToolTip=SettingsHint;
        UpdateMonitor(default,null);
        if (openTransfer is not null) hud.Action("文件传输","transfer",()=>openTransfer(this));
        if (clipboard)
        {
            bool enabled=clipboardEnabled;
            MenuItem item=null!;
            string Label()=>enabled ? "暂停剪贴板同步" : "恢复剪贴板同步";
            item=hud.Action(Label(),"clipboard",()=>
            {
                enabled=!enabled;
                syncClipboard(enabled);
                item.Header=Label();
            });
        }
        full=hud.Action("全屏","maximize",ToggleFullscreen);
        full.InputGestureText="F11";
        hud.Action("最小化","minimize",MinimizeStream);
        gameMouse=new MenuItem { Header="游戏鼠标（相对移动）",IsCheckable=true,IsChecked=initialGameMouse,
            InputGestureText="Ctrl+Alt+Shift+M",
            ToolTip="菜单切换会短暂重连，快捷键可即时切换。按 F8 释放鼠标，操作本机。" };
        gameMouse.SetResourceReference(Control.ForegroundProperty,"Ink");
        autoMouse.IsChecked=priorView?.AutoMouse ?? true;
        autoMouse.SetResourceReference(Control.ForegroundProperty,"Ink");
        autoMouse.Click+=(_,_)=>autoMousePaused=false;
        hud.Menu.Items.Add(autoMouse);
        hud.Menu.Items.Add(gameMouse);
        gameMouse.Click+=(_,_)=>autoMouse.IsChecked=false;
        hud.AddMonitorActions("Ctrl+Alt+Shift+S");
        if (priorView is { } saved) hud.State=saved.Hud;
        hud.ShowSignal();
        var shortcuts=new MenuItem { Header="转发系统快捷键",IsCheckable=true,IsChecked=getSystemShortcuts(),
            ToolTip="更改时，串流画面会短暂重连。" };
        shortcuts.SetResourceReference(Control.ForegroundProperty,"Ink");
        shortcuts.Click+=(_,_) =>
        {
            if (setSystemShortcuts(shortcuts.IsChecked)) return;
            shortcuts.IsChecked=getSystemShortcuts();
            PopupWindow.Notice("无法保存快捷键设置","仍使用原设置。请确认本机设置目录可写后重试。");
        };
        hud.Menu.Opened+=(_,_)=>shortcuts.IsChecked=getSystemShortcuts();
        hud.Menu.Items.Add(shortcuts);
        downshift=new MenuItem { Header="自动降档（会重连）",IsCheckable=true,IsChecked=priorView?.AllowDownshift ?? false,
            ToolTip="持续丢帧或卡顿时，重连画面以降低帧率或分辨率上限。关闭时仍会自动调节码率。" };
        downshift.SetResourceReference(Control.ForegroundProperty,"Ink");
        hud.Menu.Items.Add(downshift);
        upshift=new MenuItem { Header="自动升档（会重连）",IsCheckable=true,IsChecked=priorView?.AllowUpshift ?? false,
            ToolTip="网络恢复后，重连画面以提高帧率或分辨率上限。关闭时仍会在当前上限内自动提帧。" };
        upshift.SetResourceReference(Control.ForegroundProperty,"Ink");
        hud.Menu.Items.Add(upshift);
        if (openApps is not null) hud.Action("打开远程应用…","window",openApps);
        hud.Menu.Items.Add(new Separator());
        hud.Action("结束会话","close",stop);
        fullscreenControls=hud.FullscreenControls(MinimizeStream,RestoreCaption,()=>
        {
            if (PopupWindow.Confirm(this,"关闭远程桌面？",
                "远程桌面将关闭，你将返回 CampusLink 主界面。","关闭远程桌面")) stop();
            else ActivateStream();
        });
        desktopCover=new Border
        {
            Visibility=Visibility.Collapsed, CornerRadius=new(7), Background=hud.Background, Padding=new(14),
            HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Center,
            Child=new TextBlock { Text=DesktopViewer.SecureDesktopText,Foreground=Brushes.WhiteSmoke,TextWrapping=TextWrapping.Wrap }
        };
        inputNotice=new Border
        {
            Visibility=Visibility.Collapsed, CornerRadius=new(7), Background=hud.Background, Padding=new(12,9,12,9),
            Margin=new(16), MaxWidth=420, IsHitTestVisible=false,
            HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Top,
            Child=new TextBlock { Foreground=Brushes.WhiteSmoke,TextWrapping=TextWrapping.Wrap }
        };
        mouseHint=new Border
        {
            Visibility=Visibility.Collapsed,CornerRadius=new(7),Background=hud.Background,Padding=new(12,9,12,9),
            Margin=new(16,44,16,0),IsHitTestVisible=false,HorizontalAlignment=HorizontalAlignment.Center,
            VerticalAlignment=VerticalAlignment.Top,Child=new TextBlock
            {
                Foreground=Brushes.WhiteSmoke,TextWrapping=TextWrapping.Wrap
            }
        };
        hintTimer.Tick+=(_,_)=>ShowMouseHint(false);
        var viewport=new Grid { Children={adminSurface,hud,mouseHint,inputNotice,adminNotice,fullscreenControls,desktopCover} };
        AttachAdminInput(getSystemShortcuts);
        Content=viewport;
        hud.Attach(viewport,()=> { if (IsActive) ActivateStream(); });
        keys=new(Dispatcher,stream,()=>IsVisible,vk=>
            vk!=0x7a && (vk!=ReleaseMouseKey || !GameMouse) && (vk!=0x1b || !fullscreen || GameMouse) && !IsHudShortcut(vk),(vk,down)=>
        {
            if (!down) return;
            if (vk==ReleaseMouseKey) ReleaseGameMouse();
            else if (vk==HudKey) hud.ToggleDetails();
            else if (vk!=0x4f) ToggleFullscreen();
        }, allowRepeat:false);
        PreviewKeyDown+=(_,e)=>
        {
            if ((e.Key==Key.System ? e.SystemKey : e.Key)!=Key.S || !IsHudShortcut(HudKey)) return;
            if (!e.IsRepeat) hud.ToggleDetails();
            e.Handled=true;
        };
        tracking=new(DispatcherPriority.Input,Dispatcher) { Interval=TimeSpan.FromMilliseconds(60) };
        tracking.Tick+=(_,_)=>TrackWindow();
        SourceInitialized+=(_,_) =>
        {
            power=new(HwndSource.FromHwnd(new WindowInteropHelper(this).Handle),awake=> { if (!awake) displayOff(); });
            AlignOverlay();
        };
        Closed+=(_,_) =>
        {
            closed=true;
            pointerGuard.Track(stream,false,false);
            SetAdminInput(null,null);
            tracking.Stop();
            hintTimer.Stop();
            keys.Dispose();
            power?.Dispose();
            if (focused) focusChanged(false);
            // The owner may disappear on transport failure. The managed loop
            // distinguishes a normal native close from a failed media process.
        };
        Show();
        hud.ShowGameMouse(initialGameMouse);
        if (initialGameMouse) ShowMouseHint(true);
        if (priorView is { Fullscreen:true }) ToggleFullscreen(activate:false);
        if ((priorView is { Minimized:true } || initialState==WindowState.Minimized) && !IsIconic(stream))
            _=ShowWindow(stream,7); // SW_SHOWMINNOACTIVE
        TrackWindow();
        keys.TryInstall();
        tracking.Start();
    }

    private void TrackWindow()
    {
        if (closed) return;
        if (!IsWindow(stream)) { Close(); return; }
        AlignOverlay();
        fullscreenControls.Visibility=fullscreen || !HasWindowedFrame(GetWindowLong(stream,StyleIndex))
            ? Visibility.Visible : Visibility.Collapsed;
        var foreground=GetForegroundWindow();
        bool iconic=IsIconic(stream);
        if (minimized!=iconic)
        {
            minimized=iconic;
            if (iconic) ReleaseAdminInput();
            MinimizedChanged?.Invoke(iconic);
            if (closed) return;
        }
        bool streamActive=foreground==stream && !iconic;
        pointerGuard.Track(stream,streamActive,GameMouse);
        // SDL regrabs system keys on focus gain. Keep the fullscreen Escape ahead of its hook.
        if (streamActive && !streamForeground) keys.TryInstall(prioritize:true);
        streamForeground=streamActive;
        TrackAutoMouse(streamActive);
        bool active=!iconic &&
            (streamActive || foreground==new WindowInteropHelper(this).Handle || hud.Menu.IsOpen);
        if (active==focused) return;
        focused=active;
        focusChanged(active);
    }

    private static bool IsHudShortcut(int key) => key is HudKey or 0x4f &&
        GetAsyncKeyState(0x11)<0 && GetAsyncKeyState(0x12)<0 && GetAsyncKeyState(0x10)<0;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    private void AlignOverlay()
    {
        NativePoint origin=default;
        if (IsIconic(stream) || !GetClientRect(stream,out var rect) || rect.Right<=0 || rect.Bottom<=0 ||
            !ClientToScreen(stream,ref origin)) return;
        var bounds=new NativeRect(origin.X,origin.Y,origin.X+rect.Right,origin.Y+rect.Bottom);
        var overlay=new WindowInteropHelper(this).Handle;
        if (GetWindowRect(overlay,out var actual) && actual==bounds) return;
        _=SetWindowPos(overlay,0,bounds.Left,bounds.Top,rect.Right,rect.Bottom,0x14);
    }

    internal void ActivateStream()
    {
        if (IsIconic(stream)) _=ShowWindow(stream,9); // SW_RESTORE
        _=SetForegroundWindow(stream);
        TrackWindow();
    }

    internal void Dismiss()
    {
        if (closed) return;
        Close();
    }

    internal bool StreamClosed => closed || !IsWindow(stream);
    internal bool Minimized => IsIconic(stream);
    internal bool CanChangeRate => !closed && focused && !hud.Menu.IsOpen && !hud.Dragging &&
        (IsActive || GetForegroundWindow()==stream);
    internal bool AllowDownshift => downshift.IsChecked;
    internal bool AllowUpshift => upshift.IsChecked;
    internal bool GameMouse => gameMouse.IsChecked;
    internal bool AutoMouse => autoMouse.IsChecked;

    internal void SetNativeMouseMode(bool relative)
    {
        if (autoMousePending==0) autoMouse.IsChecked=false; // User pressed Ctrl+Alt+Shift+M.
        autoMousePending=0;
        autoMousePaused=false;
        gameMouse.IsChecked=relative;
        if (!relative) pointerGuard.Track(stream,GetForegroundWindow()==stream && !IsIconic(stream),false);
        if (relative && streamForeground) keys.TryInstall(prioritize:true);
        hud.ShowGameMouse(relative);
        ShowMouseHint(relative);
    }

    private void ReleaseGameMouse()
    {
        if (closed || !GameMouse || IsIconic(stream)) return;
        // The managed SDL window is windowed even in our borderless fullscreen.
        // Losing focus releases its mouse and keyboard grabs, including Alt+Tab.
        // Never toggle Z blindly: that would recapture an already released pointer.
        if (!Activate())
        {
            MinimizeStream();
            return;
        }
        hud.More.Focus();
        ShowMouseHint(true,"已释放鼠标 · 可操作悬浮栏或按 Alt+Tab 切出，点击画面返回游戏");
    }

    private void ShowMouseHint(bool show,string? message=null)
    {
        hintTimer.Stop();
        show=show && !closed && inputNotice.Visibility!=Visibility.Visible && desktopCover.Visibility!=Visibility.Visible;
        mouseHint.Visibility=show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            ((TextBlock)mouseHint.Child).Text=message ??
                "游戏鼠标 · 按 F8 操作本机或点击悬浮栏\nCtrl+Alt+Shift+Z 临时释放，Ctrl+Alt+Shift+M 切换模式";
            hintTimer.Start();
        }
    }

    internal ViewState CaptureView()
    {
        if (fullscreen) return new(placement,true,IsIconic(stream),hud.State,AllowUpshift,AllowDownshift,AutoMouse);
        return new(PlacementOf(stream),false,IsIconic(stream),hud.State,AllowUpshift,AllowDownshift,AutoMouse);
    }

    internal static WindowPlacement PlacementOf(nint window)
    {
        WindowPlacement state=new() { Length=Marshal.SizeOf<WindowPlacement>() };
        return GetWindowPlacement(window,ref state) ? state : default;
    }

    internal bool RequestStreamClose() => PostMessage(stream,0x0010,0,0); // WM_CLOSE

    private void MinimizeStream() => ShowWindow(stream,6); // SW_MINIMIZE

    private static bool HasWindowedFrame(int style) => (style&(PopupStyle|WindowChrome))==WindowChrome;

    private void EnsureWindowedFrame()
    {
        int style=GetWindowLong(stream,StyleIndex);
        if (HasWindowedFrame(style)) return;
        // Keep the same system buttons, caption drag and Snap as the native viewer.
        _=SetWindowLong(stream,StyleIndex,(style&~PopupStyle)|WindowChrome);
        _=SetWindowPos(stream,0,0,0,0,0,0x37);
    }

    private void RestoreCaption()
    {
        if (fullscreen) ToggleFullscreen();
        else
        {
            EnsureWindowedFrame();
            ActivateStream();
        }
    }

    private void ToggleFullscreen() => ToggleFullscreen(activate:true);

    private void ToggleFullscreen(bool activate)
    {
        if (!IsWindow(stream) || IsIconic(stream)) return;
        if (!fullscreen)
        {
            var monitor=System.Windows.Forms.Screen.FromHandle(stream).Bounds;
            placement=new() { Length=Marshal.SizeOf<WindowPlacement>() };
            if (!GetWindowPlacement(stream,ref placement)) return;
            int style=GetWindowLong(stream,StyleIndex);
            if (style==0) return;
            originalStyle=style&~MaximizedStyle; // WindowPlacement restores the maximized state separately.
            if (placement.ShowCommand==3) _=ShowWindow(stream,activate ? 9 : 4); // SW_RESTORE / SW_SHOWNOACTIVATE
            _=SetWindowLong(stream,StyleIndex,originalStyle&~WindowChrome);
            if (!SetWindowPos(stream,0,monitor.Left,monitor.Top,monitor.Width,monitor.Height,0x34))
            {
                RestoreWindow();
                return;
            }
        }
        else RestoreWindow();
        fullscreen=!fullscreen;
        if (fullscreen && streamForeground) keys.TryInstall(prioritize:true);
        full.Header=fullscreen ? "退出全屏" : "全屏";
        if (activate) ActivateStream();
    }

    private void RestoreWindow()
    {
        _=SetWindowLong(stream,StyleIndex,originalStyle);
        _=SetWindowPlacement(stream,in placement);
        _=SetWindowPos(stream,0,0,0,0,0,0x37); // Refresh non-client chrome without moving the window.
    }

    internal void SetDesktopState(bool paused,bool inputBlocked)
    {
        if (paused || inputBlocked) ShowMouseHint(false);
        desktopCover.Visibility=paused ? Visibility.Visible : Visibility.Collapsed;
        if (paused) { SetHungTask(null); ReleaseAdminInput(); }
        this.inputBlocked=inputBlocked;
        UpdateInputNotices();
    }

    internal void UpdateMonitor(DesktopLinkQuality quality,StreamPerformance? sample,bool waitingForPeer=false)
    {
        hud.UpdateLink(quality,"CampusLink 控制通道",waitingForPeer);
        SetPerformance(sample);
    }

    internal void SetVideo(string description) => hud.Text="串流中 · "+description;
    internal void SetPerformance(StreamPerformance? sample) => hud.UpdateStream(sample);
    internal void SetStreamHealth(bool poor) => hud.SetStreamHealth(poor);

    // Moonlight 6.5.11 reports the negotiated stream during decoder setup, not its live rendered FPS.
    internal static string? VideoDescription(string line)
    {
        var match=StreamMode().Match(line);
        return match.Success ? $"{match.Groups[1]} × {match.Groups[2]}  ·  目标 {match.Groups[3]} FPS" : null;
    }

    [GeneratedRegex(@"Video stream is ([1-9][0-9]{0,4})x([1-9][0-9]{0,4})x([1-9][0-9]{0,2}) \(format 0x[0-9a-f]+\)")]
    private static partial Regex StreamMode();

    internal static nint FindStreamWindow(int process) => FindStreamWindow(process,hideLauncher:true);

    internal static nint FindStreamWindow(int process,bool hideLauncher)
    {
        nint found=0;
        var name=new StringBuilder(64);
        // The launcher/pairing UI is Qt. The visible top-level streaming window is SDL.
        _=EnumWindows((hwnd,data) =>
        {
            _=GetWindowThreadProcessId(hwnd,out uint owner);
            if (owner!=process || !IsWindowVisible(hwnd) || GetClassName(hwnd,name,name.Capacity)==0) return true;
            string windowClass=name.ToString();
            if (windowClass=="SDL_app")
            {
                if (found==0) found=hwnd;
            }
            else if (hideLauncher && windowClass.StartsWith("Qt",StringComparison.Ordinal) &&
                windowClass.Contains("QWindow",StringComparison.Ordinal))
                _=ShowWindowAsync(hwnd,0); // SW_HIDE. Keep the Qt launcher alive to run the CLI.
            return true;
        },0);
        return found;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct NativeRect(int Left,int Top,int Right,int Bottom);
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePoint { public int X,Y; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowPlacement
    {
        public int Length,Flags,ShowCommand;
        public NativePoint Min,Max;
        public NativeRect Restore;
    }
    internal readonly record struct ViewState(WindowPlacement Placement,bool Fullscreen,bool Minimized,DesktopHud.ViewState Hud,
        bool AllowUpshift,bool AllowDownshift,bool AutoMouse)
    {
        internal ViewState Restored()
        {
            var saved=Placement;
            // Restore the pre-minimize state, not the taskbar placeholder's placement.
            if (Minimized && !Fullscreen)
            {
                saved.ShowCommand=(saved.Flags&2)!=0 ? 3 : 1; // WPF_RESTORETOMAXIMIZED
                saved.Flags=0;
            }
            return this with {Placement=saved,Minimized=false};
        }
    }

    private delegate bool WindowEnumerator(nint hwnd,nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowEnumerator callback,nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd,out uint process);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(nint hwnd,StringBuilder text,int max);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool SetWindowText(nint hwnd,string text);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd,out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd,out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd,ref NativePoint point);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd,int command);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd,int command);
    [DllImport("user32.dll",EntryPoint="GetWindowLongW")] private static extern int GetWindowLong(nint hwnd,int index);
    [DllImport("user32.dll",EntryPoint="SetWindowLongW")] private static extern int SetWindowLong(nint hwnd,int index,int value);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd,ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(nint hwnd,in WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd,nint after,int x,int y,int width,int height,uint flags);
    [DllImport("user32.dll",EntryPoint="PostMessageW")] private static extern bool PostMessage(nint hwnd,uint message,nint wParam,nint lParam);
}
