using System.ComponentModel;

namespace CampusLink.App;

// Host-to-viewer notices only. Older viewers ignore these one-byte messages.
// Only a full grant (nonce and screen size) can switch the input route.
internal enum AdminInputStatus : byte { Waiting=2, NotApproved, TimedOut, Failed, Saving, Interrupted, NotSaved, DisplayMismatch, Restoring }

// One retry budget per approved session. Opening a pipe is not proof that the
// worker is healthy: it can exit on its first packet. Only stable use resets it.
internal sealed class TrustedInputRecovery
{
    private int attempts;
    private long? granted, interrupted;
    internal bool Pending=>interrupted.HasValue;
    internal bool Due(TimeProvider clock)=>interrupted is { } since &&
        clock.GetElapsedTime(since)>=TimeSpan.FromSeconds(1<<(attempts-1));
    internal void Granted(TimeProvider clock)=>granted=clock.GetTimestamp();
    internal void Cancel()=>interrupted=granted=null;

    internal bool Schedule(TimeProvider clock,StreamInputHelper helper)
    {
        if (!helper.Automatic || !helper.UnexpectedExit) return false;
        if (granted is { } start && clock.GetElapsedTime(start)>=TimeSpan.FromSeconds(30)) attempts=0;
        Cancel();
        if (attempts>=3) return false;
        attempts++;
        interrupted=clock.GetTimestamp();
        return true;
    }
}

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
    private const int OneTimeInputSize=16+9; // grant and encoded DesktopInput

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
            if (session!=s) return;
            s.AutoInputStopped=true;
            CancelInputRecovery(s);
            s.InputHelper?.Stop();
        });
        s.RefreshInputMenu=()=>
        {
            bool active=s.InputHelper?.Active==true;
            bool recovering=s.InputRecovery.Pending;
            if (s.InputHelper is null && !recovering) menu.Items.Remove(action);
            else if (!menu.Items.Contains(action)) menu.Items.Add(action);
            more.Visibility=menu.HasItems ? Visibility.Visible : Visibility.Collapsed;
            if (!menu.HasItems) menu.IsOpen=false;
            action.Header=active || recovering ? "停止控制管理员应用" : "取消管理员授权";
            info.Text=s.MediaPaused ? "画面已暂停" : recovering ? "正在恢复管理员键鼠" :
                active ? "管理员 · "+s.Peer.Name : s.InputHelper is null ? s.Peer.Name :
                s.InputHelper.Automatic ? "连接管理员键鼠" : s.InputHelper.Enrolling ? "保存设备授权" : "待本机确认";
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
        s.ViewerGrant=Guid.Empty;
        lock (s.InputSendLock)
        {
            s.SignInput=null;
            s.InputSigner?.Dispose();
            s.InputSigner=null;
        }
    }

    // Keep the worker's five-second watchdog independent of dispatcher
    // stalls. Peer liveness still requires real desktop traffic, never
    // these input-only pulses.
    private async Task WatchInputPipe(Session s,CancellationToken token)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (session!=s) return;
                if (PeerSilence(s)>SilenceTime) continue;
                if (s.Phase==Phase.Viewing) s.SignInput?.Invoke(null);
                else if (s.Phase==Phase.Hosting && s.InputHelper is { Active:true, Automatic:false } helper)
                    helper.Post(s.DesktopPaused ? new DesktopInput(DesktopInputKind.ReleaseAll) : null);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal bool CanAutoControl(string? key)
    {
        if (WorkspaceOwner?.LocalProfilePath!=Profile.DefaultRoot || key is null) return false;
        try { return Trusted?.FindStream(key)!=null && TrustedInputSetup.Allows(key); }
        catch (Exception ex) when (TrustedInputSetup.Expected(ex)) { return false; }
    }

    private void CancelInputRecovery(Session s)
    {
        s.RestartTrustedInput=false;
        if (!s.InputRecovery.Pending) return;
        s.InputRecovery.Cancel();
        TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput);
        s.RefreshInputMenu?.Invoke();
    }

    private void StartTrustedInput(Session s)
    {
        if (session!=s || s.Life.IsCancellationRequested || s.MediaPaused || s.AutoInputStopped || s.InputVideoInactive ||
            !s.SignedInputAvailable || !s.AdminInputAvailable || s.InputRecovery.Pending && !s.InputRecovery.Due(clock) ||
            PeerSilence(s)>SilenceTime || SessionLocked()) return;
        // A new viewer can advertise while the old pipe is still closing.
        if (s.InputHelper is { Stopped:true }) s.RestartTrustedInput=true;
        else if (s.InputHelper is null)
        {
            if (!CanAutoControl(s.VerifiedKey)) { CancelInputRecovery(s); return; }
            _=StartAdminInputAsync(s,automatic:true);
        }
    }

    private void CheckAdminPrompt(Session s,nint elevated)
    {
        if (s.AutoInputStopped || s.InputHelper is not null || s.InputRecovery.Pending || !s.AdminInputAvailable ||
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
        bool resume=previous is not null && (previous.InputHelper?.Automatic==true || previous.InputRecovery.Pending) &&
            previous.VerifiedKey!=grant.Key;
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
        CancelInputRecovery(s);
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
        s.InputRecovery.Cancel();
        if (host.SourceSize is { } measured && (measured.Width!=area.Width || measured.Height!=area.Height))
        {
            s.RefreshInputMenu?.Invoke();
            notify("串流画面与主屏幕不匹配，未开启管理员控制。");
            TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,[(byte)AdminInputStatus.DisplayMismatch]);
            return;
        }

        var helper=s.InputHelper=new StreamInputHelper();
        var outcome=AdminInputStatus.NotApproved;
        StreamGrant? added=null;
        try
        {
            bool Live()=>session==s && !helper.Stopped && !s.AutoInputStopped && s.AdminInputAvailable && host.Running &&
                !s.InputVideoInactive && !s.MediaPaused && !SessionLocked() && PeerSilence(s)<=SilenceTime;
            void Ready()
            {
                if (helper.Automatic && !helper.Stopped && PeerSilence(s)>SilenceTime)
                { helper.Interrupt(); return; }
                if (!Live() || helper.Automatic && (!s.SignedInputAvailable || !CanAutoControl(s.VerifiedKey)))
                { helper.Stop(); return; }
                if (helper.Automatic) s.InputRecovery.Granted(clock);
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
            var run=helper.ConnectTrustedAsync(s.VerifiedKey!,s.Id,Ready,s.Life.Token,TrustedInputSetup.ConnectAsync);
            s.RefreshInputMenu?.Invoke();
            await run;
        }
        catch (OperationCanceledException) when (helper.Automatic && session==s && !helper.Stopped)
        {
            outcome=AdminInputStatus.Failed;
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
            if (session==s) notify("未能保存管理员授权。可选「仅本次允许」，或在「远程访问」检查设备授权。");
        }
        catch (Exception ex) when (StreamFailure(ex) || TrustedInputSetup.Expected(ex))
        {
            outcome=AdminInputStatus.Failed;
            if (session==s && !helper.Automatic) notify("管理员控制未启用或已停止。请用当前 Windows 账户确认授权，普通串流可继续使用。");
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
            if (session==s) InputHelperEnded(s,helper,outcome);
        }
    }

    private void InputHelperEnded(Session s,StreamInputHelper helper,AdminInputStatus outcome)
    {
        s.HungTask=null;
        bool retry=!s.AutoInputStopped && !s.Life.IsCancellationRequested && s.AdminInputAvailable &&
            s.SignedInputAvailable && s.InputRecovery.Schedule(clock,helper);
        s.RefreshInputMenu?.Invoke();
        if (helper.Grant!=Guid.Empty)
        {
            // Withdraw the old grant before advertising a retry. Old packets
            // cannot enter the new worker, which supplies its own challenge.
            if (!Send(s,DesktopMessage.StreamAdminInput)) return;
            UpdateStreamDesktopState(s);
        }
        AdminInputStatus? status=null;
        if (retry) status=AdminInputStatus.Restoring;
        else if (helper.Grant==Guid.Empty)
        {
            if (!helper.Automatic || helper.UnexpectedExit) status=outcome;
        }
        else if (helper.UnexpectedExit || s.InputVideoInactive && !helper.Automatic) status=AdminInputStatus.Interrupted;
        if (status.HasValue) TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,[(byte)status.Value]);
        if (!retry && helper.Automatic && helper.UnexpectedExit)
            notify("管理员键鼠未恢复，普通串流可继续使用。请检查「远程访问」中的管理员控制设置。");
        if (s.RestartTrustedInput) { s.RestartTrustedInput=false; StartTrustedInput(s); }
    }

    // Called in receive order. No UI access or OS input here: the existing
    // helper still checks each grant and verifies every signed sequence.
    private void ForwardAdminInput(Session s,ReadOnlySpan<byte> body)
    {
        if (session!=s || s.Phase!=Phase.Hosting || s.AwaitingPin || !s.AdminInputAvailable ||
            s.InputHelper is not { Active:true } helper || PeerSilence(s)>SilenceTime) return;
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
                if (!s.AdminInputAvailable)
                {
                    CancelInputRecovery(s);
                    s.InputHelper?.Stop();
                }
                s.RefreshInputMenu?.Invoke();
            }
            else if (body is [1,2] && s.AdminInputAvailable && !s.SignedInputAvailable)
            {
                s.SignedInputAvailable=true;
                StartTrustedInput(s);
            }
            else if (body.Length==HungTaskOffer.ReplySize && body[0]==HungTaskOffer.Marker) ConfirmEndTask(s,body);
            else ForwardAdminInput(s,body);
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
        if (body[0]==HungTaskOffer.Marker && body.Length is not (20 or 21))
        {
            ShowHungTask(s,viewer,body);
        }
        else if (body is [>= (byte)AdminInputStatus.Waiting and <= (byte)AdminInputStatus.Restoring] &&
            !viewer.GameMouse && !s.PreferNormalInput)
        {
            var status=(AdminInputStatus)body[0];
            if (status==AdminInputStatus.Restoring)
            {
                s.RetryTrustedInput=true;
                ShowInputChoice(s,viewer);
            }
            else if (s.RetryTrustedInput && status is AdminInputStatus.Interrupted or AdminInputStatus.Failed)
            {
                // The automatic budget ran out. This only re-advertises
                // capability; it cannot undo a stop or approve a new device.
                viewer.ShowInputChoice(()=>
                {
                    if (session!=s || s.StreamViewer!=viewer || viewer.GameMouse) return;
                    ShowInputChoice(s,viewer);
                    AdvertiseInput(s,true);
                },normal:true);
            }
            viewer.ShowAdminStatus(status);
        }
        else if ((body.Length==20 || body.Length==21 && body[20]==2) &&
            StreamSourceSize.Decode(body.Slice(16,4)) is { } size && !viewer.GameMouse && !s.PreferNormalInput)
        {
            var grant=new Guid(body[..16]);
            if (grant==Guid.Empty) return;
            viewer.SetAdminInput(null,null);
            ClearInputSigner(s);
            long sequence=0;
            bool signed=body.Length==21;
            s.RetryTrustedInput=signed;
            if (signed)
            {
                if (Trusted is null) return;
                try { s.InputSigner=Trusted.OpenSigningKey(); }
                catch (Exception ex) when (StreamFailure(ex)) { AdvertiseInput(s,false); return; }
                s.SignInput=Forward;
            }
            if (s.InputSigner is not null) ShowInputChoice(s,viewer);
            s.ViewerGrant=grant;
            viewer.SetAdminInput(size,input=> { if (s.StreamViewer==viewer) Forward(input); },automatic:s.InputSigner is not null);
            s.SignInput?.Invoke(null);
            void Forward(DesktopInput? input)
            {
                if (session!=s || input is { Kind:not DesktopInputKind.ReleaseAll } &&
                    (s.DesktopPaused || s.MediaPaused || viewer.Minimized)) return;
                int queued=s.Peer.Wire.BufferedBytes;
                // Suppress motion before signing while SCTP is backed up.
                // Button and wheel events carry their own position.
                if (input?.Kind==DesktopInputKind.Move && queued>32*(TrustedInputProtocol.PacketSize+DesktopProtocol.HeaderSize)) return;
                if (queued>96*1024)
                {
                    if (input.HasValue && input.Value.Kind!=DesktopInputKind.Move) End(s,"网络积压过多，已停止键鼠协助。");
                    return;
                }
                if (signed)
                {
                    lock (s.InputSendLock)
                    {
                        // An in-flight tick can hold the old delegate after
                        // withdrawal. Never spend a sequence on another grant.
                        if (session!=s || s.SignInput!=Forward || s.InputSigner is not { } signer) return;
                        try
                        {
                            if (TrySend(s.Peer,s.Id,DesktopMessage.StreamAdminInput,
                                TrustedInputProtocol.Sign(signer,s.Id,grant,++sequence,input))) return;
                        }
                        catch (System.Security.Cryptography.CryptographicException) { }
                        s.SignInput=null;
                        _=main.Dispatcher.InvokeAsync(()=>End(s,"管理员键鼠通道已断开，已结束共享。",send:false));
                    }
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
        return grant!=Guid.Empty && body.Length==OneTimeInputSize && new Guid(body[..16])==grant &&
            DesktopInput.TryRead(body[16..],out input);
    }
}
