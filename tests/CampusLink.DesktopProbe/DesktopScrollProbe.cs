using System;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using CampusLink.App;
using CampusLink.Core;
using Drawing=System.Drawing;

internal static partial class Program
{
    private static async Task ScrollBenchmark(bool onlyPixels,CancellationToken ct)
    {
        const int width=1280,height=720;
        var sheet=new ScrollSheet(width,height);
        using (var capture=new DesktopCapture(new(0,0,width,height),width,scrolling:true))
        {
            sheet.Draw(capture,0);
            var initial=capture.EncodeCaptured(Stopwatch.GetTimestamp(),77,false,out _);
            if (initial is not { Region.Full:true,Format:DesktopPixels.LosslessBgr32 })
                throw new IOException("The test spreadsheet did not establish an exact baseline.");
            var rendered=new byte[capture.Pixels.Length];
            initial.DecodeLossless(rendered);
            var viewer=new DesktopViewer("测试表格",_=>{},_=>true,()=>{},_=>{},_=>{},_=>{});
            try
            {
                viewer.ShowFrame(initial.Region,rendered,initial.Format);
                int previous=0;
                foreach (int step in new[] {1,4,1,0})
                {
                    sheet.Draw(capture,step,edit:true);
                    if (capture.EncodeCaptured(Stopwatch.GetTimestamp(),77,false,out _) is not { Format:DesktopPixels.Scroll } frame)
                        throw new IOException($"The spreadsheet did not reuse the preceding pixels at row {step}.");
                    if (capture.HasPending) throw new IOException("A scroll update was split into multiple presentations.");
                    var update=DesktopScroll.Decode(frame);
                    int patchPixels=update.Patches.Sum(p=>p.Region.RegionWidth*p.Region.RegionHeight);
                    if (update.Patches.Count<2 || patchPixels>width*(Math.Abs(step-previous)*24+40))
                        throw new IOException($"Row {previous} to {step}: shifted {update.SourceY} to {update.Target}; {patchPixels} residual pixels in {string.Join(", ",update.Patches.Select(x=>x.Region))} instead of the exposed strip and an edit.");
                    previous=step;
                    viewer.ShowScroll(update);
                    var bitmap=Elements<Image>((DependencyObject)viewer.Content).Select(x=>x.Source).OfType<WriteableBitmap>().Single();
                    bitmap.CopyPixels(rendered,width*4,0);
                    var pixels=capture.Pixels;
                    for (int i=0;i<pixels.Length;i+=4)
                        if (!pixels.Slice(i,3).SequenceEqual(rendered.AsSpan(i,3)))
                            throw new IOException($"Exact scroll reconstruction differs at pixel {i/4}.");
                }
            }
            finally { viewer.Close(); }
        }
        Console.WriteLine("PASS scrolling both directions, exposed rows, simultaneous edit and exact WPF viewer reconstruction");
        if (onlyPixels) return;

        var temp=Directory.CreateTempSubdirectory("campuslink-scroll-");
        try
        {
            foreach (int cap in new[] {0,8})
                foreach (bool reuse in new[] {false,true})
                {
                    long started=0;
                    ScrollSheet current=sheet;
                    string result=await DesktopMotionProbe.MeasureScroll(temp.FullName,cap,reuse,capture =>
                    {
                        if (current.Width!=capture.Screen.Width || current.Height!=capture.Screen.Height)
                            current=new ScrollSheet(capture.Screen.Width,capture.Screen.Height);
                        if (started==0) started=Stopwatch.GetTimestamp();
                        int offset=(int)(Stopwatch.GetElapsedTime(started).TotalSeconds*30)%64;
                        current.Draw(capture,offset<=32 ? offset : 64-offset);
                    },ct);
                    Console.WriteLine($"Spreadsheet | {(cap==0 ? "localhost" : "8 Mbit/s model")} | reuse {reuse}: {result}");
                }
        }
        finally { temp.Delete(); }
    }
}

internal sealed class ScrollSheet
{
    private const int Row=24, Rows=72, Left=48, Top=80;
    private readonly int right,bottom,gridWidth;
    private readonly byte[] data;
    public int Width { get; }
    public int Height { get; }

    internal ScrollSheet(int width,int height)
    {
        Width=width; Height=height;
        right=width-80; bottom=Top+(height-Top-32)/Row*Row;
        gridWidth=right-Left;
        using var bitmap=new Drawing.Bitmap(gridWidth,Rows*Row,PixelFormat.Format32bppRgb);
        using var g=Drawing.Graphics.FromImage(bitmap);
        using var font=new Drawing.Font("Segoe UI",14,Drawing.GraphicsUnit.Pixel);
        using var band=new Drawing.SolidBrush(Drawing.Color.FromArgb(243,247,252));
        using var grid=new Drawing.Pen(Drawing.Color.FromArgb(213,220,233));
        g.Clear(Drawing.Color.White);
        g.TextRenderingHint=TextRenderingHint.SingleBitPerPixelGridFit;
        var random=new Random(5019);
        int column=Math.Max(84,gridWidth/12);
        for (int row=0;row<Rows;row++)
        {
            int y=row*Row;
            if ((row&1)==0) g.FillRectangle(band,0,y,gridWidth,Row);
            g.DrawLine(grid,0,y,gridWidth-1,y);
            for (int x=0;x<gridWidth-62;x+=column)
                g.DrawString(random.Next(10,9_999_999).ToString("D7"),font,Drawing.Brushes.MidnightBlue,x+5,y+2);
        }
        for (int x=0;x<gridWidth;x+=column) g.DrawLine(grid,x,0,x,Rows*Row-1);
        var bits=bitmap.LockBits(new(0,0,gridWidth,Rows*Row),ImageLockMode.ReadOnly,PixelFormat.Format32bppRgb);
        try
        {
            data=new byte[gridWidth*Rows*Row*4];
            Marshal.Copy(bits.Scan0,data,0,data.Length);
        }
        finally { bitmap.UnlockBits(bits); }
    }

    internal void Draw(DesktopCapture capture,int offset,bool edit=false)
    {
        var pixels=capture.Pixels;
        var words=MemoryMarshal.Cast<byte,uint>(pixels);
        words.Fill(0xffeef1f7);
        words.Slice(0,Width*42).Fill(0xff163e34);
        words.Slice(Width*(Top-21),Width*21).Fill(0xffdbe7ec);
        for (int y=Top;y<bottom;y++)
            data.AsSpan((y-Top+offset*Row)*gridWidth*4,gridWidth*4).CopyTo(pixels.Slice((y*Width+Left)*4,gridWidth*4));
        if (edit)
            for (int y=Top+124;y<Top+140;y++)
                words.Slice(y*Width+Width/3,62).Fill(0xff6ca85e);
    }
}
