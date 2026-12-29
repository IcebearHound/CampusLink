using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpGen.Runtime;

namespace CampusLink.App;

internal sealed partial class RemoteDesktop
{
    private void OfferApp(Session s)
    {
        if (!RemoteAppCapture.Supported)
        {
            Send(s,DesktopMessage.AppUnavailable,[2]);
            End(s,send:false);
            return;
        }
        s.AppForeground=RemoteAppWindows.Foreground;
        if (TrustAppRead(s))
        {
            _=Watch(s);
            ShareAppList(s,null,control:false);
            return;
        }
        var window=requests.Create("远程应用请求",out var body,444);
        s.Window=window;
        Caption(body,s.Peer.Wire.SupportsRemoteAppTaskbar
            ? $"「{s.Peer.Name}」想查看应用。允许后，对方可在本次会话中通过远程任务栏查看已打开的窗口标题，并选择要共享的窗口。"
            : $"「{s.Peer.Name}」想查看你当前打开的应用。允许后，对方可以看到窗口标题并选择要共享的窗口。");
        var control=new CheckBox { Content="同时允许操作所选应用的鼠标和键盘",IsEnabled=DesktopInputTarget.CanControl,Margin=new(0,5,0,6) };
        if (s.AppGroup)
        {
            Caption(body,"选中的应用会被还原，并尝试切到前台。也会显示应用弹窗及 Windows 允许捕获的网络、权限提示。");
            body.Children.Add(control);
        }
        else Caption(body,"当前连接仅支持观看单个应用。");
        Caption(body,"不会共享整个桌面、文件或剪贴板。");
        var buttons=Buttons(body);
        ActionButton(buttons,"拒绝",()=>End(s,decline:true));
        ActionButton(buttons,"允许选择窗口",()=>ShareAppList(s,body,s.AppGroup && control.IsChecked==true),primary:true);
        window.Closed+=(_,_)=> { if (s.Window==window) End(s,decline:s.Phase==Phase.Approval,close:false); };
        requests.Show(window);
        if (s.Peer.Wire.SupportsRequestReceipt) TrySend(s.Peer,s.Id,DesktopMessage.RequestReceived);
        _=Watch(s);
    }

    private bool TrustAppRead(Session s)
    {
        try
        {
            if (s.Peer.AutomaticIdentity is { } identity && allowTrustedApps?.Invoke(identity)==true)
            {
                s.AutomaticMailbox=identity.Mailbox;
                return s.AppAutoRead=true;
            }
            if (Trusted?.Find(s.VerifiedKey) is { } grant)
            {
                var display=System.Windows.Forms.Screen.AllScreens.FirstOrDefault(m=>DesktopInputTarget.MonitorIdentity(m)==grant.Display);
                if (display is null) return false;
                s.SharedArea=display.Bounds;
                return s.AppAutoRead=true;
            }
            if (Trusted?.FindStream(s.VerifiedKey) is not null &&
                System.Windows.Forms.Screen.PrimaryScreen is { } primary)
            {
                s.SharedArea=primary.Bounds;
                s.AppUsesStreamGrant=true;
                return s.AppAutoRead=true;
            }
        }
        catch (IOException ex) { notify(ex.Message); }
        return false;
    }

    private void ShareAppList(Session s,StackPanel? body,bool control)
    {
        if (session!=s || s.Phase!=Phase.Approval || EndIfExpired(s)) return;
        if (!DesktopInputTarget.IsInteractiveDesktop()) { End(s,"当前 Windows 会话无法共享应用。",decline:true); return; }

        // HWNDs and process identities stay on the host. Only this approved snapshot can be picked.
        var targets=RemoteAppWindows.List(s.AppForeground,s.AppGroup && !s.AppAutoRead,s.SharedArea,
            s.AppGroup ? RemoteAppWindows.CatalogLimit : RemoteAppWindows.Limit);
        if (targets.Length==0)
        {
            Send(s,DesktopMessage.AppUnavailable,[0]);
            End(s,"没有可共享的窗口，请先打开一个应用。",send:false);
            return;
        }
        if (body is not null)
        {
            body.Children.Clear();
            Caption(body,$"「{s.Peer.Name}」正在从你允许的列表中选择窗口。");
            ActionButton(Buttons(body),"取消共享",()=>End(s));
        }
        else if (!ShowSharingStatus(s,null,false,"正在共享应用")) return;
        s.AppTargets=targets;
        s.Phase=Phase.AppPicking;
        s.Control=control;
        s.LastHeard=clock.GetTimestamp();
        if (s.AppGroup) SendAppCatalog(s,s.Id,targets);
        else Send(s,DesktopMessage.AppCatalog,JsonSerializer.SerializeToUtf8Bytes(targets.Select(t=>t.Entry).ToArray()));
    }

