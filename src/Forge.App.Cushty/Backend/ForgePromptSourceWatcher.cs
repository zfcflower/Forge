using Forge.Logging;


namespace Forge.App.Cushty.Backend;

/// <summary>
/// Tells a session when a file its prompts were built from changed after the agent host took its snapshot: the template
/// folders (<c>commands</c>, <c>agents</c>, <c>prompts</c>), the skill folders and the <c>AGENTS.md</c> layers, in the user
/// folder (<c>~/.forge</c>) and in the workspace. It never reloads anything itself (a reload breaks the cached prefix, so the
/// user decides); it only raises <see cref="Changed"/> once per <see cref="Arm"/>, so a burst of saves is one signal.
/// <para>No per-turn polling: the operating system's change notifications are the only trigger. Only the watched folders are
/// watched, never the rest of <c>~/.forge</c> (logs and stores). A folder that does not exist yet is covered by a
/// non-recursive watch on its nearest existing ancestor; when the folder appears the real watch is created and the change is
/// signalled. A watcher error (a buffer overflow loses events) is signalled as a change too, since what was lost is unknown.</para>
/// </summary>
internal sealed class ForgePromptSourceWatcher : IDisposable
{
    private static readonly string[] WatchedFolders = ["commands", "agents", "prompts", "skills"];

    private static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private readonly object gate = new();
    private readonly List<Target> targets = [];
    private readonly Dictionary<string, IDisposable> live = new(PathKeyComparer);
    private bool disposed;
    private int armed;

    /// <summary>Live OS <see cref="FileSystemWatcher"/> handles currently held under the given normalized root directories.</summary>
    internal static int ActiveOsWatcherCountFor(params string[] roots) => SharedDirectoryWatchHub.CountUnder(roots);

    /// <param name="imported">
    /// The skill folders the user added (<c>preferences.skillImports</c>), already resolved to absolute paths. Each is watched
    /// recursively as a whole, because a skill folder is the skill: a file added beside its <c>SKILL.md</c> is part of it.
    /// </param>
    public ForgePromptSourceWatcher(string? userDirectory, string? workspace, IReadOnlyList<string>? imported = null)
    {
        if (!string.IsNullOrWhiteSpace(userDirectory))
        {
            AddForgeRoot(userDirectory);
        }

        if (!string.IsNullOrWhiteSpace(workspace))
        {
            AddForgeRoot(Path.Combine(workspace, ".forge"));
            targets.Add(new Target(workspace, workspace, Recursive: false, LayerOnly: true));
        }

        foreach (var folder in imported ?? [])
        {
            if (!string.IsNullOrWhiteSpace(folder))
            {
                targets.Add(new Target(folder, folder, Recursive: true, LayerOnly: false, AnyChange: true));
            }
        }

        Sync();
    }

    /// <summary>Raised on a thread-pool thread, once after each <see cref="Arm"/>, when a watched file changed.</summary>
    public event Action? Changed;

    /// <summary>Starts listening for the next change; the snapshot the session holds is current as of this call.</summary>
    public void Arm() => Volatile.Write(ref armed, 1);

