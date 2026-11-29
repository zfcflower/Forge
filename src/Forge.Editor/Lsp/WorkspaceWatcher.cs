using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Forge.Editor.Lsp;

/// <summary>One <c>FileSystemWatcher</c> registration of a server: a glob and the event kinds (1 create, 2 change, 4 delete) it wants.</summary>
public readonly record struct WatchedGlob(string Pattern, int Kind);

/// <summary>One change reported to the server: <c>Type</c> is 1 created, 2 changed, 3 deleted.</summary>
public readonly record struct WatchedFileChange(string Uri, int Type);

/// <summary>
/// Watches the files a server registered for (<c>client/registerCapability</c> for <c>workspace/didChangeWatchedFiles</c>) and
/// reports their changes in batches. A pattern is relative to the workspace root, or absolute (Roslyn watches the restored
/// package folders next to a project, which can be outside the workspace); one recursive watcher serves every pattern below a
/// directory.
/// </summary>
public sealed class WorkspaceWatcher : IDisposable
{
    /// <summary>Quiet period that merges the burst of events one save or one build produces into one notification.</summary>
    internal static readonly TimeSpan FlushDelay = TimeSpan.FromMilliseconds(150);

    private readonly string _root;
    private readonly Func<IReadOnlyList<WatchedFileChange>, ValueTask> _send;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly List<Registration> _registrations = [];
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(PathComparer);
    private readonly ConcurrentDictionary<string, int> _pending = new(PathComparer);
    private readonly Timer _flush;
    private volatile bool _disposed;

    public WorkspaceWatcher(string root, Func<IReadOnlyList<WatchedFileChange>, ValueTask> send, Action<string>? log = null)
    {
        _root = Path.GetFullPath(root);
        _send = send;
        _log = log;
        _flush = new Timer(static state => ((WorkspaceWatcher)state!).Flush(), this, Timeout.Infinite, Timeout.Infinite);
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public void Register(string id, IReadOnlyList<WatchedGlob> globs)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var glob in globs)
            {
                var absolute = IsAbsolute(glob.Pattern);
                var pattern = glob.Pattern.Replace('\\', '/');
                try
                {
                    _registrations.Add(new Registration(id, GlobRegex(pattern), glob.Kind, absolute, BaseDirectory(pattern, absolute)));
                }
                catch (ArgumentException exception)
                {
                    // A malformed glob costs only itself; the server's other watchers still work.
                    _log?.Invoke($"ignoring file watch pattern '{glob.Pattern}': {exception.Message}");
                }
            }

