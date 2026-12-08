using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Windows.Automation;

namespace CampusLink.App;

internal sealed record RemoteComputer(string Name,string Host,string Mac);

internal sealed class RemoteAccessSettings
{
    private readonly Window main;
    private readonly RemoteDesktop desktop;
    private readonly string targetsFile;
    private readonly IReadOnlyList<RememberedDevice> known;
    private readonly Action<RememberedDevice>? reconnect;
    private readonly ComboBox saved=new() { MinWidth=190,Margin=new(0,6,0,7),DisplayMemberPath=nameof(RemoteComputer.Name) };
    private readonly TextBox name=new() { MaxLength=48 }, host=new() { MaxLength=253 }, mac=new() { MaxLength=23 };
    private readonly StackPanel trusted=new();
    private readonly TextBlock status=new() { TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,0) };
    private List<RemoteComputer> computers=[];
    private bool waking,loaded=true;

    internal RemoteAccessSettings(Window main,string profileRoot,RemoteDesktop desktop,
        IReadOnlyList<RememberedDevice>? known=null,Action<RememberedDevice>? reconnect=null)
    {
        this.main=main; this.desktop=desktop; this.known=known ?? []; this.reconnect=reconnect;
        targetsFile=Path.Combine(profileRoot,"remote-computers.json");
    }

    internal void Show()
    {
        var body=new StackPanel { Margin=new(20) };
        var scroll=new ScrollViewer { Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        scroll.SetResourceReference(Control.BackgroundProperty,"Panel");
        var window=new Window { Title="远程访问 · CampusLink",Owner=main,Icon=main.Icon,Width=555,SizeToContent=SizeToContent.Height,
            MaxHeight=Math.Max(410,SystemParameters.WorkArea.Height-35),WindowStartupLocation=WindowStartupLocation.CenterOwner,
            ShowInTaskbar=false,ResizeMode=ResizeMode.NoResize,
            Content=scroll };
        window.SetResourceReference(Window.BackgroundProperty,"Panel");
        window.SetResourceReference(Window.ForegroundProperty,"Ink");
        window.SetResourceReference(Window.FontFamilyProperty,"BodyFont");

        AddHistory(body,window);
        var manual=new StackPanel {Margin=new(0,7,0,0)};
        body.Children.Add(new Expander {Header="高级 · 手动配置",Content=manual,Margin=new(0,14,0,18)});
        body=manual;
        Note(body,"同一局域网可发送网络唤醒。锁屏登录使用 Windows 远程桌面，请先在目标电脑开启，并通过局域网或 VPN 连接。");
        AutomationProperties.SetName(saved,"常用电脑");
        body.Children.Add(saved);
        Field(body,name,"名称");
        Field(body,host,"远程桌面地址（电脑名、IP，可带端口）");
        Field(body,mac,"唤醒网卡 MAC 地址");
        body.Children.Add(status);
        var actions=new WrapPanel { Margin=new(0,7,0,16) };
        body.Children.Add(actions);
        Add(actions,"Windows 登录",StartRemote,"Primary");
        Add(actions,"唤醒",Wake);
        Add(actions,"保存",SaveComputer);
        Add(actions,"新增",()=> { saved.SelectedIndex=-1; name.Clear(); host.Clear(); mac.Clear(); name.Focus(); },"Quiet");
        Add(actions,"移除",RemoveComputer,"Quiet");
        body=(StackPanel)scroll.Content;
        body.Children.Add(MainWindow.CardHeading("允许免确认的设备","check"));
        Note(body,"信任只能在对方发起协助、你第一次同意时授予。仅在 CampusLink 已连接、Windows 未锁屏并且权限未撤销时免确认。");
        body.Children.Add(trusted);
        saved.SelectionChanged+=(_,_)=> {
            if (saved.SelectedItem is not RemoteComputer c) return;
            name.Text=c.Name; host.Text=c.Host; mac.Text=c.Mac; status.Text="";
        };
        try
        {
            if (File.Exists(targetsFile)) computers=JsonSerializer.Deserialize<List<RemoteComputer>>(File.ReadAllBytes(targetsFile)) ?? [];
            if (computers.Count>24) throw new IOException("常用电脑记录超出限制。");
            RefreshComputers(0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { loaded=false; status.Text="无法读取常用电脑记录，未覆盖原文件。"; }
        ShowTrust();
        window.ShowDialog();
    }

    private void AddHistory(Panel root,Window window)
    {
        root.Children.Add(MainWindow.CardHeading("常用电脑","monitor"));
        if (known.Count==0)
        {
            Note(root,"完成一次新版 Windows 配对后，将自动补齐可用的唤醒和登录资料。");
            return;
        }

        var devices=new ComboBox {ItemsSource=known,DisplayMemberPath="Device.Name",SelectedIndex=0,Margin=new(0,7,0,8)};
        AutomationProperties.SetName(devices,"选择历史设备");
        root.Children.Add(devices);
        var detail=new TextBlock {TextWrapping=TextWrapping.Wrap,Margin=new(0,3,0,6)};
        detail.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        root.Children.Add(detail);
        var row=new WrapPanel();
        root.Children.Add(row);
        var connect=Add(row,"连接",()=>{
            if (devices.SelectedItem is RememberedDevice selected && reconnect is not null)
            { window.Close(); reconnect(selected); }
        },"Primary");
        var wake=Add(row,"唤醒",async ()=>{
            if (waking || devices.SelectedItem is not RememberedDevice selected) return;
            waking=true;
            try
            {
                using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await LocalWake.WakeKnownAsync(selected.Device.Networks,ct.Token);
                detail.Text="已向目标网卡发出唤醒信号。等电脑上线后再连接。";
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Net.NetworkInformation.NetworkInformationException)
            { detail.Text=ex is IOException ? ex.Message : "目前无法发送唤醒信号。"; }
            finally { waking=false; }
        });
        var login=Add(row,"Windows 登录",()=>{
            if (devices.SelectedItem is not RememberedDevice selected || selected.Device.RdpPort<=0) return;
            try
            {
                var info=selected.Device;
                string target=LocalWake.NearbyAddress(info.Networks)?.ToString() ?? info.Computer;
                if (target.Length==0) { detail.Text="尚未得到可用登录地址。请接入相同局域网并重新连接。"; return; }
                if (info.RdpPort!=3389) target+=":"+info.RdpPort;
                detail.Text=OpenWindowsLogin(target);
            }
            catch (System.Net.NetworkInformation.NetworkInformationException)
            { detail.Text="无法读取当前网络。请检查局域网或 VPN。"; }
        });
        void Refresh()
        {
            var selected=(devices.SelectedItem as RememberedDevice)?.Device;
            connect.IsEnabled=selected is not null && reconnect is not null;
            wake.IsEnabled=selected?.Networks.Length>0;
            login.IsEnabled=selected?.RdpPort>0;
            detail.Text=selected?.RdpPort>0 ? "唤醒需同一局域网；Windows 登录需局域网或可信 VPN。" :
                "上次连接时未检测到 Windows 远程桌面。若目标支持，开启后连接一次即可刷新。";
        }
        devices.SelectionChanged+=(_,_)=>Refresh();
        Refresh();
    }

    private void ShowTrust()
    {
        trusted.Children.Clear();
        try
        {
            var list=desktop.Trusted?.Grants ?? [];
            if (list.Count==0) { Note(trusted,"还没有信任设备。"); return; }
            foreach (var grant in list)
            {
                var row=new DockPanel { Margin=new(0,6,0,0) };
                var button=new Button { Content="取消信任" };
                AutomationProperties.SetName(button,"取消信任 "+grant.Name);
                DockPanel.SetDock(button,Dock.Right);
                row.Children.Add(button);
                button.Click+=(_,_)=> {
                    try { desktop.RevokeTrust(grant.Key); ShowTrust(); }
                    catch (IOException ex) { status.Text=ex.Message; }
                };
                Note(row,grant.Name+(grant.Control ? " · 可操作" : " · 仅观看"));
                trusted.Children.Add(row);
            }
        }
        catch (IOException ex) { Note(trusted,ex.Message); }
    }

    private async void Wake()
    {
        if (waking) return;
        if (!LocalWake.TryMac(mac.Text,out _))
        { status.Text="请输入目标电脑网卡的 MAC 地址。"; mac.Focus(); return; }
        waking=true;
        try
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await LocalWake.SendAsync(mac.Text,timeout.Token);
            status.Text="唤醒信号已发出。等待目标电脑上线后再登录。";
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        { status.Text=ex is IOException ? ex.Message : "发送唤醒信号超时。"; }
        finally { waking=false; }
    }

    private void StartRemote()
    {
        if (!TryAddress(host.Text,out var target))
        { status.Text="请填写有效的 Windows 远程桌面地址。"; host.Focus(); return; }
        status.Text=OpenWindowsLogin(target);
    }

    private static string OpenWindowsLogin(string input)
    {
        if (!TryAddress(input,out var target)) return "没有有效的 Windows 远程桌面地址。";
        try
        {
            var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"mstsc.exe")) {UseShellExecute=false};
            start.ArgumentList.Add("/v:"+target);
            using var launched=Process.Start(start);
            return "请在 Windows 远程桌面窗口完成登录。";
        }
        catch (System.ComponentModel.Win32Exception)
        { return "无法打开 Windows 远程桌面连接。请检查系统是否提供此组件。"; }
    }

    internal static bool TryAddress(string input,out string address)
    {
        address="";
        string value=input.Trim();
        if (value.Length is 0 or >253 || value.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not '.' and not ':' and not '-' and not '[' and not ']')) return false;
        if (IPAddress.TryParse(value,out var naked) && naked.AddressFamily==System.Net.Sockets.AddressFamily.InterNetworkV6)
        { address="["+naked+"]"; return true; }
        if (!Uri.TryCreate("rdp://"+value,UriKind.Absolute,out var uri) || uri.Host.Length==0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) || uri.Port==0) return false;
        address=uri.Authority;
        return true;
    }

    private void SaveComputer()
    {
        string display=name.Text.Trim(), input=host.Text.Trim();
        string address="";
        byte[] hardware=[];
        if (display.Length==0) { status.Text="请输入方便识别的名称。"; name.Focus(); return; }
        if (input.Length!=0 && !TryAddress(input,out address))
        { status.Text="远程桌面地址无效。"; host.Focus(); return; }
        if (mac.Text.Trim().Length!=0 && !LocalWake.TryMac(mac.Text,out hardware))
        { status.Text="网卡 MAC 地址无效。"; mac.Focus(); return; }
        if (address.Length==0 && hardware.Length==0)
        { status.Text="请至少填写远程桌面地址或唤醒网卡地址。"; return; }
        var row=new RemoteComputer(display,address,hardware.Length==0 ? "" : Convert.ToHexString(hardware));
        var next=computers.ToList();
        if (saved.SelectedIndex>=0) next[saved.SelectedIndex]=row;
        else if (next.Count<24) next.Add(row);
        else { status.Text="最多可保存 24 台常用电脑。"; return; }
        if (Persist(next)) { RefreshComputers(next.IndexOf(row)); status.Text="已保存常用电脑。"; }
    }

    private void RemoveComputer()
    {
        if (saved.SelectedIndex<0) return;
        var next=computers.ToList();
        next.RemoveAt(saved.SelectedIndex);
        if (Persist(next))
        {
            RefreshComputers(0);
            if (next.Count==0) { name.Clear(); host.Clear(); mac.Clear(); }
            status.Text="已从本机移除。";
        }
    }

    private bool Persist(List<RemoteComputer> next)
    {
        if (!loaded) { status.Text="原设备记录无法读取，未保存改动。"; return false; }
        try
        {
            string stage=targetsFile+".tmp";
            File.WriteAllBytes(stage,JsonSerializer.SerializeToUtf8Bytes(next));
            File.Move(stage,targetsFile,true);
            computers=next;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { status.Text="无法保存本机常用电脑设置。"; return false; }
    }

    private void RefreshComputers(int select)
    {
        saved.ItemsSource=computers;
        saved.Visibility=computers.Count>0 ? Visibility.Visible : Visibility.Collapsed;
        saved.SelectedIndex=computers.Count==0 ? -1 : select;
    }
    private static void Field(Panel root,TextBox input,string title)
    {
        Note(root,title);
        AutomationProperties.SetName(input,title);
        input.Margin=new(0,2,0,5);
        root.Children.Add(input);
    }
    private static void Note(Panel root,string text)
    {
        var label=new TextBlock { Text=text,TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center };
        label.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        root.Children.Add(label);
    }
    private static Button Add(Panel root,string title,Action run,string? style=null)
    {
        var button=new Button { Content=title,Margin=new(0,0,6,4) };
        if (style is not null) button.SetResourceReference(FrameworkElement.StyleProperty,style);
        button.Click+=(_,_)=>run();
        root.Children.Add(button);
        return button;
    }
}
