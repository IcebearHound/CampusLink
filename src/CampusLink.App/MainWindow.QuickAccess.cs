using System.Windows.Automation;
using CampusLink.UI;

namespace CampusLink.App;

public partial class MainWindow
{
    private bool editQuickAccess;

    private void RenderQuickAccess()
    {
        var empty=state.Options.QuickAccess.Count==0;
        // Only the single Add action belongs beside the sticky tabs. Pinned
        // shortcuts can span many rows and must scroll with the page instead.
        Panel place=empty ? WorkbenchToolbar : WorkspacePage;
        if (QuickAccessHost.Parent!=place)
        {
            ((Panel)QuickAccessHost.Parent).Children.Remove(QuickAccessHost);
            place.Children.Insert(0,QuickAccessHost);
        }
        if (empty)
        {
            var add=QuickButton("添加快捷访问","pin",ChooseQuickAccess);
            add.ToolTip="把常用设备、远程桌面或文件区固定到工作台";
            add.Margin=new(0);
            add.VerticalAlignment=VerticalAlignment.Center;
            AutomationProperties.SetName(add,"添加快捷访问");
            QuickAccessHost.Content=add;
            return;
        }

        var header=new DockPanel();
        var actions=new StackPanel { Orientation=Orientation.Horizontal };
        DockPanel.SetDock(actions,Dock.Right);
        actions.Children.Add(QuickButton("添加","plus",ChooseQuickAccess));
        actions.Children.Add(QuickButton(editQuickAccess ? "完成" : "管理","settings",()=>
        {
            editQuickAccess=!editQuickAccess;
            RenderQuickAccess();
        }));
        header.Children.Add(actions);
        header.Children.Add(CardHeading("快捷访问","pin"));
        var layout=new StackPanel { Children={header} };
        var rows=new WrapPanel { Margin=new(0,5,0,0) };
        foreach (var item in state.Options.QuickAccess)
        {
            if (!editQuickAccess)
            {
                var button=QuickButton(item.Name,QuickIcon(item.Kind),()=>_=OpenQuickAccess(item));
                button.SetResourceReference(StyleProperty,"Control");
                button.SetResourceReference(BackgroundProperty,"Inset");
                button.Padding=new(10,6,10,6);
                button.Margin=new(0,0,6,6);
                button.MaxWidth=244;
                button.Content=new TextBlock { Text=item.Name,TextTrimming=TextTrimming.CharacterEllipsis };
                button.ToolTip=item.Name;
                AutomationProperties.SetName(button,item.Name);
                rows.Children.Add(button);
            }
            else
            {
                var first=QuickButton(null,"pin",()=>MoveShortcutFirst(item));
                first.IsEnabled=item!=state.Options.QuickAccess[0];
                first.ToolTip="移到最前";
                AutomationProperties.SetName(first,"移到最前 "+item.Name);
                var remove=QuickButton(null,"close",()=>RemoveQuickAccess(item));
                AutomationProperties.SetName(remove,"移除 "+item.Name);
                remove.ToolTip="移除 "+item.Name;
                var label=new TextBlock { Text=item.Name,MaxWidth=222,TextTrimming=TextTrimming.CharacterEllipsis,
                    VerticalAlignment=VerticalAlignment.Center,Margin=new(10,0,6,0),ToolTip=item.Name };
                var edit=new Border { Margin=new(0,0,7,6),CornerRadius=new(8),Padding=new(0,2,0,0),
                    Child=new StackPanel { Orientation=Orientation.Horizontal,Children={label,first,remove} } };
                edit.SetResourceReference(Border.BackgroundProperty,"Inset");
                rows.Children.Add(edit);
            }
        }
        layout.Children.Add(rows);
        var card=new Border { Child=layout,Padding=new(14,10,14,9),Margin=new(0,0,0,11) };
        card.SetResourceReference(StyleProperty,"Card");
        QuickAccessHost.Content=card;
    }

