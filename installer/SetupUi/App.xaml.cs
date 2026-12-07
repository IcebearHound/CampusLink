using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace CampusLink.Setup;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is not [var engine, var language, var defaultParent, var existing])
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
        foreach (var (key, color) in colors)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            Resources[key] = brush;
        }

        // The WPF bootstrap has already loaded. Child processes use their normal .NET cache.
        const string cacheMarker = "CAMPUSLINK_SETUP_ORIGINAL_CACHE";
        if (Environment.GetEnvironmentVariable(cacheMarker) is { Length: > 0 } cache && cache[0] == '=')
        {
            Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", cache.Length == 1 ? null : cache[1..]);
            Environment.SetEnvironmentVariable(cacheMarker, null);
        }
        MainWindow = new InstallerWindow(engine, language == "en", defaultParent, string.IsNullOrEmpty(existing) ? null : existing);
        MainWindow.Show();
    }

    private static Color Parse(string value) => (Color)ColorConverter.ConvertFromString(value);
    private static Color Mix(Color from, Color to, double amount)
    {
        byte Apply(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return Color.FromRgb(Apply(from.R, to.R), Apply(from.G, to.G), Apply(from.B, to.B));
    }
}
