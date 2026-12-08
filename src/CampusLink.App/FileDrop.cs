namespace CampusLink.App;

internal static class FileDrop
{
    internal const string WidgetDragFormat = "CampusLink.WidgetDrag";

    internal static bool CanAccept(DragEventArgs e) =>
        (e.AllowedEffects & DragDropEffects.Copy) != 0 &&
        e.Data.GetDataPresent(DataFormats.FileDrop, false) &&
        !e.Data.GetDataPresent(WidgetDragFormat, false);

    internal static string[]? Paths(DragEventArgs e) =>
        CanAccept(e) && e.Data.GetData(DataFormats.FileDrop, false) is string[] { Length: > 0 } paths ? paths : null;
}
