using System.Runtime.InteropServices;

namespace CampusLink.Core;

public sealed partial class BrowserRtc
{
    private readonly bool offerer;
    internal DesktopTransport? Desktop { get; }
    private Native.Signal? desktopOpen, desktopClose;
    private Native.Error? desktopError;
    private Native.Message? desktopMessage;
    private bool desktopStarted;

    // Only the offerer creates the channel, and only after the file protocol advertises desktop support.
    internal void StartDesktop()
    {
        if (!offerer || Desktop is not { } desktop) return;
        lock (sync)
        {
            if (disposed != 0 || desktopStarted) return;
            desktopStarted = true;
            int id = Native.rtcCreateDataChannel(connection, DesktopTransport.Label);
            if (id >= 0) Attach(id);
            else desktop.Stop();
        }
    }

    private void AttachDesktop(int id, DesktopTransport desktop)
    {
        if (!desktop.Bind(id)) { SignalClose(); return; }
        desktopOpen = (_, _) => desktop.Open();
        desktopClose = (_, _) => desktop.Stop();
        desktopError = (_, _, _) => desktop.Stop();
        desktopMessage = (_, payload, size, _) => desktop.Receive(payload, size);
        if (Native.rtcSetMessageCallback(id, desktopMessage) < 0 ||
            Native.rtcSetOpenCallback(id, desktopOpen) < 0 ||
            Native.rtcSetClosedCallback(id, desktopClose) < 0 ||
            Native.rtcSetErrorCallback(id, desktopError) < 0) desktop.Stop();
        else if (Native.rtcIsOpen(id)) desktop.Open();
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
