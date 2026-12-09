using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

public partial class MainWindow
{
    private const int BrowsePageSize = 40;
    private string browsedFolder = "";
    private IReadOnlyList<WorkspaceEntry>? browsedEntries;
    private readonly List<Button> workspaceSendButtons = new();
    private int browseLimit = BrowsePageSize, browseNavigation;
    private bool browseReading, browsePending, workspaceBrowseClosed;

    private void ShowWorkspaceFiles(object sender, RoutedEventArgs e)
    {
        BrowserActivity.Visibility = Visibility.Collapsed;
        FileBrowser.Visibility = Visibility.Visible;
    }

    private void ShowWorkspaceActivity(object sender, RoutedEventArgs e)
    {
        FileBrowser.Visibility = Visibility.Collapsed;
        BrowserActivity.Visibility = Visibility.Visible;
    }

    private void RefreshWorkspaceFiles(object sender, RoutedEventArgs e) => RefreshVisibleFiles();

    private void BrowseParent(object sender, RoutedEventArgs e)
    {
        var slash = browsedFolder.LastIndexOf('/');
        NavigateFolder(slash < 0 ? "" : browsedFolder[..slash]);
    }

    private void NavigateFolder(string folder)
    {
        browsedFolder = folder;
        browseNavigation++;
        browseLimit = BrowsePageSize;
        FileLocation.Text = folder.Length == 0 ? "根目录" : "根目录 / " + folder.Replace("/", " / ");
        FileLocation.ToolTip = FileLocation.Text;
        FileParent.Visibility = folder.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SetBrowseMessage("正在读取文件夹…");
        FileLocation.Focus();
        RefreshVisibleFiles();
    }

    private void RefreshVisibleFiles()
    {
        if (!workspaceBrowseClosed && FileBrowser.IsVisible) _ = ReadWorkspaceFilesAsync();
    }

    private async Task ReadWorkspaceFilesAsync()
    {
        browsePending = true;
        if (browseReading) return;
        browseReading = true;
        try
        {
            while (browsePending && !workspaceBrowseClosed && FileBrowser.IsVisible)
            {
                browsePending = false;
                var folder = browsedFolder;
                var navigation = browseNavigation;
                IReadOnlyList<WorkspaceEntry> entries;
                try { entries = await Task.Run(() => SharedFiles.Browse(folder)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (!workspaceBrowseClosed && navigation == browseNavigation)
                        SetBrowseMessage(ex is DirectoryNotFoundException && folder.Length > 0
                            ? "这个文件夹已被移动或删除。请返回上一级。"
                            : "暂时无法读取文件夹。请检查访问权限后刷新。");
                    continue;
                }
                if (workspaceBrowseClosed || navigation != browseNavigation) continue;
                if (browsedEntries is null || !browsedEntries.SequenceEqual(entries))
                {
                    browsedEntries = entries;
                    ResetBrowseRows();
                    FileBrowserMessage.Text = folder.Length == 0 ? "还没有文件。可拖入文件或文件夹，也可以配对接收。" : "这个文件夹是空的。";
                    FileBrowserState.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                    AppendBrowseRows();
                }
            }
        }
        finally { browseReading = false; }
    }

    private void SetBrowseMessage(string message)
    {
        browsedEntries = null;
        ResetBrowseRows();
        FileBrowserMessage.Text = message;
        FileBrowserState.Visibility = Visibility.Visible;
    }

    private void ResetBrowseRows()
    {
        FileRows.Children.Clear();
        workspaceSendButtons.Clear();
        FileMore.Visibility = Visibility.Collapsed;
    }

    private void BrowseMore(object sender, RoutedEventArgs e)
    {
        var firstNewRow = FileRows.Children.Count;
        browseLimit += BrowsePageSize;
        AppendBrowseRows();
        if (firstNewRow < FileRows.Children.Count)
        {
            var row = (Border)FileRows.Children[firstNewRow];
            row.BringIntoView();
            row.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
    }

    private void AppendBrowseRows()
    {
        if (browsedEntries is not { } entries) return;
        for (int index = FileRows.Children.Count; index < Math.Min(browseLimit, entries.Count); index++)
            FileRows.Children.Add(BrowseRow(entries[index]));
        FileMore.Visibility = entries.Count > browseLimit ? Visibility.Visible : Visibility.Collapsed;
    }

    private Border BrowseRow(WorkspaceEntry entry)
    {
        var line = new Border { BorderThickness = new(0,1,0,0), Padding = new(0,5,0,5) };
        line.SetResourceReference(BorderBrushProperty, "Line");
        var row = new DockPanel { LastChildFill = true };
        line.Child = row;
        if (entry.Size is not long length)
        {
            var folder = BrowseButton(entry.Name, "folder", () => NavigateFolder(entry.Relative));
            folder.HorizontalContentAlignment = HorizontalAlignment.Left;
            folder.Content = new TextBlock { Text = entry.Name, TextTrimming = TextTrimming.CharacterEllipsis };
            folder.ToolTip = entry.Name;
            row.Children.Add(folder);
            return line;
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        var locate = BrowseButton("定位", "external", () => UseBrowsedFile(entry));
        AutomationProperties.SetName(locate, "在资源管理器中显示 " + entry.Name);
        locate.ToolTip = "在资源管理器中显示";
        actions.Children.Add(locate);
        var send = BrowseButton("发送", "transfer", () => UseBrowsedFile(entry, send: true));
        send.IsEnabled = DeviceConnected;
        AutomationProperties.SetName(send, "发送 " + entry.Name);
        actions.Children.Add(send);
        workspaceSendButtons.Add(send);

        var icon = new Glyph { Kind = "file", Width = 17, Height = 17, Margin = new(9,0,9,0) };
        icon.SetResourceReference(ForegroundProperty, "Accent");
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(0,0,10,0), ToolTip = entry.Name };
        label.Children.Add(new TextBlock { Text = entry.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var size = new TextBlock { Text = FileSize.Format(length), FontSize = 11, Margin = new(0,2,0,0) };
        size.SetResourceReference(ForegroundProperty, "Soft");
        label.Children.Add(size);
        row.Children.Add(label);
        return line;
    }

    private Button BrowseButton(string label, string? icon, Action action)
    {
        var button = new Button { Content = label, Style = (Style)FindResource("Quiet") };
        if (icon is not null) Glyph.SetIcon(button, icon);
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => action();
        return button;
    }

    private async void UseBrowsedFile(WorkspaceEntry entry, bool send = false)
    {
        var peer = FileConnection;
        var group = browser.RoomIdentity;
        if (send && peer is null && group is null) return;
        try
        {
            var file = await Task.Run(() => SharedFiles.BrowseFile(entry.Relative));
            if (workspaceBrowseClosed) return;
            if (send && group is not null)
            {
                if (ReferenceEquals(group,browser.RoomIdentity)) await browser.SendToRoom([file]);
            }
            else if (send) await ShareFilesAsync(peer!, [file]);
            else Locate(file.Local);
        }
        catch (FileNotFoundException)
        {
            state.Say("文件已移动或删除。");
            RefreshVisibleFiles();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { state.Say("无法访问此文件。"); }
    }
}
