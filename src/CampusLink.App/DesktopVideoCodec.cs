using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;
using Keys = Vortice.MediaFoundation.MediaTypeAttributeKeys;

namespace CampusLink.App;

/// <summary>Low-latency Media Foundation transforms, with no B-frame reordering.</summary>
internal sealed class DesktopVideoCodec : IDisposable
{
    private static readonly Lazy<bool> MediaFoundation=new(()=>MFStartup(false).Success);
    private static readonly Guid Av1=new("31305641-0000-0010-8000-00aa00389b71");
    private static readonly Guid Hevc=new("43564548-0000-0010-8000-00aa00389b71");
    private static readonly Guid EncoderId=new("6ca50344-051a-4ded-9779-a43305165e35");
    private static readonly Guid DecoderId=new("62ce7e72-4c71-4d20-b15d-452831a87d9d");
    private static readonly Guid ColorConverterId=new("98230571-0087-4204-b020-3282538e57d3");
    private static readonly Guid LowLatency=new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid RateControl=new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid MeanRate=new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid GopSize=new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid ZeroBFrames=new("8d390aac-dc5c-4200-b57f-814d04babab2");
    private static readonly Guid ApiId=new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");

    private static readonly Lazy<DesktopVideoFormats> Receive=new(ProbeReceivers);
    internal static DesktopVideoFormats ReceiveFormats=>Receive.Value;

    private readonly IMFTransform codec, converter;
    private readonly IMFMediaEventGenerator? hardwareEvents;
    private readonly DesktopFrameClock? eventClock;
    internal bool Hardware=>hardwareEvents is not null;
    private readonly int width,height,rgbBytes;
    private readonly long duration;
    private long timestamp;
    private byte[]? decoderScratch;
    private int YuvBytes=>width*height*3/2;

    internal DesktopVideoCodec(int width,int height,bool encode,int bitsPerSecond=8_000_000,int fps=60,bool hardware=false,
        DesktopPixels format=DesktopPixels.H264)
    {
        if (!MediaFoundation.Value) throw new IOException("Windows 媒体组件不可用。");
        this.width=width; this.height=height; rgbBytes=width*height*4; duration=10_000_000/fps;
        var subtype=format switch
        {
            DesktopPixels.Av1=>Av1, DesktopPixels.Hevc=>Hevc, DesktopPixels.H264=>VideoFormatGuids.H264,
            _=>throw new ArgumentOutOfRangeException(nameof(format))
        };
        codec=encode && hardware || format!=DesktopPixels.H264 ? OpenTransform(subtype,encode) : Create(encode ? EncoderId : DecoderId);
        try { converter=Create(ColorConverterId); }
        catch { codec.Dispose(); throw; }
        try
        {
            using var compressed=VideoType(subtype,width,height,fps);
            using var nv12=VideoType(VideoFormatGuids.NV12,width,height,fps,width);
            using var rgb=VideoType(VideoFormatGuids.Rgb32,width,height,fps,width*4);
            using var attributes=codec.Attributes;
            attributes.Set(LowLatency,1u);
            if (attributes.GetUInt32(TransformAttributeKeys.TransformAsync,out uint asyncFlag).Success && asyncFlag==1)
            {
                attributes.Set(TransformAttributeKeys.TransformAsyncUnlock,1u).CheckError();
                hardwareEvents=codec.QueryInterface<IMFMediaEventGenerator>();
                eventClock=new(CancellationToken.None);
            }
            if (encode)
            {
                compressed.Set(Keys.AvgBitrate,(uint)bitsPerSecond);
                if (format==DesktopPixels.H264) compressed.Set(Keys.Mpeg2Profile,77u);
                if (format==DesktopPixels.Hevc) compressed.Set(Keys.Mpeg2Profile,1u); // Main, 8-bit 4:2:0
                SetCodecValue(RateControl,0);
                SetCodecValue(ZeroBFrames,0);
                SetCodecValue(GopSize,(uint)(fps*2));
                codec.SetOutputType(0,compressed,0);
                codec.SetInputType(0,nv12,0);
            }
            else
            {
                if (format==DesktopPixels.Hevc) compressed.Set(Keys.Mpeg2Profile,1u);
                codec.SetInputType(0,compressed,0);
                SelectDecoderOutput();
            }
            converter.SetInputType(0,encode ? rgb : nv12,0);
            converter.SetOutputType(0,encode ? nv12 : rgb,0);
            Start(codec);
            Start(converter);
        }
        catch { Dispose(); throw; }
    }

    internal void SetBitrate(int value) => SetCodecValue(MeanRate,(uint)value);

