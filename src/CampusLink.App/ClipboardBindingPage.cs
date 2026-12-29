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
    private readonly SearchField clipSearch = new("搜索剪贴板","搜索文本、文件名或设备 · Ctrl+F");
    private readonly ComboBox clipType = new() { Width=112,Margin=new(8,0,0,0) };
    private readonly TextBlock clipSummary = new() { VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,12,0) };
    private readonly TextBlock clipEmpty = new() { TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,0) };
    private readonly DockPanel clipFilters = new() { Margin=new(0,8,0,6) };
    private readonly List<(string Kind,Border View,string Metadata,string Content)> clipViews = [];
    private Button? bindingToggle, clearClips;
    private string? clipboardProblem;
    private (BrowserClipboard Live, string Request, CancellationTokenSource Stop)? clipboardPrompt;
    private static readonly UTF8Encoding StrictUtf8 = new(false,true);
    private ClipboardHistory History => clipHistory ??= new(cache);

    private void AddClipboardBinding(Panel page)
    {
        var sharing=new StackPanel();
        var box=new Border { Child=sharing,Margin=new(0,0,0,14) };
        box.SetResourceReference(StyleProperty,"SettingsGroup");
        page.Children.Add(box);
        var binding = SettingsRow(sharing, "clipboard", "绑定剪贴板",
            "双方同意后同步新复制的文本和图片。Windows 文件需单独确认，远程桌面会话可自动绑定。");
        bindingToggle = SettingsAction(binding.Controls, "请求绑定", "link", () =>
        {
            if (!browser.Connected && browser.ClipboardBinding is null) Switch("Connect");
            else ToggleClipboardBinding();
        }, primary: true);
        bindingStatus.Margin = new(0, 5, 0, 1);
        bindingStatus.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        AutomationProperties.SetLiveSetting(bindingStatus, AutomationLiveSetting.Polite);
        binding.Copy.Children.Add(bindingStatus);

        var history=Card(page,"剪贴板记录",null,"history");
        var heading=(FrameworkElement)history.Children[0];
        history.Children.RemoveAt(0);
        heading.Margin=new(0);
        var header=new DockPanel();
        history.Children.Add(header);
        var actions=new StackPanel { Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center };
        DockPanel.SetDock(actions,Dock.Right);
        header.Children.Add(actions);
        header.Children.Add(heading);
        clipSummary.SetResourceReference(StyleProperty,"Low");
        AutomationProperties.SetLiveSetting(clipSummary,AutomationLiveSetting.Polite);
        actions.Children.Add(clipSummary);
        clearClips=SettingsAction(actions,"清空记录","trash",()=>
        {
            // Clipboard sync can add records while this modal dialog is open.
            var before=DateTime.UtcNow;
            if (Prompt("清空剪贴板记录？",$"将清空这台电脑上的全部 {History.Items.Count} 条记录，包括筛选外的记录。系统剪贴板、文件和对方记录不受影响。",
                [("取消",0),("清空记录",1)], confirmIcon:"trash")==1)
                CleanClipboardHistory(before,showFailures:true);
        },warning:true);
        var privacy = new DockPanel { Margin = new(0,4,0,4) };
        history.Children.Add(privacy);
        var options = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(options,Dock.Right);
        privacy.Children.Add(options);
        var preview = QuickButton(null, "eye-off", () => state.HideClipboardPreviews = !state.HideClipboardPreviews);
        var record = QuickButton(null, "pause", () => state.KeepClipboardHistory = !state.KeepClipboardHistory);
        options.Children.Add(preview);
        options.Children.Add(record);
        var caption = Label(privacy, "", 0);
        caption.VerticalAlignment = VerticalAlignment.Center;
        caption.Margin = new(0,0,8,0);
        AutomationProperties.SetLiveSetting(caption, AutomationLiveSetting.Polite);
        void Privacy()
        {
            clipSearch.SetPrompt(state.HideClipboardPreviews ? "搜索类型、时间或设备 · Ctrl+F" : "搜索文本、文件名或设备 · Ctrl+F");
            preview.Content = state.HideClipboardPreviews ? "显示预览" : "隐藏预览";
            Glyph.SetIcon(preview, state.HideClipboardPreviews ? "eye" : "eye-off");
            preview.ToolTip = "切换文字、图片和文件名预览";
            record.Content = state.KeepClipboardHistory ? "暂停记录" : "恢复记录";
            Glyph.SetIcon(record, state.KeepClipboardHistory ? "pause" : "play");
            record.ToolTip = "只影响本机新记录，不改变剪贴板同步";
            caption.Text = state.KeepClipboardHistory ? "仅在本机保留最近 30 条记录。" : "已暂停记录，不影响剪贴板同步。";
        }
        Privacy();
        state.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is not (nameof(state.KeepClipboardHistory) or nameof(state.HideClipboardPreviews))) return;
            if (change.PropertyName==nameof(state.HideClipboardPreviews)) clipSearch.Clear();
            Privacy();
            ChangeHistory();
        };
        AutomationProperties.SetName(clipType,"剪贴板类型");
        clipType.ItemsSource=new[] { "全部类型","文本","图片","文件" };
        clipType.SelectedIndex=0;
        clipType.SelectionChanged+=(_,_)=>FilterClips();
        clipSearch.Changed+=FilterClips;
        DockPanel.SetDock(clipType,Dock.Right);
        clipFilters.Children.Add(clipType);
        clipFilters.Children.Add(clipSearch);
        history.Children.Add(clipFilters);
        clipEmpty.SetResourceReference(StyleProperty,"Low");
        history.Children.Add(clipEmpty);
        history.Children.Add(clipRows);
        clipRows.IsVisibleChanged+=(_,_)=>ChangeHistory();
    }

    private void ToggleClipboardBinding()
    {
        if (browser.ClipboardBinding is not { } live) return;
        clipboardProblem = null;
        try { live.Enable(!live.Enabled); }
        catch (IOException) { ToastMessage("连接已断开，未能更改绑定。"); }
        RefreshClipboardBinding();
    }

    internal void RefreshClipboardBinding()
    {
        clipboardBridge?.RefreshBinding();
        if (bindingToggle is null) return;
        var live = browser.ClipboardBinding;
        bool enabled = live?.Enabled == true, active = live?.Active == true;
        if (!active) clipboardProblem = null;
        bool needsPeer = live is null && !browser.Connected;
        bindingToggle.Content = needsPeer ? "前往设备" : enabled ? (active ? "解除绑定" : "取消请求") : "请求绑定";
        Glyph.SetIcon(bindingToggle, needsPeer ? "devices" : enabled ? "close" : "link");
        bindingToggle.SetResourceReference(StyleProperty, enabled ? "Control" : "Primary");
        bindingToggle.IsEnabled = needsPeer || live is not null && (enabled || live.ManualAvailable);
        bindingStatus.Text = clipboardProblem ?? (live is null
            ? browser.HasMultipleRecipients ? "有多台设备在线时，只与当前远程桌面的设备自动绑定。"
                : browser.Connected ? "对方版本不支持绑定，请更新两端。" : "先配对设备，再请求绑定。"
            : active ? $"已与「{browser.ClipboardPeerName}」{(live.Automatic ? "自动绑定 · 远程会话期间" : "绑定 · 正在双向同步")}"
            : live.StartingWithDesktop ? "正在绑定本次远程会话。"
            : enabled ? "等待对方同意。暂未共享剪贴板。"
            : live.Declined ? "对方拒绝了绑定请求。" : "未绑定 · 不读取新的复制内容");
        bindingStatus.SetResourceReference(TextBlock.ForegroundProperty,
            clipboardProblem is not null || live?.Declined==true ? "Warn" : active ? "Success" : "Accent");
        UpdateClipboardPrompt(live);
    }

    private void UpdateClipboardPrompt(BrowserClipboard? live)
    {
        var request = live?.IncomingRequest;
        if (clipboardPrompt is { } current)
        {
            if (current.Live != live || current.Request != request) current.Stop.Cancel();
            return;
        }
        if (live is null || request is null) return;
        var stop = new CancellationTokenSource();
        clipboardPrompt = (live,request,stop);
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                bool answer = await Requests.AskAsync("同意绑定剪贴板？",
                    $"「{browser.ClipboardPeerName}」请求绑定剪贴板。同意后，两端新复制的文本和图片会自动同步，Windows 文件仍需确认接收。任一方都可解除绑定。",
                    "同意绑定",stop.Token);
                if (!stop.IsCancellationRequested && live == browser.ClipboardBinding) live.Respond(request,answer);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (IOException) { ToastMessage("连接已断开，未能回复绑定请求。"); }
            finally
            {
                clipboardPrompt = null;
                stop.Dispose();
                if (!Program.Quitting) RefreshClipboardBinding();
            }
        });
    }

    private void ClipboardFeedback(string message)
    {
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
                if (WebInvitationLink.MayContainInvite(value) || ClipboardBridge.IsShortCode(value)) return;
                content.SetText(value);
            }
            else
            {
                content.SetImage(await Task.Run(() => ClipboardBridge.DecodePng(bytes)));
                content.SetData(ClipboardBridge.PngFormat,new MemoryStream(bytes,writable:false),autoConvert:false);
            }
            if (browser.ClipboardBinding != live || !live.CanApply(revision)) return;
            RecordBoundClipboard(kind,bytes,"对方 · " + peer);
            for (int attempt = 0; ; attempt++)
            {
                if (browser.ClipboardBinding != live || !live.CanApply(revision)) return;
                try { WriteBoundData(content); break; }
                catch (ExternalException) when (attempt < 4) { await Task.Delay(40 * (attempt + 1)); }
            }
            clipboardProblem = null;
            RefreshClipboardBinding();
        }
        catch (Exception ex) when (ex is ExternalException or IOException or ArgumentException or InvalidOperationException or NotSupportedException or FormatException)
        {
            clipboardProblem = "未能写入对方复制的内容。";
            RefreshClipboardBinding();
        }
    }

    private static void WriteBoundData(DataObject content)
        => Clipboard.SetDataObject(ClipboardBridge.MarkLocalCopy(content,includeInHistory:true),true);

    private void RecordBoundClipboard(string kind, byte[] bytes, string source)
    {
        clipboardProblem = null;
        RefreshClipboardBinding();
        if (state.KeepClipboardHistory) ChangeHistory(() => History.Add(kind,bytes,source));
    }

    internal void RecordClipboardFiles(string[] paths, string source)
    {
        if (state.KeepClipboardHistory) ChangeHistory(() => History.AddFiles(paths,source));
    }

    private void ChangeHistory(Action? change=null)
    {
        try { change?.Invoke(); PaintClipboardHistory(); }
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
        clipViews.Clear();
        if (!clipRows.IsVisible) return;
        bool any=History.Items.Count!=0;
        clearClips!.IsEnabled=any;
        clipFilters.Visibility=any ? Visibility.Visible : Visibility.Collapsed;
        if (!any) { clipSearch.Clear(); clipType.SelectedIndex=0; }
        foreach (var item in History.Items)
        {
            var row = new Border { CornerRadius = new(9), Padding = new(12,8,12,7), Margin = new(0,4,0,4) };
            row.SetResourceReference(Border.BackgroundProperty,"Inset");
            var layout = new DockPanel();
            row.Child = layout;
            var actions = new StackPanel { Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Margin=new(10,0,0,0) };
            DockPanel.SetDock(actions,Dock.Right); layout.Children.Add(actions);
            bool files = item.Kind == BrowserTransfers.ClipboardFilesKind;
            SettingsAction(actions,files ? "复制文件" : "复制","copy",() => RestoreClipboard(item));
            var inspect=item.Kind=="image" && !state.HideClipboardPreviews ? SettingsAction(actions,"保存 PNG","download",()=>SaveClipboardImage(item))
                : item.Kind=="image" ? SettingsAction(actions,"查看","eye",()=>ShowClipboardImage(item))
                : SettingsAction(actions,"查看","scan",()=>ShowClipboardText(item));
            inspect.Margin=new(6,0,4,0);
            var delete=SettingsAction(actions,"删除","trash",()=>ChangeHistory(()=>History.Remove(item)),warning:true);
            delete.Content=null;
            delete.Padding=new(8,5,8,5);
            delete.ToolTip="删除本机记录";
            AutomationProperties.SetName(delete,"删除");
            var info = new StackPanel(); layout.Children.Add(info);
            string type=files ? "文件" : item.Kind=="image" ? "图片" : "文本";
            var time=item.At.ToLocalTime();
            string meta=$"{type} · {item.Source} · {time:yyyy-MM-dd HH:mm:ss}";
            var label=Label(info,meta,0);
            label.FontSize=12;
            label.ToolTip=meta;
            string content=state.HideClipboardPreviews ? "" : files ? FileSummary(item.FilePaths) : item.Kind=="text" ? Encoding.UTF8.GetString(item.Bytes) : "";
            if (state.HideClipboardPreviews)
                Label(info,"预览已隐藏",0);
            else if (item.Kind == "text" || files)
            {
                int limit=content.Length>240 && char.IsHighSurrogate(content[239]) ? 239 : 240;
                info.Children.Add(new TextBlock { Text = content.Length > limit ? content[..limit] + "…" : content, FontSize = 14,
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
            clipViews.Add((item.Kind,row,meta,content));
        }
        FilterClips();
    }

    private void FilterClips()
    {
        string? kind=clipType.SelectedIndex switch { 1=>"text",2=>"image",3=>BrowserTransfers.ClipboardFilesKind,_=>null };
        string query=clipSearch.Query;
        int visible=0;
        foreach (var (type,view,metadata,content) in clipViews)
        {
            bool match=(kind is null || kind==type) && (query.Length==0 ||
                metadata.Contains(query,StringComparison.CurrentCultureIgnoreCase) ||
                content.Contains(query,StringComparison.CurrentCultureIgnoreCase));
            view.Visibility=match ? Visibility.Visible : Visibility.Collapsed;
            if (match) visible++;
        }
        clipSummary.Text=visible==clipViews.Count ? $"{visible} 条" : $"{visible} / {clipViews.Count} 条";
        clipEmpty.Visibility=visible==0 ? Visibility.Visible : Visibility.Collapsed;
        clipEmpty.Text=clipViews.Count==0 ? state.KeepClipboardHistory ? "绑定后，新复制或同步的内容会出现在这里。" : "恢复记录后，将从下一次复制或同步开始保留。"
            : state.HideClipboardPreviews ? "预览已隐藏，只能搜索类型、时间或来源。" : "没有匹配记录，可以更换关键词或类型。";
    }

    private static string FileSummary(string[] paths) =>
        (paths.Length == 1 ? "文件" : $"{paths.Length} 个文件") + " · " + string.Join("、",paths.Select(Path.GetFileName));

    private void RestoreClipboard(ClipboardRecord item)
    {
        try
        {
            if (item.Kind == BrowserTransfers.ClipboardFilesKind)
            {
                if (CacheCleaning) { ToastMessage("正在清理缓存，请稍后再复制。"); return; }
                Clipboard.SetDataObject(item.FileCopy(),true);
                ToastMessage("文件已复制。请到目标文件夹按 Ctrl+V。");
                return;
            }
            var content = new DataObject();
            if (item.Kind == "text") content.SetText(Encoding.UTF8.GetString(item.Bytes));
            else ClipboardBridge.SetImage(content,item.Bytes);
            WriteBoundData(content);
            state.Say("已复制到本机剪贴板。");
        }
        catch (FileNotFoundException) { ToastMessage("文件已移动、删除或缓存已清理，无法复制这条记录。"); }
        catch (Exception ex) when (ex is ExternalException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or FormatException)
        { state.Say("无法复制这条记录，请重试。"); }
    }

    private void ShowClipboardImage(ClipboardRecord item)
    {
        var body = new StackPanel { Margin = new(20,8,20,16) };
        var dialog = new PopupWindow("剪贴板图片", 580, this) { Content = body };
        try
        {
            var image = new Image { Source = ClipboardBridge.DecodePng(item.Bytes, 1080), MaxHeight = Math.Min(400, ActualHeight - 170) };
            AutomationProperties.SetName(image,"剪贴板图片");
            body.Children.Add(image);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or FormatException)
        { ToastMessage("无法预览图片。"); return; }
        var actions = Actions(body);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        SettingsAction(actions, "保存 PNG", "download", () => { dialog.Close(); SaveClipboardImage(item); });
        SettingsAction(actions, "复制图片", "copy", () => { dialog.Close(); RestoreClipboard(item); }, primary:true);
        dialog.ShowDialog();
    }

    private void SaveClipboardImage(ClipboardRecord item)
    {
        var save=new Microsoft.Win32.SaveFileDialog { Filter="PNG 图片 (*.png)|*.png",DefaultExt=".png",
            FileName=$"截图-{item.At.ToLocalTime():yyyyMMdd-HHmmss}.png",InitialDirectory=ReceiveDirectory };
        try
        {
            if (save.ShowDialog(this)!=true) return;
            if (cache.Contains(save.FileName)) throw new IOException("请将图片保存到 CampusLink 缓存区以外。");
            File.WriteAllBytes(save.FileName,item.Bytes);
            ToastMessage("截图已保存。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { ToastMessage(ex.Message); }
    }

    private void ShowClipboardText(ClipboardRecord item)
    {
        bool files = item.Kind == BrowserTransfers.ClipboardFilesKind;
        string value = files ? string.Join(Environment.NewLine,item.FilePaths.Select(Path.GetFileName)) : Encoding.UTF8.GetString(item.Bytes);
        var text = new TextBox { Text = value, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true, VerticalContentAlignment=VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(text,files ? "剪贴板文件列表" : "完整剪贴板文本");
        var body=new DockPanel { Margin=new(20,8,20,16) };
        var window = new PopupWindow(files ? "剪贴板文件" : "剪贴板内容", 610, this) { Height = 420, SizeToContent = SizeToContent.Manual, Content = body };
        var footer=new DockPanel { Margin=new(0,12,0,0) };
        DockPanel.SetDock(footer,Dock.Bottom);
        body.Children.Add(footer);
        var copy=SettingsAction(footer,files ? "复制文件" : "复制全文","copy",()=>
        {
            window.Close();
            RestoreClipboard(item);
        },primary:true);
        DockPanel.SetDock(copy,Dock.Right);
        var meta=Label(footer,$"{item.Source} · {item.At.ToLocalTime():yyyy-MM-dd HH:mm:ss}",0);
        meta.Margin=new(0,0,9,0);
        meta.VerticalAlignment=VerticalAlignment.Center;
        body.Children.Add(text);
        window.ShowDialog();
    }
}
