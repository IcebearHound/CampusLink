using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using Forms = System.Windows.Forms;

namespace CampusLink.App;

internal enum AdminChoice : byte { Cancel, Once, Always }

internal sealed record AdminOffer(string Name,string? Key=null,bool Trusted=false)
{
    internal PopupWindow CreateDialog()
    {
        bool remember=Key is not null;
        string detail=$"「{TrustedInputSetup.Label(Name)}」将能操作主屏幕上的管理员应用，包括修改系统设置。";
        if (remember)
        {
            detail+=$"\n设备公钥末尾：{Key![^13..]}\n\n"+(Trusted
                ? "你已信任这台设备。选「始终允许」，重连时会自动开启管理员控制。"
                : "选「始终允许」会同时信任这台设备，允许它免确认连接远程桌面、查看主屏应用并控制管理员窗口。")+
                "管理员键鼠随 CampusLink 更新，可在「远程访问」撤销授权。";
        }
        detail+="\n\n请用本机鼠标确认。仅本次允许会在锁屏或断开时失效。";
        return PopupWindow.AdminConfirmation("允许控制管理员应用？",detail,
            Trusted ? "始终允许" : "仅本次允许",!remember ? null : Trusted ? "仅本次允许" : "始终允许",Trusted);
    }

    internal AdminChoice Choice(PopupWindow dialog)
    {
        if (dialog.DialogResult!=true) return AdminChoice.Cancel;
        if (Key is null) return AdminChoice.Once;
        bool always=dialog.AlternativeChosen ? !Trusted : Trusted;
        return always ? AdminChoice.Always : AdminChoice.Once;
    }

    // Keep existing clipboard choices. A new desktop grant must not also
    // authorize clipboard sharing or restore a trust revoked during the prompt.
    internal StreamGrant? AddTrust(DesktopTrustedDevices devices)
    {
        if (Key is null) throw new InvalidOperationException();
        if (devices.FindStream(Key) is not null) return null;
        if (Trusted) throw new IOException();
        var added=new StreamGrant(Key,Name,Clipboard:false);
        devices.TrustStream(added);
        return added;
    }

    internal static void RollbackTrust(DesktopTrustedDevices devices,StreamGrant added)
    {
        if (devices.FindStream(added.Key)==added) devices.RevokeStream(added.Key);
    }
}

// Only this short-lived process handles elevated input. Neither Sunshine (including
// its writable configuration) nor the network and file transfer stack runs elevated.
internal sealed class StreamInputHelper
{
    internal const string Switch="--stream-input-helper";
    private const string Prefix="CampusLink.StreamInput.";
    private const byte Heartbeat=255;
    // A single SCTP delivery can contain more than 64 small signed events.
    // Keep a bounded burst buffer, never discard an already signed frame.
    private readonly Channel<byte[]> queue=Channel.CreateBounded<byte[]>(256);
    private readonly CancellationTokenSource stop=new();
    internal Guid Grant { get; private set; }
    internal bool Automatic { get; private set; }
    internal bool Enrolling { get; private set; }
    internal bool Remembered { get; private set; }
    private volatile bool interrupted;
    // Publish the complete grant and mode to the RTC reader as one transition.
    private volatile bool granted;
    internal bool UnexpectedExit=>!Stopped || interrupted;
    internal bool Stopped=>stop.IsCancellationRequested;
    internal readonly TaskCompletionSource Finished=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Active=>granted && !stop.IsCancellationRequested;
    internal void Stop() => stop.Cancel();
    internal void Interrupt()
    {
        interrupted=true;
        Stop();
    }

    internal void Post(DesktopInput? input)
    {
        if (!Active || Automatic) return;
        // Older viewers forward every raw movement. Keep capacity for the
        // following button and key releases (button frames carry a position).
        if (input?.Kind==DesktopInputKind.Move && queue.Reader.Count>=16) return;
        byte[] frame=input?.Encode() ?? [Heartbeat,0,0,0,0,0,0,0,0];
        Enqueue(frame);
    }

    internal void PostSigned(ReadOnlySpan<byte> packet)
    {
        if (Active && Automatic && packet.Length==TrustedInputProtocol.PacketSize && new Guid(packet[..16])==Grant)
            Enqueue(packet.ToArray());
    }

    private void Enqueue(byte[] frame)
    {
        if (queue.Writer.TryWrite(frame)) return;
        Interrupt(); // Never drop a key-up or skip a signed sequence.
    }

