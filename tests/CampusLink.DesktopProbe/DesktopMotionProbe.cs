using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CampusLink.App;
using CampusLink.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

internal static class DesktopMotionProbe
{
    internal static async Task VerifyCodecsAsync(CancellationToken ct)
    {
        var temp=Directory.CreateTempSubdirectory("campuslink-codec-loopback-");
        try
        {
            int tick=0;
            var result=await Measure(new(0,0,1920,1072),temp.FullName,0,0,DesktopVideoFormats.All,ct,
                draw:capture =>
                {
                    var pixels=MemoryMarshal.Cast<byte,uint>(capture.Pixels);
                    tick++;
                    for (int i=0;i<pixels.Length;i+=512)
                        pixels.Slice(i,Math.Min(512,pixels.Length-i)).Fill((uint)(((i/512+tick*3)%47)*0x050403));
                });
            Console.WriteLine($"PASS live synthetic capture through WebRTC; negotiated and decoded each codec | {result}");
        }
        finally { temp.Delete(); }
    }

    internal static async Task RunAsync(CancellationToken ct,DesktopVideoFormats video)
    {
        var display=Forms.Screen.PrimaryScreen?.Bounds ?? throw new IOException("The motion probe requires an active monitor.");
        int rasterWidth=1536,rasterHeight=1024;
        var brush=new ImageBrush(Pattern(rasterWidth,rasterHeight))
        {
            Stretch=Stretch.Fill,TileMode=TileMode.Tile,ViewportUnits=BrushMappingMode.Absolute,
            Viewport=new(0,0,rasterWidth,rasterHeight)
        };
        var shift=new TranslateTransform();
        brush.Transform=shift;
        var fixture=new Window
        {
            WindowStyle=WindowStyle.None,ResizeMode=ResizeMode.NoResize,WindowStartupLocation=WindowStartupLocation.Manual,
            ShowInTaskbar=false,Topmost=true,Title="CampusLink motion benchmark",
            Content=new Grid {Background=brush}
        };
        fixture.SourceInitialized+=(_,_) =>
        {
            if (!SetWindowPos(new WindowInteropHelper(fixture).Handle,new(-1),display.X,display.Y,display.Width,display.Height,0x10))
                throw new IOException("Cannot cover the test display.");
        };
        long sourceFrames=0;
        TimeSpan previous=TimeSpan.MinValue;
        void Animate(object? _,EventArgs e)
        {
            TimeSpan time=((RenderingEventArgs)e).RenderingTime;
            if (time==previous) return;
            previous=time;
            long tick=Interlocked.Increment(ref sourceFrames);
            shift.X=tick*9%rasterWidth;
            shift.Y=tick*7%rasterHeight;
        }
        fixture.Show();
        CompositionTarget.Rendering+=Animate;
        var temp=Directory.CreateTempSubdirectory("campuslink-motion-");
        try
        {
            foreach (var (delay,mbps) in new[] {(0,0),(45,0),(45,25),(45,7)})
            {
                long starting=Interlocked.Read(ref sourceFrames);
                var began=Stopwatch.GetTimestamp();
                var result=await Task.Run(()=>Measure(display,temp.FullName,delay,mbps,video,ct),ct);
                double source=(Interlocked.Read(ref sourceFrames)-starting)/Stopwatch.GetElapsedTime(began).TotalSeconds;
                Console.WriteLine($"Full-screen motion | extra ACK {delay} ms | modeled cap {mbps} Mbit/s (0 = off) | source {source:F0} fps | {result}");
            }
        }
        finally { CompositionTarget.Rendering-=Animate; fixture.Close(); temp.Delete(); }
    }