    private void OpenAppPicker(Session s,QuickAccessItem? shortcut=null)
    {
        bool initial=s.App && s.Phase==Phase.Requesting;
        if (!IsCurrent(s) || !initial && s.Phase!=Phase.Viewing) return;
        if (s.AppPicker is { } existing && shortcut is null) { existing.Activate(); return; }
        CloseAppPicker(s);
        s.AppTaskbar?.Collapse();
        s.AppShortcut=shortcut;
        int limit=s.Peer.Wire.SupportsRemoteAppWindows ? RemoteAppWindows.OpenLimit-appWindows.Count : 1;
        if (limit<=0) { notify("已打开最多数量的远程应用，请先关闭一个窗口。"); return; }
        Guid catalog=initial ? s.Id : Guid.NewGuid();
        s.AppCatalogId=catalog;
        s.AppEntries=[];
        s.AppPickerStarted=clock.GetTimestamp();
        var picker=s.AppPicker=new RemoteAppPicker(s.Peer.Name,limit,
            entries=>
            {
                if (s.Peer.Wire.SupportsRemoteAppWindows) PickAppWindows(s,catalog,entries);
                else PickApp(s,entries[0]);
            },()=>s.AppPicker?.Close(),restore:s.App || s.Streaming || s.Control);
        if (initial) s.Window=picker;
        picker.Closed+=(_,_) =>
        {
            if (s.AppPicker!=picker) return;
            s.AppPicker=null;
            s.AppEntries=null;
            s.AppCatalogId=Guid.Empty;
            if (s.App && s.Window==picker) End(s,close:false);
        };
        picker.Show();
        if (!initial) Send(s,DesktopMessage.AppListRequest,catalog.ToByteArray());
    }

    private static void CloseAppPicker(Session s)
    {
        var picker=s.AppPicker;
        s.AppPicker=null;
        s.AppEntries=null;
        s.AppCatalogId=Guid.Empty;
        if (s.Window==picker) s.Window=null;
        picker?.Close();
    }

    private void PickApp(Session s,RemoteAppWindows.Entry entry)
    {
        if (session!=s || s.Phase!=Phase.AppPicking || EndIfExpired(s)) return;
        s.AppChoice=entry;
        s.Phase=Phase.AppOpening;
        s.LastHeard=clock.GetTimestamp();
        Span<byte> id=stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(id,entry.Id);
        Send(s,DesktopMessage.AppPick,id);
    }

