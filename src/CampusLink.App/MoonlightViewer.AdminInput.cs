using System.Windows.Interop;
using System.Windows.Media;

namespace CampusLink.App;

internal sealed partial class MoonlightViewer
{
    // Non-zero alpha makes a layered HWND take clicks instead of passing the
    // same event to SDL. Keep the HUD above it and the native frame outside it.
    private readonly Border inputSurface=new()
    {
        Background=new SolidColorBrush(Color.FromArgb(1,0,0,0)),Focusable=true,Visibility=Visibility.Collapsed
    };
    private readonly Border adminNotice=new()
    {
        Background=new SolidColorBrush(Color.FromArgb(230,103,61,9)),CornerRadius=new(7),Padding=new(12,8,12,8),
        Margin=new(16),HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Top,
        Visibility=Visibility.Collapsed,IsHitTestVisible=false,
        Child=new TextBlock { Text="管理员控制已开启 · 点击画面操作",Foreground=Brushes.White,TextWrapping=TextWrapping.Wrap }
    };
    private Action<DesktopInput>? sendSurface;
    private bool automaticAdmin;
    private bool directInput;
    private MenuItem? directChoice;
    private MenuItem? inputChoice;
    private Action? switchInput;

    internal void OfferDirectInput(bool enabled,Action<bool> select)
    {
        if (directChoice is not null) return;
        directChoice=new MenuItem
        {
            Header="桌面鼠标兼容模式",IsCheckable=true,IsChecked=enabled,
            ToolTip="远程指针被困在小范围时开启。直接按画面位置控制，暂停游戏鼠标和管理员控制。"
        };
        directChoice.SetResourceReference(Control.ForegroundProperty,"Ink");
        directChoice.Click+=(_,_)=>select(directChoice.IsChecked);
        hud.Menu.Items.Insert(hud.Menu.Items.IndexOf(gameMouse),directChoice);
        UpdateDirectChoice();
    }

    private void UpdateDirectChoice()
    {
        if (directChoice is not null)
            directChoice.IsEnabled=!GameMouse && (sendSurface is null || automaticAdmin || directInput);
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
    private DesktopKeyboardCapture? surfaceKeys;
    private readonly HashSet<int> buttons=[];
    private bool CanSendSurface=>sendSurface is not null && desktopCover.Visibility!=Visibility.Visible &&
        !closed && IsActive && inputSurface.IsKeyboardFocused;

    internal void SetAdminInput(StreamSourceSize? size,Action<DesktopInput>? send,bool automatic=false) =>
        SetSurfaceInput(size,send,automatic,direct:false);

    internal void SetDirectInput(StreamSourceSize size,Action<DesktopInput>? send) =>
        SetSurfaceInput(size,send,automatic:false,direct:send is not null);

    private void SetSurfaceInput(StreamSourceSize? size,Action<DesktopInput>? send,bool automatic,bool direct)
    {
        ReleaseSurfaceInput();
        surfaceKeys?.Dispose();
        surfaceKeys=null;
        if (directInput && !direct) ShowMouseHint(false);
        sendSurface=send;
        automaticAdmin=automatic;
        directInput=direct;
        autoMouse.IsEnabled=!direct;
        if (directChoice is not null) directChoice.IsChecked=direct;
        UpdateDirectChoice();
        gameMouse.IsEnabled=send is null;
        inputSurface.Visibility=send is null ? Visibility.Collapsed : Visibility.Visible;
        if (size is { } area && send is not null)
        {
            source=area;
            if (!direct) inputNotice.Visibility=Visibility.Collapsed;
            ShowMouseHint(direct,"桌面鼠标兼容模式 · 点击画面操作");
            surfaceKeys=new(Dispatcher,new WindowInteropHelper(this).Handle,()=>CanSendSurface,
                vk=>vk==0x7a || vk==0x1b && fullscreen,
                (vk,down)=>send(new(down ? DesktopInputKind.KeyDown : DesktopInputKind.KeyUp,Detail:vk)));
        }
        adminNotice.Visibility=!direct && send is not null && desktopCover.Visibility!=Visibility.Visible ?
            Visibility.Visible : Visibility.Collapsed;
    }

    private void AttachSurfaceInput(Func<bool> forwardShortcuts)
    {
        bool PointAt(MouseEventArgs e,out ushort x,out ushort y) =>
            MapInput(source,inputSurface.RenderSize,e.GetPosition(inputSurface),inputSurface.IsMouseCaptured,out x,out y);
        inputSurface.MouseDown+=(_,e)=>Button(e,true);
        inputSurface.MouseUp+=(_,e)=>Button(e,false);
        void Button(MouseButtonEventArgs e,bool down)
        {
            if (sendSurface is null || desktopCover.IsVisible || !PointAt(e,out ushort x,out ushort y)) return;
            int button=e.ChangedButton switch { MouseButton.Left=>1,MouseButton.Right=>2,MouseButton.Middle=>3,MouseButton.XButton1=>4,_=>5 };
            if (down)
            {
                if (!IsActive) Activate();
                inputSurface.Focus();
                if (!CanSendSurface || !inputSurface.CaptureMouse()) return;
                if (forwardShortcuts()) surfaceKeys?.TryInstall(prioritize:true);
                buttons.Add(button);
            }
            else if (!buttons.Remove(button)) return;
            sendSurface(new(down ? DesktopInputKind.MouseDown : DesktopInputKind.MouseUp,x,y,button));
            if (!down && buttons.Count==0) inputSurface.ReleaseMouseCapture();
            e.Handled=true;
        }
        inputSurface.MouseMove+=(_,e)=>
        {
            if (CanSendSurface && PointAt(e,out ushort x,out ushort y)) sendSurface!(new(DesktopInputKind.Move,x,y));
        };
        inputSurface.MouseWheel+=(_,e)=>
        {
            if (CanSendSurface && PointAt(e,out ushort x,out ushort y))
                sendSurface!(new(DesktopInputKind.Wheel,x,y,Math.Clamp(e.Delta,-1200,1200)));
        };
        inputSurface.PreviewKeyDown+=(_,e)=>KeyEvent(e,true);
        inputSurface.PreviewKeyUp+=(_,e)=>KeyEvent(e,false);
        void KeyEvent(KeyEventArgs e,bool down)
        {
            if (!CanSendSurface) return;
            var key=e.Key==Key.System ? e.SystemKey : e.Key;
            if (key==Key.F11 || key==Key.Escape && fullscreen)
            {
                if (down && !e.IsRepeat) ToggleFullscreen();
                e.Handled=true;
                return;
            }
            if (surfaceKeys?.Installed==true) return;
            int vk=KeyInterop.VirtualKeyFromKey(key);
            if (vk is <=0 or >254 or 0x5b or 0x5c) return;
            sendSurface!(new(down ? DesktopInputKind.KeyDown : DesktopInputKind.KeyUp,Detail:vk));
            e.Handled=true;
        }
        inputSurface.LostMouseCapture+=(_,_)=> { if (buttons.Count!=0) ReleaseSurfaceInput(); };
        inputSurface.LostKeyboardFocus+=(_,_)=>ReleaseSurfaceInput();
        Deactivated+=(_,_)=>ReleaseSurfaceInput();
    }

    private void ReleaseSurfaceInput()
    {
        surfaceKeys?.Reset();
        buttons.Clear();
        if (inputSurface.IsMouseCaptured) inputSurface.ReleaseMouseCapture();
        sendSurface?.Invoke(new(DesktopInputKind.ReleaseAll));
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
