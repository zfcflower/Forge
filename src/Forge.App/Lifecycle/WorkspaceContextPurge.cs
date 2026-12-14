using Forge.Abstractions;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Lifecycle;

/// <summary>
/// Removes the <c>.forge/context</c> outputs a purge plan names, by moving them to the system trash - never a direct delete, so
/// the user can still recover them. A whole plan recycles the context folder as one item; a named plan recycles only the listed
/// files, leaving the folder, its seeded <c>.gitignore</c> and everything else, and removing directories that became empty.
/// </summary>
internal static class WorkspaceContextPurge
{
    /// <summary>Runs one plan; an already-missing folder or file is not an error, and a trash failure propagates.</summary>
    public static async Task PurgeAsync(
        Func<string, CancellationToken, Task> moveToTrash,
        WorkspaceContextCleanup cleanup,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(moveToTrash);
        ArgumentNullException.ThrowIfNull(cleanup);
        var contextDirectory = WorkspaceLayout.ContextPath(cleanup.Directory);
        if (!Directory.Exists(contextDirectory))
        {
            return;
        }

        var root = Path.GetFullPath(contextDirectory);
        if (cleanup.Whole)
        {
            await moveToTrash(root, ct).ConfigureAwait(false);
            return;
        }

        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var relative in cleanup.Files)
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(prefix, comparison))
            {
                throw new IOException($"Context file '{relative}' resolves outside '{root}'.");
            }

            if (File.Exists(full))
            {
                await moveToTrash(full, ct).ConfigureAwait(false);
            }
        }

        PruneEmptyDirectories(root);
    }

    /// <summary>Deletes the directories under <paramref name="root"/> that the trashed files emptied, deepest first.</summary>
    private static void PruneEmptyDirectories(string root)
    {
        string[] directories;
        try
        {
            directories = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.Lifecycle.ZLogWarning($"could not list the context subfolders of '{root}' to prune them: {exception.Message}");
            return;
        }

        foreach (var directory in directories.OrderByDescending(static path => path.Count(ch => ch == Path.DirectorySeparatorChar)))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Not empty (a file the plan does not name, or one written meanwhile) or refused by the OS: the folder stays.
                _ = exception;
            }
        }
    }
}
