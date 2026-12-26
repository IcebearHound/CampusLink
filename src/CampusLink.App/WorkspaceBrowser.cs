using System.Globalization;
using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

/// <summary>A file browser bound to one directory; navigation never follows the selected device group.</summary>
internal sealed class WorkspaceBrowser : StackPanel
{
    private static readonly StringComparer Names=StringComparer.Create(CultureInfo.CurrentCulture,
        CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
    private readonly int pageSize;
    private readonly MainWindow main;
    private readonly WorkspaceFiles files;
    private readonly Func<Func<IReadOnlyList<Source>,Task>?> captureSend;
    private readonly bool compact;
    private readonly List<Button> sendButtons=[];
    private readonly StackPanel rows=new();
    private readonly TextBlock location=new() { Text="根目录",VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis,Focusable=true };
    private readonly TextBlock count=Label("");
    private readonly TextBlock message=Label("正在读取文件…");
    private readonly Border notice=new() { CornerRadius=new(9), Padding=new(9,12,9,12),Margin=new(0,2,0,0) };
    private readonly Glyph noticeIcon=new() { Kind="clock",Width=18,Height=18,Margin=new(0,0,8,0) };
    private readonly DockPanel tools=new() { Margin=new(0,0,0,5),Visibility=Visibility.Collapsed };
    private readonly DockPanel batch=new() { Margin=new(0,0,0,5),Visibility=Visibility.Collapsed };
    private readonly HashSet<WorkspaceEntry> selected=[];
    private readonly Dictionary<WorkspaceEntry,CheckBox> checks=[];
    private readonly SearchField search;
    private readonly Button parent, more, sort, multi, all, send, remove, removed;
    private string folder="", sendHint="先连接设备，再发送文件";
    private object? currentGroup;
    private int limit,navigation;
    private bool canSend, reading, pending, bySize, selecting, preparing;
    private IReadOnlyList<WorkspaceEntry>? entries;
    private WorkspaceEntry[] matches=[];
    private int fileCount;

    internal WorkspaceBrowser(MainWindow main,WorkspaceFiles files,Func<Func<IReadOnlyList<Source>,Task>?> captureSend,
        int pageSize=12,bool compact=false)
    {
        this.main=main;
        this.files=files;
        this.captureSend=captureSend;
        this.compact=compact;
        limit=this.pageSize=pageSize;
        var path=new DockPanel { Margin=new(0,2,0,5) };
        parent=Action(compact ? null : "上一级","rollback","上一级",GoUp);
        parent.Visibility=Visibility.Collapsed;
        path.Children.Add(parent);
        var refresh=Action(null,"refresh","刷新文件",Refresh);
        DockPanel.SetDock(refresh,Dock.Right);
        path.Children.Add(refresh);
        removed=Action(compact ? null : "已移除文件","trash","打开已移除文件",()=>main.OpenRemovedWorkspaceFolder(files));
        removed.Visibility=Visibility.Collapsed;
        DockPanel.SetDock(removed,Dock.Right);
        path.Children.Add(removed);
        count.Margin=new(5,0,5,0);
        DockPanel.SetDock(count,Dock.Right);
        path.Children.Add(count);
        path.Children.Add(location);
        Children.Add(path);

        multi=Action(compact ? null : "多选","select","多选文件",()=>SetSelecting(!selecting));
        sort=Action(compact ? null : "按名称","sort","按大小排序",()=>
        {
            bySize=!bySize;
            sort!.Content=compact ? null : bySize ? "按大小" : "按名称";
            SetActionName(sort,bySize ? "按名称排序" : "按大小排序");
            sort.SetResourceReference(Control.ForegroundProperty,bySize ? "Accent" : "Soft");
            ApplyFilter();
        });
        DockPanel.SetDock(multi,Dock.Right);
        DockPanel.SetDock(sort,Dock.Right);
        tools.Children.Add(multi);
        tools.Children.Add(sort);
        search=new(compact ? "搜索组内文件" : "搜索本机文件",compact ? "搜索文件" : "搜索当前目录 · Ctrl+F");
        search.Changed+=()=>
        {
            selected.Clear();
            limit=pageSize;
            ApplyFilter();
        };
        tools.Children.Add(search);
        Children.Add(tools);

        all=Action("全选","select","全选匹配的文件",ToggleAll);
        remove=Action(compact ? null : "移除","trash","移除所选文件",RemoveSelected);
        remove.SetResourceReference(StyleProperty,"Caution");
        send=Action(compact ? null : "发送","send","发送所选文件",()=>Send(selected.ToArray()));
        send.SetResourceReference(StyleProperty,"Primary");
        ToolTipService.SetShowOnDisabled(send,true);
        DockPanel.SetDock(remove,Dock.Right);
        DockPanel.SetDock(send,Dock.Right);
        batch.Children.Add(remove);
        batch.Children.Add(send);
        batch.Children.Add(all);
        Children.Add(batch);

        var empty=new DockPanel { HorizontalAlignment=HorizontalAlignment.Center };
        notice.SetResourceReference(BackgroundProperty,compact ? "Panel" : "Inset");
        noticeIcon.SetResourceReference(Control.ForegroundProperty,"Accent");
        empty.Children.Add(noticeIcon);
        message.TextWrapping=TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(message,AutomationLiveSetting.Polite);
        empty.Children.Add(message);
        notice.Child=empty;
        Children.Add(notice);
        Children.Add(rows);
        more=Action("显示更多","chevron","显示更多",()=>
        {
            int previous=rows.Children.Count;
            limit+=pageSize;
            Append();
            if (previous<rows.Children.Count)
                ((FrameworkElement)rows.Children[previous]).MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        });
        more.HorizontalAlignment=HorizontalAlignment.Center;
        more.Visibility=Visibility.Collapsed;
        Children.Add(more);
        IsVisibleChanged+=(_,_)=>Refresh();
        KeyDown+=(_,e)=>
        {
            if (e.Key==Key.Escape && selecting) SetSelecting(false);
            else if (e.Key==Key.System && e.SystemKey==Key.Up && Keyboard.Modifiers==ModifierKeys.Alt && folder.Length>0) GoUp();
            else return;
            e.Handled=true;
        };
    }

    internal bool FocusSearch()
    {
        if (tools.Visibility!=Visibility.Visible) return false;
        search.FocusSearch();
        return true;
    }

    internal void CanSend(bool enabled,string? group=null,object? target=null)
    {
        if (!ReferenceEquals(currentGroup,target))
        {
            currentGroup=target;
            if (selecting) SetSelecting(false);
        }
        string hint=!enabled ? "先连接设备，再发送文件" : group is null ? "发送到组内设备" : $"发送到「{group}」";
        if (canSend==enabled && sendHint==hint) return;
        canSend=enabled;
        sendHint=hint;
        UpdateActions();
    }

    private void GoUp()=>Navigate(folder.Contains('/') ? folder[..folder.LastIndexOf('/')] : "");

    private void Navigate(string path)
    {
        folder=path; navigation++; limit=pageSize;
        location.Text=path.Length==0 ? "根目录" : path.Replace("/", " / ");
        location.ToolTip=location.Text;
        parent.Visibility=path.Length==0 ? Visibility.Collapsed : Visibility.Visible;
        location.Focus();
        Reset("正在读取文件…","clock");
        search.Clear();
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
                        Reset(ex is DirectoryNotFoundException && at.Length>0 ? "文件夹已移动或删除，请返回上一级。" : "无法读取文件夹，请检查访问权限。","alert");
                    continue;
                }
                if (version!=navigation || !IsVisible) continue;
                removed.Visibility=Directory.Exists(files.RemovedRoot) ? Visibility.Visible : Visibility.Collapsed;
                if (entries?.SequenceEqual(next)==true) continue;
                if (selected.Count!=0 && !selected.IsSubsetOf(next))
                {
                    selected.Clear();
                    main.ToastMessage("所选文件发生变化，请重新选择。");
                }
                entries=next;
                if (next.Count==0) selecting=false;
                ApplyFilter();
            }
        }
        finally { reading=false; }
    }

    private void Reset(string text,string icon)
    {
        entries=null; matches=[]; selecting=false; selected.Clear();
        ClearRows();
        count.Text="";
        tools.Visibility=batch.Visibility=more.Visibility=Visibility.Collapsed;
        ShowNotice(text,icon);
    }

    private void ClearRows()
    {
        rows.Children.Clear();
        sendButtons.Clear();
        checks.Clear();
    }

    private void ShowNotice(string text,string icon)
    {
        message.Text=text;
        noticeIcon.Kind=icon;
        notice.Visibility=Visibility.Visible;
    }

    private void ApplyFilter()
    {
        if (entries is null) return;
        ClearRows();
        string query=search.Query;
        var filtered=entries.Where(e=>e.Name.Contains(query,StringComparison.CurrentCultureIgnoreCase));
        matches=filtered.OrderBy(e=>e.Size.HasValue).ThenByDescending(e=>bySize ? e.Size : null).ThenBy(e=>e.Name,Names).ToArray();
        fileCount=matches.Count(e=>e.Size.HasValue);
        tools.Visibility=entries.Count>0 || query.Length>0 ? Visibility.Visible : Visibility.Collapsed;
        count.Text=entries.Count==0 ? "" : query.Length>0 ? $"{matches.Length} / {entries.Count} 项" : $"{entries.Count} 项";
        if (matches.Length>0) notice.Visibility=Visibility.Collapsed;
        else if (query.Length>0) ShowNotice("没有匹配项，试试其他文件名。","search");
        else ShowNotice(folder.Length==0 ? "拖入文件或文件夹" : "此文件夹为空。","upload");

        batch.Visibility=selecting ? Visibility.Visible : Visibility.Collapsed;
        multi.IsEnabled=selecting || fileCount>0;
        multi.Content=compact ? null : selecting ? "取消" : "多选";
        Glyph.SetIcon(multi,selecting ? "close" : "select");
        SetActionName(multi,selecting ? "取消多选" : "多选文件");
        Append();
        UpdateActions();
    }

    private void Append()
    {
        for (int i=rows.Children.Count;i<Math.Min(limit,matches.Length);i++) rows.Children.Add(Row(matches[i]));
        more.Visibility=matches.Length>limit ? Visibility.Visible : Visibility.Collapsed;
        more.Content=$"显示更多 · 还有 {Math.Max(0,matches.Length-limit)} 项";
    }

    private FrameworkElement Row(WorkspaceEntry entry)
    {
        if (entry.Size is not long size)
        {
            var open=Action(entry.Name,"folder","打开文件夹 "+entry.Name,()=>Navigate(entry.Relative));
            open.HorizontalContentAlignment=HorizontalAlignment.Left;
            open.SetResourceReference(Control.ForegroundProperty,"Accent");
            open.Content=FileName(entry.Name);
            return open;
        }
        var row=new DockPanel { Margin=new(0,1,0,1) };
        if (selecting)
        {
            var check=new CheckBox { IsChecked=selected.Contains(entry),Margin=new(1,0,3,0),VerticalAlignment=VerticalAlignment.Center };
            check.SetResourceReference(StyleProperty,"FileChoice");
            AutomationProperties.SetName(check,"选择 "+entry.Name);
            check.Click+=(_,_)=>Toggle(entry);
            checks[entry]=check;
            row.Children.Add(check);
        }
        else
        {
            var share=Action(null,"send","发送 "+entry.Name,()=>Send([entry]));
            share.IsEnabled=canSend && !preparing;
            share.ToolTip=sendHint;
            ToolTipService.SetShowOnDisabled(share,true);
            DockPanel.SetDock(share,Dock.Right);
            row.Children.Add(share);
            sendButtons.Add(share);
        }
        string length=FileSize.Format(size);
        var title=FileName(entry.Name);
        var bytes=Label(length);
        bytes.FontSize=12;
        var caption=new DockPanel();
        DockPanel.SetDock(bytes,compact ? Dock.Bottom : Dock.Right);
        bytes.Margin=compact ? new(0,1,0,0) : new(6,0,0,0);
        caption.Children.Add(bytes);
        caption.Children.Add(title);
        var file=Action(entry.Name,"file",selecting ? "勾选 "+entry.Name : "定位 "+entry.Name,()=>
        {
            if (selecting) Toggle(entry);
            else Locate(entry);
        });
        file.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        file.Content=caption;
        file.ToolTip=entry.Name+" · "+length+(selecting ? "" : " · 在资源管理器中定位");
        row.Children.Add(file);
        return row;
    }

    private void SetSelecting(bool value)
    {
        selecting=value;
        selected.Clear();
        ApplyFilter();
    }

    private void Toggle(WorkspaceEntry entry)
    {
        if (!selected.Add(entry)) selected.Remove(entry);
        checks[entry].IsChecked=selected.Contains(entry);
        UpdateBatch();
    }

    private void ToggleAll()
    {
        bool clear=selected.Count==fileCount;
        selected.Clear();
        if (!clear) selected.UnionWith(matches.Where(e=>e.Size.HasValue));
        foreach (var check in checks.Values) check.IsChecked=!clear;
        UpdateBatch();
    }

    private void UpdateActions()
    {
        foreach (var button in sendButtons)
        {
            button.IsEnabled=canSend && !preparing;
            button.ToolTip=sendHint;
        }
        UpdateBatch();
    }

    private void UpdateBatch()
    {
        if (!selecting) return;
        int n=selected.Count;
        all.IsEnabled=fileCount>0;
        all.Content=(n>0 && n==fileCount ? "取消全选" : "全选")+(compact ? $" · {n}" : $" · {n}/{fileCount}");
        SetActionName(all,n>0 && n==fileCount ? "清空选择" : "全选匹配的文件");
        send.IsEnabled=n>0 && canSend && !preparing;
        send.ToolTip=canSend ? $"将 {n} 个文件"+sendHint : sendHint;
        remove.IsEnabled=n>0 && !preparing;
    }

    private async void Locate(WorkspaceEntry entry)
    {
        try
        {
            var file=await Task.Run(()=>files.BrowseFile(entry.Relative));
            main.Locate(file.Local);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { main.ToastMessage("文件无法访问或已移动。"); Refresh(); }
    }

    private async void Send(WorkspaceEntry[] batchFiles)
    {
        if (preparing || batchFiles.Length==0) return;
        if (batchFiles.Length>5000) { main.ToastMessage("一次最多发送 5000 个文件，请分批选择。"); return; }
        if (captureSend() is not { } target) { main.ToastMessage("没有可接收文件的在线设备。"); return; }
        preparing=true;
        UpdateActions();
        try
        {
            // Resolve every source before sending anything, without broadening the recipient snapshot.
            var sources=await Task.Run(()=>batchFiles.Select(entry=>
            {
                var source=files.BrowseFile(entry.Relative);
                if (new FileInfo(source.Local).Length!=entry.Size) throw new IOException();
                return source;
            }).ToArray());
            await target(sources);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { main.ToastMessage("所选文件已变化或无法访问，请刷新后重试。"); Refresh(); }
        finally { preparing=false; UpdateActions(); }
    }

    private async void RemoveSelected()
    {
        var items=selected.ToArray();
        if (items.Length==0) return;
        if (!main.CanRemoveWorkspaceItems) { main.ToastMessage("请在连接和文件操作结束后移除。"); return; }
        string summary=string.Join("、",items.Take(3).Select(item=>item.Name))+(items.Length>3 ? "…" : "");
        if (!PopupWindow.Confirm(main,"移出本机工作区？",
            $"将 {items.Length} 个文件（{summary}）移到工作区旁的 {Path.GetFileName(files.RemovedRoot)} 文件夹。不会删除对方的副本。","移除","trash")) return;
        if (!selected.SetEquals(items)) { main.ToastMessage("所选文件发生变化，请重新选择。"); return; }
        SetSelecting(false);
        var result=await main.RemoveWorkspaceItemsAsync(files,items);
        if (result is not { } done) { main.ToastMessage("工作区正在处理文件，请稍后移除。"); return; }
        main.ToastMessage(done.Failed==0 ? $"已移除 {done.Removed} 个文件，可从「已移除文件」找回。" :
            $"已移除 {done.Removed} 个文件，另有 {done.Failed} 个未移除。");
    }

    private static TextBlock FileName(string name)
    {
        var label=new TextBlock { Text=name,TextTrimming=TextTrimming.CharacterEllipsis };
        label.SetResourceReference(TextBlock.ForegroundProperty,"Ink");
        return label;
    }

    private static TextBlock Label(string text)
    {
        var label=new TextBlock { Text=text,VerticalAlignment=VerticalAlignment.Center };
        label.SetResourceReference(StyleProperty,"Low");
        return label;
    }

    private static void SetActionName(Button button,string name)
    {
        button.ToolTip=name;
        AutomationProperties.SetName(button,name);
    }

    private static Button Action(string? label,string icon,string name,Action click)
    {
        var button=new Button { Content=label,Padding=new(6,4,6,4),MinHeight=31 };
        if (label is null) button.Width=32;
        SetActionName(button,name);
        Glyph.SetIcon(button,icon);
        button.SetResourceReference(StyleProperty,"Quiet");
        button.Click+=(_,_)=>click();
        return button;
    }
}
