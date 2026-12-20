namespace Forge.Workspace;

/// <summary>
/// Which untracked files a <see cref="GitCli.SnapshotTreeAsync(string, GitSnapshotPolicy, CancellationToken)"/> snapshot
/// includes. Tracked files are always snapshotted repository-wide regardless of size; filtering only applies to untracked
/// files, which are omitted without being added to the object store. Every snapshot compared with a checkpoint tree must
/// use the same policy (and activity directory) as the checkpoint's own snapshots, otherwise omitted files would look like
/// changes between them.
/// </summary>
public sealed record GitSnapshotPolicy
{
    /// <summary>Default untracked-file size cap: 2 MiB.</summary>
    public const long DefaultMaxUntrackedFileBytes = 2 * 1024 * 1024;

    /// <summary>The default turn-checkpoint policy: untracked files over <see cref="DefaultMaxUntrackedFileBytes"/> are omitted anywhere in the repository.</summary>
    public static GitSnapshotPolicy Default { get; } = new();

    /// <summary>Whole-tree snapshots with no size or directory filtering, for callers that explicitly need the entire worktree.</summary>
    public static GitSnapshotPolicy Unlimited { get; } = new() { MaxUntrackedFileBytes = 0 };

    /// <summary>
    /// The shared policy for a session working directory: untracked files are confined to that directory (tracked files
    /// stay repository-wide) and capped at <see cref="DefaultMaxUntrackedFileBytes"/>.
    /// </summary>
    public static GitSnapshotPolicy ForDirectory(string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        return new() { ActivityDirectory = workingDirectory };
    }

    /// <summary>
    /// Untracked files larger than this many bytes are left out of the snapshot; 0 or negative means no size limit.
    /// Tracked files are never size-limited.
    /// </summary>
    public long MaxUntrackedFileBytes { get; init; } = DefaultMaxUntrackedFileBytes;

    /// <summary>
    /// Directory (repository-relative or absolute inside the repository) under which untracked files are included; files
    /// outside it are left out, while tracked files elsewhere remain. Null or empty includes untracked files anywhere, and
    /// the repository root itself means the same.
    /// </summary>
    public string? ActivityDirectory { get; init; }
}
