using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using PixelSize = System.Drawing.Size;

namespace CampusLink.App;

internal readonly record struct SunshineTarget(string Host,int Port)
{
    internal const int DefaultPort=47989;

    internal static bool TryParse(string input,out SunshineTarget target)
    {
        target=default;
        string host=input.Trim();
        if (host.Length is 0 or >261) return false;
        int port=DefaultPort;
        if (host.StartsWith('['))
        {
            int close=host.IndexOf(']');
            if (close<0 || !TryIpv6(host[1..close],out var literal)) return false;
            if (host.Length>close+1 && (host[close+1]!=':' || !TryPort(host[(close+2)..],out port))) return false;
            target=new(literal.ToString(),port);
            return true;
        }
        if (TryIpv6(host,out var ipv6))
        {
            target=new(ipv6.ToString(),port);
            return true;
        }
        int colon=host.IndexOf(':');
        if (colon>=0)
        {
            if (!TryPort(host[(colon+1)..],out port)) return false;
            host=host[..colon];
        }
        string[] labels=host.TrimEnd('.').Split('.');
        if (host.Length>253 || host.EndsWith("..",StringComparison.Ordinal) || labels.Length<2 ||
            labels[^1].All(char.IsAsciiDigit) || labels.Any(label=>label.Length is 0 or >63 ||
                !char.IsAsciiLetterOrDigit(label[0]) || !char.IsAsciiLetterOrDigit(label[^1]) ||
                label.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='-'))) return false;
        target=new(host.ToLowerInvariant(),port);
        return true;
    }

    internal async Task<IPAddress?> ResolveAsync(CancellationToken token)
    {
        if (TryIpv6(Host,out var literal)) return literal;
        try
        {
            return (await Dns.GetHostAddressesAsync(Host,AddressFamily.InterNetworkV6,token))
                .FirstOrDefault(UsableIpv6);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        { return null; }
    }

    internal async Task CheckControlPortAsync(IPAddress address,CancellationToken token)
    {
        using var socket=new Socket(AddressFamily.InterNetworkV6,SocketType.Stream,ProtocolType.Tcp);
        await socket.ConnectAsync(address,Port,token);
    }

    internal string MoonlightAddress(IPAddress address) => FormattableString.Invariant($"[{address}]:{Port}");

    private static bool TryPort(string value,out int port) =>
        int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out port) && port is >=1029 and <=65514;

    private static bool TryIpv6(string value,out IPAddress address)
    {
        address=IPAddress.IPv6None;
        if (value.Contains('%') || !IPAddress.TryParse(value,out var ip) || !UsableIpv6(ip)) return false;
        address=ip;
        return true;
    }

    private static bool UsableIpv6(IPAddress ip) =>
        ip.AddressFamily==AddressFamily.InterNetworkV6 && ip.ScopeId==0 && !ip.IsIPv4MappedToIPv6 &&
        !ip.IsIPv6LinkLocal && !ip.IsIPv6Multicast &&
        (IPAddress.IsLoopback(ip) || ip.GetAddressBytes().AsSpan(0,12).IndexOfAnyExcept((byte)0)>=0);
}

internal enum MoonlightQuality { Stable, Sharp, Smooth, ClientSettings, Adaptive }

internal readonly record struct MoonlightDisplay(PixelSize Size,uint RefreshHz);

internal static class MoonlightStream
{
    internal const string DesktopAppName="Desktop";
    private const string SettingsOrganization="Moonlight Game Streaming Project";
    private const string AbrSetting="sunshineabr";

    internal static string? FindInstalled() =>
        new[] { Environment.SpecialFolder.ProgramFiles,Environment.SpecialFolder.ProgramFilesX86 }
            .Select(folder=>Environment.GetFolderPath(folder))
            .Where(folder=>folder.Length>0)
            .Select(folder=>Path.Combine(folder,"Moonlight Game Streaming","Moonlight.exe"))
            .FirstOrDefault(File.Exists);

