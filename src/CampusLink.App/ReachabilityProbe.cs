using System.Net.NetworkInformation;
using System.Windows.Threading;

namespace CampusLink.App;

/// <summary>Keeps one reachability result current for the lifetime of the window, including in the tray.</summary>
internal sealed class ReachabilityProbe : IDisposable
{
    private const int FirstRetrySeconds=5;
    private readonly Window owner;
    private readonly Func<CancellationToken,Task<bool>> probe;
    private readonly CancellationTokenSource lifetime=new();
    private readonly DispatcherTimer timer=new(DispatcherPriority.Background);
    private (Task<bool> Pending,int Revision)? current;
    private int revision;
    private int retrySeconds=FirstRetrySeconds;
    private bool started,disposed;

    internal ReachabilityProbe(Window owner,Func<CancellationToken,Task<bool>> probe)
    {
        this.owner=owner;
        this.probe=probe;
        timer.Tick+=(_,_)=>_ = CheckAsync();
    }

    internal bool? Available { get; private set; }
    internal bool Checking => current is not null;
    internal bool CanRefresh => !disposed && Available==false && !Checking;
    internal event Action? Changed;
    internal event Action? AvailabilityChanged;

    internal void Start()
    {
        if (started || disposed) return;
        started=true;
        NetworkChange.NetworkAddressChanged+=NetworkChanged;
        _=CheckAsync();
    }

    private void NetworkChanged(object? sender,EventArgs args) =>
        _=owner.Dispatcher.InvokeAsync(() =>
        {
            retrySeconds=FirstRetrySeconds;
            _=CheckAsync();
        },DispatcherPriority.Background);

    internal async Task<bool> CheckAsync()
    {
        if (disposed) return false;
        if (current is not { } check)
        {
            timer.Stop();
            check=(probe(lifetime.Token),revision);
            current=check;
            Changed?.Invoke();
        }
        var (pending,startedAt)=check;
        try
        {
            bool available=await pending;
            // A pairing request can report newer evidence while a health check is in flight.
            if (current?.Pending==pending && revision==startedAt) Report(available);
            return !disposed && (Available ?? available);
        }
        catch (OperationCanceledException) when (disposed) { return false; }
        finally
        {
            if (current?.Pending==pending)
            {
                current=null;
                if (!disposed)
                {
                    Changed?.Invoke();
                    Schedule();
                }
            }
        }
    }

    internal void Report(bool available)
    {
        if (disposed) return;
        revision++;
        if (Available==available) return;
        Available=available;
        AvailabilityChanged?.Invoke();
        Changed?.Invoke();
        Schedule();
    }

    private void Schedule()
    {
        if (!started || disposed || Checking) return;
        timer.Stop();
        if (Available==false)
        {
            timer.Interval=TimeSpan.FromSeconds(retrySeconds);
            retrySeconds=Math.Min(60,retrySeconds*2);
        }
        else
        {
            retrySeconds=FirstRetrySeconds;
            timer.Interval=TimeSpan.FromSeconds(owner.IsVisible && owner.WindowState!=WindowState.Minimized ? 25 : 120);
        }
        timer.Start();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed=true;
        if (started) NetworkChange.NetworkAddressChanged-=NetworkChanged;
        timer.Stop();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
