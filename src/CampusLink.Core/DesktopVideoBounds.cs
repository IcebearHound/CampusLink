namespace CampusLink.Core;

/// <summary>Reject oversized coded sequences before asking the Windows video decoder to allocate surfaces.</summary>
public sealed class DesktopVideoBounds
{
    private DesktopPixels format;
    private int width,height;
    private bool configured;
    private uint hevcSps;
    private ulong hevcPps;

    public void Check(DesktopFrame frame)
    {
        var region=frame.Region;
        if (!region.Valid || !region.Full || (region.Width&15)!=0 || (region.Height&15)!=0 ||
            frame.Format is not (DesktopPixels.Av1 or DesktopPixels.H264 or DesktopPixels.Hevc)) throw Invalid();
        if (format!=frame.Format || width!=region.Width || height!=region.Height)
        {
            format=frame.Format;
            width=region.Width;
            height=region.Height;
            configured=false;
            hevcSps=0;
            hevcPps=0;
        }

        if (format==DesktopPixels.Av1) CheckAv1(frame.Image);
        else if (format==DesktopPixels.Hevc) CheckHevc(frame.Image);
        else CheckAvc(frame.Image);
        if (!configured) throw Invalid();
    }

    private void CheckHevc(ReadOnlySpan<byte> bytes)
    {
        int offset=StartCode(bytes,0,out int nal);
        if (offset<0 || offset>1) throw Invalid();
        while (offset>=0)
        {
            if (nal+2>=bytes.Length || (bytes[nal]&0x81)!=0 || (bytes[nal+1]&0xf8)!=0 ||
                (bytes[nal+1]&7)==0) throw Invalid(); // Only single-layer streams.
            int next=StartCode(bytes,nal+2,out int after);
            int end=next<0 ? bytes.Length : next;
            var bits=new Bits(bytes[(nal+2)..end],true);
            int kind=(bytes[nal]>>1)&63;
            if (kind==32)
            {
                bits.Skip(6);
                if (bits.Read(6)!=0) throw Invalid(); // vps_max_layers_minus1
            }
            else if (kind==33)
            {
                bits.Skip(4);
                int layers=bits.Read(3);
                if (layers>6) throw Invalid();
                bits.Skip(1);
                SkipHevcProfile(ref bits,layers);
                int id=bits.Unsigned(),chroma=bits.Unsigned();
                if (id>15 || chroma!=1) throw Invalid(); // 4:2:0 only
                int w=bits.Unsigned(),h=bits.Unsigned();
                if (w<width || h<height || w>width+63 || h>height+63) throw Invalid();
                if (bits.Flag())
                {
                    w-=2*(bits.Unsigned()+bits.Unsigned());
                    h-=2*(bits.Unsigned()+bits.Unsigned());
                }
                if (w!=width || h!=height || bits.Unsigned()!=0 || bits.Unsigned()!=0 || bits.Unsigned()>12)
                    throw Invalid(); // Visible size, luma/chroma bit depth, log2_max_pic_order_cnt_lsb_minus4.
                int first=bits.Flag() ? 0 : layers;
                for (int i=first;i<=layers;i++)
                {
                    int pictures=bits.Unsigned(),reorder=bits.Unsigned();
                    if (pictures>15 || reorder>pictures) throw Invalid();
                    bits.Unsigned();
                }
                hevcSps|=1u<<id;
            }
            else if (kind==34)
            {
                int id=bits.Unsigned(),sps=bits.Unsigned();
                if (id>63 || sps>15 || (hevcSps&(1u<<sps))==0) throw Invalid();
                hevcPps|=1UL<<id;
            }
            else if (kind<32)
            {
                bits.Skip(1);
                if (kind is >=16 and <=23) bits.Skip(1);
                int pps=bits.Unsigned();
                if (pps>63 || (hevcPps&(1UL<<pps))==0) throw Invalid();
                configured=true;
            }
            offset=next;
            nal=after;
        }
    }

    private static void SkipHevcProfile(ref Bits bits,int layers)
    {
        bits.Skip(96); // general profile, compatibility/constraint flags and level
        if (layers==0) return;
        Span<int> flags=stackalloc int[layers];
        for (int i=0;i<layers;i++) flags[i]=bits.Read(2);
        bits.Skip(2*(8-layers));
        foreach (var flag in flags)
        {
            if ((flag&2)!=0) bits.Skip(88);
            if ((flag&1)!=0) bits.Skip(8);
        }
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
