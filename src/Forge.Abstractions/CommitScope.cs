namespace Forge.Abstractions;

/// <summary>How far a session's commits reach inside the worktree it works in.</summary>
public enum SessionCommitScopeKind
{
    /// <summary>
    /// The session owns its worktree: its commits take everything uncommitted there, and its step gate judges the whole tree.
    /// A root session is this, and only a root session is.
    /// </summary>
    Root,

    /// <summary>
    /// A session the user opened under a root: it shares the root's worktree, so it commits, checks and fingerprints only
    /// <see cref="SessionCommitScope.Paths"/> - the paths its own turns changed.
    /// </summary>
    Own,

    /// <summary>
    /// Nothing of this session's own can be committed: a model-spawned sub-agent (it shares its parent's worktree and never
    /// commits into it), a session without a worktree, or one whose directory is not a git repository.
    /// <see cref="SessionCommitScope.Reason"/> says which, as a sentence the agent can read.
    /// </summary>
    None,
}

/// <summary>
/// The worktree a session's commits land in and how much of it they may take. Resolved from the session row alone, so the
/// answer does not depend on which tab or agent asked: <c>parent_session_id</c> decides the role, and a child counts as the
/// user's own only when <c>child_driver</c> is <c>user</c>.
/// </summary>
public sealed record SessionCommitScope(
    SessionCommitScopeKind Kind,
    string? WorktreePath = null,
    IReadOnlyList<string>? Paths = null,
    string? Reason = null)
{
    /// <summary>A session that owns its whole worktree.</summary>
    public static SessionCommitScope Root(string? worktreePath) => new(SessionCommitScopeKind.Root, worktreePath, []);

    /// <summary>A session narrowed to the paths its own turns changed (empty when it changed nothing yet).</summary>
    public static SessionCommitScope Own(string? worktreePath, IReadOnlyList<string> paths) =>
        new(SessionCommitScopeKind.Own, worktreePath, paths ?? []);

    /// <summary>A session with nothing to commit here, and why - the reason is shown to the agent.</summary>
    public static SessionCommitScope None(string reason) => new(SessionCommitScopeKind.None, null, [], reason);

    /// <summary>True for a scope a commit can be made in at all (the path itself is checked by the caller).</summary>
    public bool IsCommittable => Kind != SessionCommitScopeKind.None;
}

/// <summary>
/// The one place that answers "where may this session commit, and over which paths". Implemented by the app over its session
/// store, its turn checkpoints and git; the git tools of <c>Forge.Workspace</c> and the app's step committer both read the
/// answer, so a commit and the gate that guards it can never disagree about the session's own changes.
/// </summary>
public interface ISessionCommitScopeSource
{
    /// <summary>
    /// Resolves <paramref name="sessionId"/>'s commit scope. Expected failures (git could not be asked, the store failed) come
    /// back as <see cref="SessionCommitScopeKind.None"/> with a readable reason; only cancellation throws.
    /// </summary>
    Task<SessionCommitScope> ResolveAsync(string sessionId, CancellationToken ct);
}
