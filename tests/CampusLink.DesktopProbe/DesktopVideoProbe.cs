using System;
using System.Diagnostics;
using System.IO;
using CampusLink.App;
using CampusLink.Core;

internal static class DesktopVideoProbe
{
    internal static void Run()
    {
        foreach (bool av1 in new[] {false,true})
        foreach (var (width,height) in new[] {(1280,720),(1920,1088),(2560,1600)})
        {
            using var encoder=new DesktopVideoCodec(width,height,true,hardware:av1,av1:av1);
            using var decoder=new DesktopVideoCodec(width,height,false,av1:av1);
            var bounds=new DesktopVideoBounds();
            var format=av1 ? DesktopPixels.Av1 : DesktopPixels.H264;
            var screen=new DesktopRegion(width,height,0,0,width,height);
            var bgr=new byte[width*height*4];
            var decoded=new byte[bgr.Length];
            int bytes=0,count=0;
            double cost=0,error=0;
            for (int k=0;k<120;k++)
            {
                for (int y=0;y<height;y++)
                    for (int x=0;x<width;x++)
                    {
                        int c=((x+k*4)/51+(y+k*3)/85)%10, i=(y*width+x)*4;
                        bgr[i]=(byte)(c*21); bgr[i+1]=(byte)(40+c*18); bgr[i+2]=(byte)(240-c*22);
                    }
                long start=Stopwatch.GetTimestamp();
                byte[]? sample=encoder.Encode(bgr);
                if (sample is null) continue;
                bounds.Check(new DesktopFrame(k+1,screen,sample,format));
                if (!decoder.Decode(sample,decoded)) continue;
                cost+=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                bytes+=sample.Length;
                count++;
                for (int i=0;i<bgr.Length;i+=16)
                    error+=Math.Abs(bgr[i]-decoded[i])+Math.Abs(bgr[i+1]-decoded[i+1])+Math.Abs(bgr[i+2]-decoded[i+2]);
            }
            double mae=error/(count*(bgr.Length/16d)*3);
            Console.WriteLine($"{format} hardware={encoder.Hardware} {width}x{height}: {count}/120 frames, {cost/count:F1} ms mean encode+decode, {bytes*8d/2e6:F2} Mbit/s, RGB MAE {mae:F2}");
            if (count<119 || mae>8) throw new IOException("Codec did not deliver complete, color-correct desktop frames.");
        }
    }
}
