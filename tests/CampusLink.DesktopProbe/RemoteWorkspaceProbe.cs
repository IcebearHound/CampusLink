using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CampusLink.App;
using CampusLink.Core;

internal static partial class Program
{
    private static void CheckWorkspacePages()
    {
        var first=new RemoteDesktop.WorkspaceRequest("资料");
        if (!first.Encode().SequenceEqual(Encoding.UTF8.GetBytes("资料")) ||
            RemoteDesktop.WorkspaceRequest.Decode([])!=new RemoteDesktop.WorkspaceRequest("") ||
            RemoteDesktop.WorkspaceRequest.Decode([0xff]) is not null ||
            RemoteDesktop.WorkspaceRequest.Decode(new byte[4097]) is not null)
            throw new IOException("The first request must be compatible with the original UTF-8 path format.");
        foreach (string invalid in new[]{"..","../其他","\0","\0..","资料\0子/文件","资料\0a\0b","\0"+new string('b',256)})
            if (RemoteDesktop.WorkspaceRequest.Decode(Encoding.UTF8.GetBytes(invalid)) is not null)
                throw new IOException("An invalid folder or continuation was accepted.");
        var root=Directory.CreateTempSubdirectory("campuslink-list-");
        try
        {
            var files=new WorkspaceFiles(root.FullName);
            var directory=root.CreateSubdirectory("资料");
            var secret=directory.CreateSubdirectory("隐藏");
            secret.Attributes|=FileAttributes.Hidden;
            File.WriteAllText(Path.Combine(secret.FullName,"隐藏.txt"),"");
            for (int i=0;i<97;i++)
                File.WriteAllText(Path.Combine(directory.FullName,$"{i}-{new string('长',200)}.txt"),"");
            var cursor=first;
            var received=new List<string>();
            RemoteDesktop.RemoteListing Load(RemoteDesktop.WorkspaceRequest request)
            {
                if (RemoteDesktop.WorkspaceRequest.Decode(request.Encode())!=request)
                    throw new IOException("A valid workspace continuation did not round-trip.");
                byte[] packet=RemoteDesktop.WorkspacePage(files,request);
                if (packet.Length+DesktopProtocol.HeaderSize>DesktopTransport.MessageLimit)
                    throw new IOException("A large directory listing exceeded the transport budget.");
                return JsonSerializer.Deserialize<RemoteDesktop.RemoteListing>(packet)!;
            }
            int pages=0;
            while (true)
            {
                var page=Load(cursor);
                if (page.Folder!="资料" || page.After!=cursor.After || page.Error is not null ||
                    page.Entries.Length is 0 or >45 || ++pages>97)
                    throw new IOException("A nonempty workspace failed to paginate.");
                received.AddRange(page.Entries.Select(e=>e.Name));
                if (!page.More) break;
                cursor=new("资料",received[^1]);
            }
            if (received.Count!=97 || pages<4 || !received.SequenceEqual(files.Browse("资料").Select(e=>e.Name)) ||
                Load(new("资料/隐藏")) is not { Error:not null, Entries.Length:0 })
                throw new IOException("Paging skipped files, exposed a hidden folder, or changed the order.");
            File.Delete(Path.Combine(directory.FullName,cursor.After));
            if (Load(cursor) is not { Error:not null, Entries.Length:0, More:false })
                throw new IOException("A removed continuation must require a fresh listing.");
        }
        finally { root.Delete(true); }
    }

    private static void CheckWorkspacePane(DesktopViewer viewer,FrameworkElement root,
        Func<RemoteDesktop.WorkspaceRequest?> viewed,Func<string?> pulled)
    {
        viewer.ReceiveWorkspace(new("",[new("项目资料",null),new("说明.txt",256)],true,null));
        root.UpdateLayout();
        var list=Elements<ListBox>(root).Single();
        var search=Elements<TextBox>(root).Single(t=>AutomationProperties.GetName(t)=="搜索目标文件");
        var take=Elements<Button>(root).Single(b=>Equals(b.Content,"接收"));
        var more=Elements<Button>(root).Single(b=>Equals(b.Content,"加载更多"));
        Button Named(string name) => Elements<Button>(root).Single(b=>AutomationProperties.GetName(b)==name);
        void Click(Button button)
        {
            if (!button.IsEnabled || button.Visibility!=Visibility.Visible)
                throw new IOException("Missing remote workspace action: "+button.Content);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            root.UpdateLayout();
        }
        if (more.Visibility!=Visibility.Collapsed || !Elements<TextBlock>(root).Any(t=>t.Text.Contains("仅前 2 项")))
            throw new IOException("A legacy target must explain its limit without offering unsupported paging.");
        list.SelectedIndex=0;
        Click(take);
        if (viewed() is not { Folder:"项目资料", After:"" } || take.IsEnabled)
            throw new IOException("Opening a folder did not reset the previous selection.");
        viewer.ReceiveWorkspace(new("",[new("错误.txt",10)],false,null));
        if (list.Items.Count!=0) throw new IOException("A delayed page replaced a different directory.");
        viewer.ReceiveWorkspace(new("项目资料",[new("提纲.txt",42),new("数据.csv",9)],true,null,""));
        list.SelectedIndex=0;
        search.Text="TXT";
        if (take.IsEnabled || list.SelectedIndex!=-1 || list.Items.Count!=1)
            throw new IOException("Local filtering must clear the old selection.");
        Click(more);
        if (viewed() is not { Folder:"项目资料", After:"数据.csv" } || more.IsEnabled)
            throw new IOException("Paging used the filtered subset instead of the last loaded file.");
        viewer.ReceiveWorkspace(new("项目资料",[new("过期.txt",20)],false,null,""));
        if (list.Items.Count!=1) throw new IOException("A delayed first page replaced a pending continuation.");
        viewer.ReceiveWorkspace(new("项目资料",[new("说明.txt",256),new("预算.csv",1)],false,null,"数据.csv"));
        if (list.Items.Count!=2 || more.Visibility!=Visibility.Collapsed)
            throw new IOException("Appended files did not respect the active filter.");
        list.SelectedIndex=1;
        Click(take);
        if (pulled()!="项目资料/说明.txt" || take.IsEnabled)
            throw new IOException("Taking a file did not use the exact selection, or allowed a duplicate click.");
        Click(Named("上一级"));
        if (viewed() is not { Folder:"", After:"" } || search.Text.Length!=0)
            throw new IOException("Parent navigation retained a stale query or page token.");
        viewer.ReceiveWorkspace(new("",[new("目录",null)],true,null,""));
        Click(more);
        viewer.ReceiveWorkspace(new("",[],false,"目录已更改","目录"));
        if (list.Items.Count!=1 || more.Visibility!=Visibility.Collapsed || !Named("刷新目标文件").IsEnabled)
            throw new IOException("A changed folder must retain loaded items with a working refresh action.");
        Click(Named("刷新目标文件"));
        viewer.ReceiveWorkspace(new("",[new("项目资料",null),new("课程讲义",null),new("说明.txt",256),
            new("校园导览 · 春季开放日活动手册.pdf",7_150_124),new("实验数据.csv",89_123)],true,null,""));
        list.SelectedIndex=3;
        root.UpdateLayout();
    }
}
