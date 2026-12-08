using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CampusLink.App;

/// <summary>Accurate frame pacing without spinning or changing the system timer resolution.</summary>
internal sealed class DesktopFrameClock : IDisposable
{
    private readonly EventWaitHandle canceled = new(false,EventResetMode.ManualReset);
    private readonly WaitHandle? timer;
    private readonly WaitHandle[] waits;
    private readonly CancellationTokenRegistration registration;

    internal DesktopFrameClock(CancellationToken token)
    {
        var handle=CreateWaitableTimerEx(IntPtr.Zero,null,2,0x00100002); // HIGH_RESOLUTION; SYNCHRONIZE | TIMER_MODIFY_STATE
        if (!handle.IsInvalid)
        {
            timer=new EventWaitHandle(false,EventResetMode.AutoReset) { SafeWaitHandle=handle };
        }
        else handle.Dispose();
        waits=timer is null ? [] : [canceled,timer];
        registration=token.UnsafeRegister(static state=>((EventWaitHandle)state!).Set(),canceled);
    }

    internal void Wait(double milliseconds)
    {
        if (milliseconds <= 0) return;
        long due = -Math.Max(1,(long)(milliseconds*TimeSpan.TicksPerMillisecond));
        if (timer is not null && SetWaitableTimer(timer.SafeWaitHandle,ref due,0,IntPtr.Zero,IntPtr.Zero,false))
            WaitHandle.WaitAny(waits);
        else canceled.WaitOne(TimeSpan.FromMilliseconds(milliseconds));
    }

    public void Dispose()
    {
        registration.Dispose();
        timer?.Dispose();
        canceled.Dispose();
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes,string? name,uint flags,uint access);
    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(SafeWaitHandle handle,ref long due,int period,IntPtr callback,IntPtr context,bool wake);
}
