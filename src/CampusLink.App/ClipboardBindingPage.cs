using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

public partial class MainWindow
{
    private ClipboardHistory? clipHistory;
    private readonly TextBlock bindingStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel clipRows = new();
    private Button? bindingToggle, clearClips;
    private string? clipboardProblem;
    private static readonly UTF8Encoding StrictUtf8 = new(false,true);
    private ClipboardHistory History => clipHistory ??= new(cache);

    private void AddClipboardBinding(Panel page)
    {
        var card = Card(page,"绑定剪贴板","两端都开启后，新复制的文本和图片会自动出现在对方的剪贴板。","clipboard");
        bindingToggle = Action(Actions(card),"开启绑定",ToggleClipboardBinding,true,"link");
        bindingStatus.Margin = new(0,5,0,1);
        bindingStatus.SetResourceReference(TextBlock.ForegroundProperty,"Soft");
        card.Children.Add(bindingStatus);

        var history = Card(page,"剪贴板记录","最多保留最近 30 条 · 仅保存在这台电脑。","history");
        clearClips = Action(Actions(history),"清空记录",() =>
        {
            if (Prompt("清空剪贴板记录？","本机记录将被删除，当前系统剪贴板和对方记录不受影响。",
                [("取消",0),("清空记录",1)]) == 1)
                CleanClipboardHistory(null, showFailures:true);
        }, icon: "trash");
        history.Children.Add(clipRows);
        ChangeHistory(() => { });
    }

    private void ToggleClipboardBinding()
    {
        if (browser.ClipboardBinding is not { } live) return;
        clipboardProblem = null;
        try { live.Enable(!live.Enabled); }
        catch (IOException) { clipboardProblem = "连接已断开，未能更改绑定。"; }
        RefreshClipboardBinding();
    }

    internal void RefreshClipboardBinding()
    {
        if (bindingToggle is null) return;
        var live = browser.ClipboardBinding;
        if (live?.Active != true) clipboardProblem = null;
        bindingToggle.Content = live?.Enabled == true ? "解除绑定" : "开启绑定";
        Glyph.SetIcon(bindingToggle, live?.Enabled == true ? "close" : "link");
        bindingToggle.IsEnabled = live is not null;
        bindingStatus.Text = clipboardProblem ?? (live is null
            ? browser.Connected ? "对方版本不支持绑定，请更新两端。" : "先配对设备，再开启绑定。"
            : live.Active ? $"已与「{browser.PeerName}」绑定 · 正在双向同步"
            : live.Enabled ? "等待对方开启绑定。暂未共享剪贴板。" : "未开启 · 不读取新的复制内容");
    }

    private void ClipboardFeedback(string message)
    {
        state.ClipboardNote = message;
        if (browser.ClipboardBinding?.Active != true) return;
        clipboardProblem = message;
        RefreshClipboardBinding();
    }

    internal async Task ApplyBoundClipboard(BrowserClipboard live, int revision, string kind, byte[] bytes, string peer)
    {
        if (browser.ClipboardBinding != live || !live.CanApply(revision)) return;
        try
        {
            var content = new DataObject();
            if (kind == "text")
            {
                string value = StrictUtf8.GetString(bytes);
                if (InvitationLink.MayContainInvite(value) || ClipboardBridge.IsShortCode(value)) return;
                content.SetText(value);
            }
            else content.SetImage(await Task.Run(() => ClipboardBridge.DecodePng(bytes)));
            for (int attempt = 0; ; attempt++)
            {
                if (browser.ClipboardBinding != live || !live.CanApply(revision)) return;
                try { WriteBoundData(content); break; }
                catch (ExternalException) when (attempt < 4) { await Task.Delay(40 * (attempt + 1)); }
            }
            clipboardProblem = null;
            RefreshClipboardBinding();
            RecordBoundClipboard(kind,bytes,"对方 · " + peer);
        }
        catch (Exception ex) when (ex is ExternalException or IOException or ArgumentException or InvalidOperationException or NotSupportedException or FormatException)
        {
            clipboardProblem = "未能写入对方复制的内容。";
            RefreshClipboardBinding();
        }
    }

