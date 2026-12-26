using System.Windows.Automation;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private const string CloudUnavailableText="无法连接 Cloudflare 配对服务，暂时不能创建在线邀请。检查网络后重试，也可以直接使用离线配对。";
    private Button createPairButton=null!;
    private TextBlock createPairCaption=null!;

    internal ReachabilityProbe CloudStatus { get; }
    private bool CloudUnavailable => CloudStatus.Available==false;

    private void RefreshCloudPairing()
    {
        if (CloudStatus.Available==true && knownRelay is { IsReady:false } relay) relay.RetryNow();
        PaintInviteShortcut(inviteShortcut,inviteHint);
        if (dialogScene=="add-device") PaintCloudChoice(addDeviceTarget);
        main.RefreshConnectionView();
    }

    internal void PaintInviteShortcut(Button button,TextBlock hint)
    {
        ApplyCloudAppearance(button,featured:true);
        hint.Text=CloudUnavailable ? "服务不可用 · 查看" : "配对码、链接或二维码";
    }

    private Room? addDeviceTarget;

    private void PaintCloudChoice(Room? target)
    {
        addDeviceTarget=target;
        ApplyCloudAppearance(createPairButton,featured:true);
        createPairCaption.Text=CloudUnavailable ? "配对服务不可用 · 点击查看" :
            target is null ? "分享配对码、链接或二维码" : "邀请一台或多台设备加入此组";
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

    private Task StartOnlineFor(Room? target)
    {
        Task Create()=>target is null ? Cloud(true) : InviteOnline(target);
        if (!CloudUnavailable) return Create();
        var body=Present("cloud-unavailable","暂时无法创建配对",CloudUnavailableText,"alert",compact:true);
        var actions=Actions(body);
        Button retry=null!;
        retry=DialogButton(actions,"重试创建","history",async ()=>{
            retry.IsEnabled=false;
            Feedback("正在重新检测配对服务…");
            var available=await CloudStatus.CheckAsync();
            if (closed || dialogScene!="cloud-unavailable" || !body.IsVisible) return;
            retry.IsEnabled=true;
            if (available) { DismissDialog(); await Create(); }
            else Feedback("仍无法连接，可以改用离线配对。",true);
        });
        DialogButton(actions,"使用离线配对","link",async ()=>await ManualOffer(target),true);
        return Task.CompletedTask;
    }
}
