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
    private readonly Action? showDevices;
    private readonly ComboBox saved=new() { MinWidth=190,Margin=new(0,6,0,7),DisplayMemberPath=nameof(RemoteComputer.Name) };
    private readonly TextBox name=new() { MaxLength=48 }, host=new() { MaxLength=253 }, mac=new() { MaxLength=23 };
    private readonly StackPanel trusted=new();
    private readonly TextBlock trustStatus=new() {TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed};
    private readonly TextBlock status=new() { TextWrapping=TextWrapping.Wrap,Margin=new(0,4,0,0) };
    private List<RemoteComputer> computers=[];
    private bool loaded=true;

    internal RemoteAccessSettings(Window main,string profileRoot,RemoteDesktop desktop,
        IReadOnlyList<RememberedDevice>? known=null,Action? showDevices=null)
    {
        this.main=main; this.desktop=desktop; this.profileRoot=profileRoot; this.known=known ?? []; this.showDevices=showDevices;
        targetsFile=Path.Combine(profileRoot,"remote-computers.json");
    }

    internal void Show()
    {
        var body=new StackPanel {Margin=new(22,8,22,19)};
        var window=new PopupWindow("远程访问 · CampusLink",535,main)
        {
            MaxHeight=SystemParameters.WorkArea.Height-28,
            Content=new ScrollViewer {Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}
        };
        AddOverview(body,window);
        AddShortcutSettings(body,window);
        body.Children.Add(new StreamFirewallPanel(profileRoot));
        if (desktop.LastReport is not null)
        {
            var reports=new WrapPanel { Margin=new(0,10,0,0) };
            body.Children.Add(reports);
            Add(reports,"最近一次会话报告","history",()=>desktop.ShowReport(window));
        }
        var permissions=new StackPanel {Margin=new(0,19,0,0)};
        body.Children.Add(permissions);
        permissions.Children.Add(MainWindow.CardHeading("远程桌面信任","check"));
        Note(permissions,"在远程桌面中打开管理员应用时，本机会自动询问。可在这里撤销已保存的授权。");
        permissions.Children.Add(trusted);
        permissions.Children.Add(trustStatus);
        AddAdvanced(body,window);
        ShowTrust();
        window.ShowDialog();
    }

    private void AddShortcutSettings(Panel root,Window window)
    {
        var row=new StackPanel { Margin=new(0,8,0,0) };
        root.Children.Add(row);
        var toggle=MainWindow.SettingsToggle(row,"keyboard","转发系统快捷键",
            "远程画面有焦点时，Win 等系统快捷键发往对方电脑。会话中更改会短暂重连画面。");
        toggle.IsChecked=desktop.ForwardStreamSystemShortcuts;
        var error=new TextBlock { Visibility=Visibility.Collapsed,TextWrapping=TextWrapping.Wrap,
            Text="无法保存快捷键设置，仍使用原设置。",Margin=new(10,0,10,4) };
        error.SetResourceReference(TextBlock.ForegroundProperty,"Warn");
        row.Children.Add(error);
        window.Activated+=(_,_)=>toggle.IsChecked=desktop.ForwardStreamSystemShortcuts;
        toggle.Click+=(_,_) =>
        {
            bool saved=desktop.TrySetStreamSystemShortcuts(toggle.IsChecked==true);
            toggle.IsChecked=desktop.ForwardStreamSystemShortcuts;
            error.Visibility=saved ? Visibility.Collapsed : Visibility.Visible;
        };
    }

    private void AddOverview(Panel root,Window window)
    {
        var overview=new StackPanel();
        var card=new Border {Child=overview,Padding=new(14)};
        card.SetResourceReference(FrameworkElement.StyleProperty,"WorkspaceState");
        root.Children.Add(card);
        overview.Children.Add(MainWindow.CardHeading("连接时自动唤醒","monitor"));
        Note(overview,"在「设备」里连接已配对的电脑。目标未在线时，CampusLink 会尝试通过同一局域网唤醒，并在上线后继续连接。");
        int ready=known.Count(item=>item.Device.Networks.Length>0);
        var summary=new TextBlock {Text=known.Count==0 ? "尚无已配对的电脑" : $"已配对 {known.Count} 台  ·  已获取 {ready} 台的唤醒资料",
            TextWrapping=TextWrapping.Wrap,FontWeight=FontWeights.SemiBold,Margin=new(0,10,0,3)};
        overview.Children.Add(summary);
        Note(overview,known.Count==0 ? "先与另一台 Windows 电脑配对，无需填写地址。" : "配对后自动获取网卡资料。开机未登录时，可从设备卡打开 Windows 登录；目标端需先开启系统远程桌面。");
        if (showDevices is not null)
        {
            var buttons=new WrapPanel {Margin=new(0,11,0,0)};
            overview.Children.Add(buttons);
            Add(buttons,known.Count==0 ? "前往配对" : "查看已配对设备","arrow",()=>{ window.Close(); showDevices(); });
        }
    }

    private void AddAdvanced(Panel root,Window window)
    {
        var manual=new StackPanel {Margin=new(0,8,0,0)};
        var expander=new Expander {Header=new TextBlock {Text="高级",FontWeight=FontWeights.SemiBold},Content=manual};
        expander.SetResourceReference(Control.ForegroundProperty,"Ink");
        var outline=new Border {BorderThickness=new(0,1,0,0),Padding=new(0,11,0,0),Margin=new(0,16,0,0),Child=expander};
        outline.SetResourceReference(Border.BorderBrushProperty,"Line");
        root.Children.Add(outline);
        manual.Children.Add(MainWindow.CardHeading("手动串流","monitor"));
        Note(manual,"连接自备 Sunshine，或单独启动本机串流主机。");
        var streamActions=new WrapPanel {Margin=new(0,7,0,12)};
        manual.Children.Add(streamActions);
        Add(streamActions,"IPv6 串流…","monitor",()=>new MoonlightWindow(window,profileRoot).Window.ShowDialog());
        manual.Children.Add(MainWindow.CardHeading("手动 Windows 登录","settings"));
        Note(manual,"用于未配对的电脑。填写 MAC 后，仅在 Windows 登录未响应时尝试局域网唤醒。");
        AutomationProperties.SetName(saved,"手动保存的电脑");
        manual.Children.Add(saved);
        Field(manual,name,"名称（保存时使用）");
        Field(manual,host,"远程桌面地址（电脑名或 IP，可带端口）");
        Field(manual,mac,"唤醒网卡 MAC 地址（可选）");
        manual.Children.Add(status);
        var actions=new WrapPanel {Margin=new(0,7,0,0)};
        manual.Children.Add(actions);
        Add(actions,"打开 Windows 登录","enter",()=>ManualLogin(window));
        Add(actions,"保存","check",SaveComputer);
        Add(actions,"新增","plus",()=> { saved.SelectedIndex=-1; name.Clear(); host.Clear(); mac.Clear(); status.Text=""; name.Focus(); },"Quiet");
        Add(actions,"移除","trash",RemoveComputer,"Caution");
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
        { loaded=false; status.Text="无法读取常用电脑记录，未覆盖原文件。"; saved.Visibility=Visibility.Collapsed; }
    }

    internal void AddInputMaintenance(Panel panel)
    {
        if (profileRoot!=Profile.DefaultRoot || !TrustedInputSetup.Enabled) return;
        if (TrustedInputSetup.NeedsUpdate)
        {
            Note(panel,"有新版键鼠助手，可减少管理员控制中断。更新会保留已授权的设备。");
            var update=new Button { Content="更新键鼠助手",Margin=new(0,8,0,0),HorizontalAlignment=HorizontalAlignment.Left };
            Glyph.SetIcon(update,"keyboard");
            panel.Children.Add(update);
            update.Click+=async (_,_) =>
            {
                if (desktop.SessionActive) { ShowTrustError("请先结束远程会话，再更新键鼠助手。"); return; }
                trusted.IsEnabled=false;
                try
                {
                    if (await TrustedInputSetup.UpdateWorkerAsync())
                    {
                        ShowTrust();
                        Note(trusted,"键鼠助手已更新。");
                    }
                }
                catch (Exception ex) when (TrustedInputSetup.Expected(ex))
                { ShowTrustError("未能确认助手更新成功，请结束共享后重试。"); }
                finally { trusted.IsEnabled=true; }
            };
        }
        var remove=RevokeButton("撤销全部管理员授权并移除助手");
        remove.Margin=new(0,8,0,0);
        remove.HorizontalAlignment=HorizontalAlignment.Left;
        panel.Children.Add(remove);
        remove.Click+=async (_,_) =>
        {
            trusted.IsEnabled=false;
            try
            {
                await desktop.StopTrustedInputAsync();
                await TrustedInputSetup.SetAsync(false);
                ShowTrust();
            }
            catch (Exception ex) when (TrustedInputSetup.Expected(ex))
            {
                ShowTrust();
                ShowTrustError("未能移除管理员键鼠助手，请检查 Windows 任务计划程序并重试。");
            }
            finally
            {
                if (TrustedInputSetup.Enabled) desktop.ResumeTrustedInput();
                trusted.IsEnabled=true;
            }
        };
    }

    private void ShowTrust()
    {
        trustStatus.Visibility=Visibility.Collapsed;
        trusted.Children.Clear();
        AddInputMaintenance(trusted);
        try
        {
            var list=desktop.Trusted?.Grants ?? [];
            var streaming=desktop.Trusted?.StreamGrants ?? [];
            if (list.Count==0 && streaming.Count==0) { Note(trusted,"还没有保存远程桌面授权。"); return; }
            foreach (var grant in list)
            {
                var row=new DockPanel { Margin=new(0,6,0,0) };
                var button=RevokeButton();
                AutomationProperties.SetName(button,"取消信任 "+grant.Name);
                DockPanel.SetDock(button,Dock.Right);
                row.Children.Add(button);
                button.Click+=(_,_)=> {
                    try { desktop.RevokeTrust(grant.Key); ShowTrust(); }
                    catch (IOException ex) { ShowTrustError(ex.Message); }
                };
                Note(row,grant.Name+" · 备用远程桌面"+(grant.Control ? "（可操作）" : "（仅观看）"));
                trusted.Children.Add(row);
            }
            foreach (var grant in streaming)
            {
                var row=new DockPanel { Margin=new(0,6,0,0) };
                var button=RevokeButton();
                var clipboard=new CheckBox
                {
                    Content="同步剪贴板",IsChecked=grant.Clipboard==true,VerticalAlignment=VerticalAlignment.Center,
                    ToolTip="下次连接时自动同步剪贴板；文件仍需确认接收"
                };
                AutomationProperties.SetName(button,"取消远程桌面信任 "+grant.Name);
                AutomationProperties.SetName(clipboard,"自动同步剪贴板 "+grant.Name);
                DockPanel.SetDock(button,Dock.Right);
                DockPanel.SetDock(clipboard,Dock.Right);
                row.Children.Add(button);
                row.Children.Add(clipboard);
                button.Click+=async (_,_)=> {
                    trusted.IsEnabled=false;
                    try
                    {
                        await desktop.RevokeStreamTrustAsync(grant);
                        ShowTrust();
                    }
                    catch (Exception ex) when (TrustedInputSetup.Expected(ex))
                    {
                        ShowTrust();
                        ShowTrustError("未能完全撤销信任。请移除管理员键鼠助手以清除授权，并检查设备列表。");
                    }
                    finally { trusted.IsEnabled=true; }
                };
                clipboard.Click+=(_,_)=>
                {
                    bool enabled=clipboard.IsChecked==true;
                    try { desktop.SetTrustedStreamClipboard(grant.Key,enabled); trustStatus.Visibility=Visibility.Collapsed; }
                    catch (IOException ex) { clipboard.IsChecked=!enabled; ShowTrustError(ex.Message); }
                };
                Note(row,grant.Name+" · 远程桌面（可操作）");
                trusted.Children.Add(row);
                if (profileRoot==Profile.DefaultRoot && desktop.CanAutoControl(grant.Key))
                {
                    var admin=RevokeButton("撤销管理员权限");
                    AutomationProperties.SetName(admin,"撤销管理员权限 "+grant.Name);
                    var permission=new DockPanel { Margin=new(0,4,0,6) };
                    DockPanel.SetDock(admin,Dock.Right);
                    permission.Children.Add(admin);
                    Note(permission,"管理员模式 · 连接时自动开启");
                    trusted.Children.Add(permission);
                    admin.Click+=async (_,_) =>
                    {
                        trusted.IsEnabled=false;
                        try
                        {
                            await desktop.RevokeTrustedInputAsync(grant);
                            ShowTrust();
                        }
                        catch (Exception ex) when (TrustedInputSetup.Expected(ex))
                        { ShowTrustError("未能撤销管理员权限，请结束共享后重试。"); }
                        finally { trusted.IsEnabled=true; }
                    };
                }
            }
        }
        catch (IOException ex) { ShowTrustError(ex.Message); }
    }

    private static Button RevokeButton(string label="取消信任")
    {
        var button=new Button {Content=label,Margin=new(8,0,0,0)};
        Glyph.SetIcon(button,"lock");
        button.SetResourceReference(FrameworkElement.StyleProperty,"Caution");
        return button;
    }

    private void ShowTrustError(string message)
    {
        trustStatus.Text=message;
        trustStatus.Visibility=Visibility.Visible;
    }

    private void ManualLogin(Window owner)
    {
        if (!WindowsRemoteLogin.TryAddress(host.Text,out var address))
        { status.Text="请输入有效的 Windows 远程桌面地址。"; host.Focus(); return; }
        string hardware=mac.Text.Trim();
        if (hardware.Length>0 && !LocalWake.TryMac(hardware,out _))
        { status.Text="网卡 MAC 地址无效。"; mac.Focus(); return; }
        status.Text="";
        WindowsRemoteLogin.Show(owner,address,hardware.Length==0 ? null : async ct=>{ await LocalWake.SendAsync(hardware,ct); });
    }

    private void SaveComputer()
    {
        string display=name.Text.Trim(), input=host.Text.Trim();
        string address="";
        byte[] hardware=[];
        if (display.Length==0) { status.Text="请输入方便识别的名称。"; name.Focus(); return; }
        if (input.Length!=0 && !WindowsRemoteLogin.TryAddress(input,out address))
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
    private static void Add(Panel root,string title,string icon,Action run,string? style=null)
    {
        var button=new Button { Content=title,Margin=new(0,0,6,4) };
        Glyph.SetIcon(button,icon);
        if (style is not null) button.SetResourceReference(FrameworkElement.StyleProperty,style);
        button.Click+=(_,_)=>run();
        root.Children.Add(button);
    }
}
