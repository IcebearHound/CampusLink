using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.UI;

internal static partial class Program
{
    private sealed class SettingsUiApp(string? output) : App
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            try { await VerifySettingsUi(output); Shutdown(0); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
        }
    }

    private static int RunSettingsUi(string? output)
    {
        var app = new SettingsUiApp(output) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(SettingsResource("Palettes/Light.xaml"));
        app.Resources.MergedDictionaries.Add(SettingsResource("Theme.xaml"));
        return app.Run();
    }

    private static ResourceDictionary SettingsResource(string path) =>
        new() { Source = new($"pack://application:,,,/CampusLink;component/{path}") };

    private static async Task VerifySettingsUi(string? output)
    {
        var sandbox = Directory.CreateTempSubdirectory("campuslink-settings-");
        var profile = new Profile(sandbox.FullName);
        profile.Settings.FirstRunGuideCompleted = false;
        profile.Settings.ShowWorkspaceInThisPc = false;
        profile.Settings.AutoCheckUpdates = false;
        profile.Save();
        var state = new RelayState(profile);
        var window = new MainWindow(state) { Width = 850, Height = 650 };
        Application.Current.MainWindow = window;
        try
        {
            window.Show();
            Layout();
            Require(window.GuideVisible && HasButtonIcon("直接进入工作台"),"First use must not force a network check or all four guide steps.");
            Require(Elements<RadioButton>(window).Any(b=>b.GroupName=="GuideStep" && b.IsChecked==true && Equals(b.Content,"配对设备"))
                    && HasButtonIcon("加入配对"), "The first screen must offer pairing without waiting for diagnostics.");
            await CaptureGuide("welcome");
            Resize(750,530);
            await CaptureGuide("welcome-compact");
            Resize(850,650);
            Press(window,"收起到托盘");
            Require(!window.IsVisible && new Profile(sandbox.FullName).Settings.FirstRunGuideCompleted==false,
                "A temporary hide must leave the guide unfinished.");
            window.Show();
            Layout();
            Press(window,"直接进入工作台");
            Layout();
            Require(!window.GuideVisible && state.Page=="Workspace" && new Profile(sandbox.FullName).Settings.FirstRunGuideCompleted==true,
                "Skipping the guide must open the workbench and persist across launches.");
            Navigate("Workspace");
            Require(new[] { "新建设备组", "远程访问", "添加文件", "添加文件夹", "打开文件夹", "刷新文件" }.All(HasButtonIcon),
                "The workbench and local-file actions need distinct labels or accessible names and glyphs.");
            Require(Elements<TextBlock>(window).Any(t=>t.IsVisible && t.Text=="还没有设备组"),
                "An unpaired profile must show the workbench empty state.");
            Require(new[] { "创建配对", "加入配对", "更多方式", "添加快捷访问" }.All(HasButtonIcon),
                "The default workspace should make pairing and pinning directly accessible.");
            await Capture("workspace");
            Resize(750,530);
            var finder=FindButton(window,"快捷搜索")!;
            var settings=Elements<RadioButton>(window).Single(b=>Equals(b.Tag,"Settings"));
            Require(finder.Content is null && finder.ActualWidth>=36 && settings.IsVisible &&
                settings.TranslatePoint(new(0,settings.ActualHeight),window).Y<=window.ActualHeight &&
                HasButtonIcon("配对设备"), "A snapped window must keep the navigation and pairing actions within reach.");
            await Capture("workspace-snap");
            Resize(850,650);
            Require(finder.Content!=null,"Restore the full sidebar as soon as it fits.");
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Press(window,"加入配对");
            var join=await WaitWindow("CampusLink · 配对设备",timeout.Token);
            Require(Elements<PairCodeInput>(join).Single().Editor.IsVisible && state.Page=="Workspace",
                "Join on the workbench should open the code field without another menu or a page change.");
            join.Close();
            Press(window,"配对设备");
            var picker=await WaitWindow("CampusLink · 配对设备",timeout.Token);
            Require(new[] { "创建在线邀请","输入配对码或链接","附近配对","离线配对" }.All(name=>FindButton(picker,name) is not null),
                "The toolbar should reach all pairing methods in one action.");
            picker.Close();
            await VerifyWorkspaceFiles(window,output);
            await VerifyTransferActivity(window,output);
            Navigate("Connect");
            Require(new[] { "新建设备组", "编辑设备组", "添加设备", "加入配对", "创建在线邀请", "附近配对", "离线配对" }.All(HasButtonIcon),
                "Device group and pairing actions must be distinct and have glyphs.");
            Require(!FindButton(window,"编辑设备组")!.IsEnabled, "There is no group to edit initially.");
            var nameField=Elements<TextBox>(window).Single(t=>AutomationProperties.GetName(t)=="本机名称");
            nameField.Text="  书房电脑  ";
            nameField.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(window),0,Key.Enter)
                { RoutedEvent=Keyboard.KeyDownEvent });
            Require(nameField.Text=="书房电脑" && new RelayState(new Profile(sandbox.FullName)).Machine==nameField.Text,
                "Remember a trimmed device name between sessions.");
            await Capture("devices");
            Press(window, "新建设备组");
            Layout();
            Require(FindButton(window,"向设备组添加设备")!.IsEnabled && !FindButton(window,"发送文件…")!.IsEnabled,
                "An empty device group must invite before it can send.");
            Require(FindButton(window,"编辑设备组")!.IsEnabled, "A new group must be editable.");
            Require(Elements<TextBlock>(window).Any(t=>t.IsVisible && t.Text=="添加到「新设备组」"),
                "Direct pairing actions must identify their target group.");
            await Capture("device-group");
            Navigate("Workspace");
            var card=Elements<Border>(window).Single(b=>b.IsVisible && AutomationProperties.GetName(b)=="设备组 新设备组");
            var actions=Elements<Button>(card).Where(b=>b.IsVisible && !string.IsNullOrEmpty(Glyph.GetIcon(b)))
                .Select(b=>AutomationProperties.GetName(b)).ToArray();
            Require(new[] { "添加设备", "设备组设置", "添加到共享工作区", "打开组文件夹", "刷新文件" }.All(actions.Contains),
                "A group card needs its own device management and workspace actions.");
            await Capture("workspace-group");
            Resize(750,530);
            await Capture("group-snap");
            Resize(850,650);
            await VerifyFileSearch(window,output);
            Navigate("Clipboard");
            Require(FindButton(window,"清空记录") is null,"An empty history should not offer to clear records.");
            await Capture("clipboard");
            var paths = new[] { Path.Combine(sandbox.FullName,"报告.txt"), Path.Combine(sandbox.FullName,"图像.png") };
            foreach (string path in paths) File.WriteAllBytes(path,[]);
            window.RecordClipboardFiles(paths,"对方 · 实验室电脑");
            window.RecordClipboardFiles(paths,"对方 · 实验室电脑");
            Layout();
            Require(Elements<TextBlock>(window).Any(t => t.IsVisible && t.Text == "2 个文件 · 报告.txt、图像.png") &&
                HasButtonIcon("复制文件") && HasButtonIcon("查看") && FindButton(window,"保存 PNG") is null,
                "A file batch needs a single history row with names and file actions, not an image preview.");
            await Capture("clipboard-files");
            Press(window,"隐藏预览");
            Press(window,"暂停记录");
            window.RecordClipboardFiles([paths[0]],"本机");
            Layout();
            var privacy = new Profile(sandbox.FullName).Settings;
            Require(privacy.HideClipboardPreviews && !privacy.KeepClipboardHistory &&
                !Elements<TextBlock>(window).Any(t=>t.Text.Contains("报告.txt")) &&
                new ClipboardHistory(new CacheLocations(state)).Items.Count==1,
                "Pausing must skip new entries, without deleting or revealing the existing one.");
            await Capture("clipboard-private");
            var query=Elements<TextBox>(window).Single(t=>t.IsVisible && AutomationProperties.GetName(t)=="搜索剪贴板");
            var type=Elements<ComboBox>(window).Single(t=>t.IsVisible && AutomationProperties.GetName(t)=="剪贴板类型");
            query.Text="图像.PNG";
            Layout();
            Require(FindButton(window,"复制文件") is null,"Hidden filenames must not be searchable.");
            query.Text="";
            Press(window,"恢复记录");
            Press(window,"显示预览");
            query.Text="图像.PNG";
            Layout();
            Require(HasButtonIcon("复制文件"),"Clipboard search must match filenames without case sensitivity.");
            type.SelectedItem="图片";
            Layout();
            Require(FindButton(window,"复制文件") is null && Elements<TextBlock>(window).Any(t=>t.IsVisible && t.Text.Contains("没有匹配记录")),
                "A file with a PNG extension is still a file, not an image record.");
            type.SelectedItem="文件";
            query.Text="实验室";
            Layout();
            Require(HasButtonIcon("复制文件"),"Filtering by clipboard source should keep the selected type.");
            Press(window,"清除搜索剪贴板");
            var preview=window.Dispatcher.InvokeAsync(()=>Press(window,"查看"));
            using var previewLimit=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var filesWindow=await WaitWindow("剪贴板文件",previewLimit.Token);
            Require(FindButton(filesWindow,"复制文件") is not null && Elements<TextBox>(filesWindow)
                .Single(t=>AutomationProperties.GetName(t)=="剪贴板文件列表").Text=="报告.txt"+Environment.NewLine+"图像.png",
                "The preview should show only file names and provide the batch copy action.");
            filesWindow.Close();
            await preview;
            var cache = new CacheLocations(state);
            var record = new ClipboardHistory(cache).Items.Single();
            var copy = record.FileCopy();
            Require(record.Source == "对方 · 实验室电脑" && ClipboardBridge.ReadFileCopy(copy) is { } restored &&
                restored.SequenceEqual(paths) && copy.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing",false),
                "Reloaded file history must restore the entire private Windows file list.");
            File.Delete(paths[1]);
            try { record.FileCopy(); throw new IOException("A missing file allowed a partial clipboard restore."); }
            catch (FileNotFoundException) { }
            Press(window,"删除");
            Require(File.Exists(paths[0]) && new ClipboardHistory(cache).Items.Count == 0,
                "Deleting a clipboard record must remove only its metadata.");
            Require(type.SelectedIndex==0 && !type.IsVisible && query.Text=="",
                "After the last deletion, future records should not inherit an invisible filter.");
            window.RecordClipboardFiles([paths[0]],"本机");
            Layout();
            var clear=window.Dispatcher.InvokeAsync(()=>Press(window,"清空记录"));
            using var clearLimit=new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var confirm=await WaitWindow("清空剪贴板记录？",clearLimit.Token);
            window.RecordClipboardFiles([paths[0]],"对方 · 书房电脑");
            Press(confirm,"清空记录");
            await clear;
            Require(new ClipboardHistory(cache).Items.Single().Source=="对方 · 书房电脑",
                "Only entries present when confirmation began may be cleared.");
            Press(window, "前往设备");
            Require(state.Page == "Connect", "Unconnected clipboard should take the user to Devices.");

            Navigate("Settings");
            var tabs = Elements<TabControl>(window).Single(t => AutomationProperties.GetName(t) == "设置分类");
            Require(tabs.Items.Cast<TabItem>().Select(t => (string)t.Header).SequenceEqual(new[] { "常规", "小组件", "文件与数据", "网络", "软件更新" }),
                "All five categories must be visible in order.");
            Require(tabs.Items.Cast<TabItem>().All(t => t.IsVisible && t.ActualWidth > 105 && Glyph.GetIcon(t).Length > 0),
                "Categories must fit at minimum width and each needs a glyph.");
            Require(!Section("启动与托盘").IsExpanded && !Section("帮助").IsExpanded && FindButton(window,"重看使用导览") is null,
                "Keep general settings focused on appearance until startup or help is requested.");
            await Capture("general-light");

            var appearance = Elements<AppearancePicker>(tabs).Single();
            appearance.SelectedValue = AppearanceMode.Dark;
            Require(state.Appearance == AppearanceMode.Dark && new Profile(sandbox.FullName).Settings.Appearance == AppearanceMode.Dark,
                "The theme selector must persist the existing theme preference.");
            Require(appearance.Items.Cast<AppearancePicker.Choice>().Single(c => c.Mode == AppearanceMode.Dark).Icon == "moon",
                "Dark still uses the crescent artwork.");
            Application.Current.Resources.MergedDictionaries[0] = SettingsResource("Palettes/Dark.xaml");
            await Capture("general-dark");
            await Disclose("帮助");
            Press(window,"重看使用导览");
            Layout();
            Require(window.GuideVisible && FindButton(window,"直接进入工作台") is null && FindButton(window,"退出导览") is not null,
                "A replay should let users return to the settings page.");
            var guide=Elements<FirstRunGuide>(window).Single();
            void Jump(string title)
            {
                var nav=Elements<RadioButton>(guide).Single(b=>b.GroupName=="GuideStep" && Equals(b.Content,title));
                nav.IsChecked=true;
                Layout();
                Require(((TextBlock)guide.FindName("StepTitle")).Text==title && nav.IsVisible,"Guide navigation did not reach "+title);
            }
            Jump("配对设备");
            Require(new[] { "创建在线邀请","加入配对","附近配对","离线配对" }.All(HasButtonIcon),"All pairing paths must remain available without waiting for diagnostics.");
            await CaptureGuide("guide-pair");
            Jump("启动与小组件");
            Require(FindButton(window,"进入工作台") is not null && FindButton(window,"应用显示小组件快捷键") is null,
                "The guide must be completable without opening the shortcut editors.");
            await CaptureGuide("guide-preferences");
            await Disclose("小组件快捷键");
            Require(FindButton(window,"应用显示小组件快捷键") is not null,"Keep shortcut editing in the guide.");
            Press(window,"上一步");
            Layout();
            Require(HasButtonIcon("播放拖拽演示") && HasButtonIcon("重置练习"),"Back should restore the drag practice.");
            await CaptureGuide("guide-drag");
            Jump("检查网络");
            Press(window,"退出导览");
            Layout();
            Require(!window.GuideVisible && state.Page=="Settings" && tabs.IsVisible,"Leaving a replay must restore the settings page.");
            Console.WriteLine("PASS optional first-run guide, remembered skip, direct step navigation and replay from settings");

            Select(1);
            var pin = Toggle("小组件保持置顶");
            Flip(pin);
            Require(!new Profile(sandbox.FullName).Settings.WidgetPinned, "The pin switch did not save.");
            await Capture("widget");
            await Disclose("自动弹出");
            Flip(Toggle("接收文件时弹出"));
            await Disclose("自动弹出");
            Require(AutomationProperties.GetHelpText(Section("自动弹出"))=="仅拖动文件时",
                "The collapsed widget summary must show exactly which triggers are active.");
            await Disclose("全局快捷键");
            Require(HasButtonIcon("应用切换置顶快捷键"),"Reveal both shortcut editors.");

            Select(2);
            Require(Toggle("发送前确认接收设备").IsVisible && Toggle("连接时自动共享写入的文件").IsVisible &&
                FindButton(window,"一键清理缓存") is null && FindButton(window,"清除接收记录") is null,
                "Keep sharing choices visible and clean-up actions folded.");
            Resize(750,530);
            await Capture("storage-snap");
            window.Width = 1070;
            window.Height = 735;
            await Capture("storage");
            foreach (var (name, action) in new[]{("文件位置","更改另存为位置"),("传输缓存","一键清理缓存"),("本地数据","清除接收记录")})
            {
                await Disclose(name);
                Require(HasButtonIcon(action),"Missing action inside "+name);
                await Disclose(name);
                Require(FindButton(window,action) is null,"Closing a group must hide its controls.");
            }
            window.Width = 850;
            window.Height = 650;

            Select(3);
            Require(HasButtonIcon("开始检测") && HasButtonIcon("Windows 网络设置"), "Network paths need glyphs.");
            await Capture("network");

            Select(4);
            var automatic = Toggle("每日自动检查");
            var prompts = Toggle("发现新版本时弹出提示");
            Require(!prompts.IsEnabled && prompts.IsChecked == true && HasButtonIcon("检查更新"),
                "Automatic prompts should pause when automatic checking is off, without disabling manual checking.");
            Flip(automatic);
            Require(prompts.IsEnabled && prompts.IsChecked == true, "Turning checks on must restore the prior prompt choice.");
            Flip(prompts);
            var saved = new Profile(sandbox.FullName).Settings;
            Require(saved.AutoCheckUpdates && !saved.UpdatePrompts, "Both update switches must persist.");
            Require(!Section("版本回撤").IsExpanded && AutomationProperties.GetHelpText(Section("版本回撤"))=="暂无可回撤版本",
                "Show rollback availability without exposing recovery controls.");
            await Capture("updates");
            await Disclose("版本回撤");
            Require(HasButtonIcon("回撤上一版本") && !FindButton(window, "回撤上一版本")!.IsEnabled,
                "Rollback needs a glyph and must be disabled without a backup.");
            Require(HasButtonIcon("本版更新"), "Installed release notes must be accessible without checking GitHub.");
            var openNotes = window.Dispatcher.InvokeAsync(() => Press(window, "本版更新"));
            using var notesLimit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var notes = await WaitWindow($"本版更新 · v{Maintenance.Version}", notesLimit.Token);
            notes.UpdateLayout();
            var summary = Elements<ScrollViewer>(notes).Single(s => AutomationProperties.GetName(s) == $"v{Maintenance.Version} 更新摘要");
            if (output is not null) await SaveWindow(notes, Path.Combine(output,"release-notes.png"));
            var paragraphs = Elements<TextBlock>(summary).Where(t => t.IsVisible).ToArray();
            Require(paragraphs.Length > 1 && summary.ScrollableWidth == 0 &&
                paragraphs.All(t => {
                    string shown = new TextRange(t.ContentStart, t.ContentEnd).Text;
                    return shown.Length > 0 && !shown.Contains("# CampusLink ") && !shown.Contains("**") &&
                        AutomationProperties.GetName(t) == shown;
                }), "The embedded update should have readable and accessible paragraphs without raw Markdown or horizontal scrolling.");
            Press(notes, "知道了");
            await openNotes;
            Require(!notes.IsVisible && !new Profile(sandbox.FullName).Settings.UpdatePrompts, "Reading notes should not change update settings.");
            Console.WriteLine("PASS settings categories, responsive headers, dark appearance, persistent switches and icon-led actions across the desktop");
            await VerifyExperience(window,state,tabs,sandbox.FullName,output);
            Application.Current.MainWindow = null;
        }
        finally
        {
            window.Hide();
            sandbox.Delete(recursive: true);
        }

        void Select(int index)
        {
            Elements<TabControl>(window).Single(t => AutomationProperties.GetName(t) == "设置分类").SelectedIndex = index;
            Layout();
        }
        void Navigate(string key)
        {
            Elements<RadioButton>(window).Single(b => Equals(b.Tag,key)).RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            Layout();
        }
        void Layout() => window.UpdateLayout();
        Expander Section(string title) => Elements<Expander>(window).Single(e=>e.IsVisible && Equals(e.Header,title));
        async Task Disclose(string title)
        {
            // Shortcut registration is read on Loaded. Layout alone doesn't dispatch it
            // when the probe runs without the optional screenshot captures.
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var section=Section(title);
            bool previous=section.IsExpanded;
            var header=(ToggleButton)section.Template.FindName("HeaderSite",section);
            Require(header.IsLoaded && header.Focusable && header.IsTabStop &&
                AutomationProperties.GetName(header)==title && AutomationProperties.GetHelpText(header).Length>0,
                "Missing keyboard access, title or summary: "+title);
            ((IToggleProvider)new ToggleButtonAutomationPeer(header).GetPattern(PatternInterface.Toggle)).Toggle();
            Layout();
            Require(previous!=section.IsExpanded,"The disclosure header did not toggle "+title);
        }
        void Resize(double width,double height)
        {
            window.Width=width;
            window.Height=height;
            Layout();
        }
        CheckBox Toggle(string label) => Elements<CheckBox>(window).Single(b => b.IsVisible && AutomationProperties.GetName(b) == label &&
            Glyph.GetIcon(b).Length > 0);
        bool HasButtonIcon(string label) => FindButton(window,label) is { } b &&
            (!string.IsNullOrEmpty(Glyph.GetIcon(b)) || Elements<Glyph>(b).Any(g => g.IsVisible && g.Kind is not null));
        async Task CaptureGuide(string name)
        {
            if (output is null) return;
            if (SystemParameters.ClientAreaAnimation) await Task.Delay(310); // Let the guide's 240 ms entrance settle.
            await Capture(name);
        }
        async Task Capture(string name)
        {
            if (output is null) return;
            Directory.CreateDirectory(output);
            await SaveWindow(window, Path.Combine(output,name + ".png"));
        }
    }

    private static void Flip(CheckBox toggle) =>
        ((IToggleProvider)new CheckBoxAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)).Toggle();

    private static void Require(bool current, string problem)
    {
        if (!current) throw new IOException(problem);
    }
}
