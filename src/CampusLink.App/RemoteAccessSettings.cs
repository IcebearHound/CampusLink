using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed record RemoteComputer(string Name,string Host,string Mac);

internal sealed class RemoteAccessSettings
{
    private readonly Window main;
    private readonly RemoteDesktop desktop;
    private readonly string profileRoot;
    private readonly string targetsFile;
    private readonly IReadOnlyList<RememberedDevice> known;
    private readonly Action<RememberedDevice>? reconnect;
    private readonly ComboBox saved=new() { MinWidth=190,Margin=new(0,6,0,7),DisplayMemberPath=nameof(RemoteComputer.Name) };
    private readonly TextBox name=new() { MaxLength=48 }, host=new() { MaxLength=253 }, mac=new() { MaxLength=23 };
    private readonly StackPanel trusted=new();
    private readonly CheckBox manualLogin=new() { Content="唤醒后进入 Windows 登录" };
    private readonly CancellationTokenSource lifetime=new();
    private readonly TextBlock status=new() { TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,0) };
    private List<RemoteComputer> computers=[];
    private bool waking,loaded=true;

    internal RemoteAccessSettings(Window main,string profileRoot,RemoteDesktop desktop,
        IReadOnlyList<RememberedDevice>? known=null,Action<RememberedDevice>? reconnect=null)
    {
        this.main=main; this.desktop=desktop; this.profileRoot=profileRoot; this.known=known ?? []; this.reconnect=reconnect;
        targetsFile=Path.Combine(profileRoot,"remote-computers.json");
    }

    internal void Show()
    {
        var body=new StackPanel { Margin=new(20,8,20,20) };
        var scroll=new ScrollViewer { Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        var window=new PopupWindow("远程访问 · CampusLink",555,main)
        { MaxHeight=Math.Max(410,SystemParameters.WorkArea.Height-35), Content=scroll };

        window.Closed+=(_,_)=>lifetime.Cancel();
        AddHistory(body,window);
        var streaming=new StackPanel { Margin=new(0,15,0,0) };
        body.Children.Add(streaming);
        streaming.Children.Add(MainWindow.CardHeading("手动串流设置","monitor"));
        Note(streaming,"已配对设备优先用工作台的「新版远程桌面」。自备 Sunshine 主机可在这里手动填写地址。");
        var streamActions=new WrapPanel { Margin=new(0,7,0,0) };
        streaming.Children.Add(streamActions);
        Add(streamActions,"IPv6 串流…","monitor",()=>new MoonlightWindow(window,profileRoot).Window.ShowDialog());
        var manual=new StackPanel {Margin=new(0,7,0,0)};
        body.Children.Add(new Expander {Header="高级 · 手动配置",Content=manual,Margin=new(0,14,0,18)});
        body=manual;
        Note(body,"同一局域网可发送网络唤醒。锁屏登录使用 Windows 远程桌面，请先在目标电脑开启，并通过局域网或 VPN 连接。");
        AutomationProperties.SetName(saved,"常用电脑");
        body.Children.Add(saved);
        Field(body,name,"名称");
        Field(body,host,"远程桌面地址（电脑名、IP，可带端口）");
        Field(body,mac,"唤醒网卡 MAC 地址");
        body.Children.Add(manualLogin);
        body.Children.Add(status);
        var actions=new WrapPanel { Margin=new(0,7,0,16) };
        body.Children.Add(actions);
        var wakeAction=Add(actions,"唤醒","enter",Wake,"Primary");
        manualLogin.Checked+=(_,_)=>wakeAction.Content="唤醒并登录";
        manualLogin.Unchecked+=(_,_)=>wakeAction.Content="唤醒";
        Add(actions,"保存","check",SaveComputer);
        Add(actions,"新增","plus",()=> { saved.SelectedIndex=-1; name.Clear(); host.Clear(); mac.Clear(); name.Focus(); },"Quiet");
        Add(actions,"移除","trash",RemoveComputer,"Caution");
        body=(StackPanel)scroll.Content;
        body.Children.Add(MainWindow.CardHeading("已授权的屏幕和键鼠","check"));
        Note(body,"在远程请求中可授权指定屏幕和键鼠权限。已配对设备的主屏幕免确认（仅观看）可在「设备」中随时关闭。");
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
        var connect=Add(row,"连接","link",()=>{
            if (devices.SelectedItem is RememberedDevice selected && reconnect is not null)
            { window.Close(); reconnect(selected); }
        },"Primary");
        var wake=Add(row,"唤醒","enter",async ()=>{
            if (waking || devices.SelectedItem is not RememberedDevice selected) return;
            waking=true;
            try
            {
                using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await LocalWake.WakeKnownAsync(selected.Device.Networks,ct.Token);
                detail.Text="已向目标网卡发出唤醒信号。等电脑上线后再连接。";
                if (selected.WakeLogin && selected.Device.RdpPort>0)
                {
                    string target=LocalWake.NearbyAddress(selected.Device.Networks)?.ToString() ?? selected.Device.Computer;
                    if (target.Length>0)
                    {
                        if (selected.Device.RdpPort!=3389) target+=":"+selected.Device.RdpPort;
                        detail.Text=await OpenWhenReady(target);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Net.NetworkInformation.NetworkInformationException)
            { detail.Text=ex is IOException ? ex.Message : "目前无法发送唤醒信号。"; }
            finally { waking=false; }
        });
        void Refresh()
        {
            var selected=devices.SelectedItem as RememberedDevice;
            connect.IsEnabled=selected is not null && reconnect is not null;
            wake.IsEnabled=selected?.Device.Networks.Length>0;
            var logon=selected?.WakeLogin==true && selected.Device.RdpPort>0;
            wake.Content=logon ? "唤醒并登录" : "唤醒";
            detail.Text=logon ? "目标上线后，Windows 会要求输入它的账户和密码。" :
                "唤醒需要同一局域网。要唤醒后登录，请先在目标电脑开启 Windows 远程桌面，并在协助授权里勾选该选项。";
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
            var streaming=desktop.Trusted?.StreamGrants ?? [];
            if (list.Count==0 && streaming.Count==0) { Note(trusted,"还没有保存远程桌面授权。"); return; }
            foreach (var grant in list)
            {
                var row=new DockPanel { Margin=new(0,6,0,0) };
                var button=new Button { Content="取消信任" };
                Glyph.SetIcon(button,"lock");
                button.SetResourceReference(FrameworkElement.StyleProperty,"Caution");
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
            foreach (var grant in streaming)
            {
                var row=new DockPanel { Margin=new(0,6,0,0) };
                var button=new Button { Content="取消信任" };
                Glyph.SetIcon(button,"lock");
                button.SetResourceReference(FrameworkElement.StyleProperty,"Caution");
                AutomationProperties.SetName(button,"取消新版远程桌面信任 "+grant.Name);
                DockPanel.SetDock(button,Dock.Right);
                row.Children.Add(button);
                button.Click+=(_,_)=> {
                    try { desktop.RevokeStreamTrust(grant.Key); ShowTrust(); }
                    catch (IOException ex) { Note(trusted,ex.Message); }
                };
                Note(row,grant.Name+" · 新版远程桌面（可操作）");
                trusted.Children.Add(row);
            }
        }
        catch (IOException ex) { Note(trusted,ex.Message); }
    }

    private async void Wake()
    {
        if (waking) return;
        bool canWake=LocalWake.TryMac(mac.Text,out _);
        if (!canWake && manualLogin.IsChecked!=true)
        { status.Text="请输入目标电脑网卡的 MAC 地址。"; mac.Focus(); return; }
        waking=true;
        try
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (canWake)
            {
                await LocalWake.SendAsync(mac.Text,timeout.Token);
                status.Text="唤醒信号已发出，等待目标电脑上线。";
            }
            if (manualLogin.IsChecked==true) status.Text=await OpenWhenReady(host.Text);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        { status.Text=ex is IOException ? ex.Message : "发送唤醒信号超时。"; }
        finally { waking=false; }
    }

    private async Task<string> OpenWhenReady(string input)
    {
        if (!TryAddress(input,out var target) || !Uri.TryCreate("rdp://"+target,UriKind.Absolute,out var uri))
            return "没有有效的 Windows 登录地址。";
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                using var socket=new System.Net.Sockets.TcpClient();
                using var probe=CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                probe.CancelAfter(TimeSpan.FromSeconds(2));
                await socket.ConnectAsync(uri.DnsSafeHost,uri.Port>0 ? uri.Port : 3389,probe.Token);
                if (!timeout.IsCancellationRequested) return OpenWindowsLogin(target);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException) { }
            try { await Task.Delay(1000,timeout.Token); }
            catch (OperationCanceledException) { break; }
        }
        return "目标的 Windows 登录尚不可用。请检查网络和远程桌面设置。";
    }

    private static string OpenWindowsLogin(string input)
    {
        if (!TryAddress(input,out var target)) return "没有有效的 Windows 远程桌面地址。";
        try
        {
            var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"mstsc.exe")) {UseShellExecute=false};
            start.ArgumentList.Add("/v:"+target);
            start.ArgumentList.Add("/prompt");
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
    private static Button Add(Panel root,string title,string icon,Action run,string? style=null)
    {
        var button=new Button { Content=title,Margin=new(0,0,6,4) };
        Glyph.SetIcon(button,icon);
        if (style is not null) button.SetResourceReference(FrameworkElement.StyleProperty,style);
        button.Click+=(_,_)=>run();
        root.Children.Add(button);
        return button;
    }
}
