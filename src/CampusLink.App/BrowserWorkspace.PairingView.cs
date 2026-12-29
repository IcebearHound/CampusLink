using CampusLink.Core;
using CampusLink.UI;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Threading;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private readonly TextBox device = new() { MaxLength = 48, Width = 165 };
    private Window? dialog;
    private TextBlock? dialogFeedback;
    private DispatcherTimer? codeClock;
    private string dialogScene = "";

    internal void GuideCreate() => _=StartOnlineFor(null);
    internal void GuideJoin() => OpenJoinFor(null);
    internal void GuideOffline() => _=ManualOffer();

    internal void FocusName()
    {
        if (!device.IsVisible) return;
        device.BringIntoView();
        device.Focus();
        device.SelectAll();
    }

    private readonly TextBlock pairScope=new() { TextTrimming=TextTrimming.CharacterEllipsis, Margin=new(1,0,0,9) };
    private Button inviteShortcut=null!;
    private TextBlock inviteHint=null!;

    private FrameworkElement BuildPairingPanel(RelayState state)
    {
        var root=new StackPanel();
        var pair=Card(root,"配对设备","link");
        var header=new DockPanel { Margin=new(0,0,0,5) };
        var identity=new StackPanel { Orientation=Orientation.Horizontal, VerticalAlignment=VerticalAlignment.Center };
        DockPanel.SetDock(identity,Dock.Right);
        header.Children.Add(identity);
        var label=new TextBlock { Text="本机名称",VerticalAlignment=VerticalAlignment.Center,Margin=new(6,0,9,0) };
        label.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        identity.Children.Add(label);
        device.Text=state.Machine;
        device.ToolTip="向其他设备显示的名称。按 Enter 保存，按 Esc 还原，留空恢复电脑名。";
        AutomationProperties.SetName(device,"本机名称");
        void SaveName()
        {
            var previous = state.Machine;
            state.RenameDevice(device.Text);
            device.Text=state.Machine;
            if (previous != state.Machine) main.ToastMessage("本机名称已改为「" + state.Machine + "」。");
        }
        device.LostKeyboardFocus+=(_,_)=>SaveName();
        device.KeyDown+=(_,e)=>{
            if (e.Key==Key.Enter) SaveName();
            else if (e.Key==Key.Escape) device.Text=state.Machine;
            else return;
            device.SelectAll();
            e.Handled=true;
        };
        identity.Children.Add(device);
        var heading=pair.Children[0];
        pair.Children.RemoveAt(0);
        header.Children.Add(heading);
        pair.Children.Add(header);
        pairScope.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        pair.Children.Add(pairScope);

        (inviteShortcut,inviteHint)=AddPairShortcuts(pair,guide:false);
        AddRoomDetails(Card(root,"设备组","devices"));
        AddKnownDevices(root);
        return root;
    }

    internal (Button,TextBlock) AddPairShortcuts(Panel parent,bool guide)
    {
        // A guide invitation starts a new group. The device page follows the user's current group.
        var choices=new System.Windows.Controls.Primitives.UniformGrid { Columns=2,Margin=new(-4,0,-4,-5) };
        parent.Children.Add(choices);
        var (invite,hint)=PairChoice(choices,"qr","创建在线邀请","",guide ? GuideCreate : CreatePair,featured:true);
        PairChoice(choices,"enter","加入配对","输入配对码或链接",guide ? GuideJoin : JoinPair);
        PairChoice(choices,"radar","附近配对","局域网或蓝牙",()=>{ if (CanPair()) _=OpenNearby(guide ? null : room); });
        PairChoice(choices,"link","离线配对","交换邀请和应答",guide ? GuideOffline : ()=>{ if (CanPair()) _=ManualOffer(room); });
        foreach (Button button in choices.Children) button.Margin=new(4,0,4,8);
        PaintInviteShortcut(invite,hint);
        return (invite,hint);
    }

    internal void AddDevice() => OpenAddDevice(room);
    internal void CreatePair() { if (CanPair()) _=StartOnlineFor(room); }
    internal void JoinPair() { if (CanPair()) OpenJoinFor(room); }

    private bool CanPair()
    {
        if (!KnownBusy && dialog is null) return true;
        main.ToastMessage("请先完成当前配对。");
        return false;
    }

    private void OpenAddDevice(Room? target)
    {
        if (!CanPair()) return;
        var body=Present("add-device","添加设备",
            target is null ? "选择一种配对方式。" : $"添加到「{target.Name}」","plus",compact:true);
        (createPairButton,createPairCaption)=PairChoice(body,"qr","创建在线邀请",
            target is null ? "分享配对码、链接或二维码" : "邀请一台或多台设备加入此组",async ()=>
            {
                DismissDialog();
                if (target is null || rooms.Contains(target)) await StartOnlineFor(target);
            },featured:true);
        PaintCloudChoice(target);
        PairChoice(body,"enter","输入配对码或链接","接受对方发来的在线或离线邀请",()=>OpenJoinFor(target));
        PairChoice(body,"radar","附近配对","通过局域网或蓝牙发现附近的 Windows 电脑",()=>_ = OpenNearby(target));
        PairChoice(body,"link","离线配对","无法访问 Cloudflare 时，手动交换邀请和应答",()=>_ = ManualOffer(target));
    }

    private (Button Button, TextBlock Caption) PairChoice(Panel parent, string icon,string title,string detail,Action action,bool featured=false)
    {
        var row = new DockPanel { LastChildFill=true };
        var tile = IconTile(icon,34,featured);
        tile.Margin=new(0,0,9,0);
        row.Children.Add(tile);
        var arrow=Icon("arrow",15);
        arrow.Margin=new(6,0,0,0);
        arrow.SetResourceReference(Control.ForegroundProperty,"Accent");
        DockPanel.SetDock(arrow,Dock.Right);
        row.Children.Add(arrow);
        var body=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
        body.Children.Add(new TextBlock { Text=title,FontSize=14,FontWeight=FontWeights.SemiBold });
        var caption=new TextBlock { Text=detail,Margin=new(0,3,0,0),TextWrapping=TextWrapping.Wrap };
        caption.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        body.Children.Add(caption);
        row.Children.Add(body);
        var button=new Button { Content=row,HorizontalContentAlignment=HorizontalAlignment.Stretch, Padding=new(9,9,9,9),Margin=new(0,0,0,7) };
        var background=featured?"Tint":"Inset";
        button.SetResourceReference(Control.BackgroundProperty,background);
        AutomationProperties.SetName(button,title);
        button.Click+=(_,_)=>action();
        parent.Children.Add(button);
        return (button, caption);
    }

    private StackPanel Present(string scene,string title,string detail,string icon,bool compact=false)
    {
        codeClock?.Stop();
        dialogScene=scene;
        if(dialog is null)
        {
            var window=dialog=new PopupWindow("CampusLink · 配对设备",480,main)
            { MaxHeight=SystemParameters.WorkArea.Height-28 };
            window.Closed+=(_,_)=>{
                if(dialog!=window) return;
                dialog=null;
                dialogScene="";
                dialogFeedback=null;
                codeClock?.Stop();
                nearbyDiscovery?.Cancel();
                if(attempt is not null) Stop();
            };
            _=main.Dispatcher.BeginInvoke(() => { if(dialog==window && !closed) window.ShowDialog(); });
        }
        var frame=new StackPanel { Margin=new(24,10,24,16) };
        dialog.Content=new ScrollViewer { Content=frame,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        var badge=IconTile(icon,43);
        badge.HorizontalAlignment=HorizontalAlignment.Left;
        if (!compact) frame.Children.Add(badge);
        var heading=new TextBlock { Text=title,FontSize=23,FontWeight=FontWeights.SemiBold,Margin=new(0,10,0,0),Focusable=true };
        AutomationProperties.SetHeadingLevel(heading,AutomationHeadingLevel.Level1);
        if (compact)
        {
            badge.Margin=new(0,0,10,0);
            heading.Margin=new(0);
            heading.VerticalAlignment=VerticalAlignment.Center;
            heading.FocusVisualStyle=null;
            var lead=new DockPanel { Margin=new(0,2,0,2) };
            lead.Children.Add(badge);
            lead.Children.Add(heading);
            frame.Children.Add(lead);
        }
        else frame.Children.Add(heading);
        Caption(frame,detail);
        var body=new StackPanel { Margin=new(0,10,0,0) };
        frame.Children.Add(body);
        var message=new TextBlock { Margin=new(0,8,0,0),TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed };
        message.SetResourceReference(TextBlock.ForegroundProperty,"Soft");
        AutomationProperties.SetLiveSetting(message,AutomationLiveSetting.Polite);
        frame.Children.Add(message);
        dialogFeedback=message;
        if(attempt is not null)
        {
            var row=Actions(frame);
            row.HorizontalAlignment=HorizontalAlignment.Right;
            DialogButton(row,"取消配对","close",CloseDialog).SetResourceReference(FrameworkElement.StyleProperty,"Quiet");
        }
        Focus(heading);
        return body;
    }

    private void Focus(UIElement element) => _=main.Dispatcher.BeginInvoke(DispatcherPriority.Input,
        new Action(() => { if(element.IsVisible) Keyboard.Focus(element); }));

    private void CloseDialog()
    {
        var window=dialog;
        if(window is null) return;
        if(window.IsVisible) window.Close();
        else
        {
            dialog=null;
            dialogScene="";
            dialogFeedback=null;
            codeClock?.Stop();
            nearbyDiscovery?.Cancel();
            if(attempt is not null) Stop();
        }
    }

    private void DismissDialog()
    {
        var window=dialog;
        dialog=null;
        dialogScene="";
        dialogFeedback=null;
        codeClock?.Stop();
        if(window?.IsVisible==true) window.Close();
    }

    private void Feedback(string message,bool isError=false)
    {
        if(dialogFeedback is null) return;
        dialogFeedback.Text=message;
        dialogFeedback.SetResourceReference(TextBlock.ForegroundProperty,isError?"Warn":"Soft");
        Show(dialogFeedback,message.Length>0);
    }

    private void OpenJoinFor(Room? target)
    {
        const string label="8 位配对码或邀请链接";
        var body=Present("join","加入配对","输入配对码，或粘贴在线或离线邀请链接。","enter");
        Caption(body,label);
        var code=new PairCodeInput();
        body.Children.Add(code);
        var input=code.Editor;
        AutomationProperties.SetName(input,label);
        var actions=Actions(body);
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        DialogButton(actions,"粘贴","copy",()=>Paste(input));
        var submit=DialogButton(actions,"加入","arrow",async ()=>await JoinTarget(input.Text,target),true);
        SubmitOnEnter(input,submit);
        Focus(input);
    }

    private void Progress(string detail,bool offerOffline=false)
    {
        Status(detail);
        var body=Present("waiting","正在配对",detail,"link");
        body.Children.Add(new ProgressBar { IsIndeterminate=true,Height=5,Margin=new(0,4,0,5) });
        if(offerOffline) DialogButton(Actions(body),"改用离线配对","link",SwitchToOffline);
        Refresh();
    }

    private void ShowTicket(BrowserPairTicket ticket)
    {
        string link=WebInvitationLink.Workspace+"#code="+ticket.Code;
        Status("等待对方扫码或输入配对码。");
        var body=Present("ticket","邀请另一台设备","让对方用手机相机扫码，或在 CampusLink 中输入配对码。","qr");
        var row=new DockPanel { Margin=new(0,0,0,9) };
        body.Children.Add(row);
        var qr=new Image { Width=146,Height=146,Source=RenderQr(link) };
        RenderOptions.SetBitmapScalingMode(qr,BitmapScalingMode.NearestNeighbor);
        AutomationProperties.SetName(qr,"扫码打开 CampusLink 配对邀请");
        var frame=new Border { Background=Brushes.White,CornerRadius=new(10),Padding=new(6),Child=qr,Margin=new(0,0,17,0) };
        row.Children.Add(frame);
        var meta=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
        row.Children.Add(meta);
        Caption(meta,"8 位配对码");
        var code=new TextBlock { Text=ticket.Code,FontFamily=new("Consolas"),FontSize=29,FontWeight=FontWeights.SemiBold };
        code.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
        meta.Children.Add(code);
        var time=new TextBlock { Margin=new(0,6,0,0) };
        time.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        meta.Children.Add(time);
        void Tick()
        {
            var left=Math.Max(0,Math.Ceiling((ticket.Expires-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())/1000d));
            time.Text=left>0 ? $"剩余 {TimeSpan.FromSeconds(left):mm\\:ss}" : "已到期";
        }
        codeClock=new DispatcherTimer { Interval=TimeSpan.FromSeconds(1) };
        codeClock.Tick+=(_,_)=>Tick();
        Tick();
        codeClock.Start();
        var actions=Actions(body);
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        var fallback=CopyField(body);
        DialogButton(actions,"复制配对码","copy",()=>CopyInvite(ticket.Code,"配对码",fallback));
        DialogButton(actions,"复制配对链接","link",()=>CopyInvite(link,"配对链接",fallback),true);
        Caption(body,"只向你信任的人分享邀请。");
        Refresh();
    }

    private Task<bool> AskConnection(string? name,CancellationToken token)
    {
        string peer=string.IsNullOrWhiteSpace(name)?"对方设备":name;
        Status($"「{peer}」请求连接。");
        Refresh();
        return main.Requests.AskAsync("设备连接请求", $"「{peer}」请求连接。只允许你认识的设备。","允许连接",token);
    }

    private void ShowOffline(BrowserInvitation invite,bool host,string? name=null,bool directUnavailable=false)
    {
        bool auto = host && invite.Direct is not null;
        Status(auto?"等待另一台设备加入。":host?"等待对方发回应答。":"等待对方使用应答建立直连。");
        var body=Present("offline",host?"离线配对":"发送离线应答",
            host ? "无需配对服务。邀请链接 5 分钟内有效。"
                : directUnavailable ? "未能通过 IPv6 自动回传。请复制应答链接发回，不必重新创建邀请。"
                : $"来自「{name}」的邀请。保持此弹窗打开，等待直连。","link");
        Step(body,host?"1":"2",host?"把邀请发给对方":"把应答发回对方");
        Caption(body,host
            ? auto ? "两端用 Windows App 且 IPv6 可达时，应答会自动发回；你只需确认设备。"
                   : "请对方打开邀请，并把应答发回来。"
            : "你只需把应答发回，由邀请方粘贴并连接。");
        string kind=host?"邀请链接":"应答链接";
        var copyRow=Actions(body);
        var fallback=CopyField(body);
        var link=invite.Link();
        DialogButton(copyRow,"复制"+kind,"copy",()=>CopyInvite(link,kind,fallback),!host);
        DialogButton(copyRow,"复制兼容链接","link",()=>CopyInvite(invite.Link(compatible:true),"兼容链接",fallback))
            .ToolTip="对方用旧版 CampusLink 读不了短链接时使用。";
        if(host)
        {
            Step(body,"2",auto?"未自动回传？把对方手动发回的应答粘贴到这里":"收到对方的应答后，粘贴到这里");
            var input=PairField(body,"应答链接",false);
            var actions=Actions(body);
            actions.HorizontalAlignment=HorizontalAlignment.Right;
            DialogButton(actions,"粘贴","copy",()=>Paste(input));
            var submit=DialogButton(actions,"连接","arrow",async()=>await ApplyAnswer(input.Text),true);
            SubmitOnEnter(input,submit);
        }
        Refresh();
    }

    private void OpenDisconnect(RoomPeer peer)
    {
        var body=Present("disconnect","断开连接？",$"将断开与「{peer.Name}」的连接。已保存的文件会保留。","link");
        var actions=Actions(body);
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        DialogButton(actions,"保持连接","check",DismissDialog);
        DialogButton(actions,"断开连接","close",()=>{
            DismissDialog();
            if (Listed(peer) && Ready(peer))
            {
                PauseSavedMember(peer);
                _=peer.Engine.DisconnectByChoiceAsync();
            }
        }).SetResourceReference(FrameworkElement.StyleProperty, "Caution");
    }

    private void ShowFailure(string message,string previousScene,Room? target)
    {
        var body=Present("failure","配对未完成",message,"alert");
        var actions=Actions(body);
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        DialogButton(actions,"返回","rollback",DismissDialog);
        if(previousScene!="offline") DialogButton(actions,"离线配对","link",async()=>await ManualOffer(target),true);
    }

    private static void Step(Panel body,string n,string title)
    {
        var row=new StackPanel { Orientation=Orientation.Horizontal,Margin=new(0,9,0,0) };
        var number=new TextBlock { Text=n,FontWeight=FontWeights.Bold,VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center };
        number.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
        var chip=new Border { Width=23,Height=23,CornerRadius=new(12),Child=number,Margin=new(0,0,8,0) };
        chip.SetResourceReference(Border.BackgroundProperty,"Tint");
        row.Children.Add(chip);
        row.Children.Add(new TextBlock { Text=title,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center });
        body.Children.Add(row);
    }

    private static TextBox PairField(Panel parent,string title,bool caption=true)
    {
        if(caption) Caption(parent,title);
        var field=new TextBox { MaxLength=46_000,Margin=new(0,4,0,0) };
        AutomationProperties.SetName(field,title);
        parent.Children.Add(field);
        return field;
    }
    private static TextBox CopyField(Panel parent)
    {
        var field=new TextBox { IsReadOnly=true, Margin=new(0,6,0,0), Visibility=Visibility.Collapsed };
        AutomationProperties.SetName(field,"手动复制链接或配对码");
        parent.Children.Add(field);
        return field;
    }

    private void CopyInvite(string value,string label,TextBox fallback)
    {
        if(main.CopyPrivate(value,"已复制"+label+"。"))
        {
            fallback.Clear();
            Show(fallback,false);
            Feedback("已复制"+label+"。");
        }
        else
        {
            fallback.Text=value;
            Show(fallback,true);
            fallback.Focus();
            fallback.SelectAll();
            Feedback("剪贴板正被占用，请复制已选中的内容。",true);
        }
    }

    private void Paste(TextBox input)
    {
        input.Focus();
        try
        {
            var value=Clipboard.GetText().Trim();
            if(value.Length==0) Feedback("剪贴板里没有文字。",true);
            else if(value.Length>input.MaxLength) Feedback("内容太长，请只粘贴一条配对链接。",true);
            else { input.Text=value; input.CaretIndex=input.Text.Length; Feedback(""); }
        }
        catch(ExternalException) { Feedback("剪贴板正被占用，请重试。",true); }
    }

    private static void SubmitOnEnter(TextBox input,Button submit)
    {
        void Update(object? sender,TextChangedEventArgs e) => submit.IsEnabled=!string.IsNullOrWhiteSpace(input.Text);
        input.TextChanged+=Update;
        submit.IsEnabled=false;
        submit.IsDefault=true;
    }

    private static Button DialogButton(Panel parent,string label,string icon,Action action,bool primary=false)
    {
        var button=new Button { Margin=new(0,2,6,3) };
        LabelButton(button,label,icon);
        if(primary) button.SetResourceReference(FrameworkElement.StyleProperty,"Primary");
        button.Click+=(_,_)=>action();
        parent.Children.Add(button);
        return button;
    }
    private static void LabelButton(Button button,string label,string icon)
    {
        AutomationProperties.SetName(button,label);
        if(icon.Length==0) { button.Content=label; return; }
        Glyph.SetIcon(button,icon);
        button.Content=label;
    }

    private static Border IconTile(string icon,double size,bool featured=false)
    {
        var mark=Icon(icon,size*.52);
        mark.SetResourceReference(Control.ForegroundProperty,featured?"AccentInk":"Accent");
        var tile=new Border { Width=size,Height=size,CornerRadius=new(10),Child=mark };
        tile.SetResourceReference(Border.BackgroundProperty,featured?"Accent":"Tint");
        return tile;
    }

    private static Glyph Icon(string name,double size) => new()
    {
        Kind=name,Width=size,Height=size,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center
    };
}
