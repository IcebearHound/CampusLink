using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CampusLink.App;

public partial class WidgetWindow : Window
{
    internal sealed record RemoteTransfer(string PeerName,bool Hosting,RemoteDesktop.FileTarget Target,Func<bool> Available);

    private readonly MainWindow main;
    private readonly RemoteTransfer? transfer;
    private WorkspaceFiles Files => transfer?.Target.Workspace() ?? main.WidgetWorkspace;
    private bool CanSend => transfer?.Available() ?? main.DeviceConnected;
    private string TransferAccent => transfer?.Hosting==true ? "RemoteHostAccent" : "Accent";
    private readonly DispatcherTimer hintClock = new() { Interval = TimeSpan.FromSeconds(4) };
    private IReadOnlyList<WorkspaceEntry>? visibleEntries;
    private WorkspaceFiles? displayedFiles;
    private bool refreshingWorkspace, workspacePending, restoringSelection;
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
        Closed += (_, _) =>
        {
            main.ConnectionViewChanged -= RefreshDropCard;
            main.WorkspaceContentsChanged -= RefreshWorkspace;
            ClearDrag();
            hintClock.Stop();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) RefreshWorkspace();
            else { ClearDrag(); SetDropState(DropState.None); }
        };
        RefreshDropCard();
        Left = Math.Max(SystemParameters.WorkArea.Left, SystemParameters.WorkArea.Right - Width - 22);
        Top = Math.Max(SystemParameters.WorkArea.Top, SystemParameters.WorkArea.Bottom - Height - 22);
        hintClock.Tick += (_, _) =>
        {
            Hint.Text = "可拖出文件或文件夹";
            Hint.ToolTip = SelectionCount.ToolTip = null;
            UpdateSelectionFooter();
            hintClock.Stop();
        };
    }

    internal void PresentAtCorner(bool dragging,Window? anchor=null)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var area = (anchor is null ? Forms.Screen.FromPoint(Forms.Cursor.Position) :
            Forms.Screen.FromHandle(new WindowInteropHelper(anchor).Handle)).WorkingArea;
        // Move onto the destination monitor first so WPF receives its DPI before placement.
        const uint noActivate = 0x0010, noSize = 0x0001, noZOrder = 0x0004;
        SetWindowPos(handle, 0, area.Left, area.Top, 0, 0, noActivate | noSize | noZOrder);
        double scale = GetDpiForWindow(handle) / 96.0;
        // In fullscreen, the controller widget must not cover the host widget shown in the stream.
        int inset = (int)Math.Ceiling(22 * scale);
        bool controller = transfer is { Hosting:false };
        int left = controller ? area.Left + inset : Math.Max(area.Left, area.Right - (int)Math.Ceiling((Width + 22) * scale));
        int top = controller ? area.Top + inset : Math.Max(area.Top, area.Bottom - (int)Math.Ceiling((Height + 22) * scale));
        SetWindowPos(handle, 0, left, top, 0, 0, noActivate | noSize | noZOrder);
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
        Hint.Text = SelectionCount.Text = text;
        Hint.ToolTip = SelectionCount.ToolTip = text;
        hintClock.Stop();
        hintClock.Start();
    }
    private void MoveWidget(object sender, MouseButtonEventArgs e) { if (!e.Handled && e.ButtonState == MouseButtonState.Pressed) DragMove(); }
    private void OpenMain(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowMain();
    private void OpenFolder(object sender, RoutedEventArgs e) => main.OpenWorkspace(Files);
    private void HideWidget(object sender, RoutedEventArgs e)
    {
        if (transfer is null) ((App)Application.Current).HideWidget();
        else Close();
    }
    private async void Pick(object sender, RoutedEventArgs e)
    {
        if (transfer is null) { await main.PickAsync(false,this); return; }
        if (!CanSend) { Notice("远程设备已断开。"); return; }
        if (main.ChangingWorkspace) { Notice("共享工作区正在处理文件，请稍候。"); return; }
        var dialog=new OpenFileDialog { Title="选择发给 "+transfer.PeerName+" 的文件",Multiselect=true,InitialDirectory=Files.Root };
        if (dialog.ShowDialog(this)==true) await SendPaths(dialog.FileNames);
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
        if (!ReferenceEquals(displayedFiles,files) || visibleEntries is null || entries is null || !visibleEntries.SequenceEqual(entries))
        {
            var selection = SelectedRows().Select(x => x.Local).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var scroll = WorkspaceList.Template?.FindName("PART_ScrollViewer", WorkspaceList) as ScrollViewer;
            double offset = scroll?.VerticalOffset ?? 0;
            displayedFiles=files;
            visibleEntries = entries;
            var rows = entries?.Select(entry => new WorkspaceRow(entry, Path.Combine(files.Root, entry.Name))).ToArray();
            restoringSelection = true;
            try
            {
                WorkspaceList.ItemsSource = rows;
                if (rows is not null && selection.Count > 0)
                    foreach (var row in rows)
                        if (selection.Contains(row.Local)) WorkspaceList.SelectedItems.Add(row);
            }
            finally { restoringSelection = false; }
            UpdateSelectionFooter();
            if (offset > 0) scroll?.ScrollToVerticalOffset(offset);
        }
        bool hasEntries = entries is { Count: > 0 };
        WorkspaceList.Visibility = hasEntries ? Visibility.Visible : Visibility.Collapsed;
        EmptyWorkspace.Visibility = hasEntries ? Visibility.Collapsed : Visibility.Visible;
        WorkspaceCount.Text = entries is null ? "不可用" : $"{entries.Count} 项";
        EmptyTitle.Text = entries is null ? "暂时无法读取共享文件夹" : "共享文件区是空的";
        EmptyDetail.Text = entries is null ? "可打开共享文件夹查看。" : "把文件拖到这里，本机就能看到。";
    }

    private void RefreshDropCard()
    {
        if (!ReferenceEquals(displayedFiles,Files)) RefreshWorkspace();
        if (transfer is null) WidgetStatus.Text = main.DeviceConnectionStatus;
        WidgetPeer.Text = transfer is not null ? CanSend ? $"发送给 {transfer.PeerName}" : "远程设备已断开" :
            main.HasMultipleRecipients ? "可选择接收设备" : main.DeviceConnected
            ? (string.IsNullOrWhiteSpace(main.DeviceDisplayName) ? "与当前设备共享新文件" : $"与 {main.DeviceDisplayName} 共享新文件")
            : "未连接 · 添加后保存在本机";
        SendLabel.Text = dropState switch
        {
            DropState.Ready => transfer is not null ? "松开发送" : main.HasMultipleRecipients ? "松开后选择接收设备" :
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
        if (menu.Items is [MenuItem share, MenuItem locate, ..])
        {
            if (transfer is not null) share.Header="发送给远程设备";
            share.IsEnabled = ReferenceEquals(displayedFiles,Files) && CanSend && !main.ChangingWorkspace;
            locate.IsEnabled = WorkspaceList.SelectedItems.Count == 1;
        }
    }
    private async void ShareMenu(object sender, RoutedEventArgs e)
    {
        var selected = SelectedRows();
        if (selected.Length > 0 && ReferenceEquals(displayedFiles,Files) && CanSend)
            await SendPaths(selected.Select(x => x.Local).ToArray());
    }

    private async void RemoveSelected(object sender, RoutedEventArgs e)
    {
        var selected = SelectedRows();
        if (selected.Length == 0 || displayedFiles is not { } files) return;
        string target = selected.Length == 1 ? $"「{selected[0].Name}」" : $"所选的 {selected.Length} 项";
        if (main.Prompt("移出本机共享区？",
            $"{target}将移到「已移除文件」，不会永久删除，也不会影响对端已收到的副本。可在工作区文件夹旁的 -removed 文件夹找回。",
            [("取消", 0), ("移除", 1)], owner: this) != 1) return;
        var result = await main.RemoveWorkspaceItemsAsync(files,selected.Select(row => row.Entry.Relative).ToArray());
        if (result is null) { Notice("工作区正在处理文件，请稍后移除。"); return; }
        WorkspaceList.UnselectAll();
        Notice(result.Value.Failed == 0 ? $"已移除 {result.Value.Removed} 项，可找回。" :
            $"已移除 {result.Value.Removed} 项，未移除 {result.Value.Failed} 项。");
    }

    private void WorkspaceKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        { e.Handled = true; WorkspaceList.SelectAll(); }
        else if (e.Key == Key.Escape && WorkspaceList.SelectedItems.Count > 0)
        { e.Handled = true; WorkspaceList.UnselectAll(); }
        else if (e.Key == Key.Delete && WorkspaceList.SelectedItems.Count > 0)
        { e.Handled = true; RemoveSelected(sender, e); }
        else if (e.Key == Key.Enter && SelectedRows() is [var row])
        { e.Handled = true; main.RevealWorkspaceEntry(row.Local, row.IsFolder); }
    }

    private sealed record WorkspaceRow(WorkspaceEntry Entry, string Local)
    {
        public string Name => Entry.Name;
        public bool IsFolder => Entry.Size is null;
        public string Icon => IsFolder ? "folder" : "file";
        public string Detail => Entry.Size is { } size ? FileSize.Format(size) : "文件夹";
    }
}