    private bool AppSignal(Session s,DesktopMessage kind,ReadOnlyMemory<byte> body)
    {
        if (s.Peer.Wire.SupportsRemoteAppWindows && AppWindowSignal(s,kind,body.Span)) return true;
        if (!s.App || s.AppGroup || s.Parent is not null) return false;
        if (kind==DesktopMessage.AppCatalog)
        {
            if (s.AppInitiator && s.Phase==Phase.Requesting && !body.IsEmpty)
            {
                var entries=ReadAppCatalog(body.Span);
                if (entries is null) { End(s,"对方发送的应用列表无效。"); return true; }
                s.Phase=Phase.AppPicking;
                s.LastHeard=clock.GetTimestamp();
                PresentAppChoices(s,s.Id,entries);
            }
        }
        else if (kind==DesktopMessage.AppPick)
        {
            if (!s.AppInitiator && s.Phase==Phase.AppPicking && body.Length==sizeof(int) && s.AppTargets is { } options)
            {
                if (EndIfExpired(s)) return true;
                int choice=BinaryPrimitives.ReadInt32LittleEndian(body.Span);
                var target=options.FirstOrDefault(t=>t.Entry.Id==choice);
                if (target is not null) _=HostApp(s,target);
            }
        }
        else if (kind==DesktopMessage.AppStarted)
        {
            if (s.AppInitiator && s.Phase==Phase.AppOpening && s.AppChoice is { } choice &&
                body.Length is 0 or RemoteAppWindows.IconBytes && !EndIfExpired(s))
                ShowAppViewer(s,choice,body.IsEmpty ? null : body.ToArray());
        }
        else if (kind==DesktopMessage.AppPaused)
        {
            if (s.AppInitiator && s.Phase==Phase.Viewing && body.IsEmpty) s.Viewer?.AppPaused();
        }
        else if (kind==DesktopMessage.AppUnavailable)
        {
            if (s.AppInitiator && body.Length==1 && body.Span[0]<=2)
                End(s,body.Span[0] switch
                {
                    0=>"对方当前没有可共享的应用窗口。",
                    2=>"对方电脑不支持 Windows 应用窗口采集。",
                    _=>"目标应用已关闭或无法继续共享，请重新选择。"
                },send:false);
        }
        else return false;
        return true;
    }

    internal static RemoteAppWindows.Entry[]? ReadAppCatalog(ReadOnlySpan<byte> body,int maxId=RemoteAppWindows.Limit,bool empty=false)
    {
        try
        {
            var entries=JsonSerializer.Deserialize<RemoteAppWindows.Entry[]>(body);
            return entries is { Length:<=RemoteAppWindows.Limit } && (empty || entries.Length>0) &&
                entries.All(x=>x is not null && x.Id>0 && x.Id<=maxId &&
                    x.App is {Length:>0 and <=RemoteAppWindows.NameLimit} &&
                    x.Title is {Length:>0 and <=RemoteAppWindows.TitleLimit}) &&
                entries.Select(x=>x.Id).Distinct().Count()==entries.Length ? entries : null;
        }
        catch (JsonException) { return null; }
    }

    private void PresentAppChoices(Session s,Guid catalog,RemoteAppWindows.Entry[] entries)
    {
        var shortcut=s.AppShortcut;
        s.AppShortcut=null;
        bool restore=s.App || s.Control || s.Streaming;
        if (shortcut?.FindApp(entries,restore) is { } selected)
        {
            if (s.Peer.Wire.SupportsRemoteAppWindows) PickAppWindows(s,catalog,[selected],shortcut);
            else
            {
                s.PinnedApp=shortcut;
                PickApp(s,selected);
            }
            return;
        }
        s.AppPicker?.ShowEntries(entries);
        if (shortcut is not null) s.AppPicker?.SetStatus("找不到唯一匹配的已固定窗口。请确认应用已在对方电脑打开，或从列表中选择。");
    }

