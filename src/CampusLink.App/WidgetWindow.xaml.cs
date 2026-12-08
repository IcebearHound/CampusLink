using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace CampusLink.App;

public partial class WidgetWindow : Window
{
    private readonly MainWindow main;
    private readonly DispatcherTimer hintClock = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool fileOver;
    private Point start;
    private HistoryEntry? candidate;
    private FrameworkElement? dragSource;
    internal bool DraggingOut { get; private set; }

    public WidgetWindow(RelayState state, MainWindow main)
    {
        this.main = main;
        InitializeComponent();
        DataContext = state;
        main.ConnectionViewChanged += RefreshDropCard;
        Closed += (_, _) => main.ConnectionViewChanged -= RefreshDropCard;
        IsVisibleChanged += (_, _) => { if (!IsVisible) SetFileOver(false); };
        RefreshDropCard();
        Left = Math.Max(SystemParameters.WorkArea.Left, SystemParameters.WorkArea.Right - Width - 22);
        Top = Math.Max(SystemParameters.WorkArea.Top, SystemParameters.WorkArea.Bottom - Height - 22);
        hintClock.Tick += (_, _) => { Hint.Text = "拖出可复制文件"; Hint.ToolTip = null; hintClock.Stop(); };
    }

    internal void PresentAtCorner(bool dragging)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var area = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
        // Move onto the destination monitor first so WPF receives its DPI before placement.
        const uint noActivate = 0x0010, noSize = 0x0001, noZOrder = 0x0004;
        SetWindowPos(handle, 0, area.Left, area.Top, 0, 0, noActivate | noSize | noZOrder);
        double scale = GetDpiForWindow(handle) / 96.0;
        int left = Math.Max(area.Left, area.Right - (int)Math.Ceiling((Width + 22) * scale));
        int top = Math.Max(area.Top, area.Bottom - (int)Math.Ceiling((Height + 22) * scale));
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

    public void Notice(string text) { Hint.Text = text; Hint.ToolTip = text; hintClock.Stop(); hintClock.Start(); }
    private void MoveWidget(object sender, MouseButtonEventArgs e) { if (!e.Handled && e.ButtonState == MouseButtonState.Pressed) DragMove(); }
    private void OpenMain(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowMain();
    private void HideWidget(object sender, RoutedEventArgs e) => ((App)Application.Current).HideWidget();
    private async void Pick(object sender, RoutedEventArgs e) => await main.PickAsync(false, this);

    private void RefreshDropCard()
    {
        WidgetStatus.Text = main.DeviceConnectionStatus;
        WidgetPeer.Text = main.DeviceConnected ? main.DeviceDisplayName : "配对设备后可发送";
        SendLabel.Text = !fileOver ? "拖入文件或文件夹" : main.DeviceConnected ? "松开发送" : "松开前往配对";
    }

    private void SetFileOver(bool value)
    {
        if (fileOver == value) return;
        fileOver = value;
        SendCard.SetResourceReference(Border.BorderBrushProperty, value ? "Accent" : "Line");
        RefreshDropCard();
    }

    private void Over(object sender, DragEventArgs e)
    {
        bool accept = FileDrop.CanAccept(e);
        e.Effects = accept ? DragDropEffects.Copy : DragDropEffects.None;
        SetFileOver(accept);
        e.Handled = true;
    }
    private void Leave(object sender, DragEventArgs e) => SetFileOver(false);
    private async void DropIncoming(object sender, DragEventArgs e)
    {
        SetFileOver(false);
        e.Handled = true;
        var paths = FileDrop.Paths(e);
        e.Effects = paths is null ? DragDropEffects.None : DragDropEffects.Copy;
        if (paths is null) return;
        ((App)Application.Current).KeepWidgetAfterDrop();
        if (!main.DeviceConnected) Notice("请先配对，再拖入文件。");
        await main.SendSelectedPathsAsync(paths);
    }

    private void FileDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: HistoryEntry file } element) return;
        if (e.ClickCount == 2) { ClearDrag(); main.Locate(file.Local); return; }
        start = e.GetPosition(this);
        candidate = file;
        dragSource = element;
        Mouse.Capture(element, CaptureMode.SubTree);
    }
    private void FileUp(object sender, MouseButtonEventArgs e) => ClearDrag();
    private void FileMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { ClearDrag(); return; }
        if (candidate is not { } file || dragSource is not { } element || !ReferenceEquals(element.DataContext, file)) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        ClearDrag();
        if (file.Temporary && main.CacheCleaning) { Notice("正在清理缓存，请稍后再拖出。"); return; }
        if (!File.Exists(file.Local)) { Notice("文件已移动或删除。"); return; }
        var native = new DataObject(DataFormats.FileDrop, new[] { file.Local });
        native.SetData(FileDrop.WidgetDragFormat, "copy");
        // CF_HDROP delivers a real local path. Copy deliberately leaves the received file in place.
        DraggingOut = true;
        try { DragDrop.DoDragDrop(element, native, DragDropEffects.Copy); }
        finally { DraggingOut = false; }
    }
    private void ClearDrag()
    {
        if (dragSource is not null && Mouse.Captured == dragSource) Mouse.Capture(null);
        candidate = null;
        dragSource = null;
    }
    private void LocateMenu(object sender, RoutedEventArgs e) { if (sender is MenuItem { Tag: string path }) main.Locate(path); }
    private void CopyMenu(object sender, RoutedEventArgs e) { if (sender is MenuItem { Tag: string path }) main.CopyPrivate(path, "已复制本地路径。"); }
}
