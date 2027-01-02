using System.Windows.Interop;
using System.Windows.Media;

namespace CampusLink.App;

internal sealed partial class MoonlightViewer
{
    // Non-zero alpha makes a layered HWND take clicks instead of passing the
    // same event to SDL. Keep the HUD above it and the native frame outside it.
    private readonly Border adminSurface=new()
    {
        Background=new SolidColorBrush(Color.FromArgb(1,0,0,0)),Focusable=true,Visibility=Visibility.Collapsed
    };
    private readonly Border adminNotice=new()
    {
        Background=new SolidColorBrush(Color.FromArgb(230,103,61,9)),CornerRadius=new(7),Padding=new(12,8,12,8),
        Margin=new(16,16,16,58),HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Bottom,
        Visibility=Visibility.Collapsed,IsHitTestVisible=false,
        Child=new TextBlock { Text="管理员控制已开启 · 点击画面操作",Foreground=Brushes.White,TextWrapping=TextWrapping.Wrap }
    };
    private Action<DesktopInput>? sendAdmin;
    private bool automaticAdmin;
    private bool inputBlocked;
    private AdminInputStatus? adminStatus;
    private readonly System.Windows.Threading.DispatcherTimer enabledTimer=new() { Interval=TimeSpan.FromSeconds(3) };
    private readonly System.Windows.Threading.DispatcherTimer statusTimer=new() { Interval=TimeSpan.FromSeconds(6) };
    private MenuItem? inputChoice;
    private Action? switchInput;
    private Action? confirmTask,pressedTask;
    private System.Drawing.Rectangle taskButton;

    internal void SetHungTask(string? name,System.Drawing.Rectangle region=default,Action? confirm=null)
    {
        pressedTask=confirmTask=null;
        taskButton=default;
        hud.EndHungTask.Visibility=Visibility.Collapsed;
        if (name is null || confirm is null || sendAdmin is null || desktopCover.IsVisible || closed) return;
        DismissEnabledNotice();
        taskButton=region;
        hud.EndHungTask.ToolTip=name+" 未响应";
        hud.EndHungTask.Visibility=Visibility.Visible;
        confirmTask=Review;
        void Review()
        {
            if (!PopupWindow.Confirm(this,"结束未响应的任务？",
                $"将关闭被控电脑上「{name}」的所有窗口。\n未保存的更改会丢失。","结束任务","trash")) return;
            if (confirmTask!=Review) return;
            SetHungTask(null);
            confirm();
        }
    }

    internal void ShowAdminStatus(AdminInputStatus status)
    {
        if (closed || sendAdmin is not null) return;
        statusTimer.Stop();
        adminStatus=status;
        if (status is not (AdminInputStatus.Waiting or AdminInputStatus.Saving)) statusTimer.Start();
        ShowMouseHint(false);
        UpdateInputNotices();
    }

