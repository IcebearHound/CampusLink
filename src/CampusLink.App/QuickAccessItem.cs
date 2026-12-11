namespace CampusLink.App;

public enum QuickAccessKind { Device, Desktop, RemoteApp, Files, Activity, RemoteAccess }

public sealed record QuickAccessItem(Guid Id,QuickAccessKind Kind,string Name,string? Mailbox=null,
    string? App=null,string? Title=null,Guid? Group=null)
{
    internal bool SameTarget(QuickAccessItem other) =>
        Kind==other.Kind && Mailbox==other.Mailbox && Group==other.Group && App==other.App && Title==other.Title;

    internal bool Matches(RemoteAppWindows.Entry entry) => Kind==QuickAccessKind.RemoteApp && App==entry.App && Title==entry.Title;

    internal RemoteAppWindows.Entry? FindApp(IEnumerable<RemoteAppWindows.Entry> entries,bool restore)
    {
        if (Kind!=QuickAccessKind.RemoteApp) return null;
        var candidates=entries.Where(entry=>entry.App==App && (restore || !entry.Minimized)).ToArray();
        var exact=candidates.Where(Matches).Take(2).ToArray();
        if (exact is [var window]) return window;
        // Document titles can change; never guess between several windows or generic app labels.
        return App!="应用窗口" && candidates is [var only] ? only : null;
    }
}
