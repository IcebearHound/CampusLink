using System.ComponentModel;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CampusLink.App;

public partial class App : Application
{
    private Profile? profile;
    private RelayState? state;
    private MainWindow? main => MainWindow as MainWindow;
    private WidgetWindow? widget;
    private WidgetShortcuts? shortcuts;
    private ShellDragMonitor? dragMonitor;
    private bool dragReveal, dragLift;
    private Forms.NotifyIcon? tray;
    private Mutex? instance;
    private DesktopActivation? activation;
    private bool ownsInstance;
    private (bool Light, AccentScheme Accent) currentTheme = (true, AccentScheme.Blue);
    internal bool Quitting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--sync-installed-input"])
        {
            // Machine Setup has already obtained elevation. This role cannot
            // enable input, change grants, or select an external payload.
            Shutdown(TrustedInputSetup.UpdateWorker(TrustedInputProtocol.Sid));
            return;
        }
        if (e.Args.FirstOrDefault()==TrustedInputSetup.Switch)
        {
            Shutdown(e.Args switch
            {
                [_,var account,"enable" or "disable"] => TrustedInputSetup.Configure(account,e.Args[2]=="enable"),
                [_,var account,"refresh"] => TrustedInputSetup.UpdateWorker(account),
                [_,var account,"enroll",var key] => TrustedInputSetup.Configure(account,true,key),
                _ => 1
            });
            return;
        }
        if (e.Args.FirstOrDefault()==StreamInputHelper.Switch)
        {
            if (e.Args is [_,var pipe,var parent] && Guid.TryParseExact(pipe,"N",out var channel) &&
                int.TryParse(parent,out var pid) && pid>0)
                _=RunProtectedHelperAsync(()=>StreamInputHelper.RunAsync(channel,pid),false);
            else Shutdown(1);
            return;
        }
        if (e.Args.FirstOrDefault()==StreamFirewall.RepairSwitch)
        {
            // Do not join the desktop instance or start the network stack as administrator.
            Shutdown(e.Args is [_,var sid] ? StreamFirewall.RepairElevated(sid) : 1);
            return;
        }
        if (e.Args.FirstOrDefault() == "--repair-dhcpv6")
        {
            if (e.Args is ["--repair-dhcpv6", var nic] && Guid.TryParseExact(nic, "D", out var adapter))
                _ = RunNetworkRepairAsync(adapter);
            else Shutdown((int)Dhcpv6RepairResult.AdapterUnavailable);
            return;
        }
        if (e.Args is ["--maintenance-supervise", var supervisedVersion, var supervisedOperation, var parentId, var born, var userProfile] &&
            ProtectedMaintenance.Valid(supervisedVersion, supervisedOperation, out var supervisedTarget) &&
            int.TryParse(parentId, out var originalPid) && long.TryParse(born, out var originalStart))
        {
            _ = RunProtectedHelperAsync(() => ProtectedMaintenance.SuperviseAsync(supervisedTarget,
                supervisedOperation == "rollback", originalPid, originalStart, userProfile.Length == 0 ? null : userProfile), true);
            return;
        }
        if (e.Args is ["--maintenance-privileged", var nonce, var adminVersion, var adminOperation, ..] && e.Args.Length <= 5 &&
            Guid.TryParseExact(nonce, "N", out var pipeId) && ProtectedMaintenance.Valid(adminVersion, adminOperation, out var adminTarget))
        {
            _ = RunProtectedHelperAsync(() => ProtectedMaintenance.ApplyAsync(pipeId, adminTarget,
                adminOperation == "rollback", e.Args.ElementAtOrDefault(4)), false);
            return;
        }
        if (e.Args is ["--maintenance", var install, var operation] && Guid.TryParseExact(operation, "N", out var job))
        {
            _ = RunUpdateHelperAsync(install, job);
            return;
        }
        if (e.Args is ["--remove-workspace-entry"])
        {
            try
            {
                WorkspaceShellFolder.RemoveDefault();
                RetiredWorkspaceDrive.Remove(Path.Combine(Profile.DefaultRoot,"shared-workspace"));
                Shutdown();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { Shutdown(1); }
            return;
        }
        string? remoteDevice=RemoteDeviceShortcut.Parse(e.Args);
        var remoteApp=RemoteDeviceShortcut.ParseApp(e.Args);
        if (e.Args.FirstOrDefault()==RemoteDeviceShortcut.Switch && remoteDevice is null ||
            e.Args.FirstOrDefault()==RemoteDeviceShortcut.AppSwitch && remoteApp is null)
        { Shutdown(1); return; }
        try
        {
            var i = Array.IndexOf(e.Args, "--profile");
            string? sandbox = i >= 0 && i + 1 < e.Args.Length ? Path.GetFullPath(e.Args[i + 1]) : null;
            bool startInTray = e.Args.Contains("--tray");
            bool maintenanceStartup = e.Args.FirstOrDefault() is "--maintenance-probe" or "--maintenance-result";
            if (sandbox is null)
            {
                instance = new(false, @"Local\CampusLink.Desktop");
                ownsInstance = TryTakeInstance();
                if (!ownsInstance)
                {
                    if (maintenanceStartup || startInTray) { Shutdown(maintenanceStartup ? 1 : 0); return; }
                    if (DesktopActivation.RequestAsync(DesktopActivation.PipeName,remoteDevice,remoteApp).GetAwaiter().GetResult())
                    { Shutdown(); return; }
                    // The previous instance may have exited during the handoff.
                    ownsInstance = TryTakeInstance();
                    if (!ownsInstance) { Shutdown(1); return; }
                }
                activation = new(DesktopActivation.PipeName,mailbox=>Dispatcher.InvokeAsync(()=>Activate(mailbox)),
                    id=>Dispatcher.InvokeAsync(()=>ActivateApp(id)));
            }
            WindowTaskbar.InitializeProcess();
            profile = new Profile(sandbox);
            state = new RelayState(profile);
            ApplyAppearance();
            state.PropertyChanged += ThemeChanged;
            SystemEvents.UserPreferenceChanged += SystemAppearanceChanged;
            var workspace = new MainWindow(state);
            MainWindow = workspace;
            InitializeShortcuts();
            dragMonitor = new(DragChanged);
            dragMonitor.Enable(state.WidgetOnDrag);
            state.FileReceived += FileReceived;
            CreateTray();
            if (!startInTray) workspace.Show();
            else
            {
                // Initialize the main window handle for tray activation.
                _ = new System.Windows.Interop.WindowInteropHelper(workspace).EnsureHandle();
            }
            if (state.Options.WidgetShown && !startInTray) ShowWidget();
            workspace.StartCacheCleanup();
            workspace.BeginUpdateChecks();
            Task maintenance = Task.CompletedTask;
            if (e.Args.Length >= 3 && e.Args[0] is "--maintenance-probe" or "--maintenance-result" &&
                Guid.TryParseExact(e.Args[1], "N", out Guid id) && int.TryParse(e.Args[2], out int helper))
                maintenance = Dispatcher.InvokeAsync(() => FinishMaintenanceAsync(e.Args[0] == "--maintenance-probe", id, helper),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle).Task.Unwrap();
            if (sandbox is null) TrustedInputSetup.StartUpgrade(maintenance, message => state.Say(message));
            if (remoteDevice is not null)
                _=Dispatcher.InvokeAsync(()=>Activate(remoteDevice),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (remoteApp is { } idToOpen)
                _=Dispatcher.InvokeAsync(()=>ActivateApp(idToOpen),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            PopupWindow.Notice("CampusLink 无法启动",
                "本地设置无法读取。请备份本地 CampusLink 配置，再重新启动。\n" + ex.GetType().Name);
            Shutdown(1);
        }
    }

    private bool TryTakeInstance()
    {
        try { return instance!.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    private async Task RunUpdateHelperAsync(string install, Guid id)
    {
        try { await Maintenance.RunHelperAsync(install, id); }
        finally { Shutdown(); }
    }

    private async Task RunNetworkRepairAsync(Guid adapter)
    {
        var result = await Task.Run(() => NetworkDiagnostics.RepairAdapterAsync(adapter));
        Shutdown((int)result);
    }

    private async Task RunProtectedHelperAsync(Func<Task> role, bool supervisor)
    {
        if (supervisor)
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
        try { await role(); }
        catch (Exception ex) when (Maintenance.Expected(ex) || ex is ArgumentException or System.Security.SecurityException)
        {
            if (supervisor)
                Console.WriteLine(ProtectedMaintenance.Cancelled(ex) ? "cancelled" : "error:" + ex.Message.Replace('\r', ' ').Replace('\n', ' '));
        }
        finally { Shutdown(); }
    }

    internal string? UpdateProfile => profile is { IsDefault: false } local ? local.Root : null;

    private async Task FinishMaintenanceAsync(bool probe, Guid id, int helper)
    {
        if (probe)
        {
            try
            {
                if (main is not { IsVisible: true, IsLoaded: true }) throw new IOException("更新后的窗口未能启动。");
                Maintenance.ReadyForProbe(id);
            }
            catch (Exception ex) when (Maintenance.Expected(ex)) { Shutdown(2); return; }
        }
        try
        {
            var result = await Maintenance.CollectAsync(id, helper);
            main?.RefreshMaintenance();
            if (result is not null) state?.Say(result.Message);
        }
        catch (Exception ex) when (Maintenance.Expected(ex)) { state?.Say("更新后的暂存文件未能完全清理；当前程序仍可使用。"); }
    }

    internal bool RestartForUpdate(PreparedUpdate prepared)
    {
        if (Quitting || state is null || profile is null || (prepared.Rollback && main?.MaintenanceBusy == true)) return false;
        Maintenance.Start(prepared, profile.IsDefault ? null : profile.Root);
        Quitting = true;
        state.Options.LastUpdateCheck = DateTimeOffset.UtcNow;
        state.Save();
        Dispatcher.BeginInvoke(new Action(() => Shutdown()));
        return true;
    }

    private void ThemeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (state is null) return;
        if (e.PropertyName is nameof(RelayState.Appearance) or nameof(RelayState.Accent)) ApplyAppearance();
        if (e.PropertyName == nameof(RelayState.WidgetOnDrag)) dragMonitor?.Enable(state.WidgetOnDrag);
        if (e.PropertyName == nameof(RelayState.WidgetPosition)) widget?.MoveToCorner();
    }

    private void SystemAppearanceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (!Quitting && state?.Appearance == AppearanceMode.System) ApplyAppearance();
        });
    }

