using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using CampusLink.App;

internal static partial class Program
{
    private static int RunQuickAccess(string? output)
    {
        var app=new QuickAccessApp(output) { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        foreach (var resource in new[]{"Palettes/Light.xaml","Theme.xaml"})
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source=new($"pack://application:,,,/CampusLink;component/{resource}") });
        return app.Run();
    }

    private sealed class QuickAccessApp(string? output) : App
    {
        private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("campuslink-quick-access-");

        protected override async void OnStartup(StartupEventArgs e)
        {
            try
            {
                using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var profile=new Profile(Path.Combine(root.FullName,"profile"));
                profile.Settings.FirstRunGuideCompleted=true;
                profile.Settings.WorkbenchGroups=[new(Guid.NewGuid(),"实验组")];
                var known=new KnownDevicesStore(profile.Root);
                known.Remember(new KnownDevicesStore(Path.Combine(root.FullName,"peer")).Advertise("实验室电脑"));
                var state=new RelayState(profile);
                var main=new MainWindow(state,new Uri("http://127.0.0.1:9"),_=>Task.FromResult(false)) { ShowActivated=false };
                main.Show();
                await Add("本机文件");
                await Add("实验组 · 共享文件");
                await Add("传输活动");
                await Add("实验室电脑");
                await Add("实验室电脑 · 远程桌面");
                if (new Profile(profile.Root).Settings.QuickAccess.Count!=5)
                    throw new IOException("Device, Desktop and file-area pins must persist.");
                var host=(ContentControl)main.FindName("QuickAccessHost");
                Press(host,"传输活动");
                if (((ContentControl)main.FindName("BrowserActivity")).Visibility!=Visibility.Visible)
                    throw new IOException("Activity shortcut did not switch tabs.");
                Press(host,"本机文件");
                if (((Border)main.FindName("LocalCard")).Visibility!=Visibility.Visible ||
                    ((StackPanel)main.FindName("WorkbenchGroups")).Visibility!=Visibility.Visible)
                    throw new IOException("File shortcut did not restore the group/files view.");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                ((ScrollViewer)main.FindName("PageScroll")).ScrollToTop();
                if (output is not null) await SaveWindow(main,output);
                Press(host,"管理");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Press(host,"移到最前 传输活动");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var ordered=new Profile(profile.Root).Settings.QuickAccess;
                if (ordered.Count!=5 || ordered[0].Kind!=QuickAccessKind.Activity || ordered[1].Name!="本机文件")
                    throw new IOException("Move to front must persist without losing or duplicating existing shortcuts.");
                if (output is not null) await SaveWindow(main,Path.ChangeExtension(output,".edit.png"));
                Press(host,"移除 本机文件");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (new Profile(profile.Root).Settings.QuickAccess.Any(item=>item.Name=="本机文件") ||
                    Elements<Button>(host).Any(button=>AutomationProperties.GetName(button)=="本机文件"))
                    throw new IOException("Removing a workbench shortcut did not clear the UI and settings.");
                Console.WriteLine("PASS customizable device, desktop and file-area shortcuts, navigation and profile persistence.");
                Shutdown(0);

                async Task Add(string name)
                {
                    var pending=main.Dispatcher.InvokeAsync(()=>Press((ContentControl)main.FindName("QuickAccessHost"),profile.Settings.QuickAccess.Count==0 ? "添加快捷访问" : "添加"));
                    var visible=WaitWindow("添加快捷访问",limit.Token);
                    if (await Task.WhenAny(pending.Task,visible)==pending.Task) await pending;
                    var picker=await visible;
                    var list=Elements<ListBox>(picker).Single();
                    list.SelectedItem=list.Items.Cast<QuickAccessItem>().Single(item=>item.Name==name);
                    Press(picker,"添加到工作台");
                    await pending;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                }
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            base.OnExit(e);
            root.Delete(true);
        }

        private static void Press(DependencyObject where,string label) =>
            Elements<Button>(where).Single(button=>button.IsVisible &&
                (Equals(button.Content,label) || AutomationProperties.GetName(button)==label))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