    private void UpdateInputNotices()
    {
        bool show=!closed && desktopCover.Visibility!=Visibility.Visible;
        adminNotice.Visibility=show && sendAdmin is not null && enabledTimer.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        inputNotice.Visibility=show && sendAdmin is null && (inputBlocked || adminStatus.HasValue)
            ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)inputNotice.Child).Text=adminStatus switch
        {
            AdminInputStatus.Waiting=>"等待被控电脑确认 · 请在那台电脑的主屏幕上选择授权方式。",
            AdminInputStatus.Saving=>"正在为这台设备启用管理员控制…",
            AdminInputStatus.NotSaved=>"未能保存管理员授权。切回普通窗口再打开管理员应用，可选「仅本次允许」。",
            AdminInputStatus.DisplayMismatch=>"串流画面与被控电脑的主屏幕尺寸不符，未开启管理员控制。",
            AdminInputStatus.NotApproved=>"本次未授权，仍使用普通键鼠。",
            AdminInputStatus.TimedOut=>"管理员授权超时。切回普通窗口后，再打开管理员应用即可重试。",
            AdminInputStatus.Failed=>"管理员控制未启用。请在被控电脑上检查「远程访问」中的设备权限。",
            AdminInputStatus.Restoring=>"正在恢复管理员键鼠，暂时使用普通键鼠。",
            AdminInputStatus.Interrupted=>"管理员键鼠已中断，当前使用普通键鼠。",
            _=>"Windows 已限制远程键鼠。管理员窗口需要被控电脑授权，请先切回普通窗口。"
        };
    }

    internal void ShowInputChoice(Action? change,bool normal)
    {
        switchInput=change;
        if (inputChoice is null)
        {
            if (change is null) return;
            inputChoice=hud.Action("改用普通键鼠","keyboard",()=>switchInput?.Invoke());
            hud.Menu.Items.Remove(inputChoice);
            hud.Menu.Items.Insert(hud.Menu.Items.IndexOf(gameMouse),inputChoice);
        }
        inputChoice.Header=normal ? "恢复管理员控制" : "改用普通键鼠";
        inputChoice.Visibility=change is null ? Visibility.Collapsed : Visibility.Visible;
    }
    private StreamSourceSize source;
    private DesktopKeyboardCapture? adminKeys;
    private readonly HashSet<int> buttons=[];
    private DesktopInput? pendingMove;
    private readonly System.Windows.Threading.DispatcherTimer moveTimer=new() { Interval=TimeSpan.FromMilliseconds(8) };
    private bool CanSendAdmin=>sendAdmin is not null && desktopCover.Visibility!=Visibility.Visible &&
        !closed && IsActive && adminSurface.IsKeyboardFocused;

    internal void SetAdminInput(StreamSourceSize? size,Action<DesktopInput>? send,bool automatic=false)
    {
        ReleaseAdminInput();
        SetHungTask(null);
        adminKeys?.Dispose();
        adminKeys=null;
        sendAdmin=send;
        automaticAdmin=automatic;
        enabledTimer.Stop();
        hud.More.ToolTip=(send is null ? "" : "管理员控制已开启 · ")+SettingsHint;
        gameMouse.IsEnabled=send is null;
        adminSurface.Visibility=send is null ? Visibility.Collapsed : Visibility.Visible;
        if (size is { } area && send is not null)
        {
            source=area;
            enabledTimer.Start();
            ShowMouseHint(false);
            adminKeys=new(Dispatcher,new WindowInteropHelper(this).Handle,()=>CanSendAdmin,
                vk=>vk==0x7a || vk==0x1b && fullscreen,
                (vk,down)=>send(new(down ? DesktopInputKind.KeyDown : DesktopInputKind.KeyUp,Detail:vk)));
        }
        statusTimer.Stop();
        adminStatus=null;
        UpdateInputNotices();
    }

    private void AttachAdminInput(Func<bool> forwardShortcuts)
    {
        // Coalesce motion before signing. Dropping packets in the signed
        // channel instead would invalidate all subsequent sequence numbers.
        moveTimer.Tick+=(_,_)=>FlushMove();
        enabledTimer.Tick+=(_,_)=>DismissEnabledNotice();
        hud.EndHungTask.Click+=(_,_)=>confirmTask?.Invoke();
        statusTimer.Tick+=(_,_)=> { statusTimer.Stop(); adminStatus=null; UpdateInputNotices(); };
        UpdateInputNotices();
        bool PointAt(MouseEventArgs e,out ushort x,out ushort y) =>
            MapInput(source,adminSurface.RenderSize,e.GetPosition(adminSurface),adminSurface.IsMouseCaptured,out x,out y);
        adminSurface.MouseDown+=(_,e)=>Button(e,true);
        adminSurface.MouseUp+=(_,e)=>Button(e,false);
        void Button(MouseButtonEventArgs e,bool down)
        {
            if (sendAdmin is null || desktopCover.IsVisible || !PointAt(e,out ushort x,out ushort y)) return;
            int button=e.ChangedButton switch { MouseButton.Left=>1,MouseButton.Right=>2,MouseButton.Middle=>3,MouseButton.XButton1=>4,_=>5 };
            if (down)
            {
                if (!IsActive) Activate();
                adminSurface.Focus();
                // Keyboard focus may arrive after the activating click. Mouse
                // capture belongs to the actual foreground viewer, not to SDL.
                if (GetForegroundWindow()!=new WindowInteropHelper(this).Handle || !adminSurface.CaptureMouse()) return;
                DismissEnabledNotice();
                if (button==1 && confirmTask is not null && OverEndButton(x,y))
                {
                    pressedTask=confirmTask;
                    CancelMove();
                    e.Handled=true;
                    return;
                }
                if (forwardShortcuts()) adminKeys?.TryInstall(prioritize:true);
                buttons.Add(button);
            }
            else if (button==1 && pressedTask is { } review)
            {
                pressedTask=null;
                if (buttons.Count==0) adminSurface.ReleaseMouseCapture();
                e.Handled=true;
                if (review==confirmTask && OverEndButton(x,y)) review();
                return;
            }
            else if (!buttons.Remove(button))
            {
                if (buttons.Count==0 && adminSurface.IsMouseCaptured) adminSurface.ReleaseMouseCapture();
                return;
            }
            CancelMove();
            sendAdmin(new(down ? DesktopInputKind.MouseDown : DesktopInputKind.MouseUp,x,y,button));
            if (!down && buttons.Count==0) adminSurface.ReleaseMouseCapture();
            e.Handled=true;
        }
        adminSurface.MouseMove+=(_,e)=>
        {
            if (!CanSendAdmin || !PointAt(e,out ushort x,out ushort y)) return;
            pendingMove=new(DesktopInputKind.Move,x,y);
            if (!moveTimer.IsEnabled) moveTimer.Start();
        };
        adminSurface.MouseWheel+=(_,e)=>
        {
            if (CanSendAdmin && PointAt(e,out ushort x,out ushort y))
            {
                CancelMove();
                sendAdmin!(new(DesktopInputKind.Wheel,x,y,Math.Clamp(e.Delta,-1200,1200)));
            }
        };
        adminSurface.PreviewKeyDown+=(_,e)=>KeyEvent(e,true);
        adminSurface.PreviewKeyUp+=(_,e)=>KeyEvent(e,false);
        void KeyEvent(KeyEventArgs e,bool down)
        {
            if (!CanSendAdmin) return;
            var key=e.Key==Key.System ? e.SystemKey : e.Key;
            if (key==Key.F11 || key==Key.Escape && fullscreen)
            {
                if (down && !e.IsRepeat) ToggleFullscreen();
                e.Handled=true;
                return;
            }
            if (adminKeys?.Installed==true) return;
            int vk=KeyInterop.VirtualKeyFromKey(key);
            if (vk is <=0 or >254 or 0x5b or 0x5c) return;
            sendAdmin!(new(down ? DesktopInputKind.KeyDown : DesktopInputKind.KeyUp,Detail:vk));
            e.Handled=true;
        }
        adminSurface.LostMouseCapture+=(_,_)=> { if (buttons.Count!=0 || pressedTask is not null) ReleaseAdminInput(); };
        adminSurface.LostKeyboardFocus+=(_,_)=>ReleaseAdminInput();
        Deactivated+=(_,_)=>ReleaseAdminInput();
    }

    private bool OverEndButton(ushort x,ushort y)=>taskButton.Contains(
        (int)((long)(source.Width-1)*x/65535),(int)((long)(source.Height-1)*y/65535));

    private void DismissEnabledNotice()
    {
        enabledTimer.Stop();
        adminNotice.Visibility=Visibility.Collapsed;
    }

    private void CancelMove()
    {
        moveTimer.Stop();
        pendingMove=null;
    }

    private void FlushMove()
    {
        var move=pendingMove;
        CancelMove();
        if (move is { } input && CanSendAdmin) sendAdmin!(input);
    }

    private void ReleaseAdminInput()
    {
        CancelMove();
        adminKeys?.Reset();
        pressedTask=null;
        buttons.Clear();
        if (adminSurface.IsMouseCaptured) adminSurface.ReleaseMouseCapture();
        sendAdmin?.Invoke(new(DesktopInputKind.ReleaseAll));
    }

    internal static bool MapInput(StreamSourceSize source,Size viewport,Point point,bool captured,out ushort x,out ushort y)
    {
        x=y=0;
        if (viewport.Width<=0 || viewport.Height<=0 || source.Width<2 || source.Height<2) return false;
        double scale=Math.Min(viewport.Width/source.Width,viewport.Height/source.Height);
        double width=source.Width*scale,height=source.Height*scale;
        double u=(point.X-(viewport.Width-width)/2)/width,v=(point.Y-(viewport.Height-height)/2)/height;
        if (!captured && (u is <0 or >1 || v is <0 or >1)) return false;
        x=(ushort)Math.Clamp(Math.Round(u*65535),0,65535);
        y=(ushort)Math.Clamp(Math.Round(v*65535),0,65535);
        return true;
    }
}