    private void ShowAppViewer(Session s,RemoteAppWindows.Entry choice,byte[]? icon)
    {
        var parent=s.Parent;
        var pinned=s.PinnedApp ?? preferences?.Options.QuickAccess.FirstOrDefault(entry=>entry.Mailbox==s.Peer.ShortcutMailbox && entry.Matches(choice));
        var launcher=pinned is null ? null : RemoteDeviceShortcut.ForApp(pinned);
        var taskbar=new RemoteAppTaskbar(
            parent is not null && s.Peer.Wire.SupportsRemoteAppTaskbar ? bar=>LoadAppTaskbar(parent,bar) : null,
            bar=> { if (parent?.AppTaskbar==bar) ClearAppTaskbar(parent); },
            ()=>ReturnFromApp(s),parent is { App:false },shortcuts:WorkspaceOwner is not null &&
                KnownDeviceCrypto.IsAddress(s.Peer.ShortcutMailbox) ? ()=>ShowAppShortcut(s,choice) : null);
        var viewer=new DesktopViewer(s.Peer.Name,input=>SendInput(s,input),_=>false,()=>End(s),_=>{},_=>{},_=>{},
            (choice.Title,"CampusLink.RemoteApp."+s.Id.ToString("N"),RemoteAppWindows.BadgedIcon(icon)),
            focusApp:s.Control ? RequestFocus : null,shortcut:launcher,taskbar:taskbar);
        var picker=s.Window;
        s.Window=s.Viewer=viewer;
        s.AppPicker=null;
        s.LastHeard=clock.GetTimestamp();
        s.Phase=Phase.Viewing;
        if (s.Parent is null) BeginMetrics(s);
        viewer.Closed+=(_,_) =>
        {
            taskbar.Collapse();
            if (s.Window==viewer) End(s,close:false);
        };
        viewer.DisplayPowerChanged+=awake=>
        {
            if (IsCurrent(s)) Send(s,DesktopMessage.ViewerDisplay,[(byte)(awake ? 1 : 0)]);
        };
        if (s.Control)
            viewer.Activated+=(_,_)=> { if (!viewer.AppIsPaused) RequestFocus(); };
        if (parent is not null)
        {
            viewer.ShowActivated=!appWindows.Values.Any(app=>app!=s && app.Viewer is not null);
            TileAppWindows(parent);
        }
        viewer.Accepted(s.Control,false);
        viewer.Show();
        picker?.Close();
        if (viewer.DisplayAwake==false) Send(s,DesktopMessage.ViewerDisplay,[0]);

        void RequestFocus()
        {
            if (IsCurrent(s) && s.Viewer?.DisplayAwake==true) Send(s,DesktopMessage.AppFocus);
        }
    }

    private bool AppWindowSignal(Session s,DesktopMessage kind,ReadOnlySpan<byte> body)
    {
        if (s.Parent is { } parent)
        {
            if (kind==DesktopMessage.AppStarted && s.AppInitiator && s.Phase==Phase.AppOpening &&
                body.Length is 1 or (1+RemoteAppWindows.IconBytes) && body[0]<=1 && !EndIfExpired(s))
            {
                s.Control=body[0]==1 && (parent.AppGroup || parent.Control || parent.Streaming);
                ShowAppViewer(s,s.AppChoice!,body.Length==1 ? null : body[1..].ToArray());
            }
            else if (kind==DesktopMessage.AppPaused && s.AppInitiator && s.Phase==Phase.Viewing &&
                body.Length==1 && (body[0]<=(byte)AppPause.OutsideScreen ||
                    s.Peer.Wire.SupportsRemoteAppTaskbar && body[0]==(byte)AppPause.Minimized))
                s.Viewer?.AppPaused((AppPause)body[0],parent.AppGroup ? null : ()=>ActivateDesktop(parent));
            else if (kind==DesktopMessage.AppUnavailable && s.AppInitiator && body.Length==1 && body[0]==1)
                End(s,"目标应用已关闭或无法继续共享。",send:false);
            else if (kind==DesktopMessage.AppFocus && !s.AppInitiator && s.Control && s.Phase==Phase.Hosting &&
                body.IsEmpty && DesktopInputTarget.IsInteractiveDesktop() && s.Stream?.ViewerAwake==true)
                _=FocusApp(parent,s);
            else return false;
            return true;
        }
        if (kind==DesktopMessage.AppListRequest && (!s.App || s.AppGroup && s.Peer.Wire.SupportsRemoteAppTaskbar) &&
            s.Phase==Phase.Hosting && body.Length==16)
        {
            var catalog=new Guid(body);
            if (catalog!=Guid.Empty)
            {
                var active=appWindows.Values.Select(app=>app.AppTarget?.Handle).ToHashSet();
                bool includeMinimized=!s.AppAutoRead;
                var targets=RemoteAppCapture.Supported && DesktopInputTarget.IsInteractiveDesktop() && (s.AppGroup || s.SharedArea is not null)
                    ? RemoteAppWindows.List(RemoteAppWindows.Foreground,includeMinimized,s.SharedArea,RemoteAppWindows.CatalogLimit)
                        .Where(target=>!active.Contains(target.Handle)).ToArray() : [];
                SendAppCatalog(s,catalog,targets);
            }
            return true;
        }
        if (kind==DesktopMessage.AppCatalog && body.Length>17 && s.AppEntries is { } entries &&
            s.AppCatalogId==new Guid(body[..16]) && body[16]<=1 &&
            (s.Phase==Phase.Viewing && (s.AppPicker is not null || s.AppTaskbar is not null) ||
                s.AppGroup && s.Phase==Phase.Requesting && s.AppPicker is not null))
        {
            var batch=ReadAppCatalog(body[17..],RemoteAppWindows.CatalogLimit,empty:body[16]==1);
            if (batch is null || entries.Count+batch.Length>RemoteAppWindows.CatalogLimit ||
                batch.Any(x=>entries.Any(old=>old.Id==x.Id)))
            {
                if (s.AppTaskbar is { } bar)
                {
                    s.AppEntries=null;
                    bar.SetItems([],"应用列表无效，请刷新。");
                }
                else if (s.App && s.Phase!=Phase.Viewing) End(s,"对方发送的应用列表无效。");
                else { CloseAppPicker(s); notify("对方发送的应用列表无效。"); }
                return true;
            }
            entries.AddRange(batch);
            if (body[16]==1)
            {
                s.AppEntries=null;
                if (s.Phase==Phase.Requesting) s.Phase=Phase.AppPicking;
                s.LastHeard=clock.GetTimestamp();
                if (s.AppTaskbar is { } bar) PaintAppTaskbar(s,bar,entries);
                else PresentAppChoices(s,s.AppCatalogId,entries.ToArray());
            }
            return true;
        }
        if (kind==DesktopMessage.AppPick && body.Length>=36 &&
            (s.Phase==Phase.Hosting && (!s.App || s.AppGroup && s.Peer.Wire.SupportsRemoteAppTaskbar) ||
                s.AppGroup && s.Phase==Phase.AppPicking && !s.AppInitiator))
        {
            AcceptAppWindows(s,body);
            return true;
        }
        if (kind==DesktopMessage.AppUnavailable && s.AppGroup && s.AppInitiator && s.Phase==Phase.Requesting && body.Length==1)
        {
            End(s,body[0]==2 ? "对方电脑不支持 Windows 应用窗口采集。" : "对方当前没有可共享的应用窗口。",send:false);
            return true;
        }
        return false;
    }

