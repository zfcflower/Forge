namespace Forge.Abstractions;

/// <summary>How far a session's commits reach inside the worktree it works in.</summary>
public enum SessionCommitScopeKind
{
    /// <summary>
    /// The caller owns its whole worktree unconditionally: its commits take everything uncommitted there, and its step gate
    /// judges the whole tree. Retained for explicit whole-worktree callers; live sessions resolve to <see cref="Own"/> so
    /// unrelated WIP in the worktree is isolated by turn checkpoints.
    /// </summary>
    Root,

    /// <summary>
    /// The session commits, checks and fingerprints only <see cref="SessionCommitScope.Paths"/> - the paths its own turns
    /// changed (tracked via turn checkpoints). Used for both root sessions and user-driven child sessions so pre-existing
    /// WIP or another session's work in the worktree is never swept in.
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
/// answer does not depend on which tab or agent asked: <c>parent_session_id</c> and <c>child_driver</c> decide whether the
/// session commits its own turn-checkpoint paths (<see cref="SessionCommitScopeKind.Own"/>) or nothing
/// (<see cref="SessionCommitScopeKind.None"/>).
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
