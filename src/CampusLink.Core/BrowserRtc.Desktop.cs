using System.Globalization;
using System.Runtime.InteropServices;

namespace CampusLink.Core;

public sealed partial class BrowserRtc
{
    private readonly bool offerer;
    internal DesktopTransport? Desktop => Volatile.Read(ref desktopTransport);
    private DesktopTransport? desktopTransport;
    private DesktopBinding? desktopBinding;
    private bool desktopStarted, desktopRecovery;
    internal bool IsDesktopOfferer => offerer;
    internal bool CanNegotiateDesktopRecovery { get; init; }=true;
    internal event Action<DesktopTransport>? DesktopReplaced;

    // Only the offerer creates desktop channels; recovery never replaces the file connection.
    internal void StartDesktop(bool recovery=false)
    {
        lock (sync)
        {
            desktopRecovery=recovery;
            if (!offerer || Desktop is not { } desktop || disposed!=0 || desktopStarted) return;
            desktopStarted=true;
            int id=Native.rtcCreateDataChannel(connection,DesktopTransport.Label);
            if (id>=0) Attach(id,local:true);
            else desktop.Stop();
        }
    }

    // Both ends name the failed generation. Crossed recovery requests cannot replace a fresh channel.
    internal bool RestartDesktop(int generation)
    {
        lock (sync)
        {
            if (!offerer || !desktopRecovery || disposed!=0 || Closed.IsCancellationRequested ||
                Desktop is not { } previous || previous.Generation!=generation || generation==int.MaxValue) return false;
            string label=DesktopTransport.RecoveryLabel+(generation+1).ToString(CultureInfo.InvariantCulture);
            int id=Native.rtcCreateDataChannel(connection,label);
            if (id<0) return false;
            Attach(id,local:true);
            return !ReferenceEquals(Desktop,previous);
        }
    }

    private bool AttachDesktop(int id,string label,DesktopTransport previous,bool local)
    {
        if (label==DesktopTransport.Label)
        {
            if (desktopBinding is null && previous.Generation==0) BindDesktop(id,previous);
            else RetireDesktop(id,null);
            return true;
        }
        if (!label.StartsWith(DesktopTransport.RecoveryLabel,StringComparison.Ordinal)) return false;
        if (!desktopRecovery || local!=offerer ||
            !int.TryParse(label.AsSpan(DesktopTransport.RecoveryLabel.Length),NumberStyles.None,CultureInfo.InvariantCulture,out int generation) ||
            generation<=previous.Generation)
        {
            RetireDesktop(id,null);
            return true;
        }
        var retired=desktopBinding;
        var next=previous.Next(generation);
        BindDesktop(id,next);
        Volatile.Write(ref desktopTransport,next);
        previous.Stop();
        if (retired is not null) RetireDesktop(retired.Id,retired);
        DesktopReplaced?.Invoke(next);
        return true;
    }

    private void BindDesktop(int id,DesktopTransport desktop)
    {
        var binding=desktopBinding=new(id,desktop);
        if (!desktop.Bind(id) ||
            Native.rtcSetMessageCallback(id,binding.Message)<0 ||
            Native.rtcSetOpenCallback(id,binding.Open)<0 ||
            Native.rtcSetClosedCallback(id,binding.Close)<0 ||
            Native.rtcSetErrorCallback(id,binding.Error)<0) desktop.Stop();
        else if (Native.rtcIsOpen(id)) desktop.Open();
    }

    private void RetireDesktop(int id,DesktopBinding? binding)
    {
        channels.Remove(id);
        // Native callbacks can be completing on another thread; release outside the connection lock.
        _=Task.Run(() =>
        {
            Native.rtcDeleteDataChannel(id);
            GC.KeepAlive(binding);
        });
    }

    private sealed class DesktopBinding(int id,DesktopTransport wire)
    {
        internal readonly int Id=id;
        internal readonly Native.Signal Open=(_,_)=>wire.Open(), Close=(_,_)=>wire.Stop();
        internal readonly Native.Error Error=(_,_,_)=>wire.Stop();
        internal readonly Native.Message Message=(_,payload,size,_)=>wire.Receive(payload,size);
    }

    private static unsafe void SendDesktop(int id, ReadOnlySpan<byte> packet)
    {
        fixed (byte* bytes = packet) Required(Native.rtcSendBinary(id, bytes, packet.Length));
    }

    private static partial class Native
    {
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcGetBufferedAmount(int id);
    }
}