    private void SendAppCatalog(Session s,Guid catalog,RemoteAppWindows.Target[] targets)
    {
        s.AppTargets=targets;
        s.AppCatalogId=catalog;
        s.AppPickerStarted=clock.GetTimestamp();
        var batches=targets.Select(target=>target.Entry).Chunk(RemoteAppWindows.Limit).ToArray();
        if (batches.Length==0) batches=[[]];
        for (int i=0;i<batches.Length;i++)
        {
            var json=JsonSerializer.SerializeToUtf8Bytes(batches[i]);
            var body=new byte[17+json.Length];
            catalog.TryWriteBytes(body);
            body[16]=(byte)(i==batches.Length-1 ? 1 : 0);
            json.CopyTo(body,17);
            if (!Send(s,DesktopMessage.AppCatalog,body)) return;
        }
    }

    private void PickAppWindows(Session s,Guid catalog,RemoteAppWindows.Entry[] entries,QuickAccessItem? pinned=null)
    {
        if (!IsCurrent(s) || s.AppCatalogId!=catalog || EndIfExpired(s)) return;
        var body=new byte[16+20*entries.Length];
        catalog.TryWriteBytes(body);
        if (s.AppPicker is { } picker) s.AppWorkArea=picker.WorkArea;
        CloseAppPicker(s);
        if (s.AppGroup && s.Phase==Phase.AppPicking)
        {
            s.Phase=Phase.Viewing;
            BeginMetrics(s);
        }
        for (int i=0;i<entries.Length;i++)
        {
            var app=new Session(s.Peer,Guid.NewGuid(),Phase.AppOpening,clock.GetTimestamp(),Mode.App,s)
                { AppInitiator=true,AppChoice=entries[i],PinnedApp=pinned };
            appWindows.TryAdd(app.Id,app);
            var item=body.AsSpan(16+20*i,20);
            BinaryPrimitives.WriteInt32LittleEndian(item,entries[i].Id);
            app.Id.TryWriteBytes(item[4..]);
            _=Watch(app);
        }
        Send(s,DesktopMessage.AppPick,body);
    }

