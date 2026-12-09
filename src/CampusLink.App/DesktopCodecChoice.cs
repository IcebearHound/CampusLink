namespace CampusLink.App;

internal readonly record struct DesktopVideoRequest(int Bitrate,DesktopVideoFormats Format,int Trial);
internal readonly record struct DesktopVideoSample(DesktopVideoFormats Format,int Trial,double AgeAtSend);

/// <summary>Compare real motion frames, excluding transform startup and stale acknowledgements.</summary>
internal sealed class DesktopCodecChoice
{
    private DesktopVideoFormats available,remaining,current,winner;
    private int edge,trial,samples;
    private double cost,best;
    private bool constrained;

    internal DesktopVideoRequest Plan(DesktopVideoFormats formats,int size,bool tight,int bitrate)
    {
        if (available!=formats || edge!=size || constrained!=tight)
        {
            available=remaining=formats;
            edge=size;
            constrained=tight;
            winner=DesktopVideoFormats.None;
            best=double.PositiveInfinity;
            Next();
        }
        return new(bitrate,current,trial);
    }

    internal void Observe(DesktopVideoSample sample,int bytes,double ackMs,int bitrate)
    {
        if (sample.Trial!=trial || sample.Format!=current || current==DesktopVideoFormats.None ||
            (available&(available-1))==0 || (current&remaining)==0) return;
        // Latency includes capture/encode, network, decode and presenting the frame. Charge extra
        // for payload on a tight link, where leaving headroom avoids a new queue.
        cost+=sample.AgeAtSend+ackMs+(constrained ? 1 : .2)*8000d*bytes/bitrate;
        if (++samples<(winner==DesktopVideoFormats.None ? 24 : 12)) return;
        double score=cost/samples;
        if (score<best*.95) { winner=current; best=score; }
        remaining&=~current;
        Next();
    }

    private void Next()
    {
        current=remaining!=DesktopVideoFormats.None ? First(remaining,constrained) : winner;
        trial++;
        samples=0;
        cost=0;
    }

    internal static DesktopVideoFormats First(DesktopVideoFormats formats,bool tight)
    {
        if (tight && (formats&DesktopVideoFormats.Av1)!=0) return DesktopVideoFormats.Av1;
        if (!tight && (formats&DesktopVideoFormats.H264)!=0) return DesktopVideoFormats.H264;
        if ((formats&DesktopVideoFormats.Hevc)!=0) return DesktopVideoFormats.Hevc;
        return formats; // The only remaining option, or None.
    }
}
