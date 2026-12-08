using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace CampusLink.Setup;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length != 4)
        {
            Shutdown(2);
            return;
        }

        // Match CodexQuota's solid monochrome installer, including the system theme preference.
        using var theme = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        bool light = theme?.GetValue("AppsUseLightTheme") is int value && value != 0;
        var background = Parse(light ? "#F3F4F6" : "#141518");
        var surface = Parse(light ? "#FFFFFF" : "#202126");
        var accent = Parse(light ? "#24262B" : "#F0F1F3");
        var text = Parse(light ? "#191B1F" : "#F5F5F5");
        var muted = Parse(light ? "#555A64" : "#B8BDC7");
        var colors = new Dictionary<string, Color>
        {
            ["Background"] = background, ["Surface"] = surface, ["InputFill"] = surface,
            ["BorderBrush"] = Mix(surface, accent, light ? .12 : .15),
            ["Text"] = text, ["Muted"] = muted, ["Accent"] = accent,
            ["Track"] = Mix(surface, accent, light ? .13 : .18),
            ["ButtonFill"] = Mix(surface, accent, light ? .045 : .08),
            ["HoverFill"] = Mix(surface, accent, light ? .14 : .18),
            ["SelectedFill"] = Mix(surface, accent, light ? .10 : .16),
            ["SidebarFill"] = Mix(background, surface, light ? .62 : .31),
            ["Error"] = Parse(light ? "#B4232B" : "#FF7180"),
            ["ToggleThumb"] = light ? Colors.White : Colors.Black
        };
        if (SystemParameters.HighContrast)
        {
            foreach (var key in new[] { "Background", "Surface", "InputFill", "SidebarFill", "SelectedFill", "ButtonFill", "HoverFill" })
                colors[key] = SystemColors.WindowColor;
            foreach (var key in new[] { "Text", "Muted", "Error", "BorderBrush", "Track" })
                colors[key] = SystemColors.WindowTextColor;
            colors["Accent"] = SystemColors.HighlightColor;
            colors["ToggleThumb"] = SystemColors.HighlightTextColor;
        }
        foreach (var pair in colors)
        {
            var brush = new SolidColorBrush(pair.Value);
            brush.Freeze();
            Resources[pair.Key] = brush;
        }
        MainWindow = new InstallerWindow(e.Args[0], e.Args[1] == "en", e.Args[2], string.IsNullOrEmpty(e.Args[3]) ? null : e.Args[3]);
        MainWindow.Show();
    }

    private static Color Parse(string value) => (Color)ColorConverter.ConvertFromString(value);
    private static Color Mix(Color from, Color to, double amount)
    {
        byte Apply(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return Color.FromRgb(Apply(from.R, to.R), Apply(from.G, to.G), Apply(from.B, to.B));
    }
}
