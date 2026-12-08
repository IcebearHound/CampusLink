using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CampusLink.App;

public sealed class ClipboardBridge : IDisposable
{
    private const uint Update = 0x031D;
    internal const string Origin = "CampusLink.Clipboard.v1";
    internal const string Private = "ExcludeClipboardContentFromMonitorProcessing";
    private const long MaxPixels = 16_000_000;
    private readonly HwndSource source;
    private readonly Func<ClipAccess> settings;
    private readonly Func<ClipChange, Task> send;
    private readonly Action<string> feedback;
    private readonly Func<BrowserClipboard?> binding;
    private readonly Action<string, byte[], string> boundCopy;
    private uint suppress, last;
    private int incomingVersion;
    private bool disposed;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    public ClipboardBridge(HwndSource source, Func<ClipAccess> settings, Func<ClipChange, Task> send, Action<string> feedback,
        Func<BrowserClipboard?> binding, Action<string, byte[], string> boundCopy)
    {
        this.source = source; this.settings = settings; this.send = send; this.feedback = feedback;
        this.binding = binding; this.boundCopy = boundCopy;
        source.AddHook(Hook);
        if (!AddClipboardFormatListener(source.Handle)) feedback("无法启动 Windows 剪贴板监听。");
    }

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == Update)
        {
            var bound = binding();
            var consent = bound?.CaptureConsent();
            if (!settings().Send && consent is null) return IntPtr.Zero;
            uint sequence = GetClipboardSequenceNumber();
            if (sequence != suppress && sequence != last)
            {
                last = sequence;
                _ = source.Dispatcher.InvokeAsync(() => CaptureAsync(sequence,bound,consent), DispatcherPriority.Background);
            }
        }
        return IntPtr.Zero;
    }

    private async Task CaptureAsync(uint sequence, BrowserClipboard? bound, int? consent)
    {
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var state = settings();
                bool synchronize = consent is not null && bound == binding() && bound!.CaptureConsent() == consent;
                if (disposed || !(state.Send || synchronize) || sequence != GetClipboardSequenceNumber() || sequence == suppress) return;
                string app = synchronize ? ClipboardApplication() : "";
                ClipChange? change = null;
                try
                {
                    var data = Clipboard.GetDataObject();
                    if (data is null || data.GetDataPresent(Origin, false)) return;
                    if (synchronize && (data.GetDataPresent(Private,false) ||
                        Excludes(data,"CanIncludeInClipboardHistory") || Excludes(data,"CanUploadToCloudClipboard"))) return;
                    if (data.GetDataPresent(DataFormats.FileDrop, false))
                    {
                        if (state.Files && data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
                            change = new("clip-files", Paths: paths);
                    }
                    else if ((synchronize || state.Text) && data.GetDataPresent(DataFormats.UnicodeText))
                    {
                        if (data.GetData(DataFormats.UnicodeText) is string { Length: > 0 } text)
                        {
                            if (InvitationLink.MayContainInvite(text)) { feedback("配对邀请不会通过共享剪贴板自动发送。"); return; }
                            if (synchronize && IsShortCode(text)) return;
                            if (Encoding.UTF8.GetByteCount(text) > Wire.Chunk) { feedback("文本超过 1 MiB，未同步。"); return; }
                            change = new("clip-text", Encoding.UTF8.GetBytes(text));
                        }
                    }
                    else if ((synchronize || state.Image) && data.GetDataPresent(DataFormats.Bitmap))
                    {
                        if (Clipboard.GetImage() is { } image)
                        {
                            if (!SafePixels(image.PixelWidth, image.PixelHeight)) { feedback("图片超过 1600 万像素，未同步。"); return; }
                            if (image.CanFreeze) image.Freeze();
                            byte[] bytes = await Task.Run(() => Encode(image));
                            if (bytes.Length > Wire.ClipboardBytes) { feedback("图片超过 12 MiB，未同步。"); return; }
                            change = new("clip-image", bytes);
                        }
                    }
                }
                catch (ExternalException) { if (attempt == 4) throw; await Task.Delay(45 * (attempt + 1)); continue; }
                if (change is null || disposed || GetClipboardSequenceNumber() != sequence) return;
                if (synchronize && bound == binding() && change.Bytes is { } payload)
                {
                    string kind = change.Format == "clip-text" ? "text" : "image";
                    if (bound!.Publish(kind,payload,consent)) boundCopy(kind,payload,"本机 · " + app);
                }
                else if (settings().Send) await send(change);
                return;
            }
        }
        catch (Exception ex) when (ex is ExternalException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        { if (!disposed) feedback("剪贴板暂时不可用，未同步此项。"); }
    }

    public async Task ApplyAsync(Packet p, byte[] bytes, string[]? verifiedPaths, CancellationToken ct)
    {
        var access = settings();
        if (!access.Receive || disposed || ct.IsCancellationRequested) return;
        if (!(p.Type switch { "clip-text" => access.Text, "clip-image" => access.Image, _ => access.Files })) return;
        int version = ++incomingVersion;
        var data = new DataObject();
        var label = p.Type switch { "clip-text" => "文本", "clip-image" => "图片", _ => "文件" };
        try
        {
            if (p.Type == "clip-text" && access.Text && bytes.Length > 0)
                data.SetText(new UTF8Encoding(false, true).GetString(bytes));
            else if (p.Type == "clip-image" && access.Image)
            {
                if (bytes.Length < 24 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                    !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                    !SafePixels(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20))))
                    return;
                var bitmap = await Task.Run(() =>
                {
                    using var stream = new MemoryStream(bytes);
                    var img = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    img.Freeze();
                    return img;
                }, ct);
                data.SetImage(bitmap);
            }
            else if (p.Type == "clip-files" && access.Files && verifiedPaths is { Length: > 0 })
                data.SetData(DataFormats.FileDrop, verifiedPaths);
            else return;
            data.SetData(Origin, p.Id.ToString("N"));
            for (int i = 0; i < 5; i++)
            {
                var current = settings();
                if (!current.Receive || disposed || ct.IsCancellationRequested || incomingVersion != version ||
                    !(p.Type switch { "clip-text" => current.Text, "clip-image" => current.Image, _ => current.Files })) return;
                try
                {
                    Clipboard.SetDataObject(data, true);
                    suppress = GetClipboardSequenceNumber();
                    feedback($"已接收{label} · {DateTime.Now:HH:mm}");
                    return;
                }
                catch (ExternalException) { if (i == 4) throw; await Task.Delay(50 * (i + 1)); }
            }
        }
        catch (Exception ex) when (ex is ExternalException or IOException or ArgumentException or NotSupportedException or OperationCanceledException or FormatException)
        { if (!disposed && !ct.IsCancellationRequested) feedback($"无法将{label}写入 Windows 剪贴板。"); }
    }

    public void InvalidateIncoming() => incomingVersion++;

    internal static bool IsShortCode(string text)
    {
        // Copying a standalone code from a chat must not bind it to another device.
        string value = text.Trim();
        if (value.Length is not (8 or 9)) return false;
        if (!value.Any(char.IsAsciiDigit) && !value.All(c => char.IsAsciiLetterUpper(c) || c == '-')) return false;
        return value.Length == 8 && value.All(char.IsAsciiLetterOrDigit) ||
            value.Length == 9 && value[4] == '-' && value.Remove(4,1).All(char.IsAsciiLetterOrDigit);
    }

    private static bool Excludes(IDataObject data, string format)
    {
        if (!data.GetDataPresent(format,false)) return false;
        if (data.GetData(format,false) is not MemoryStream stream) return true;
        using (stream)
        {
            Span<byte> value = stackalloc byte[4];
            return stream.Read(value) != value.Length || BinaryPrimitives.ReadInt32LittleEndian(value) == 0;
        }
    }

    private static string ClipboardApplication()
    {
        var owner = GetClipboardOwner();
        if (owner != IntPtr.Zero && GetWindowThreadProcessId(owner,out uint id) != 0 && id is > 0 and <= int.MaxValue)
        {
            try { using var process = Process.GetProcessById((int)id); return process.ProcessName; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        }
        return "未知应用";
    }

    internal static BitmapSource DecodePng(byte[] bytes, int thumbnailWidth = 0)
    {
        if (bytes.Length < 24 || !bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) ||
            !bytes.AsSpan(12,4).SequenceEqual("IHDR"u8) ||
            !SafePixels(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)),BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20))))
            throw new InvalidDataException("剪贴板图片格式无效或尺寸超限。");
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.DecodePixelWidth = thumbnailWidth;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static bool SafePixels(int w, int h) => w > 0 && h > 0 && (long)w * h <= MaxPixels;
    private static byte[] Encode(BitmapSource image)
    {
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var bytes = new MemoryStream();
        png.Save(bytes);
        return bytes.ToArray();
    }

    public void Dispose()
    {
        disposed = true;
        RemoveClipboardFormatListener(source.Handle);
        source.RemoveHook(Hook);
    }
}
public sealed record ClipAccess(bool Send, bool Receive, bool Text, bool Image, bool Files);
public sealed record ClipChange(string Format, byte[]? Bytes = null, string[]? Paths = null);
