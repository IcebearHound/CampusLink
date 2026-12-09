using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

/// <summary>A file browser bound to one directory; navigation never follows the selected device group.</summary>
internal sealed class WorkspaceBrowser : StackPanel
{
    private readonly int pageSize;
    private readonly MainWindow main;
    private readonly WorkspaceFiles files;
    private readonly Func<Func<IReadOnlyList<Source>,Task>?>? captureSend;
    private readonly string sendHint;
    private readonly List<Button> sendButtons=[];
    private readonly StackPanel rows=new();
    private readonly TextBlock location=new() { Text="根目录",VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis,Focusable=true };
    private readonly TextBlock message=Label("正在读取文件…");
    private readonly Button parent, more;
    private string folder="";
    private int limit,navigation;
    private bool canSend, reading, pending;
    private IReadOnlyList<WorkspaceEntry>? entries;

    internal WorkspaceBrowser(MainWindow main,WorkspaceFiles files,Func<Func<IReadOnlyList<Source>,Task>?>? captureSend=null,int pageSize=12,string sendHint="发送到组内设备")
    {
        this.main=main; this.files=files; this.captureSend=captureSend; this.sendHint=sendHint;
        limit=this.pageSize=pageSize;
        var path=new DockPanel { Margin=new(0,2,0,5) };
        parent=Button("上一级","rollback",()=>Navigate(folder.Contains('/') ? folder[..folder.LastIndexOf('/')] : ""));
        parent.Padding=new(6,2,6,2);
        parent.MinHeight=28;
        parent.Visibility=Visibility.Collapsed;
        DockPanel.SetDock(parent,Dock.Left);
        var refresh=Button(null,"refresh",Refresh);
        refresh.ToolTip="刷新文件";
        AutomationProperties.SetName(refresh,"刷新文件");
        refresh.Width=30;
        refresh.Padding=new(4,2,4,2);
        refresh.MinHeight=28;
        DockPanel.SetDock(refresh,Dock.Right);
        path.Children.Add(parent);
        path.Children.Add(refresh);
        path.Children.Add(location);
        Children.Add(path);
        Children.Add(message);
        Children.Add(rows);
        more=Button("显示更多","chevron",()=>{
            var previous=rows.Children.Count;
            limit+=pageSize;
            Append();
            if (previous<rows.Children.Count)
                ((FrameworkElement)rows.Children[previous]).MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        });
        more.HorizontalAlignment=HorizontalAlignment.Left;
        more.Visibility=Visibility.Collapsed;
        Children.Add(more);
        IsVisibleChanged+=(_,_)=>Refresh();
    }

    internal void CanSend(bool enabled)
    {
        if (canSend==enabled) return;
        canSend=enabled;
        foreach (var button in sendButtons) button.IsEnabled=enabled;
    }

    private void Navigate(string path)
    {
        folder=path; navigation++; limit=pageSize;
        location.Text=path.Length==0 ? "根目录" : path.Replace("/", " / ");
        location.ToolTip=location.Text;
        parent.Visibility=path.Length==0 ? Visibility.Collapsed : Visibility.Visible;
        location.Focus();
        Reset("正在读取文件…");
        Refresh();
    }

    internal async void Refresh()
    {
        if (!IsVisible) return;
        pending=true;
        if (reading) return;
        reading=true;
        try
        {
            while (pending && IsVisible)
            {
                pending=false;
                var at=folder;
                var version=navigation;
                IReadOnlyList<WorkspaceEntry> next;
                try { next=await Task.Run(()=>files.Browse(at)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (version==navigation && IsVisible)
                        Reset(ex is DirectoryNotFoundException && at.Length>0 ? "文件夹已移动或删除，请返回上一级。" : "无法读取文件夹，请检查访问权限。");
                    continue;
                }
                if (version!=navigation || !IsVisible || entries?.SequenceEqual(next)==true) continue;
                Reset(at.Length==0 ? "暂无文件，可拖入文件或文件夹。" : "此文件夹为空。");
                entries=next;
                message.Visibility=entries.Count==0 ? Visibility.Visible : Visibility.Collapsed;
                Append();
            }
        }
        finally { reading=false; }
    }

    private void Reset(string text)
    {
        entries=null; rows.Children.Clear(); sendButtons.Clear();
        message.Text=text; message.Visibility=Visibility.Visible;
        more.Visibility=Visibility.Collapsed;
    }

    private void Append()
    {
        if (entries is null) return;
        for (int i=rows.Children.Count; i<Math.Min(limit,entries.Count); i++) rows.Children.Add(Row(entries[i]));
        more.Visibility=entries.Count>limit ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement Row(WorkspaceEntry entry)
    {
        var row=new DockPanel { Margin=new(0,1,0,1) };
        if (entry.Size is not long size)
        {
            var folderButton=Button(entry.Name,"folder",()=>Navigate(entry.Relative));
            folderButton.HorizontalContentAlignment=HorizontalAlignment.Left;
            folderButton.Content=new TextBlock { Text=entry.Name,TextTrimming=TextTrimming.CharacterEllipsis };
            folderButton.ToolTip=entry.Name;
            row.Children.Add(folderButton);
            return row;
        }
        var button=Button(null,"transfer",async ()=>{ if (captureSend?.Invoke() is { } send) await UseFile(entry,send); });
        AutomationProperties.SetName(button,"发送 "+entry.Name);
        button.ToolTip=sendHint;
        button.Width=34; button.Padding=new(5);
        button.IsEnabled=canSend;
        DockPanel.SetDock(button,Dock.Right);
        if (captureSend is not null) { row.Children.Add(button); sendButtons.Add(button); }
        var file=Button(entry.Name,"file",async ()=>await UseFile(entry));
        file.HorizontalContentAlignment=HorizontalAlignment.Left;
        file.Content=new TextBlock { Text=entry.Name,TextTrimming=TextTrimming.CharacterEllipsis };
        file.ToolTip=entry.Name+" · "+FileSize.Format(size)+" · 点击在资源管理器中定位";
        row.Children.Add(file);
        return row;
    }

    private async Task UseFile(WorkspaceEntry entry,Func<IReadOnlyList<Source>,Task>? send=null)
    {
        try
        {
            var file=await Task.Run(()=>files.BrowseFile(entry.Relative));
            if (send is not null) await send([file]);
            else main.Locate(file.Local);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { main.ToastMessage("文件无法访问或已移动。"); Refresh(); }
    }

    private static TextBlock Label(string text)
    {
        var label=new TextBlock { Text=text,TextWrapping=TextWrapping.Wrap,Margin=new(3,5,3,6) };
        label.SetResourceReference(StyleProperty,"Low");
        return label;
    }

    private static Button Button(string? label,string? icon,Action click)
    {
        var button=new Button { Content=label,Padding=new(6,4,6,4),MinHeight=30 };
        if (icon is not null) Glyph.SetIcon(button,icon);
        button.SetResourceReference(StyleProperty,"Quiet");
        button.Click+=(_,_)=>click();
        return button;
    }
}
