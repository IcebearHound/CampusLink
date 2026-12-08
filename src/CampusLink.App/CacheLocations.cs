namespace CampusLink.App;

internal sealed class CacheLocations(RelayState state)
{
    private readonly string defaultParent = Path.Combine(state.DataDirectory, "Cache");
    private readonly string prefix = "CampusLink-" + state.CacheKey;
    private volatile string? fileParent = state.Options.FileCacheFolder;
    private volatile string? clipboardParent = state.Options.ClipboardCacheFolder;

    public string LegacyWebRoot => Path.Combine(state.DataDirectory, "web-transfers");
    public string Root(bool clipboard) => At((clipboard ? clipboardParent : fileParent) ?? defaultParent, clipboard);
    private string At(string parent, bool clipboard) => Path.Combine(parent, prefix + (clipboard ? "-Clipboard" : "-Files"));
    private string LegacyHistoryRoot => Path.Combine(state.DataDirectory, "clipboard-history");
    public string ClipboardHistoryRoot => Path.Combine(Root(true), "History");
    public IEnumerable<string> ClipboardHistoryRoots() => state.Options.PreviousCacheRoots
        .Where(root => Path.GetFileName(root).Equals(prefix + "-Clipboard",StringComparison.OrdinalIgnoreCase))
        .Select(root => Path.Combine(root,"History"))
        .Prepend(ClipboardHistoryRoot).Append(LegacyHistoryRoot).Distinct(StringComparer.OrdinalIgnoreCase);
    public string[] Roots() => [Root(false), Root(true), .. state.Options.PreviousCacheRoots];

    public bool Contains(string path) =>
        Roots().Append(LegacyWebRoot).Append(LegacyHistoryRoot).Any(root => TransferCache.Contains(root, path) ||
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase));

    public void Change(bool clipboard, string? parent)
    {
        var root = At(parent is null ? defaultParent : Path.GetFullPath(parent), clipboard);
        if (string.Equals(root, state.Workspace.Root, StringComparison.OrdinalIgnoreCase) || state.Workspace.Relative(root) is not null)
            throw new IOException("缓存不能放在会自动共享的工作区中。");
        var old = Root(clipboard);
        if (string.Equals(root, old, StringComparison.OrdinalIgnoreCase)) return;
        if (Roots().Append(LegacyWebRoot).Append(LegacyHistoryRoot).Any(existing =>
            TransferCache.Contains(existing, root) || TransferCache.Contains(root, existing)))
            throw new IOException("请选择现有缓存区之外的位置。");
        // The app creates a dedicated subfolder; never claims the selected folder itself.
        ReceivePaths.CheckChain(root);
        Directory.CreateDirectory(root);
        if (!state.Options.PreviousCacheRoots.Contains(old, StringComparer.OrdinalIgnoreCase))
            state.Options.PreviousCacheRoots.Add(old);
        if (clipboard) state.Options.ClipboardCacheFolder = clipboardParent = parent;
        else state.Options.FileCacheFolder = fileParent = parent;
        state.Save();
    }

    public string NewOutgoing(bool clipboard, string name)
    {
        var path = TransferCache.NewPayload(Root(clipboard), name);
        ReceivePaths.CheckChain(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }
}
