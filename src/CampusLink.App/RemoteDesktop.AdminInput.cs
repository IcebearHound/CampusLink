using System.ComponentModel;

namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    private void AddAdminInputAction(Session s,ContextMenu menu,TextBlock info,Button icon)
    {
        var action=DesktopHud.AddAction(menu,"允许控制管理员应用…","keyboard",()=>_ = ToggleAdminInputAsync(s));
        s.RefreshInputMenu=()=>
        {
            bool active=s.InputHelper?.Active==true;
            action.IsEnabled=s.InputHelper is not null || s.AdminInputAvailable;
            action.Header=active ? "停止控制管理员应用" : s.InputHelper is not null ? "取消管理员授权" :
                s.AdminInputAvailable ? "允许控制管理员应用…" : "管理员控制（需新版控制端和桌面鼠标）";
            info.Text=(active ? "管理员 · " : "")+s.Peer.Name;
            CampusLink.UI.Glyph.SetIcon(icon,active ? "keyboard" : "monitor");
        };
        s.RefreshInputMenu();
    }

    private async Task ToggleAdminInputAsync(Session s)
    {
        if (s.InputHelper is { } running) { running.Stop(); return; }
        if (s!=session || !s.AdminInputAvailable || s.Phase!=Phase.Hosting || s.AwaitingPin ||
            s.StreamHost is not { Running:true } host || s.SharedArea is not { } area ||
            !DesktopInputTarget.IsInteractiveDesktop() || !DesktopInputTarget.CanControl) return;
        if (host.SourceSize is { } measured && (measured.Width!=area.Width || measured.Height!=area.Height))
        { notify("串流画面与主屏幕不匹配，未开启管理员控制。"); return; }

        var helper=s.InputHelper=new StreamInputHelper();
        s.RefreshInputMenu?.Invoke();
        try
        {
            await helper.AuthorizeAsync(s.Peer.Name,()=>
            {
                if (session!=s || !s.AdminInputAvailable || !host.Running || PeerSilence(s)>SilenceTime)
                { helper.Stop(); return; }
                s.RefreshInputMenu?.Invoke();
                if (Send(s,DesktopMessage.StreamAdminInput,[..helper.Grant.ToByteArray(),..new StreamSourceSize(area.Width,area.Height).Encode()]))
                    UpdateStreamDesktopState(s);
            },s.Life.Token);
        }
        catch (OperationCanceledException) { }
        catch (Win32Exception ex) when (ex.NativeErrorCode==1223) { }
        catch (Exception ex) when (StreamFailure(ex))
        {
            if (session==s) notify("管理员控制未启用或已停止。请用当前 Windows 账户确认授权，普通串流可继续使用。");
        }
        finally
        {
            s.InputHelper=null;
            if (session==s)
            {
                s.RefreshInputMenu?.Invoke();
                if (helper.Grant!=Guid.Empty && Send(s,DesktopMessage.StreamAdminInput)) UpdateStreamDesktopState(s);
            }
        }
    }

    // One-byte availability is not authorization. Only a local menu action can
    // start the helper; each confirmation creates a fresh, non-persistent grant.
    private void AdminInputSignal(Session s,ReadOnlySpan<byte> body)
    {
        if (s.AwaitingPin) return;
        if (s.Phase==Phase.Hosting)
        {
            if (body.Length==1 && body[0]<=1)
            {
                s.AdminInputAvailable=body[0]==1;
                if (!s.AdminInputAvailable) s.InputHelper?.Stop();
                s.RefreshInputMenu?.Invoke();
            }
            else if (s.AdminInputAvailable && !s.DesktopPaused && s.InputHelper is { } helper &&
                TryAdminInput(body,helper.Grant,out var input) && PeerSilence(s)<=SilenceTime)
                helper.Post(input);
            return;
        }
        if (s.Phase!=Phase.Viewing || s.StreamViewer is not { StreamClosed:false } viewer) return;
        if (body.IsEmpty) viewer.SetAdminInput(null,null);
        else if (body.Length==20 && StreamSourceSize.Decode(body[16..]) is { } size && !viewer.GameMouse)
        {
            var grant=new Guid(body[..16]);
            if (grant==Guid.Empty) return;
            viewer.SetAdminInput(size,input=>
            {
                if (session!=s || s.StreamViewer!=viewer || s.DesktopPaused) return;
                if (s.Peer.Wire.BufferedBytes>96*1024)
                {
                    if (input.Kind!=DesktopInputKind.Move) End(s,"网络积压过多，已停止键鼠协助。");
                    return;
                }
                Send(s,DesktopMessage.StreamAdminInput,[..grant.ToByteArray(),..input.Encode()]);
            });
        }
    }

    internal static bool TryAdminInput(ReadOnlySpan<byte> body,Guid grant,out DesktopInput input)
    {
        input=default;
        return grant!=Guid.Empty && body.Length==25 && new Guid(body[..16])==grant &&
            DesktopInput.TryRead(body[16..],out input);
    }
}