    private static void WriteBoundData(DataObject content)
    {
        content.SetData(ClipboardBridge.Origin,"local-only");
        content.SetData(ClipboardBridge.Private,new MemoryStream(new byte[1]));
        Clipboard.SetDataObject(content,true);
    }

    private void RecordBoundClipboard(string kind, byte[] bytes, string source)
    {
        clipboardProblem = null;
        RefreshClipboardBinding();
        ChangeHistory(() => History.Add(kind,bytes,source));
    }

    private void ChangeHistory(Action change)
    {
        try { change(); PaintClipboardHistory(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        { state.Say("无法更新本机剪贴板记录，请检查配置目录权限。"); }
    }

    private (int Removed, int Failed) CleanClipboardHistory(DateTime? cutoff, bool showFailures = false)
    {
        var result = History.Trim(cutoff);
        PaintClipboardHistory();
        if (showFailures && result.Failed > 0) state.Say("部分剪贴板记录无法清理，请检查缓存目录权限。");
        return result;
    }

    private void PaintClipboardHistory()
    {
        clipRows.Children.Clear();
        clearClips!.IsEnabled = History.Items.Count > 0;
        if (History.Items.Count == 0) Label(clipRows,"开启绑定后，新复制或同步的内容会出现在这里。",4);
        foreach (var item in History.Items)
        {
            var row = new Border { CornerRadius = new(9), Padding = new(12,8,12,7), Margin = new(0,4,0,4) };
            row.SetResourceReference(Border.BackgroundProperty,"Inset");
            var layout = new DockPanel();
            row.Child = layout;
            var actions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(12,0,0,0) };
            DockPanel.SetDock(actions,Dock.Right); layout.Children.Add(actions);
            Action(actions,"复制",() => RestoreClipboard(item), icon: "copy");
            if (item.Kind == "text") Action(actions,"查看",() => ShowClipboardText(item));
            Action(actions,"删除",() => ChangeHistory(() => History.Remove(item)), icon: "trash");
            var info = new StackPanel(); layout.Children.Add(info);
            Label(info,$"{item.Source}  ·  {item.At.ToLocalTime():yyyy-MM-dd HH:mm:ss}",0);
            if (item.Kind == "text")
            {
                var content = Encoding.UTF8.GetString(item.Bytes);
                info.Children.Add(new TextBlock { Text = content.Length > 240 ? content[..240] + "…" : content, FontSize = 14,
                    TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 42 });
            }
            else
            {
                try
                {
                    var image = new Image { Source = ClipboardBridge.DecodePng(item.Bytes,192), MaxWidth = 128, MaxHeight = 72, HorizontalAlignment = HorizontalAlignment.Left };
                    AutomationProperties.SetName(image,"剪贴板图片");
                    info.Children.Add(image);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or FormatException)
                { Label(info,"无法预览图片",0); }
            }
            clipRows.Children.Add(row);
        }
    }

    private void RestoreClipboard(ClipboardRecord item)
    {
        try
        {
            var content = new DataObject();
            if (item.Kind == "text") content.SetText(Encoding.UTF8.GetString(item.Bytes));
            else content.SetImage(ClipboardBridge.DecodePng(item.Bytes));
            WriteBoundData(content);
            state.Say("已复制到本机剪贴板。");
        }
        catch (Exception ex) when (ex is ExternalException or IOException or ArgumentException or NotSupportedException or FormatException)
        { state.Say("无法复制这条记录，请重试。"); }
    }

    private void ShowClipboardText(ClipboardRecord item)
    {
        var text = new TextBox { Margin = new(20), Text = Encoding.UTF8.GetString(item.Bytes), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(text,"完整剪贴板文本");
        var window = new Window { Owner = this, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 610, Height = 420, Title = "剪贴板内容", FontFamily = FontFamily, Content = text };
        window.SetResourceReference(BackgroundProperty,"Panel");
        window.ShowDialog();
    }
}
