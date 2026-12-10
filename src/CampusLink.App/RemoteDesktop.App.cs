using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpGen.Runtime;

namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    private void OfferApp(Session s)
    {
        if (!RemoteAppCapture.Supported)
        {
            Send(s,DesktopMessage.AppUnavailable,[2]);
            End(s,send:false);
            return;
        }
        s.AppForeground=RemoteAppWindows.Foreground;
        var window=requests.Create("远程应用请求",out var body,444);
        s.Window=window;
        Caption(body,$"「{s.Peer.Name}」想查看你当前打开的应用。允许后，对方可看到可共享的窗口标题，并选择其中一个观看。");
        Caption(body,"不会共享整个桌面，也不会授予键鼠、文件或剪贴板权限。");
        var buttons=Buttons(body);
        ActionButton(buttons,"拒绝",()=>End(s,decline:true));
        ActionButton(buttons,"允许选择窗口",()=>ShareAppList(s,body),primary:true);
        window.Closed+=(_,_)=> { if (s.Window==window) End(s,decline:s.Phase==Phase.Approval,close:false); };
        requests.Show(window);
        if (s.Peer.Wire.SupportsRequestReceipt) TrySend(s.Peer,s.Id,DesktopMessage.RequestReceived);
        _=Watch(s);
    }

    private void ShareAppList(Session s,StackPanel body)
    {
        if (session!=s || s.Phase!=Phase.Approval || EndIfExpired(s)) return;
        if (!DesktopInputTarget.IsInteractiveDesktop()) { End(s,"当前 Windows 会话无法共享应用。",decline:true); return; }

        // HWNDs and process identities stay on the host. Only this approved snapshot can be picked.
        var targets=RemoteAppWindows.List(s.AppForeground);
        if (targets.Length==0)
        {
            Send(s,DesktopMessage.AppUnavailable,[0]);
            End(s,"没有可共享的窗口，请先打开一个应用。",send:false);
            return;
        }
        body.Children.Clear();
        Caption(body,$"「{s.Peer.Name}」正在从你允许的列表中选择一个窗口。");
        ActionButton(Buttons(body),"取消共享",()=>End(s));
        s.AppTargets=targets;
        s.Phase=Phase.AppPicking;
        s.LastHeard=clock.GetTimestamp();
        Send(s,DesktopMessage.AppCatalog,JsonSerializer.SerializeToUtf8Bytes(targets.Select(t=>t.Entry).ToArray()));
    }

    private void PickApp(Session s,RemoteAppWindows.Entry entry)
    {
        if (session!=s || s.Phase!=Phase.AppPicking || EndIfExpired(s)) return;
        s.AppChoice=entry;
        s.Phase=Phase.AppOpening;
        s.LastHeard=clock.GetTimestamp();
        Span<byte> id=stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(id,entry.Id);
        Send(s,DesktopMessage.AppPick,id);
    }

    private bool AppSignal(Session s,DesktopMessage kind,ReadOnlyMemory<byte> body)
    {
        if (kind==DesktopMessage.AppCatalog)
        {
            if (s.AppInitiator && s.Phase==Phase.Requesting && !body.IsEmpty)
            {
                var entries=ReadAppCatalog(body.Span);
                if (entries is null) { End(s,"对方发送的应用列表无效。"); return true; }
                s.Phase=Phase.AppPicking;
                s.LastHeard=clock.GetTimestamp();
                s.AppPicker?.ShowEntries(entries);
            }
        }
        else if (kind==DesktopMessage.AppPick)
        {
            if (!s.AppInitiator && s.Phase==Phase.AppPicking && body.Length==sizeof(int) && s.AppTargets is { } options)
            {
                if (EndIfExpired(s)) return true;
                int choice=BinaryPrimitives.ReadInt32LittleEndian(body.Span);
                var target=options.FirstOrDefault(t=>t.Entry.Id==choice);
                if (target is not null) _=HostApp(s,target);
            }
        }
        else if (kind==DesktopMessage.AppStarted)
        {
            if (s.AppInitiator && s.Phase==Phase.AppOpening && s.AppChoice is { } choice &&
                body.Length is 0 or RemoteAppWindows.IconBytes && !EndIfExpired(s))
                ShowAppViewer(s,choice,body.IsEmpty ? null : body.ToArray());
        }
        else if (kind==DesktopMessage.AppPaused)
        {
            if (s.AppInitiator && s.Phase==Phase.Viewing && body.IsEmpty) s.Viewer?.AppPaused();
        }
        else if (kind==DesktopMessage.AppUnavailable)
        {
            if (s.AppInitiator && body.Length==1 && body.Span[0]<=2)
                End(s,body.Span[0] switch
                {
                    0=>"对方当前没有可共享的应用窗口。",
                    2=>"对方电脑不支持 Windows 应用窗口采集。",
                    _=>"目标应用已关闭或无法继续共享，请重新选择。"
                },send:false);
        }
        else return false;
        return true;
    }

    internal static RemoteAppWindows.Entry[]? ReadAppCatalog(ReadOnlySpan<byte> body)
    {
        try
        {
            var entries=JsonSerializer.Deserialize<RemoteAppWindows.Entry[]>(body);
            return entries is { Length:>0 and <=RemoteAppWindows.Limit } &&
                entries.All(x=>x is not null && x.Id is >0 and <=RemoteAppWindows.Limit &&
                    x.App is {Length:>0 and <=RemoteAppWindows.NameLimit} &&
                    x.Title is {Length:>0 and <=RemoteAppWindows.TitleLimit}) &&
                entries.Select(x=>x.Id).Distinct().Count()==entries.Length ? entries : null;
        }
        catch (JsonException) { return null; }
    }

    private void ShowAppViewer(Session s,RemoteAppWindows.Entry choice,byte[]? icon)
    {
        var viewer=new DesktopViewer(s.Peer.Name,_=>{},_=>false,()=>End(s),_=>{},_=>{},_=>{},
            (choice.Title,"CampusLink.RemoteApp."+s.Id.ToString("N"),RemoteAppWindows.BadgedIcon(icon)));
        var picker=s.Window;
        s.Window=s.Viewer=viewer;
        s.AppPicker=null;
        s.LastHeard=clock.GetTimestamp();
        s.Phase=Phase.Viewing;
        BeginMetrics(s);
        viewer.Closed+=(_,_)=> { if (s.Window==viewer) End(s,close:false); };
        viewer.DisplayPowerChanged+=awake=>
        {
            if (session==s) Send(s,DesktopMessage.ViewerDisplay,[(byte)(awake ? 1 : 0)]);
        };
        viewer.Accepted(false,false);
        viewer.Show();
        picker?.Close();
        if (viewer.DisplayAwake==false) Send(s,DesktopMessage.ViewerDisplay,[0]);
    }

    private async Task HostApp(Session s,RemoteAppWindows.Target target)
    {
        s.Phase=Phase.AppOpening;
        s.LastHeard=clock.GetTimestamp();
        s.AppTargets=null;
        var ct=s.Life.Token;
        try
        {
            if (!target.Available || !DesktopInputTarget.IsInteractiveDesktop()) throw new IOException("应用窗口已不可用。");
            var icon=await Task.Run(()=>RemoteAppWindows.ReadIcon(target),ct);
            if (session!=s || EndIfExpired(s)) return;
            if (!target.Available) throw new IOException("应用窗口已不可用。");
            if (!ShowSharingStatus(s,null,false,"正在共享应用："+target.Entry.Title)) return;
            s.Phase=Phase.Hosting;
            s.LastHeard=clock.GetTimestamp();
            s.Peer.LastRequest=0;
            if (!Send(s,DesktopMessage.AppStarted,icon ?? [])) return;
            var stream=s.Stream=new DesktopStream(metrics:BeginMetrics(s));
            await Task.Factory.StartNew(()=>stream.RunWindow(target,s.Peer.Wire,s.Id,ct),
                CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ExternalException or SharpGenException or InvalidOperationException or ArgumentException)
        {
            if (session!=s) return;
            System.Diagnostics.Debug.WriteLine(ex);
            Send(s,DesktopMessage.AppUnavailable,[1]);
            End(s,"应用窗口已关闭或无法继续共享。",send:false);
        }
    }
}