            SyncWatchers();
        }
    }

    public void Unregister(string id)
    {
        lock (_gate)
        {
            if (_registrations.RemoveAll(registration => registration.Id == id) > 0)
            {
                SyncWatchers();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var watcher in _watchers.Values)
            {
                watcher.Dispose();
            }

            _watchers.Clear();
            _registrations.Clear();
        }

        _flush.Dispose();
    }

    /// <summary>Whether the file at <paramref name="path"/> is one the registered globs want, for a change of <paramref name="type"/>.</summary>
    internal bool Wants(string path, int type)
    {
        var full = path.Replace('\\', '/');
        var relative = Path.GetRelativePath(_root, path).Replace('\\', '/');
        var inRoot = !relative.StartsWith("../", StringComparison.Ordinal) && relative != ".." && !Path.IsPathRooted(relative);
        var kind = 1 << (type - 1);
        lock (_gate)
        {
            foreach (var registration in _registrations)
            {
                if ((registration.Kind & kind) != 0 &&
                    (registration.Absolute ? registration.Pattern.IsMatch(full) : inRoot && registration.Pattern.IsMatch(relative)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void SyncWatchers()
    {
        var wanted = new HashSet<string>(PathComparer);
        foreach (var registration in _registrations)
        {
            // A folder that does not exist yet (obj before the first restore, node_modules before an install) is watched through
            // its nearest existing ancestor, which sees it appear.
            var directory = registration.Absolute ? registration.BaseDirectory : _root;
            while (directory.Length > 0 && !Directory.Exists(directory))
            {
                directory = Path.GetDirectoryName(directory) ?? string.Empty;
            }

            if (directory.Length > 0)
            {
                wanted.Add(Path.GetFullPath(directory));
            }
        }

        // A recursive watcher already covers every directory below it.
        wanted = new HashSet<string>(wanted.Where(directory => !wanted.Any(other => !PathComparer.Equals(other, directory) && IsBelow(directory, other))), PathComparer);
        foreach (var directory in _watchers.Keys.Where(directory => !wanted.Contains(directory)).ToArray())
        {
            _watchers[directory].Dispose();
            _watchers.Remove(directory);
        }

        foreach (var directory in wanted)
        {
            if (!_watchers.ContainsKey(directory) && TryStart(directory) is { } watcher)
            {
                _watchers[directory] = watcher;
            }
        }
    }

    private FileSystemWatcher? TryStart(string directory)
    {
        try
        {
            var watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += (_, e) => Note(e.FullPath, 1);
            watcher.Changed += (_, e) => Note(e.FullPath, 2);
            watcher.Deleted += (_, e) => Note(e.FullPath, 3);
            watcher.Renamed += (_, e) =>
            {
                Note(e.OldFullPath, 3);
                Note(e.FullPath, 1);
            };
            watcher.Error += (_, e) =>
            {
                // The buffer overflowed or the folder went away: start over from the registrations, so the watcher exists again
                // as soon as there is a folder to watch.
                _log?.Invoke($"file watcher on {directory} failed: {e.GetException().Message}");
                lock (_gate)
                {
                    if (!_disposed && _watchers.Remove(directory, out var failed))
                    {
                        failed.Dispose();
                        SyncWatchers();
                    }
                }
            };
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            _log?.Invoke($"cannot watch {directory}: {exception.Message}");
            return null;
        }
    }

    private void Note(string path, int type)
    {
        if (!Wants(path, type))
        {
            return;
        }

        // A directory's own timestamp changing is not news; its files are.
        if (type == 2 && Directory.Exists(path))
        {
            return;
        }

        if (_disposed)
        {
            return;
        }

        // A created-then-changed file is still created; a delete beats everything before it.
        _pending.AddOrUpdate(path, type, (_, previous) => type == 3 ? 3 : previous == 1 && type == 2 ? 1 : type);
        try
        {
            _flush.Change(FlushDelay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed between the check and here: a callback that was already running must not end the process.
        }
    }

    private void Flush()
    {
        var changes = new List<WatchedFileChange>(_pending.Count);
        foreach (var path in _pending.Keys.ToArray())
        {
            if (_pending.TryRemove(path, out var type))
            {
                changes.Add(new WatchedFileChange(LspUri.FromPath(path), type));
            }
        }

        if (changes.Count == 0)
        {
            return;
        }

        try
        {
            _send(changes).AsTask().ContinueWith(
                static (task, state) =>
                {
                    if (task.Exception is { } exception)
                    {
                        ((Action<string>?)state)?.Invoke($"reporting file changes failed: {exception.GetBaseException().Message}");
                    }
                },
                _log,
                TaskScheduler.Default);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _log?.Invoke($"reporting file changes failed: {exception.Message}");
        }
    }

    private static bool IsAbsolute(string pattern) =>
        Path.IsPathRooted(pattern) || (pattern.Length >= 3 && char.IsAsciiLetter(pattern[0]) && pattern[1] == ':' && pattern[2] is '/' or '\\');

    private static bool IsBelow(string directory, string ancestor) =>
        directory.StartsWith(ancestor.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, PathComparison);

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The deepest directory of an absolute pattern that has no wildcard in it: where a watcher has to be rooted.</summary>
    private static string BaseDirectory(string pattern, bool absolute)
    {
        if (!absolute)
        {
            return string.Empty;
        }

        var wildcard = pattern.AsSpan().IndexOfAny("*?[{");
        var literal = wildcard < 0 ? pattern : pattern[..wildcard];
        var slash = literal.LastIndexOf('/');
        if (slash < 0)
        {
            return string.Empty;
        }

        // "c:/*" has the base "c:/", not the drive-relative "c:".
        var directory = literal[..(slash == 0 ? 1 : slash)];
        return directory.Length == 2 && directory[1] == ':' ? directory + "/" : directory;
    }

    /// <summary>An LSP glob (<c>**</c>, <c>*</c>, <c>?</c>, <c>{a,b}</c>, <c>[a-z]</c>) as a regular expression over a whole path.</summary>
    internal static Regex GlobRegex(string glob)
    {
        var builder = new StringBuilder("^");
        var braces = 0;
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            switch (c)
            {
                case '*' when i + 1 < glob.Length && glob[i + 1] == '*':
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++;
                        builder.Append("(?:.*/)?");
                    }
                    else
                    {
                        builder.Append(".*");
                    }

                    break;
                case '*':
                    builder.Append("[^/]*");
                    break;
                case '?':
                    builder.Append("[^/]");
                    break;
                case '{':
                    braces++;
                    builder.Append("(?:");
                    break;
                case '}' when braces > 0:
                    braces--;
                    builder.Append(')');
                    break;
                case ',' when braces > 0:
                    builder.Append('|');
                    break;
                case '[':
                    var close = glob.IndexOf(']', i + 1);
                    if (close < 0)
                    {
                        builder.Append("\\[");
                        break;
                    }

                    var set = glob[(i + 1)..close];
                    builder.Append('[').Append(set.StartsWith('!') ? "^" + Regex.Escape(set[1..]).Replace("\\-", "-") : Regex.Escape(set).Replace("\\-", "-")).Append(']');
                    i = close;
                    break;
                default:
                    builder.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }

        builder.Append('$');
        return new Regex(builder.ToString(), OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase | RegexOptions.CultureInvariant : RegexOptions.CultureInvariant);
    }

    private sealed record Registration(string Id, Regex Pattern, int Kind, bool Absolute, string BaseDirectory);
}
