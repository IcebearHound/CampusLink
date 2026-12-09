using System.Runtime.InteropServices;

namespace CampusLink.App;

/// <summary>Finds pixel-preserving vertical moves inside a redrawn app, even when DXGI reports only damage.</summary>
internal static class DesktopScrollDetector
{
    private const int MaxShift=240, Block=24;

    internal static DesktopRegion Find(DesktopRegion damage,int changed,ReadOnlySpan<byte> previous,ReadOnlySpan<byte> current,out int sourceY)
    {
        sourceY=0;
        if (changed<Math.Max(32_768,damage.Width*damage.Height/50) || damage.RegionHeight<96 || damage.RegionWidth<Block)
            return default;
        int width=damage.Width,height=damage.Height;
        var old=MemoryMarshal.Cast<byte,uint>(previous);
        var live=MemoryMarshal.Cast<byte,uint>(current);
        Span<int> votes=stackalloc int[MaxShift*2+1];
        votes.Clear();
        int right=damage.X+damage.RegionWidth,bottom=damage.Y+damage.RegionHeight;
        for (int x=damage.X;x<=right-Block;x+=Math.Max(Block,damage.RegionWidth/10))
        {
            for (int y=damage.Y+5;y<bottom;y+=11)
            {
                int index=y*width+x;
                var anchor=live.Slice(index,Block);
                uint a=anchor[1],b=anchor[8],c=anchor[17];
                if ((a==b && b==c) || anchor.SequenceEqual(old.Slice(index,Block))) continue;
                int from=Math.Max(0,y-MaxShift),to=Math.Min(height-1,y+MaxShift),match=-1;
                for (int candidate=from;candidate<=to;candidate++)
                {
                    int at=candidate*width+x;
                    if (old[at+1]!=a || old[at+8]!=b || old[at+17]!=c || !anchor.SequenceEqual(old.Slice(at,Block))) continue;
                    // Repeating grid lines or repeated values alone are not evidence of the displacement.
                    if (match>=0) { match=-1; break; }
                    match=candidate;
                }
                if (match>=0) votes[match-y+MaxShift]++;
            }
        }
        int best=MaxShift,runnerUp=0;
        for (int i=0;i<votes.Length;i++)
        {
            if (votes[i]>votes[best]) { runnerUp=votes[best]; best=i; }
            else if (i!=best) runnerUp=Math.Max(runnerUp,votes[i]);
        }
        int shift=best-MaxShift;
        if (shift==0 || votes[best]<6 || votes[best]<runnerUp*2) return default;

        int left=right,top=bottom,endX=0,endY=0,reused=0;
        for (int y=Math.Max(damage.Y,-shift);y<Math.Min(bottom,height-shift);y++)
            for (int x=damage.X;x<right;x+=Block)
            {
                int length=Math.Min(Block,right-x),index=y*width+x;
                var block=live.Slice(index,length);
                if (block.SequenceEqual(old.Slice(index,length)) ||
                    !block.SequenceEqual(old.Slice((y+shift)*width+x,length))) continue;
                left=Math.Min(left,x); endX=Math.Max(endX,x+length);
                top=Math.Min(top,y); endY=Math.Max(endY,y+1);
                reused+=length;
            }
        if (reused<Math.Max(8192,changed/8)) return default;
        sourceY=top+shift;
        return new(width,height,left,top,endX-left,endY-top);
    }

    // Split on clean pixel rows rather than tiles. The newly exposed strip and two
    // positions of an edited cell can otherwise share adjacent tiles and be merged.
    internal static int Patches(DesktopRegion screen,ReadOnlySpan<byte> previous,ReadOnlySpan<byte> current,Span<DesktopRegion> patches)
    {
        var old=MemoryMarshal.Cast<byte,uint>(previous);
        var live=MemoryMarshal.Cast<byte,uint>(current);
        int width=screen.Width,left=width,right=0,top=-1,count=0;
        for (int y=0;y<=screen.Height;y++)
        {
            int row=y*width;
            if (y==screen.Height || old.Slice(row,width).SequenceEqual(live.Slice(row,width)))
            {
                if (top<0) continue;
                patches[count++]=screen with {X=left,Y=top,RegionWidth=right-left,RegionHeight=y-top};
                if (count==patches.Length)
                {
                    int best=0,cost=int.MaxValue;
                    for (int i=0;i+1<count;i++)
                    {
                        var combined=Union(patches[i],patches[i+1]);
                        int added=Area(combined)-Area(patches[i])-Area(patches[i+1]);
                        if (added<cost) { cost=added; best=i; }
                    }
                    patches[best]=Union(patches[best],patches[best+1]);
                    patches[(best+2)..count].CopyTo(patches[(best+1)..]);
                    count--;
                }
                left=width; right=0; top=-1;
                continue;
            }
            if (top<0) top=y;
            int x=0;
            while (old[row+x]==live[row+x]) x++;
            left=Math.Min(left,x);
            x=width-1;
            while (old[row+x]==live[row+x]) x--;
            right=Math.Max(right,x+1);
        }
        return count;
    }

    private static int Area(DesktopRegion box)=>box.RegionWidth*box.RegionHeight;
    private static DesktopRegion Union(DesktopRegion top,DesktopRegion bottom)
    {
        int left=Math.Min(top.X,bottom.X),right=Math.Max(top.X+top.RegionWidth,bottom.X+bottom.RegionWidth);
        return top with {X=left,RegionWidth=right-left,RegionHeight=bottom.Y+bottom.RegionHeight-top.Y};
    }
}
