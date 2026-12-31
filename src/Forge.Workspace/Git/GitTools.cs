using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>Live settings the git tools read on every call, so a change in the settings page applies to the next call.</summary>
public sealed record GitToolSettings
{
    public Func<GitPullStrategy> PullStrategy { get; init; } = static () => GitPullStrategy.FastForwardOnly;

    public Func<TimeSpan> NetworkTimeout { get; init; } = static () => TimeSpan.FromMinutes(2);

    /// <summary>
    /// The session's inline answer budget: how many UTF-8 bytes one tool answer carries (see <see cref="OutputBudget"/>). The
    /// git tools have no budget of their own - a diff read shows what one answer holds, which is the same number for every tool.
    /// </summary>
    public Func<int> InlineBytes { get; init; } = static () => OutputBudget.DefaultInlineBytes;

    /// <summary>The session's answer line ceiling, read on every call like <see cref="InlineBytes"/>.</summary>
    public Func<int> MaxLines { get; init; } = static () => OutputBudget.DefaultMaxLines;
}

/// <summary>
/// The agent's branch and remote tools. Every call works in <see cref="ToolContext.WorkingDirectory"/> (the session's
/// worktree). Read-only: <c>git_status</c>, <c>git_log</c>, <c>git_diff</c>. Write: <c>git_fetch</c> (network: reaches the
/// remote and prunes remote-tracking refs), <c>git_branch</c> (create, switch, set upstream, delete) and <c>git_sync</c> (pull,
/// push a branch or a tag, rebase, merge, continue, abort). Split by side effect instead of resolving it per call, so the approval policy sees a fixed
/// side effect per tool name. Results are compact text the model can read; failures are tool errors that name the
/// <see cref="GitRemoteFailureKind"/> and the next step to take.
/// </summary>
public sealed class GitTools
{
    public const string StatusName = "git_status";
    public const string LogName = "git_log";
    public const string DiffName = "git_diff";
    public const string FetchName = "git_fetch";
    public const string BranchName = "git_branch";
    public const string SyncName = "git_sync";
    public const string CommitName = GitToolNames.Commit;

    /// <param name="commitScopes">
    /// Where a session may commit and over which paths; null leaves <c>git_commit</c> unregistered, which is what a host without
    /// a session store (a test, a standalone tool set) gets.
    /// </param>
    /// <param name="turnCheckpoints">
    /// The write journal a committed path is released from, so a path two sessions recorded stays committable once it lands;
    /// null leaves the journal alone.
    /// </param>
    public GitTools(
        GitCli git,
        GitToolSettings settings,
        ISessionCommitScopeSource? commitScopes = null,
        ITurnCheckpointStore? turnCheckpoints = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(settings);

        Status = new GitStatusTool(git);
        Log = new GitLogTool(git);
        Diff = new GitDiffTool(git, settings.InlineBytes, settings.MaxLines);
        Fetch = new GitFetchTool(git, settings);
        Branch = new GitBranchTool(git);
        Sync = new GitSyncTool(git, settings);
        Commit = commitScopes is null
            ? null
            : new GitCommitTool(
                git,
                commitScopes,
                turnCheckpoints
                ?? throw new ArgumentNullException(nameof(turnCheckpoints), "git_commit releases committed paths from the write journal, so it needs the journal store."));
        All = Commit is null ? [Status, Log, Diff, Fetch, Branch, Sync] : [Status, Log, Diff, Fetch, Branch, Sync, Commit];
    }

    /// <summary>
    /// <c>{}</c> → branch, HEAD, upstream, ahead/behind (as of the last fetch), remotes, in-progress operation,
    /// conflicted paths, and changed files (porcelain, capped at 200 with a count of the rest).
    /// </summary>
    public ITool Status { get; }

    /// <summary>
    /// <c>{"revision"?: string, "limit"?: int (default 20, max 200)}</c> → exactly one line per commit
    /// (<c>shortsha subject</c>), newest first, no header and no trailing summary line. The description tells the agent to
    /// read the last 20 subjects before writing a commit subject and to follow the repository's style
    /// (Conventional Commits or prose).
    /// </summary>
    public ITool Log { get; }

    /// <summary>
    /// <c>{"base"?: string, "paths"?: string[], "statOnly"?: bool}</c> → <c>git diff &lt;base&gt;...HEAD</c> followed by the
    /// uncommitted working-tree diff (untracked files included). <c>base</c> defaults to the repository's default branch.
    /// The tool caps its own text (<see cref="GitDiffTool"/>): whole-file diffs are shown while they fit and the files left
    /// out are named, so nothing is spilled except a single file larger than the budget, which arrives as a preview (the
    /// loop saves the full text to a file when the answer still exceeds the session budget); the model knows what it has not seen.
    /// </summary>
    public ITool Diff { get; }

    /// <summary><c>{"remote"?: string}</c> → fetches and reports the new ahead/behind.</summary>
    public ITool Fetch { get; }

    /// <summary>
    /// <c>{"operation": "create"|"switch"|"set_upstream"|"delete", "name"?: string, "startPoint"?: string,
    /// "upstream"?: string, "force"?: bool}</c>. Delete refuses the current branch and a branch checked out in any
    /// worktree.
    /// </summary>
    public ITool Branch { get; }

    /// <summary>
    /// <c>{"operation": "pull"|"push"|"rebase"|"merge"|"continue"|"abort", "onto"?: string, "remote"?: string,
    /// "setUpstream"?: bool, "forceWithLease"?: bool, "tag"?: string}</c>. Pull only fast-forwards when the strategy is ff-only,
    /// rebase or merge otherwise, per <see cref="GitToolSettings.PullStrategy"/>; the strategy is never taken from this
    /// call's arguments – the user owns it in settings. Push always re-reads the remote tip with ls-remote immediately
    /// before pushing and uses it as the lease; <c>set_upstream</c> defaults to true when the branch has no upstream.
    /// Push with <c>tag</c> pushes that local tag (<c>refs/tags/&lt;tag&gt;</c>) instead of the branch, leased against the
    /// remote tag the same way; the tag itself is created through shell (<c>git tag</c>), which owns the repository commands
    /// no tool covers. Rebase/merge do <b>not</b> fetch: they rebase onto <c>onto</c>, which defaults to the current branch's
    /// upstream and otherwise to <c>origin/&lt;default branch&gt;</c> as it was last fetched, so a fetch is the caller's
    /// explicit step (rationale: never rebase onto something you did not just look at). On conflicts the result lists the
    /// conflicted files and tells the agent to read both sides' history (<c>git log -p</c>) before resolving, then
    /// <c>continue</c>.
    /// </summary>
    public ITool Sync { get; }

    /// <summary>
    /// <c>{"subject": string, "body"?: string}</c> → commits the paths this session's own turns changed (only those, pathspec
    /// limited), with the subject as the message's first line. Absent when the host has no session commit scope to resolve,
    /// and Core only shows it to a session the user drives.
    /// </summary>
    public ITool? Commit { get; }

    /// <summary>Every tool of this set, for registration.</summary>
    public IReadOnlyList<ITool> All { get; }
}