    private void AcceptAppWindows(Session s,ReadOnlySpan<byte> body)
    {
        var picks=body[16..];
        if (picks.Length%20!=0 || picks.Length/20>RemoteAppWindows.OpenLimit ||
            s.AppCatalogId!=new Guid(body[..16]) || s.AppTargets is not { } targets ||
            clock.GetElapsedTime(s.AppPickerStarted)>TimeSpan.FromMinutes(1)) return;
        var requested=new List<(Guid Id,RemoteAppWindows.Target Target)>();
        for (;!picks.IsEmpty;picks=picks[20..])
        {
            int item=BinaryPrimitives.ReadInt32LittleEndian(picks);
            var id=new Guid(picks.Slice(4,16));
            var target=targets.FirstOrDefault(x=>x.Entry.Id==item);
            if (target is null || id==Guid.Empty || id==s.Id || appWindows.ContainsKey(id) ||
                requested.Any(x=>x.Id==id || x.Target==target)) return;
            requested.Add((id,target));
        }
        s.AppTargets=null;
        s.AppCatalogId=Guid.Empty;
        bool control=(s.Control || s.Streaming) && DesktopInputTarget.CanControl;
        bool openingGroup=s.AppGroup && s.Phase==Phase.AppPicking;
        if (openingGroup)
        {
            if (!s.AppAutoRead && !ShowSharingStatus(s,null,false,"正在共享应用",appControl:control)) return;
            s.Phase=Phase.Hosting;
            s.LastHeard=clock.GetTimestamp();
            s.Peer.LastRequest=0;
            BeginMetrics(s);
        }
        var added=new List<Session>();
        foreach (var (id,target) in requested)
        {
            if (appWindows.Count>=RemoteAppWindows.OpenLimit || !target.Shareable || !target.OnScreen(s.SharedArea) ||
                (s.AppAutoRead || !s.AppGroup && !control) && target.Minimized ||
                appWindows.Values.Any(app=>app.AppTarget?.Handle==target.Handle))
            {
                TrySend(s.Peer,id,DesktopMessage.AppUnavailable,[1]);
                continue;
            }
            var app=new Session(s.Peer,id,Phase.AppOpening,clock.GetTimestamp(),Mode.App,s)
                { AppTarget=target, Control=control, SharedArea=s.SharedArea };
            appWindows.TryAdd(id,app);
            added.Add(app);
        }
        if ((s.AppGroup && !s.AppAutoRead || control) && DesktopInputTarget.IsInteractiveDesktop())
        {
            foreach (var app in added.Skip(1)) app.AppTarget!.Restore();
            if (added.FirstOrDefault() is { } first) _=FocusApp(s,first);
        }
        foreach (var app in added)
        {
            _=Watch(app);
            _=HostApp(app,app.AppTarget!);
        }
        if (openingGroup && added.Count==0) End(s,"没有可共享的选中窗口。",send:false);
    }

