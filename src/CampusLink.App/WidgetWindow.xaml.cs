using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Interop;
using System.Windows.Threading;
using CampusLink.UI;
using Forms = System.Windows.Forms;

namespace CampusLink.App;

public enum WidgetCorner { BottomRight, TopRight, TopLeft, BottomLeft }

public partial class WidgetWindow : Window
{
    internal sealed record RemoteTransfer(string PeerName,bool Hosting,RemoteDesktop.FileTarget Target,Func<bool> Available);

    private readonly MainWindow main;
    private readonly RemoteTransfer? transfer;
    private WorkspaceFiles Files => transfer?.Target.Workspace() ?? main.WidgetWorkspace;
    private bool CanSend => transfer?.Available() ?? main.DeviceConnected;
    private string TransferAccent => transfer?.Hosting==true ? "RemoteHostAccent" : "Accent";
    private readonly DispatcherTimer hintClock = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly SearchField search=new("搜索小组件文件","搜索文件或文件夹");
    private IReadOnlyList<WorkspaceEntry>? workspaceEntries;
    private WorkspaceFiles? displayedFiles;
    private bool refreshingWorkspace, workspacePending, restoringSelection, sending;
    private enum DropState { None, Ready, Busy, CopyUnavailable, Disconnected }
    private DropState dropState;
    private Point start;
    private WorkspaceRow? candidate;
    private FrameworkElement? dragSource;
    private bool deferSingleSelection;
    internal bool DraggingOut { get; private set; }

    public WidgetWindow(RelayState state,MainWindow main) : this(state,main,null) { }

