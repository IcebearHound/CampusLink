using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private static TransferActivity OpenTransferActivity(MainWindow main)
    {
        var workspace=(RadioButton)main.FindName("WorkNav");
        workspace.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        var tab=(RadioButton)main.FindName("ActivityTab");
        tab.IsChecked=true;
        tab.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        main.UpdateLayout();
        return (TransferActivity)((ContentControl)main.FindName("BrowserActivity")).Content;
    }

    private static async Task VerifyTransferActivity(MainWindow main,string? output)
    {
        var feed=OpenTransferActivity(main);
        Require(Elements<TextBlock>(feed).Any(t=>t.IsVisible && t.Text=="还没有传输"),"Missing empty activity state.");
        var done=Enumerable.Range(1,1000).Select(i=>feed.Add($"课件 {i}.pdf","书房电脑",true)).ToArray();
        foreach (var item in done) item.Update("done",size:4120);
        var paused=feed.Add("复习资料.zip","实验室电脑",false);
        paused.Update("paused",size:234881024,bytes:36700160);
        var active=feed.Add("设计稿/封面.png","客厅电脑",true);
        active.Update("sending",size:5432100,bytes:3210000,queued:3);
        var request=feed.Add("答辩录像.mp4","平板电脑",false);
        request.Update("waiting",size:272629760);
        await Flush();
        Require(Shown().Length==24 && Shown()[0]==request.View && Shown()[1]==active.View && Shown()[2]==paused.View &&
            ((RadioButton)main.FindName("ActivityTab")).Content.ToString()!.Contains("待确认"),
            "Long queues should create just the first page and prioritize consent and active jobs.");
        Require(TransferActivity.Item.Duration(.1)=="1 秒" && TransferActivity.Item.Duration(60)=="1 分钟" &&
            TransferActivity.Item.Duration(3600)=="1 小时" && TransferActivity.Item.Duration(86401)=="1 天" && paused.Rate=="",
            "ETA should use readable units and disappear on pause.");
        if (output is not null) await SaveWindow(main,Path.Combine(output,"activity.png"));
        Press(main,"显示更多传输");
        await Flush();
        Require(Shown().Length==48,"Activity pagination did not append the second page.");
        var input=Elements<TextBox>(feed).Single(t=>AutomationProperties.GetName(t)=="搜索传输");
        input.Text="实验室";
        await Flush();
        Require(Shown().Length==1 && Shown()[0]==paused.View,"Transfer search should match peer names.");
        var filter=Elements<ComboBox>(feed).Single(t=>AutomationProperties.GetName(t)=="传输状态");
        filter.SelectedItem="已完成";
        await Flush();
        Require(Shown().Length==0,"The status filter should intersect the search query.");
        Require(FindButton(main,"查看传输 · 1 项待确认")==null,"Do not duplicate the activity action on its own page.");
        main.ShowDevicePage();
        await Flush();
        Press(main,"查看传输 · 1 项待确认");
        await Flush();
        Require(Shown().Length==1 && Shown()[0]==request.View && input.Text=="","The global status must reveal pending approvals past filters.");
        filter.SelectedItem="已完成";
        input.Text="实验室";
        await Flush();
        Press(main,"查看待确认");
        await Flush();
        Require(Shown().Length==1 && Shown()[0]==request.View && input.Text=="","Waiting items must remain discoverable past filters.");
        filter.SelectedIndex=0;
        var outgoing=Elements<ComboBox>(feed).Single(t=>AutomationProperties.GetName(t)=="传输方向");
        outgoing.SelectedItem="发送";
        input.Text="封面";
        await Flush();
        Require(Shown().Length==1 && Shown()[0]==active.View,"Transfer direction and filename filters should compose.");
        outgoing.SelectedIndex=0;
        input.Clear();
        var pending=main.Dispatcher.InvokeAsync(()=>Press(main,"清除已完成"));
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var popup=await WaitWindow("清除已完成记录？",limit.Token);
        active.Update("done",size:5432100);
        Press(popup,"清除记录");
        await pending;
        await Flush();
        Require(Shown().Length==3 && Shown().Contains(active.View!) && done.All(i=>i.View is null),
            "Clearing completed items must preserve jobs that finished after confirmation opened.");
        feed.Remove(request);
        feed.Remove(active);
        feed.Remove(paused);
        await Flush();
        Require(Shown().Length==0 && ((RadioButton)main.FindName("ActivityTab")).Content.ToString()=="传输活动",
            "Removing settled items must clear the status indicator.");
        var groups=(RadioButton)main.FindName("GroupsTab");
        groups.IsChecked=true;
        groups.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        var up=feed.Add("讲座录像.mp4","书房电脑",true);
        var down=feed.Add("项目资料.zip","平板电脑",false);
        up.Update("sending",size:5L<<30,bytes:3L<<30);
        down.Update("receiving",size:4L<<30,bytes:1L<<30);
        up.Cancel=()=>up.Update("canceled");
        down.Cancel=()=>down.Update("canceled");
        await Flush();
        Require(Elements<TextBlock>(main).Any(t=>t.IsVisible && t.Text=="上传 60%") &&
            Elements<TextBlock>(main).Any(t=>t.IsVisible && t.Text=="下载 25%"),"Missing dual live file progress.");
        if (output is not null) await SaveWindow(main,Path.Combine(output,"live-transfers.png"));
        Press(main,"取消上传 讲座录像.mp4");
        await Flush();
        Require(up.Stage=="canceled" && down.Stage=="receiving","Cancel must target only the selected upload.");
        OpenTransferActivity(main);
        await Flush();
        var delete=main.Dispatcher.InvokeAsync(()=>Press(main,"删除记录"));
        var prompt=await WaitWindow("删除这条传输记录？",limit.Token);
        Press(prompt,"删除记录");
        await delete;
        await Flush();
        Require(Shown().Length==1 && Shown()[0]==down.View,"Delete should only drop the canceled item.");
        feed.Remove(down);
        groups.IsChecked=true;
        groups.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        await Flush();
        Console.WriteLine("PASS 1,003 transfer records, deferred rows, priority, combined filters, pending access and safe cleanup");

        TransferActivity.Row[] Shown()=>Elements<TransferActivity.Row>(feed).Where(r=>r.IsVisible).ToArray();
        async Task Flush() { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); main.UpdateLayout(); }
    }

    private static async Task VerifyWorkspaceFiles(MainWindow main,string? output)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var files=main.SharedFiles;
        var local=(WorkspaceBrowser)((ContentControl)main.FindName("LocalFilesHost")).Content;
        var folder=Directory.CreateDirectory(Path.Combine(files.Root,"课程资料"));
        File.WriteAllText(Path.Combine(folder.FullName,"讲义.txt"),"text");
        for (int i=1;i<=15;i++) File.WriteAllBytes(Path.Combine(files.Root,$"报告 {i}.pdf"),new byte[i*1024]);
        File.WriteAllText(Path.Combine(files.Root,"留在本机.md"),"keep");
        local.Refresh();
        await Until(()=>FindButton(main,"定位 报告 2.pdf") is not null);
        string[] Rows(WorkspaceBrowser view,string prefix)=>Elements<Button>(view)
            .Where(b=>b.IsVisible).Select(AutomationProperties.GetName).Where(n=>n.StartsWith(prefix)).ToArray();
        Require(Rows(local,"定位 ").Length==11 && FindButton(main,"发送 报告 1.pdf") is { IsEnabled:false },
            "The local browser should paginate directories and files, with sending unavailable offline.");
        Press(main,"打开文件夹 课程资料");
        await Until(()=>FindButton(main,"定位 讲义.txt") is not null);
        Press(main,"上一级");
        await Until(()=>FindButton(main,"定位 报告 2.pdf") is not null);
        var input=Elements<TextBox>(local).Single(t=>AutomationProperties.GetName(t)=="搜索本机文件");
        Require(local.FocusSearch(),"Ctrl+F target should exist when the folder is populated.");
        input.Text="报告";
        main.UpdateLayout();
        Require(Rows(local,"定位 ").Take(3).SequenceEqual(new[] { "定位 报告 1.pdf","定位 报告 2.pdf","定位 报告 3.pdf" }),
            "A file query should be local to the current folder and sort names naturally.");
        input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(main),0,Key.Enter)
            { RoutedEvent=Keyboard.KeyDownEvent });
        Require(FocusManager.GetFocusedElement(main)==FindButton(main,"定位 报告 1.pdf"),"Enter should focus the first filename, not Send.");
        Press(main,"按大小排序");
        main.UpdateLayout();
        Require(Rows(local,"定位 ").First()=="定位 报告 15.pdf","Largest-file-first order was not applied.");
        Require(FindButton(main,"定位 报告 15.pdf")?.ContextMenu?.Items.OfType<MenuItem>()
            .Any(item=>Equals(item.Header,"复制文件") && item.InputGestureText=="Ctrl+C")==true,
            "The filename context menu must expose a local file copy gesture.");
        Press(main,"多选文件");
        main.UpdateLayout();
        Press(main,"全选匹配的文件");
        Press(main,"显示更多");
        main.UpdateLayout();
        Require(Elements<CheckBox>(local).Count(c=>c.IsVisible && c.IsChecked==true)==15 &&
            FindButton(main,"发送所选文件") is { IsEnabled:false } && FindButton(main,"移除所选文件") is { IsEnabled:true },
            "Selecting matches should include later pages but should not enable offline sending.");
        Press(main,"勾选 报告 4.pdf");
        Require(Elements<CheckBox>(local).Count(c=>c.IsChecked==true)==14,"Clicking a selected name should uncheck it.");
        // Exercise the real shell payload without replacing the user's clipboard.
        var batch=files.Browse("").Where(item=>item.Name.StartsWith("报告 ") && item.Name!="报告 4.pdf").Reverse().ToArray();
        var payload=await local.PrepareLocalCopy(batch);
        Require(FindButton(main,"复制所选文件") is { IsEnabled:true } &&
            ClipboardBridge.ReadFileCopy(payload)?.SequenceEqual(batch.Select(item=>Path.Combine(files.Root,item.Name)))==true &&
            payload.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing",false),
            "Copy files in view order, including later pages, without publishing through clipboard binding.");
        try
        {
            await local.PrepareLocalCopy([batch[0],batch[1] with { Size=1 }]);
            throw new InvalidOperationException("A changed file must cancel the entire local copy.");
        }
        catch (IOException) { }
        var pending=main.Dispatcher.InvokeAsync(()=>Press(main,"移除所选文件"));
        var confirm=await WaitWindow("移出本机工作区？",limit.Token);
        confirm.UpdateLayout();
        var review=Elements<ItemsControl>(confirm).Single(c=>AutomationProperties.GetName(c)=="待移除项目");
        var scroll=Elements<ScrollViewer>(review).Single();
        Require(review.Items.Cast<WorkspaceEntry>().Select(e=>e.Name).SequenceEqual(
            Enumerable.Range(1,15).Reverse().Where(i=>i!=4).Select(i=>$"报告 {i}.pdf")) &&
            scroll.ScrollableHeight>0 && FindButton(confirm,"取消") is { IsDefault:true, IsCancel:true },
            "Review must include all selected pages in display order, with a bounded list and safe default.");
        if (output is not null) await SaveWindow(confirm,Path.Combine(output,"review-batch.png"));
        scroll.ScrollToEnd();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(Elements<TextBlock>(review).Any(t=>t.IsVisible && t.Text=="报告 1.pdf") && scroll.VerticalOffset>0,
            "Review must let the user reach the last file.");
        Press(confirm,"取消");
        await pending;
        Require(Elements<CheckBox>(local).Count(c=>c.IsChecked==true)==14 && files.Browse("").Count==17,
            "Canceling batch review must not change files or selection.");
        input.Text="不存在的文件";
        main.UpdateLayout();
        Require(FindButton(main,"移除所选文件") is { IsEnabled:false } && !Rows(local,"勾选 ").Any(),
            "Changing the query must clear the previous selection, including any paginated files.");
        input.Text="报告 15";
        main.UpdateLayout();
        Press(main,"全选匹配的文件");
        pending=main.Dispatcher.InvokeAsync(()=>Press(main,"移除所选文件"));
        confirm=await WaitWindow("移出本机工作区？",limit.Token);
        if (output is not null) await SaveWindow(confirm,Path.Combine(output,"review-single.png"));
        Press(confirm,"取消");
        await pending;
        Require(files.Browse("").Count==17,"Canceling file removal must keep every file.");
        pending=main.Dispatcher.InvokeAsync(()=>Press(main,"移除所选文件"));
        confirm=await WaitWindow("移出本机工作区？",limit.Token);
        Press(confirm,"移除");
        await pending;
        await Until(()=>FindButton(main,"打开已移除文件") is not null && !main.ChangingWorkspace);
        Require(File.Exists(Path.Combine(files.RemovedRoot,"报告 15.pdf")) && files.Browse("").Count==16 &&
            File.Exists(Path.Combine(files.Root,"留在本机.md")),"Only the confirmed match should be moved to the recovery folder.");
        await Until(()=>FindButton(main,"关闭提示") is not null);
        Press(main,"关闭提示");
        Press(main,"清除搜索本机文件");
        main.UpdateLayout();
        Press(main,"按名称排序");
        await Until(()=>FindButton(main,"定位 报告 1.pdf") is not null);
        if (output is not null)
        {
            Directory.CreateDirectory(output);
            local.BringIntoView();
            await SaveWindow(main,Path.Combine(output,"workspace-files.png"));
        }

        // Exercise the compact group pane with a controlled sender, leaving real networking to the group probe.
        Source[]? sent=null;
        var group=new WorkspaceBrowser(main,files,()=>items=>{ sent=items.ToArray(); return Task.CompletedTask; },pageSize:5,compact:true);
        var view=new Window { Owner=main,ShowInTaskbar=false,ShowActivated=false,Width=252,Height=530,
            Content=new Border { Padding=new(9),Child=group },Background=main.Background,Foreground=main.Foreground };
        try
        {
            view.Show();
            group.CanSend(true,"测试组");
            await Until(()=>FindButton(view,"定位 报告 1.pdf") is not null);
            var filter=Elements<TextBox>(group).Single(t=>AutomationProperties.GetName(t)=="搜索组内文件");
            filter.Text="报告";
            view.UpdateLayout();
            Press(view,"多选文件");
            view.UpdateLayout();
            Press(view,"全选匹配的文件");
            Press(view,"勾选 报告 3.pdf");
            if (output is not null) await SaveWindow(view,Path.Combine(output,"compact-files.png"));
            Press(view,"发送所选文件");
            await Until(()=>sent is not null);
            Require(sent is { Length:13 } && sent.All(s=>s.Relative.StartsWith("报告 ") && s.Relative!="报告 3.pdf"),
                "The captured sender must get only the selected files, including later-page matches.");
            group.CanSend(true,"测试组",new object());
            view.UpdateLayout();
            Require(FindButton(view,"发送所选文件") is null,"A changed target must not inherit the previous batch.");
        }
        finally { view.Close(); }
        Console.WriteLine("PASS current-folder navigation, search, natural and size order, cross-page batch send, cancel and recoverable removal");

        var widget=new WidgetWindow((RelayState)main.DataContext,main) { Topmost=false };
        try
        {
            widget.Show();
            var list=(ListBox)widget.FindName("WorkspaceList");
            await Until(()=>list.Items.Count==16);
            Require(FindButton(widget,"选择文件") is not null && FindButton(widget,"选择文件夹") is not null,
                "The widget should support both native pickers.");
            Require(FindButton(widget,"打开已移除文件") is { IsVisible:true },
                "A recoverable removal must be discoverable directly from the widget.");
            Require(Elements<TextBlock>(widget).Any(t=>t.IsVisible && t.Text=="报告 2.pdf"),"File names should use the same natural sort order as the main workspace.");
            if (output is not null) await SaveWindow(widget,Path.Combine(output,"widget-files.png"));
            list.SelectAll();
            widget.UpdateLayout();
            pending=main.Dispatcher.InvokeAsync(()=>Press(widget,"移除所选"));
            confirm=await WaitWindow("移出本机共享区？",limit.Token);
            confirm.UpdateLayout();
            review=Elements<ItemsControl>(confirm).Single(c=>AutomationProperties.GetName(c)=="待移除项目");
            Require(review.Items.Count==16 && Elements<TextBlock>(review).Any(t=>t.Text=="文件夹") &&
                Elements<TextBlock>(review).Any(t=>t.Text=="课程资料") &&
                Elements<TextBox>(confirm).Any(t=>t.Text.Contains("1 个文件夹及其中的内容")),
                "The widget must identify folders and explain that the content moves too.");
            if (output is not null) await SaveWindow(confirm,Path.Combine(output,"review-widget.png"));
            list.UnselectAll();
            Press(confirm,"移除");
            await pending;
            Require(files.Browse("").Count==16 && ((TextBlock)widget.FindName("NoticeText")).Text.Contains("所选项目发生变化"),
                "A changed widget selection must invalidate an open review.");
            Press(widget,"搜索文件");
            widget.UpdateLayout();
            var filter=Elements<TextBox>(widget).Single(t=>AutomationProperties.GetName(t)=="搜索小组件文件");
            filter.Text="报告 1";
            list.SelectAll();
            widget.UpdateLayout();
            Require(list.SelectedItems.Count==6 && FindButton(widget,"发送所选") is { IsEnabled:false } &&
                FindButton(widget,"移除所选") is { IsEnabled:true },"Widget selection includes visible matches only and requires an online destination to send.");
            filter.Text="没有这种文件";
            widget.UpdateLayout();
            Require(list.SelectedItems.Count==0 && !list.IsVisible && ((TextBlock)widget.FindName("EmptyTitle")).Text=="没有匹配文件",
                "Widget filtering should not leave a hidden selection.");
            if (output is not null) await SaveWindow(widget,Path.Combine(output,"widget-empty.png"));
            Press(widget,"关闭搜索");
            widget.UpdateLayout();
            Require(list.Items.Count==16 && !filter.IsVisible && list.SelectedItems.Count==0,
                "Closing the widget search should return to all files without selecting anything.");
        }
        finally { widget.Close(); }

        sent=null;
        var target=new RemoteDesktop.FileTarget(()=>files,()=>true,items=>{ sent=items.ToArray(); return Task.CompletedTask; });
        var remote=main.CreateRemoteTransferWidget(new("实验室电脑",false,target,()=>true));
        try
        {
            remote.Topmost=false;
            remote.Show();
            var list=(ListBox)remote.FindName("WorkspaceList");
            await Until(()=>list.Items.Count==16);
            Press(remote,"搜索文件");
            remote.UpdateLayout();
            var filter=Elements<TextBox>(remote).Single(t=>t.IsVisible && AutomationProperties.GetName(t)=="搜索小组件文件");
            filter.Text="报告 1.PDF";
            list.SelectAll();
            filter.Text="报告 1";
            Require(list.Items.Count==6 && list.SelectedItems.Count==0,"A broader search must also clear the existing selection.");
            list.SelectAll();
            list.SelectedItems.Remove(list.Items[0]);
            remote.UpdateLayout();
            Require(((TextBlock)remote.FindName("WidgetPeer")).Text=="发送给 实验室电脑","Missing peer in the widget.");
            if (output is not null) await SaveWindow(remote,Path.Combine(output,"widget-selected.png"));
            Press(remote,"发送所选");
            await Until(()=>sent is not null);
            Require(sent is { Length:5 } && sent.All(s=>s.Relative.StartsWith("报告 1") && s.Relative!="报告 1.pdf") &&
                files.Browse("").Count==16,"The remote widget should send only checked matches without duplicating workspace files.");
            Require(((TextBlock)remote.FindName("NoticeText")).IsVisible && ((TextBlock)remote.FindName("SelectionCount")).Text=="已选 5 项",
                "Transfer feedback should coexist with the selection.");
            if (output is not null) await SaveWindow(remote,Path.Combine(output,"widget-sent.png"));
            Press(remote,"清除选择");
            Require(list.SelectedItems.Count==0 && list.Items.Count==6,"Clearing widget selection should preserve the filter.");
        }
        finally { remote.Close(); }
        Console.WriteLine("PASS widget search, clear, offline safeguards and selective remote batch send");

        async Task Until(Func<bool> condition)
        {
            do
            {
                await Task.Delay(20,limit.Token);
                await Dispatcher.Yield(DispatcherPriority.Background);
                main.UpdateLayout();
            } while (!condition());
        }
    }
}
