using System.Windows.Automation;
using System.Windows.Media;
using CampusLink.UI;

namespace CampusLink.App;

internal static class FileGlyph
{
    internal static string For(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".heic" or ".bmp" or ".svg" => "photo",
        ".zip" or ".7z" or ".rar" or ".gz" or ".tar" or ".xz" => "archive",
        ".mp4" or ".mov" or ".avi" or ".mkv" or ".webm" => "video",
        ".doc" or ".docx" or ".pdf" or ".txt" or ".md" or ".ppt" or ".pptx" or ".rtf" => "doc",
        ".xls" or ".xlsx" or ".csv" => "chart",
        _ => "file"
    };
}

/// <summary>A file browser bound to one directory; navigation never follows the selected device group.</summary>
internal sealed class WorkspaceBrowser : StackPanel
{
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
    private readonly TextBlock dropHint=Label("");
    private readonly Border notice=new() { CornerRadius=new(9), Padding=new(9,12,9,12),Margin=new(0,2,0,0) };
    private readonly Button? pick;
    private readonly Glyph noticeIcon=new() { Kind="clock",Width=18,Height=18,Margin=new(0,0,8,0) };
    private readonly DockPanel tools=new() { Margin=new(0,0,0,5),Visibility=Visibility.Collapsed };
    private readonly DockPanel batch=new() { Margin=new(0,0,0,5),Visibility=Visibility.Collapsed };
    private readonly HashSet<WorkspaceEntry> selected=[];
    private readonly Dictionary<WorkspaceEntry,CheckBox> checks=[];
    private readonly SearchField search;
    private readonly Button parent, more, sort, multi, all, send, copy, remove, removed;
    private string folder="", sendHint="先连接设备，再发送文件";
    private object? currentGroup;
    private int limit,navigation;
    private bool canSend, reading, pending, bySize, selecting, preparing;
    private IReadOnlyList<WorkspaceEntry>? entries;
    private WorkspaceEntry[] matches=[];
    private WorkspaceEntry? reveal;
    private bool shortView;
    private int fileCount;

    internal WorkspaceBrowser(MainWindow main,WorkspaceFiles files,Func<Func<IReadOnlyList<Source>,Task>?> captureSend,
        int pageSize=12,bool compact=false,Func<Task>? pickFiles=null)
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
        copy=Action(compact ? null : "复制","copy","复制所选文件",()=>Copy(matches.Where(selected.Contains).ToArray()));
        copy.ToolTip="复制到本机剪贴板，不发送 · Ctrl+C";
        AutomationProperties.SetAcceleratorKey(copy,"Ctrl+C");
        DockPanel.SetDock(remove,Dock.Right);
        DockPanel.SetDock(send,Dock.Right);
        DockPanel.SetDock(copy,Dock.Right);
        batch.Children.Add(remove);
        batch.Children.Add(send);
        batch.Children.Add(copy);
        batch.Children.Add(all);
        Children.Add(batch);

