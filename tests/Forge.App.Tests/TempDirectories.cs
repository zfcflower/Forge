using Forge.Core.Storage;
using Forge.IO;
using Microsoft.Data.Sqlite;

namespace Forge.App.Tests;

/// <summary>
/// The scratch directory one test class lives in, the stores opened on it, and the removal of both.<para>
/// Creation is one place so every scratch directory is named after its feature and lands under the OS temp root; removal
/// is one place so a failure is loud instead of silent. A suite that swallowed <c>IOException</c> here left 160 directories
/// behind per run and megabytes of SQLite WAL in them, and nothing ever said so.</para>
/// <para>A store a test hands to a view model has no other owner: the view model is given it, not asked for it, so the test
/// registers it here and <see cref="Delete"/> closes it before the directory goes. That is what the leaked
/// <c>forge.db</c> handles were.</para>
/// </summary>
internal static class TempDirectories
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, List<IDisposable>> Owned = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates a scratch directory named <paramref name="prefix"/> plus a random suffix, and hands back its real path: the
    /// tools resolve links before they report or key a path (on macOS the temp root is <c>/var</c>, a link to <c>/private/var</c>),
    /// so a test that compares against what a tool produced has to hold the path the tool would.
    /// </summary>
    internal static string Create(string prefix) =>
        WorkspacePath.ResolveRealPath(Directory.CreateTempSubdirectory(prefix).FullName);

    /// <summary>
    /// A scratch directory provably outside every git work tree, for the tests whose premise is "a folder git does not know".
    /// <see cref="Create"/> follows the OS temp root, and a harness that points TEMP into the repository makes every scratch
    /// directory part of that work tree: git then answers "inside a work tree" for a folder the test called plain, and a
    /// listing through git finds nothing because the repository's own <c>.gitignore</c> covers the scratch files. The roots
    /// are tried in order - the OS temp root, the enclosing repository's parent, the volume root - and the first one that is
    /// both writable and outside a repository wins. None of them is a place to keep anything, only to run one test.
    /// </summary>
    internal static string CreateOutsideRepository(string prefix)
    {
        var attempts = new List<string>();
        foreach (var candidate in RepositoryFreeRoots())
        {
            var directory = Path.Combine(candidate, prefix + Guid.NewGuid().ToString("n")[..12]);
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                attempts.Add($"{candidate} ({exception.Message})");
                continue;
            }

            if (EnclosingRepository(directory) is null)
            {
                return WorkspacePath.ResolveRealPath(directory);
            }

            Directory.Delete(directory, recursive: true);
            attempts.Add($"{candidate} (inside a git work tree)");
        }

        throw new InvalidOperationException(
            $"no scratch directory outside a git work tree could be created, tried {string.Join(", ", attempts)}. " +
            "A test that asks git about its scratch directory needs one that is not part of a repository.");
    }

    /// <summary>The roots <see cref="CreateOutsideRepository"/> tries, most ordinary first.</summary>
    private static IEnumerable<string> RepositoryFreeRoots()
    {
        var temp = Path.GetFullPath(Path.GetTempPath());
        yield return temp;

        if (EnclosingRepository(temp) is { } repository && Path.GetDirectoryName(repository) is { Length: > 0 } parent)
        {
            yield return parent;
        }

        if (Path.GetPathRoot(temp) is { Length: > 0 } volume)
        {
            yield return volume;
        }
    }

    /// <summary>
    /// The directory git would stop at as the repository holding <paramref name="path"/>: the topmost ancestor with a
    /// <c>.git</c> entry, because a nested repository does not make its own parent any less one. Null when there is none.
    /// </summary>
    private static string? EnclosingRepository(string path)
    {
        string? found = null;
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            var marker = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(marker) || File.Exists(marker))
            {
                found = directory.FullName;
            }
        }

        return found;
    }

    /// <summary>A session store on <paramref name="directory"/>, closed by <see cref="Delete"/>.</summary>
    internal static SqliteSessionStore Sessions(string directory) => Own(directory, new SqliteSessionStore(directory));

    /// <summary>A todo store on <paramref name="directory"/>, closed by <see cref="Delete"/>.</summary>
    internal static SqliteTodoStore Todos(string directory) => Own(directory, new SqliteTodoStore(directory));

    /// <summary>Registers <paramref name="store"/> as belonging to <paramref name="directory"/>'s cleanup.</summary>
    internal static T Own<T>(string directory, T store)
        where T : IDisposable
    {
        lock (Gate)
        {
            if (!Owned.TryGetValue(directory, out var stores))
            {
                Owned[directory] = stores = [];
            }

            stores.Add(store);
        }

        return store;
    }

    /// <summary>
    /// Closes every store registered on <paramref name="path"/> and removes the directory, and throws when that fails: a
    /// directory that survives says the test still holds something it never disposed, and that fix belongs in the test
    /// rather than in a swallowed exception.<para>
    /// The retries are the remaining known reasons a scratch directory outlives its test - a read-only file (a git object is
    /// one) and a pooled SQLite handle. The pool is process-global, so it is cleared only once removal has already failed;
    /// clearing it for every test would race every store running in another collection.<para>
    /// The retries are spaced: a handle that is being released right now - a store read still finishing behind a refresh the
    /// store's change raised - closes a moment later, and retries that ran back to back inside one microsecond lost that race
    /// and called a closed-just-afterwards handle a leak.</para>
    /// </summary>
    internal static void Delete(string path)
    {
        Close(path);

        if (!Directory.Exists(path))
        {
            return;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5)
                {
                    throw new InvalidOperationException(
                        $"the test's scratch directory '{path}' could not be removed: {exception.Message}. " +
                        "Something the test opened on it is still alive - dispose it, do not swallow this.",
                        exception);
                }

                if (attempt == 0)
                {
                    MakeWritable(path);
                }
                else
                {
                    SqliteConnection.ClearAllPools();
                }

                Thread.Sleep(200);
            }
        }
    }

    private static void Close(string path)
    {
        IDisposable[] stores;
        lock (Gate)
        {
            if (!Owned.Remove(path, out var registered))
            {
                return;
            }

            stores = [.. registered];
        }

        foreach (var store in stores)
        {
            store.Dispose();
        }
    }

    private static void MakeWritable(string path)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next attempt reports what is left: an entry removed under us is not itself a reason to fail here.
        }
    }
}
