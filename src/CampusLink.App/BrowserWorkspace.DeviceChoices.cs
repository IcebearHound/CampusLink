using System.Windows.Automation;
using System.Windows.Media;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private static ListBox DeviceChoices(string name)
    {
        var list=new ListBox
        {
            MaxHeight=237, Margin=new(0,6,0,4), Background=Brushes.Transparent,
            BorderThickness=new(0), Padding=new(0), SelectionMode=SelectionMode.Single
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list,ScrollBarVisibility.Auto);
        AutomationProperties.SetName(list,name);
        return list;
    }

    internal sealed class DeviceChoiceItem : ListBoxItem
    {
        private readonly TextBlock secondary=new() { TextWrapping=TextWrapping.Wrap };

        internal DeviceChoiceItem(string title,string detail,string symbol)
        {
            var row=new DockPanel();
            var icon=IconTile(symbol,34);
            icon.Margin=new(0,0,10,0);
            icon.VerticalAlignment=VerticalAlignment.Center;
            row.Children.Add(icon);
            var copy=new StackPanel();
            row.Children.Add(copy);
            var heading=new TextBlock { Text=title,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap };
            heading.SetResourceReference(TextBlock.ForegroundProperty,"Ink");
            copy.Children.Add(heading);
            secondary.SetResourceReference(FrameworkElement.StyleProperty,"Low");
            copy.Children.Add(secondary);
            Content=row;
            SetResourceReference(FrameworkElement.StyleProperty,"DeviceChoiceItem");
            AutomationProperties.SetName(this,title);
            SetDetail(detail);
        }

        internal void SetDetail(string detail)
        {
            if (secondary.Text==detail) return;
            secondary.Text=detail;
            AutomationProperties.SetHelpText(this,detail);
        }
    }
}
