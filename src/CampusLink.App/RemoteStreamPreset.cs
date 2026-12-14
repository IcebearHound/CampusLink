namespace CampusLink.App;

internal sealed record RemoteStreamPreset(string Name,int Width,int Height,int MaxFps,int MaxKbps,int? StartMaxFps=null)
{
    internal static readonly RemoteStreamPreset Sharp=new("清晰",3840,2160,240,80_000);
    internal static readonly RemoteStreamPreset Balanced=new("均衡",2560,1600,60,25_000);
    internal static readonly RemoteStreamPreset Stable=new("稳连",1920,1080,30,12_000);

    // Negotiate the display ceiling once. An unmeasured link limits bitrate, not refresh:
    // the host can vary actual FPS under that ceiling without replacing the video window.
    internal static readonly RemoteStreamPreset HighRefresh=Balanced with { Name="自适应高刷",MaxFps=Sharp.MaxFps,StartMaxFps=Sharp.MaxFps };
    internal static readonly RemoteStreamPreset Cautious=HighRefresh with { Name="自适应高刷（限码率）",MaxKbps=Stable.MaxKbps };
    internal static readonly RemoteStreamPreset SlowStart=Cautious with { Name="低帧率起步",StartMaxFps=30 };

    internal static RemoteStreamPreset Recommend(DesktopLinkQuality? sample,bool complete=true) => sample switch
    {
        { TimeoutCount:>0 } or { Bars:1 or 2 } or { JitterMs:>20 }=>SlowStart,
        { Bars:>=3,ProbeCount:>=3,LatencyMs:not null,JitterMs:<=20 } when complete=>HighRefresh,
        _=>Cautious
    };

    internal string Description(uint refreshHz)
    {
        int target=MoonlightQualityPolicy.Initial(refreshHz,MaxFps);
        int start=MoonlightQualityPolicy.Initial(refreshHz,StartMaxFps ?? MaxFps);
        string fps=start<target ? $"{start} FPS 起步，自动升至最高 {target} FPS" : $"最高 {target} FPS";
        return $"源画面最高 {Width} × {Height} · {fps} · 码率上限 {MaxKbps/1000} Mbps";
    }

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
