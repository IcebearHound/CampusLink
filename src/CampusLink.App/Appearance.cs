using Microsoft.Win32;
using System.Text.Json.Serialization;

namespace CampusLink.App;

[JsonConverter(typeof(JsonStringEnumConverter<AppearanceMode>))]
public enum AppearanceMode { System, Light, Dark }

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
    internal static bool IsLight(AppearanceMode mode) => mode switch
    {
        AppearanceMode.Light => true,
        AppearanceMode.Dark => false,
        _ => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is not 0
    };
}
