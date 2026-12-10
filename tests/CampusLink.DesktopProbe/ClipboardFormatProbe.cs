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

        var pairing = new DataObject();
        pairing.SetText("TEST-1234");
        ClipboardBridge.MarkLocalCopy(pairing,includeInHistory:false);
        if (!pairing.GetDataPresent(Private,false) || !pairing.GetDataPresent(Origin,false) ||
            pairing.GetDataPresent(History,false) || pairing.GetDataPresent(Cloud,false))
            throw new IOException("Private copies must still be excluded from both history and cloud sync.");
        Console.WriteLine("Clipboard text, bitmap, history and cloud exclusion formats passed.");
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
