namespace CampusLink.App;

internal sealed record Destination(string Title, string Section, string Icon, Action Open, string Shortcut = "", string Keywords = "")
{
    internal int Rank(string[] words)
    {
        int score = 0;
        foreach (var word in words)
        {
            if (Title.Equals(word, StringComparison.OrdinalIgnoreCase)) score += 8;
            else if (Title.StartsWith(word, StringComparison.OrdinalIgnoreCase)) score += 5;
            else if (Title.Contains(word, StringComparison.OrdinalIgnoreCase)) score += 3;
            else if (Section.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                     Keywords.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                     Shortcut.Contains(word, StringComparison.OrdinalIgnoreCase)) score++;
            else return -1;
        }
        return score;
    }
}

/// <summary>Find a destination, never execute an operation as a side effect of filtering.</summary>
internal partial class QuickFinder : UserControl
{
    private readonly SearchField field;
    private readonly Destination[] choices;
    private Destination? chosen;

    private QuickFinder(Destination[] choices, string prompt,FileSearchArea[]? areas=null)
    {
        InitializeComponent();
        this.choices = choices;
        this.areas = areas;
        field = new("搜索关键词",prompt,escapeClears:false)
        {
            MinHeight = 42
        };
        SearchHost.Content = field;
        field.Changed += Filter;
        Filter();
    }

    internal static void Show(Window owner, IEnumerable<Destination> choices, bool settings)
    {
        var prompt=settings ? "搜索所有设置，如自启、缓存、快捷键" : "搜索操作、设备、设备组或设置";
        new QuickFinder(choices.ToArray(),prompt).Open(owner,settings ? "搜索设置" : "快捷搜索");
    }

    internal static void FindFiles(Window owner,FileSearchArea[] areas) =>
        new QuickFinder([],"搜索文件名、路径或设备组名",areas).Open(owner,"查找文件");

    private void Open(Window owner,string title)
    {
        var dialog = new PopupWindow(title,560,owner)
        {
            Height = Math.Min(532, owner.ActualHeight - 36), SizeToContent = SizeToContent.Manual, Content = this
        };
        dialog.Loaded += (_, _) => field.FocusSearch();
        dialog.Closed += (_, _) => lookup?.Cancel();
        if (dialog.ShowDialog() == true) chosen?.Open();
    }

    private void Filter()
    {
        var words = field.Query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (areas is not null) { SearchFiles(words); return; }
        var matches = choices.Select(c => (Item: c, Score: c.Rank(words))).Where(x => x.Score >= 0)
            .OrderByDescending(x => x.Score).Select(x => x.Item).ToArray();
        ShowResults(matches,$"{matches.Length} 项");
    }

    private void ShowResults(Destination[] matches,string status)
    {
        Results.ItemsSource = matches;
        Results.SelectedIndex = matches.Length == 0 ? -1 : 0;
        if (matches.Length != 0) Results.ScrollIntoView(matches[0]);
        Empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Count.Text = status;
    }

    private void Keys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Window.GetWindow(this).Close();
        else if (e.Key == Key.Enter && e.OriginalSource is not Button && Results.SelectedItem is Destination selected && !e.IsRepeat) Accept(selected);
        else if (e.Key is Key.Up or Key.Down && Results.Items.Count != 0)
        {
            int count = Results.Items.Count;
            Results.SelectedIndex = (Results.SelectedIndex + (e.Key == Key.Down ? 1 : -1) + count) % count;
            Results.ScrollIntoView(Results.SelectedItem);
            if (Results.IsKeyboardFocusWithin && Results.ItemContainerGenerator.ContainerFromItem(Results.SelectedItem) is ListBoxItem row)
                row.Focus();
        }
        else return;
        e.Handled = true;
    }

    private void ResultClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { IsSelected: true, Content: Destination item })
        {
            e.Handled = true;
            Accept(item);
        }
    }

    private void Accept(Destination item)
    {
        chosen = item;
        Window.GetWindow(this).DialogResult = true;
    }
}