    internal byte[]? Encode(ReadOnlySpan<byte> bgr)
    {
        using var input=MakeSample(bgr,timestamp,duration);
        timestamp+=duration;
        converter.ProcessInput(0,input,0);
        using var yuv=Read(converter,YuvBytes) ?? throw new IOException("Windows 色彩转换没有返回画面。");
        yuv.SampleTime=input.SampleTime; yuv.SampleDuration=duration;
        WaitFor(MediaEventTypes.TransformNeedInput);
        codec.ProcessInput(0,yuv,0);
        WaitFor(MediaEventTypes.TransformHaveOutput);
        using var sample=Read(codec,0);
        if (sample is null) return null;
        using var buffer=sample.ConvertToContiguousBuffer();
        buffer.Lock(out var start,out _,out int len);
        try { unsafe { return new ReadOnlySpan<byte>((void*)start,len).ToArray(); } }
        finally { buffer.Unlock(); }
    }

    internal bool Decode(ReadOnlySpan<byte> bytes,Span<byte> output) => Decode(bytes,output,out _,false);

    internal bool Decode(ReadOnlySpan<byte> bytes,Span<byte> output,out long presentationTime,bool readTime=true)
    {
        presentationTime=0;
        using var input=MakeSample(bytes,timestamp,duration);
        timestamp+=duration;
        WaitFor(MediaEventTypes.TransformNeedInput);
        codec.ProcessInput(0,input,0);
        WaitFor(MediaEventTypes.TransformHaveOutput);
        using var yuv=Read(codec,YuvBytes,SelectDecoderOutput);
        if (yuv is null) return false;
        if (readTime) presentationTime=yuv.SampleTime;
        IMFSample? linear=null;
        try
        {
            if (yuv.TotalLength==0)
            {
                using var surface=yuv.GetBufferByIndex(0);
                using var twoD=surface.QueryInterface<IMF2DBuffer>();
                if (twoD.ContiguousLength!=YuvBytes) throw new IOException("视频表面尺寸不符。");
                var scratch=decoderScratch ??=new byte[YuvBytes];
                twoD.ContiguousCopyTo(scratch,scratch.Length);
                linear=MakeSample(scratch,input.SampleTime,duration);
            }
            converter.ProcessInput(0,linear ?? yuv,0);
        }
        finally { linear?.Dispose(); }
        using var rgb=Read(converter,rgbBytes);
        if (rgb is null) return false;
        using var buffer=rgb.ConvertToContiguousBuffer();
        buffer.Lock(out var start,out _,out int len);
        try
        {
            if (len!=rgbBytes) throw new IOException("视频解码尺寸与协商值不符。");
            unsafe { new ReadOnlySpan<byte>((void*)start,len).CopyTo(output); }
        }
        finally { buffer.Unlock(); }
        return true;
    }

    private void SelectDecoderOutput()
    {
        for (int i=0;;i++)
        {
            using var type=codec.GetOutputAvailableType(0,i);
            if (type.GetGUID(Keys.Subtype)!=VideoFormatGuids.NV12) continue;
            ulong size=type.GetUInt64(Keys.FrameSize);
            if ((size>>32)!=(uint)width || (uint)size!=(uint)height)
                throw new IOException($"视频尺寸与共享尺寸不符（{size>>32} × {(uint)size}）。");
            codec.SetOutputType(0,type,0);
            return;
        }
    }

