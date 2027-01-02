using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Drawing=System.Drawing;

namespace CampusLink.App;

internal static partial class RemoteAppWindows
{
    // Ghost windows belong to DWM, NOT the application. Never use a caption,
    // a remote PID or the foreground PID to choose a process to close.
    internal sealed record HungTask(nint Foreground,nint Ghost,nint Window,uint Thread,uint Pid,long Started,
        string Name,Drawing.Rectangle EndButton)
    {
        internal bool TryEnd(Drawing.Rectangle screen)
        {
            // The ordinary desktop host, never the elevated input worker.
            // Pin the handle through revalidation so a reused PID cannot be hit.
            using var handle=OpenTask(0x1000|1,false,Pid);
            return !handle.IsInvalid && CurrentHungTask(screen)==this &&
                GetWindowThreadProcessId(Window,out uint pid)==Thread && pid==Pid &&
                GetForegroundWindow()==Foreground && IsHungAppWindow(Window) && TerminateProcess(handle,1);
        }
    }

    internal static HungTask? CurrentHungTask(Drawing.Rectangle screen)
    {
        nint front=Foreground;
        if (front==0 || IsIconic(front) || !IsWindowVisible(front)) return null;
        string kind=WindowClass(front);
        if (kind is not ("Ghost" or "#32770")) return null;
        try
        {
            nint ghost=kind=="Ghost" ? front : GetWindow(front,4); // GW_OWNER
            if (ghost!=0 && WindowClass(ghost)!="Ghost") ghost=GhostWindowFromHungWindow(ghost);
            if (ghost==0 && kind=="#32770")
            {
                // An ownerless DWM dialog must be on the ghost's own
                // thread and have exactly one possible target.
                uint thread=GetWindowThreadProcessId(front,out _);
                EnumWindows((w,data)=>{
                    if (!IsWindowVisible(w) || IsIconic(w) || WindowClass(w)!="Ghost" ||
                        GetWindowThreadProcessId(w,out _)!=thread && GetLastActivePopup(w)!=front) return true;
                    if (ghost!=0) { ghost=0; return false; }
                    ghost=w;
                    return true;
                },0);
            }
            if (ghost==0 || !IsWindowVisible(ghost) || IsIconic(ghost) ||
                !OnScreen(front) || !OnScreen(ghost)) return null;
            GetWindowThreadProcessId(ghost,out uint compositor);
            GetWindowThreadProcessId(front,out uint dialog);
            if (dialog!=compositor && !string.Equals(ProcessPath(dialog),Path.Combine(Environment.SystemDirectory,"WerFault.exe"),
                StringComparison.OrdinalIgnoreCase)) return null;
            nint original=HungWindowFromGhostWindow(ghost);
            uint originalThread=GetWindowThreadProcessId(original,out uint pid);
            if (original==0 || GhostWindowFromHungWindow(original)!=ghost || !IsHungAppWindow(original) ||
                Protected(original) || originalThread==0 || pid==Environment.ProcessId ||
                pid==ShellPid()) return null;
            using var handle=OpenTask(0x1000|1,false,pid);
            if (handle.IsInvalid || !SafeTarget(handle)) return null;
            using var process=Process.GetProcessById((int)pid);
            using var current=Process.GetCurrentProcess();
            if (process.SessionId!=current.SessionId) return null;
            var name=TrustedInputSetup.Label(process.ProcessName);
            if (name.Length==0) return null;
            return new(front,ghost,original,originalThread,pid,process.StartTime.ToFileTimeUtc(),
                name,front==ghost ? default : EndButton(front,screen));
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException || TrustedInputSetup.Expected(ex)) { return null; }

        bool OnScreen(nint w)=>FrameBounds(w) is { } area && screen.Contains(new Drawing.Point(
            area.Left+area.Width/2,area.Top+area.Height/2));
        static uint ShellPid() { GetWindowThreadProcessId(GetShellWindow(),out uint pid); return pid; }
    }

    private static bool SafeTarget(SafeProcessHandle process)
    {
        if (!IsProcessCritical(process,out bool critical) || critical ||
            !OpenProcessToken(process,8,out var token)) return false;
        using (token)
        using (var user=new WindowsIdentity(token.DangerousGetHandle()))
        using (var current=WindowsIdentity.GetCurrent())
            return current.User is not null && current.User==user.User;
    }

    // Match a visible native button only after resolving a genuine OS ghost.
    // DirectUI and other languages still have the explicit viewer action.
    internal static Drawing.Rectangle EndButton(nint dialog,Drawing.Rectangle screen)
    {
        Drawing.Rectangle result=default;
        EnumChildWindows(dialog,(w,data)=>{
            if (!IsWindowVisible(w) || !IsWindowEnabled(w) || WindowClass(w)!="Button") return true;
            var text=new StringBuilder(96);
            // WM_GETTEXT with a bound: never wait on the unresponsive
            // application or try to press a protected button by message.
            if (!GetWindowRect(w,out var r) || GetWindowText(w,text,text.Capacity)==0 &&
                GetButtonText(w,0x0d,text.Capacity,text,2,40,out _)==0) return true;
            string label=text.ToString().Replace("&","").Trim();
            if (label.Length>3 && label[^3]=='(' && label[^1]==')') label=label[..^3].TrimEnd();
            if (label.ToLowerInvariant() is not ("结束任务" or "结束进程" or "关闭程序" or "end task" or "end process" or "close the program"))
                return true;
            var area=Drawing.Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom);
            if (area.Width<=0 || area.Height<=0 || !screen.Contains(area) || WindowFromPoint(new(r.Left+area.Width/2,r.Top+area.Height/2))!=w)
                return true;
            area.Offset(-screen.X,-screen.Y);
            result=area;
            return false;
        },0);
        return result;
    }

    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint hwnd,EnumWindow callback,nint data);
    [DllImport("user32.dll",EntryPoint="SendMessageTimeoutW",CharSet=CharSet.Unicode)]
    private static extern nint GetButtonText(nint hwnd,uint msg,nint capacity,StringBuilder text,uint flags,uint timeout,out nint result);
    [DllImport("user32.dll")] private static extern nint HungWindowFromGhostWindow(nint ghost);
    [DllImport("user32.dll")] private static extern nint GhostWindowFromHungWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint hwnd);
    [DllImport("kernel32.dll",EntryPoint="OpenProcess")] private static extern SafeProcessHandle OpenTask(uint access,bool inherit,uint pid);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll")] private static extern bool IsProcessCritical(SafeProcessHandle process,out bool critical);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(SafeProcessHandle process,uint code);
}
