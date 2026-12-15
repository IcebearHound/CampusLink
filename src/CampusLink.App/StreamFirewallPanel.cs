using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

// Inspect on the host, never elevate in response to a message from a remote computer.
internal sealed class StreamFirewallPanel : StackPanel
{
    private readonly string root;
    private readonly TextBlock detail=new() { Text="正在检查公用和专用网络…",TextWrapping=TextWrapping.Wrap };
    private readonly Button action=new() { Content="重新检测",IsEnabled=false,Margin=new(10,0,0,5) };
    private readonly bool hideWhenReady;
    private bool repair;

    internal StreamFirewallPanel(string root,bool hideWhenReady=false)
    {
        this.root=root;
        this.hideWhenReady=hideWhenReady;
        Margin=new(0,14,0,0);
        var header=new DockPanel();
        DockPanel.SetDock(action,Dock.Right);
        header.Children.Add(action);
        header.Children.Add(MainWindow.CardHeading("串流防火墙","lock"));
        Children.Add(header);
        detail.SetResourceReference(StyleProperty,"Low");
        AutomationProperties.SetLiveSetting(detail,AutomationLiveSetting.Polite);
        Children.Add(detail);
        action.Click+=async (_,_)=>await RefreshAsync(repair);
        Loaded+=async (_,_)=>await RefreshAsync(false);
    }

    private async Task RefreshAsync(bool apply)
    {
        action.IsEnabled=false;
        detail.Text=apply ? "请在本机确认 Windows 管理员授权…" : "正在检查公用和专用网络…";
        string? result=apply ? await StreamFirewall.RepairAsync(root) : null;
        var state=await StreamFirewall.InspectAsync(root);
        ShowState(state,result);
    }

    internal void ShowState(StreamFirewallState? state,string? result=null)
    {
        if (hideWhenReady && state is { Missing:StreamProfiles.None } && result is null)
        {
            Visibility=Visibility.Collapsed;
            return;
        }
        repair=state is { CanRepair:true } && string.Equals(root,Profile.DefaultRoot,StringComparison.OrdinalIgnoreCase);
        action.Content=repair ? "一键修复" : "重新检测";
        Glyph.SetIcon(action,repair ? "settings" : "radar");
        AutomationProperties.SetName(action,repair ? "修复串流防火墙" : "重新检测串流防火墙");
        detail.Text=result ?? state?.Summary ?? "未能读取 Windows 防火墙，请联系管理员检查。";
        if (repair) detail.Text+=" 管理员确认后，仅允许内置 Sunshine 通过串流端口接收入站连接。来源地址不限，不开放管理页。";
        else if (state is { CanRepair:true }) detail.Text+=" 自定义配置请手动检查规则。";
        action.ToolTip="公用和专用网络 · TCP "+StreamFirewall.TcpPorts+" · UDP "+StreamFirewall.UdpPorts;
        action.IsEnabled=true;
    }
}