    private static async Task<string> Measure(Drawing.Rectangle area,string root,int delay,int mbps,DesktopVideoFormats video,CancellationToken token,
        Action<DesktopCapture>? draw=null)
    {
        using var local=new BrowserRtc(true,useStun:false,desktopEnabled:true,desktopVideo:video);
        using var remote=new BrowserRtc(false,useStun:false,desktopEnabled:true,desktopVideo:video);
        using var a=new BrowserTransfers(root);
        using var b=new BrowserTransfers(root);
        remote.RemoteDescription(await local.LocalDescriptionAsync(true,token),true);
        local.RemoteDescription(await remote.LocalDescriptionAsync(false,token),false);
        await Task.WhenAll(a.AttachAsync(local,token),b.AttachAsync(remote,token));
        var host=a.Desktop ?? throw new IOException("Desktop channel unavailable.");
        var viewer=b.Desktop ?? throw new IOException("Desktop channel unavailable.");
        await Task.WhenAll(host.WaitReadyAsync(token),viewer.WaitReadyAsync(token));
        if (host.RemoteVideo!=video || viewer.RemoteVideo!=video) throw new IOException("Desktop codec negotiation lost capabilities.");

        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(7.5));
        var ct=lifetime.Token;
        var stream=new DesktopStream(host.RemoteVideo);
        using var decoder=new DesktopVideoDecoder();
        var bounds=new DesktopVideoBounds();
        var id=Guid.NewGuid();
        var painted=Channel.CreateUnbounded<(int Sequence,long Due)>();
        var start=Stopwatch.GetTimestamp();
        var capture=Task.Factory.StartNew(()=>stream.Run(area,host,id,ct,draw),CancellationToken.None,
            TaskCreationOptions.LongRunning,TaskScheduler.Default);
        var feedback=Task.Run(async ()=>{
            await foreach (var update in painted.Reader.ReadAllAsync(ct))
            {
                double wait=(update.Due-Stopwatch.GetTimestamp())/(double)Stopwatch.Frequency;
                if (wait>.001) await Task.Delay(TimeSpan.FromSeconds(wait),ct);
                DesktopPresentation.Acknowledge(viewer,id,update.Sequence);
            }
        },CancellationToken.None);
        var replies=Task.Run(async ()=>{
            await foreach (var msg in host.ReadAsync(ct))
                if (DesktopProtocol.TryRead(msg,out var type,out var sid) && type==DesktopMessage.Presented && sid==id)
                    stream.Presented(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(DesktopProtocol.HeaderSize)));
        },CancellationToken.None);
        var reader=new DesktopFrameReader();
        var widths=new Dictionary<(DesktopPixels Format,int Width),int>();
        var times=new List<long>();
        var deliveredFormats=DesktopVideoFormats.None;
        long bytes=0,transmitUntil=start;
        try
        {
            await foreach (var msg in viewer.ReadAsync(ct))
            {
                if (!DesktopProtocol.TryRead(msg,out var type,out var sid) || sid!=id) continue;
                var content=msg.AsMemory(DesktopProtocol.HeaderSize);
                if (type==DesktopMessage.Frame) reader.Start(content.Span);
                if (type!=DesktopMessage.Pixels || reader.Read(content.Span) is not { } frame) continue;
                if (DesktopVideoEncoder.Flag(frame.Format)!=DesktopVideoFormats.None) bounds.Check(frame);
                bool drawn=Decode(frame,decoder);
                if (drawn) deliveredFormats|=DesktopVideoEncoder.Flag(frame.Format);
                var now=Stopwatch.GetTimestamp();
                long delivered=now;
                if (mbps>0)
                {
                    transmitUntil=Math.Max(transmitUntil,now)+
                        (long)(8d*frame.Image.Length/(mbps*1e6)*Stopwatch.Frequency);
                    delivered=transmitUntil;
                }
                if (delay==0 && mbps==0) DesktopPresentation.Acknowledge(viewer,id,frame.Sequence);
                else painted.Writer.TryWrite((frame.Sequence,delivered+delay*Stopwatch.Frequency/1000));
                if (!drawn || Stopwatch.GetElapsedTime(start,delivered).TotalSeconds>7.5) continue;
                now=delivered;
                if (Stopwatch.GetElapsedTime(start,now).TotalSeconds<2.5) continue;
                times.Add(now);
                var label=(frame.Format,frame.Region.Width);
                widths[label]=widths.GetValueOrDefault(label)+1;
                bytes+=frame.Image.Length;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            lifetime.Cancel();
            try { await Task.WhenAll(capture,replies,feedback); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        if (draw is not null && deliveredFormats!=video)
            throw new IOException($"Automatic selection sent {deliveredFormats}; expected trials for {video}.");
        if (times.Count<5) throw new IOException("Motion capture produced too few frames.");
        double seconds=Stopwatch.GetElapsedTime(times[0],times.Last()).TotalSeconds;
        var gaps=times.Zip(times.Skip(1),(left,right)=>Stopwatch.GetElapsedTime(left,right).TotalMilliseconds).Order().ToArray();
        return $"{(times.Count-1)/seconds:F1} delivered fps | p95 interval {gaps[(int)(.95*(gaps.Length-1))]:F1} ms | {8*bytes/seconds/1e6:F1} Mbit/s | frame mix {string.Join(", ",widths.OrderByDescending(k=>k.Value).Select(k=>$"{k.Key.Format}/{k.Key.Width}:{k.Value}"))}";
    }

    private static bool Decode(DesktopFrame frame,DesktopVideoDecoder decoder)
    {
        int len=frame.Region.RegionWidth*frame.Region.RegionHeight*4;
        byte[] output=ArrayPool<byte>.Shared.Rent(len);
        try
        {
            if (frame.Format==DesktopPixels.LosslessBgr32) { frame.DecodeLossless(output.AsSpan(0,len)); return true; }
            if (DesktopVideoEncoder.Flag(frame.Format)!=DesktopVideoFormats.None)
            {
                return decoder.Decode(frame,output.AsSpan(0,len));
            }
            using var jpeg=new MemoryStream(frame.Image,false);
            var decoded=BitmapDecoder.Create(jpeg,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
            BitmapSource pixels=new FormatConvertedBitmap(decoded,PixelFormats.Bgr32,null,0);
            pixels.CopyPixels(output,frame.Region.RegionWidth*4,0);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(output); }
    }

    private static BitmapSource Pattern(int width,int height)
    {
        var pixels=new byte[width*height*4];
        var random=new Random(1275);
        var detail=new byte[width*height];
        random.NextBytes(detail);
        for (int y=0;y<height;y++)
            for (int x=0;x<width;x++)
            {
                int i=y*width+x, noise=detail[i]/12;
                double h=Math.Sin(x*.009+y*.003)+Math.Sin(x*.021-y*.012);
                pixels[4*i]=(byte)(114+43*Math.Sin(y*.018)+29*h+noise);
                pixels[4*i+1]=(byte)(126+47*Math.Sin(x*.016-y*.008)+21*h+noise);
                pixels[4*i+2]=(byte)(133+49*Math.Sin(x*.012+y*.011)+28*h+noise);
            }
        var image=BitmapSource.Create(width,height,96,96,PixelFormats.Bgr32,null,pixels,width*4);
        image.Freeze();
        return image;
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int width,int height,uint flags);
}