    private void ChooseQuickAccess()
    {
        var options=new List<QuickAccessItem>
        {
            new(Guid.NewGuid(),QuickAccessKind.Files,"本机文件"),
            new(Guid.NewGuid(),QuickAccessKind.Activity,"传输活动"),
            new(Guid.NewGuid(),QuickAccessKind.RemoteAccess,"远程访问设置")
        };
        options.AddRange(browser.GroupFileShortcuts);
        try { options.AddRange(browser.DeviceShortcuts()); }
        catch (IOException ex) { ToastMessage(ex.Message); }
        options.RemoveAll(item=>state.Options.QuickAccess.Any(item.SameTarget));
        if (options.Count==0) { ToastMessage("可添加的入口已全部添加；远程应用可在其窗口中固定。"); return; }

        var list=new ListBox { MaxHeight=310,ItemsSource=options,DisplayMemberPath=nameof(QuickAccessItem.Name),SelectedIndex=0 };
        AutomationProperties.SetName(list,"可添加的快捷访问");
        var hint=new TextBlock { Text="设备、远程桌面和文件区可从这里添加；远程应用请从它的窗口固定。",TextWrapping=TextWrapping.Wrap,Margin=new(0,0,0,8) };
        hint.SetResourceReference(StyleProperty,"Low");
        var body=new StackPanel { Margin=new(20,8,20,16),Children={hint,list} };
        var popup=new PopupWindow("添加快捷访问",440,this) { Content=body };
        var add=QuickButton("添加到工作台","plus",()=>
        {
            if (list.SelectedItem is QuickAccessItem item && PinQuickAccess(item) is not null) popup.Close();
        });
        add.IsDefault=true;
        add.SetResourceReference(StyleProperty,"Primary");
        add.HorizontalAlignment=HorizontalAlignment.Right;
        add.Margin=new(0,9,0,0);
        body.Children.Add(add);
        popup.ShowDialog();
    }

    internal QuickAccessItem? PinQuickAccess(QuickAccessItem item)
    {
        if (state.Options.QuickAccess.FirstOrDefault(item.SameTarget) is { } saved) return saved;
        if (!state.SaveQuickAccess([..state.Options.QuickAccess,item])) return null;
        RenderQuickAccess();
        return item;
    }

    private void MoveShortcutFirst(QuickAccessItem item)
    {
        if (state.SaveQuickAccess([item,..state.Options.QuickAccess.Where(entry=>entry.Id!=item.Id)]))
        {
            RenderQuickAccess();
            QuickAccessHost.BringIntoView();
        }
    }

    private void RemoveQuickAccess(QuickAccessItem item)
    {
        if (item.Kind==QuickAccessKind.RemoteApp &&
            !PopupWindow.Confirm(this,"移除远程应用快捷访问","从工作台移除后，已创建的桌面或任务栏快捷方式也将失效。","移除","trash"))
            return;
        if (!state.SaveQuickAccess(state.Options.QuickAccess.Where(entry=>entry.Id!=item.Id).ToList())) return;
        if (state.Options.QuickAccess.Count==0) editQuickAccess=false;
        RenderQuickAccess();
    }

    internal Task OpenQuickApp(Guid id)
    {
        if (state.Options.QuickAccess.FirstOrDefault(item=>item.Id==id && item.Kind==QuickAccessKind.RemoteApp) is { } item)
            return OpenQuickAccess(item);
        DesktopActivation.Show(this);
        ToastMessage("找不到这个远程应用快捷方式，请在远程应用窗口重新创建。");
        return Task.CompletedTask;
    }

    private async Task OpenQuickAccess(QuickAccessItem item)
    {
        switch (item.Kind)
        {
            case QuickAccessKind.Device when item.Mailbox is { } device:
                await browser.OpenQuickDevice(device);
                break;
            case QuickAccessKind.Desktop when item.Mailbox is { } desktop:
                await browser.OpenSavedRemoteDesktopAsync(desktop);
                break;
            case QuickAccessKind.RemoteApp when item.Mailbox is { } remoteApp:
                await browser.OpenSavedRemoteDesktopAsync(remoteApp,item);
                break;
            case QuickAccessKind.RemoteAccess:
                browser.OpenRemoteAccessSettings();
                break;
            case QuickAccessKind.Activity:
                ShowActivity();
                break;
            case QuickAccessKind.Files:
                ShowFiles();
                if (item.Group is not { } group) ShowGroupCard(LocalCard);
                else if (!browser.ShowQuickGroupFiles(group)) ToastMessage("此文件区所在的设备组已移除。");
                break;
        }
    }

    private static string QuickIcon(QuickAccessKind kind) => kind switch
    {
        QuickAccessKind.Device=>"devices",QuickAccessKind.Files=>"folder",QuickAccessKind.Activity=>"history",
        QuickAccessKind.RemoteApp=>"window",_=>"monitor"
    };

    private static Button QuickButton(string? label,string icon,Action action)
    {
        var button=new Button { Content=label,Margin=new(0,0,5,3),Padding=new(7,4,7,4) };
        button.SetResourceReference(StyleProperty,"Quiet");
        Glyph.SetIcon(button,icon);
        button.Click+=(_,_)=>action();
        return button;
    }
}
