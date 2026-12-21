using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// The working tree's changed files, read by the host (git status: modified, added, deleted and untracked files, each with
/// its size and write time). Core declares the narrow need - like <c>ISessionWriteJournal</c> - and the app answers it over its
/// git layer, so Core never runs git. The loop reads it around a call that runs a command, because a command changes files
/// its arguments do not name.
/// </summary>
public interface IWorkingTreeChanges
{
    /// <summary>
    /// The changed files under <paramref name="workingDirectory"/>, keyed by workspace-relative path with <c>/</c>; a deleted
    /// file has length -1. Null when the directory is not a repository or git could not be read; only cancellation throws.
    /// </summary>
    Task<IReadOnlyDictionary<string, FileVersion>?> SnapshotAsync(string workingDirectory, CancellationToken ct);
}

/// <summary>The difference between two working-tree snapshots taken around one call.</summary>
public static class WorkingTreeDiff
{
    /// <summary>
    /// The paths the call changed: newly changed, changed again (another size or write time), or back to clean. A file that
    /// was already changed and was left alone is not one of them.
    /// </summary>
    public static IReadOnlyList<string> Changed(
        IReadOnlyDictionary<string, FileVersion> before, IReadOnlyDictionary<string, FileVersion> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var changed = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (path, version) in after)
        {
            if (!before.TryGetValue(path, out var earlier) || earlier != version)
            {
                changed.Add(path);
            }
        }

        foreach (var path in before.Keys)
        {
            if (!after.ContainsKey(path))
            {
                changed.Add(path);
            }
        }

        return [.. changed];
    }
}
