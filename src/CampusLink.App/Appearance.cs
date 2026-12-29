using Microsoft.Win32;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace CampusLink.App;

[JsonConverter(typeof(JsonStringEnumConverter<AppearanceMode>))]
public enum AppearanceMode { System, Light, Dark }
public enum AccentScheme { Blue, Mint, Violet, Graphite }

public sealed class AppearancePicker : ComboBox
{
    internal sealed record Choice(AppearanceMode Mode, string Label, string Icon)
    {
        public override string ToString() => Label;
    }

    public AppearancePicker()
    {
        ItemsSource = new Choice[]
        {
            new(AppearanceMode.System, "跟随系统", "monitor"),
            new(AppearanceMode.Light, "浅色", "sun"),
            new(AppearanceMode.Dark, "深色", "moon")
        };
        SelectedValuePath = nameof(Choice.Mode);
        SetResourceReference(StyleProperty, typeof(ComboBox));
        SetResourceReference(ItemTemplateProperty, "AppearanceItem");
        System.Windows.Automation.AutomationProperties.SetName(this, "外观主题");
    }
}

internal static class WindowsAppearance
{
    internal sealed record Colors(string Accent, string Hover, string Tint, string Focus);
    internal sealed record Scheme(AccentScheme Id, string Name, Colors Light, Colors Dark);
    internal static readonly Scheme[] Schemes =
    [
        new(AccentScheme.Blue, "海蓝", new("#2359D6","#1847B8","#EAF1FF","#A8C3F4"), new("#8AB8FF","#AFD0FF","#203653","#456798")),
        new(AccentScheme.Mint, "青松", new("#00755F","#005E4F","#DDF6EF","#90D6C6"), new("#67DFC2","#AEF1E0","#153C38","#327C70")),
        new(AccentScheme.Violet, "紫藤", new("#7043C1","#5429A1","#F1EBFF","#C8B7EF"), new("#C7ADFF","#E1CEFF","#362C50","#79669E")),
        new(AccentScheme.Graphite, "石墨", new("#283442","#131C27","#E9EDF1","#ACB9C4"), new("#E0E6EF","#FFFFFF","#343F50","#67768B"))
    ];

    internal static SolidColorBrush Paint(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    // Only interactive colors change. Status, warning and remote-control indicators keep their meaning.
    internal static ResourceDictionary Palette(bool light, AccentScheme accent)
    {
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/CampusLink;component/Palettes/{(light ? "Light" : "Dark")}.xaml")
        };
        if (accent != AccentScheme.Blue)
        {
            var scheme = Schemes.Single(s => s.Id == accent);
            var colors = light ? scheme.Light : scheme.Dark;
            palette["Accent"] = Paint(colors.Accent);
            palette["AccentHover"] = Paint(colors.Hover);
            palette["Tint"] = Paint(colors.Tint);
            palette["HeroLine"] = Paint(colors.Focus);
            palette["Hero"] = new LinearGradientBrush(((SolidColorBrush)palette["Panel"]).Color, Paint(colors.Tint).Color, 12);
        }
        return palette;
    }

    internal static bool IsLight(AppearanceMode mode) => mode switch
    {
        AppearanceMode.Light => true,
        AppearanceMode.Dark => false,
        _ => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is not 0
    };
}