    internal WidgetWindow(RelayState state,MainWindow main,RemoteTransfer? transfer)
    {
        this.main = main;
        this.transfer = transfer;
        InitializeComponent();
        DataContext = state;
        SearchHost.Content=search;
        search.Changed+=()=>ApplyWorkspaceFilter(keepSelection:false);
        if (transfer is not null)
        {
            string role=transfer.Hosting ? "被控端" : "控制端";
            Title=role+" · 文件传输";
            WidgetHeading.Text="文件传输";
            WidgetStatus.Text=role;
            PinWidget.Visibility=Visibility.Collapsed;
            Topmost=true;
            WidgetFrame.SetResourceReference(Border.BorderBrushProperty,TransferAccent);
            WidgetStatus.SetResourceReference(TextBlock.ForegroundProperty,TransferAccent);
            SendIcon.SetResourceReference(ForegroundProperty,TransferAccent);
            SendLabel.SetResourceReference(TextBlock.ForegroundProperty,TransferAccent);
            SendCard.SetResourceReference(Border.BackgroundProperty,transfer.Hosting ? "RemoteHostTint" : "Tint");
        }
        main.ConnectionViewChanged += RefreshDropCard;
        main.WorkspaceContentsChanged += RefreshWorkspace;
        void OnPreference(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName==nameof(state.ConfirmRecipient)) RefreshDropCard();
        }
        state.PropertyChanged+=OnPreference;
        var strip=new TransferActivity.Strip();
        LiveTransfers.Content=strip;
        void ShowActive(int waiting,int active,int stopped)
        {
            strip.ShowActive(main.Activity,transfer?.Target.Peer);
            UpdateSelectionFooter();
        }
        main.Activity.ActiveChanged+=ShowActive;
        strip.ShowActive(main.Activity,transfer?.Target.Peer);
        Closed += (_, _) =>
        {
            main.ConnectionViewChanged -= RefreshDropCard;
            main.WorkspaceContentsChanged -= RefreshWorkspace;
            state.PropertyChanged-=OnPreference;
            main.Activity.ActiveChanged-=ShowActive;
            strip.ClearRows();
            ClearDrag();
            hintClock.Stop();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) RefreshWorkspace();
            else { ClearDrag(); SetDropState(DropState.None); }
        };
        RefreshDropCard();
        var origin = Placement(SystemParameters.WorkArea, new(Width, Height), 22, Corner);
        Left = origin.X;
        Top = origin.Y;
        hintClock.Tick += (_, _) =>
        {
            WidgetNotice.Visibility=Visibility.Collapsed;
            hintClock.Stop();
        };
    }

    // A fullscreen controller must not cover the host's file pane in the stream.
    private WidgetCorner Corner => transfer is null ? ((RelayState)DataContext).WidgetPosition
        : transfer.Hosting ? WidgetCorner.BottomRight : WidgetCorner.TopLeft;

    internal static Point Placement(Rect area, Size size, double inset, WidgetCorner corner)
    {
        double x = corner is WidgetCorner.TopLeft or WidgetCorner.BottomLeft ? area.Left + inset : area.Right - size.Width - inset;
        double y = corner is WidgetCorner.TopLeft or WidgetCorner.TopRight ? area.Top + inset : area.Bottom - size.Height - inset;
        return new(Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - size.Width)),
            Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - size.Height)));
    }

    internal void MoveToCorner()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || transfer is not null) return;
        Position(handle, Forms.Screen.FromHandle(handle).WorkingArea);
    }

    private void Position(nint handle, System.Drawing.Rectangle area)
    {
        const uint noActivate = 0x0010, noSize = 0x0001, noZOrder = 0x0004;
        double scale = GetDpiForWindow(handle) / 96.0;
        var origin = Placement(new Rect(area.Left,area.Top,area.Width,area.Height),
            new Size(Math.Ceiling(Width*scale),Math.Ceiling(Height*scale)),Math.Ceiling(22*scale),Corner);
        SetWindowPos(handle, 0, (int)origin.X, (int)origin.Y, 0, 0, noActivate | noSize | noZOrder);
    }

    internal void PresentAtCorner(bool dragging,Window? anchor=null)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var area = (anchor is null ? Forms.Screen.FromPoint(Forms.Cursor.Position) :
            Forms.Screen.FromHandle(new WindowInteropHelper(anchor).Handle)).WorkingArea;
        // Move onto the destination monitor first so WPF receives its DPI before placement.
        const uint noActivate = 0x0010, noSize = 0x0001, noZOrder = 0x0004;
        SetWindowPos(handle, 0, area.Left, area.Top, 0, 0, noActivate | noSize | noZOrder);
        Position(handle, area);
        if (dragging) SetCurrentValue(TopmostProperty, true);
        Show();
        SurfaceWithoutFocus();
    }

    internal void RestorePin(bool pinned) => SetCurrentValue(TopmostProperty, pinned);
    internal void LiftForDrop()
    {
        SetCurrentValue(TopmostProperty, true);
        SurfaceWithoutFocus();
    }
    internal void SurfaceWithoutFocus() =>
        SetWindowPos(new WindowInteropHelper(this).Handle, Topmost ? new nint(-1) : 0, 0, 0, 0, 0, 0x0013);

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    public void Notice(string text)
    {
        NoticeText.Text=text;
        NoticeText.ToolTip=text;
        WidgetNotice.Visibility=Visibility.Visible;
        if (UIElementAutomationPeer.FromElement(NoticeText) is { } peer) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        hintClock.Stop();
        hintClock.Start();
    }
    private void MoveWidget(object sender, MouseButtonEventArgs e) { if (!e.Handled && e.ButtonState == MouseButtonState.Pressed) DragMove(); }
    private void OpenMain(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowMain();
    private void OpenFolder(object sender, RoutedEventArgs e) => main.OpenWorkspace(Files);
    private void OpenRemoved(object sender, RoutedEventArgs e)
    {
        if (displayedFiles is { } files && ReferenceEquals(files,Files)) main.OpenRemovedWorkspaceFolder(files);
    }
    private void HideWidget(object sender, RoutedEventArgs e)
    {
        if (transfer is null) ((App)Application.Current).HideWidget();
        else Close();
    }
    private async void Pick(object sender,RoutedEventArgs e) => await PickAsync(false);
    private async void PickFolder(object sender,RoutedEventArgs e) => await PickAsync(true);
    private async Task PickAsync(bool folder)
    {
        if (transfer is not null && !CanSend) { Notice("远程设备已断开。"); return; }
        if (main.ChangingWorkspace) { Notice("共享工作区正在处理文件，请稍候。"); return; }
        var files=Files;
        if (MainWindow.PickWorkspacePaths(folder,this,files,transfer?.PeerName) is not { } paths) return;
        if (!ReferenceEquals(files,Files)) { Notice("工作区已切换，请重新选择。"); return; }
        await SendPaths(paths);
    }

    internal Task SendPaths(string[] paths)
    {
        if (transfer is null) return main.SendSelectedPathsAsync(paths,sendOwner:this);
        if (!CanSend) { if (IsVisible) Notice("远程设备已断开。"); return Task.CompletedTask; }
        return main.ImportRemoteFilesAsync(paths,transfer,text=> { if (IsVisible) Notice(text); });
    }

    private async void RefreshWorkspace()
    {
        if (!IsVisible) return;
        workspacePending = true;
        if (refreshingWorkspace) return;
        refreshingWorkspace = true;
        try
        {
            while (IsVisible && workspacePending)
            {
                workspacePending = false;
                var files=Files;
                IReadOnlyList<WorkspaceEntry>? entries = null;
                try { entries = await Task.Run(() => files.Browse("")); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (IsVisible && ReferenceEquals(files,Files)) UpdateWorkspaceList(files,entries);
            }
        }
        finally { refreshingWorkspace = false; }
    }

    private void UpdateWorkspaceList(WorkspaceFiles files,IReadOnlyList<WorkspaceEntry>? entries)
    {
        bool hasRemoved = Directory.Exists(files.RemovedRoot);
        RemovedFiles.Visibility = hasRemoved ? Visibility.Visible : Visibility.Collapsed;
        DragHint.Visibility = hasRemoved ? Visibility.Collapsed : Visibility.Visible;
        bool same=ReferenceEquals(displayedFiles,files);
        if (same && workspaceEntries is not null && entries is not null && workspaceEntries.SequenceEqual(entries))
        {
            UpdateSelectionFooter();
            return;
        }
        displayedFiles=files;
        workspaceEntries=entries;
        ToggleSearch.IsEnabled=entries is { Count: > 0 };
        if (!same || !ToggleSearch.IsEnabled) ShowSearch(false);
        ApplyWorkspaceFilter(keepSelection:same);
    }

    private void ApplyWorkspaceFilter(bool keepSelection)
    {
        if (displayedFiles is not { } files) return;
        ClearDrag();
        string query=search.Query;
        var selection=keepSelection ? SelectedRows().Select(r=>r.Entry).ToHashSet() : [];
        var scroll=WorkspaceList.Template?.FindName("PART_ScrollViewer",WorkspaceList) as ScrollViewer;
        double offset=keepSelection ? scroll?.VerticalOffset ?? 0 : 0;
        var rows=workspaceEntries?.Where(e=>e.Name.Contains(query,StringComparison.CurrentCultureIgnoreCase))
            .Select(e=>new WorkspaceRow(e,Path.Combine(files.Root,e.Name))).ToArray() ?? [];
        restoringSelection=true;
        try
        {
            WorkspaceList.UnselectAll(); // WPF can reselect equal records after an ItemsSource change.
            WorkspaceList.ItemsSource=rows;
            if (selection.Count>0)
                foreach (var row in rows)
                    if (selection.Contains(row.Entry)) WorkspaceList.SelectedItems.Add(row);
        }
        finally { restoringSelection=false; }
        UpdateSelectionFooter();
        scroll?.ScrollToVerticalOffset(offset);
        WorkspaceList.Visibility=rows.Length>0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyWorkspace.Visibility=rows.Length>0 ? Visibility.Collapsed : Visibility.Visible;
        WorkspaceCount.Text=workspaceEntries is null ? "不可用" : query.Length==0 ? $"{rows.Length} 项" : $"{rows.Length} / {workspaceEntries.Count} 项";
        EmptyTitle.Text=workspaceEntries is null ? "暂时无法读取共享文件夹" : query.Length>0 ? "没有匹配文件" : "共享文件区是空的";
        EmptyDetail.Text=workspaceEntries is null ? "可打开共享文件夹查看。" : query.Length>0 ? "换个关键词，或按 Esc 清除搜索。" : "拖入文件或文件夹，或点击上方添加。";
    }

    private void ToggleWidgetSearch(object sender,RoutedEventArgs e) => ShowSearch(!SearchHost.IsVisible);
    private void ShowSearch(bool show)
    {
        SearchHost.Visibility=show ? Visibility.Visible : Visibility.Collapsed;
        Glyph.SetIcon(ToggleSearch,show ? "close" : "search");
        ToggleSearch.Content=show ? "收起" : null;
        AutomationProperties.SetName(ToggleSearch,show ? "关闭搜索" : "搜索文件");
        ToggleSearch.ToolTip=show ? "关闭搜索 · Esc" : "搜索文件 · Ctrl+F";
        if (show) search.FocusSearch();
        else search.Clear();
    }

    private void WidgetKeyDown(object sender,KeyEventArgs e)
    {
        if (Keyboard.Modifiers==ModifierKeys.Control && e.Key==Key.F && ToggleSearch.IsEnabled) ShowSearch(true);
        else if (Keyboard.Modifiers==ModifierKeys.Control && e.Key==Key.Enter)
        {
            if (!e.IsRepeat && SendSelection.IsEnabled) ShareMenu(sender,e);
        }
        else if (Keyboard.Modifiers==ModifierKeys.None && e.Key==Key.Enter && search.IsKeyboardFocusWithin && WorkspaceList.Items.Count>0)
        {
            WorkspaceList.SelectedIndex=0;
            WorkspaceList.ScrollIntoView(WorkspaceList.SelectedItem);
            WorkspaceList.UpdateLayout();
            (WorkspaceList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
        }
        else if (e.Key==Key.Escape && WorkspaceList.SelectedItems.Count>0 && !search.IsKeyboardFocusWithin) WorkspaceList.UnselectAll();
        else if (e.Key==Key.Escape && SearchHost.IsVisible && (!search.IsKeyboardFocusWithin || search.Query.Length==0))
        {
            ShowSearch(false);
            ToggleSearch.Focus();
        }
        else return;
        e.Handled=true;
    }

    private void RefreshDropCard()
    {
        if (!ReferenceEquals(displayedFiles,Files))
        {
            if (displayedFiles is not null)
            {
                UpdateWorkspaceList(Files,null);
                EmptyTitle.Text="正在读取共享文件…";
                EmptyDetail.Text=WorkspaceCount.Text="";
            }
            RefreshWorkspace();
        }
        if (transfer is null) WidgetStatus.Text=main.DeviceConnectionStatus;
        WidgetPeer.Text=transfer is not null ? CanSend ? $"发送给 {transfer.PeerName}" : "远程设备已断开" :
            main.DeviceConnected ? main.HasMultipleRecipients || main.ConfirmRecipient ? $"选择接收设备 · {main.DeviceDisplayName}" : $"共享到 {main.DeviceDisplayName}"
            : main.WidgetGroupName is { } group ? $"本机保存 · {group}" : "仅添加到本机";
        WidgetPeer.ToolTip=WidgetPeer.Text;
        UpdateSelectionFooter();
        SendLabel.Text = dropState switch
        {
            DropState.Ready => transfer is not null ? "松开发送" : main.DeviceConnected && (main.HasMultipleRecipients || main.ConfirmRecipient) ? "松开后选择接收设备" :
                main.DeviceConnected ? "松开添加并共享" : "松开添加到本机",
            DropState.Busy => "工作区忙，请稍候",
            DropState.CopyUnavailable => "请按住 Ctrl 拖入副本",
            DropState.Disconnected => "远程设备已断开",
            _ => "拖入文件或文件夹"
        };
    }

    private void SetDropState(DropState value)
    {
        if (dropState == value) return;
        dropState = value;
        SendCard.SetResourceReference(Border.BorderBrushProperty, value == DropState.Ready ? TransferAccent : "Line");
        RefreshDropCard();
    }

    private void Over(object sender, DragEventArgs e)
    {
        var state = !FileDrop.IsExternalFile(e.Data) ? DropState.None :
            (e.AllowedEffects & DragDropEffects.Copy) == 0 ? DropState.CopyUnavailable :
            transfer is not null && !CanSend ? DropState.Disconnected :
            main.ChangingWorkspace ? DropState.Busy : DropState.Ready;
        e.Effects = state == DropState.Ready ? DragDropEffects.Copy : DragDropEffects.None;
        SetDropState(state);
        e.Handled = true;
    }
    private void Leave(object sender, DragEventArgs e) => SetDropState(DropState.None);
    private async void DropIncoming(object sender, DragEventArgs e)
    {
        SetDropState(DropState.None);
        e.Handled = true;
        var paths = main.ChangingWorkspace || transfer is not null && !CanSend ? null : FileDrop.Paths(e);
        e.Effects = paths is null ? DragDropEffects.None : DragDropEffects.Copy;
        if (paths is null) return;
        if (transfer is null) ((App)Application.Current).KeepWidgetAfterDrop();
        await SendPaths(paths);
        RefreshWorkspace();
    }

    private void FileDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WorkspaceRow row } element) return;
        ClearDrag();
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.ClickCount == 2)
        {
            SelectOnly(row);
            e.Handled = true;
            main.RevealWorkspaceEntry(row.Local, row.IsFolder);
            return;
        }
        start = e.GetPosition(this);
        candidate = row;
        dragSource = element;
        // Keep the selection when dragging an already-selected row; a plain click still selects just that row.
        if (WorkspaceList.SelectedItems.Count > 1 && WorkspaceList.SelectedItems.Contains(row) &&
            Mouse.Capture(WorkspaceList, CaptureMode.SubTree))
        {
            deferSingleSelection = true;
            e.Handled = true;
        }
    }
    private void FileUp(object sender, MouseButtonEventArgs e)
    {
        var clicked = deferSingleSelection ? candidate : null;
        ClearDrag();
        if (clicked is not null && WorkspaceList.Items.Contains(clicked))
        {
            SelectOnly(clicked);
            e.Handled = true;
        }
    }
    private void FileMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { ClearDrag(); return; }
        if (candidate is not { } file || dragSource is not { } element || !ReferenceEquals(element.DataContext, file)) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var paths = WorkspaceList.SelectedItems.Contains(file)
            ? SelectedRows().Select(row => row.Local).ToArray()
            : [file.Local];
        ClearDrag();
        if (Mouse.Captured == WorkspaceList) Mouse.Capture(null);
        if (paths.Any(path => !Path.Exists(path))) { Notice("所选文件中有项目已移动或删除。"); RefreshWorkspace(); return; }
        try { foreach (var path in paths) ReceivePaths.CheckChain(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Notice("该路径无法安全拖出。"); return; }
        var native = new DataObject(DataFormats.FileDrop, paths);
        native.SetData(FileDrop.WidgetDragFormat, "copy");
        // CF_HDROP delivers a real local path. Copy deliberately leaves the received file in place.
        DraggingOut = true;
        try { DragDrop.DoDragDrop(element, native, DragDropEffects.Copy); }
        finally { DraggingOut = false; }
    }
    private void ClearDrag()
    {
        if (deferSingleSelection && Mouse.Captured == WorkspaceList) Mouse.Capture(null);
        deferSingleSelection = false;
        candidate = null;
        dragSource = null;
    }

    private WorkspaceRow[] SelectedRows() => WorkspaceList.SelectedItems.OfType<WorkspaceRow>().ToArray();
    private bool CanShareSelection => !sending && !main.ChangingWorkspace && ReferenceEquals(displayedFiles,Files) && CanSend;
    private bool CanRemoveSelection => !sending && main.CanRemoveWorkspaceItems && ReferenceEquals(displayedFiles,Files);
    private void SelectOnly(WorkspaceRow row)
    {
        WorkspaceList.UnselectAll();
        WorkspaceList.SelectedItem = row;
    }

    private void WorkspaceSelectionChanged(object sender, SelectionChangedEventArgs e)
    { if (!restoringSelection) UpdateSelectionFooter(); }
    private void UpdateSelectionFooter()
    {
        if (SelectionFooter is null) return;
        int count = WorkspaceList.SelectedItems.Count;
        SelectionFooter.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceFooter.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionCount.Text = $"已选 {count} 项";
        SendSelection.IsEnabled=count>0 && CanShareSelection;
        SendSelection.ToolTip=!CanSend ? "先连接设备，再发送文件" : SendSelection.IsEnabled
            ? WidgetPeer.Text+" · Ctrl+Enter" : "正在处理文件，请稍候";
        RemoveSelection.IsEnabled=count>0 && CanRemoveSelection;
        RemoveSelection.ToolTip=RemoveSelection.IsEnabled ? "移出共享区 · Delete" : "请先完成或取消文件操作";
    }
    private void ClearSelection(object sender, RoutedEventArgs e)
    {
        WorkspaceList.Focus();
        WorkspaceList.UnselectAll();
    }

    private void LocateMenu(object sender, RoutedEventArgs e)
    { if (SelectedRows() is [var row]) main.Locate(row.Local); }
    private void CopyMenu(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows();
        if (rows.Length > 0) main.CopyPrivate(string.Join(Environment.NewLine, rows.Select(x => x.Local)), "已复制所选项目的路径。");
    }
    private void WorkspaceMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: WorkspaceRow row } } menu) return;
        if (!WorkspaceList.SelectedItems.Contains(row)) SelectOnly(row);
        if (menu.Items is [MenuItem share, MenuItem locate, .., MenuItem remove])
        {
            if (transfer is not null) share.Header="发送给远程设备";
            share.IsEnabled=CanShareSelection;
            remove.IsEnabled=CanRemoveSelection;
            locate.IsEnabled = WorkspaceList.SelectedItems.Count == 1;
        }
    }
    private async void ShareMenu(object sender, RoutedEventArgs e)
    {
        var selected = SelectedRows();
        if (selected.Length==0 || !CanShareSelection) return;
        sending=true;
        UpdateSelectionFooter();
        try { await SendPaths(selected.Select(x=>x.Local).ToArray()); }
        finally { sending=false; UpdateSelectionFooter(); }
    }

    private async void RemoveSelected(object sender, RoutedEventArgs e)
    {
        var selected = SelectedRows();
        if (selected.Length == 0 || displayedFiles is not { } files) return;
        if (!CanRemoveSelection) { Notice("请先完成或取消文件操作。"); return; }
        var items = selected.Select(row => row.Entry).ToArray();
        if (!WorkspaceRemoval.Confirm(this,"移出本机共享区？",items)) return;
        if (!ReferenceEquals(files,Files)) { Notice("工作区已切换，未移除文件。"); return; }
        if (!SelectedRows().Select(row=>row.Entry).ToHashSet().SetEquals(items))
        { Notice("所选项目发生变化，请重新选择。"); return; }
        var result = await main.RemoveWorkspaceItemsAsync(files,items);
        if (result is null) { Notice("工作区正在处理文件，请稍后移除。"); return; }
        WorkspaceList.UnselectAll();
        Notice(result.Value.Failed == 0 ? $"已移除 {result.Value.Removed} 项，可找回。" :
            $"已移除 {result.Value.Removed} 项，未移除 {result.Value.Failed} 项。");
    }

    private void WorkspaceKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        { e.Handled = true; WorkspaceList.SelectAll(); }
        else if (e.Key == Key.Delete && WorkspaceList.SelectedItems.Count > 0)
        { e.Handled = true; RemoveSelected(sender, e); }
        else if (e.Key == Key.Enter && Keyboard.Modifiers==ModifierKeys.None && SelectedRows() is [var row])
        { e.Handled = true; main.RevealWorkspaceEntry(row.Local, row.IsFolder); }
    }

    private sealed record WorkspaceRow(WorkspaceEntry Entry, string Local)
    {
        public string Name => Entry.Name;
        public bool IsFolder => Entry.Size is null;
        public string Icon => IsFolder ? "folder" : FileGlyph.For(Name);
        public string Detail => Entry.Size is { } size ? FileSize.Format(size) : "文件夹";
    }
}
