namespace Forge.Workspace;

/// <summary>How <see cref="GitCli.PullAsync"/> integrates the upstream. The default only fast-forwards.</summary>
public enum GitPullStrategy { FastForwardOnly, Rebase, Merge }

/// <summary>
/// Why a branch or remote operation failed, judged from git's exit code and stderr (git runs under <c>LC_ALL=C</c>,
/// so the messages are stable English). <see cref="None"/> means success.
/// </summary>
public enum GitRemoteFailureKind
{
    None,

    /// <summary>Credentials missing or rejected; git could not prompt because prompts are disabled.</summary>
    AuthenticationFailed,

    /// <summary>The remote moved and the update is not a fast-forward, or a lease no longer matches.</summary>
    NonFastForward,

    /// <summary>A rebase or merge stopped on conflicts; the repository is left in that operation.</summary>
    Conflict,

    /// <summary>The remote name or the remote repository does not exist.</summary>
    RemoteNotFound,

    /// <summary>The current branch has no upstream and none was given.</summary>
    NoUpstream,

    /// <summary>The working tree has changes that the operation would overwrite or that it refuses to run with.</summary>
    DirtyWorkTree,

    /// <summary>Host unreachable, DNS, TLS or connection failures.</summary>
    Network,

    TimedOut,

    Other,
}

/// <summary>The in-progress multi-step operation that left the working tree mid-way, if any.</summary>
public enum GitOperationKind { None, Rebase, Merge, CherryPick, Revert }

/// <summary>
/// Branch, upstream and divergence from one <c>git status --porcelain=v2 --branch</c> read. Ahead/behind are relative
/// to the last fetched state of the upstream (they are only as fresh as the last fetch), and null when there is no
/// upstream or it is gone. <see cref="Branch"/> is null when HEAD is detached and null in an unborn repository;
/// <see cref="HeadCommit"/> is null only in an unborn repository, and never the all-zero placeholder oid.
/// </summary>
public sealed record GitBranchStatus(
    string? Branch,
    string? HeadCommit,
    string? Upstream,
    int? Ahead,
    int? Behind,
    bool IsDetached,
    bool UpstreamGone);

/// <summary>A configured remote.</summary>
public sealed record GitRemote(string Name, string FetchUrl, string? PushUrl);

/// <summary>The current conflict situation: which operation is in progress and which paths are unmerged.</summary>
public sealed record GitConflictState(GitOperationKind Operation, IReadOnlyList<string> ConflictedPaths)
{
    public bool InProgress => Operation != GitOperationKind.None;
}

/// <summary>
/// Outcome of a branch or remote operation. Expected failures (auth, non-fast-forward, conflicts, missing remote) are
/// reported here, never thrown; only cancellation throws. <see cref="StandardError"/> is git's raw stderr, kept for
/// display.
/// </summary>
public sealed record GitRemoteResult(GitRemoteFailureKind Failure, string Message, string StandardError)
{
    public bool Success => Failure == GitRemoteFailureKind.None;

    public static GitRemoteResult Ok(string message) => new(GitRemoteFailureKind.None, message, string.Empty);
}

/// <summary>
/// A remote ref read freshly with <c>ls-remote</c>; <see cref="Commit"/> is null when the ref does not exist (that is a
/// successful read, not a failure). A remote that does not exist is a failed read with
/// <see cref="GitRemoteFailureKind.RemoteNotFound"/>.
/// </summary>
public sealed record GitRemoteRef(GitRemoteResult Result, string? Commit);

public sealed record GitPushOptions
{
    /// <summary>Remote to push to; null means the branch's configured push remote (a tag push has none), else <c>origin</c>.</summary>
    public string? Remote { get; init; }

    /// <summary>Local branch to push; null means the current branch. Ignored when <see cref="Tag"/> is set.</summary>
    public string? Branch { get; init; }

    /// <summary>
    /// Tag to push instead of a branch (<c>refs/tags/&lt;tag&gt;:refs/tags/&lt;tag&gt;</c>); it must already exist locally.
    /// <see cref="SetUpstream"/> and <see cref="SourceCommit"/> describe a branch push and are rejected with it.
    /// </summary>
    public string? Tag { get; init; }

    /// <summary>Pass <c>-u</c> so the pushed branch becomes the upstream (first push). A tag push has no upstream.</summary>
    public bool SetUpstream { get; init; }

    /// <summary>
    /// Rewrites the remote ref (branch, or tag with <see cref="Tag"/>) only if it still points at
    /// <see cref="ExpectedRemoteCommit"/> (<c>--force-with-lease=&lt;ref&gt;:&lt;sha&gt;</c>). Without an expected commit the
    /// push is a plain push; a lease is never taken against a cached remote-tracking ref.
    /// </summary>
    public bool ForceWithLease { get; init; }

    /// <summary>
    /// The remote tip the caller observed just now via <see cref="GitCli.LsRemoteAsync"/> (a branch) or
    /// <see cref="GitCli.LsRemoteTagAsync"/> (a tag; for an annotated tag this is the tag object's id); empty string means the
    /// ref must not exist yet. A lease that no longer matches – including this case – is reported as
    /// <see cref="GitRemoteFailureKind.NonFastForward"/>: the remote moved and nothing was pushed.
    /// </summary>
    public string? ExpectedRemoteCommit { get; init; }

    /// <summary>
    /// Pushes exactly this commit to <c>refs/heads/&lt;branch&gt;</c> instead of the local branch ref, so whatever happens to
    /// the branch between the caller's check and the push (a new commit landing on HEAD) cannot be published. When
    /// <see cref="SetUpstream"/> is set, the upstream configuration is written after a successful push, because
    /// <c>git push -u</c> only records an upstream for a pushed branch ref.
    /// </summary>
    public string? SourceCommit { get; init; }
}

/// <summary>Per-call knobs shared by the network operations.</summary>
public sealed record GitNetworkOptions
{
    /// <summary>Overrides <see cref="GitCli.NetworkTimeout"/>.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>When set, git's own transport allowlist (<c>GIT_ALLOW_PROTOCOL</c>) for this one command.</summary>
    public string? AllowedProtocols { get; init; }
}

/// <summary>Reads the parts of a git remote address. Pure string work: no process, no configuration, no network.</summary>
public static class GitRemoteAddress
{
    /// <summary>The host of a remote address, or null for a local path (including a Windows drive path) or anything without one.</summary>
    public static string? Host(string? url) => Split(url)?.Host;

    /// <summary>
    /// Host, path and scheme of <c>https://host/...</c>, <c>ssh://git@host:22/...</c>, <c>git://host/...</c> (scheme set) or the
    /// scp-like <c>[user@]host:path</c> (scheme null). Null for a local path – a leading <c>/</c>, <c>.</c>, <c>\</c> or
    /// <c>~</c>, or a single letter before the colon (a drive) – or anything without a host.
    /// </summary>
    public static (string Host, string Path, string? Scheme)? Split(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var text = url.Trim();
        if (text.Contains("://", StringComparison.Ordinal))
        {
            return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0
                ? (uri.Host, uri.AbsolutePath, uri.Scheme)
                : null;
        }

        if (text[0] is '/' or '.' or '\\' or '~')
        {
            return null;
        }

        var colon = text.IndexOf(':');
        if (colon <= 0 || colon == text.Length - 1)
        {
            return null;
        }

        var authority = text[..colon];
        var at = authority.LastIndexOf('@');
        var host = at >= 0 ? authority[(at + 1)..] : authority;
        return host.Length < 2 || host.Contains('/') || host.Contains('\\')
            ? null
            : (host, text[(colon + 1)..], null);
    }
}
