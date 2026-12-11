using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;

namespace CampusLink.App;

// Only typed activation requests cross this same-user, same-session pipe.
internal sealed class DesktopActivation : IDisposable
{
    internal static string PipeName { get; } = SessionPipeName();
    private const byte OpenWorkspace = 1;
    private const byte OpenRemoteDesktop = 2;
    private const byte OpenRemoteApp = 3;
    private const int AppIdLength = 32;
    private const int DeviceIdLength = 64;
    private const PipeOptions Access = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private readonly CancellationTokenSource stop = new();
    private readonly Task listener;

    internal DesktopActivation(string name, Action<string?> activate,Action<Guid>? openApp=null)
    {
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            Access | PipeOptions.FirstPipeInstance);
        listener = ListenAsync(pipe, activate, openApp, stop.Token);
    }

    private static string SessionPipeName()
    {
        using var process = Process.GetCurrentProcess();
        return $"CampusLink.Desktop.Activate.{process.SessionId}";
    }

    internal static async Task<bool> RequestAsync(string name,string? mailbox=null,Guid? app=null)
    {
        if (app==Guid.Empty || mailbox is not null && (app is not null || !KnownDeviceCrypto.IsAddress(mailbox))) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, Access, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            // A shortcut launch can pass Windows' foreground permission to the existing app.
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid)) AllowSetForegroundWindow(pid);
            byte command=app is not null ? OpenRemoteApp : mailbox is null ? OpenWorkspace : OpenRemoteDesktop;
            string? argument=app?.ToString("N") ?? mailbox;
            byte[] message=argument is null ? [command] : [command,..Encoding.ASCII.GetBytes(argument)];
            await pipe.WriteAsync(message, timeout.Token).ConfigureAwait(false);
            return await pipe.ReadAsync(message.AsMemory(0,1), timeout.Token).ConfigureAwait(false)==1 && message[0]==command;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, Action<string?> activate,Action<Guid>? openApp,CancellationToken token)
    {
        using (pipe)
        {
            byte[] buffer = new byte[1];
            byte[] device = new byte[DeviceIdLength];
            while (!token.IsCancellationRequested)
            {
                bool connected = false;
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    connected = true;
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                    request.CancelAfter(TimeSpan.FromSeconds(1));
                    if (await pipe.ReadAsync(buffer, request.Token).ConfigureAwait(false)==0) continue;
                    string? mailbox=null;
                    if (buffer[0]==OpenRemoteDesktop)
                    {
                        await pipe.ReadExactlyAsync(device, request.Token).ConfigureAwait(false);
                        mailbox=Encoding.ASCII.GetString(device);
                        if (!KnownDeviceCrypto.IsAddress(mailbox)) continue;
                    }
                    else if (buffer[0]==OpenRemoteApp && openApp is not null)
                    {
                        var id=device.AsMemory(0,AppIdLength);
                        await pipe.ReadExactlyAsync(id,request.Token).ConfigureAwait(false);
                        if (!Guid.TryParseExact(Encoding.ASCII.GetString(id.Span),"N",out var app) || app==Guid.Empty) continue;
                        openApp(app);
                    }
                    else if (buffer[0]!=OpenWorkspace) continue;
                    if (buffer[0]!=OpenRemoteApp) activate(mailbox);
                    await pipe.WriteAsync(buffer, request.Token).ConfigureAwait(false);
                    // Keep this connection alive until the client has read the acknowledgement and closed.
                    await pipe.ReadAsync(buffer, request.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                finally { if (connected) pipe.Disconnect(); }
            }
        }
    }

    internal static void Show(Window window)
    {
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized)
            ShowWindow(new WindowInteropHelper(window).Handle, 9); // SW_RESTORE also remembers maximized state.
        window.Activate();
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.GetAwaiter().GetResult();
        stop.Dispose();
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int command);
}
