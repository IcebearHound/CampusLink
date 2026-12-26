using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private sealed class UsageProbeApp(string? preview) : App
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            try { await CheckUsage(preview); Shutdown(0); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
        }
    }

    private sealed class UsageClock : TimeProvider
    {
        public DateTimeOffset Now = TimeProvider.System.GetLocalNow();
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    private static int RunUsageUi(string? preview)
    {
        var app = new UsageProbeApp(preview) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(SettingsResource("Palettes/Light.xaml"));
        app.Resources.MergedDictionaries.Add(SettingsResource("Theme.xaml"));
        return app.Run();
    }

    private static async Task CheckUsage(string? preview)
    {
        var root = Directory.CreateTempSubdirectory("campuslink-usage-");
        MainWindow? window = null;
        try
        {
            var profile = new Profile(root.FullName);
            profile.Settings.ShowWorkspaceInThisPc=false;
            profile.Settings.FirstRunGuideCompleted = true;
            var clock = new UsageClock();
            var usage = new UsageStatistics(root.FullName,clock);
            var now = clock.Now;
            clock.Now = now.AddDays(-12);
            usage.RecordTransfer(new(true,"file",2_097_152,2_097_152));
            clock.Now = now;
            usage.RecordTransfer(new(true,"file",524_288,null));
            usage.RecordTransfer(new(true,"file",524_288,1_048_576));
            usage.RecordTransfer(new(false,"file",0,0));
            usage.RecordTransfer(new(false,"clipboard-files",1024,1024));
            usage.RecordRemote(Report(RemoteDesktop.Mode.Screen,hosting:true,1024),streaming:false);
            usage.RecordRemote(Report(RemoteDesktop.Mode.Streaming,hosting:false,null),streaming:true);
            usage.RecordRemote(Report(RemoteDesktop.Mode.Streaming,hosting:false,524_288),streaming:true);
            var latest = new UsageStatistics(root.FullName,clock).Read(usage.Today,7).Total;
            Require(latest == new UsageTotal(1_048_576,1024,1_049_600,1,1,1,1,1024,524_288,1,2,1,1,135),
                "Daily aggregation, role / sample coverage or serialization is incorrect.");
            var older = usage.Read(usage.Today,30);
            Require(older.Days.Length==30 && older.Days[17].Total.SentBytes==2_097_152 &&
                older.Total.Files==3 && older.Days[0].Total==new UsageTotal(),"Rolling ranges did not isolate the older file.");
            string csv=Path.Combine(root.FullName,"用量明细.csv");
            UsageStatistics.ExportDailyCsv(older.Days,csv);
            var rows=File.ReadAllLines(csv);
            Require(rows.Length==31 && rows[0].StartsWith("日期,发送字节,") && rows[18].Split(',')[1]=="2097152" &&
                rows[^1].EndsWith(",1048576,1024,1049600,1,1,1,1,1024,524288,1,2,1,1,135"),
                "Daily export should include every day, with raw units and stream sample coverage.");
            UsageStatistics.ExportDailyCsv([new(usage.Today,new(StreamSessions:1))],csv);
            Require(File.ReadAllLines(csv)[1].Split(',')[9]=="","An unsampled stream must not be exported as a measured zero.");

            var corrupt = Directory.CreateDirectory(Path.Combine(root.FullName,"corrupt")).FullName;
            var damaged = Path.Combine(corrupt,"usage-v1.json");
            File.WriteAllText(damaged,"{");
            var memoryOnly = new UsageStatistics(corrupt,clock);
            memoryOnly.RecordTransfer(new(false,"file",9,9));
            var recovery = memoryOnly.Read(memoryOnly.Today,1);
            Require(recovery.SaveFailed && recovery.Total.ReceivedFiles==1 && File.ReadAllText(damaged)=="{",
                "A damaged stats file should be preserved with a visible write warning, without blocking current accounting.");

            var state = new RelayState(profile);
            window = new MainWindow(state,new Uri("http://127.0.0.1:1"),_ => Task.FromResult(false)) { Width=850, Height=650 };
            window.Show();
            ((RadioButton)window.FindName("UsageNav")).RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var page = (UsagePage)((ContentControl)window.FindName("OtherPage")).Content;
            Require(state.Page=="Usage" && Caption("FilesValue")=="2 个" && Caption("RemoteNote")=="3 次会话" &&
                ((ItemsControl)page.FindName("RemoteDetails")).HasItems, "Usage navigation did not display the persisted history.");
            Select("MonthRange");
            Require(Caption("FilesValue")=="3 个","30 days did not include the older file.");
            Select("filesMetric");
            Require(Caption("ChartTitle")=="文件数量 · 每日趋势" && ((Grid)page.FindName("Chart")).Children.Count==30,
                "Files chart did not switch to the 30 daily buckets.");
            if (preview is not null) await SaveWindow(window,Path.ChangeExtension(preview,"light.png"));
            var chart=(Grid)page.FindName("Chart");
            PressKey(Key.End);
            Require(Caption("TransferPeriod")==usage.Today.ToString("M 月 d 日") && Caption("ChartPeak").Contains("2 个") &&
                Caption("FilesValue")=="3 个","Day selection must leave period totals intact.");
            PressKey(Key.Left);
            Require(Caption("ChartPeak").Contains("0 个"),"Keyboard navigation must include days with zero traffic.");
            PressKey(Key.Escape);
            Require(Caption("TransferPeriod")=="近 30 天","Escape should restore the full-range breakdown.");
            chart.Children[17].RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,0,MouseButton.Left)
                { RoutedEvent=UIElement.MouseLeftButtonDownEvent });
            Require(Caption("ChartPeak").Contains("1 个") && Caption("RemotePeriod")==older.Days[17].Date.ToString("M 月 d 日"),
                "Clicking a day should update both detail panels.");
            if (preview is not null) await SaveWindow(window,Path.ChangeExtension(preview,"day.png"));

            Application.Current.Resources.MergedDictionaries[0] = SettingsResource("Palettes/Dark.xaml");
            Select("QuarterRange");
            Require(Caption("RemotePeriod")=="近 90 天","Switching ranges must reset day selection.");
            Select("remoteMetric");
            Require(Caption("ChartTitle")=="远程画面流量 · 每日趋势" && ((Grid)page.FindName("Chart")).Children.Count==90,
                "Remote trend did not switch to 90 daily buckets.");
            if (preview is not null) await SaveWindow(window,Path.ChangeExtension(preview,"dark.png"));
            Select("WeekRange");
            state.Usage.RecordTransfer(new(false,"file",50,50));
            await Task.Delay(2200);
            Require(Caption("FilesValue")=="3 个","The open dashboard did not update after a transfer settled.");
            ((RadioButton)window.FindName("WorkNav")).RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            Require(state.Page=="Workspace","Returning to the workbench failed.");
            Console.WriteLine("PASS usage ledger, persisted ranges, missing stream samples, disk failure, navigation, trends and live refresh");

            string Caption(string name) => ((TextBlock)page.FindName(name)).Text;
            void PressKey(Key key) => chart.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window),0,key) { RoutedEvent=Keyboard.KeyDownEvent });
            void Select(string name)
            {
                ((RadioButton)page.FindName(name)).IsChecked = true;
                window.UpdateLayout();
            }
            DesktopSessionReport Report(RemoteDesktop.Mode mode,bool hosting,double? bytes) =>
                new("not saved",mode,hosting,now,TimeSpan.FromSeconds(45),"ended",1280,720,null,null,bytes,
                    bytes.HasValue ? 10 : 0,null,[],[]);
        }
        finally
        {
            window?.Hide();
            root.Delete(recursive:true);
        }
    }
}
