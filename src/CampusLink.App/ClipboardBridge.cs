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
    private const string Origin = "CampusLink.Clipboard.v1";
    private const string Private = "ExcludeClipboardContentFromMonitorProcessing";
    private const string IncludeInHistory = "CanIncludeInClipboardHistory";
    private const string UploadToCloud = "CanUploadToCloudClipboard";
    private const long MaxPixels = 16_000_000, MaxScreenshotPixels = 64_000_000;
    internal const string PngFormat = "PNG";
    private readonly HwndSource source;
    private readonly Action<string> feedback;
    private readonly Func<BrowserClipboard?> binding;
    private readonly Action<string, byte[], string> boundCopy;
    private readonly Func<string,byte[],int,Task> shareLarge;
    private readonly Func<string[],BrowserClipboard,int,Task> shareFiles;
    internal static uint Sequence => GetClipboardSequenceNumber();
    private readonly Func<uint> sequenceNumber;
    private readonly Func<IDataObject?> readData;
    private readonly DispatcherTimer check;
    private BrowserClipboard? watching;
    private int version;
    private uint last;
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

    public ClipboardBridge(HwndSource source, Action<string> feedback,
        Func<BrowserClipboard?> binding, Action<string, byte[], string> boundCopy, Func<string,byte[],int,Task> shareLarge,
        Func<string[],BrowserClipboard,int,Task> shareFiles)
        : this(source,feedback,binding,boundCopy,shareLarge,shareFiles,GetClipboardSequenceNumber,Clipboard.GetDataObject) { }

    internal ClipboardBridge(HwndSource source, Action<string> feedback,
        Func<BrowserClipboard?> binding, Action<string, byte[], string> boundCopy, Func<string,byte[],int,Task> shareLarge,
        Func<string[],BrowserClipboard,int,Task> shareFiles, Func<uint> sequenceNumber, Func<IDataObject?> readData)
    {
        this.source = source; this.feedback = feedback;
        this.binding = binding; this.boundCopy = boundCopy; this.shareLarge = shareLarge; this.shareFiles = shareFiles;
        this.sequenceNumber=sequenceNumber;
        this.readData=readData;
        check=new(DispatcherPriority.Background,source.Dispatcher) { Interval=TimeSpan.FromMilliseconds(500) };
        check.Tick+=(_,_)=>CheckForChanges();
        source.AddHook(Hook);
        if (!AddClipboardFormatListener(source.Handle)) feedback("无法接收剪贴板通知，已改为定时检查。");
        RefreshBinding();
    }

    // A missed WM_CLIPBOARDUPDATE must not require another copy or a window activation.
    // Baseline each grant separately: never publish a copy made before consent or while paused.
    internal void RefreshBinding()
    {
        if (disposed) return;
        var live=binding();
        if (live?.CaptureConsent() is not { } consent)
        {
            check.Stop();
            watching=null;
            return;
        }
        if (watching==live && version==consent) return;
        watching=live;
        version=consent;
        last=sequenceNumber();
        check.Start();
    }

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == Update) CheckForChanges();
        return IntPtr.Zero;
    }

    private void CheckForChanges()
    {
        if (disposed || watching is not { } bound) return;
        int consent=version;
        if (bound!=binding() || bound.CaptureConsent()!=consent) { RefreshBinding(); return; }
        uint sequence=sequenceNumber();
        if (sequence==0 || sequence==last) return;
        last=sequence;
        _=source.Dispatcher.InvokeAsync(()=>CaptureAsync(sequence,bound,consent),DispatcherPriority.Background);
    }

    private async Task CaptureAsync(uint sequence, BrowserClipboard bound, int consent)
    {
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (disposed || bound != binding() || bound.CaptureConsent() != consent || sequence != sequenceNumber()) return;
                string app = ClipboardApplication();
                string kind;
                byte[] payload;
                bool confirm = false;
                try
                {
                    var data = readData();
                    if (data is null)
                    {
                        if (attempt==4) return;
                        await Task.Delay(45*(attempt+1));
                        continue;
                    }
                    if (data.GetDataPresent(Origin,false) || data.GetDataPresent(Private,false) ||
                        Excludes(data,IncludeInHistory) || Excludes(data,UploadToCloud)) return;
                    if (data.GetDataPresent(DataFormats.FileDrop,false))
                    {
                        var paths = ReadFileCopy(data);
                        if (paths is not null && sequence == sequenceNumber() && bound == binding() && bound.CaptureConsent() == consent)
                            await shareFiles(paths,bound,consent);
                        return;
                    }
                    if (ReadImage(data) is { } image)
                    {
                        if (!SafePixels(image.PixelWidth,image.PixelHeight,MaxScreenshotPixels))
                        { feedback("剪贴板图片超过 6400 万像素，请保存为文件发送。"); return; }
                        kind = "image";
                        payload = await Task.Run(() => Encode(image));
                        confirm = payload.Length > BrowserTransfers.MaxImage || !SafePixels(image.PixelWidth,image.PixelHeight);
                    }
                    else if (data.GetDataPresent(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string { Length: > 0 } text)
                    {
                        if (WebInvitationLink.MayContainInvite(text)) { feedback("配对邀请不会通过共享剪贴板自动发送。"); return; }
                        if (IsShortCode(text)) return;
                        long length = Encoding.UTF8.GetByteCount(text);
                        if (length is > BrowserTransfers.MaxText and <= BrowserTransfers.ConfirmationBytes)
                        { feedback("自动同步文本最多 1 MiB，请把文本保存为文件发送。"); return; }
                        if (length > BrowserTransfers.MaxClipboard) { feedback("剪贴板单项最多 256 MiB，未发送。"); return; }
                        kind = "text";
                        payload = Encoding.UTF8.GetBytes(text);
                    }
                    else return;
                }
                catch (ExternalException) { if (attempt == 4) throw; await Task.Delay(45 * (attempt + 1)); continue; }
                if (disposed || sequence != sequenceNumber() || bound != binding() || bound.CaptureConsent() != consent) return;
                if (payload.Length > BrowserTransfers.MaxClipboard) { feedback("剪贴板单项最多 256 MiB，未发送。"); return; }
                if (confirm || payload.Length > BrowserTransfers.ConfirmationBytes) await shareLarge(kind,payload,consent);
                else if (bound.Publish(kind,payload,consent)) boundCopy(kind,payload,"本机 · " + app);
                return;
            }
        }
        catch (Exception ex) when (ex is ExternalException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        { if (!disposed) feedback("剪贴板暂时不可用，未同步此项。"); }
    }

    private const string DropEffect = "Preferred DropEffect";
    internal static string[]? ReadFileCopy(IDataObject data)
    {
        // A cut is not a cross-device move. Leave it to the local shell.
        if (data.GetDataPresent(DropEffect,false))
        {
            if (data.GetData(DropEffect,false) is not MemoryStream stream) return null;
            // OLE may already have rendered this stream to another consumer.
            long position = stream.Position;
            Span<byte> effect = stackalloc byte[4];
            stream.Position = 0;
            int count = stream.Read(effect);
            stream.Position = position;
            if (count != effect.Length || (BinaryPrimitives.ReadInt32LittleEndian(effect) & 1) == 0) return null;
        }
        return data.GetData(DataFormats.FileDrop,false) is string[] { Length: > 0 } paths ? paths : null;
    }

    internal static DataObject FileCopy(string[] paths)
    {
        var files = new System.Collections.Specialized.StringCollection();
        files.AddRange(paths);
        var content = new DataObject();
        content.SetFileDropList(files);
        content.SetData(DropEffect,new MemoryStream([1,0,0,0]),autoConvert:false);
        return MarkLocalCopy(content,includeInHistory:false);
    }

    internal static bool IsShortCode(string text)
    {
        // Copying a standalone code from a chat must not bind it to another device.
        string value = text.Trim();
        if (value.Length is not (8 or 9)) return false;
        if (!value.Any(char.IsAsciiDigit) && !value.All(c => char.IsAsciiLetterUpper(c) || c == '-')) return false;
        return value.Length == 8 && value.All(char.IsAsciiLetterOrDigit) ||
            value.Length == 9 && value[4] == '-' && value.Remove(4,1).All(char.IsAsciiLetterOrDigit);
    }

    internal static DataObject MarkLocalCopy(DataObject data, bool includeInHistory)
    {
        data.SetData(Origin,"local-only",autoConvert:false);
        if (includeInHistory)
        {
            // The full exclusion flag would also hide this item from Win+V.
            // Allow local history without handing CampusLink data to Windows cloud sync.
            data.SetData(IncludeInHistory,new MemoryStream(new byte[] { 1, 0, 0, 0 }),autoConvert:false);
            data.SetData(UploadToCloud,new MemoryStream(new byte[4]),autoConvert:false);
        }
        else data.SetData(Private,new MemoryStream(new byte[1]),autoConvert:false);
        return data;
    }

    private static bool Excludes(IDataObject data, string format)
    {
        if (!data.GetDataPresent(format,false)) return false;
        if (data.GetData(format,false) is not MemoryStream stream) return true;
        long position=stream.Position;
        try
        {
            stream.Position=0;
            Span<byte> value = stackalloc byte[4];
            return stream.Read(value) != value.Length || BinaryPrimitives.ReadInt32LittleEndian(value) == 0;
        }
        finally { stream.Position=position; }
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

    internal static BitmapSource? ReadImage(IDataObject data)
    {
        // Snipping Tool and other capture tools can provide a PNG without a WPF Bitmap.
        if (data.GetDataPresent(PngFormat,false))
        {
            var png = data.GetData(PngFormat,false);
            try
            {
                if (png is byte[] bytes && bytes.Length <= BrowserTransfers.MaxClipboard)
                    return DecodePng(bytes,maxPixels:MaxScreenshotPixels);
                if (png is Stream stream && stream.CanSeek && stream.Length is >=24 and <=BrowserTransfers.MaxClipboard)
                    return DecodePng(stream,0,MaxScreenshotPixels);
            }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or NotSupportedException or ArgumentException)
            { /* Some producers also publish a standard bitmap. */ }
        }
        if (data.GetData(DataFormats.Bitmap) is not BitmapSource image) return null;
        if (!image.IsFrozen) { image=image.Clone(); image.Freeze(); }
        return image;
    }

    internal static void SetImage(DataObject content, byte[] bytes)
    {
        content.SetImage(DecodePng(bytes));
        content.SetData(PngFormat,new MemoryStream(bytes,writable:false),autoConvert:false);
    }

    internal static BitmapSource DecodePng(byte[] bytes, int thumbnailWidth = 0, long maxPixels = MaxPixels)
    {
        using var stream = new MemoryStream(bytes,writable:false);
        return DecodePng(stream,thumbnailWidth,maxPixels);
    }

    private static BitmapSource DecodePng(Stream stream,int thumbnailWidth,long maxPixels)
    {
        var position=stream.Position;
        try
        {
            Span<byte> bytes=stackalloc byte[24];
            stream.Position=0;
            stream.ReadExactly(bytes);
            if (!bytes[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) ||
                !bytes[12..16].SequenceEqual("IHDR"u8) ||
                !SafePixels(BinaryPrimitives.ReadInt32BigEndian(bytes[16..]),BinaryPrimitives.ReadInt32BigEndian(bytes[20..]),maxPixels))
                throw new InvalidDataException("剪贴板图片格式无效或尺寸超限。");
            stream.Position=0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.DecodePixelWidth = thumbnailWidth;
            image.EndInit();
            image.Freeze();
            return image;
        }
        finally { stream.Position=position; }
    }

    private static bool SafePixels(int w, int h,long limit=MaxPixels) => w > 0 && h > 0 && (long)w * h <= limit;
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
        check.Stop();
        watching=null;
        RemoveClipboardFormatListener(source.Handle);
        source.RemoveHook(Hook);
    }
}
