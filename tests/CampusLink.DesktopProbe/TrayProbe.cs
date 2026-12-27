using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CampusLink.App;
using CampusLink.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

internal static class TrayProbe
{
    private sealed class Fixture(string directory, string? captures) : App
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            try
            {
                var profile = new Profile(directory);
                profile.Settings.FirstRunGuideCompleted = true;
                profile.Settings.ShowWorkspaceInThisPc = false;
                profile.Settings.ReceiveDirectory = Path.Combine(directory, "received");
                var workspace = new MainWindow(new RelayState(profile));
                MainWindow = workspace;
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                await ExerciseAsync(this, workspace, directory, captures, limit.Token);
                Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
        }
    }

    internal static int Run(string? captures)
    {
        var root = Directory.CreateTempSubdirectory("campuslink-tray-");
        try
        {
            var app = new Fixture(root.FullName, captures) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (string resource in new[] { "Palettes/Light.xaml", "Theme.xaml" })
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new($"pack://application:,,,/CampusLink;component/{resource}") });
            return app.Run();
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task ExerciseAsync(App app, MainWindow window, string directory, string? captures, CancellationToken token)
    {
        string pipe = "CampusLink.TrayProbe." + Guid.NewGuid().ToString("N");
        using (var activation = new DesktopActivation(pipe, _ => window.Dispatcher.InvokeAsync(app.ShowMain)))
        {
            await Launch();
            if (!window.IsVisible || window.WindowState != WindowState.Normal)
                throw new IOException("A second process did not open the primary window from the tray.");
            RemoteShortcutProbe.CheckWorkbench(window);

            window.WindowState = WindowState.Minimized;
            await Launch();
            if (window.WindowState != WindowState.Normal)
                throw new IOException("A second process did not restore the minimized window.");

            window.WindowState = WindowState.Maximized;
            window.WindowState = WindowState.Minimized;
            await Launch();
            if (window.WindowState != WindowState.Maximized)
                throw new IOException("Restoring the minimized window lost its maximized placement.");

            window.WindowState = WindowState.Normal;
            window.Hide();
            await Launch();
            if (!window.IsVisible)
                throw new IOException("Reopening a closed-to-tray window failed.");
            Console.WriteLine("PASS activation from a separate process opens the same hidden or minimized window and preserves maximization");

            await CheckRemoteAsync(window, directory, Launch, token);

            using var source = Application.GetResourceStream(new("pack://application:,,,/CampusLink;component/Assets/CampusLink.ico")).Stream;
            using var icon = new Drawing.Icon(source);
            bool widgetVisible = false, widgetAvailable = true, quit = false, openedRequests = false;
            int waiting = 0;
            using var menu = new TrayMenu(icon, app.ShowMain, () => widgetVisible = !widgetVisible,
                () => quit = true, () => (widgetVisible, widgetAvailable), () => waiting, () => openedRequests = true);
            var actions = menu.Items.OfType<Forms.ToolStripMenuItem>().ToArray();
            var position = new Drawing.Point(120, 120);
            if (captures is not null) Directory.CreateDirectory(captures);
            window.Hide();
            menu.Show(position);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            try
            {
                if (actions[1].Available || actions[2].Text != "显示小组件") throw new IOException("The idle tray actions are incorrect.");
                if (!Forms.SystemInformation.HighContrast &&
                    (menu.Region is null || menu.Region.IsVisible(0, 0) || !menu.Region.IsVisible(menu.Width / 2, menu.Height / 2)))
                    throw new IOException("The tray's rounded menu bounds were not applied.");
                actions[0].Select();
                Capture("tray-light");
                actions[0].PerformClick();
                if (!window.IsVisible) throw new IOException("The first tray action did not open the workspace.");
                actions[2].PerformClick();
                if (!widgetVisible) throw new IOException("The tray widget toggle did not show the widget.");
            }
            finally { menu.Close(); }

            Application.Current.Resources.MergedDictionaries[0] = new ResourceDictionary
            { Source = new("pack://application:,,,/CampusLink;component/Palettes/Dark.xaml") };
            menu.Show(position);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            try
            {
                if (actions[2].Text != "隐藏小组件") throw new IOException("The visible widget action is incorrect.");
                actions[2].Select();
                Capture("tray-dark");
                actions[2].PerformClick();
                if (widgetVisible) throw new IOException("The tray widget toggle did not hide the widget.");
            }
            finally { menu.Close(); }

            widgetAvailable = false;
            waiting = 2;
            menu.Show(position);
            try
            {
                if (actions[2].Enabled) throw new IOException("The widget action should be unavailable while viewing a remote desktop.");
                if (!actions[1].Available || actions[1].Text!="查看设备请求（2）") throw new IOException("The tray did not show the pending count.");
                actions[1].PerformClick();
                if (!openedRequests) throw new IOException("The tray did not route to pending requests.");
                actions[3].PerformClick();
                if (!quit) throw new IOException("The tray exit action did not invoke the application's exit flow.");
            }
            finally { menu.Close(); }
            Console.WriteLine("PASS themed tray menu, rounded bounds, open, show/hide widget labels, unavailable state and exit");

            void Capture(string name)
            {
                if (captures is null) return;
                using var bitmap = new Drawing.Bitmap(menu.Width, menu.Height);
                using var graphics = Drawing.Graphics.FromImage(bitmap);
                graphics.Clear(Drawing.Color.FromArgb(104, 122, 151));
                var dc = graphics.GetHdc();
                try
                {
                    if (!PrintWindow(menu.Handle, dc, 2)) throw new IOException("Cannot capture the tray menu.");
                }
                finally { graphics.ReleaseHdc(dc); }
                bitmap.Save(Path.Combine(captures, name + ".png"));
            }
        }

        async Task Launch()
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(TrayProbe).Assembly.Location);
            start.ArgumentList.Add("--send-activation");
            start.ArgumentList.Add(pipe);
            using var child = Process.Start(start) ?? throw new IOException("Cannot start the activation client.");
            await child.WaitForExitAsync(token);
            if (child.ExitCode != 0) throw new IOException("The second process did not hand off activation.");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
    }

    private static async Task CheckRemoteAsync(MainWindow window, string directory, Func<Task> launch, CancellationToken token)
    {
        // Use the desktop controller belonging to the real workbench so App.ShowMain sees its live viewer.
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var browser = (BrowserWorkspace)typeof(MainWindow).GetField("browser", fields)!.GetValue(window)!;
        var desktop = (RemoteDesktop)typeof(BrowserWorkspace).GetField("desktop", fields)!.GetValue(browser)!;
        using var local = new BrowserRtc(true, useStun: false, desktopEnabled: true);
        using var peer = new BrowserRtc(false, useStun: false, desktopEnabled: true);
        using var files = new BrowserTransfers(Path.Combine(directory, "local"));
        using var other = new BrowserTransfers(Path.Combine(directory, "peer"));
        peer.RemoteDescription(await local.LocalDescriptionAsync(true, token), true);
        local.RemoteDescription(await peer.LocalDescriptionAsync(false, token), false);
        await Task.WhenAll(files.AttachAsync(local, token), other.AttachAsync(peer, token));
        var wire = other.Desktop ?? throw new IOException("No fixture desktop channel.");
        var tracked = desktop.Track(files.Desktop, "测试电脑") ?? throw new IOException("No fixture desktop peer.");
        await using var incoming = wire.ReadAsync(token).GetAsyncEnumerator();
        desktop.Request(tracked);
        var id = await Read(DesktopMessage.Request);
        var viewer = window.RemoteViewer ?? throw new IOException("No active remote window.");
        if (!window.IsVisible || !window.ShowInTaskbar || !viewer.ShowInTaskbar || viewer.Owner is not null)
            throw new IOException("The workbench lost its taskbar window when the independent viewer opened.");
        DesktopProtocol.Send(wire, DesktopMessage.Accept, id, [0]);
        await Read(DesktopMessage.Pulse, id);

        bool viewerHadFocus = viewer.IsActive;
        window.Close(); // Close to tray, then reopen from the shortcut while still connected.
        if (window.IsVisible) throw new IOException("The workbench did not close to the tray.");
        await launch();
        if (!window.IsVisible || (viewerHadFocus && !window.IsActive) || window.RemoteViewer != viewer || !viewer.IsVisible)
            throw new IOException("Shortcut activation did not switch from the active viewer to the same workbench.");
        RemoteShortcutProbe.CheckWorkbench(window);

        window.WindowState = WindowState.Minimized;
        viewer.WindowState = WindowState.Minimized;
        await launch();
        if (window.WindowState != WindowState.Normal || viewer.WindowState != WindowState.Minimized)
            throw new IOException("Shortcut activation must restore the workbench, not the minimized viewer.");
        DesktopProtocol.Send(wire, DesktopMessage.Pulse, id);
        await Read(DesktopMessage.Pulse, id);
        DesktopProtocol.Send(wire, DesktopMessage.End, id);
        while (window.RemoteViewer is not null) await Task.Delay(15, token);
        Console.WriteLine("PASS both taskbar windows stay available; relaunch restores the original workbench without restarting the remote session");

        async Task<Guid> Read(DesktopMessage expected, Guid? session = null)
        {
            while (await incoming.MoveNextAsync())
                if (DesktopProtocol.TryRead(incoming.Current, out var kind, out var found) &&
                    kind == expected && (session is null || found == session))
                    return found;
            throw new IOException("No " + expected + " on the test desktop channel.");
        }
    }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint window, nint dc, uint flags);
}
