using System;
using System.Diagnostics;
using System.IO;
using CampusLink.App;
using CampusLink.Core;

internal static class OfficeDeltaProbe
{
    internal static void Run()
    {
        const int width=1920,height=1080;
        using var capture=new DesktopCapture(new(0,0,width,height),width);
        var reconstructed=new byte[width*height*4];
        capture.Pixels.Fill(0xf1);
        var initial=Capture(out var initialCost);
        if (initial is not { Region.Full:true } || !initialCost.Initial)
            throw new IOException("The first office capture did not establish a full image.");
        Apply(initial);
        if (Capture(out _) is not null || capture.HasPending)
            throw new IOException("An unchanged desktop queued an image.");

        // A spreadsheet edit can update both the formula bar and a cell far from it.
        Paint(6,8,38,15);
        Paint(width-46,height-21,38,20);
        var first=Capture(out var cost);
        var second=capture.TakePending();
        if (cost.Motion || cost.Initial || first is not { Region.Full:false } || second is not { Region.Full:false } ||
            capture.HasPending || Area(first)+Area(second)!=64*(64+56))
            throw new IOException("Two distant edits were not sent as two tightly scoped image regions.");
        Apply(first);
        Apply(second);
        if (!capture.Pixels.SequenceEqual(reconstructed) || Capture(out _) is not null)
            throw new IOException("Lossless patches failed to reconstruct the desktop or were sent twice.");

        // Adjacent changed tiles should still coalesce into one update.
        Paint(60,200,12,10);
        var adjacent=Capture(out _);
        if (adjacent is not { Region.RegionWidth:128,Region.RegionHeight:64 } || capture.HasPending)
            throw new IOException("An adjacent pair of changed tiles was unnecessarily split.");
        Apply(adjacent);
        if (!capture.Pixels.SequenceEqual(reconstructed)) throw new IOException("A coalesced patch lost source pixels.");

        // Bound the number of packets even when many distant windows update.
        for (int x=5;x<width-64;x+=320) Paint(x,325,8,12);
        int patches=0;
        for (var part=Capture(out _);part is not null;part=capture.TakePending())
        {
            Apply(part);
            patches++;
        }
        if (patches!=3 || !capture.Pixels.SequenceEqual(reconstructed))
            throw new IOException("Patch count was unbounded or some separated changes were lost.");

        capture.Pixels.Fill(0x48);
        if (Capture(out var motion) is not { Region.Full:true } || !motion.Motion || capture.HasPending)
            throw new IOException("Large screen motion was unexpectedly split into office patches.");
        Console.WriteLine($"PASS office deltas: distant edits used {Area(first)+Area(second):N0} of {width*height:N0} pixels and {first.Image.Length+second.Image.Length:N0} encoded bytes; lossless reconstruction, idle and motion paths");

        DesktopFrame? Capture(out DesktopCapture.FrameCost cost) =>
            capture.EncodeCaptured(Stopwatch.GetTimestamp(),77,false,out cost);
        static int Area(DesktopFrame frame) => frame.Region.RegionWidth*frame.Region.RegionHeight;

        void Paint(int left,int top,int w,int h)
        {
            for (int y=top;y<top+h;y++)
                for (int x=left;x<left+w;x++)
                {
                    var pixel=capture.Pixels.Slice((y*width+x)*4,4);
                    pixel[0]=(byte)(x*7);
                    pixel[1]=(byte)(y*11);
                    pixel[2]=(byte)((x+y)*13);
                }
        }

        void Apply(DesktopFrame frame)
        {
            var r=frame.Region;
            int stride=r.RegionWidth*4;
            var pixels=new byte[stride*r.RegionHeight];
            frame.DecodeLossless(pixels);
            for (int row=0;row<r.RegionHeight;row++)
                pixels.AsSpan(row*stride,stride).CopyTo(reconstructed.AsSpan(((r.Y+row)*width+r.X)*4,stride));
        }
    }
}
