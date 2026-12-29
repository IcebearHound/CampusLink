using System.ComponentModel;

namespace CampusLink.App;

// Host-to-viewer notices only. Older viewers ignore these one-byte messages.
// Only a full grant (nonce and screen size) can switch the input route.
internal enum AdminInputStatus : byte { Waiting=2, NotApproved, TimedOut, Failed, Saving, Interrupted, NotSaved, DisplayMismatch }

// Sample only while the shared desktop is available. The helper's own dialog,
// UAC and minimization must not count as leaving an administrator window.
internal sealed class AdminPromptGate
{
    internal bool AskOnConnect;
    private nint dismissed;
    private long? lastPrompt;

    internal bool ShouldAsk(TimeProvider clock,nint elevated,bool signed)
    {
        if (!AskOnConnect || !signed)
        {
            if (elevated==0) { dismissed=0; return false; }
            if (elevated==dismissed) return false;
        }
        if (lastPrompt is { } last && clock.GetElapsedTime(last)<TimeSpan.FromSeconds(10)) return false;
        lastPrompt=clock.GetTimestamp();
        dismissed=elevated;
        AskOnConnect=false;
        return true;
    }
}

internal sealed partial class RemoteDesktop
{
    internal static CheckBox? AddAdminTrustOption(Panel panel,CheckBox remember,string root)
    {
        if (root!=Profile.DefaultRoot || !remember.IsEnabled || remember.Visibility!=Visibility.Visible) return null;
        var admin=new CheckBox { Content="连接时确认管理员模式（可修改系统设置）",
            Margin=new(20,6,0,0),IsChecked=true,Visibility=Visibility.Collapsed };
        remember.Checked+=(_,_)=>admin.Visibility=Visibility.Visible;
        remember.Unchecked+=(_,_)=>admin.Visibility=Visibility.Collapsed;
        panel.Children.Add(admin);
        return admin;
    }

    private void AddAdminStopAction(Session s,ContextMenu menu,TextBlock info,Button icon,Button more)
    {
        var action=DesktopHud.AddAction(menu,"取消管理员授权","keyboard",()=>
        {
            if (session!=s || s.InputHelper is not { } helper) return;
            s.AutoInputStopped=true;
            helper.Stop();
        });
        s.RefreshInputMenu=()=>
        {
            bool active=s.InputHelper?.Active==true;
            if (s.InputHelper is null) menu.Items.Remove(action);
            else if (!menu.Items.Contains(action)) menu.Items.Add(action);
            more.Visibility=menu.HasItems ? Visibility.Visible : Visibility.Collapsed;
            if (!menu.HasItems) menu.IsOpen=false;
            action.Header=active ? "停止控制管理员应用" : "取消管理员授权";
            info.Text=s.MediaPaused ? "画面已暂停" : active ? "管理员 · "+s.Peer.Name : s.InputHelper is null ? s.Peer.Name :
                s.InputHelper.Automatic ? "连接键鼠助手" : s.InputHelper.Enrolling ? "保存设备授权" : "待本机确认";
            CampusLink.UI.Glyph.SetIcon(icon,active ? "keyboard" : "monitor");
        };
        s.RefreshInputMenu();
    }