    internal async Task ConnectTrustedAsync(string key,Guid session,Action ready,CancellationToken token,
        Func<CancellationToken,Task<NamedPipeServerStream>> connect)
    {
        Automatic=true;
        using var life=CancellationTokenSource.CreateLinkedTokenSource(token,stop.Token);
        using var pipe=await connect(life.Token);
        byte[] request=[0,..Convert.FromBase64String(key),..session.ToByteArray()];
        await pipe.WriteAsync(request,life.Token);
        using var startup=CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(5));
        byte[] challenge=new byte[16];
        await pipe.ReadExactlyAsync(challenge,startup.Token);
        life.Token.ThrowIfCancellationRequested();
        Grant=new Guid(challenge);
        if (Grant==Guid.Empty) throw new IOException();
        granted=true;
        ready();
        await ForwardAsync(pipe,life);
    }

    private async Task ForwardAsync(NamedPipeServerStream pipe,CancellationTokenSource life)
    {
        // A dead broker must return the viewer to normal input even if no
        // other input arrives. Neither side depends on the other to time out.
        try
        {
            var closed=pipe.ReadAsync(new byte[1],life.Token).AsTask();
            var pumping=PumpAsync(pipe,life.Token);
            var finished=await Task.WhenAny(pumping,closed).ConfigureAwait(false);
            granted=false;
            life.Cancel();
            await finished.ConfigureAwait(false);
        }
        finally
        {
            granted=false;
            if (pipe.IsConnected) pipe.Disconnect();
        }
    }

    internal static NamedPipeServerStream CreatePipe(Guid channel)=>CreatePipe(Prefix+channel.ToString("N"));

    internal static NamedPipeServerStream CreatePipe(string name)
    {
        // CurrentUserOnly also checks elevation on Windows. Bind the ACL to
        // this account instead, then verify both endpoint process IDs.
        using var identity=WindowsIdentity.GetCurrent();
        var security=new PipeSecurity();
        security.SetOwner(identity.User!);
        security.AddAccessRule(new PipeAccessRule(identity.User!,PipeAccessRights.FullControl,AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name,PipeDirection.InOut,1,
            PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,0,0,security);
    }

    internal async Task AuthorizeAsync(AdminOffer offer,Action ready,CancellationToken session,Func<bool> confirmTrust)
    {
        using var life=CancellationTokenSource.CreateLinkedTokenSource(session,stop.Token);
        using var startup=CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        startup.CancelAfter(TimeSpan.FromMinutes(1));
        var token=startup.Token;
        var channel=Guid.NewGuid();
        using var pipe=CreatePipe(channel);
        var executable=Path.Combine(AppContext.BaseDirectory,"CampusLink.exe");
        if (!UpdateAccess.SamePath(executable,Environment.ProcessPath!)) throw new IOException();
        var start=new ProcessStartInfo(executable)
        {
            UseShellExecute=true,Verb="runas",WorkingDirectory=Environment.SystemDirectory,
            ArgumentList={Switch,channel.ToString("N"),Environment.ProcessId.ToString()}
        };
        using var helper=await Task.Run(()=>Process.Start(start),token) ?? throw new IOException();
        var connected=pipe.WaitForConnectionAsync(token);
        if (await Task.WhenAny(connected,helper.WaitForExitAsync(token))!=connected)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException();
        }
        await connected;
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out var client) || client!=helper.Id || helper.HasExited)
            throw new IOException();
        // Hand foreground permission only to the authenticated local helper.
        _=AllowSetForegroundWindow(client);
        await ExchangeAsync(pipe,offer,ready,token,life.Token,confirmTrust);
    }

    internal async Task ExchangeAsync(NamedPipeServerStream pipe,AdminOffer offer,Action ready,CancellationToken token,
        CancellationToken life,Func<bool> confirmTrust)
    {
        var name=Encoding.UTF8.GetBytes(TrustedInputSetup.Label(offer.Name));
        byte[] key=offer.Key is null ? [] : Convert.FromBase64String(offer.Key);
        byte[] request=[(byte)name.Length,(byte)key.Length,..name,..key];
        await pipe.WriteAsync(request,token);
        var response=new byte[1];
        await pipe.ReadExactlyAsync(response,token);
        token.ThrowIfCancellationRequested();
        if (response[0]==(byte)AdminChoice.Always)
        {
            // Recheck the live session before committing the exact key the
            // local user saw. No input is accepted during installation.
            Enrolling=true;
            if (offer.Key is null || !confirmTrust()) throw new IOException();
            await pipe.WriteAsync(new byte[]{1},token);
            await pipe.ReadExactlyAsync(response,token);
            if (response[0]!=1) throw new IOException();
            Remembered=true;
            return;
        }
        if (response[0]!=(byte)AdminChoice.Once) return;
        Grant=Guid.NewGuid();
        granted=true;
        ready();
        using var running=CancellationTokenSource.CreateLinkedTokenSource(life);
        await ForwardAsync(pipe,running);
    }

    private async Task PumpAsync(Stream pipe,CancellationToken token)
    {
        // Both workers use exact-length reads on a byte pipe. Batch only
        // frames already waiting; never wait for a batch or delay a release.
        byte[] batch=new byte[32*TrustedInputProtocol.PacketSize];
        while (await queue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            int length=0;
            while (length<=batch.Length-TrustedInputProtocol.PacketSize && queue.Reader.TryRead(out var frame))
            {
                frame.CopyTo(batch,length);
                length+=frame.Length;
            }
            await pipe.WriteAsync(batch.AsMemory(0,length),token).ConfigureAwait(false);
        }
    }

    internal static NamedPipeClientStream Client(Guid channel) => new(".",Prefix+channel.ToString("N"),PipeDirection.InOut,
        PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);

    internal static bool IsHost(NamedPipeClientStream pipe,int pid)
    {
        using var identity=WindowsIdentity.GetCurrent();
        return GetNamedPipeServerProcessId(pipe.SafePipeHandle,out var server) && server==pid &&
            pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && identity.User==owner;
    }

    internal static async Task RunAsync(Guid channel,int pid)
    {
        if (DesktopInputTarget.CanControl) return;
        using var pipe=Client(channel);
        using var startup=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await pipe.ConnectAsync(startup.Token);
        startup.CancelAfter(TimeSpan.FromMinutes(1));
        if (!IsHost(pipe,pid)) return;
        using var host=Process.GetProcessById(pid);
        using var current=Process.GetCurrentProcess();
        if (host.SessionId!=current.SessionId || host.MainModule?.FileName is not { } executable ||
            !UpdateAccess.SamePath(executable,Environment.ProcessPath!) || host.HasExited) return;

        var screen=Forms.Screen.PrimaryScreen;
        if (screen is null || !DesktopInputTarget.IsInteractiveDesktop()) return;
        var (choice,key)=await ConfirmAsync(pipe,new DesktopTrustedDevices(Profile.DefaultRoot),startup.Token);
        if (host.HasExited || !DesktopInputTarget.IsInteractiveDesktop() || DesktopInputTarget.IsSessionLocked()) return;
        await pipe.WriteAsync(new byte[]{(byte)choice},startup.Token);
        if (choice==AdminChoice.Always && key is not null)
        {
            var ack=new byte[1];
            await pipe.ReadExactlyAsync(ack,startup.Token);
            if (ack[0]!=1 || host.HasExited) return;
            try { TrustedInputSetup.EnrollConfirmed(key); }
            catch (Exception ex) when (TrustedInputSetup.Expected(ex))
            {
                await pipe.WriteAsync(new byte[]{0},startup.Token);
                return;
            }
            await pipe.WriteAsync(new byte[]{1},startup.Token);
            return;
        }
        if (choice!=AdminChoice.Once) return;
        var target=new DesktopInputTarget(screen.Bounds);
        using var deadline=new CancellationTokenSource();
        var frame=new byte[9];
        try
        {
            while (!host.HasExited)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                await pipe.ReadExactlyAsync(frame,deadline.Token);
                if (host.HasExited || Forms.Screen.PrimaryScreen?.Bounds!=screen.Bounds || DesktopInputTarget.IsSessionLocked()) break;
                if (!DesktopInputTarget.IsInteractiveDesktop()) { target.Release(); continue; }
                DesktopInput? input=null;
                if (frame[0]!=Heartbeat)
                {
                    if (!DesktopInput.TryRead(frame,out var decoded)) break;
                    input=decoded;
                }
                if (!target.ApplyAuthorized(input)) break;
            }
        }
        finally { target.Release(); }
    }

    // A click on the ordinary sharing HUD (including a remote click) cannot
    // authorize input. Require confirmation in this elevated process as well.
    internal static async Task<(AdminChoice Choice,string? Key)> ConfirmAsync(Stream pipe,DesktopTrustedDevices trusted,CancellationToken token)
    {
        byte[] length=new byte[2];
        await pipe.ReadExactlyAsync(length,token);
        if (length[1] is not (0 or TrustedInputProtocol.KeySize)) throw new IOException();
        byte[] name=new byte[length[0]];
        await pipe.ReadExactlyAsync(name,token);
        var offer=new AdminOffer(Encoding.UTF8.GetString(name));
        if (length[1]!=0)
        {
            var raw=new byte[length[1]];
            await pipe.ReadExactlyAsync(raw,token);
            var key=Convert.ToBase64String(raw);
            using var verifier=TrustedInputProtocol.OpenVerifier(key);
            var grant=trusted.FindStream(key);
            offer=new(grant?.Name ?? offer.Name,key,grant is not null);
        }
        using var pending=CancellationTokenSource.CreateLinkedTokenSource(token);
        var closed=pipe.ReadAsync(new byte[1],pending.Token).AsTask();
        var dialog=offer.CreateDialog();
        _=closed.ContinueWith(_=>
        {
            if (dialog.IsVisible) dialog.Close();
        },TaskScheduler.FromCurrentSynchronizationContext());
        dialog.ShowDialog();
        if (closed.IsCompleted) return default;
        pending.Cancel();
        try { await closed; return default; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (offer.Choice(dialog),offer.Key); }
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out int pid);
}
