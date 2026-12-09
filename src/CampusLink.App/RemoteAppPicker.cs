using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed class RemoteAppPicker : Window
{
    private readonly TextBlock status;
    private readonly ListBox list;
    private readonly Button open=new() { Content="打开窗口",IsDefault=true,IsEnabled=false,Margin=new(8,0,0,0) };

    internal RemoteAppPicker(string peer,Action<RemoteAppWindows.Entry> pick,Action cancel)
    {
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
            Visibility=Visibility.Collapsed,BorderThickness=new(0),Padding=new(0),Background=System.Windows.Media.Brushes.Transparent };
        list.SetResourceReference(Control.ForegroundProperty,"Ink");
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(list,"可共享的应用窗口");
        list.SelectionChanged+=(_,_)=>open.IsEnabled=list.SelectedItem is ListBoxItem;
        list.MouseDoubleClick+=(_,e)=>
        {
            if (e.OriginalSource is DependencyObject child && ItemsControl.ContainerFromElement(list,child) is ListBoxItem)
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
            if (!open.IsEnabled || list.SelectedItem is not ListBoxItem { Tag: RemoteAppWindows.Entry entry }) return;
            open.IsEnabled=false;
            list.IsEnabled=false;
            SetStatus("正在打开远程窗口…");
            pick(entry);
        }
    }

    internal void SetStatus(string value) => status.Text=value;

    internal void ShowEntries(RemoteAppWindows.Entry[] entries)
    {
        SetStatus("选择一个窗口。仅观看，不共享桌面或其他窗口。");
        foreach (var entry in entries)
        {
            var title=new TextBlock { Text=entry.Title,TextTrimming=TextTrimming.CharacterEllipsis,FontWeight=FontWeights.SemiBold };
            var name=new TextBlock { Text=entry.App,TextTrimming=TextTrimming.CharacterEllipsis };
            name.SetResourceReference(StyleProperty,"Low");
            var tile=new Border { Width=30,Height=30,Margin=new(0,0,10,0),VerticalAlignment=VerticalAlignment.Center,
                Child=new Glyph { Kind="window",Width=16,Height=16 } };
            tile.SetResourceReference(StyleProperty,"IconTile");
            DockPanel.SetDock(tile,Dock.Left);
            var row=new DockPanel { Children={tile,new StackPanel { Children={title,name} }} };
            var item=new ListBoxItem { Content=row,Tag=entry,ToolTip=entry.Title };
            item.SetResourceReference(StyleProperty,"DeviceChoiceItem");
            AutomationProperties.SetName(item,entry.Title+" · "+entry.App);
            list.Items.Add(item);
        }
        list.Visibility=Visibility.Visible;
        list.SelectedIndex=0;
        list.Focus();
    }
}
