using System.Windows.Automation;
using System.Windows.Threading;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private const string CloudUnavailableText="无法连接 Cloudflare 配对服务，暂时不能创建在线邀请。检查网络后重试，也可以直接使用离线配对。";
    private readonly CancellationTokenSource cloudProbeLifetime=new();
    private DispatcherTimer? cloudProbeTimer;
    private Task<bool>? cloudProbe;
    private bool? cloudAvailable;
    private bool guideShowsCloud;
    private Button createPairButton=null!;
    private TextBlock createPairCaption=null!;

    internal bool? CloudAvailable => cloudAvailable;
    internal bool CloudUnavailable => CloudAvailable==false;

    internal void ShowGuideCloud(bool visible)
    {
        guideShowsCloud=visible;
        WatchCloudAvailability();
    }

    internal void WatchCloudAvailability()
    {
        if (closed) return;
        if (main.WindowState==WindowState.Minimized || (!guideShowsCloud && !main.ShowingConnectionIndicators))
        {
            cloudProbeTimer?.Stop();
            return;
        }
        if (cloudProbeTimer is null)
        {
            cloudProbeTimer=new DispatcherTimer { Interval=TimeSpan.FromSeconds(25) };
            cloudProbeTimer.Tick+=(_,_)=>_ = CheckCloudAvailability();
        }
        if (!cloudProbeTimer.IsEnabled)
        {
            cloudProbeTimer.Start();
            _=CheckCloudAvailability();
        }
    }

    private async Task<bool> CheckCloudAvailability()
    {
        if (closed) return false;
        var pending=cloudProbe ??= signaling.CheckServiceAsync(cloudProbeLifetime.Token);
        try
        {
            var available=await pending;
            if (!closed && cloudProbe==pending) SetCloudAvailability(available);
            return available;
        }
        catch (OperationCanceledException) when (closed) { return false; }
        finally { if (cloudProbe==pending) cloudProbe=null; }
    }

    private void SetCloudAvailability(bool available)
    {
        if (cloudAvailable==available || closed) return;
        cloudAvailable=available;
        ApplyCloudAppearance(createPairButton,featured:true);
        createPairCaption.Text=available ? "分享在线邀请码、二维码或链接" : "配对服务不可用 · 点击查看";
        main.RefreshConnectionView();
    }

    internal void ApplyCloudAppearance(Button button,bool featured=false)
    {
        if (CloudUnavailable)
        {
            button.SetResourceReference(Control.BackgroundProperty,"Inset");
            button.SetResourceReference(Control.ForegroundProperty,"Soft");
            button.SetResourceReference(Control.BorderBrushProperty,"Line");
            AutomationProperties.SetHelpText(button,"Cloudflare 配对服务不可用，按下可查看原因或改用离线配对。");
        }
        else
        {
            if (featured) button.SetResourceReference(Control.BackgroundProperty,"Tint");
            else button.ClearValue(Control.BackgroundProperty);
            button.ClearValue(Control.ForegroundProperty);
            button.ClearValue(Control.BorderBrushProperty);
            AutomationProperties.SetHelpText(button,"");
        }
        if (featured && button.Content is Panel row && row.Children[0] is Border tile && tile.Child is Control glyph)
        {
            tile.SetResourceReference(Border.BackgroundProperty,CloudUnavailable ? "Hover" : "Accent");
            glyph.SetResourceReference(Control.ForegroundProperty,CloudUnavailable ? "Soft" : "AccentInk");
        }
    }

    private Task StartOnline()
    {
        if (!CloudUnavailable) return Cloud(true);
        var body=Present("cloud-unavailable","暂时无法创建配对",CloudUnavailableText,"alert",compact:true);
        var actions=Actions(body);
        Button retry=null!;
        retry=DialogButton(actions,"重试创建","history",async ()=>{
            retry.IsEnabled=false;
            Feedback("正在重新检测配对服务…");
            var available=await CheckCloudAvailability();
            if (closed || dialogScene!="cloud-unavailable" || !body.IsVisible) return;
            retry.IsEnabled=true;
            if (available) await Cloud(true);
            else Feedback("仍无法连接，可以改用离线配对。",true);
        });
        DialogButton(actions,"使用离线配对","link",async ()=>await ManualOffer(),true);
        return Task.CompletedTask;
    }
}
