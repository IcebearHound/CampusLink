using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CampusLink.App;

internal static class ClipboardFormatProbe
{
    private const string Origin = "CampusLink.Clipboard.v1";
    private const string Private = "ExcludeClipboardContentFromMonitorProcessing";
    private const string History = "CanIncludeInClipboardHistory";
    private const string Cloud = "CanUploadToCloudClipboard";

    public static void Run()
    {
        var text = new DataObject();
        text.SetText("CampusLink 剪贴板测试");
        CheckHistoryCopy(text,DataFormats.UnicodeText);

        var image = new DataObject();
        image.SetImage(BitmapSource.Create(2,2,96,96,PixelFormats.Bgr32,null,new byte[16],8));
        CheckHistoryCopy(image,DataFormats.Bitmap);

        byte[] pixels=[31,223,87,255,9,12,243,255,240,130,15,255,1,11,222,255];
        var screenshot=BitmapSource.Create(2,2,96,96,PixelFormats.Bgra32,null,pixels,8);
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(screenshot));
        using var png=new MemoryStream();
        encoder.Save(png); // Position stays at the end, as with delayed clipboard producers.
        var capture=new DataObject();
        capture.SetData(ClipboardBridge.PngFormat,png,autoConvert:false);
        var decoded=ClipboardBridge.ReadImage(capture) ?? throw new IOException("PNG-only screenshot was ignored.");
        var actual=new byte[pixels.Length];
        new FormatConvertedBitmap(decoded,PixelFormats.Bgra32,null,0).CopyPixels(actual,8,0);
        if (!actual.AsSpan().SequenceEqual(pixels) || png.Position!=png.Length)
            throw new IOException("PNG-only screenshot lost its original pixels or consumed the producer stream.");
        var received=new DataObject();
        ClipboardBridge.SetImage(received,png.ToArray());
        CheckHistoryCopy(received,DataFormats.Bitmap);
        CheckNativePng(received,png.ToArray());

        string[] paths = [@"C:\Temp\报告.txt", @"C:\Temp\图像.png"];
        var files = ClipboardBridge.FileCopy(paths);
        if (!files.GetDataPresent(Origin,false) || !files.GetDataPresent(Private,false))
            throw new IOException("Files must stay local after re-entering Windows clipboard.");
        CheckNativeDword(files,"Preferred DropEffect",1);
        CheckNativeFileDrop(files,paths);
        if (ClipboardBridge.ReadFileCopy(files) is not { } copied || !System.Linq.Enumerable.SequenceEqual(copied,paths))
            throw new IOException("The Windows file clipboard was not recognized.");
        var cut = ClipboardBridge.FileCopy(paths);
        cut.SetData("Preferred DropEffect",new MemoryStream(new byte[] {2,0,0,0}),autoConvert:false);
        if (ClipboardBridge.ReadFileCopy(cut) is not null)
            throw new IOException("A local cut was interpreted as a remote file copy.");

        var pairing = new DataObject();
        pairing.SetText("TEST-1234");
        ClipboardBridge.MarkLocalCopy(pairing,includeInHistory:false);
        if (!pairing.GetDataPresent(Private,false) || !pairing.GetDataPresent(Origin,false) ||
            pairing.GetDataPresent(History,false) || pairing.GetDataPresent(Cloud,false))
            throw new IOException("Private copies must still be excluded from both history and cloud sync.");
        Console.WriteLine("Clipboard text, bitmap, native file drop, copy-only, history and cloud exclusion formats passed.");
    }

    private static void CheckHistoryCopy(DataObject data, string contentFormat)
    {
        ClipboardBridge.MarkLocalCopy(data,includeInHistory:true);
        if (!data.GetDataPresent(contentFormat,false) || !data.GetDataPresent(Origin,false) ||
            data.GetDataPresent(Private,false))
            throw new IOException($"A local {contentFormat} copy lost its content or loop-prevention marker, or was hidden from history.");
        CheckNativeDword(data,History,1);
        CheckNativeDword(data,Cloud,0);
    }

    private static void CheckNativePng(DataObject data,byte[] bytes)
    {
        var request=new FORMATETC { cfFormat=unchecked((short)DataFormats.GetDataFormat(ClipboardBridge.PngFormat).Id),
            dwAspect=DVASPECT.DVASPECT_CONTENT,lindex=-1,tymed=TYMED.TYMED_HGLOBAL };
        ((System.Runtime.InteropServices.ComTypes.IDataObject)data).GetData(ref request,out var medium);
        try
        {
            var pointer=GlobalLock(medium.unionmember);
            if (pointer==IntPtr.Zero) throw new IOException("Could not read the native PNG clipboard format.");
            try
            {
                var copied=new byte[bytes.Length];
                Marshal.Copy(pointer,copied,0,copied.Length);
                if (!copied.AsSpan().SequenceEqual(bytes)) throw new IOException("Native PNG was not exported byte-for-byte.");
            }
            finally { GlobalUnlock(medium.unionmember); }
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    private static void CheckNativeFileDrop(DataObject data,string[] paths)
    {
        var request = new FORMATETC
        {
            cfFormat = unchecked((short)DataFormats.GetDataFormat(DataFormats.FileDrop).Id),
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED.TYMED_HGLOBAL
        };
        ((System.Runtime.InteropServices.ComTypes.IDataObject)data).GetData(ref request,out var medium);
        try
        {
            if (DragQueryFile(medium.unionmember,uint.MaxValue,null,0) != paths.Length)
                throw new IOException("Explorer cannot enumerate the files.");
            for (uint i=0; i<paths.Length; i++)
            {
                var name = new System.Text.StringBuilder(512);
                if (DragQueryFile(medium.unionmember,i,name,(uint)name.Capacity) == 0 || name.ToString() != paths[i])
                    throw new IOException("Explorer cannot read the original Unicode paths.");
            }
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    [DllImport("shell32.dll",CharSet=CharSet.Unicode)]
    private static extern uint DragQueryFile(IntPtr drop,uint index,System.Text.StringBuilder? path,uint size);

    private static void CheckNativeDword(DataObject data, string format, int expected)
    {
        var request = new FORMATETC
        {
            cfFormat = unchecked((short)DataFormats.GetDataFormat(format).Id),
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED.TYMED_HGLOBAL
        };
        ((System.Runtime.InteropServices.ComTypes.IDataObject)data).GetData(ref request,out var medium);
        try
        {
            IntPtr pointer = GlobalLock(medium.unionmember);
            if (pointer == IntPtr.Zero) throw new IOException($"Could not read the native {format} clipboard format.");
            try
            {
                if (Marshal.ReadInt32(pointer) != expected)
                    throw new IOException($"{format} did not export the expected Win32 DWORD ({expected}).");
            }
            finally { GlobalUnlock(medium.unionmember); }
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}
