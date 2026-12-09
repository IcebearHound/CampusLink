using System.Windows.Automation;

namespace CampusLink.App;

public partial class MainWindow
{
    private sealed record ShortcutChoice(int Value, string Label);
    private void AddWidgetShortcutRows(Panel card, bool inSettings = false)
    {
        var modifiers = new ShortcutChoice[] { new(0, "停用"), new(3, "Ctrl + Alt"), new(6, "Ctrl + Shift"),
            new(5, "Alt + Shift"), new(7, "Ctrl + Alt + Shift") };
        var keys = Enumerable.Range('A', 26).Concat(Enumerable.Range('0', 10)).Select(key => new ShortcutChoice(key, ((char)key).ToString()))
            .Concat(Enumerable.Range(0x70, 11).Select(key => new ShortcutChoice(key, $"F{key - 0x6f}"))).ToArray();

        foreach (var pin in new[] { false, true })
        {
            var title = pin ? "切换置顶" : "显示小组件";
            var copy = inSettings
                ? SettingsRow(card, pin ? "pin" : "keyboard", title, pin ? null : "CampusLink 在托盘运行时也可使用。").Copy
                : card;
            if (!inSettings) Label(copy, title);
            var row = inSettings ? SettingsInlineActions(copy) : Actions(copy);
            if (!inSettings) row.Margin = new(0, 0, 0, 1);
            var modifier = new ComboBox { ItemsSource = modifiers, DisplayMemberPath = nameof(ShortcutChoice.Label),
                SelectedValuePath = nameof(ShortcutChoice.Value), MinWidth = 145, Margin = new(0, 0, 6, 4) };
            var key = new ComboBox { ItemsSource = keys, DisplayMemberPath = nameof(ShortcutChoice.Label),
                SelectedValuePath = nameof(ShortcutChoice.Value), MinWidth = 60, Margin = new(0, 0, 6, 4) };
            AutomationProperties.SetName(modifier, title + "修饰键");
            AutomationProperties.SetName(key, title + "按键");
            row.Children.Add(modifier); row.Children.Add(key);
            modifier.SelectionChanged += (_, _) => key.IsEnabled = modifier.SelectedValue is int value && value != 0;
            var feedback = inSettings ? SettingsNote(copy, "") : Label(copy, "", 3);
            AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
            void Refresh()
            {
                var saved = Program.WidgetShortcut(pin);
                modifier.SelectedValue = saved is { IsValid: true } ? saved.Modifiers : 0;
                key.SelectedValue = saved is { IsValid: true } ? saved.Key : (pin ? 'T' : 'W');
                feedback.Text = saved is null ? "已停用" : Program.ShortcutActive(pin) ? "已启用" : "未启用：原组合不可用，请重新选择。";
            }
            void Apply(WidgetKey? value)
            {
                var error = Program.SetWidgetShortcut(pin, value);
                if (error is null) Refresh();
                else feedback.Text = error + (Program.ShortcutActive(pin) ? " 原快捷键仍有效。" : "");
            }
            var apply = Action(row, "应用", () =>
                Apply(modifier.SelectedValue is int mod && mod != 0 && key.SelectedValue is int vk ? new(mod, vk) : null), icon: "check");
            AutomationProperties.SetName(apply, "应用" + title + "快捷键");
            var reset = Action(row, "恢复默认", () => Apply(pin ? WidgetKey.PinDefault : WidgetKey.ShowDefault), icon: "rollback");
            AutomationProperties.SetName(reset, "恢复" + title + "默认快捷键");
            card.Loaded += (_, _) => Refresh();
        }
    }
}
