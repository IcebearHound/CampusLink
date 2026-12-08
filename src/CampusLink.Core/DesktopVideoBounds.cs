namespace CampusLink.Core;

/// <summary>Reject oversized coded sequences before asking the Windows video decoder to allocate surfaces.</summary>
public sealed class DesktopVideoBounds
{
    private DesktopPixels format;
    private int width,height;
    private bool configured;

    public void Check(DesktopFrame frame)
    {
        var region=frame.Region;
        if (!region.Valid || !region.Full || (region.Width&15)!=0 || (region.Height&15)!=0 ||
            frame.Format is not (DesktopPixels.Av1 or DesktopPixels.H264)) throw Invalid();
        if (format!=frame.Format || width!=region.Width || height!=region.Height)
        {
            format=frame.Format;
            width=region.Width;
            height=region.Height;
            configured=false;
        }

        if (format==DesktopPixels.Av1) CheckAv1(frame.Image);
        else CheckAvc(frame.Image);
        if (!configured) throw Invalid();
    }

    private void CheckAv1(ReadOnlySpan<byte> bytes)
    {
        for (int i=0;i<bytes.Length;)
        {
            int header=bytes[i++], type=(header>>3)&15;
            if ((header&0x83)!=2) throw Invalid(); // AV1 low-overhead OBU, explicit payload size.
            if ((header&4)!=0 && ++i>bytes.Length) throw Invalid();
            int size=0;
            for (int shift=0;;shift+=7)
            {
                if (i==bytes.Length || shift>=28) throw Invalid();
                int part=bytes[i++];
                size|=(part&127)<<shift;
                if ((part&128)==0) break;
            }
            if (size>bytes.Length-i) throw Invalid();
            if (type==1)
            {
                var bits=new Bits(bytes.Slice(i,size),false);
                if (bits.Read(3)>2) throw Invalid(); // seq_profile
                bits.Skip(1); // still_picture
                if (bits.Flag()) bits.Skip(5);
                else
                {
                    int delayBits=0;
                    if (bits.Flag()) // timing_info_present_flag
                    {
                        bits.Skip(64);
                        if (bits.Flag()) bits.Unsigned();
                        if (bits.Flag())
                        {
                            delayBits=bits.Read(5)+1;
                            bits.Skip(42);
                        }
                    }
                    bool displayDelay=bits.Flag();
                    int points=bits.Read(5)+1;
                    for (int p=0;p<points;p++)
                    {
                        bits.Skip(12);
                        if (bits.Read(5)>7) bits.Skip(1);
                        if (delayBits!=0 && bits.Flag()) bits.Skip(delayBits*2+1);
                        if (displayDelay && bits.Flag()) bits.Skip(4);
                    }
                }
                int w=bits.Read(4)+1,h=bits.Read(4)+1;
                if (bits.Read(w)+1!=width || bits.Read(h)+1!=height) throw Invalid();
                configured=true;
            }
            else if (type is 3 or 6 && !configured) throw Invalid(); // Frame header or combined frame.
            i+=size;
        }
    }

    private void CheckAvc(ReadOnlySpan<byte> bytes)
    {
        int i=StartCode(bytes,0,out int nal);
        if (i<0 || i>1) throw Invalid();
        while (i>=0)
        {
            if (nal>=bytes.Length || (bytes[nal]&128)!=0) throw Invalid();
            int next=StartCode(bytes,nal+1,out int after);
            int type=bytes[nal]&31;
            if (type==7)
            {
                var bits=new Bits(bytes[(nal+1)..(next<0 ? bytes.Length : next)],true);
                int profile=bits.Read(8);
                bits.Skip(16);
                if (bits.Unsigned()>31) throw Invalid();
                if (profile is not (66 or 77 or 88))
                {
                    int chroma=bits.Unsigned();
                    if (chroma>3) throw Invalid();
                    if (chroma==3) bits.Skip(1);
                    if (bits.Unsigned()>6 || bits.Unsigned()>6) throw Invalid();
                    bits.Skip(1);
                    if (bits.Flag())
                        for (int set=0;set<(chroma==3 ? 12 : 8);set++)
                        {
                            if (!bits.Flag()) continue;
                            int nextScale=8;
                            for (int k=0;k<(set<6 ? 16 : 64) && nextScale!=0;k++)
                                nextScale=(nextScale+bits.Signed())&255;
                        }
                }
                bits.Unsigned();
                int poc=bits.Unsigned();
                if (poc==0) bits.Unsigned();
                else if (poc==1)
                {
                    bits.Skip(1);
                    bits.Signed();
                    bits.Signed();
                    int count=bits.Unsigned();
                    if (count>255) throw Invalid();
                    for (int k=0;k<count;k++) bits.Signed();
                }
                else if (poc!=2) throw Invalid();
                bits.Unsigned();
                bits.Skip(1);
                int w=bits.Unsigned()+1,h=bits.Unsigned()+1;
                if (!bits.Flag() || w!=width/16 || h!=height/16) throw Invalid();
                configured=true;
            }
            else if (type is >=1 and <=5 && !configured) throw Invalid();
            i=next;
            nal=after;
        }
    }

    private static int StartCode(ReadOnlySpan<byte> bytes,int i,out int nal)
    {
        for (;i+2<bytes.Length;i++)
            if (bytes[i]==0 && bytes[i+1]==0 && bytes[i+2]==1)
            { nal=i+3; return i; }
        nal=0;
        return -1;
    }

    private static InvalidDataException Invalid()=>new("远程视频的编码或尺寸不符合协商。");

    private ref struct Bits(ReadOnlySpan<byte> source,bool rbsp)
    {
        private readonly ReadOnlySpan<byte> bytes=source;
        private int offset,remaining,zeros;
        private byte value;
        private int Bit()
        {
            if (remaining==0)
            {
                if (offset>=bytes.Length) throw Invalid();
                value=bytes[offset++];
                if (rbsp && zeros==2 && value==3)
                {
                    if (offset>=bytes.Length) throw Invalid();
                    zeros=0;
                    value=bytes[offset++];
                }
                zeros=value==0 ? zeros+1 : 0;
                remaining=8;
            }
            return (value>>--remaining)&1;
        }
        internal bool Flag()=>Bit()!=0;
        internal void Skip(int n) { while(n-->0) Bit(); }
        internal int Read(int n)
        {
            int result=0;
            for (int i=0;i<n;i++) result=(result<<1)|Bit();
            return result;
        }
        internal int Unsigned()
        {
            int zero=0;
            while (!Flag()) if (++zero>24) throw Invalid();
            return (1<<zero)-1+Read(zero);
        }
        internal int Signed()
        {
            int value=Unsigned();
            return (value&1)==0 ? -(value>>1) : (value+1)>>1;
        }
    }
}
