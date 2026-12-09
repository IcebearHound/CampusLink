using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CampusLink.App;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

internal static class TrayProbe
{
    internal static async Task RunAsync(string? captures, CancellationToken token)
    {
        var window = new Window { Title = "CampusLink launch fixture", Width = 480, Height = 320 };
        string pipe = "CampusLink.TrayProbe." + Guid.NewGuid().ToString("N");
        try
        {
            using var activation = new DesktopActivation(pipe, () => window.Dispatcher.InvokeAsync(() => DesktopActivation.Show(window)));
            await Launch();
            if (!window.IsVisible || window.WindowState != WindowState.Normal)
                throw new IOException("A second process did not open the primary window from the tray.");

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

            using var source = Application.GetResourceStream(new("pack://application:,,,/CampusLink;component/Assets/CampusLink.ico")).Stream;
            using var icon = new Drawing.Icon(source);
            bool widgetVisible = false, widgetAvailable = true, quit = false, openedRequests = false;
            int waiting = 0;
            using var menu = new TrayMenu(icon, () => DesktopActivation.Show(window), () => widgetVisible = !widgetVisible,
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
        finally { window.Close(); }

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

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint window, nint dc, uint flags);
}
