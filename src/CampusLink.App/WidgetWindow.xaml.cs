using System.Windows.Threading;

namespace CampusLink.App;

public partial class WidgetWindow : Window
{
    private readonly RelayState state;
    private readonly MainWindow main;
    private readonly DispatcherTimer hintClock = new() { Interval = TimeSpan.FromSeconds(4) };
    private Point start;
    private HistoryEntry? candidate;
    private FrameworkElement? dragSource;

    public WidgetWindow(RelayState state, MainWindow main)
    {
        this.state = state; this.main = main;
        InitializeComponent();
        DataContext = state;
        void RefreshPeer() => WidgetPeer.Text = main.DeviceDisplayName;
        main.ConnectionViewChanged += RefreshPeer;
        Closed += (_, _) => main.ConnectionViewChanged -= RefreshPeer;
        RefreshPeer();
        Left = Math.Max(SystemParameters.WorkArea.Left, SystemParameters.WorkArea.Right - Width - 22);
        Top = Math.Max(SystemParameters.WorkArea.Top, SystemParameters.WorkArea.Bottom - Height - 22);
        hintClock.Tick += (_, _) => { Hint.Text = "拖出保留原文件"; hintClock.Stop(); };
    }

    public void Notice(string text) { Hint.Text = text; Hint.ToolTip = text; hintClock.Stop(); hintClock.Start(); }
    private void MoveWidget(object sender, MouseButtonEventArgs e) { if (!e.Handled && e.ButtonState == MouseButtonState.Pressed) DragMove(); }
    private void OpenMain(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowMain();
    private void HideWidget(object sender, RoutedEventArgs e) => ((App)Application.Current).HideWidget();
    private async void Pick(object sender, RoutedEventArgs e) => await main.PickAsync(false, this);
    private void Over(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop, false) && !e.Data.GetDataPresent("CampusLink.WidgetDrag", false)
            ? DragDropEffects.Copy : DragDropEffects.None;
        if (sender is Border border && e.Effects != DragDropEffects.None) border.SetResourceReference(Border.BorderBrushProperty, "Accent");
        e.Handled = true;
    }
    private void Leave(object sender, DragEventArgs e) { if (sender is Border border) border.SetResourceReference(Border.BorderBrushProperty, "Line"); }
    private async void DropIncoming(object sender, DragEventArgs e)
    {
        Leave(sender, e);
        e.Handled = true;
        if (!e.Data.GetDataPresent("CampusLink.WidgetDrag", false) && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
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
        if (!File.Exists(file.Local)) { Notice("文件已移动或删除。"); return; }
        var native = new DataObject(DataFormats.FileDrop, new[] { file.Local });
        native.SetData("CampusLink.WidgetDrag", "copy");
        // CF_HDROP delivers a real local path. Copy deliberately leaves the received file in place.
        DragDrop.DoDragDrop(element, native, DragDropEffects.Copy);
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
