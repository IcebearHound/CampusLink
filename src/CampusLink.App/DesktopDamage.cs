using Drawing = System.Drawing;

namespace CampusLink.App;

/// <summary>Tracks changed tiles and splits sparse updates without sending the unchanged space between them.</summary>
internal sealed class DesktopDamage(int width,int height)
{
    internal const int MaxRegions=3;
    private const int Tile=64;
    private readonly bool[,] dirty=new bool[(height+Tile-1)/Tile,(width+Tile-1)/Tile];
    private Drawing.Rectangle bounds;

    internal DesktopRegion Measure(ReadOnlySpan<byte> previous,ReadOnlySpan<byte> current,out int changed)
    {
        changed=0;
        bounds=default;
        if (previous.SequenceEqual(current)) return default;
        Array.Clear(dirty);
        int stride=width*4;
        for (int y=0;y<height;y+=Tile)
        {
            int rows=Math.Min(Tile,height-y);
            if (previous.Slice(y*stride,rows*stride).SequenceEqual(current.Slice(y*stride,rows*stride))) continue;
            for (int x=0;x<width;x+=Tile)
            {
                int columns=Math.Min(Tile,width-x);
                for (int row=y;row<y+rows;row++)
                {
                    int offset=row*stride+x*4,count=columns*4;
                    if (previous.Slice(offset,count).SequenceEqual(current.Slice(offset,count))) continue;
                    dirty[y/Tile,x/Tile]=true;
                    Include(ref bounds,x/Tile,y/Tile);
                    changed+=columns*rows;
                    break;
                }
            }
        }
        return Pixels(bounds);
    }

    internal int Split(Span<DesktopRegion> regions)
    {
        if (bounds.IsEmpty) return 0;
        Span<Drawing.Rectangle> boxes=stackalloc Drawing.Rectangle[MaxRegions];
        boxes[0]=bounds;
        int count=1;
        while (count<Math.Min(boxes.Length,regions.Length))
        {
            int best=-1,saving=0;
            Drawing.Rectangle first=default,second=default;
            for (int i=0;i<count;i++)
            {
                var box=boxes[i];
                Consider(box,i,false,ref best,ref saving,ref first,ref second);
                Consider(box,i,true,ref best,ref saving,ref first,ref second);
            }
            if (best<0) break;
            boxes[best]=first;
            boxes[count++]=second;
        }
        for (int i=0;i<count;i++) regions[i]=Pixels(boxes[i]);
        return count;
    }

    private void Consider(Drawing.Rectangle box,int index,bool rows,ref int best,ref int saving,
        ref Drawing.Rectangle first,ref Drawing.Rectangle second)
    {
        int from=rows ? box.Top : box.Left,to=rows ? box.Bottom : box.Right;
        int area=Area(box);
        for (int a=from+1;a<to-1;a++)
        {
            if (Occupied(box,a,rows)) continue;
            int start=a;
            while (a+1<to-1 && !Occupied(box,a+1,rows)) a++;
            var left=Tighten(rows ? Drawing.Rectangle.FromLTRB(box.Left,from,box.Right,start)
                                  : Drawing.Rectangle.FromLTRB(from,box.Top,start,box.Bottom));
            var right=Tighten(rows ? Drawing.Rectangle.FromLTRB(box.Left,a+1,box.Right,to)
                                   : Drawing.Rectangle.FromLTRB(a+1,box.Top,to,box.Bottom));
            int gain=area-Area(left)-Area(right);
            // Each extra image has its own encoder and acknowledgement overhead.
            if (gain<=saving || gain*8<area) continue;
            best=index;
            saving=gain;
            first=left;
            second=right;
        }
    }

    private bool Occupied(Drawing.Rectangle box,int axis,bool rows)
    {
        for (int i=rows ? box.Left : box.Top;i<(rows ? box.Right : box.Bottom);i++)
            if (rows ? dirty[axis,i] : dirty[i,axis]) return true;
        return false;
    }

    private Drawing.Rectangle Tighten(Drawing.Rectangle box)
    {
        Drawing.Rectangle result=default;
        for (int y=box.Top;y<box.Bottom;y++)
            for (int x=box.Left;x<box.Right;x++)
                if (dirty[y,x]) Include(ref result,x,y);
        return result;
    }

    private DesktopRegion Pixels(Drawing.Rectangle box)=>box.IsEmpty ? default :
        new(width,height,box.X*Tile,box.Y*Tile,Math.Min(width,box.Right*Tile)-box.X*Tile,Math.Min(height,box.Bottom*Tile)-box.Y*Tile);
    private static int Area(Drawing.Rectangle box)=>box.Width*box.Height;
    private static void Include(ref Drawing.Rectangle box,int x,int y)
    {
        var tile=new Drawing.Rectangle(x,y,1,1);
        box=box.IsEmpty ? tile : Drawing.Rectangle.Union(box,tile);
    }
}