    /// <summary>
    /// Whether a changed path is a prompt source: an <c>AGENTS.md</c>, a watched folder itself (created, deleted or renamed
    /// as a whole), or a Markdown file under one of the template folders of <paramref name="root"/>. Skill folders hold
    /// supporting files too, so any change under <c>skills</c> counts.
    /// </summary>
    internal static bool Relevant(string root, string path)
    {
        var name = Path.GetFileName(path);
        if (string.Equals(name, "AGENTS.md", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (relative.StartsWith("..", StringComparison.Ordinal))
        {
            return false;
        }

        var slash = relative.IndexOf('/');
        var first = slash < 0 ? relative : relative[..slash];
        foreach (var folder in WatchedFolders)
        {
            if (string.Equals(first, folder, StringComparison.OrdinalIgnoreCase))
            {
                return slash < 0 || string.Equals(first, "skills", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    public void Dispose()
    {
        IDisposable[] leases;
        lock (gate)
        {
            disposed = true;
            Changed = null;
            leases = [.. live.Values];
            live.Clear();
        }

        foreach (var lease in leases)
        {
            lease.Dispose();
        }
    }

    private void AddForgeRoot(string forge)
    {
        // The root itself, non-recursive: AGENTS.md, and a watched folder being created or removed as a whole.
        targets.Add(new Target(forge, forge, Recursive: false, LayerOnly: false));
        foreach (var folder in WatchedFolders)
        {
            targets.Add(new Target(Path.Combine(forge, folder), forge, Recursive: true, LayerOnly: false));
        }
    }

    /// <summary>
    /// Makes the live watchers match the targets: the folder itself when it exists, otherwise a non-recursive watch on its
    /// nearest existing ancestor, so that its creation is noticed. Safe to call again after any structural event.
    /// </summary>
    private void Sync()
    {
        // Serialized: a rename raises two structural events, and a Sync that computed its wanted set earlier must not apply it
        // after a later one already applied a newer set.
        lock (syncGate)
        {
            SyncCore();
        }
    }

    private readonly object syncGate = new();

    private void SyncCore()
    {
        var wanted = new Dictionary<string, (string Directory, bool Recursive, Target? Target)>(PathKeyComparer);
        foreach (var target in targets)
        {
            if (Directory.Exists(target.Directory))
            {
                wanted[target.Directory + "|" + target.Recursive] = (target.Directory, target.Recursive, target);
                continue;
            }

            var ancestor = Path.GetDirectoryName(target.Directory);
            while (!string.IsNullOrEmpty(ancestor) && !Directory.Exists(ancestor))
            {
                ancestor = Path.GetDirectoryName(ancestor);
            }

            if (!string.IsNullOrEmpty(ancestor))
            {
                wanted.TryAdd(ancestor + "|False|chain", (ancestor, false, null));
            }
        }

        var stale = new List<IDisposable>();
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            foreach (var key in live.Keys.Where(key => !wanted.ContainsKey(key)).ToArray())
            {
                stale.Add(live[key]);
                live.Remove(key);
            }

            foreach (var (key, entry) in wanted)
            {
                if (live.ContainsKey(key))
                {
                    continue;
                }

                var lease = Create(key, entry.Directory, entry.Recursive, entry.Target);
                if (lease is not null)
                {
                    live[key] = lease;
                }
            }
        }

        foreach (var lease in stale)
        {
            lease.Dispose();
        }
    }

    private IDisposable? Create(string key, string directory, bool recursive, Target? target)
    {
        // A chain watcher (target is null) only waits for a missing folder, or one of its parents, to appear.
        void OnEvent(string? path, bool structural)
        {
            if (path is null)
            {
                return;
            }

            bool relevant;
            if (target is null)
            {
                relevant = targets.Exists(t => IsOnTheWayTo(path, t.Directory));
            }
            else
            {
                relevant = target.LayerOnly ? IsLayerFile(path) : target.AnyChange || Relevant(target.Root, path);
            }

            if (!relevant)
            {
                return;
            }

            if (structural)
            {
                Task.Run(Sync);
            }

            Signal();
        }

        void OnError(Exception exception)
        {
            ForgeLog.Warn("composer", $"the prompt watcher of '{directory}' failed: {exception.Message}");
            lock (gate)
            {
                if (live.Remove(key, out var broken))
                {
                    Task.Run(broken.Dispose);
                }
            }

            // What a failed watcher missed is unknown, so the prompts count as changed; Sync builds the watcher again.
            Signal();
            Task.Run(Sync);
        }

        return SharedDirectoryWatchHub.Subscribe(directory, recursive, OnEvent, OnError);
    }

    /// <summary>
    /// Ref-counted process-wide hub of <see cref="FileSystemWatcher"/> instances keyed by normalized
    /// <c>(directory, recursive)</c>. Open sessions sharing <c>~/.forge</c> or the same workspace reuse one OS watcher
    /// instead of allocating ~11 kernel handles and pinned buffers per open tab.
    /// </summary>
    private static class SharedDirectoryWatchHub
    {
        private readonly record struct WatchKey(string Directory, bool Recursive);

        private sealed class KeyComparer : IEqualityComparer<WatchKey>
        {
            private static readonly StringComparer PathComparer =
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

            public static KeyComparer Instance { get; } = new();

            public bool Equals(WatchKey x, WatchKey y) =>
                x.Recursive == y.Recursive && PathComparer.Equals(x.Directory, y.Directory);

            public int GetHashCode(WatchKey obj) =>
                HashCode.Combine(PathComparer.GetHashCode(obj.Directory), obj.Recursive);
        }

        private sealed class Listener(Action<string?, bool> onEvent, Action<Exception> onError)
        {
            public Action<string?, bool> OnEvent { get; } = onEvent;

            public Action<Exception> OnError { get; } = onError;
        }

        private sealed class Entry(WatchKey key, FileSystemWatcher watcher)
        {
            public WatchKey Key { get; } = key;

            public FileSystemWatcher Watcher { get; } = watcher;

            public List<Listener> Listeners { get; } = [];

            public bool Broken;
        }

        private sealed class Lease(Entry entry, Listener listener) : IDisposable
        {
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                Unsubscribe(entry, listener);
            }
        }

        private static readonly Lock Gate = new();
        private static readonly Dictionary<WatchKey, Entry> Entries = new(KeyComparer.Instance);

        internal static int CountUnder(ReadOnlySpan<string> roots)
        {
            if (roots.Length == 0)
            {
                return 0;
            }

            var normalizedRoots = new string[roots.Length];
            for (var i = 0; i < roots.Length; i++)
            {
                normalizedRoots[i] = Path.TrimEndingDirectorySeparator(Path.GetFullPath(roots[i]));
            }

            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            lock (Gate)
            {
                var count = 0;
                foreach (var key in Entries.Keys)
                {
                    foreach (var root in normalizedRoots)
                    {
                        if (string.Equals(key.Directory, root, comparison)
                            || (key.Directory.StartsWith(root, comparison)
                                && key.Directory.Length > root.Length
                                && (key.Directory[root.Length] == Path.DirectorySeparatorChar
                                    || key.Directory[root.Length] == Path.AltDirectorySeparatorChar)))
                        {
                            count++;
                            break;
                        }
                    }
                }

                return count;
            }
        }

        public static IDisposable? Subscribe(
            string directory,
            bool recursive,
            Action<string?, bool> onEvent,
            Action<Exception> onError)
        {
            string normalized;
            try
            {
                normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                ForgeLog.Warn("composer", $"the prompt sources of '{directory}' cannot be watched: {exception.Message}");
                return null;
            }

            var key = new WatchKey(normalized, recursive);
            var listener = new Listener(onEvent, onError);

            lock (Gate)
            {
                if (!Entries.TryGetValue(key, out var entry) || entry.Broken)
                {
                    var watcher = TryCreateWatcher(key);
                    if (watcher is null)
                    {
                        return null;
                    }

                    entry = new Entry(key, watcher);
                    WireEvents(entry);
                    try
                    {
                        watcher.EnableRaisingEvents = true;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
                    {
                        watcher.Dispose();
                        ForgeLog.Warn("composer", $"the prompt sources of '{directory}' cannot be watched: {exception.Message}");
                        return null;
                    }

                    Entries[key] = entry;
                }

                entry.Listeners.Add(listener);
                return new Lease(entry, listener);
            }
        }

        private static FileSystemWatcher? TryCreateWatcher(WatchKey key)
        {
            try
            {
                return new FileSystemWatcher(key.Directory)
                {
                    IncludeSubdirectories = key.Recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.Size,
                };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
            {
                ForgeLog.Warn("composer", $"the prompt sources of '{key.Directory}' cannot be watched: {exception.Message}");
                return null;
            }
        }

        private static void WireEvents(Entry entry)
        {
            var watcher = entry.Watcher;
            watcher.Changed += (_, e) => Broadcast(entry, e.FullPath, structural: false);
            watcher.Created += (_, e) => Broadcast(entry, e.FullPath, structural: true);
            watcher.Deleted += (_, e) => Broadcast(entry, e.FullPath, structural: true);
            watcher.Renamed += (_, e) =>
            {
                Broadcast(entry, e.FullPath, structural: true);
                Broadcast(entry, e.OldFullPath, structural: true);
            };
            watcher.Error += (_, e) => HandleError(entry, e.GetException());
        }

        private static void Broadcast(Entry entry, string? path, bool structural)
        {
            Listener[] snapshot;
            lock (Gate)
            {
                if (entry.Listeners.Count == 0)
                {
                    return;
                }

                snapshot = [.. entry.Listeners];
            }

            foreach (var listener in snapshot)
            {
                try
                {
                    listener.OnEvent(path, structural);
                }
                catch (Exception exception)
                {
                    ForgeLog.Warn("composer", $"prompt watcher subscriber failed handling event for '{entry.Key.Directory}': {exception.Message}");
                }
            }
        }

        private static void HandleError(Entry entry, Exception exception)
        {
            Listener[] snapshot;
            lock (Gate)
            {
                if (entry.Broken)
                {
                    return;
                }

                entry.Broken = true;
                if (Entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
                {
                    Entries.Remove(entry.Key);
                }

                snapshot = [.. entry.Listeners];
                entry.Listeners.Clear();
            }

            Task.Run(entry.Watcher.Dispose);
            foreach (var listener in snapshot)
            {
                try
                {
                    listener.OnError(exception);
                }
                catch (Exception subscriberException)
                {
                    ForgeLog.Warn("composer", $"prompt watcher subscriber failed handling error for '{entry.Key.Directory}': {subscriberException.Message}");
                }
            }
        }

        private static void Unsubscribe(Entry entry, Listener listener)
        {
            FileSystemWatcher? toDispose = null;
            lock (Gate)
            {
                entry.Listeners.Remove(listener);
                if (!entry.Broken && entry.Listeners.Count == 0)
                {
                    if (Entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
                    {
                        Entries.Remove(entry.Key);
                    }

                    entry.Broken = true;
                    toDispose = entry.Watcher;
                }
            }

            toDispose?.Dispose();
        }
    }

    private void Signal()
    {
        if (Interlocked.CompareExchange(ref armed, 0, 1) == 1)
        {
            Changed?.Invoke();
        }
    }

    private static bool IsLayerFile(string path) => string.Equals(Path.GetFileName(path), "AGENTS.md", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="directory"/> is <paramref name="path"/> itself or lies below it.</summary>
    private static bool IsOnTheWayTo(string path, string directory)
    {
        var relative = Path.GetRelativePath(path, directory);
        return !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private sealed record Target(string Directory, string Root, bool Recursive, bool LayerOnly, bool AnyChange = false);
}
