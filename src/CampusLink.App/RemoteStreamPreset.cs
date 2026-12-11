namespace CampusLink.App;

internal sealed record RemoteStreamPreset(string Name,int Width,int Height,int MaxFps,int MaxKbps)
{
    internal static readonly RemoteStreamPreset Sharp=new("清晰",3840,2160,240,80_000);
    internal static readonly RemoteStreamPreset Balanced=new("均衡",2560,1600,60,25_000);
    internal static readonly RemoteStreamPreset Stable=new("稳连",1920,1080,30,12_000);

    internal static RemoteStreamPreset Recommend(DesktopLinkQuality? sample) => sample switch
    {
        // Small control probes can rule out a bad start, but cannot establish video capacity.
        { Bars:>=3,ProbeCount:>=3,TimeoutCount:0,LatencyMs:not null,JitterMs:<=20 }=>Balanced,
        _=>Stable
    };

    internal string Description(uint refreshHz) =>
        $"源画面最高 {Width} × {Height} · {MoonlightQualityPolicy.Initial(refreshHz,MaxFps)} FPS · 码率上限 {MaxKbps/1000} Mbps";

    internal int Bitrate(MoonlightDisplay display,int fps)
    {
        if (display.Size.IsEmpty) return MaxKbps;
        // Reduce the initial budget when the source is smaller or the stream steps down.
        // Sunshine ABR may lower it further based on the video link.
        double pixels=(double)display.Size.Width*display.Size.Height/(1920*1080);
        double estimate=20_000*pixels*Math.Sqrt(fps/60.0);
        return (int)Math.Clamp(estimate,4_000,MaxKbps);
    }
}
