using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CampusLink.App;

public sealed class ClipboardBridge : IDisposable
{
    private const uint Update = 0x031D;
    private const string Origin = "CampusLink.Clipboard.v1";
    private const long MaxPixels = 16_000_000;
    private readonly HwndSource source;
    private readonly Func<ClipAccess> settings;
    private readonly Func<ClipChange, Task> send;
    private readonly Action<string> feedback;
    private uint suppress, last;
    private int incomingVersion;
    private bool disposed;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    public ClipboardBridge(HwndSource source, Func<ClipAccess> settings, Func<ClipChange, Task> send, Action<string> feedback)
    {
        this.source = source; this.settings = settings; this.send = send; this.feedback = feedback;
        source.AddHook(Hook);
        if (!AddClipboardFormatListener(source.Handle)) feedback("无法启动 Windows 剪贴板监听。");
    }

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == Update && settings().Send)
        {
            uint sequence = GetClipboardSequenceNumber();
            if (sequence != suppress && sequence != last)
            {
                last = sequence;
                _ = source.Dispatcher.InvokeAsync(() => CaptureAsync(sequence), DispatcherPriority.Background);
            }
        }
        return IntPtr.Zero;
    }

    private async Task CaptureAsync(uint sequence)
    {
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var state = settings();
                if (disposed || !state.Send || sequence != GetClipboardSequenceNumber() || sequence == suppress) return;
                ClipChange? change = null;
                try
                {
                    var data = Clipboard.GetDataObject();
                    if (data is null || data.GetDataPresent(Origin, false)) return;
                    if (data.GetDataPresent(DataFormats.FileDrop, false))
                    {
                        if (state.Files && data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
                            change = new("clip-files", Paths: paths);
                    }
                    else if (state.Text && data.GetDataPresent(DataFormats.UnicodeText))
                    {
                        if (data.GetData(DataFormats.UnicodeText) is string { Length: > 0 } text)
                        {
                            if (InvitationLink.MayContainInvite(text)) { feedback("配对邀请不会通过共享剪贴板自动发送。"); return; }
                            if (Encoding.UTF8.GetByteCount(text) > Wire.Chunk) { feedback("文本超过 1 MiB，未同步。"); return; }
                            change = new("clip-text", Encoding.UTF8.GetBytes(text));
                        }
                    }
                    else if (state.Image && data.GetDataPresent(DataFormats.Bitmap))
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
                if (change is not null && settings().Send && GetClipboardSequenceNumber() == sequence) await send(change);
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
