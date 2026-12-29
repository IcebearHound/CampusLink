using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.UI;

internal static partial class Program
{
    private sealed class DeviceGroupApp(Uri service,string? output) : App
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            try
            {
                using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await DeviceGroups(service,output,limit.Token);
                Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
        }
    }

    private static int RunDeviceGroups(string[] args)
    {
        var app=new DeviceGroupApp(new Uri(args.ElementAtOrDefault(1) ?? "http://127.0.0.1:43137"),args.ElementAtOrDefault(2))
        { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        foreach (var resource in new[] { "Palettes/Light.xaml","Theme.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source=new($"pack://application:,,,/CampusLink;component/{resource}") });
        return app.Run();
    }

    private static async Task DeviceGroups(Uri service,string? output,CancellationToken ct)
    {
        var host=Make("甲电脑");
        var guest=Make("乙电脑");
        TextBlock DeviceStatus(MainWindow window)=>(TextBlock)window.FindName("TitleDeviceStatus");
        void CheckDeviceStatus(string status,params MainWindow[] windows)
        {
            if (windows.Any(window=>DeviceStatus(window).Text!="设备 · "+status))
                throw new IOException("标题栏设备状态应为："+status);
        }
        CheckDeviceStatus("未连接",host,guest);
        if (host.SavedGroups.Count!=0 || guest.SavedGroups.Count!=0)
            throw new IOException("启动时建立了默认设备组。");
        await JoinGroup(false);
        CheckDeviceStatus("已连接",host,guest);
        await Until(()=>new Profile(host.LocalProfilePath).Settings.WorkbenchGroups.Single().Pairings is [{Mailbox:not null}],
            "保存组内配对记录和设备身份");
        string first=InviteCode();
        var confirm=host.Dispatcher.InvokeAsync(()=>Press(host,"换新邀请码"));
        Press(await WaitWindow("换新邀请码？",ct),"换新邀请码");
        await confirm;
        await Until(()=>InviteCode()!=first,"新邀请码");
        if (!host.DeviceConnected || !guest.DeviceConnected) throw new IOException("换码中断了原直连。");

        await Rename(host,"甲组");
        await JoinGroup(true);
        var scopes=Elements<ComboBox>(host).Single(c=>AutomationProperties.GetName(c)=="当前连接");
        scopes.SelectedIndex=0;
        await Until(()=>host.DeviceDisplayName=="甲组" && host.DeviceConnected,"原设备组");
        scopes.SelectedIndex=1;
        await Until(()=>host.DeviceDisplayName=="乙电脑" && host.DeviceConnected,"第二组");
        await VerifyWorkbench();
        await Until(()=>host.DeviceDisplayName=="甲组" && host.DeviceConnected && scopes.Items.Count==1,"退出第二组后保留第一组");
        SelectPage(host,"Connect");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Leave(host,"甲组");
        await Until(()=>DeviceStatus(host).Text=="设备 · 未连接","最后一个连接关闭后的标题栏状态");
        await Leave(guest,"乙电脑");
        await Until(()=>!guest.DeviceConnected,"结束第二组直连");
        await Leave(guest,"乙电脑");

        Press(host,"新建设备组");
        Press(host,"新建设备组");
        var editing=host.Dispatcher.InvokeAsync(()=>Press(host,"编辑设备组"));
        var editor=await WaitWindow("编辑设备组",ct);
        var list=Elements<ListBox>(editor).Single();
        list.SelectAll();
        var deleting=host.Dispatcher.InvokeAsync(()=>Press(editor,"删除所选"));
        Press(await WaitWindow("删除所选的 2 个设备组？",ct),"删除");
        await deleting;
        await Until(()=>list.Items.Count==0,"批量删除");
        Press(editor,"完成");
        await editing;
        Console.WriteLine("PASS WPF group cards, scoped files, targeted remote request, rename, reorder, move, delete, and signaled pairing");

        async Task VerifyWorkbench()
        {
            SelectPage(host,"Workspace");
            host.UpdateLayout();
            var first=Card("甲组");
            var second=Card("乙电脑");
            var firstFiles=Files("甲组");
            var secondFiles=Files("乙电脑");
            await File.WriteAllTextAsync(Path.Combine(firstFiles,"项目计划.txt"),"仅甲组",ct);
            await File.WriteAllTextAsync(Path.Combine(secondFiles,"实验数据.csv"),"仅第二组",ct);
            await Until(()=>HasText(first,"项目计划.txt") && HasText(second,"实验数据.csv"),"各组的文件列表");
            if (HasText(first,"实验数据.csv") || HasText(second,"项目计划.txt") ||
                !Rows(first).SequenceEqual(new[]{"设备 乙电脑"}) || !Rows(second).SequenceEqual(new[]{"设备 乙电脑"}))
                throw new IOException("两组的设备或文件混在同一张卡片。");
            if (output is not null)
            {
                await SaveWindow(host,output);
                host.Width=850;
                await SaveWindow(host,Path.ChangeExtension(output,".min.png"));
                host.Width=1070;
            }

            var choose=host.Dispatcher.InvokeAsync(()=>PressIn(second,"远程连接：乙电脑"));
            var remote=await WaitWindow("远程连接",ct);
            remote.UpdateLayout();
            var desktopOption=FindButton(remote,"远程桌面");
            var appOption=FindButton(remote,"远程应用");
            var advanced=Elements<Expander>(remote).Single(e=>Equals(e.Header,"高级选项"));
            if (desktopOption is null || appOption is null ||
                !Elements<Glyph>(desktopOption).Any(icon=>icon.Kind=="monitor") ||
                !Elements<Glyph>(appOption).Any(icon=>icon.Kind=="window") || advanced.IsExpanded)
                throw new IOException("Remote connection must show two icon options with advanced settings collapsed.");
            TextBlock Status(Window popup)=>Elements<TextBlock>(popup)
                .Single(t=>AutomationProperties.GetName(t)=="网络检测状态");
            ProgressBar Progress(Window popup)=>Elements<ProgressBar>(popup)
                .Single(p=>AutomationProperties.GetName(p)=="网络检测进度");
            await Until(()=>Progress(remote).IsVisible,"远程连接网络检测进度");
            if (!desktopOption.IsEnabled || Status(remote).Text!="正在检测")
                throw new IOException("Remote desktop must remain clickable while the network check is running.");
            await Until(()=>Status(remote).Text.StartsWith("检测完成",StringComparison.Ordinal),
                "远程连接前实测链路质量");
            if (Progress(remote).IsVisible || !Elements<TextBlock>(remote).Any(t=>
                AutomationProperties.GetName(t)=="往返延迟" && t.Text.EndsWith(" ms",StringComparison.Ordinal)) ||
                !Elements<TextBlock>(remote).Any(t=>AutomationProperties.GetName(t)=="探测超时" &&
                    t.Text.Contains('/',StringComparison.Ordinal)))
                throw new IOException("Network check completion must retain latency and timeout information.");
            if (guest.Requests.Count!=0) throw new IOException("Network preflight started remote sharing consent.");
            var adminMode=Elements<CheckBox>(remote).Single(b=>Equals(b.Content,"管理员模式"));
            if (adminMode.IsChecked!=true || adminMode.IsVisible!=Elements<TextBlock>(desktopOption)
                .Any(t=>t.Text.StartsWith("观看和控制整个桌面",StringComparison.Ordinal)))
                throw new IOException("Administrator mode should default on and be shown only for managed desktop streaming.");
            if (output is not null) await SaveWindow(remote,Path.ChangeExtension(output,"connect.png"));
            adminMode.IsChecked=false;
            advanced.IsExpanded=true;
            remote.UpdateLayout();
            if (!Elements<ComboBox>(remote).Any(t=>t.IsVisible && AutomationProperties.GetName(t)=="串流画质预设"))
                throw new IOException("The quality presets were not inside advanced settings.");
            if (FindButton(remote,"备用远程桌面") is null)
                throw new IOException("The backup option was not inside advanced settings.");
            Press(remote,"取消");
            await choose;

            var chooseNow=host.Dispatcher.InvokeAsync(()=>PressIn(second,"远程连接：乙电脑"));
            var immediate=await WaitWindow("远程连接",ct);
            await Until(()=>Progress(immediate).IsVisible,"第二次网络检测开始");
            var option=FindButton(immediate,"远程桌面")!;
            bool streaming=Elements<TextBlock>(option).Any(t=>t.Text.StartsWith("观看和控制整个桌面",StringComparison.Ordinal));
            var newMode=Elements<CheckBox>(immediate).Single(b=>Equals(b.Content,"管理员模式"));
            if (newMode.IsChecked!=true) throw new IOException("A canceled dialog changed the next desktop session.");
            newMode.IsChecked=false;
            Press(immediate,"远程桌面");
            await chooseNow;
            var request=await WaitWindow(streaming ? "远程桌面请求" : "远程协助请求",ct);
            if (!guest.Requests.Contains(request)) throw new IOException("组卡片的远程连接请求未送达指定设备。");
            if (!Elements<CheckBox>(request).Any(box=>box.IsVisible && box.IsChecked==true &&
                box.Content is "同步新复制的文本和图片" or "同步剪贴板（文件需确认接收）"))
                throw new IOException("Desktop clipboard sync must be selected by default in the receiving device's consent prompt.");
            request.Close();

            var editDevice=host.Dispatcher.InvokeAsync(()=>PressIn(second,"设备设置：乙电脑"));
            Task<Window> DeviceSettings() => WaitWindow("设备设置",ct);
            var deviceToRename=await DeviceSettings();
            var renameStart=host.Dispatcher.InvokeAsync(()=>Press(deviceToRename,"重命名"));
            var nameDialog=await WaitWindow("重命名设备",ct);
            Elements<TextBox>(nameDialog).Single(t=>AutomationProperties.GetName(t)=="设备名称").Text="实验室电脑";
            Press(nameDialog,"保存");
            await renameStart;
            await editDevice;
            await Until(()=>Rows(second).SequenceEqual(new[]{"设备 实验室电脑"}),"设备别名");

            if (output is null) await Move(second,"实验室电脑",0,place:1);
            else await Drag(second,first,"实验室电脑","乙电脑",after:true);
            await Until(()=>Rows(first).SequenceEqual(new[]{"设备 乙电脑","设备 实验室电脑"}) && Rows(second).Count()==0,"跨组移动");
            scopes.SelectedIndex=0;
            if (!host.HasMultipleRecipients) throw new IOException("同组有两台在线设备时未启用多接收端。");
            await Move(first,"实验室电脑",0,place:0);
            await Until(()=>Rows(first).SequenceEqual(new[]{"设备 实验室电脑","设备 乙电脑"}),"组内重排");
            if (output is not null)
            {
                await Drag(first,first,"乙电脑","实验室电脑",after:false);
                await Until(()=>Rows(first).SequenceEqual(new[]{"设备 乙电脑","设备 实验室电脑"}),"鼠标拖拽组内重排");
                Console.WriteLine("PASS native WPF drag and drop between and within group cards");
            }

            // The old room still supplies mesh signaling; deleting its card must not close the moved link.
            var groupEdit=host.Dispatcher.InvokeAsync(()=>PressIn(second,"设备组设置"));
            var groupDialog=await WaitWindow("设备组设置",ct);
            var delete=host.Dispatcher.InvokeAsync(()=>Press(groupDialog,"删除设备组"));
            Press(await WaitWindow("删除「乙电脑」？",ct),"删除");
            await delete; await groupEdit;

            var source=Path.Combine(guest.LocalProfilePath,"已移动的连接.txt");
            await File.WriteAllTextAsync(source,"跨组移动后经原有直连送达",ct);
            var sending=guest.SendSelectedPathsAsync([source]);
            Press(await WaitWindow("接收文件请求",ct),"接收");
            await sending;
            await Until(()=>HasText(first,"已移动的连接.txt"),"移动后收件进入目标组");
            if (File.Exists(Path.Combine(secondFiles,"已移动的连接.txt")) || !File.Exists(Path.Combine(secondFiles,"实验数据.csv")))
                throw new IOException("跨组移动重定向了旧文件或把新文件写到了原组。");

            var removing=host.Dispatcher.InvokeAsync(()=>PressIn(first,"设备设置：实验室电脑"));
            var device=await DeviceSettings();
            var remove=host.Dispatcher.InvokeAsync(()=>Press(device,"移除设备"));
            Press(await WaitWindow("移除「实验室电脑」？",ct),"移除");
            await remove; await removing;
            await Until(()=>Rows(first).SequenceEqual(new[]{"设备 乙电脑"}) && host.DeviceConnected,"移除设备不影响其他链接");
            if (host.HasMultipleRecipients) throw new IOException("只剩一台设备在线时未恢复单接收端。");
            var saved=new Profile(host.LocalProfilePath).Settings.WorkbenchGroups;
            if (saved.Count!=1 || saved[0].Name!="甲组" || Path.Combine(host.GroupWorkspaceRoot,saved[0].Id.ToString("N"))!=firstFiles)
                throw new IOException("组名和工作区位置未保存在本机。");

            FrameworkElement Card(string group) => Elements<Border>(host)
                .Single(b=>b.IsVisible && AutomationProperties.GetName(b)=="设备组 "+group);
            string Files(string group) => Path.Combine(host.GroupWorkspaceRoot,host.SavedGroups.Single(g=>g.Name==group).Id.ToString("N"));
            static bool HasText(DependencyObject root,string value) => Elements<TextBlock>(root).Any(t=>t.IsVisible && t.Text==value);
            static string[] Rows(DependencyObject root) => Elements<Border>(root).Select(AutomationProperties.GetName)
                .Where(name=>name.StartsWith("设备 ",StringComparison.Ordinal)).ToArray();
            static void PressIn(DependencyObject root,string name)
            {
                var button=Elements<Button>(root).Single(b=>b.IsVisible && AutomationProperties.GetName(b)==name);
                if (!button.IsEnabled) throw new IOException("组卡片的按钮不可用："+name);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            async Task Drag(DependencyObject from,DependencyObject to,string moving,string anchor,bool after)
            {
                var handle=Elements<Border>(from).Single(b=>AutomationProperties.GetName(b)=="拖动："+moving);
                var target=Elements<Border>(to).Single(b=>AutomationProperties.GetName(b)=="设备 "+anchor);
                var hwnd=new WindowInteropHelper(host).Handle;
                host.Activate();
                host.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var start=handle.PointToScreen(new Point(handle.ActualWidth/2,handle.ActualHeight/2));
                var end=target.PointToScreen(new Point(12,target.ActualHeight*(after ? .8 : .2)));
                if (!ReadGroupProbeCursor(out var prior) || GetForegroundWindow()!=hwnd ||
                    !HitOwnWindow(start) || !HitOwnWindow(end))
                    throw new IOException("需要探针窗口处于前台且拖拽位置可见。");
                try
                {
                    Pointer(start);
                    await Task.Delay(45,ct);
                    GroupProbeMouse(0x0002,0,0,0,0);
                    for (var i=1;i<=12;i++)
                    {
                        Pointer(start+(end-start)*(i/12d));
                        await Task.Delay(32,ct);
                    }
                }
                finally
                {
                    GroupProbeMouse(0x0004,0,0,0,0);
                    await Task.Delay(80);
                    SetGroupProbeCursor(prior.X,prior.Y);
                }

                bool HitOwnWindow(Point p) => GroupProbeRoot(GroupProbeWindowAt(new NativePoint((int)p.X,(int)p.Y)),2)==hwnd;
                static void Pointer(Point p) => SetGroupProbeCursor((int)p.X,(int)p.Y);
            }
            async Task Move(DependencyObject card,string label,int target,int place)
            {
                var open=host.Dispatcher.InvokeAsync(()=>PressIn(card,"设备设置："+label));
                var deviceDialog=await DeviceSettings();
                var move=host.Dispatcher.InvokeAsync(()=>Press(deviceDialog,"移动…"));
                var dialog=await WaitWindow("移动设备",ct);
                Elements<ComboBox>(dialog).Single(c=>AutomationProperties.GetName(c)=="目标设备组").SelectedIndex=target;
                Elements<ComboBox>(dialog).Single(c=>AutomationProperties.GetName(c)=="插入位置").SelectedIndex=place;
                Press(dialog,"移动");
                await move; await open;
            }
        }

        static void SelectPage(MainWindow window,string name) =>
            Elements<RadioButton>(window).Single(b=>Equals(b.Tag,name)).RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));

        async Task Rename(MainWindow window,string name)
        {
            var pending=window.Dispatcher.InvokeAsync(()=>Press(window,"重命名"));
            var dialog=await WaitWindow("重命名设备组",ct);
            Elements<TextBox>(dialog).Single(t=>AutomationProperties.GetName(t)=="设备组名称").Text=name;
            Press(dialog,"保存");
            await pending;
        }

        async Task Leave(MainWindow window,string name)
        {
            var pending=window.Dispatcher.InvokeAsync(()=>Press(window,"离开设备组"));
            Press(await WaitWindow($"删除「{name}」？",ct),"删除");
            await pending;
        }

        MainWindow Make(string name)
        {
            var profile=new Profile(Directory.CreateTempSubdirectory("campuslink-device-groups-").FullName);
            profile.Settings.FirstRunGuideCompleted=true;
            profile.Settings.ShowWorkspaceInThisPc=false;
            var window=new MainWindow(new RelayState(profile),service);
            window.Show();
            Elements<RadioButton>(window).Single(b=>Equals(b.Tag,"Connect")).RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            window.UpdateLayout();
            Elements<TextBox>(window).Single(t=>AutomationProperties.GetName(t)=="本机名称").Text=name;
            return window;
        }
        string InviteCode() => Elements<TextBlock>(host).FirstOrDefault(t=>t.IsVisible && t.Text.Length==8 &&
            t.Text.All(c=>char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c)))?.Text ?? "";
        async Task JoinGroup(bool backgroundGroup)
        {
            var old=InviteCode();
            Press(host,"新建设备组");
            if (backgroundGroup) CheckDeviceStatus("已连接",host);
            Press(host,"向设备组添加设备");
            Press(await WaitWindow("CampusLink · 配对设备",ct),"创建在线邀请");
            await Until(()=>InviteCode() is { Length:8 } code && code!=old,"创建设备组邀请码");
            Press(guest,"添加设备");
            Press(await WaitWindow("CampusLink · 配对设备",ct),"输入配对码或链接");
            var popup=await WaitWindow("CampusLink · 配对设备",ct);
            popup.UpdateLayout();
            Elements<TextBox>(popup).Single(t=>AutomationProperties.GetName(t)=="8 位配对码或邀请链接").Text=InviteCode();
            var selector=Elements<ComboBox>(host).Single(c=>AutomationProperties.GetName(c)=="当前连接");
            if (backgroundGroup) selector.SelectedIndex=0;
            else host.Hide();
            Press(popup,"加入");
            var request=await WaitWindow("加入设备组请求",ct);
            if (!backgroundGroup) CheckDeviceStatus("配对中",guest);
            if ((backgroundGroup ? host.DeviceDisplayName!="甲组" : host.IsVisible) ||
                !host.Requests.Contains(request) || !request.ShowInTaskbar || request.Owner is not null)
                throw new IOException("主界面收起或切到其他组时，房主没有收到独立请求弹窗。");
            Press(request,"允许加入");
            await Until(()=>host.Requests.Count==0,"处理后收起提醒");
            host.Show();
            if (backgroundGroup) selector.SelectedIndex=1;
            await Until(()=>host.DeviceConnected && guest.DeviceConnected,"组内 Windows 直连");
        }
        async Task Until(Func<bool> ready,string description)
        {
            try { while (!ready()) await Task.Delay(35,ct); }
            catch (OperationCanceledException) { throw new IOException("等待超时："+description); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X,int Y);
    [DllImport("user32.dll",EntryPoint="SetCursorPos")]
    private static extern bool SetGroupProbeCursor(int x,int y);
    [DllImport("user32.dll",EntryPoint="GetCursorPos")]
    private static extern bool ReadGroupProbeCursor(out NativePoint point);
    [DllImport("user32.dll",EntryPoint="WindowFromPoint")]
    private static extern nint GroupProbeWindowAt(NativePoint point);
    [DllImport("user32.dll",EntryPoint="GetAncestor")]
    private static extern nint GroupProbeRoot(nint window,uint flags);
    [DllImport("user32.dll",EntryPoint="mouse_event")]
    private static extern void GroupProbeMouse(uint flags,uint x,uint y,uint data,nuint extra);

    private static Button? FindButton(Window window,string text) => Elements<Button>(window)
        .SingleOrDefault(b=>b.IsVisible && (Equals(b.Content,text) || AutomationProperties.GetName(b)==text));

    private static void Press(Window window,string text)
    {
        var button=FindButton(window,text) ?? throw new IOException("没有找到按钮："+text);
        if (!button.IsEnabled) throw new IOException("按钮不可用："+text);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
