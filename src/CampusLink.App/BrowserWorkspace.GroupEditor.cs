using System.Windows.Automation;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private void EditGroups()
    {
        var content=new StackPanel { Margin=new(20,8,20,20) };
        var window=new PopupWindow("编辑设备组",430,main) { Content=content };
        content.Children.Add(MainWindow.CardHeading("设备组","devices"));
        Caption(content,"点选一个组可重命名。点选多组可一起删除。名称只在本机使用。");
        var list=DeviceChoices("选择设备组");
        list.SelectionMode=SelectionMode.Multiple;
        content.Children.Add(list);
        var empty=new TextBlock { Text="还没有设备组",Margin=new(0,8,0,8) };
        content.Children.Add(empty);
        var actions=Actions(content);
        Button rename=null!, delete=null!;
        DialogButton(actions,"新建","plus",()=>{ var group=NewGroup(); Render([group]); });
        rename=DialogButton(actions,"重命名","edit",()=>{
            if (Selection() is [var group] && RenameGroup(group,window)) Render([group]);
        });
        delete=DialogButton(actions,"删除所选","trash",()=>{
            if (DeleteGroups(Selection(),window)) Render([]);
        });
        delete.SetResourceReference(FrameworkElement.StyleProperty, "Caution");
        DialogButton(actions,"完成","check",window.Close,true).IsCancel=true;
        list.SelectionChanged+=(_,_)=>Update();
        Render(room is { } group ? [group] : []);
        window.ShowDialog();

        Room[] Selection()=>list.SelectedItems.Cast<ListBoxItem>().Select(i=>(Room)i.Tag).Where(rooms.Contains).ToArray();
        void Update()
        {
            var count=Selection().Length;
            rename.IsEnabled=count==1;
            delete.IsEnabled=count>0;
        }
        void Render(Room[] selected)
        {
            list.Items.Clear();
            foreach (var entry in rooms)
            {
                var item=new DeviceChoiceItem(entry.Name,$"{entry.Members.Count(Ready)} 台已连接设备","devices")
                    { Tag=entry };
                list.Items.Add(item);
                item.IsSelected=selected.Contains(entry);
            }
            Show(empty,rooms.Count==0);
            Update();
        }
    }

    private bool RenameGroup(Room group, Window owner)
    {
        if (!rooms.Contains(group)) return false;
        var body=new StackPanel { Margin=new(20,8,20,20) };
        var form=new PopupWindow("重命名设备组",380,owner) { Content=body };
        body.Children.Add(MainWindow.CardHeading("重命名设备组","edit"));
        var input=new TextBox { Text=group.Name,MaxLength=48, Margin=new(0,8,0,4) };
        AutomationProperties.SetName(input,"设备组名称");
        body.Children.Add(input);
        var actions=Actions(body);
        DialogButton(actions,"取消","close",form.Close).IsCancel=true;
        var save=DialogButton(actions,"保存","check",()=>form.DialogResult=true,true);
        save.IsDefault=true;
        input.TextChanged+=(_,_)=>save.IsEnabled=!string.IsNullOrWhiteSpace(input.Text);
        form.Loaded+=(_,_)=>{ input.Focus(); input.SelectAll(); };
        if (form.ShowDialog()!=true || !rooms.Contains(group) || string.IsNullOrWhiteSpace(input.Text)) return false;
        group.CustomName=input.Text.Trim();
        StoreGroups();
        Refresh();
        return true;
    }

    private bool DeleteGroups(Room[] groups, Window owner)
    {
        if (groups.Length==0 || !PopupWindow.Confirm(owner,
            groups.Length==1 ? "删除「"+groups[0].Name+"」？" : $"删除所选的 {groups.Length} 个设备组？",
            "仍在这些组的设备将断开连接。文件可在设置 → 文件与数据 → 设备组文件位置找回。","删除","trash")) return false;
        foreach (var group in groups) LeaveRoom(group);
        return true;
    }
}
