using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using Drawing=System.Drawing;

namespace CampusLink.App;

/// <summary>Captures a Windows compositor item, never a region of a monitor.</summary>
internal sealed class RemoteAppCapture : IDisposable
{
    private static readonly Guid ItemInterop=new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid ItemInterface=new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid DxgiAccess=new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid Session6=new("D7419236-BE20-5E9F-BCD6-C4E98FD6AFDC");
    private readonly RemoteAppWindows.Target target;
    private readonly GraphicsCaptureItem item;
    private readonly ID3D11Device device;
    private readonly ID3D11DeviceContext context;
    private IDirect3DDevice? graphics;
    private Direct3D11CaptureFramePool? pool;
    private GraphicsCaptureSession? session;
    private ID3D11Texture2D? staging;
    private SizeInt32 poolSize;
    private int closed;
    private readonly bool secondaryWindows;

    internal static bool Supported => OperatingSystem.IsWindowsVersionAtLeast(10,0,19041) && GraphicsCaptureSession.IsSupported();

    internal RemoteAppCapture(RemoteAppWindows.Target target,bool secondaryWindows=false)
    {
        if (!Supported || !target.Available) throw new IOException("当前应用窗口无法共享。");
        this.target=target;
        this.secondaryWindows=secondaryWindows;
        item=CreateWindowItem(target.Handle);
        D3D11.D3D11CreateDevice(null,DriverType.Hardware,DeviceCreationFlags.BgraSupport,[FeatureLevel.Level_11_0],out device,out context).CheckError();
        try
        {
            using var dxgi=device.QueryInterface<IDXGIDevice>();
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer,out nint pointer));
            try { graphics=MarshalInterface<IDirect3DDevice>.FromAbi(pointer); }
            finally { Marshal.Release(pointer); }
            item.Closed+=ItemClosed;
            StartCapture(item.Size);
        }
        catch { Dispose(); throw; }
    }

    private void ItemClosed(GraphicsCaptureItem sender,object args) => Volatile.Write(ref closed,1);
    internal bool Closed => Volatile.Read(ref closed)!=0 || !target.Exists;
    internal bool Available => target.Available;

    private void StartCapture(SizeInt32 size)
    {
        if (size.Width is <1 or >16384 || size.Height is <1 or >16384)
            throw new IOException("此应用窗口的尺寸无法采集。");
        if (!target.Available) throw new IOException("应用窗口已不可用。");
        StopCapture();
        // Leave room to grow without recreating the capture surface on each resize.
        poolSize=new SizeInt32 { Width=(size.Width+255)&~255,Height=(size.Height+255)&~255 };
        pool=Direct3D11CaptureFramePool.CreateFreeThreaded(graphics!,DirectXPixelFormat.B8G8R8A8UIntNormalized,2,poolSize);
        session=pool.CreateCaptureSession(item);
        if (OperatingSystem.IsWindowsVersionAtLeast(10,0,19041)) session.IsCursorCaptureEnabled=false;
        if (secondaryWindows) IncludeSecondaryWindows(session);
        session.StartCapture();
    }

    // IGraphicsCaptureSession6 is available on Windows 11 24H2 and later. Query
    // the optional interface so older Windows builds can still capture the main item.
    private static unsafe void IncludeSecondaryWindows(GraphicsCaptureSession session)
    {
        using var reference=MarshalInspectable<GraphicsCaptureSession>.CreateMarshaler(session);
        if (Marshal.QueryInterface(reference!.ThisPtr,in Session6,out nint pointer)!=0) return;
        try
        {
            var set=(delegate* unmanaged[Stdcall]<nint,byte,int>)(*(nint**)pointer)[7];
            _=set(pointer,1);
        }
        finally { Marshal.Release(pointer); }
    }

    private void StopCapture()
    {
        session?.Dispose();
        session=null;
        pool?.Dispose();
        pool=null;
    }

    internal Direct3D11CaptureFrame? Take()
    {
        var frame=pool!.TryGetNextFrame();
        if (frame is null) return null;
        SizeInt32 size=frame.ContentSize;
        if (size.Width>0 && size.Height>0 && size.Width<=poolSize.Width && size.Height<=poolSize.Height) return frame;
        // A larger frame is clipped to the old surface; request a new one at the right size.
        frame.Dispose();
        if (size.Width>0 && size.Height>0 && target.Available)
        {
            try { StartCapture(size); }
            catch (IOException) when (!target.Available) { } // The owner minimized between the frame and pool resize.
        }
        return null;
    }

    internal unsafe void Copy(Direct3D11CaptureFrame frame,Drawing.Rectangle crop,DesktopCapture destination)
    {
        using var surface=frame.Surface;
        using var reference=MarshalInterface<IDirect3DSurface>.CreateMarshaler(surface);
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(reference!.ThisPtr,in DxgiAccess,out nint access));
        nint texture;
        try
        {
            Guid iid=typeof(ID3D11Texture2D).GUID;
            var get=(delegate* unmanaged[Stdcall]<nint,Guid*,nint*,int>)(*(nint**)access)[3];
            Marshal.ThrowExceptionForHR(get(access,&iid,&texture));
        }
        finally { Marshal.Release(access); }
        using var source=new ID3D11Texture2D(texture);
        var desc=source.Description;
        if (crop.Right>desc.Width || crop.Bottom>desc.Height) throw new IOException("应用画面尺寸已改变。");
        if (staging is null || staging.Description.Width!=desc.Width || staging.Description.Height!=desc.Height)
        {
            staging?.Dispose();
            staging=device.CreateTexture2D(new Texture2DDescription
            {
                Width=desc.Width,Height=desc.Height,Format=desc.Format,MipLevels=1,ArraySize=1,SampleDescription=new(1,0),
                Usage=ResourceUsage.Staging,CPUAccessFlags=CpuAccessFlags.Read
            });
        }
        context.CopyResource(staging,source);
        var mapped=context.Map(staging,0,MapMode.Read,Vortice.Direct3D11.MapFlags.None);
        try
        {
            int width=destination.Screen.Width,height=destination.Screen.Height;
            fixed (byte* data=destination.Pixels)
            {
                for (int y=0;y<height;y++)
                {
                    int from=crop.Y+(int)((2L*y+1)*crop.Height/(2L*height));
                    var row=(uint*)((byte*)mapped.DataPointer+from*mapped.RowPitch)+crop.X;
                    var output=(uint*)data+y*width;
                    if (width==crop.Width) Buffer.MemoryCopy(row,output,width*4,width*4);
                    else for (int x=0;x<width;x++) output[x]=row[(int)((2L*x+1)*crop.Width/(2L*width))];
                }
            }
        }
        finally { context.Unmap(staging,0); }
    }

    private static unsafe GraphicsCaptureItem CreateWindowItem(nint window)
    {
        using var factory=ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(factory.ThisPtr,in ItemInterop,out nint interop));
        try
        {
            Guid iid=ItemInterface;
            var create=(delegate* unmanaged[Stdcall]<nint,nint,Guid*,nint*,int>)(*(nint**)interop)[3];
            nint capture;
            Marshal.ThrowExceptionForHR(create(interop,window,&iid,&capture));
            try { return MarshalInspectable<GraphicsCaptureItem>.FromAbi(capture); }
            finally { Marshal.Release(capture); }
        }
        finally { Marshal.Release(interop); }
    }

    public void Dispose()
    {
        item.Closed-=ItemClosed;
        StopCapture();
        graphics?.Dispose();
        staging?.Dispose();
        context.Dispose();
        device.Dispose();
    }

    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice,out nint graphicsDevice);
}
