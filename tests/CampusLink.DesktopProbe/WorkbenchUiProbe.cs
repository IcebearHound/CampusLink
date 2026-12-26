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
        Press(main,"按大小排序");
        main.UpdateLayout();
        Require(Rows(local,"定位 ").First()=="定位 报告 15.pdf","Largest-file-first order was not applied.");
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
        input.Text="不存在的文件";
        main.UpdateLayout();
        Require(FindButton(main,"移除所选文件") is { IsEnabled:false } && !Rows(local,"勾选 ").Any(),
            "Changing the query must clear the previous selection, including any paginated files.");
        input.Text="报告 15";
        main.UpdateLayout();
        Press(main,"全选匹配的文件");
        var pending=main.Dispatcher.InvokeAsync(()=>Press(main,"移除所选文件"));
        var confirm=await WaitWindow("移出本机工作区？",limit.Token);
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
