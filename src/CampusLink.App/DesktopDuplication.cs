using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Drawing = System.Drawing;

namespace CampusLink.App;

/// <summary>DXGI supplies new frames without a synchronous GDI screen read on every tick.</summary>
internal sealed class DesktopDuplication : IDisposable
{
    private readonly ID3D11Device device;
    private readonly ID3D11DeviceContext context;
    private readonly IDXGIOutputDuplication duplication;
    private ID3D11Texture2D? staging;
    private int sourceWidth,sourceHeight,lookupWidth;
    private int[] columns=[];
    private bool cached;

    private DesktopDuplication(ID3D11Device device,ID3D11DeviceContext context,IDXGIOutputDuplication duplication)
    {
        this.device=device;
        this.context=context;
        this.duplication=duplication;
    }

    internal static DesktopDuplication? TryOpen(Drawing.Rectangle area)
    {
        try
        {
            using var factory=DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a=0;factory.EnumAdapters1(a,out var adapter).Success;a++)
                using (adapter)
                    for (uint o=0;adapter.EnumOutputs(o,out var output).Success;o++)
                        using (output)
                        {
                            var d=output.Description;
                            var r=d.DesktopCoordinates;
                            if (!d.AttachedToDesktop || Drawing.Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom)!=area) continue;
                            // Rotated/virtual outputs can use the GDI capture path rather than returning rotated pixels.
                            if (d.Rotation!=ModeRotation.Identity) return null;
                            D3D11.D3D11CreateDevice(adapter,DriverType.Unknown,DeviceCreationFlags.BgraSupport,[FeatureLevel.Level_11_0,FeatureLevel.Level_10_1,FeatureLevel.Level_10_0],
                                out ID3D11Device device,out ID3D11DeviceContext context).CheckError();
                            try
                            {
                                using var output1=output.QueryInterface<IDXGIOutput1>();
                                return new(device,context,output1.DuplicateOutput(device));
                            }
                            catch { context.Dispose(); device.Dispose(); throw; }
                        }
        }
        catch (SharpGenException) { } // Driver/virtual output does not support duplication.
        return null;
    }

    internal unsafe bool Copy(IntPtr destination,int width,int height,bool wantInitial)
    {
        try
        {
            var result=duplication.AcquireNextFrame(wantInitial && !cached ? 16u : 0u,out var info,out var resource);
            if (result == Vortice.DXGI.ResultCode.WaitTimeout)
            {
                if (!wantInitial || !cached) return false;
            }
            else
            {
                result.CheckError();
                try
                {
                    using (resource)
                    {
                        if (info.LastPresentTime==0 && cached && !wantInitial) return false;
                        using var frame=resource.QueryInterface<ID3D11Texture2D>();
                        var d=frame.Description;
                        if (staging is null || d.Width!=sourceWidth || d.Height!=sourceHeight)
                        {
                            staging?.Dispose();
                            sourceWidth=(int)d.Width;
                            sourceHeight=(int)d.Height;
                            staging=device.CreateTexture2D(new Texture2DDescription
                            {
                                Width=d.Width,Height=d.Height,Format=d.Format,MipLevels=1,ArraySize=1,SampleDescription=new(1,0),
                                Usage=ResourceUsage.Staging,CPUAccessFlags=CpuAccessFlags.Read
                            });
                            lookupWidth=0;
                        }
                        context.CopyResource(staging,frame);
                        cached=true;
                    }
                }
                finally { duplication.ReleaseFrame(); }
            }

            var mapped=context.Map(staging!,0,MapMode.Read,Vortice.Direct3D11.MapFlags.None);
            try
            {
                int pitch=(int)mapped.RowPitch;
                byte* data=(byte*)mapped.DataPointer;
                byte* output=(byte*)destination;
                if (sourceWidth==width && sourceHeight==height)
                {
                    if (pitch==width*4) Buffer.MemoryCopy(data,output,width*height*4,width*height*4);
                    else for (int y=0;y<height;y++) Buffer.MemoryCopy(data+y*pitch,output+y*width*4,width*4,width*4);
                }
                else
                {
                    // Only used below the source resolution. A centered sample avoids smearing small UI glyphs.
                    if (lookupWidth!=width)
                    {
                        columns=new int[width];
                        for (int x=0;x<width;x++) columns[x]=Math.Min(sourceWidth-1,(int)(((2L*x+1)*sourceWidth)/(2L*width)));
                        lookupWidth=width;
                    }
                    for (int y=0;y<height;y++)
                    {
                        int row=Math.Min(sourceHeight-1,(int)(((2L*y+1)*sourceHeight)/(2L*height)));
                        uint* input=(uint*)(data+row*pitch), target=(uint*)output+y*width;
                        for (int x=0;x<width;x++) target[x]=input[columns[x]];
                    }
                }
            }
            finally { context.Unmap(staging!,0); }
            return true;
        }
        catch (SharpGenException ex) { throw new IOException("Windows 屏幕捕获已中断，请重新发起共享。",ex); }
    }

    public void Dispose()
    {
        staging?.Dispose();
        duplication.Dispose();
        context.Dispose();
        device.Dispose();
    }
}
