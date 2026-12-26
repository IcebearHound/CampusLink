using System.Collections.ObjectModel;
using System.Windows.Threading;
using CampusLink.UI;

namespace CampusLink.App;

internal partial class RemoteWorkspacePane : UserControl
{
    private sealed record Row(RemoteDesktop.RemoteFile File)
    {
        public string Title => File.Name;
        public string Icon => File.Size.HasValue ? "file" : "folder";
        public string Detail => File.Size is { } size ? FileSize.Format(size) : "";
        public string Description => File.Size.HasValue ? Title+" · "+Detail : Title;
    }

    private readonly Action<RemoteDesktop.WorkspaceRequest> listFiles;
    private readonly Action<string> getFile;
    private readonly SearchField search=new("搜索目标文件","搜索已加载的项目");
    private readonly List<Row> loaded=[];
    private readonly HashSet<string> names=new(StringComparer.Ordinal);
    private readonly ObservableCollection<Row> shown=[];
    private readonly DispatcherTimer timeout=new() { Interval=TimeSpan.FromSeconds(10) };
    private RemoteDesktop.WorkspaceRequest? pending;
    private string folder="";
    private string? error;
    private bool canLoad, legacyLimit;

    internal RemoteWorkspacePane(Action<RemoteDesktop.WorkspaceRequest> listFiles,Action<string> getFile,Action close)
    {
        this.listFiles=listFiles;
        this.getFile=getFile;
        InitializeComponent();
        SizeChanged+=(_,e)=>
        {
            if ((e.PreviousSize.Width<210)!=(e.NewSize.Width<210) || e.PreviousSize.Width==0)
                Resources["PaneDetailVisibility"]=e.NewSize.Width<210 ? Visibility.Collapsed : Visibility.Visible;
            if (Files.SelectedItem is Row selected) Files.ScrollIntoView(selected);
        };
        Files.ItemsSource=shown;
        SearchHost.Content=search;
        search.Changed+=Filter;
        HideButton.Click+=(_,_)=>close();
        Up.Click+=(_,_)=>ParentFolder();
        Reload.Click+=(_,_)=>Request(folder);
        More.Click+=(_,_)=> { if (canLoad) Request(folder,loaded[^1].Title); };
        Take.Click+=(_,_)=>Activate();
        Files.SelectionChanged+=(_,_)=>UpdateActions();
        Files.MouseDoubleClick+=(_,e)=>
        {
            if (e.ChangedButton==MouseButton.Left && e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(Files,source) is ListBoxItem { Content: Row { File.Size:null }, IsSelected:true })
                Activate();
        };
        timeout.Tick+=(_,_)=>
        {
            timeout.Stop();
            pending=null;
            error="读取超时，请刷新";
            UpdateActions();
        };
    }

    internal void ShowPane()
    {
        Visibility=Visibility.Visible;
        Request(folder);
    }

    internal void HidePane()
    {
        timeout.Stop();
        pending=null;
        Visibility=Visibility.Collapsed;
    }

    private void ParentFolder()
    {
        if (folder.Length!=0) Request(folder.LastIndexOf('/') is >=0 and var cut ? folder[..cut] : "");
    }

    private void Request(string next,string after="")
    {
        if (pending is not null) return;
        var request=new RemoteDesktop.WorkspaceRequest(next,after);
        pending=request;
        error=null;
        Files.UnselectAll();
        if (after.Length==0)
        {
            loaded.Clear();
            shown.Clear();
            names.Clear();
            canLoad=legacyLimit=false;
            if (folder!=next) search.Clear();
            folder=next;
            Location.Text=folder.Length==0 ? "根目录" : folder[(folder.LastIndexOf('/')+1)..];
            Location.ToolTip=folder.Length==0 ? "根目录" : folder;
        }
        UpdateActions();
        timeout.Start();
        listFiles(request);
    }

    internal void Receive(RemoteDesktop.RemoteListing page)
    {
        if (pending is not { } request || request.Folder!=page.Folder || request.After!=(page.After ?? "")) return;
        timeout.Stop();
        pending=null;
        canLoad=legacyLimit=false;
        if (page.Error is not null || page.More && (page.Entries.Length==0 || names.Contains(page.Entries[^1].Name)))
            error=request.After.Length==0 ? "无法读取目录，请刷新" : "目录已更改，请刷新";
        else
        {
            canLoad=page.More && page.After is not null;
            legacyLimit=page.More && page.After is null;
            foreach (var entry in page.Entries)
            {
                if (!names.Add(entry.Name)) continue;
                var row=new Row(entry);
                loaded.Add(row);
                if (Matches(row)) shown.Add(row);
            }
        }
        UpdateActions();
    }

    private bool Matches(Row row) => row.Title.Contains(search.Query,StringComparison.OrdinalIgnoreCase);

    private void Filter()
    {
        Files.UnselectAll();
        shown.Clear();
        foreach (var row in loaded) if (Matches(row)) shown.Add(row);
        UpdateActions();
    }

    private void UpdateActions()
    {
        bool ready=pending is null;
        Up.IsEnabled=ready && folder.Length!=0;
        Reload.IsEnabled=More.IsEnabled=ready;
        More.Visibility=canLoad ? Visibility.Visible : Visibility.Collapsed;
        bool directory=Files.SelectedItem is Row { File.Size:null };
        Take.IsEnabled=ready && Files.SelectedItem is Row;
        Take.Content=directory ? "打开文件夹" : "接收";
        Glyph.SetIcon(Take,directory ? "folder" : "download");
        string label=!ready ? "正在读取…" : error ??
            (legacyLimit ? $"仅前 {loaded.Count} 项 · 请更新对方客户端" :
            loaded.Count==0 ? "此文件夹为空" :
            shown.Count==0 ? "未找到匹配项" :
            search.Query.Length!=0 ? $"匹配 {shown.Count} / {loaded.Count} 项" :
            canLoad ? $"已加载 {loaded.Count} 项" : $"共 {loaded.Count} 项");
        Status.Text=label;
        Status.ToolTip=label;
    }

    private void Activate()
    {
        if (pending is not null || Files.SelectedItem is not Row row) return;
        string path=folder.Length==0 ? row.Title : folder+"/"+row.Title;
        if (row.File.Size is null) Request(path);
        else
        {
            getFile(path);
            Files.UnselectAll();
            Status.Text="已请求 · 进度见传输活动";
            Status.ToolTip="已请求接收「"+row.Title+"」，可在传输活动中查看进度。";
        }
    }

    internal bool ClearSearch()
    {
        if (!IsKeyboardFocusWithin || search.Query.Length==0) return false;
        search.Clear();
        return true;
    }

    private void PaneKey(object sender,KeyEventArgs e)
    {
        if (e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control) search.FocusSearch();
        else if (e.Key==Key.F5 && Keyboard.Modifiers==ModifierKeys.None) Request(folder);
        else if (e.SystemKey==Key.Up && Keyboard.Modifiers==ModifierKeys.Alt) ParentFolder();
        else if (e.Key==Key.Enter && Keyboard.Modifiers==ModifierKeys.None && Files.IsKeyboardFocusWithin) Activate();
        else if (e.Key==Key.Enter && search.IsKeyboardFocusWithin && shown.Count>0)
        {
            Files.SelectedIndex=0;
            Files.ScrollIntoView(shown[0]);
            Files.UpdateLayout();
            (Files.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
        }
        else return;
        e.Handled=true;
    }
}