    private void AdvertiseInput(Session s,bool available)
    {
        if (s.PreferNormalInput) available=false;
        if (!available)
        {
            s.StreamViewer?.SetAdminInput(null,null);
            ClearInputSigner(s);
        }
        TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,[(byte)(available ? 1 : 0)]);
        if (available && Trusted is not null) TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,[1,2]);
    }

    private static void ClearInputSigner(Session s)
    {
        s.RestoreAdminInput=null;
        s.SignInput=null;
        s.InputSigner?.Dispose();
        s.InputSigner=null;
    }

    internal bool CanAutoControl(string? key)
    {
        if (WorkspaceOwner?.LocalProfilePath!=Profile.DefaultRoot || key is null) return false;
        try { return Trusted?.FindStream(key)!=null && TrustedInputSetup.Allows(key); }
        catch (Exception ex) when (TrustedInputSetup.Expected(ex)) { return false; }
    }

    private void StartTrustedInput(Session s)
    {
        if (session!=s || s.MediaPaused || s.AutoInputStopped || s.InputVideoInactive ||
            !s.SignedInputAvailable || !s.AdminInputAvailable || !CanAutoControl(s.VerifiedKey)) return;
        // A new viewer can advertise while the old pipe is still closing.
        if (s.InputHelper is { Stopped:true }) s.RestartTrustedInput=true;
        else if (s.InputHelper is null) _=StartAdminInputAsync(s,automatic:true);
    }

    private void CheckAdminPrompt(Session s,nint elevated)
    {
        if (s.AutoInputStopped || s.InputHelper is not null || !s.AdminInputAvailable ||
            s.MediaPaused || s.InputVideoInactive || s.SharedArea is null || s.VerifiedKey is null ||
            s.StreamHost is not { Running:true } || PeerSilence(s)>SilenceTime || SessionLocked()) return;
        if (s.AdminPrompt.ShouldAsk(clock,elevated,s.SignedInputAvailable) && !CanAutoControl(s.VerifiedKey))
            _=StartAdminInputAsync(s,automatic:false);
    }

    internal async Task RevokeTrustedInputAsync(StreamGrant grant)
    {
        if (WorkspaceOwner?.LocalProfilePath!=Profile.DefaultRoot || !TrustedInputSetup.Allows(grant.Key)) return;
        // One on-demand worker per account. Release the pipe first, including
        // when editing a different machine's permissions during a stream.
        var previous=session;
        bool resume=previous?.InputHelper?.Automatic==true && previous.VerifiedKey!=grant.Key;
        if (resume || previous?.VerifiedKey==grant.Key) await StopTrustedInputAsync();
        try { await TrustedInputSetup.ChangeAsync(grant,false); }
        finally
        {
            if (previous==session && resume) ResumeTrustedInput();
        }
    }

    internal async Task StopTrustedInputAsync()
    {
        if (session is not { Streaming:true,Phase:Phase.Hosting } s) return;
        s.AutoInputStopped=true;
        if (s.InputHelper is not { } helper) return;
        helper.Stop();
        await helper.Finished.Task.WaitAsync(TimeSpan.FromSeconds(6));
    }

    internal void ResumeTrustedInput()
    {
        if (session is not { Streaming:true,Phase:Phase.Hosting } s) return;
        s.AutoInputStopped=false;
        StartTrustedInput(s);
    }

    private async Task StartAdminInputAsync(Session s,bool automatic)
    {
        if (s!=session || s.InputHelper is not null || s.AutoInputStopped || !s.AdminInputAvailable ||
            s.Phase!=Phase.Hosting || s.AwaitingPin || s.MediaPaused || s.InputVideoInactive ||
            s.StreamHost is not { Running:true } host || s.SharedArea is not { } area ||
            !DesktopInputTarget.IsInteractiveDesktop() || !DesktopInputTarget.CanControl) return;
        if (host.SourceSize is { } measured && (measured.Width!=area.Width || measured.Height!=area.Height))
        {
            notify("串流画面与主屏幕不匹配，未开启管理员控制。");
            TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,[(byte)AdminInputStatus.DisplayMismatch]);
            return;
        }

        var helper=s.InputHelper=new StreamInputHelper();
        var outcome=AdminInputStatus.NotApproved;
        StreamGrant? added=null;
        try
        {
            bool Live()=>session==s && !helper.Stopped && s.AdminInputAvailable && host.Running &&
                !s.InputVideoInactive && PeerSilence(s)<=SilenceTime;
            void Ready()
            {
                if (!Live() || helper.Automatic && (!s.SignedInputAvailable || !CanAutoControl(s.VerifiedKey)))
                { helper.Stop(); return; }
                s.RefreshInputMenu?.Invoke();
                byte[] grant=[..helper.Grant.ToByteArray(),..new StreamSourceSize(area.Width,area.Height).Encode()];
                if (Send(s,DesktopMessage.StreamAdminInput,helper.Automatic ? [..grant,2] : grant)) UpdateStreamDesktopState(s);
            }
            if (!automatic)
            {
                if (!Send(s,DesktopMessage.StreamAdminInput,[(byte)AdminInputStatus.Waiting])) return;
                string? key=s.SignedInputAvailable && Trusted is not null &&
                    WorkspaceOwner?.LocalProfilePath==Profile.DefaultRoot ? s.VerifiedKey : null;
                var offer=new AdminOffer(s.Peer.Name,key,Trusted?.FindStream(key) is not null);
                bool ConfirmTrust()
                {
                    if (!Live() || !s.SignedInputAvailable || key is null || s.VerifiedKey!=key || Trusted is null) return false;
                    added=offer.AddTrust(Trusted);
                    s.RefreshInputMenu?.Invoke();
                    TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,[(byte)AdminInputStatus.Saving]);
                    return true;
                }
                s.RefreshInputMenu?.Invoke();
                await helper.AuthorizeAsync(offer,Ready,s.Life.Token,ConfirmTrust);
                if (!helper.Remembered || !Live() || !s.SignedInputAvailable) return;
                if (!CanAutoControl(key)) throw new IOException();
                s.AutoInputStopped=false;
            }
            var run=helper.ConnectTrustedAsync(s.VerifiedKey!,s.Id,Ready,s.Life.Token);
            s.RefreshInputMenu?.Invoke();
            await run;
        }
        catch (OperationCanceledException) when (helper.Automatic && session==s && !helper.Stopped)
        {
            outcome=AdminInputStatus.Failed;
            notify("管理员键鼠助手未响应，普通串流可继续使用。请检查「远程访问」中的管理员控制设置。");
        }
        catch (OperationCanceledException) when (session==s && !helper.Stopped && !s.Life.IsCancellationRequested)
        {
            outcome=AdminInputStatus.TimedOut;
            notify("管理员授权超时。切回普通窗口后，再打开管理员应用即可重试。");
        }
        catch (OperationCanceledException) { }
        catch (Win32Exception ex) when (ex.NativeErrorCode==1223) { }
        catch (Exception ex) when (helper.Enrolling && !helper.Remembered && TrustedInputSetup.Expected(ex))
        {
            outcome=AdminInputStatus.NotSaved;
            if (session==s) notify("未能保存管理员授权。可选「仅本次允许」，或在「远程访问」检查键鼠助手。");
        }
        catch (Exception ex) when (StreamFailure(ex) || TrustedInputSetup.Expected(ex))
        {
            outcome=AdminInputStatus.Failed;
            if (session==s) notify("管理员控制未启用或已停止。请用当前 Windows 账户确认授权，普通串流可继续使用。");
        }
        finally
        {
            s.InputHelper=null;
            helper.Finished.TrySetResult();
            if (added is not null && !helper.Remembered)
            {
                try { AdminOffer.RollbackTrust(Trusted!,added); }
                catch (IOException) { notify("未能撤销新增的远程桌面信任，请在「远程访问」中核对设备。"); }
            }
            if (session==s)
            {
                s.RefreshInputMenu?.Invoke();
                if (helper.Grant!=Guid.Empty)
                {
                    if (Send(s,DesktopMessage.StreamAdminInput)) UpdateStreamDesktopState(s);
                    if (!helper.Stopped || helper.Overloaded || s.InputVideoInactive && !helper.Automatic)
                        TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,[(byte)AdminInputStatus.Interrupted]);
                }
                else if (!automatic || outcome==AdminInputStatus.Failed)
                    TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,[(byte)outcome]);
                if (s.RestartTrustedInput) { s.RestartTrustedInput=false; StartTrustedInput(s); }
            }
        }
    }

    // Capability messages cannot open a UAC dialog or add a device. Automatic
    // control requires independent checks by the host and the protected worker.
    private void AdminInputSignal(Session s,ReadOnlySpan<byte> body)
    {
        if (s.AwaitingPin) return;
        if (s.Phase==Phase.Hosting)
        {
            if (body.Length==1 && body[0]<=1)
            {
                s.AdminInputAvailable=body[0]==1;
                s.SignedInputAvailable=false;
                if (!s.AdminInputAvailable) s.InputHelper?.Stop();
                s.RefreshInputMenu?.Invoke();
            }
            else if (body is [1,2] && s.AdminInputAvailable && !s.SignedInputAvailable)
            {
                s.SignedInputAvailable=true;
                StartTrustedInput(s);
            }
            else if (s.AdminInputAvailable && s.InputHelper is { } helper && PeerSilence(s)<=SilenceTime)
            {
                if (helper.Automatic)
                {
                    // During a media pause only signed idle pulses and releases
                    // may reach the verifier. Never replay buffered clicks.
                    if (!s.MediaPaused || body.Length==TrustedInputProtocol.PacketSize &&
                        body[24] is 255 or (byte)DesktopInputKind.ReleaseAll) helper.PostSigned(body);
                }
                else if (!s.DesktopPaused && TryAdminInput(body,helper.Grant,out var input) &&
                    (!s.MediaPaused || input.Kind==DesktopInputKind.ReleaseAll)) helper.Post(input);
            }
            return;
        }
        if (s.Phase!=Phase.Viewing) return;
        if (body.IsEmpty)
        {
            s.StreamViewer?.SetAdminInput(null,null);
            if (!s.PreferNormalInput) s.StreamViewer?.ShowInputChoice(null,false);
            ClearInputSigner(s);
            return;
        }
        if (s.StreamViewer is not { StreamClosed:false } viewer) return;
        if (body is [>= (byte)AdminInputStatus.Waiting and <= (byte)AdminInputStatus.DisplayMismatch] &&
            !viewer.GameMouse && !s.PreferNormalInput)
            viewer.ShowAdminStatus((AdminInputStatus)body[0]);
        else if ((body.Length==20 || body.Length==21 && body[20]==2) &&
            StreamSourceSize.Decode(body.Slice(16,4)) is { } size && !viewer.GameMouse && !s.PreferNormalInput)
        {
            var grant=new Guid(body[..16]);
            if (grant==Guid.Empty) return;
            viewer.SetAdminInput(null,null);
            ClearInputSigner(s);
            long sequence=0;
            if (body.Length==21)
            {
                if (Trusted is null) return;
                try { s.InputSigner=Trusted.OpenSigningKey(); }
                catch (Exception ex) when (StreamFailure(ex)) { AdvertiseInput(s,false); return; }
                s.SignInput=Forward;
            }
            s.RestoreAdminInput=Attach;
            Attach(viewer);
            s.SignInput?.Invoke(null);
            void Attach(MoonlightViewer next)
            {
                if (s.InputSigner is not null) ShowInputChoice(s,next);
                next.SetAdminInput(size,input=> { if (s.StreamViewer==next) Forward(input); },automatic:s.InputSigner is not null);
            }
            void Forward(DesktopInput? input)
            {
                if (session!=s || input.HasValue && (s.DesktopPaused || s.MediaPaused ||
                    s.PauseAck is not null && input.Value.Kind!=DesktopInputKind.ReleaseAll)) return;
                if (s.Peer.Wire.BufferedBytes>96*1024)
                {
                    if (input.HasValue && input.Value.Kind!=DesktopInputKind.Move) End(s,"网络积压过多，已停止键鼠协助。");
                    return;
                }
                if (s.InputSigner is { } signer)
                {
                    try { Send(s,DesktopMessage.StreamAdminInput,TrustedInputProtocol.Sign(signer,s.Id,grant,++sequence,input)); }
                    catch (System.Security.Cryptography.CryptographicException) { End(s,"无法验证管理员键鼠输入，已结束共享。"); }
                }
                else if (input is { } value) Send(s,DesktopMessage.StreamAdminInput,[..grant.ToByteArray(),..value.Encode()]);
            }
        }
    }

    private void ShowInputChoice(Session s,MoonlightViewer viewer)
    {
        viewer.ShowInputChoice(()=>
        {
            if (session!=s || s.StreamViewer!=viewer) return;
            s.PreferNormalInput=!s.PreferNormalInput;
            ShowInputChoice(s,viewer);
            AdvertiseInput(s,!viewer.GameMouse);
        },s.PreferNormalInput);
    }

    internal static bool TryAdminInput(ReadOnlySpan<byte> body,Guid grant,out DesktopInput input)
    {
        input=default;
        return grant!=Guid.Empty && body.Length==25 && new Guid(body[..16])==grant &&
            DesktopInput.TryRead(body[16..],out input);
    }
}
