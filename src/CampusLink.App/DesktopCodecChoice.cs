namespace CampusLink.App;

internal readonly record struct DesktopVideoRequest(int Bitrate,DesktopVideoFormats Format,int Trial);
internal readonly record struct DesktopVideoSample(DesktopVideoFormats Format,int Trial,double AgeAtSend);

/// <summary>Sample real motion, but never restart a working codec in the middle of a burst.</summary>
internal sealed class DesktopCodecChoice
{
    private DesktopVideoFormats available,remaining,current,winner;
    private int edge,trial,samples;
    private double cost,best;
    private bool constrained,started,settled;

    internal DesktopVideoRequest Plan(DesktopVideoFormats formats,int size,bool tight,int bitrate,bool quiet=false)
    {
        bool profileChanged=edge!=size || constrained!=tight;
        edge=size;
        constrained=tight;
        if (!started)
        {
            // The first still-image ACK can refine our choice before any video is sent.
            var candidate=First(formats,tight);
            if (candidate!=current) BeginTrial(candidate);
            remaining=formats;
            best=double.PositiveInfinity;
        }
        else if ((formats&current)==0)
        {
            // A real codec failure can fall back immediately; it is not a new trial round.
            settled=true;
            var fallback=First(formats,tight);
            if (fallback!=current) BeginTrial(fallback);
        }
        else if (!settled && profileChanged)
        {
            // Re-measure only this codec in the new profile. Don't resurrect completed
            // trials or compare scores across different sizes or bandwidth regimes.
            remaining|=current;
            winner=DesktopVideoFormats.None;
            best=double.PositiveInfinity;
            BeginTrial(current); // Invalidate pending samples, not the encoder.
        }
        available=formats;
        remaining&=formats;
        if (winner!=DesktopVideoFormats.None && (formats&winner)==0)
        {
            winner=DesktopVideoFormats.None;
            best=double.PositiveInfinity;
        }
        if (started && !settled && quiet && (current&remaining)==0)
        {
            if (remaining!=DesktopVideoFormats.None)
                BeginTrial(First(remaining,tight));
            else
            {
                settled=true;
                if (winner!=DesktopVideoFormats.None && winner!=current) BeginTrial(winner);
            }
        }
        return new(bitrate,current,trial);
    }

    internal void Started(DesktopVideoSample sample)
    {
        if (started || (available&sample.Format)==0) return;
        // The first queued output may have used the encoder's own fallback.
        if (sample.Format!=current) BeginTrial(sample.Format);
        started=true;
    }

    internal void Observe(DesktopVideoSample sample,int bytes,double ackMs,int bitrate)
    {
        if (!started || settled || sample.Trial!=trial || sample.Format!=current || current==DesktopVideoFormats.None ||
            (available&(available-1))==0 || (current&remaining)==0) return;
        // Latency includes capture/encode, network, decode and presenting the frame. Charge extra
        // for payload on a tight link, where leaving headroom avoids a new queue.
        cost+=sample.AgeAtSend+ackMs+(constrained ? 1 : .2)*8000d*bytes/bitrate;
        if (++samples<(winner==DesktopVideoFormats.None ? 24 : 12)) return;
        double score=cost/samples;
        if (score<best*.95) { winner=current; best=score; }
        remaining&=~current;
    }

    private void BeginTrial(DesktopVideoFormats format)
    {
        current=format;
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
