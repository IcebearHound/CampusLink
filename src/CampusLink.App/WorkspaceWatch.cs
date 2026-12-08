using System.Windows.Threading;

namespace CampusLink.App;

/// <summary>Publishes disk additions to the connection active when they were made.</summary>
internal sealed class WorkspaceWatch : IDisposable
{
    private readonly WorkspaceFiles files;
    private readonly Dispatcher dispatcher;
    private readonly Func<object, IReadOnlyList<Source>, Task> send;
    private readonly FileSystemWatcher watch, browseWatch;
    private readonly DispatcherTimer heartbeat;
    private readonly Dictionary<string, (object Peer, DateTime Due, int Retries)> pending = new(StringComparer.OrdinalIgnoreCase);
    private object? peer;
    private bool draining, disposed;
    private int filesChanged;

    public WorkspaceWatch(WorkspaceFiles files, Dispatcher dispatcher, Func<object, IReadOnlyList<Source>, Task> send, Action<string> notice, Action refreshFiles)
    {
        this.files = files; this.dispatcher = dispatcher; this.send = send;
        files.Open();
        watch = new(files.Root)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        watch.Created += (_, e) => Changed(e.FullPath);
        watch.Changed += (_, e) => Changed(e.FullPath);
        watch.Renamed += (_, e) => { Changed(e.OldFullPath); Changed(e.FullPath); };
        watch.Deleted += (_, e) => Changed(e.FullPath);
        watch.Error += (_, _) => dispatcher.InvokeAsync(() => { if (!disposed) notice("文件夹变更过多。未发送的文件仍在共享工作区，可重新选择发送。"); });

        // Browsing follows disk changes even when folder sharing is disabled or offline.
        browseWatch = new(files.Root) { IncludeSubdirectories = true, NotifyFilter = watch.NotifyFilter };
        void Invalidate() => Interlocked.Exchange(ref filesChanged, 1);
        browseWatch.Created += (_, _) => Invalidate();
        browseWatch.Deleted += (_, _) => Invalidate();
        browseWatch.Renamed += (_, _) => Invalidate();
        browseWatch.Changed += (_, _) => Invalidate();
        browseWatch.Error += (_, _) => Invalidate();
        browseWatch.EnableRaisingEvents = true;
        heartbeat = new(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(350) };
        heartbeat.Tick += async (_, _) =>
        {
            if (Interlocked.Exchange(ref filesChanged, 0) != 0) refreshFiles();
            await DrainAsync();
        };
        heartbeat.Start();
    }

    public void SetPeer(object? value)
    {
        if (ReferenceEquals(peer, value)) return;
        watch.EnableRaisingEvents = false;
        Volatile.Write(ref peer, value);
        pending.Clear();
        if (value is not null) watch.EnableRaisingEvents = true;
    }

    private void Changed(string path)
    {
        if (Volatile.Read(ref peer) is not { } target) return;
        dispatcher.InvokeAsync(() =>
        {
            if (!disposed && ReferenceEquals(peer, target)) pending[path] = (target, DateTime.UtcNow.AddMilliseconds(800), 0);
        });
    }

    private async Task DrainAsync()
    {
        if (draining || disposed || peer is not { } target) return;
        var ready = pending.Where(x => ReferenceEquals(x.Value.Peer, target) && x.Value.Due <= DateTime.UtcNow)
            .ToDictionary(x => x.Key, x => x.Value.Retries, StringComparer.OrdinalIgnoreCase);
        if (ready.Count == 0) return;
        foreach (var path in ready.Keys) pending.Remove(path);
        draining = true;
        try
        {
            var locked = new List<string>();
            var sources = await Task.Run(() => files.TakeChanges(ready.Keys, locked));
            if (disposed || !ReferenceEquals(peer, target)) return;
            foreach (var path in locked)
            {
                int tries = ready.GetValueOrDefault(path);
                if (tries < 60) pending.TryAdd(path,(target,DateTime.UtcNow.AddSeconds(1),tries+1));
            }
            if (sources.Count > 0) await send(target, sources);
        }
        finally { draining = false; }
    }

    public void Dispose()
    {
        disposed = true;
        heartbeat.Stop();
        SetPeer(null);
        watch.Dispose();
        browseWatch.Dispose();
    }
}
