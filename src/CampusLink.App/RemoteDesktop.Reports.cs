namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    internal DesktopSessionReport? LastReport { get; private set; }
    private PopupWindow? reportWindow;

    private DesktopSessionMetrics BeginMetrics(Session s)
    {
        s.Link ??= new(clock);
        return s.Metrics ??= new(clock,s.Streaming);
    }

    private void PublishReport(DesktopSessionReport report,bool show)
    {
        LastReport=report;
        if (show && !disposed && Application.Current is not App { Quitting:true })
            ShowReport(main,activate:!report.Hosting);
    }

    internal void ShowReport(Window owner, bool activate=true)
    {
        if (LastReport is not { } report) return;
        reportWindow?.Close();
        var window=reportWindow=DesktopReportView.Create(report,owner,activate);
        window.Closed+=(_,_) => { if (reportWindow==window) reportWindow=null; };
        window.Show();
    }
}
