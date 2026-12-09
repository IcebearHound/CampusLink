using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Windows.Interop;

namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    internal static string? StreamingBlocker(Peer peer)
    {
        var wire=peer.Wire;
        if (!wire.LocalStreaming)
            return "本机没有启用串流组件。请使用完整的 CampusLink 安装包，或解压完整便携包后重新连接。";
        if (!wire.RemoteStreaming)
            return "对方未报告串流能力。请确认对方运行的是含串流组件的完整 Windows 版，再重新连接；也可使用原生远程桌面。";
        if (!wire.SupportsTrust)
            return "当前连接无法验证设备身份。请断开后重新连接，再发起新版远程桌面。";
        if (wire.Closed.IsCancellationRequested)
            return peer.CanRepair ? null : "远程桌面通道已断开。请重新连接设备，无需重新配对。";
        return StreamAddress(wire.SelectedAddresses().Remote) is not null ? null :
            "当前网络路径不能用于串流。请通过可互通的局域网或 IPv6 直连后再试，也可改用原生远程桌面。";
    }

    internal static string? StreamAddress(IPAddress? address)
    {
        if (address is null || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Any)) return null;
        if (address.AddressFamily==AddressFamily.InterNetworkV6)
            return address.ScopeId==0 && !address.IsIPv4MappedToIPv6 && !address.IsIPv6LinkLocal && !address.IsIPv6Multicast
                ? FormattableString.Invariant($"[{address}]:{SunshineTarget.DefaultPort}") : null;
        if (address.AddressFamily!=AddressFamily.InterNetwork) return null;
        byte[] bytes=address.GetAddressBytes();
        bool local=IPAddress.IsLoopback(address) || bytes[0]==10 || bytes[0]==172 && bytes[1] is >=16 and <=31 ||
            bytes[0]==192 && bytes[1]==168;
        return local ? FormattableString.Invariant($"{address}:{SunshineTarget.DefaultPort}") : null;
    }

    private void ShowStreamRequest(Session s)
    {
        var window=new PopupWindow("新版远程桌面 · "+s.Peer.Name,428) {ShowInTaskbar=true};
        RemoteDesktopTaskbar.Separate(window);
        var body=new StackPanel {Margin=new(20,10,20,20)};
        window.Content=body;
        s.Window=window;
        s.StreamStatus=StreamLabel("正在联系对方设备…");
        body.Children.Add(s.StreamStatus);
        var buttons=Buttons(body);
        ActionButton(buttons,"结束连接",()=>End(s));
        window.Closed+=(_,_)=> { if (session==s) End(s,close:false); };
        window.Show();
        if (HwndSource.FromHwnd(new WindowInteropHelper(window).Handle) is { } source)
            s.StreamDisplayPower=new(source,awake=>
            {
                if (!awake && session==s) End(s,"本机显示器已关闭，新版远程桌面已结束。");
            });
    }

    private void OfferStream(Peer peer,Guid id,string key)
    {
        if (disposed || peer.Wire.Closed.IsCancellationRequested) return;
        if (session is { } active && active.Id==id && active.Peer==peer) return;
        if (StreamingBlocker(peer) is not null || WorkspaceOwner is null || !DesktopInputTarget.IsInteractiveDesktop() ||
            !DesktopInputTarget.CanControl || (session is { } current && !EndIfExpired(current)) ||
            (peer.LastRequest!=0 && System.Diagnostics.Stopwatch.GetElapsedTime(peer.LastRequest)<TimeSpan.FromSeconds(8)))
        { TrySend(peer,id,DesktopMessage.Decline); return; }
        peer.LastRequest=System.Diagnostics.Stopwatch.GetTimestamp();
        var s=session=new(peer,id,Phase.Approval,clock.GetTimestamp(),streaming:true) {VerifiedKey=key};
        TrySend(peer,id,DesktopMessage.RequestReceived);
        _=Watch(s);
        try
        {
            if (Trusted?.StreamGrants.Any(g=>g.Key==key)==true) { _=StartStreamHost(s,remember:false); return; }
        }
        catch (IOException ex) { notify(ex.Message); }
        var prompt=requests.Create("新版远程桌面请求",out var panel,448);
        s.Window=prompt;
        Caption(panel,"「"+peer.Name+"」请求观看屏幕并操作鼠标和键盘。只允许你认识的设备。仅观看请改用原生远程桌面。");
        var remember=new CheckBox {Content="信任此设备的新版远程桌面（包括键鼠）",Margin=new(0,10,0,0),IsEnabled=Trusted is not null};
        panel.Children.Add(remember);
        var actions=Buttons(panel);
        ActionButton(actions,"拒绝",()=>End(s,decline:true));
        ActionButton(actions,"允许控制",()=>_ = StartStreamHost(s,remember.IsChecked==true),primary:true);
        prompt.Closed+=(_,_)=> { if (session==s && s.Window==prompt) End(s,decline:true,close:false); };
        requests.Show(prompt);
    }

    private async Task StartStreamHost(Session s,bool remember)
    {
        if (session!=s || s.LaunchingStream || WorkspaceOwner is not { } workspace || s.VerifiedKey is not { } key) return;
        if (!DesktopInputTarget.IsInteractiveDesktop() || !DesktopInputTarget.CanControl)
        { End(s,"当前 Windows 桌面不可控制。",decline:true); return; }
        s.LaunchingStream=true;
        s.RequestReceived=true;
        Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
        if (!Send(s,DesktopMessage.RequestReceived,[1])) return;
        var token=s.Life.Token;
        var previous=s.Window;
        var window=new PopupWindow("正在共享 · 新版远程桌面",417)
        {Topmost=true,ShowInTaskbar=true,ShowActivated=false};
        RemoteDesktopTaskbar.Separate(window);
        s.Window=window;
        var body=new StackPanel {Margin=new(20,8,20,20)};
        window.Content=body;
        s.StreamStatus=StreamLabel("正在准备内置 Sunshine · "+s.Peer.Name);
        body.Children.Add(s.StreamStatus);
        ActionButton(Buttons(body),"结束共享",()=>End(s));
        window.Closed+=(_,_)=> { if (session==s && s.Window==window) End(s,close:false); };
        previous?.Close();
        window.Show();
        s.Source=HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle());
        if (s.Source is null || !RegisterHotKey(s.Source.Handle,StopHotkey,0x4003,0x1b))
        { End(s,"无法注册 Ctrl+Alt+Esc，未开启新版共享。",decline:true); return; }
        s.Hotkey=true;
        s.Source.AddHook((IntPtr _,int msg,IntPtr wp,IntPtr lp,ref bool handled)=>
        {
            if (msg==0x0312 && wp.ToInt64()==StopHotkey) {handled=true; End(s,"你已结束新版远程桌面。");}
            return IntPtr.Zero;
        });
        try
        {
            string executable=await new BundledStreaming(workspace.LocalProfilePath).PrepareAsync(BundledStreaming.Host,token);
            var host=await ManagedDesktopHost.StartAsync(workspace.LocalProfilePath,executable,key,token);
            if (session!=s) {host.Dispose(); return;}
            s.StreamHost=host;
            int count=await host.ClientCountAsync(token);
            if (session!=s) return;
            if (count>1) throw new IOException("此设备的串流配置有多个客户端，请改用原生远程桌面。");
            if (remember)
                try { Trusted?.TrustStream(new(key,s.Peer.Name)); }
                catch (IOException ex) { notify(ex.Message); }
            s.AwaitingPin=count==0;
            s.Phase=Phase.Hosting;
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            s.StreamStatus.Text=s.AwaitingPin ? "正在通过当前连接配对 Moonlight…"
                : "正在共享 · "+s.Peer.Name+" · Ctrl+Alt+Esc 停止";
            if (s.AwaitingPin) _=ExpireInitialPairing(s,token);
            Send(s,DesktopMessage.StreamReady,[s.AwaitingPin ? (byte)1 : (byte)0]);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (StreamFailure(ex))
        { if (session==s) End(s,ex is IOException ? ex.Message : "无法启动内置 Sunshine。",decline:s.Phase==Phase.Approval); }
    }

    private async Task ExpireInitialPairing(Session s,CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(2),token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        if (session==s && s.AwaitingPin) End(s,"首次串流配对已超时，请重新发起。");
    }

    private void StreamSignal(Session s,DesktopMessage kind,ReadOnlyMemory<byte> body)
    {
        if (session!=s) return;
        if (kind==DesktopMessage.RequestReceived && s.Phase==Phase.Requesting && !s.RequestReceived && body.IsEmpty)
        {
            s.RequestReceived=true;
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            if (s.StreamStatus is not null) s.StreamStatus.Text="对方已收到请求，等待授权并准备串流…";
        }
        else if (kind==DesktopMessage.RequestReceived && s.Phase==Phase.Requesting && !s.StreamPeerApproved &&
            body.Length==1 && body.Span[0]==1)
        {
            s.RequestReceived=s.StreamPeerApproved=true;
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            if (s.StreamStatus is not null) s.StreamStatus.Text="对方已允许控制，正在准备串流…";
        }
        else if (kind==DesktopMessage.StreamReady && (s.Phase==Phase.Requesting || s.Phase==Phase.Viewing && s.AwaitingPin) &&
            !s.LaunchingStream && body.Length==1 && body.Span[0]<=1)
        {
            if (s.Phase==Phase.Viewing && body.Span[0]!=0) return;
            s.Phase=Phase.Viewing;
            Interlocked.Exchange(ref s.LastHeard,clock.GetTimestamp());
            _=LaunchStreamClient(s,body.Span[0]==1);
        }
        else if (kind==DesktopMessage.StreamPin && s.Phase==Phase.Hosting && s.AwaitingPin &&
            s.StreamPairConfirmation is null && ManagedDesktopHost.DecodePin(body.Span) is { } pin)
            s.StreamPairConfirmation=ConfirmStreamPin(s,pin);
        else if (kind==DesktopMessage.StreamPaired && s.Phase==Phase.Hosting && s.AwaitingPin &&
            s.StreamPairConfirmation is not null && body.IsEmpty)
            _=CompleteStreamPairing(s);
        else if (kind==DesktopMessage.Decline && s.Phase==Phase.Requesting)
            End(s,"对方拒绝了请求，或当前无法共享桌面。请确认对方电脑已解锁且没有其他远程桌面会话，再试一次。",send:false);
        else if (kind==DesktopMessage.End && body.IsEmpty)
            End(s,"对方已结束新版远程桌面。",send:false);
    }

    private async Task<bool> ConfirmStreamPin(Session s,string pin)
    {
        var token=s.Life.Token;
        try
        {
            if (s.StreamHost is { } host && await host.ConfirmPinAsync(pin,s.Peer.Name,token)) return true;
            if (session==s) End(s,"未能确认唯一的 Moonlight 配对请求，请重试。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (StreamFailure(ex))
        { if (session==s) End(s,"首次 Moonlight 配对未完成，请重试。"); }
        return false;
    }

    private async Task CompleteStreamPairing(Session s)
    {
        if (s.StreamHost is not { } host) return;
        var token=s.Life.Token;
        try
        {
            if (s.StreamPairConfirmation is not { } confirmation || !await confirmation || session!=s) return;
            int clients=await host.ClientCountAsync(token);
            if (session!=s || !s.AwaitingPin) return;
            if (clients!=1)
            { End(s,"Sunshine 未完成此设备的配对，请重新发起。"); return; }
            s.AwaitingPin=false;
            s.StreamStatus!.Text="正在共享 · "+s.Peer.Name+" · Ctrl+Alt+Esc 停止";
            Send(s,DesktopMessage.StreamReady,[0]);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (StreamFailure(ex))
        { if (session==s) End(s,"未能确认首次串流配对，请重新发起。"); }
    }

    private async Task LaunchStreamClient(Session s,bool firstPair)
    {
        s.LaunchingStream=true;
        var token=s.Life.Token;
        try
        {
            if (WorkspaceOwner is not { } workspace || StreamAddress(s.Peer.Wire.SelectedAddresses().Remote) is not { } endpoint)
                throw new IOException("当前路由不适合新版远程桌面。请使用 IPv6 或局域网直连。");
            if (s.StreamStatus is not null)
                s.StreamStatus.Text=firstPair ? "正在自动配对 Moonlight。首次配对成功后，在 Moonlight 中点「确定」。" : "正在打开 Moonlight 串流…";
            string path=await new BundledStreaming(workspace.LocalProfilePath).PrepareAsync(BundledStreaming.Client,token);
            token.ThrowIfCancellationRequested();
            var command=MoonlightStream.Command(path,endpoint,firstPair,MoonlightQuality.Adaptive,false);
            string? pin=null;
            if (firstPair)
            {
                pin=RandomNumberGenerator.GetInt32(10000).ToString("D4",CultureInfo.InvariantCulture);
                command.ArgumentList.Add("--pin");
                command.ArgumentList.Add(pin);
            }
            var process=ManagedDesktopProcess.Start(command);
            s.StreamProcess=process;
            s.AwaitingPin=firstPair;
            if (pin is not null && !Send(s,DesktopMessage.StreamPin,Encoding.ASCII.GetBytes(pin))) return;
            if (!firstPair && s.StreamStatus is { } status) status.Text="已打开 Moonlight · 结束连接可随时停止串流";
            await process.Process.WaitForExitAsync(token);
            if (session!=s) return;
            s.StreamProcess=null;
            process.Dispose();
            s.LaunchingStream=false;
            if (firstPair) Send(s,DesktopMessage.StreamPaired);
            else End(s);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (StreamFailure(ex))
        { if (session==s) End(s,ex is IOException ? ex.Message : "无法启动内置 Moonlight。"); }
    }

    internal void RevokeStreamTrust(string key)
    {
        Trusted?.RevokeStream(key);
        if (session is { Streaming:true,VerifiedKey:var active } s && active==key)
            End(s,"已撤销新版远程桌面信任，并结束共享。");
    }

    private static bool StreamFailure(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or Win32Exception or InvalidOperationException or HttpRequestException or
        System.Text.Json.JsonException or CryptographicException or OperationCanceledException;

    private static TextBlock StreamLabel(string text) => new() {Text=text,TextWrapping=TextWrapping.Wrap};
}