    private void ApplyAppearance()
    {
        bool useLight = WindowsAppearance.IsLight(state!.Appearance);
        if (currentTheme == (useLight, state.Accent)) return;
        Resources.MergedDictionaries[0] = WindowsAppearance.Palette(useLight, state.Accent);
        currentTheme = (useLight, state.Accent);
    }

    private void CreateTray()
    {
        using var source = GetResourceStream(new Uri("Assets/CampusLink.ico", UriKind.Relative))!.Stream;
        var icon = new System.Drawing.Icon(source);
        var menu = new TrayMenu(icon, ShowMain, () =>
        {
            if (widget?.IsVisible == true) HideWidget();
            else ShowWidget();
        }, Quit, () => (widget?.IsVisible == true, !SuppressRegularWidget),
            () => main?.Requests.Count ?? 0, () => main?.Requests.OpenLatest());
        tray = new Forms.NotifyIcon { Icon = icon, Text = "CampusLink", ContextMenuStrip = menu, Visible = true };
        tray.MouseDoubleClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowMain(); };
        if (main is { } workspace)
            workspace.Requests.Changed += () =>
            {
                int count = workspace.Requests.Count;
                if (tray is not null && !Quitting)
                    tray.Text = count > 0 ? $"CampusLink · {count} 项设备请求" : "CampusLink";
            };
    }

    internal void ShowMain()
    {
        if (!Quitting && main is { } workspace) DesktopActivation.Show(workspace);
    }

    private void Activate(string? mailbox)
    {
        if (Quitting) return;
        if (mailbox is null) ShowMain();
        else if (main is { } workspace) _=workspace.OpenSavedRemoteDesktopAsync(mailbox);
    }

    private void ActivateApp(Guid id)
    {
        if (!Quitting && main is { } workspace) _=workspace.OpenQuickApp(id);
    }

    private bool remoteViewFocused, restoreWidgetAfterRemote;
    private int openRemoteTransfers;
    private bool SuppressRegularWidget => remoteViewFocused || openRemoteTransfers>0;

    internal void SetRemoteViewFocus(bool active)
    {
        bool wasSuppressed=SuppressRegularWidget;
        remoteViewFocused=active;
        UpdateWidgetSuppression(wasSuppressed);
    }

    internal void RemoteTransferVisibilityChanged(bool open)
    {
        bool wasSuppressed=SuppressRegularWidget;
        openRemoteTransfers+=open ? 1 : -1;
        UpdateWidgetSuppression(wasSuppressed);
    }

    private void UpdateWidgetSuppression(bool wasSuppressed)
    {
        if (wasSuppressed==SuppressRegularWidget) return;
        if (SuppressRegularWidget)
        {
            restoreWidgetAfterRemote=widget?.IsVisible==true && !dragReveal;
            KeepWidgetAfterDrop();
            widget?.Hide();
        }
        else
        {
            if (restoreWidgetAfterRemote && !Quitting && widget is not null)
            {
                bool activation=widget.ShowActivated;
                widget.ShowActivated=false;
                widget.Show();
                widget.ShowActivated=activation;
                widget.SurfaceWithoutFocus();
            }
            restoreWidgetAfterRemote=false;
        }
    }

    internal void ShowWidget()
    {
        if (SuppressRegularWidget || state is null || main is null) return;
        widget ??= new(state, main);
        KeepWidgetAfterDrop();
        widget.Show();
        widget.Activate();
        state.Options.WidgetShown = true;
        state.Save();
    }

    internal void HideWidget()
    {
        KeepWidgetAfterDrop();
        widget?.Hide();
        if (state is not null) { state.Options.WidgetShown = false; state.Save(); }
    }

    internal bool WidgetDraggingOut => widget?.DraggingOut == true;

    private void DragChanged(bool active)
    {
        if (!active)
        {
            if (dragReveal && !Quitting) widget?.Hide();
            KeepWidgetAfterDrop();
            return;
        }
        if (SuppressRegularWidget || Quitting || state is null || main is null || main is { GuideVisible: true, IsVisible: true, WindowState: not WindowState.Minimized }) return;
        widget ??= new(state, main);
        dragLift = true;
        dragReveal = !widget.IsVisible;
        if (dragReveal) widget.PresentAtCorner(dragging:true);
        else widget.LiftForDrop();
    }

    internal void KeepWidgetAfterDrop()
    {
        if (!dragLift) return;
        dragReveal = dragLift = false;
        if (!Quitting && state is not null) widget?.RestorePin(state.WidgetPinned);
    }

    private void FileReceived(HistoryEntry file)
    {
        if (SuppressRegularWidget || Quitting || state?.WidgetOnReceive != true || main is null) return;
        widget ??= new(state, main);
        KeepWidgetAfterDrop();
        if (!widget.IsVisible) widget.PresentAtCorner(dragging:false);
        else widget.SurfaceWithoutFocus();
        widget.Notice("已收到：" + Path.GetFileName(file.Local));
    }

    internal WidgetKey? WidgetShortcut(bool pin) => pin ? state?.Options.WidgetPinShortcut : state?.Options.WidgetShowShortcut;
    internal bool ShortcutActive(bool pin) => shortcuts?.Active(pin, WidgetShortcut(pin)) == true;

    private void InitializeShortcuts()
    {
        shortcuts = new(pin =>
        {
            if (Quitting || state is null) return;
            if (!pin) { ShowWidget(); return; }
            state.WidgetPinned = !state.WidgetPinned;
            WidgetNotice(state.WidgetPinned ? "小组件已置顶" : "已取消小组件置顶");
        });
        foreach (var pin in new[] { false, true })
        {
            var key = WidgetShortcut(pin);
            if (key is not null && key != (pin ? WidgetShortcut(false) : null)) _ = shortcuts.TryChange(pin, key);
        }
    }

    internal string? SetWidgetShortcut(bool pin, WidgetKey? key)
    {
        if (state is null || shortcuts is null) return "快捷键暂不可用。";
        if (key is not null && key == WidgetShortcut(!pin)) return "两个动作不能使用同一个快捷键。";
        var error = shortcuts.TryChange(pin, key);
        if (error is not null) return error;
        if (pin) state.Options.WidgetPinShortcut = key;
        else state.Options.WidgetShowShortcut = key;
        state.Save();
        return null;
    }

    internal Window PromptOwner()
    {
        if (main is { IsActive: true } activeWorkspace) return activeWorkspace;
        if (main?.RemoteViewer is { } viewer)
        {
            if (viewer.WindowState == WindowState.Minimized) DesktopActivation.Show(viewer);
            return viewer;
        }
        if (main is { IsVisible: true, WindowState: not WindowState.Minimized }) return main;
        if (widget is { IsVisible: true }) return widget;
        ShowMain();
        return main!;
    }

    internal void WidgetNotice(string message)
    {
        if (widget?.IsVisible == true) widget.Notice(message);
        else tray?.ShowBalloonTip(3500, "CampusLink", message.Length > 210 ? message[..210] : message, Forms.ToolTipIcon.Info);
    }

    internal void Quit()
    {
        if (Quitting) return;
        if (main?.MaintenanceBusy == true && main.Prompt("退出 CampusLink？",
            "正在进行的配对、传输或内置主机串流会中断，当前会话将结束。",
            [("留在工作台", 0), ("退出", 1)]) != 1) return;
        Quitting = true;
        state?.Save();
        Dispatcher.BeginInvoke(new Action(() => Shutdown()));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { BundledStreamHost.Stop(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        { System.Diagnostics.Trace.TraceWarning("The bundled streaming host could not be stopped: {0}",ex.Message); }
        activation?.Dispose();
        dragMonitor?.Dispose();
        if (state is not null)
        {
            SystemEvents.UserPreferenceChanged -= SystemAppearanceChanged;
            state.PropertyChanged -= ThemeChanged;
        }
        shortcuts?.Dispose();
        if (tray is not null) { tray.Visible = false; tray.ContextMenuStrip?.Dispose(); tray.Icon?.Dispose(); tray.Dispose(); }
        if (ownsInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
