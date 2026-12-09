using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CampusLink.App;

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
        await JoinGroup(false);
        CheckDeviceStatus("已连接",host,guest);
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
        if (output is not null) await SaveWindow(host,output);
        scopes.SelectedIndex=1;
        await Until(()=>host.DeviceDisplayName=="乙电脑" && host.DeviceConnected,"第二组");
        await Leave(host,"乙电脑");
        await Until(()=>host.DeviceDisplayName=="甲组" && host.DeviceConnected && scopes.Items.Count==1,"退出第二组后保留第一组");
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
        Console.WriteLine("PASS Windows group management, signaled pairing, invite rotation and independent group selection");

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
            Press(host,"在线组邀请");
            await Until(()=>InviteCode() is { Length:8 } code && code!=old,"创建设备组邀请码");
            Press(guest,"加入配对");
            var popup=await WaitWindow("CampusLink · 配对设备",ct);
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

    private static Button? FindButton(Window window,string text) => Elements<Button>(window)
        .SingleOrDefault(b=>b.IsVisible && (Equals(b.Content,text) || AutomationProperties.GetName(b)==text));

    private static void Press(Window window,string text)
    {
        var button=FindButton(window,text) ?? throw new IOException("没有找到按钮："+text);
        if (!button.IsEnabled) throw new IOException("按钮不可用："+text);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
