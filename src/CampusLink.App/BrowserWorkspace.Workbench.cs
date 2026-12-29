using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using CampusLink.UI;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private const string DeviceDragFormat="CampusLink.DeviceRow";
    private readonly Dictionary<Room,WorkbenchCard> workbenchCards=[];
    private RoomPeer? draggedPeer;

    private sealed record WorkbenchCard(Border Surface, TextBlock Title, TextBlock Status, StackPanel Devices, WorkspaceBrowser Files, Button Select)
    {
        public (RoomPeer Peer,string Name,string State,bool Ready,bool Desktop)[] Rows=[];
        public SavedRow[] Offline=[];
    }

    internal bool HasGroups => rooms.Count>0;
    internal int OnlineGroups => rooms.Count(g=>g.Members.Any(Ready));
    internal WorkspaceFiles? WorkspaceFor(object? group) => group switch
    {
        null => main.SharedFiles,
        Room target when rooms.Contains(target) => target.Files,
        _ => null
    };
    internal string WorkspaceName(object? group) => group is Room target ? $"「{target.Name}」的工作区" : "本机文件";
    internal Func<IReadOnlyList<Source>,Task>? CaptureGroupSender(object? group,Window? owner)
    {
        if (group is not Room target || !rooms.Contains(target)) return null;
        var peers=target.Members.Where(Ready).ToArray();
        return peers.Length==0 ? null : items=>SendToGroup(target,items,owner,peers);
    }

    internal IEnumerable<QuickAccessItem> GroupFileShortcuts =>
        rooms.Select(group=>new QuickAccessItem(Guid.NewGuid(),QuickAccessKind.Files,group.Name+" · 共享文件",Group:group.Id));

    internal IEnumerable<FileSearchArea> GroupSearchAreas =>
        workbenchCards.Select(pair=>new FileSearchArea(pair.Key.Name,pair.Key.Files,pair.Value.Files));

    internal bool ShowQuickGroupFiles(Guid id)
    {
        var group=rooms.FirstOrDefault(room=>room.Id==id);
        if (group is null || !workbenchCards.TryGetValue(group,out var card)) return false;
        main.ShowGroupCard(card.Files);
        return true;
    }

    internal void RefreshWorkbenchFiles()
    {
        foreach (var card in workbenchCards.Values) card.Files.Refresh();
    }

    internal bool FocusFileSearch(WorkspaceBrowser local)
    {
        var focused=workbenchCards.Values.FirstOrDefault(c=>c.Surface.IsKeyboardFocusWithin);
        if (focused is not null) return focused.Files.FocusSearch();
        if (local.IsKeyboardFocusWithin) return local.FocusSearch();
        return (room is not null && workbenchCards.TryGetValue(room,out var card) && card.Files.FocusSearch())
            || local.FocusSearch() || workbenchCards.Values.Any(c=>c.Files.FocusSearch());
    }

    internal void CreateWorkbenchGroup()
    {
        var group=NewGroup();
        if (workbenchCards.TryGetValue(group,out var card)) main.ShowGroupCard(card.Surface);
    }

    internal void RenderWorkbench(Panel host)
    {
        if (draggedPeer is not null) return; // Keep insertion targets in place while WPF runs the drag loop.
        foreach (var old in workbenchCards.Keys.Where(g=>!rooms.Contains(g)).ToArray())
        {
            host.Children.Remove(workbenchCards[old].Surface);
            workbenchCards.Remove(old);
        }
        foreach (var group in rooms)
        {
            if (!workbenchCards.TryGetValue(group,out var card))
            {
                card=MakeWorkbenchCard(group);
                workbenchCards.Add(group,card);
                host.Children.Add(card.Surface);
            }
            var online=group.Members.Count(Ready);
            var offline=SavedOffline(group).ToArray();
            card.Title.Text=group.Name;
            card.Select.Visibility=rooms.Count>1 && group!=room ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(card.Select, "设为当前组："+group.Name);
            card.Select.ToolTip="将小组件和本机文件的发送目标切换为「"+group.Name+"」";
            card.Surface.SetResourceReference(Border.BorderBrushProperty,rooms.Count>1 && group==room ? "HeroLine" : "Line");
            card.Status.Text=(group==room ? "当前组 · " : "")+(online>0 ? $"{online} 台已连接" :
                group.Starting ? "正在准备邀请" : group.Pending.Length>0 ? $"{group.Pending.Length} 个加入请求" :
                offline.Any(row=>row.Progress is not null) ? "正在重连" : "暂无在线设备");
            card.Title.ToolTip=group.Name;
            card.Status.SetResourceReference(TextBlock.ForegroundProperty,online>0 ? "Success" : "Soft");
            AutomationProperties.SetName(card.Surface,"设备组 "+group.Name);
            card.Files.CanSend(online>0,group.Name);
            var rows=group.Members.Where(p=>!p.Ended || p.Pairing?.Mailbox is null).Select(p=>(p,p.Name,p.State,Ready(p),p.Desktop is not null)).ToArray();
            if (card.Devices.Children.Count>0 && rows.SequenceEqual(card.Rows) && offline.SequenceEqual(card.Offline)) continue;
            card.Rows=rows;
            card.Offline=offline;
            card.Devices.Children.Clear();
            if (rows.Length==0 && offline.Length==0)
            {
                var hint=Text("添加设备，或将其他组的设备拖到这里。",13,"Soft");
                hint.TextWrapping=TextWrapping.Wrap;
                hint.VerticalAlignment=VerticalAlignment.Center;
                card.Devices.Children.Add(new Border { Padding=new(4,8,6,8),Child=hint });
            }
            foreach (var (peer,_,_,_,_) in rows) card.Devices.Children.Add(WorkbenchDevice(group,peer));
            foreach (var entry in offline) card.Devices.Children.Add(OfflineDevice(group,entry));
        }
    }

    private WorkbenchCard MakeWorkbenchCard(Room group)
    {
        var body=new StackPanel();
        var card=new Border { Child=body,Margin=new(0,0,0,13) };
        card.SetResourceReference(FrameworkElement.StyleProperty,"Card");
        card.Padding=new(15);
        AcceptDeviceDrop(card,group,null,highlight:true);

        var header=new DockPanel { Margin=new(0,0,0,12) };
        body.Children.Add(header);
        var actions=new StackPanel { Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center };
        DockPanel.SetDock(actions,Dock.Right);
        var select=WorkbenchButton("设为当前","check",()=>
        {
            if (!rooms.Contains(group) || group==room) return;
            room=group;
            Refresh();
            main.ToastMessage("已切换到「"+group.Name+"」，小组件和本机文件将使用这个组。");
        });
        actions.Children.Add(select);
        var invite=WorkbenchButton("添加设备","plus",()=>OpenAddDevice(group));
        invite.SetResourceReference(FrameworkElement.StyleProperty,"AccentAction");
        invite.Margin=new(5,0,6,0);
        actions.Children.Add(invite);
        actions.Children.Add(WorkbenchButton(null,"lock",()=>OpenGroupTrust(group),"设备组信任"));
        actions.Children.Add(WorkbenchButton(null,"settings",()=>OpenGroupSettings(group),"设备组设置"));
        header.Children.Add(actions);
        var tile=IconTile("devices");
        tile.Margin=new(0,0,9,0);
        DockPanel.SetDock(tile,Dock.Left);
        header.Children.Add(tile);
        var heading=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
        header.Children.Add(heading);
        var title=Text("",18,"Ink",strong:true);
        title.TextTrimming=TextTrimming.CharacterEllipsis;
        var status=Text("",13,"Soft");
        status.Margin=new(0,2,0,0);
        heading.Children.Add(title);
        heading.Children.Add(status);

        var grid=new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width=new(4,GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width=new(16) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width=new(5,GridUnitType.Star) });
        body.Children.Add(grid);

        var workspace=new StackPanel();
        var drop=new Border { Child=workspace,CornerRadius=new(10),Padding=new(10,8,10,8),BorderThickness=new(1) };
        drop.SetResourceReference(Border.BackgroundProperty,"Inset");
        drop.SetResourceReference(Border.BorderBrushProperty,"Line");
        main.EnableFileDrop(drop,()=>group);
        grid.Children.Add(drop);
        var workspaceHeader=new DockPanel { Margin=new(0,0,0,2) };
        var filesActions=new StackPanel { Orientation=Orientation.Horizontal };
        DockPanel.SetDock(filesActions,Dock.Right);
        var add=new ContextMenu();
        Menu(add,"添加文件",async ()=>await main.PickForGroupAsync(false,main,group));
        Menu(add,"添加文件夹",async ()=>await main.PickForGroupAsync(true,main,group));
        var import=WorkbenchButton(null,"plus",()=>add.IsOpen=true,"添加到共享工作区");
        add.PlacementTarget=import;
        add.Placement=PlacementMode.Bottom;
        import.ContextMenu=add;
        filesActions.Children.Add(import);
        filesActions.Children.Add(WorkbenchButton(null,"external",()=>main.OpenWorkspace(group.Files),"打开组文件夹"));
        workspaceHeader.Children.Add(filesActions);
        var fileTitle=Text("共享工作区",15,"Ink",strong:true);
        fileTitle.VerticalAlignment=VerticalAlignment.Center;
        workspaceHeader.Children.Add(fileTitle);
        workspace.Children.Add(workspaceHeader);
        var files=new WorkspaceBrowser(main,group.Files,()=>CaptureGroupSender(group,main),pageSize:5,compact:true,
            pickFiles:()=>main.PickForGroupAsync(false,main,group));
        workspace.Children.Add(files);

        var side=new StackPanel();
        Grid.SetColumn(side,2);
        grid.Children.Add(side);
        var deviceTitle=Text("组内设备",15,"Ink",strong:true);
        deviceTitle.Margin=new(3,5,0,5);
        side.Children.Add(deviceTitle);
        var devices=new StackPanel();
        side.Children.Add(devices);
        return new(card,title,status,devices,files,select);
    }

    private FrameworkElement OfflineDevice(Room group,SavedRow saved)
    {
        var entry=saved.Device;
        var row=new DockPanel { Margin=new(0,4,0,2), MinHeight=32 };
        var reconnect=WorkbenchButton(null,"refresh",async ()=>
        {
            if (known.Find(entry.Mailbox!) is { } item) await Reconnect(item,group);
        },$"重连：{entry.Name}");
        reconnect.IsEnabled=saved.CanReconnect;
        DockPanel.SetDock(reconnect,Dock.Right);
        row.Children.Add(reconnect);
        AddDeviceStatus(row,entry.Name,saved.Progress ?? (entry.Paused ? "已断开" : "未连接"),
            saved.Progress is null ? "Soft" : "Accent");
        return row;
    }

    private static void AddDeviceStatus(DockPanel row,string deviceName,string label,string color)
    {
        var icon=IconTile("monitor",27);
        icon.Margin=new(2,0,7,0);
        row.Children.Add(icon);
        var status=Text(label,13,color);
        status.TextTrimming=TextTrimming.CharacterEllipsis;
        status.MaxWidth=215;
        status.ToolTip=label;
        status.Margin=new(8,0,8,0);
        status.VerticalAlignment=VerticalAlignment.Center;
        DockPanel.SetDock(status,Dock.Right);
        row.Children.Add(status);
        var name=Text(deviceName,13,color=="Soft" ? "Soft" : "Ink");
        name.VerticalAlignment=VerticalAlignment.Center;
        name.TextTrimming=TextTrimming.CharacterEllipsis;
        name.ToolTip=deviceName+" · "+label;
        row.Children.Add(name);
    }

    private static string DeviceState(RoomPeer peer,bool ready) =>
        !ready ? peer.State : peer.State=="已直连" ? "已连接" : "已连接 · "+peer.State;

    private FrameworkElement WorkbenchDevice(Room group,RoomPeer peer)
    {
        var line=new Border { Padding=new(2,1,0,1),BorderThickness=new(0,2,0,2),BorderBrush=Brushes.Transparent };
        AcceptDeviceDrop(line,group,peer);
        var row=new DockPanel { MinHeight=37 };
        line.Child=row;
        var actions=new StackPanel { Orientation=Orientation.Horizontal, VerticalAlignment=VerticalAlignment.Center };
        DockPanel.SetDock(actions,Dock.Right);
        row.Children.Add(actions);
        var remote=WorkbenchButton("远程连接","monitor",()=>ConnectRemote(peer),$"远程连接：{peer.Name}");
        bool ready=Ready(peer);
        remote.IsEnabled=ready;
        ToolTipService.SetShowOnDisabled(remote,true);
        if (!remote.IsEnabled) remote.ToolTip="设备未连接";
        actions.Children.Add(remote);
        actions.Children.Add(WorkbenchButton(null,"edit",()=>ConfigureDevice(peer),$"设备设置：{peer.Name}"));

        var grip=new Border { Width=23,Background=Brushes.Transparent,Cursor=CanMove(peer) ? Cursors.SizeAll : Cursors.Arrow,
            Child=new Glyph { Kind="grip",Width=15,Height=15 } };
        AutomationProperties.SetName(grip,"拖动："+peer.Name);
        grip.SetResourceReference(TextElement.ForegroundProperty,"Soft");
        if (CanMove(peer)) { grip.ToolTip="拖动排序或移动设备"; EnableDeviceDrag(grip,peer); }
        DockPanel.SetDock(grip,Dock.Left);
        row.Children.Add(grip);
        var tile=IconTile(peer.Desktop is not null ? "monitor" : "devices",30);
        tile.Margin=new(1,0,7,0);
        DockPanel.SetDock(tile,Dock.Left);
        row.Children.Add(tile);
        var label=new StackPanel { VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,5,0),ToolTip=peer.Name+" · "+peer.State };
        row.Children.Add(label);
        var name=Text(peer.Name,13,"Ink",strong:true);
        name.TextTrimming=TextTrimming.CharacterEllipsis;
        label.Children.Add(name);
        var state=Text(DeviceState(peer,ready),12,ready ? "Success" : "Soft");
        state.TextTrimming=TextTrimming.CharacterEllipsis;
        label.Children.Add(state);
        AutomationProperties.SetName(line,"设备 "+peer.Name);
        return line;
    }

    private static bool CanMove(RoomPeer peer) => Ready(peer) || peer.Ended;

    private bool Listed(RoomPeer peer) => rooms.Contains(peer.Group) && peer.Group.Members.Contains(peer);

    private void EnableDeviceDrag(Border handle,RoomPeer peer)
    {
        Point? start=null;
        handle.PreviewMouseLeftButtonDown+=(_,e)=>{
            start=handle.CaptureMouse() ? e.GetPosition(handle) : null;
            e.Handled=start.HasValue;
        };
        handle.LostMouseCapture+=(_,_)=>start=null;
        handle.PreviewMouseLeftButtonUp+=(_,_)=>handle.ReleaseMouseCapture();
        handle.PreviewMouseMove+=(_,e)=>{
            if (e.LeftButton!=MouseButtonState.Pressed) { start=null; return; }
            if (start is not { } origin || draggedPeer is not null || !CanMove(peer) || !Listed(peer)) return;
            var now=e.GetPosition(handle);
            if (Math.Abs(now.X-origin.X)<SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(now.Y-origin.Y)<SystemParameters.MinimumVerticalDragDistance) return;
            handle.ReleaseMouseCapture();
            draggedPeer=peer;
            try { DragDrop.DoDragDrop(handle,new DataObject(DeviceDragFormat,true),DragDropEffects.Move); }
            finally { draggedPeer=null; Refresh(); }
        };
    }

    private void AcceptDeviceDrop(Border surface,Room target,RoomPeer? anchor,bool highlight=false)
    {
        surface.AllowDrop=true;
        void Reset()
        {
            if (highlight) surface.SetResourceReference(Border.BorderBrushProperty,rooms.Count>1 && target==room ? "HeroLine" : "Line");
            else
            {
                surface.BorderBrush=Brushes.Transparent; surface.Background=Brushes.Transparent;
                surface.BorderThickness=new(0,2,0,2); surface.Padding=new(2,1,0,1);
            }
        }
        if (!highlight) Reset();
        surface.DragOver+=(_,e)=>{
            if (draggedPeer is not { } moving || !e.Data.GetDataPresent(DeviceDragFormat,false)) return;
            e.Handled=true;
            e.Effects=CanMove(moving) && Listed(moving) && rooms.Contains(target) && moving!=anchor
                ? DragDropEffects.Move : DragDropEffects.None;
            if (e.Effects==DragDropEffects.None) { Reset(); return; }
            if (!highlight)
            {
                surface.SetResourceReference(Border.BackgroundProperty,"Tint");
                if (e.GetPosition(surface).Y<surface.ActualHeight/2)
                    surface.BorderThickness=new(0,2,0,0);
                else surface.BorderThickness=new(0,0,0,2);
                // Maintain row size; only the edge nearest the insertion point is drawn.
                surface.Padding=surface.BorderThickness.Top>0 ? new(2,1,0,3) : new(2,3,0,1);
            }
            surface.SetResourceReference(Border.BorderBrushProperty,"Accent");
            main.ScrollWorkbenchDrag(e);
        };
        surface.DragLeave+=(_,e)=>{ if (e.Data.GetDataPresent(DeviceDragFormat,false)) Reset(); };
        surface.Drop+=(_,e)=>{
            if (draggedPeer is not { } moving || !e.Data.GetDataPresent(DeviceDragFormat,false)) return;
            Reset();
            e.Handled=true;
            e.Effects=MoveDevice(moving,target,anchor,e.GetPosition(surface).Y>=surface.ActualHeight/2)
                ? DragDropEffects.Move : DragDropEffects.None;
        };
    }

    private bool MoveDevice(RoomPeer peer,Room target,RoomPeer? anchor=null,bool after=true)
    {
        if (!Listed(peer) || !CanMove(peer) || !rooms.Contains(target) || peer==anchor ||
            anchor is not null && !target.Members.Contains(anchor)) return false;
        var source=peer.Group;
        source.Members.Remove(peer);
        target.Members.Insert(anchor is null ? target.Members.Count : target.Members.IndexOf(anchor)+(after ? 1 : 0),peer);
        if (source!=target)
        {
            peer.Group=target;
            if (!peer.Ended) peer.Engine.SetReceiveWorkspace(target.Files);
            else if (peer.Cloud)
            {
                // An already disconnected row can still be organized, without keeping mesh signaling alive.
                peer.Origin.Peers.Remove(peer.Member.Id);
                peer.Origin.RemovedCloudMembers.Add(peer.Member.Id);
                ReleaseRetiredIfEmpty(peer.Origin);
            }
            if (peer.Engine==transfers) primaryRoom=target;
            if (peer.Pairing is { } pair)
            {
                source.Pairings.Remove(pair);
                RecordPairing(peer);
            }
            main.ToastMessage($"已将「{peer.Name}」移到「{target.Name}」。");
        }
        Refresh();
        return true;
    }

    private void OpenGroupSettings(Room group)
    {
        var body=new StackPanel { Margin=new(20,8,20,20) };
        var popup=new PopupWindow("设备组设置",390,main) { Content=body };
        body.Children.Add(MainWindow.CardHeading(group.Name,"devices"));
        var actions=Actions(body);
        DialogButton(actions,"设为当前组","check",()=>{ room=group; popup.Close(); Refresh(); }).IsEnabled=room!=group;
        DialogButton(actions,"重命名","edit",()=>{ popup.Close(); RenameGroup(group,main); });
        DialogButton(actions,"删除设备组","trash",()=>{ popup.Close(); DeleteGroups([group],main); }).SetResourceReference(FrameworkElement.StyleProperty,"Caution");
        DialogButton(actions,"关闭","close",popup.Close,true).IsCancel=true;
        popup.ShowDialog();
    }

    private void ConfigureDevice(RoomPeer peer)
    {
        if (!Listed(peer)) return;
        var body=new StackPanel { Margin=new(20,8,20,20) };
        var popup=new PopupWindow("设备设置",420,main) { Content=body };
        body.Children.Add(MainWindow.CardHeading(peer.Name,"devices"));
        Caption(body,peer.Group.Name+" · "+peer.State);
        var actions=Actions(body);
        DialogButton(actions,"重命名","edit",()=>{ popup.Close(); RenameDevice(peer); });
        DialogButton(actions,"移动…","transfer",()=>{ popup.Close(); ChooseDevicePosition(peer); }).IsEnabled=CanMove(peer);
        DialogButton(actions,"移除设备","trash",()=>{
            popup.Close();
            if (PopupWindow.Confirm(main,$"移除「{peer.Name}」？","会断开这台设备的连接。已保存的文件不受影响。","移除","trash") && Listed(peer))
            { RemoveMember(peer); Refresh(); }
        }).SetResourceReference(FrameworkElement.StyleProperty,"Caution");
        DialogButton(actions,"关闭","close",popup.Close,true).IsCancel=true;
        popup.ShowDialog();
    }

    private void RenameDevice(RoomPeer peer)
    {
        var body=new StackPanel { Margin=new(20,8,20,20) };
        Caption(body,"名称只在本机的本次连接中使用。");
        var popup=new PopupWindow("重命名设备",385,main) { Content=body };
        var input=new TextBox { Text=peer.Name,MaxLength=48,Margin=new(0,8,0,4) };
        AutomationProperties.SetName(input,"设备名称");
        body.Children.Add(input);
        var actions=Actions(body);
        DialogButton(actions,"取消","close",popup.Close).IsCancel=true;
        var save=DialogButton(actions,"保存","check",()=>popup.DialogResult=true,true);
        save.IsDefault=true;
        input.TextChanged+=(_,_)=>save.IsEnabled=!string.IsNullOrWhiteSpace(input.Text);
        popup.Loaded+=(_,_)=>{ input.Focus(); input.SelectAll(); };
        if (popup.ShowDialog()==true && Listed(peer) && !string.IsNullOrWhiteSpace(input.Text))
        { peer.Alias=input.Text.Trim(); Refresh(); }
    }

    private void ChooseDevicePosition(RoomPeer peer)
    {
        if (!Listed(peer)) return;
        var body=new StackPanel { Margin=new(20,8,20,20) };
        var popup=new PopupWindow("移动设备",390,main) { Content=body };
        Caption(body,"选择设备组和插入位置。已有文件留在原组。");
        var groups=rooms.ToArray();
        var group=new ComboBox { ItemsSource=groups.Select(g=>g.Name).ToArray(),SelectedIndex=Array.IndexOf(groups,peer.Group),Margin=new(0,8,0,5) };
        var position=new ComboBox { Margin=new(0,0,0,5) };
        AutomationProperties.SetName(group,"目标设备组");
        AutomationProperties.SetName(position,"插入位置");
        body.Children.Add(group);
        body.Children.Add(position);
        RoomPeer[] anchors=[];
        void Positions()
        {
            anchors=groups[group.SelectedIndex].Members.Where(p=>p!=peer).ToArray();
            position.ItemsSource=anchors.Select(p=>"放在 "+p.Name+" 前面").Append("放在最后").ToArray();
            position.SelectedIndex=anchors.Length;
        }
        group.SelectionChanged+=(_,_)=>Positions();
        Positions();
        var actions=Actions(body);
        DialogButton(actions,"取消","close",popup.Close).IsCancel=true;
        DialogButton(actions,"移动","check",()=>popup.DialogResult=true,true).IsDefault=true;
        if (popup.ShowDialog()==true && !MoveDevice(peer,groups[group.SelectedIndex],anchors.ElementAtOrDefault(position.SelectedIndex),after:false))
            main.ToastMessage("设备组已变更，请重新选择移动位置。");
    }

    private static Border IconTile(string icon,int size=37)
    {
        var tile=new Border { Child=new Glyph { Kind=icon,Width=17,Height=17 },VerticalAlignment=VerticalAlignment.Center };
        tile.SetResourceReference(FrameworkElement.StyleProperty,"IconTile");
        tile.Width=tile.Height=size;
        return tile;
    }
    private static TextBlock Text(string text,int size,string color,bool strong=false)
    {
        var label=new TextBlock { Text=text,FontSize=size,FontWeight=strong ? FontWeights.SemiBold : FontWeights.Normal };
        label.SetResourceReference(TextBlock.ForegroundProperty,color);
        return label;
    }
    private static Button WorkbenchButton(string? label,string icon,Action click,string? name=null)
    {
        var button=new Button { Content=label,Padding=label is null ? new(6,4,6,4) : new(7,4,7,4),MinHeight=31,
            Margin=new(1,0,0,0),ToolTip=name ?? label };
        if (label is null) button.Width=31;
        button.SetResourceReference(FrameworkElement.StyleProperty,label=="远程连接" ? "Control" : "Quiet");
        Glyph.SetIcon(button,icon);
        AutomationProperties.SetName(button,name ?? label ?? icon);
        button.Click+=(_,_)=>click();
        return button;
    }
    private static void Menu(ContextMenu root,string label,Action click)
    {
        var item=new MenuItem { Header=label };
        item.Click+=(_,_)=>click();
        root.Items.Add(item);
    }
}