    private async Task FocusApp(Session parent,Session app)
    {
        if (app.AppTarget is not { } target || !target.Shareable || !target.OnScreen(app.SharedArea)) return;
        if (parent.ActiveApp!=app)
        {
            parent.Input?.Release();
            parent.ActiveApp?.Input?.Release();
            parent.ActiveApp=app;
        }
        if (RemoteAppWindows.SystemPrompt(RemoteAppWindows.Foreground) is not null) return;
        if (target.Minimized)
        {
            // Retrying from the backdrop can post another restore if Windows ignored the first one.
            target.Restore();
            if (app.AppRestoring) return;
            app.AppRestoring=true;
            var ct=app.Life.Token;
            try
            {
                long started=clock.GetTimestamp();
                while (parent.ActiveApp==app && target.Shareable && target.Minimized &&
                    clock.GetElapsedTime(started)<TimeSpan.FromSeconds(8))
                    await Task.Delay(40,ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            finally { app.AppRestoring=false; }
        }
        // Restoration is asynchronous; check the current selection and desktop again before raising it.
        if (IsCurrent(app) && parent.ActiveApp==app && target.Available && target.OnScreen(app.SharedArea) &&
            DesktopInputTarget.IsInteractiveDesktop() && RemoteAppWindows.SystemPrompt(RemoteAppWindows.Foreground) is null)
            target.Activate();
    }

    private static bool ActivateDesktop(Session s)
    {
        if (s.StreamViewer is { StreamClosed:false } stream) stream.ActivateStream();
        else if (s.Viewer is { } desktop) DesktopActivation.Show(desktop);
        else return false;
        return true;
    }

    private void TileAppWindows(Session parent)
    {
        var viewers=appWindows.Values.Where(app=>app.Parent==parent && app.Viewer is not null)
            .OrderBy(app=>app.Started).ThenBy(app=>app.AppChoice!.Id).Select(app=>app.Viewer!).ToArray();
        if (viewers.Length<2) return;
        var tiles=AppTiles(parent.AppWorkArea,viewers.Length);
        for (int i=0;i<viewers.Length;i++) viewers[i].TileApp(tiles[i]);
    }

    internal static Rect[] AppTiles(Rect area,int count)
    {
        int columns=Math.Clamp((int)Math.Round(Math.Sqrt(count*area.Width/area.Height)),1,count);
        int rows=(count+columns-1)/columns;
        double height=area.Height/rows;
        var tiles=new Rect[count];
        for (int i=0;i<count;i++)
        {
            int row=i/columns;
            double width=area.Width/Math.Min(columns,count-row*columns);
            tiles[i]=new(area.Left+i%columns*width,area.Top+row*height,width,height);
        }
        return tiles;
    }

    private static void CloseAppWindow(Session s,bool send,bool close)
    {
        s.Life.Cancel();
        s.Video.Dispose();
        s.Input?.Release();
        if (send) TrySend(s.Peer,s.Id,DesktopMessage.End);
        var viewer=s.Viewer;
        s.Window=null;
        if (close) viewer?.Close();
        s.Life.Dispose();
    }

    private async Task HostApp(Session s,RemoteAppWindows.Target target)
    {
        s.Phase=Phase.AppOpening;
        s.LastHeard=clock.GetTimestamp();
        s.AppTargets=null;
        var ct=s.Life.Token;
        try
        {
            // The approved window may still be minimized while Windows processes SW_RESTORE.
            // Open its viewer now; the capture loop supplies a pause reason until a fresh frame arrives.
            if (!target.Shareable || (s.Parent is null && !target.Available) || !DesktopInputTarget.IsInteractiveDesktop())
                throw new IOException("应用窗口已不可用。");
            var icon=await Task.Run(()=>RemoteAppWindows.ReadIcon(target),ct);
            if (!IsCurrent(s) || EndIfExpired(s)) return;
            if (!target.Exists) throw new IOException("应用窗口已关闭。");
            if (s.Parent is null && !s.AppAutoRead && !ShowSharingStatus(s,null,false,"正在共享应用："+target.Entry.Title)) return;
            if (s.Control) s.Input=new DesktopInputTarget(default);
            var metrics=s.Parent is null ? BeginMetrics(s) : s.Parent.AppGroup ? s.Parent.Metrics : null;
            var stream=s.Stream=new DesktopStream(metrics:metrics);
            s.Phase=Phase.Hosting;
            s.LastHeard=clock.GetTimestamp();
            s.Peer.LastRequest=0;
            byte[] started=s.Parent is null ? icon ?? [] : [(byte)(s.Control ? 1 : 0), .. icon ?? []];
            if (!Send(s,DesktopMessage.AppStarted,started)) return;
            await Task.Factory.StartNew(()=>stream.RunWindow(target,s.Peer.Wire,s.Id,ct,s.SharedArea,
                s.Parent is { } parent ? ()=>parent.ActiveApp==s : null,s.Control),
                CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ExternalException or SharpGenException or InvalidOperationException or ArgumentException)
        {
            if (!IsCurrent(s)) return;
            System.Diagnostics.Debug.WriteLine(ex);
            Send(s,DesktopMessage.AppUnavailable,[1]);
            End(s,"应用窗口已关闭或无法继续共享。",send:false);
        }
    }
}
