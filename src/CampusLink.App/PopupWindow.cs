namespace CampusLink.App;

/// <summary>The shared frame for CampusLink-owned dialogs and small floating windows.</summary>
internal sealed class PopupWindow : Window
{
    internal PopupWindow(string title, double width, Window? owner = null)
    {
        Title = title;
        Width = width;
        if (owner is not null)
        {
            Owner = owner;
            Icon = owner.Icon;
            Topmost = owner.Topmost;
        }
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ApplyChrome(this);
    }

    internal static void ApplyChrome(Window window)
    {
        window.SetResourceReference(StyleProperty, "PopupWindow");
        window.CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => window.Close()));
        window.CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand, (_, _) => window.WindowState = WindowState.Minimized));
    }

    internal bool CloseOnEscape { get; init; } = true;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || !CloseOnEscape) return;
        e.Handled = true;
        Close();
    }

    internal static void Notice(string title, string detail) => Message(null, title, detail, null).ShowDialog();

    internal static bool Confirm(Window? owner, string title, string detail, string action, string? icon = null,
        FrameworkElement? review = null) => Message(owner, title, detail, action, icon, review).ShowDialog() == true;

    // The elevated helper has no workbench or owner. CenterScreen follows the
    // pointer (possibly on another monitor); only the primary monitor is shared.
    internal static PopupWindow AdminConfirmation(string title,string detail,string action,
        string? alternative=null,bool defaultAction=false)
    {
        var window=Message(null,title,detail,action,alternative:alternative,defaultAction:defaultAction);
        var area=SystemParameters.WorkArea;
        window.ShowInTaskbar=true;
        window.Topmost=true;
        window.WindowStartupLocation=WindowStartupLocation.Manual;
        window.Width=Math.Min(window.Width,area.Width);
        window.MaxHeight=area.Height;
        window.Left=area.Left+(area.Width-window.Width)/2;
        window.Top=area.Top;
        window.Loaded+=(_,_)=>window.Top=area.Top+(area.Height-window.ActualHeight)/2;
        return window;
    }

    internal bool AlternativeChosen { get; private set; }

    private static PopupWindow Message(Window? owner, string title, string detail, string? action, string? icon = null,
        FrameworkElement? review = null,string? alternative=null,bool defaultAction=false)
    {
        var window = new PopupWindow(title, 465, owner);
        var body = new DockPanel { Margin = new(22,8,22,20) };
        window.Content = body;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new(0,16,0,0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        body.Children.Add(buttons);

        var dismiss = new Button { Content = action is null ? "确定" : "取消", IsDefault = !defaultAction, IsCancel = true };
        var focus=dismiss;
        CampusLink.UI.Glyph.SetIcon(dismiss, action is null ? "check" : "close");
        dismiss.Click += (_, _) => window.DialogResult = false;
        buttons.Children.Add(dismiss);
        if (alternative is not null)
        {
            var other=new Button {Content=alternative,Margin=new(8,0,0,0)};
            other.Click+=(_,_)=> { window.AlternativeChosen=true; window.DialogResult=true; };
            buttons.Children.Add(other);
        }
        if (action is not null)
        {
            var accept = new Button { Content = action, Margin = new(8,0,0,0),IsDefault=defaultAction };
            if (defaultAction) focus=accept;
            accept.SetResourceReference(StyleProperty, icon == "trash" ? "Destructive" : "Primary");
            if (icon is not null) CampusLink.UI.Glyph.SetIcon(accept, icon);
            accept.Click += (_, _) => window.DialogResult = true;
            buttons.Children.Add(accept);
        }

        var message = new TextBox
        {
            Text = detail, TextWrapping = TextWrapping.Wrap, IsReadOnly = true, Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new(0), Padding = new(0), MinHeight = 0, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        message.SetResourceReference(ForegroundProperty, "Soft");
        System.Windows.Automation.AutomationProperties.SetName(message, "提示内容");
        body.Children.Add(message);
        if (review is not null)
        {
            DockPanel.SetDock(message, Dock.Top);
            body.Children.Add(review);
        }
        window.Loaded += (_, _) => focus.Focus();
        return window;
    }
}