    private static void Start(IMFTransform transform)
    {
        transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming,0);
        transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream,0);
    }

    private static IMFMediaType VideoType(Guid format,int width,int height,int fps,int stride=0)
    {
        var type=MFCreateMediaType();
        try
        {
            type.Set(Keys.MajorType,MediaTypeGuids.Video);
            type.Set(Keys.Subtype,format);
            type.Set(Keys.FrameSize,((ulong)width<<32)|(uint)height);
            type.Set(Keys.FrameRate,((ulong)fps<<32)|1);
            type.Set(Keys.PixelAspectRatio,(1UL<<32)|1);
            type.Set(Keys.InterlaceMode,2u);
            if (stride!=0) type.Set(Keys.DefaultStride,(uint)stride);
            return type;
        }
        catch { type.Dispose(); throw; }
    }

    private static DesktopVideoFormats ProbeReceivers()
    {
        var result=DesktopVideoFormats.None;
        foreach (var (format,flag) in new[] {(DesktopPixels.H264,DesktopVideoFormats.H264),
            (DesktopPixels.Av1,DesktopVideoFormats.Av1),(DesktopPixels.Hevc,DesktopVideoFormats.Hevc)})
        {
            try { using var decoder=new DesktopVideoCodec(1280,720,false,format:format); result|=flag; }
            catch (Exception ex) when (Unavailable(ex)) { }
        }
        return result;
    }

    internal static bool Unavailable(Exception ex)=>
        ex is SharpGenException or COMException or DllNotFoundException or EntryPointNotFoundException or IOException;

    private static IMFTransform OpenTransform(Guid format,bool encode)
    {
        var type=new RegisterTypeInfo {GuidMajorType=MediaTypeGuids.Video,GuidSubtype=format};
        using var transforms=encode ? MFTEnumEx(TransformCategoryGuids.VideoEncoder,4|64,null,type) :
            MFTEnumEx(TransformCategoryGuids.VideoDecoder,1|4|64,type,null);
        foreach (var activate in transforms)
            if (activate.ActivateObject<IMFTransform>(out var value).Success && value is not null) return value;
        throw new IOException("未找到支持协商格式的 Windows 视频组件。");
    }

    private unsafe void WaitFor(MediaEventTypes expected)
    {
        if (hardwareEvents is null) return;
        var pointer=hardwareEvents.NativePointer;
        var get=(delegate* unmanaged[Stdcall]<IntPtr,int,IntPtr*,int>)(*(IntPtr**)pointer)[3];
        long start=Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds<140)
        {
            IntPtr raw=IntPtr.Zero;
            Result result=get(pointer,1,&raw); // IMFMediaEventGenerator::GetEvent(MF_EVENT_FLAG_NO_WAIT)
            // Thread.Sleep(1) can round up to a scheduler tick for each hardware frame.
            if (result==ResultCode.NoEventsAvailable) { eventClock!.Wait(1); continue; }
            result.CheckError();
            using var evt=new IMFMediaEvent(raw);
            evt.Status.CheckError();
            if (evt.EventType==expected) return;
        }
        throw new IOException("Windows 硬件编码器未及时返回画面。");
    }

    private static IMFTransform Create(Guid clsid)
    {
        Marshal.ThrowExceptionForHR(CoCreateInstance(clsid,IntPtr.Zero,1,typeof(IMFTransform).GUID,out var obj));
        return new IMFTransform(obj);
    }

    private static IMFSample MakeSample(ReadOnlySpan<byte> bytes,long timestamp,long duration)
    {
        var sample=MFCreateSample();
        try
        {
            using var buffer=MFCreateMemoryBuffer(bytes.Length);
            buffer.Lock(out var start,out _,out _);
            try { unsafe { bytes.CopyTo(new Span<byte>((void*)start,bytes.Length)); } }
            finally { buffer.Unlock(); }
            buffer.CurrentLength=bytes.Length;
            sample.AddBuffer(buffer);
            sample.SampleTime=timestamp;
            sample.SampleDuration=duration;
            return sample;
        }
        catch { sample.Dispose(); throw; }
    }

    private static unsafe IMFSample? Read(IMFTransform transform,int minBytes,Action? streamChanged=null)
    {
        for (int attempt=0;attempt<2;attempt++)
        {
            var info=transform.GetOutputStreamInfo(0);
            IMFSample? allocated=null;
            IMFSample? output=null;
            try
            {
                if ((info.Flags&0x300)==0) // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES
                {
                    allocated=MFCreateSample();
                    using var buffer=MFCreateMemoryBuffer(Math.Max(minBytes,info.Size));
                    allocated.AddBuffer(buffer);
                }
                // Preserve the sample identity: an MFT may return the caller's pointer without AddRef.
                var data=new NativeOutput {Sample=allocated?.NativePointer ?? IntPtr.Zero};
                int status=0;
                var method=(delegate* unmanaged[Stdcall]<IntPtr,int,int,NativeOutput*,int*,int>)(*(IntPtr**)transform.NativePointer)[25];
                Result result=method(transform.NativePointer,0,1,&data,&status);
                if (data.Events!=IntPtr.Zero) Marshal.Release(data.Events);
                output=data.Sample==allocated?.NativePointer ? allocated :
                    data.Sample==IntPtr.Zero ? null : new IMFSample(data.Sample);
                if (result==ResultCode.TransformNeedMoreInput) return null;
                if (result==ResultCode.TransformStreamChange && streamChanged is not null) { streamChanged(); continue; }
                result.CheckError();

                var value=output ?? throw new IOException("Windows 视频组件没有返回画面。");
                output=null;
                if (ReferenceEquals(value,allocated)) allocated=null;
                return value;
            }
            finally
            {
                if (!ReferenceEquals(allocated,output)) output?.Dispose();
                allocated?.Dispose();
            }
        }
        throw new IOException("视频解码格式未能稳定。");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOutput
    {
        public int StreamId;
        public IntPtr Sample;
        public int Status;
        public IntPtr Events;
    }

    private unsafe void SetCodecValue(Guid key,uint value)
    {
        if (Marshal.QueryInterface(codec.NativePointer,in ApiId,out var api)<0) return;
        try
        {
            // ICodecAPI::SetValue(const GUID*, VARIANT*); VT_UI4 for bit-rate and GOP controls.
            var variant=new VariantUInt {Type=19,Value=value};
            var method=(delegate* unmanaged[Stdcall]<IntPtr,Guid*,VariantUInt*,int>)(*(IntPtr**)api)[9];
            method(api,&key,&variant);
        }
        finally { Marshal.Release(api); }
    }

    [StructLayout(LayoutKind.Explicit,Size=24)]
    private struct VariantUInt
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint Value;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid,IntPtr outer,uint context,in Guid iid,out IntPtr ptr);

    public void Dispose()
    {
        eventClock?.Dispose();
        hardwareEvents?.Dispose();
        converter.Dispose();
        MFShutdownObject(codec);
        codec.Dispose();
    }
}
