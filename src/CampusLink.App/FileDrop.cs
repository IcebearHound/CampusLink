namespace CampusLink.App;

internal static class FileDrop
{
    internal const string WidgetDragFormat = "CampusLink.WidgetDrag";

    internal static bool IsExternalFile(IDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop, false) && !data.GetDataPresent(WidgetDragFormat, false);

    internal static bool CanAccept(DragEventArgs e) =>
        (e.AllowedEffects & DragDropEffects.Copy) != 0 && IsExternalFile(e.Data);

    internal static string[]? Paths(DragEventArgs e) =>
        CanAccept(e) && e.Data.GetData(DataFormats.FileDrop, false) is string[] { Length: > 0 } paths ? paths : null;
}
