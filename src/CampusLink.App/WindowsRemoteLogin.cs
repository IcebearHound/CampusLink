using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CampusLink.App;

internal static class WindowsRemoteLogin
{
    internal static bool TryAddress(string input,out string address)
    {
        address="";
        string value=input.Trim();
        if (value.Length is 0 or >253 || value.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not '.' and not ':' and not '-' and not '[' and not ']')) return false;
        if (IPAddress.TryParse(value,out var naked) && naked.AddressFamily==AddressFamily.InterNetworkV6)
        { address="["+naked+"]"; return true; }
        if (!Uri.TryCreate("rdp://"+value,UriKind.Absolute,out var uri) || uri.Host.Length==0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) || uri.Port==0) return false;
        address=uri.Authority;
        return true;
    }

    internal static void Show(Window owner,string input,Func<CancellationToken,Task>? wake)
    {
        if (!TryAddress(input,out var target)) return;
        var uri=new Uri("rdp://"+target);
        using var lifetime=new CancellationTokenSource();
        var dialog=new PopupWindow("Windows 登录",410,owner);
        var body=new StackPanel {Margin=new(20,8,20,20)};
        var status=new TextBlock {Text="正在检查 Windows 登录是否可用…",TextWrapping=TextWrapping.Wrap,Margin=new(0,3,0,12)};
        var close=new Button {Content="取消",HorizontalAlignment=HorizontalAlignment.Right};
        close.Click+=(_,_)=>dialog.Close();
        body.Children.Add(status);
        body.Children.Add(close);
        dialog.Content=body;
        dialog.Closed+=(_,_)=>lifetime.Cancel();
        dialog.Loaded+=async (_,_)=>{
            var ct=lifetime.Token;
            try
            {
                if (!await IsReachable(uri,ct))
                {
                    if (wake is null) throw new IOException("Windows 登录未响应。请检查地址、网络和目标电脑的远程桌面设置。");
                    await wake(ct);
                    status.Text="已发送局域网唤醒信号，正在等待 Windows 登录…";
                    using var online=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    online.CancelAfter(TimeSpan.FromSeconds(40));
                    try
                    {
                        do { await Task.Delay(1500,online.Token); }
                        while (!await IsReachable(uri,online.Token));
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    { throw new IOException("发送唤醒信号后，Windows 登录仍未响应。请检查目标电脑的网络唤醒和远程桌面设置。"); }
                }
                ct.ThrowIfCancellationRequested();
                var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"mstsc.exe")) {UseShellExecute=false};
                start.ArgumentList.Add("/v:"+target);
                start.ArgumentList.Add("/prompt");
                using var launched=Process.Start(start);
                dialog.Close();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or NetworkInformationException or System.ComponentModel.Win32Exception)
            {
                if (ct.IsCancellationRequested) return;
                status.Text=ex is IOException ? ex.Message : "无法打开 Windows 登录。请检查本机是否提供远程桌面连接，以及网络是否可用。";
                close.Content="关闭";
            }
        };
        dialog.ShowDialog();
    }

    private static async Task<bool> IsReachable(Uri uri,CancellationToken ct)
    {
        using var probe=CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var client=new TcpClient();
            await client.ConnectAsync(uri.DnsSafeHost,uri.Port>0 ? uri.Port : 3389,probe.Token);
            return true;
        }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }
}
