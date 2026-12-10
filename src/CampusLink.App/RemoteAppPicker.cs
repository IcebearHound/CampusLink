using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed class RemoteAppPicker : Window
{
    private readonly TextBlock status;
    private readonly ListBox list;
    private readonly Button open=new() { Content="打开窗口",IsDefault=true,IsEnabled=false,Margin=new(8,0,0,0) };
    private readonly int limit;
    private readonly bool restore;

    internal RemoteAppPicker(string peer,int limit,Action<RemoteAppWindows.Entry[]> pick,Action cancel,bool restore=true)
    {
        this.limit=limit;
        this.restore=restore;
        Title="远程应用";
        Width=Math.Min(480,SystemParameters.WorkArea.Width);
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        ResizeMode=ResizeMode.CanMinimize;
        ShowInTaskbar=true;
        PopupWindow.ApplyChrome(this);
        Icon=RemoteDesktopTaskbar.CampusLinkIcon;

        var body=new StackPanel { Margin=new(22,8,22,20) };
        Content=body;
        var host=new TextBlock { Text=peer,FontSize=19,FontWeight=FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis };
        body.Children.Add(host);
        status=new TextBlock { Text="正在联系对方电脑…",Margin=new(0,5,0,12),TextWrapping=TextWrapping.Wrap };
        status.SetResourceReference(StyleProperty,"Low");
        AutomationProperties.SetLiveSetting(status,AutomationLiveSetting.Polite);
        body.Children.Add(status);

        list=new ListBox { MaxHeight=Math.Max(115,Math.Min(340,SystemParameters.WorkArea.Height-260)),
            SelectionMode=limit>1 ? SelectionMode.Multiple : SelectionMode.Single,
            Visibility=Visibility.Collapsed,BorderThickness=new(0),Padding=new(0),Background=Brushes.Transparent };
        list.SetResourceReference(Control.ForegroundProperty,"Ink");
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(list,"可共享的应用窗口");
        list.SelectionChanged+=(_,_)=>open.IsEnabled=list.SelectedItems.Count>0;
        list.MouseDoubleClick+=(_,e)=>
        {
            if (limit==1 && e.OriginalSource is DependencyObject child && ItemsControl.ContainerFromElement(list,child) is ListBoxItem)
                Pick();
        };
        body.Children.Add(list);

        var row=new StackPanel { Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new(0,12,0,0) };
        var back=new Button { Content="取消",IsCancel=true };
        back.Click+=(_,_)=>cancel();
        PreviewKeyDown+=(_,e)=> { if (e.Key==Key.Escape) { e.Handled=true; cancel(); } };
        row.Children.Add(back);
        open.SetResourceReference(StyleProperty,"Primary");
        Glyph.SetIcon(open,"window");
        open.Click+=(_,_)=>Pick();
        row.Children.Add(open);
        body.Children.Add(row);

        void Pick()
        {
            if (!open.IsEnabled) return;
            var entries=list.SelectedItems.Cast<ListBoxItem>().Select(item=>(RemoteAppWindows.Entry)item.Tag).ToArray();
            if (entries.Length>this.limit)
            {
                SetStatus($"本次最多打开 {this.limit} 个窗口，请减少选择。");
                return;
            }
            open.IsEnabled=false;
            list.IsEnabled=false;
            SetStatus("正在打开远程窗口…");
            pick(entries);
        }
    }

    internal void SetStatus(string value) => status.Text=value;

    internal Rect WorkArea
    {
        get
        {
            if (PresentationSource.FromVisual(this) is not HwndSource { CompositionTarget:{ } target } source)
                return SystemParameters.WorkArea;
            var area=System.Windows.Forms.Screen.FromHandle(source.Handle).WorkingArea;
            var transform=target.TransformFromDevice;
            return new(transform.Transform(new Point(area.Left,area.Top)),transform.Transform(new Point(area.Right,area.Bottom)));
        }
    }

    internal void ShowEntries(RemoteAppWindows.Entry[] entries)
    {
        SetStatus(entries.Length==0 ? "当前没有其他可共享窗口。" : limit>1
            ? $"点选一个或多个窗口（最多 {limit} 个）。键鼠功能取决于对方的授权。"
            : "请选择要打开的窗口。");
        foreach (var entry in entries)
        {
            var title=new TextBlock { Text=entry.Title,TextTrimming=TextTrimming.CharacterEllipsis,FontWeight=FontWeights.SemiBold };
            string detail=entry.Minimized ? entry.App+(restore ? " · 已最小化" : " · 请先在目标电脑还原") : entry.App;
            var name=new TextBlock { Text=detail,TextTrimming=TextTrimming.CharacterEllipsis };
            name.SetResourceReference(StyleProperty,"Low");
            var tile=new Border { Width=30,Height=30,Margin=new(0,0,10,0),VerticalAlignment=VerticalAlignment.Center,
                Child=new Glyph { Kind="window",Width=16,Height=16 } };
            tile.SetResourceReference(StyleProperty,"IconTile");
            DockPanel.SetDock(tile,Dock.Left);
            var row=new DockPanel { Children={tile,new StackPanel { Children={title,name} }} };
            var item=new ListBoxItem { Content=row,Tag=entry,ToolTip=entry.Title,IsEnabled=restore || !entry.Minimized };
            item.SetResourceReference(StyleProperty,"DeviceChoiceItem");
            AutomationProperties.SetName(item,entry.Title+" · "+detail);
            list.Items.Add(item);
        }
        list.Visibility=Visibility.Visible;
        if (limit==1 && entries.Length>0) list.SelectedIndex=0;
        list.Focus();
    }
}
