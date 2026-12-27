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
        Margin=new(16),HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Top,
        Visibility=Visibility.Collapsed,IsHitTestVisible=false,
        Child=new TextBlock { Text="管理员控制已开启 · 点击画面操作",Foreground=Brushes.White,TextWrapping=TextWrapping.Wrap }
    };
    private Action<DesktopInput>? sendAdmin;
    private bool automaticAdmin;
    private MenuItem? inputChoice;
    private Action? switchInput;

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
    private bool CanSendAdmin=>sendAdmin is not null && desktopCover.Visibility!=Visibility.Visible &&
        !closed && IsActive && adminSurface.IsKeyboardFocused;

    internal void SetAdminInput(StreamSourceSize? size,Action<DesktopInput>? send,bool automatic=false)
    {
        ReleaseAdminInput();
        adminKeys?.Dispose();
        adminKeys=null;
        sendAdmin=send;
        automaticAdmin=automatic;
        gameMouse.IsEnabled=send is null;
        adminSurface.Visibility=send is null ? Visibility.Collapsed : Visibility.Visible;
        if (size is { } area && send is not null)
        {
            source=area;
            ShowMouseHint(false);
            inputNotice.Visibility=Visibility.Collapsed;
            adminKeys=new(Dispatcher,new WindowInteropHelper(this).Handle,()=>CanSendAdmin,
                vk=>vk==0x7a || vk==0x1b && fullscreen,
                (vk,down)=>send(new(down ? DesktopInputKind.KeyDown : DesktopInputKind.KeyUp,Detail:vk)));
        }
        adminNotice.Visibility=send is not null && desktopCover.Visibility!=Visibility.Visible ?
            Visibility.Visible : Visibility.Collapsed;
    }

    private void AttachAdminInput(Func<bool> forwardShortcuts)
    {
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
                if (!CanSendAdmin || !adminSurface.CaptureMouse()) return;
                if (forwardShortcuts()) adminKeys?.TryInstall(prioritize:true);
                buttons.Add(button);
            }
            else if (!buttons.Remove(button)) return;
            sendAdmin(new(down ? DesktopInputKind.MouseDown : DesktopInputKind.MouseUp,x,y,button));
            if (!down && buttons.Count==0) adminSurface.ReleaseMouseCapture();
            e.Handled=true;
        }
        adminSurface.MouseMove+=(_,e)=>
        {
            if (CanSendAdmin && PointAt(e,out ushort x,out ushort y)) sendAdmin!(new(DesktopInputKind.Move,x,y));
        };
        adminSurface.MouseWheel+=(_,e)=>
        {
            if (CanSendAdmin && PointAt(e,out ushort x,out ushort y))
                sendAdmin!(new(DesktopInputKind.Wheel,x,y,Math.Clamp(e.Delta,-1200,1200)));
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
        adminSurface.LostMouseCapture+=(_,_)=> { if (buttons.Count!=0) ReleaseAdminInput(); };
        adminSurface.LostKeyboardFocus+=(_,_)=>ReleaseAdminInput();
        Deactivated+=(_,_)=>ReleaseAdminInput();
    }

    private void ReleaseAdminInput()
    {
        adminKeys?.Reset();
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