    internal static bool IsAdaptiveClient(string executable)
    {
        try { return FileVersionInfo.GetVersionInfo(executable).ProductName=="Moonlight V+ for PC"; }
        catch (FileNotFoundException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    // V+ 6.5.11 negotiates ABR with the host, but has no per-launch CLI switch for it.
    // Read just the opt-in; leave the user's Moonlight settings and pairing state alone.
    internal static bool AdaptiveEnabled(string executable)
    {
        string folder=Path.GetDirectoryName(executable)!;
        if (File.Exists(Path.Combine(folder,"portable.dat")))
        {
            return Enabled(ReadPortable(Path.Combine(folder,SettingsOrganization,"Moonlight.ini")) ??
                ReadPortable(Path.Combine(folder,SettingsOrganization+".ini")));
        }
        using var app=Registry.CurrentUser.OpenSubKey(@"Software\"+SettingsOrganization+@"\Moonlight");
        using var organization=Registry.CurrentUser.OpenSubKey(@"Software\"+SettingsOrganization);
        return Enabled(app?.GetValue(AbrSetting) ?? organization?.GetValue(AbrSetting));
    }

    private static bool Enabled(object? value) => value is 1 ||
        value is string text && (text=="1" || text.Equals("true",StringComparison.OrdinalIgnoreCase));

    private static string? ReadPortable(string path)
    {
        if (!File.Exists(path)) return null;
        var value=new StringBuilder(16);
        return GetPrivateProfileString("General",AbrSetting,null,value,(uint)value.Capacity,path)>0 ? value.ToString() : null;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern uint GetPrivateProfileString(string section,string key,string? fallback,
        StringBuilder value,uint capacity,string path);

    internal static ProcessStartInfo OpenClient(string executable) =>
        new(executable) { UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(executable)! };

    internal static MoonlightDisplay DisplayMode(Window? window)
    {
        if (window is null) return default;
        var handle=new WindowInteropHelper(window).Handle;
        if (handle==IntPtr.Zero) return default;
        // The per-monitor-DPI-aware app gets physical pixels from the screen, unlike WPF window sizes.
        var screen=Forms.Screen.FromHandle(handle);
        var mode=new DisplaySettings { Size=(ushort)Marshal.SizeOf<DisplaySettings>() };
        uint refresh=EnumDisplaySettings(screen.DeviceName,-1,ref mode) ? mode.Frequency : 0; // ENUM_CURRENT_SETTINGS
        return new(screen.Bounds.Size,refresh);
    }

    // Only the dmSize and dmDisplayFrequency fields of the native DEVMODEW are needed.
    [StructLayout(LayoutKind.Explicit,Size=220)]
    private struct DisplaySettings
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(184)] public uint Frequency;
    }

    [DllImport("user32.dll",EntryPoint="EnumDisplaySettingsW",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern bool EnumDisplaySettings(string device,int index,ref DisplaySettings mode);

    internal static MoonlightDisplay[] ManagedResolutions(MoonlightDisplay viewer,StreamSourceSize? source,RemoteStreamPreset? preset=null)
    {
        var size=source is { } capture ? new PixelSize(capture.Width,capture.Height) : viewer.Size;
        var full=FitResolution(size,preset:preset);
        List<MoonlightDisplay> modes=[viewer with { Size=full }];
        foreach (double scale in new[] { .75,.5625 })
        {
            var lower=FitResolution(full,scale);
            if (Math.Min(lower.Width,lower.Height)<540 || Math.Max(lower.Width,lower.Height)<960) break;
            modes.Add(viewer with { Size=lower });
        }
        return modes.ToArray();
    }

    private static PixelSize FitResolution(PixelSize display,double limit=1,RemoteStreamPreset? preset=null)
    {
        if (display.Width<=0 || display.Height<=0) return default;
        // Keep the monitor's aspect ratio, within a 4K UHD frame in either orientation.
        double scale=Math.Min(limit,Math.Min((double)(preset?.Width ?? 3840)/Math.Max(display.Width,display.Height),
            (double)(preset?.Height ?? 2160)/Math.Min(display.Width,display.Height)));
        int width=(int)(display.Width*scale)&~1;
        int height=(int)(display.Height*scale)&~1;
        return width>0 && height>0 ? new(width,height) : default;
    }

    internal static ProcessStartInfo ManagedCommand(string executable,string address,MoonlightDisplay display,int fps,
        int bitrateKbps,bool forwardSystemShortcuts=true,bool gameMouse=false)
    {
        var command=Command(executable,address,pair:false,MoonlightQuality.Adaptive,statistics:false,display,fps,bitrateKbps,gameMouse);
        command.Environment.Remove("MOONLIGHT_CLIPBOARD_HELPER");
        // The bundled SDL2 compatibility layer uses SDL3. Keep relative
        // Raw Input, but never pin the Windows cursor to a single pixel
        // when switching modes in this viewer (including Ctrl+Alt+Shift+M).
        command.Environment["SDL_MOUSE_RELATIVE_MODE_CENTER"]="0";
        // --absolute-mouse alone can preserve a saved video cursor. Keep
        // desktop motion local even when the host drops frames under load.
        if (!gameMouse) command.ArgumentList.Add("--show-local-cursor");
        command.ArgumentList.Add("--display-mode");
        command.ArgumentList.Add("windowed");
        // CampusLink's fullscreen changes the Win32 frame, not Moonlight's SDL display mode.
        command.ArgumentList.Add("--capture-system-keys");
        command.ArgumentList.Add(forwardSystemShortcuts ? "always" : "never");
        command.ArgumentList.Add("--no-ignore-aspect-ratio");
        command.WindowStyle=ProcessWindowStyle.Hidden;
        command.RedirectStandardError=true;
        return command;
    }

    internal static ProcessStartInfo Command(string executable,string address,bool pair,MoonlightQuality quality,bool statistics,
        MoonlightDisplay display=default,int? adaptiveFps=null,int? adaptiveBitrate=null,bool gameMouse=false)
    {
        var start=OpenClient(executable);
        start.ArgumentList.Add(pair ? "pair" : "stream");
        if (!pair)
        {
            string[] settings=quality switch
            {
                MoonlightQuality.Stable=>["--1080","--fps","60","--bitrate","15000"],
                MoonlightQuality.Sharp=>["--1440","--fps","60","--bitrate","30000"],
                MoonlightQuality.Smooth=>["--1440","--fps","120","--bitrate","50000"],
                _=>[]
            };
            foreach (string setting in settings) start.ArgumentList.Add(setting);
            if (settings.Length>0)
                foreach (string setting in new[] { "--video-codec","auto","--video-decoder","hardware",
                    "--vsync","--frame-pacing","--no-hdr","--no-yuv444" }) start.ArgumentList.Add(setting);
            else if (quality==MoonlightQuality.Adaptive)
            {
                // V+ recommends a bitrate for these dimensions and FPS unless a preset supplies a ceiling.
                var resolution=FitResolution(display.Size);
                if (!resolution.IsEmpty)
                {
                    start.ArgumentList.Add("--resolution");
                    start.ArgumentList.Add(FormattableString.Invariant($"{resolution.Width}x{resolution.Height}"));
                }
                int fps=adaptiveFps ?? MoonlightQualityPolicy.Initial(display.RefreshHz);
                start.ArgumentList.Add("--fps");
                start.ArgumentList.Add(fps.ToString(CultureInfo.InvariantCulture));
                if (adaptiveBitrate is { } bitrate)
                {
                    start.ArgumentList.Add("--bitrate");
                    start.ArgumentList.Add(bitrate.ToString(CultureInfo.InvariantCulture));
                }
            }
            // Shared by V+ and standard Moonlight. Relative motion keeps turning beyond the screen edge.
            start.ArgumentList.Add(gameMouse ? "--no-absolute-mouse" : "--absolute-mouse");
            start.ArgumentList.Add("--no-quit-after");
            start.ArgumentList.Add(statistics ? "--performance-overlay" : "--no-performance-overlay");
        }
        start.ArgumentList.Add(address);
        if (!pair) start.ArgumentList.Add(DesktopAppName);
        return start;
    }
}