        var empty=new DockPanel { HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Center };
        notice.SetResourceReference(BackgroundProperty,compact ? "Panel" : "Inset");
        noticeIcon.SetResourceReference(Control.ForegroundProperty,"Accent");
        empty.Children.Add(noticeIcon);
        message.TextWrapping=TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(message,AutomationLiveSetting.Polite);
        message.FontSize=compact ? 13 : 14;
        message.FontWeight=FontWeights.SemiBold;
        message.SetResourceReference(TextBlock.ForegroundProperty,"Ink");
        dropHint.Margin=new(0,3,0,0);
        dropHint.TextWrapping=TextWrapping.Wrap;
        dropHint.Visibility=Visibility.Collapsed;
        empty.Children.Add(new StackPanel { Children={message,dropHint} });
        if (pickFiles is not null)
        {
            pick=new Button { Visibility=Visibility.Collapsed, Padding=new(0),Background=Brushes.Transparent,BorderBrush=Brushes.Transparent };
            AutomationProperties.SetName(pick,compact ? "选择文件添加到组工作区" : "选择文件存到本机");
            pick.Click+=async (_,_)=>await pickFiles();
            notice.Child=new Grid { Children={empty,pick} };
        }
        else notice.Child=empty;
        Children.Add(notice);
        Children.Add(rows);
        more=Action("显示更多","chevron","显示更多",()=>
        {
            int previous=rows.Children.Count;
            limit+=pageSize;
            Append();
            if (previous<rows.Children.Count) FocusEntry(previous);
        });
        more.HorizontalAlignment=HorizontalAlignment.Center;
        more.Visibility=Visibility.Collapsed;
        Children.Add(more);
        IsVisibleChanged+=(_,_)=>Refresh();
        KeyDown+=(_,e)=>
        {
            if (e.Key==Key.Escape && selecting) SetSelecting(false);
            else if (e.Key==Key.System && e.SystemKey==Key.Up && Keyboard.Modifiers==ModifierKeys.Alt && folder.Length>0) GoUp();
            else if (e.Key==Key.Enter && search.IsKeyboardFocusWithin && Keyboard.Modifiers==ModifierKeys.None && rows.Children.Count>0)
                FocusEntry(0);
            else if (e.Key==Key.A && Keyboard.Modifiers==ModifierKeys.Control && !search.IsKeyboardFocusWithin && fileCount>0)
            {
                if (!selecting) SetSelecting(true);
                if (selected.Count!=fileCount) ToggleAll();
                all.Focus();
            }
            else if (e.Key==Key.C && Keyboard.Modifiers==ModifierKeys.Control && selecting && copy.IsEnabled &&
                !search.IsKeyboardFocusWithin && !e.IsRepeat)
                Copy(matches.Where(selected.Contains).ToArray());
            else if (e.Key==Key.Enter && Keyboard.Modifiers==ModifierKeys.Control && selecting && send.IsEnabled && !e.IsRepeat)
                Send(matches.Where(selected.Contains).ToArray());
            else if (e.Key==Key.Delete && selecting && remove.IsEnabled && !search.IsKeyboardFocusWithin && !e.IsRepeat)
                RemoveSelected();
            else return;
            e.Handled=true;
        };
    }

    private void FocusEntry(int index)
    {
        // A row's send action is placed first for right docking. Keyboard navigation
        // must focus the filename, so pressing Enter again can never send it by mistake.
        var row=rows.Children[index];
        (row is DockPanel file ? file.Children[file.Children.Count-1] : row).Focus();
    }

    internal void ShowRoot()
    {
        if (folder.Length>0) Navigate("");
        else search.Clear();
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
        UpdateDropHint();
        UpdateActions();
    }

    private void GoUp()=>Navigate(folder.Contains('/') ? folder[..folder.LastIndexOf('/')] : "");

    internal void ShowFile(WorkspaceEntry entry)
    {
        main.ShowFiles();
        if (!IsVisible) { main.ToastMessage("这个工作区已移除，请重新搜索。"); return; }
        var slash=entry.Relative.LastIndexOf('/');
        Navigate(slash<0 ? "" : entry.Relative[..slash],entry);
    }

    private void Navigate(string path,WorkspaceEntry? target=null)
    {
        reveal=target;
        folder=path; navigation++; limit=pageSize;
        location.Text=path.Length==0 ? "根目录" : path.Replace("/", " / ");
        location.ToolTip=location.Text;
        parent.Visibility=path.Length==0 ? Visibility.Collapsed : Visibility.Visible;
        location.Focus();
        Reset("正在读取文件…","clock");
        search.Query=target?.Name ?? "";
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
                    {
                        reveal=null;
                        Reset(ex is DirectoryNotFoundException && at.Length>0 ? "文件夹已移动或删除，请返回上一级。" : "无法读取文件夹，请检查访问权限。","alert");
                    }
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
                if (reveal is { } target)
                {
                    reveal=null;
                    if (matches.Length>0 && matches[0].Relative==target.Relative && matches[0].Size.HasValue)
                        main.RevealRow((FrameworkElement)rows.Children[0],contextAbove:.68);
                    else main.ToastMessage("文件已移动或删除，请重新搜索。");
                }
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
        UpdateDropHint();
        notice.Visibility=Visibility.Visible;
    }

    internal void CompactDropZone(bool value)
    {
        if (shortView==value) return;
        shortView=value;
        UpdateDropHint();
    }

    private void UpdateDropHint()
    {
        bool drop=noticeIcon.Kind=="upload" && folder.Length==0;
        if (pick is not null)
        {
            pick.Visibility=drop ? Visibility.Visible : Visibility.Collapsed;
            notice.Padding=drop ? new(0) : new(9,12,9,12);
            if (drop) message.Text=compact ? "点击选取或拖入文件" : "点击选取，或拖入文件和文件夹";
        }
        notice.MinHeight=!drop ? 0 : compact ? 64 : shortView ? 68 : 92;
        noticeIcon.Width=noticeIcon.Height=drop && !compact ? 26 : 18;
        dropHint.Visibility=drop ? Visibility.Visible : Visibility.Collapsed;
        dropHint.Text=compact ? canSend ? "添加后发起共享" : "暂存本组，稍后手动发送" : "也可按 Ctrl+V 粘贴，仅保存在本机";
        dropHint.FontSize=compact ? 12 : 13;
    }

    private void ApplyFilter()
    {
        if (entries is null) return;
        ClearRows();
        string query=search.Query;
        var filtered=entries.Where(e=>e.Name.Contains(query,StringComparison.CurrentCultureIgnoreCase));
        // Browse already returns directories first and natural name order, including for equal sizes.
        if (bySize) filtered=filtered.OrderBy(e=>e.Size.HasValue).ThenByDescending(e=>e.Size);
        if (query.Length>0) filtered=filtered.OrderByDescending(e=>e.Name.Equals(query,StringComparison.CurrentCultureIgnoreCase));
        matches=filtered.ToArray();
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
        var file=Action(entry.Name,FileGlyph.For(entry.Name),selecting ? "勾选 "+entry.Name : "定位 "+entry.Name,()=>
        {
            if (selecting) Toggle(entry);
            else Locate(entry);
        });
        file.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        if (!compact) file.MinHeight=36;
        file.Content=caption;
        file.ToolTip=entry.Name+" · "+length+(selecting ? "" : " · 在资源管理器中定位");
        if (!selecting)
        {
            var menu=new ContextMenu();
            var reveal=new MenuItem { Header="在资源管理器中显示",Icon=new Glyph { Kind="folder" } };
            var copyFile=new MenuItem { Header="复制文件",InputGestureText="Ctrl+C",Icon=new Glyph { Kind="copy" } };
            var copyPath=new MenuItem { Header="复制路径",Icon=new Glyph { Kind="link" } };
            reveal.Click+=(_,_)=>Locate(entry);
            copyFile.Click+=(_,_)=>Copy([entry]);
            copyPath.Click+=(_,_)=>Locate(entry,copyPath:true);
            file.KeyDown+=(_,e)=>
            {
                if (e.Key!=Key.C || Keyboard.Modifiers!=ModifierKeys.Control || e.IsRepeat) return;
                e.Handled=true;
                Copy([entry]);
            };
            menu.Items.Add(reveal);
            menu.Items.Add(copyFile);
            menu.Items.Add(copyPath);
            file.ContextMenu=menu;
        }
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
        copy.IsEnabled=n>0 && !preparing;
        send.ToolTip=canSend ? $"将 {n} 个文件"+sendHint+" · Ctrl+Enter" : sendHint;
        remove.IsEnabled=n>0 && !preparing;
    }

    private async void Locate(WorkspaceEntry entry,bool copyPath=false)
    {
        try
        {
            var file=await Task.Run(()=>files.BrowseFile(entry.Relative));
            if (copyPath) main.CopyPrivate(file.Local,"已复制文件路径。");
            else main.Locate(file.Local);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { main.ToastMessage("文件无法访问或已移动。"); Refresh(); }
    }

    private Task<Source[]> ResolveBatch(WorkspaceEntry[] batchFiles) => Task.Run(()=>batchFiles.Select(entry=>
    {
        var source=files.BrowseFile(entry.Relative);
        if (new FileInfo(source.Local).Length!=entry.Size) throw new IOException();
        return source;
    }).ToArray());

    internal async Task<DataObject> PrepareLocalCopy(WorkspaceEntry[] batchFiles)
    {
        var sources=await ResolveBatch(batchFiles);
        return ClipboardBridge.FileCopy(sources.Select(source=>source.Local).ToArray());
    }

    private async void Copy(WorkspaceEntry[] batchFiles)
    {
        if (preparing || batchFiles.Length==0) return;
        preparing=true;
        UpdateActions();
        try
        {
            var data=await PrepareLocalCopy(batchFiles);
            main.WritePrivateClipboard(data,$"已复制 {batchFiles.Length} 个文件。到目标文件夹按 Ctrl+V 粘贴。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { main.ToastMessage("所选文件已变化或无法访问，未复制。"); Refresh(); }
        finally { preparing=false; UpdateActions(); }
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
            var sources=await ResolveBatch(batchFiles);
            await target(sources);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { main.ToastMessage("所选文件已变化或无法访问，请刷新后重试。"); Refresh(); }
        finally { preparing=false; UpdateActions(); }
    }

    private async void RemoveSelected()
    {
        var items=matches.Where(selected.Contains).ToArray();
        if (items.Length==0) return;
        if (!main.CanRemoveWorkspaceItems) { main.ToastMessage("请先完成或取消正在进行的文件操作。"); return; }
        if (!WorkspaceRemoval.Confirm(main,"移出本机工作区？",items)) return;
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
