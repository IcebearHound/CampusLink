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

// Only this short-lived process handles elevated input. Neither Sunshine (including
// its writable configuration) nor the network and file transfer stack runs elevated.
internal sealed class StreamInputHelper
{
    internal const string Switch="--stream-input-helper";
    private const string Prefix="CampusLink.StreamInput.";
    private const byte Heartbeat=255;
    private readonly Channel<byte[]> queue=Channel.CreateBounded<byte[]>(64);
    private readonly CancellationTokenSource stop=new();
    internal Guid Grant { get; private set; }
    internal bool Automatic { get; private set; }
    internal bool Stopped=>stop.IsCancellationRequested;
    internal readonly TaskCompletionSource Finished=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Active=>Grant!=Guid.Empty && !stop.IsCancellationRequested;
    internal void Stop() => stop.Cancel();

    internal void Post(DesktopInput? input)
    {
        if (!Active || Automatic) return;
        byte[] frame=input?.Encode() ?? [Heartbeat,0,0,0,0,0,0,0,0];
        if (!queue.Writer.TryWrite(frame)) Stop(); // Never queue unbounded input or lose a key-up.
    }

    internal void PostSigned(ReadOnlySpan<byte> packet)
    {
        if (Active && Automatic && packet.Length==TrustedInputProtocol.PacketSize && new Guid(packet[..16])==Grant &&
            !queue.Writer.TryWrite(packet.ToArray())) Stop();
    }

    internal async Task ConnectTrustedAsync(string key,Guid session,Action ready,CancellationToken token)
    {
        Automatic=true;
        using var life=CancellationTokenSource.CreateLinkedTokenSource(token,stop.Token);
        using var pipe=await TrustedInputSetup.ConnectAsync(life.Token);
        byte[] request=[0,..Convert.FromBase64String(key),..session.ToByteArray()];
        await pipe.WriteAsync(request,life.Token);
        using var startup=CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(5));
        byte[] challenge=new byte[16];
        await pipe.ReadExactlyAsync(challenge,startup.Token);
        life.Token.ThrowIfCancellationRequested();
        Grant=new Guid(challenge);
        if (Grant==Guid.Empty) throw new IOException();
        ready();
        // A dead broker must return the viewer to normal input even if no
        // other input arrives. Neither side depends on the other to time out.
        try
        {
            var closed=pipe.ReadAsync(new byte[1],life.Token).AsTask();
            var pumping=PumpAsync(pipe,life.Token);
            var finished=await Task.WhenAny(pumping,closed);
            life.Cancel();
            await finished;
        }
        finally { if (pipe.IsConnected) pipe.Disconnect(); }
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

    internal async Task AuthorizeAsync(string peer,Action ready,CancellationToken session)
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
        await ExchangeAsync(pipe,peer,ready,token,life.Token);
    }

    internal async Task ExchangeAsync(NamedPipeServerStream pipe,string peer,Action ready,CancellationToken token,CancellationToken life)
    {
        var name=Encoding.UTF8.GetBytes(new string(peer.Where(c=>!char.IsControl(c) &&
            char.GetUnicodeCategory(c)!=System.Globalization.UnicodeCategory.Format).Take(48).ToArray()));
        await pipe.WriteAsync(new byte[]{(byte)name.Length},token);
        await pipe.WriteAsync(name,token);
        var response=new byte[1];
        await pipe.ReadExactlyAsync(response,token);
        if (response[0]!=1) return;
        token.ThrowIfCancellationRequested();
        Grant=Guid.NewGuid();
        ready();
        // The UI thread produces events; one background writer preserves their order.
        try { await PumpAsync(pipe,life); }
        finally { if (pipe.IsConnected) pipe.Disconnect(); }
    }

    private async Task PumpAsync(Stream pipe,CancellationToken token)
    {
        await foreach (var frame in queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            await pipe.WriteAsync(frame,token).ConfigureAwait(false);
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
        bool accepted=await ConfirmAsync(pipe,startup.Token) && !host.HasExited && DesktopInputTarget.IsInteractiveDesktop();
        await pipe.WriteAsync(new byte[]{accepted ? (byte)1 : (byte)0},startup.Token);
        if (!accepted) return;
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
                if (frame[0]==Heartbeat) continue;
                if (!DesktopInput.TryRead(frame,out var input)) break;
                target.Apply(input);
            }
        }
        finally { target.Release(); }
    }

    // A click on the ordinary sharing HUD (including a remote click) cannot
    // authorize input. Require confirmation in this elevated process as well.
    internal static async Task<bool> ConfirmAsync(Stream pipe,CancellationToken token)
    {
        byte[] length=new byte[1];
        await pipe.ReadExactlyAsync(length,token);
        byte[] name=new byte[length[0]];
        await pipe.ReadExactlyAsync(name,token);
        using var pending=CancellationTokenSource.CreateLinkedTokenSource(token);
        var closed=pipe.ReadAsync(new byte[1],pending.Token).AsTask();
        var dialog=PopupWindow.AdminConfirmation("允许控制管理员应用？",
            $"「{Encoding.UTF8.GetString(name)}」将能在本次远程桌面中操作主屏幕上的管理员应用，包括修改系统设置。只授权你信任的人。\n\n请用这台电脑的鼠标确认。锁屏、断开或结束共享后自动撤销，也可从共享条的「⋯」随时停止。","仅本次允许");
        _=closed.ContinueWith(_=>
        {
            if (dialog.IsVisible) dialog.Close();
        },TaskScheduler.FromCurrentSynchronizationContext());
        bool accepted=dialog.ShowDialog()==true;
        if (closed.IsCompleted) return false;
        pending.Cancel();
        try { await closed; return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return accepted; }
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out int pid);
}
