using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CampusLink.App;

internal static partial class Program
{
    private static async Task VerifyFileSearch(MainWindow window,string? output)
    {
        var root=Path.Combine(window.GroupWorkspaceRoot,window.SavedGroups.Single().Id.ToString("N"));
        var nested=Directory.CreateDirectory(Path.Combine(root,"项目","讲座"));
        File.WriteAllText(Path.Combine(nested.FullName,"安排表.pdf"),"only the name is searchable");
        var hidden=Path.Combine(nested.FullName,"安排表-草稿.pdf");
        File.WriteAllText(hidden,"hidden");
        File.SetAttributes(hidden,FileAttributes.Hidden);
        File.WriteAllText(Path.Combine(window.SharedFiles.Root,"安排表.pdf"),"different workspace");
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pending=window.Dispatcher.InvokeAsync(()=>Press(window,"查找文件"));
        var dialog=await WaitWindow("查找文件",limit.Token);
        var input=Elements<TextBox>(dialog).Single(t=>AutomationProperties.GetName(t)=="搜索关键词");
        var list=Elements<ListBox>(dialog).Single(t=>AutomationProperties.GetName(t)=="搜索结果");
        try
        {
            input.Text="报告";
            input.Text="安排表";
            while (list.Items.Count!=2) await Task.Delay(20,limit.Token);
            Require(list.Items.Cast<Destination>().All(row=>row.Title=="安排表.pdf"),
                "Search should combine local and group results, ignore hidden files and discard stale queries.");
            if (output is not null) await SaveWindow(dialog,Path.Combine(output,"file-search.png"));
            input.Text=@"新设备组 项目\讲座 PDF";
            while (list.Items.Count!=1) await Task.Delay(20,limit.Token);
            Require(((Destination)list.SelectedItem).Section.Contains("讲座"),"Match group, path and extension together.");
            input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(dialog),0,Key.Enter)
                { RoutedEvent=Keyboard.PreviewKeyDownEvent });
        }
        finally { if (dialog.IsVisible) dialog.Close(); }
        await pending;
        var group=Elements<Border>(window).Single(b=>AutomationProperties.GetName(b)=="设备组 新设备组");
        while (!Elements<Button>(group).Any(b=>b.IsVisible && AutomationProperties.GetName(b)=="定位 安排表.pdf"))
            await Task.Delay(20,limit.Token);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(Elements<TextBox>(group).Any(box=>box.IsVisible && box.Text=="安排表.pdf") &&
            Elements<TextBlock>(group).Any(text=>text.Text=="项目 / 讲座"),
            "Enter should reveal the right copy in its original workspace, without launching the file.");
        if (output is not null) await SaveWindow(window,Path.Combine(output,"file-revealed.png"));
        Console.WriteLine("PASS nested file lookup, visibility, combined terms and correct workbench destination");
    }

    private static async Task VerifyExperience(MainWindow window, RelayState state, TabControl tabs, string folder, string? output)
    {
        async Task Capture(Window target, string name)
        {
            target.UpdateLayout();
            if (output is not null) await SaveWindow(target,Path.Combine(output,name+".png"));
        }

        async Task Open(string name, Action<Window> inspect, string? capture = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var pending = window.Dispatcher.InvokeAsync(()=>Press(window,name));
            string title = name.StartsWith("移除接收记录 ") ? "移除接收记录？" : name=="清除接收记录" ? name+"？" : name;
            var dialog = await WaitWindow(title, timeout.Token);
            try
            {
                if (capture is not null) await Capture(dialog,capture);
                inspect(dialog);
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
            await pending;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
        }
        static void KeyPress(FrameworkElement target, Key key) =>
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(target),0,key)
                { RoutedEvent=Keyboard.PreviewKeyDownEvent });
        static T Named<T>(DependencyObject scope, string name) where T : FrameworkElement =>
            Elements<T>(scope).Single(t=>t.IsVisible && AutomationProperties.GetName(t)==name);

        await Open("搜索设置",dialog=>
        {
            var input=Named<TextBox>(dialog,"搜索关键词");
            var results=Named<ListBox>(dialog,"搜索结果");
            input.Text="未定义的关键字";
            Require(results.Items.Count==0,"Search must not leave an old selection in an empty result.");
            input.Text="自启";
            Require(results.SelectedItem is Destination { Title:"登录 Windows 时启动" },"Find startup by its alias.");
            input.Text="剪贴板 隐藏";
            Require(results.SelectedItem is Destination { Title:"隐藏剪贴板预览" },"Match multiple words against the same setting.");
            KeyPress(input,Key.Enter);
        });
        var hidden=Named<CheckBox>(tabs,"隐藏剪贴板预览");
        var privacy=Named<Expander>(tabs,"剪贴板隐私");
        Require(privacy.IsExpanded && !Named<Expander>(tabs,"传输缓存").IsExpanded,
            "Search should open the target group without expanding unrelated ones.");
        var scroll=Named<ScrollViewer>(tabs,"设置内容");
        var position=hidden.TranslatePoint(new Point(),scroll);
        Require(tabs.SelectedIndex==2 && position.Y>=0 && position.Y+hidden.ActualHeight<=scroll.ActualHeight &&
            !state.HideClipboardPreviews,"Search should reveal, not toggle, the requested preference.");
        await Capture(window,"reveal-setting");
        privacy.IsExpanded=false;
        state.HideClipboardPreviews=true;
        Require(AutomationProperties.GetHelpText(privacy).Contains("预览已隐藏") && !hidden.IsVisible,
            "A collapsed summary should follow privacy changes elsewhere.");
        state.HideClipboardPreviews=false;
        Flip(Named<CheckBox>(tabs,"发送前确认接收设备"));
        scroll.ScrollToEnd();
        window.UpdateLayout();
        Require(Named<Button>(window,"搜索设置").TranslatePoint(new Point(),window).Y>0 &&
            ((TabItem)tabs.Items[2]).TranslatePoint(new Point(),window).Y>0,
            "Keep the settings categories and search visible at the bottom of long pages.");
        tabs.SelectedIndex=1;
        window.UpdateLayout();
        Require(scroll.VerticalOffset==0,"Switching a category must start at its first option.");
        Named<RadioButton>(tabs,"左上角").IsChecked=true;
        Require(WidgetWindow.Placement(new(-1920,40,1920,1040),new(430,510),28,state.WidgetPosition)==new Point(-1892,68) &&
            WidgetWindow.Placement(new(0,0,200,200),new(430,510),28,WidgetCorner.BottomRight)==new Point(0,0),
            "Widget positions must use the working area even on a left-hand monitor or a smaller display.");
        await Capture(window,"widget-position");

        await Open("快捷搜索",dialog=>
        {
            var input=Named<TextBox>(dialog,"搜索关键词");
            input.Text="启动时打开";
            KeyPress(input,Key.Enter);
        });
        Require(tabs.SelectedIndex==0 && Named<Expander>(tabs,"启动与托盘").IsExpanded,
            "Quick search must also open a folded setting.");
        Named<ComboBox>(tabs,"启动时打开").SelectedValue="Inbox";
        Require(AutomationProperties.GetHelpText(Named<Expander>(tabs,"启动与托盘")).Contains("最近接收"),
            "The startup summary must show the selected page.");
        Named<RadioButton>(tabs,"青松").IsChecked=true;
        var saved=new Profile(folder).Settings;
        Require(saved.StartPage=="Inbox" && saved.WidgetPosition==WidgetCorner.TopLeft &&
            saved.Accent==AccentScheme.Mint && saved.ConfirmRecipient,"Save preferences from all three categories together.");
        foreach (bool light in new[]{false,true})
        {
            state.Appearance=light ? AppearanceMode.Light : AppearanceMode.Dark;
            var palette=WindowsAppearance.Palette(light,state.Accent);
            Application.Current.Resources.MergedDictionaries[0]=palette;
            Require(((SolidColorBrush)window.FindResource("Accent")).Color==WindowsAppearance.Paint(light ? "#00755F":"#67DFC2").Color,
                "Recreate accent colors when changing appearance.");
            await Capture(window,light ? "mint-light":"mint-dark");
        }
        var compact=Named<CheckBox>(tabs,"紧凑侧栏");
        Flip(compact);
        await Capture(window,"settings-compact");
        Require(new Profile(folder).Settings.CompactNavigation && Named<Button>(window,"快捷搜索").Content is null,
            "Choosing a compact sidebar must also work on a wide window.");
        Flip(compact);
        window.UpdateLayout();
        Require(Named<Button>(window,"快捷搜索").Content!=null,"Restore the finder label after leaving compact mode.");
        using (File.Open(Path.Combine(folder,"settings.json"),FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            Flip(compact);
            Named<RadioButton>(tabs,"紫藤").IsChecked=true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(!state.CompactNavigation && compact.IsChecked==false && state.Accent==AccentScheme.Mint &&
                Named<RadioButton>(tabs,"青松").IsChecked==true && Named<Button>(window,"快捷搜索").Content!=null,
                "A failed preference write must restore both the applied value and its control.");
        }
        await Open("快捷搜索",dialog=>
        {
            var input=Named<TextBox>(dialog,"搜索关键词");
            var results=Named<ListBox>(dialog,"搜索结果");
            KeyPress(input,Key.Down);
            Require(results.SelectedIndex==1,"Arrow navigation must work while typing.");
            KeyPress(input,Key.Escape);
        },"quick-finder");
        Require(state.Page=="Settings","Escape should preserve the original page.");
        await Open("快捷搜索",dialog=>
        {
            Named<TextBox>(dialog,"搜索关键词").Text="设备";
            var results=Named<ListBox>(dialog,"搜索结果");
            dialog.UpdateLayout();
            var item=(ListBoxItem)results.ItemContainerGenerator.ContainerFromItem(results.SelectedItem);
            item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,0,MouseButton.Left)
                { RoutedEvent=UIElement.MouseLeftButtonUpEvent });
        });
        Require(state.Page=="Connect","Clicking a result must open it.");
        await Open("快捷搜索",dialog=>
        {
            var input=Named<TextBox>(dialog,"搜索关键词");
            input.Text="最近接收";
            KeyPress(input,Key.Enter);
        });
        Require(state.Page=="Inbox","Open the receipt history from the keyboard.");
        Console.WriteLine("PASS settings search and reveal, keyboard navigation, widget corners and persistent appearance");

        state.ClearReceived();
        string[] files=["研究报告.pdf","课程材料.zip","展示视频.mp4","实验记录.txt","项目概览.png"];
        for (int i=0; i<22; i++)
        {
            string file=Path.Combine(folder,i<files.Length ? files[i] : $"资料-{i:D2}.txt");
            File.WriteAllText(file,"文件");
            window.RecordReceived(Guid.NewGuid(),file,new FileInfo(file).Length);
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        Press(window,"显示更多收件");
        window.UpdateLayout();
        var search=Named<TextBox>(window,"搜索接收记录");
        Require(FindButton(window,"定位收件 研究报告.pdf")!=null,"Older receipts must be reachable.");
        search.Text="报告.PDF";
        window.UpdateLayout();
        Require(FindButton(window,"定位收件 研究报告.pdf")!=null && FindButton(window,"定位收件 项目概览.png")==null,
            "The receipt query must narrow by filename regardless of case.");
        await Open("移除接收记录 研究报告.pdf",dialog=>Press(dialog,"移除记录"));
        Require(new Profile(folder).History.Count==21 && File.Exists(Path.Combine(folder,files[0])),
            "Removing a receipt must not delete the file.");
        Press(window,"重置筛选");
        var groupFolder=Path.Combine(window.GroupWorkspaceRoot,window.SavedGroups.Single().Id.ToString("N"),"项目","讲座");
        var arrivals=files.Select((name,i)=>Path.Combine(i%2==0 ? window.SharedFiles.Root : groupFolder,name)).ToArray();
        foreach (var path in arrivals) File.WriteAllText(path,"文件");
        await Open("清除接收记录",dialog=>
        {
            foreach (var path in arrivals)
                window.RecordReceived(Guid.NewGuid(),path,6);
            Press(dialog,"清除记录");
        });
        Require(new Profile(folder).History.Count==5 && arrivals.All(File.Exists),
            "Clear only confirmed metadata; preserve arrivals while the dialog was open.");
        search.Text="新设备组 项目/讲座 ZIP";
        window.UpdateLayout();
        Require(FindButton(window,"定位收件 课程材料.zip")!=null && FindButton(window,"定位收件 实验记录.txt")==null &&
            Elements<TextBlock>(window).Any(t=>t.IsVisible && t.Text.EndsWith("新设备组 / 项目 / 讲座") && Equals(t.ToolTip,arrivals[1])),
            "Show the readable device group and folder, search across terms, and keep the absolute path available.");
        search.Clear();
        await Capture(window,"inbox");
        var restored=new RelayState(new Profile(folder));
        var launched=new MainWindow(restored,new Uri("http://127.0.0.1:1/"));
        try
        {
            launched.Show();
            launched.UpdateLayout();
            Require(restored.Page=="Inbox" && FindButton(launched,"定位收件 研究报告.pdf")!=null,
                "Reopening must honor the startup page and show received files from disk.");
        }
        finally { launched.Hide(); }
        Console.WriteLine("PASS receipt search, pagination, metadata-only deletion, safe concurrent arrivals and startup page");
    }
}
