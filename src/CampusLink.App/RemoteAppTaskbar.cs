using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

// Local controls: none of these mouse or keyboard events go to the remote application.
internal sealed class RemoteAppTaskbar : DockPanel
{
    internal sealed record Item(string Title,string Detail,Action? Open,bool Active=false);

    private readonly StackPanel items=new() { Orientation=Orientation.Horizontal };
    private readonly ScrollViewer list;
    private readonly Button toggle;
    private readonly Action<RemoteAppTaskbar>? load;
    private readonly Action<RemoteAppTaskbar> clear;

    internal RemoteAppTaskbar(Action<RemoteAppTaskbar>? load,Action<RemoteAppTaskbar> clear,
        Action returnToDesktop,bool desktopOpen,Action? shortcuts)
    {
        this.load=load;
        this.clear=clear;
        SetResourceReference(BackgroundProperty,"Rail");
        toggle=Button("远程任务栏","devices",()=>
        {
            if (list!.Visibility==Visibility.Visible) Collapse();
            else
            {
                list.Visibility=Visibility.Visible;
                toggle!.Content="收起任务栏";
                Refresh();
            }
        });
        toggle.Visibility=load is null ? Visibility.Collapsed : Visibility.Visible;
        toggle.HorizontalAlignment=HorizontalAlignment.Left;
        var desktop=Button(desktopOpen ? "返回远程桌面" : "切到远程桌面","monitor",returnToDesktop);
        desktop.ToolTip=desktopOpen ? "还原正在连接的远程桌面，保留应用窗口。" :
            "结束当前应用共享，再向同一台电脑请求远程桌面。";
        var controls=new DockPanel { Margin=new(5,3,5,3) };
        if (shortcuts is not null)
        {
            var pin=Button(null,"pin",shortcuts);
            AutomationProperties.SetName(pin,"远程应用快捷入口");
            pin.ToolTip="远程应用快捷入口";
            SetDock(pin,Dock.Right);
            controls.Children.Add(pin);
        }
        SetDock(desktop,Dock.Right);
        controls.Children.Add(desktop);
        controls.Children.Add(toggle);
        SetDock(controls,Dock.Bottom);
        Children.Add(controls);

        list=new ScrollViewer
        {
            Content=items,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility=ScrollBarVisibility.Disabled,Visibility=Visibility.Collapsed,
            Margin=new(5,3,5,0)
        };
        AutomationProperties.SetName(list,"远程应用列表");
        list.PreviewMouseWheel+=(_,e)=>
        {
            list.ScrollToHorizontalOffset(list.HorizontalOffset-e.Delta);
            e.Handled=true;
        };
        Children.Add(list);
    }

    internal void Collapse()
    {
        list.Visibility=Visibility.Collapsed;
        toggle.Content="远程任务栏";
        clear(this);
    }

    internal void Refresh()
    {
        if (list.Visibility!=Visibility.Visible) return;
        SetItems([],"正在读取应用…",allowRefresh:false);
        load?.Invoke(this);
    }

    internal void SetItems(Item[] entries,string? status=null,bool allowRefresh=true)
    {
        items.Children.Clear();
        if (allowRefresh)
        {
            var refresh=Button(null,"history",Refresh);
            refresh.ToolTip="刷新远程任务栏";
            AutomationProperties.SetName(refresh,"刷新远程任务栏");
            items.Children.Add(refresh);
        }
        foreach (var entry in entries)
        {
            var label=new TextBlock { Text=entry.Title,TextTrimming=TextTrimming.CharacterEllipsis,MaxWidth=148 };
            var button=Button(label,"window",entry.Open);
            button.ToolTip=entry.Detail;
            ToolTipService.SetShowOnDisabled(button,true);
            AutomationProperties.SetName(button,entry.Title);
            if (entry.Active) button.SetResourceReference(StyleProperty,"Primary");
            items.Children.Add(button);
        }
        if (status is not null)
        {
            var text=new TextBlock { Text=status,Margin=new(8,0,8,0),VerticalAlignment=VerticalAlignment.Center };
            text.SetResourceReference(StyleProperty,"Low");
            AutomationProperties.SetLiveSetting(text,AutomationLiveSetting.Polite);
            items.Children.Add(text);
        }
        list.ScrollToLeftEnd();
    }

    private static Button Button(object? label,string icon,Action? click)
    {
        var button=new Button { Content=label,IsEnabled=click is not null,Margin=new(0,0,3,0),Padding=new(7,4,7,4) };
        button.SetResourceReference(StyleProperty,"Quiet");
        Glyph.SetIcon(button,icon);
        if (click is not null) button.Click+=(_,_)=>click();
        return button;
    }
}
