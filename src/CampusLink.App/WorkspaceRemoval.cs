using System.Windows.Automation;

namespace CampusLink.App;

/// <summary>Review the same snapshot the workbench or widget will move.</summary>
internal static class WorkspaceRemoval
{
    internal static bool Confirm(Window owner, string title, WorkspaceEntry[] items)
    {
        var list = new ItemsControl { ItemsSource = items };
        list.SetResourceReference(FrameworkElement.StyleProperty, "RemovalItems");
        AutomationProperties.SetName(list, "待移除项目");
        int folders = items.Count(item => item.Size is null);
        string summary = folders == 0
            ? $"{items.Length} 个文件，共 {FileSize.Format(items.Sum(item => (double)item.Size.GetValueOrDefault()))}"
            : $"{items.Length} 项，包含 {folders} 个文件夹及其中的内容";
        string detail = $"将移出 {summary}。可从「已移除文件」找回，不影响对方保存的副本。";
        return PopupWindow.Confirm(owner, title, detail, "移除", "trash", list);
    }
}
