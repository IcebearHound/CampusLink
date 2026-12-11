namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    private void LoadAppTaskbar(Session s,RemoteAppTaskbar bar)
    {
        if (!IsCurrent(s) || s.Phase!=Phase.Viewing || EndIfExpired(s)) return;
        if (s.AppTaskbar!=bar) s.AppTaskbar?.Collapse();
        CloseAppPicker(s);
        s.AppTaskbar=bar;
        var id=s.AppCatalogId=Guid.NewGuid();
        s.AppPickerStarted=clock.GetTimestamp();
        s.AppEntries=[];
        Send(s,DesktopMessage.AppListRequest,id.ToByteArray());
    }

    private static void ClearAppTaskbar(Session s)
    {
        s.AppTaskbar=null;
        s.AppCatalogId=Guid.Empty;
        s.AppEntries=null;
    }

    private void PaintAppTaskbar(Session s,RemoteAppTaskbar bar,List<RemoteAppWindows.Entry> entries)
    {
        Guid catalog=s.AppCatalogId;
        var windows=appWindows.Values.Where(app=>app.Parent==s && app.AppChoice is not null)
            .OrderBy(app=>app.Started).ThenBy(app=>app.AppChoice!.Id).ToArray();
        var items=new List<RemoteAppTaskbar.Item>(windows.Length+entries.Count);
        foreach (var app in windows)
        {
            var entry=app.AppChoice!;
            items.Add(new(entry.Title,entry.App+" · 已打开",()=>
            {
                if (IsCurrent(app) && app.Viewer is { } viewer) DesktopActivation.Show(viewer);
                else bar.Refresh();
            },Active:app.Viewer?.IsActive==true));
        }
        bool restore=s.AppGroup || s.Streaming || s.Control;
        foreach (var entry in entries)
        {
            bool atLimit=windows.Length>=RemoteAppWindows.OpenLimit;
            string detail=entry.App+" · "+entry.Title+(atLimit ? " · 请先关闭一个远程应用" :
                entry.Minimized ? restore ? " · 已最小化" : " · 请先在对方电脑还原" : "");
            items.Add(new(entry.Title,detail,atLimit || entry.Minimized && !restore ? null : ()=>Open(entry)));
        }
        bar.SetItems(items.ToArray(),entries.Count==0 ? "没有其他可共享的应用" : null);

        void Open(RemoteAppWindows.Entry entry)
        {
            if (!IsCurrent(s) || s.AppTaskbar!=bar || s.AppCatalogId!=catalog ||
                clock.GetElapsedTime(s.AppPickerStarted)>TimeSpan.FromMinutes(1) ||
                appWindows.Count>=RemoteAppWindows.OpenLimit)
            {
                bar.Refresh();
                return;
            }
            PickAppWindows(s,catalog,[entry]);
            bar.Refresh(); // The host consumes each catalog once; next click uses a fresh snapshot.
        }
    }

    private void ShowAppShortcut(Session app,RemoteAppWindows.Entry choice)
    {
        if (!IsCurrent(app) || WorkspaceOwner is not { } workspace || app.Viewer is not { } owner ||
            app.Peer.ShortcutMailbox is not { } mailbox) return;
        var item=app.PinnedApp ?? new QuickAccessItem(Guid.NewGuid(),QuickAccessKind.RemoteApp,
            choice.Title+" · "+app.Peer.Name,mailbox,choice.App,choice.Title);
        var body=new StackPanel { Margin=new(20,8,20,18) };
        var popup=new PopupWindow("固定远程应用",480,owner) { Content=body };
        Caption(body,"快捷方式会连接同一台电脑并查找此应用。应用需在对方电脑打开，仍按原有权限请求共享。");
        var hint=new TextBlock { Text="创建桌面或开始菜单快捷方式时，也会加入工作台。",
            TextWrapping=TextWrapping.Wrap,Margin=new(0,5,0,0) };
        hint.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        body.Children.Add(hint);
        var actions=Buttons(body);
        ActionButton(actions,"加入工作台",()=>Save("workbench"));
        ActionButton(actions,"桌面快捷方式…",()=>Save("desktop"));
        ActionButton(actions,"添加到开始菜单",()=>Save("start"));
        popup.ShowDialog();

        void Save(string place)
        {
            if (!IsCurrent(app) || workspace.PinQuickAccess(item) is not { } saved ||
                RemoteDeviceShortcut.ForApp(saved) is not { } shortcut) return;
            try
            {
                if (place=="start")
                {
                    var label=shortcut.AddToStart(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
                    hint.Text=$"已添加「{label}」。在开始菜单中右键此项，选择「更多 → 固定到任务栏」。";
                }
                else if (place=="desktop")
                {
                    hint.Text=shortcut.Save(popup) ? "已创建桌面快捷方式，也已加入工作台。" : "已加入工作台。";
                }
                else hint.Text="已加入工作台的「快捷访问」。";
                app.PinnedApp=saved;
                RemoteDesktopTaskbar.SetShortcut(owner,shortcut);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                hint.Text="已加入工作台，但无法写入 Windows 快捷方式。请检查保存位置后重试。";
            }
        }
    }

    private void ReturnFromApp(Session app)
    {
        if (!IsCurrent(app)) return;
        var root=app.Parent ?? app;
        if (!root.App)
        {
            ActivateDesktop(root);
            return;
        }
        var peer=root.Peer;
        var mode=WorkspaceOwner is not null && StreamingBlocker(peer) is null ? Mode.Streaming : Mode.Screen;
        End(root,showReport:false);
        Request(peer,mode);
    }
}
