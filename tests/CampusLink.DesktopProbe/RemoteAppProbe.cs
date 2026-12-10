using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private const string AppProbeTitle="CampusLink test · project notes";
    private const string AppProbeOther="CampusLink test · unrelated window";
    private const string AppProbeProtected="CampusLink test · capture protected";

    private static async Task RemoteAppFixture()
    {
        var target=new Window
        {
            Title=AppProbeTitle,Width=610,Height=420,Left=140,Top=100,WindowStartupLocation=WindowStartupLocation.Manual,
            Icon=BitmapFrame.Create(new Uri("pack://application:,,,/CampusLink;component/Assets/RemoteDesktop.ico")),
            Content=new Grid
            {
                Background=new SolidColorBrush(Color.FromRgb(13,91,82)),
                Children={new TextBlock { Text="Project notes\nSingle-window capture",FontSize=30,Foreground=Brushes.White,Margin=new(30) }}
            }
        };
        var other=new Window { Title=AppProbeOther,Width=610,Height=420,Left=140,Top=100,Topmost=true,Background=Brushes.Magenta,
            WindowStartupLocation=WindowStartupLocation.Manual };
        var protectedWindow=new Window { Title=AppProbeProtected,Width=260,Height=120,Left=35,Top=35,
            WindowStartupLocation=WindowStartupLocation.Manual };
        target.Show();
        protectedWindow.Show();
        if (!SetWindowDisplayAffinity(new WindowInteropHelper(protectedWindow).Handle,0x11))
            throw new IOException("Could not protect the test window from capture.");
        other.Show(); // Deliberately covers the selected app for the entire capture.
        target.Activate();
        Console.WriteLine(new WindowInteropHelper(target).Handle.ToInt64());
        if (await Task.Run(Console.ReadLine)=="close selected")
        {
            target.Close();
            Console.WriteLine("closed");
            await Task.Run(Console.ReadLine);
        }
    }

    private static async Task RemoteAppUi(string? preview)
    {
        if (RemoteDesktop.ReadAppCatalog("[{\"Id\":1,\"App\":\"a\",\"Title\":\"A\"},{\"Id\":1,\"App\":\"b\",\"Title\":\"B\"}]"u8) is not null ||
            RemoteDesktop.ReadAppCatalog("[null]"u8) is not null)
            throw new IOException("The picker accepted an invalid or ambiguous app ID.");

        var catalog=RemoteDesktop.ReadAppCatalog("[{\"Id\":1,\"App\":\"笔记\",\"Title\":\"项目周报\"},{\"Id\":2,\"App\":\"计算器\",\"Title\":\"计算器\"},{\"Id\":3,\"App\":\"照片\",\"Title\":\"设计参考.png\"}]"u8)
            ?? throw new IOException("Could not decode a valid app catalog.");
        RemoteAppWindows.Entry? picked=null;
        var picker=new RemoteAppPicker("测试电脑",x=>picked=x,()=>{}) { ShowActivated=false };
        picker.Show();
        try
        {
            var list=Elements<ListBox>(picker).Single();
            if (list.IsVisible || list.Items.Count!=0) throw new IOException("Waiting picker displayed a window title.");
            picker.ShowEntries(catalog);
            if (preview is not null) await SaveWindow(picker,Path.ChangeExtension(preview,".picker.png"));
            list.SelectedIndex=1;
            Click(picker,"打开窗口");
            if (picked!=catalog[1] || list.IsEnabled) throw new IOException("The picker did not open exactly the selected entry.");
        }
        finally { picker.Close(); }
        Console.WriteLine("PASS catalog validation, app selection and one-shot open.");
    }


    private static async Task RemoteAppFlow(string? preview,CancellationToken token)
    {
        if (!RemoteAppCapture.Supported) throw new IOException("The interactive Windows capture probe requires Windows Graphics Capture.");
        var root=Directory.CreateTempSubdirectory("campuslink-remote-app-");
        var localMain=new Window { Title="CampusLink app probe · viewer",Width=340,Height=150,ShowActivated=false,Icon=RemoteDesktopTaskbar.CampusLinkIcon };
        var hostMain=new Window { Title="CampusLink app probe · host",Width=340,Height=150,ShowActivated=false };
        using var fixture=Process.Start(new ProcessStartInfo
        {
            FileName=Path.ChangeExtension(typeof(Program).Assembly.Location,".exe"),Arguments="--remote-app-fixture",
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true
        }) ?? throw new IOException("Could not start the window fixture.");
        try
        {
            var target=(nint)long.Parse(await fixture.StandardOutput.ReadLineAsync(token) ?? throw new IOException("Window fixture did not start."));
            using var localRtc=new BrowserRtc(true,useStun:false,desktopEnabled:true);
            using var hostRtc=new BrowserRtc(false,useStun:false,desktopEnabled:true);
            using var localFiles=new BrowserTransfers(root.FullName);
            using var hostFiles=new BrowserTransfers(root.FullName);
            hostRtc.RemoteDescription(await localRtc.LocalDescriptionAsync(true,token),true);
            localRtc.RemoteDescription(await hostRtc.LocalDescriptionAsync(false,token),false);
            await Task.WhenAll(localFiles.AttachAsync(localRtc,token),hostFiles.AttachAsync(hostRtc,token));
            if (localFiles.Desktop?.SupportsRemoteApp!=true || hostFiles.Desktop?.SupportsRemoteApp!=true)
                throw new IOException("Single-window capability was not negotiated.");

            var notices=new System.Collections.Generic.List<string>();
            using var requester=new RemoteDesktop(localMain,m=>{ notices.Add(m); Console.WriteLine("viewer: "+m); });
            using var host=new RemoteDesktop(hostMain,m=>{ notices.Add(m); Console.WriteLine("host: "+m); });
            var peer=requester.Track(localFiles.Desktop,"测试电脑")!;
            host.Track(hostFiles.Desktop,"发起设备");
            localMain.Show();

            requester.Request(peer,RemoteDesktop.Mode.App);
            var picker=await WaitWindow("远程应用",token);
            var approval=await WaitWindow("远程应用请求",token);
            var list=Elements<ListBox>(picker).Single();
            if (list.IsVisible || list.Items.Count!=0 || requester.Viewer is not null)
                throw new IOException("A peer received window metadata before host approval.");
            Click(approval,"允许选择窗口");
            await Until(()=>list.IsVisible);
            var items=list.Items.Cast<ListBoxItem>().ToArray();
            if (!items.Any(i=>(i.Tag as RemoteAppWindows.Entry)?.Title==AppProbeOther) ||
                items.Any(i=>(i.Tag as RemoteAppWindows.Entry)?.Title==AppProbeProtected))
                throw new IOException("The list did not filter protected or non-shareable windows.");
            list.SelectedItem=items.Single(i=>(i.Tag as RemoteAppWindows.Entry)?.Title==AppProbeTitle);
            if (preview is not null) await RemoteAppUi(preview);
            Click(picker,"打开窗口");
            await Until(()=>requester.Viewer is { } viewer && Elements<Image>(viewer).Any(i=>i.Source is WriteableBitmap));
            var remote=requester.Viewer!;
            var image=Elements<Image>(remote).Single(i=>i.Source is WriteableBitmap);
            if (picker.IsVisible || remote.Title!=AppProbeTitle+" · 远程应用" || !remote.ShowInTaskbar ||
                remote.WindowStyle!=WindowStyle.SingleBorderWindow || remote.ResizeMode!=ResizeMode.CanResize ||
                Elements<Button>(remote).Any(b=>b.IsVisible && Equals(b.Content,"⋯")))
                throw new IOException("The remote app did not open as a separate native window without the desktop HUD.");
            if (ReadShellAppId(new WindowInteropHelper(remote).Handle)?.StartsWith("CampusLink.RemoteApp.",StringComparison.Ordinal)!=true)
                throw new IOException("The remote app is not separately grouped on the Windows taskbar.");
            var actualIcon=remote.Icon as BitmapSource ?? throw new IOException("Missing badged app icon.");
            var original=RemoteAppWindows.ReadIcon(RemoteAppWindows.List(target).Single(w=>w.Handle==target)) ??
                throw new IOException("The fixture's actual application icon was not extracted.");
            if (ImageBits(actualIcon).AsSpan().SequenceEqual(ImageBits(RemoteAppWindows.BadgedIcon(null))) ||
                !ImageBits(actualIcon).AsSpan().SequenceEqual(ImageBits(RemoteAppWindows.BadgedIcon(original))))
                throw new IOException("The taskbar icon did not combine the selected app with the CL badge.");
            CheckPixels(image);
            if (preview is not null)
            {
                await SaveWindow(remote,Path.ChangeExtension(preview,".viewer.png"));
                var png=new PngBitmapEncoder { Frames={BitmapFrame.Create(actualIcon)} };
                using var file=File.Create(Path.ChangeExtension(preview,".icon.png"));
                png.Save(file);
            }
            Console.WriteLine("PASS host consent, protected-window filtering, native window, badged taskbar identity and pixels from the chosen app only.");

            var hwnd=new WindowInteropHelper(remote).Handle;
            SendMessage(hwnd,0x0112,0xf020,0); // SC_MINIMIZE
            if (remote.WindowState!=WindowState.Minimized || !remote.ShowInTaskbar) throw new IOException("The remote app cannot minimize to the taskbar.");
            SendMessage(hwnd,0x0112,0xf120,0); // SC_RESTORE
            if (remote.WindowState!=WindowState.Normal) throw new IOException("The remote app cannot restore.");

            int oldWidth=((BitmapSource)image.Source).PixelWidth;
            if (!SetWindowPos(target,0,0,0,oldWidth-80,300,0x16)) throw new IOException("Cannot resize target fixture.");
            await Until(()=>((BitmapSource)image.Source).PixelWidth<oldWidth-35);
            CheckPixels(image);
            PostAppMessage(target,0x0112,0xf020,0);
            await Until(()=>image.Opacity==0);
            PostAppMessage(target,0x0112,0xf120,0);
            await Until(()=>image.Opacity==1);
            CheckPixels(image);
            Console.WriteLine("PASS minimize and restore on both ends; target resize replaces the old capture dimensions.");

            await fixture.StandardInput.WriteLineAsync("close selected");
            if (await fixture.StandardOutput.ReadLineAsync(token)!="closed") throw new IOException("The fixture did not close the selected window.");
            await Until(()=>requester.Viewer is null);
            if (remote.IsVisible || !notices.Any(x=>x.Contains("应用已关闭",StringComparison.Ordinal)))
                throw new IOException("Closing the target did not retire the isolated viewer.");
            if (requester.LastReport is not { Mode:RemoteDesktop.Mode.App, Hosting:false, Bytes:>0, AverageFps:>0, Width:>0 } ||
                host.LastReport is not { Mode:RemoteDesktop.Mode.App, Hosting:true, Bytes:>0, AverageFps:>0 })
                throw new IOException("Both ends must record duration and actual picture metrics when the shared application closes.");
            var report=Application.Current.Windows.OfType<Window>().Single(w=>w.Title=="远程会话报告" && w.Owner==localMain);
            if (!Elements<TextBlock>(report).Any(text=>text.Text=="总流量") ||
                !Elements<TextBlock>(report).Any(text=>text.Text=="会话趋势"))
                throw new IOException("The ended session did not open a visual report.");
            if (preview is not null) await SaveWindow(report,Path.ChangeExtension(preview,".report.png"));
            Click(report,"完成");
            if (report.IsVisible || requester.LastReport is null || localFiles.Peer is null)
                throw new IOException("Closing the report must keep the report available and file transfer connected.");
            Console.WriteLine("PASS closing the selected app ends sharing instead of switching targets.");
        }
        finally
        {
            localMain.Close();
            hostMain.Close();
            if (!fixture.HasExited)
            {
                await fixture.StandardInput.WriteLineAsync();
                await fixture.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }
            root.Delete(true);
        }

        async Task Until(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(15,token);
        }
    }

    private static void CheckPixels(Image image)
    {
        var bitmap=(BitmapSource)image.Source;
        var pixel=new byte[4];
        bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth/2,bitmap.PixelHeight*2/3,1,1),pixel,4,0);
        if (Math.Abs(pixel[0]-82)>10 || Math.Abs(pixel[1]-91)>10 || Math.Abs(pixel[2]-13)>10)
            throw new IOException($"Shared pixels include the overlapping unrelated window or wrong target: RGB {pixel[2]},{pixel[1]},{pixel[0]}.");
    }

    private static byte[] ImageBits(BitmapSource image)
    {
        var pixels=new byte[RemoteAppWindows.IconBytes];
        image.CopyPixels(pixels,RemoteAppWindows.IconSize*4,0);
        return pixels;
    }

    private static unsafe string? ReadShellAppId(nint hwnd)
    {
        Guid iid=new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), format=new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(hwnd,in iid,out nint store));
        byte* key=stackalloc byte[20],value=stackalloc byte[24];
        *(Guid*)key=format;
        *(uint*)(key+16)=5;
        try
        {
            var read=(delegate* unmanaged[Stdcall]<nint,byte*,byte*,int>)(*(nint**)store)[5];
            Marshal.ThrowExceptionForHR(read(store,key,value));
            try { return *(ushort*)value==31 ? Marshal.PtrToStringUni(*(nint*)(value+8)) : null; }
            finally { PropVariantClear(value); }
        }
        finally { Marshal.Release(store); }
    }

    [DllImport("user32.dll",EntryPoint="PostMessageW")]
    private static extern bool PostAppMessage(nint window,uint message,nint wp,nint lp);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint window,uint affinity);
    [DllImport("shell32.dll",ExactSpelling=true)]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd,in Guid iid,out nint store);
    [DllImport("ole32.dll")] private static extern unsafe int PropVariantClear(byte* value);
}
