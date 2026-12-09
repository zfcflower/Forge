using System.Collections.Concurrent;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>Live settings the git tools read on every call, so a change in the settings page applies to the next call.</summary>
public sealed record GitToolSettings
{
    public Func<GitPullStrategy> PullStrategy { get; init; } = static () => GitPullStrategy.FastForwardOnly;

    public Func<TimeSpan> NetworkTimeout { get; init; } = static () => TimeSpan.FromMinutes(2);

    /// <summary>
    /// The session's inline answer budget: how much text one tool answer carries (see <see cref="OutputBudget"/>). The git tools
    /// have no budget of their own - a diff read shows what one answer holds, which is the same number for every tool.
    /// </summary>
    public Func<int> InlineChars { get; init; } = static () => OutputBudget.DefaultInlineChars;
}

/// <summary>
/// Remembers, per session and worktree, what the agent has read of the branch diff at which HEAD (through <c>git_diff</c>
/// against the default base). PR creation refuses unless the last read of the full file list was made at the current HEAD
/// and every file of that list has since been shown in full at that HEAD, which is how the "self-review the whole diff"
/// gate is enforced in code. A read shows a limited amount of diff text, so a large change takes several reads; files
/// shown by reads narrowed with <c>paths</c> count towards it. Thread-safe; in memory only, so a restart requires a re-read.
/// </summary>
public sealed class GitReviewLedger
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class State
    {
        public string Head = string.Empty;

        /// <summary>The start ticket of the read that last set <see cref="Head"/>.</summary>
        public long Ticket;

        /// <summary>The files of the last unfiltered read at <see cref="Head"/>; null until there was one.</summary>
        public HashSet<string>? Required;

        public readonly HashSet<string> Covered = new(StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, State>> bySession =
        new(StringComparer.Ordinal);

    private long tickets;

    /// <summary>
    /// Numbers a read when it starts. A record that arrives for another HEAD than the stored one only replaces it when
    /// its read started later, so a slow read of an old HEAD cannot wipe what a newer read recorded.
    /// </summary>
    public long BeginRead() => Interlocked.Increment(ref tickets);

    /// <summary>Drops recorded diff reads for a session that was archived or deleted.</summary>
    public void RemoveSession(string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            bySession.TryRemove(sessionId, out _);
        }
    }

    /// <summary>
    /// Records an unfiltered read at <paramref name="headCommit"/>: <paramref name="allFiles"/> is every changed file the
    /// read found and <paramref name="shownFiles"/> those whose diff it showed in full. Files shown earlier at the same HEAD
    /// stay covered.
    /// </summary>
    public void RecordFullRead(string sessionId, string workingDirectory, string headCommit, long ticket, IEnumerable<string> allFiles, IEnumerable<string> shownFiles)
    {
        var state = StateFor(sessionId, workingDirectory, headCommit);
        lock (state)
        {
            if (!ResetOnNewHead(state, headCommit, ticket))
            {
                return;
            }

            state.Required = new HashSet<string>(allFiles, StringComparer.Ordinal);
            state.Covered.UnionWith(shownFiles);
        }
    }

    /// <summary>Records files shown in full by a read narrowed with paths; it never changes which files are required.</summary>
    public void RecordShown(string sessionId, string workingDirectory, string headCommit, long ticket, IEnumerable<string> shownFiles)
    {
        var state = StateFor(sessionId, workingDirectory, headCommit);
        lock (state)
        {
            if (!ResetOnNewHead(state, headCommit, ticket))
            {
                return;
            }

            state.Covered.UnionWith(shownFiles);
        }
    }

    /// <summary>
    /// What is still unread at <paramref name="headCommit"/>: null when no unfiltered read was made at exactly that HEAD
    /// (the full file list is not known yet), otherwise the changed files whose diff was not shown in full (empty = done).
    /// </summary>
    public IReadOnlyList<string>? Unread(string sessionId, string workingDirectory, string headCommit)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(workingDirectory) || string.IsNullOrWhiteSpace(headCommit))
        {
            return null;
        }

        if (!bySession.TryGetValue(sessionId, out var paths)
            || !paths.TryGetValue(WorkspacePaths.Normalize(workingDirectory), out var state))
        {
            return null;
        }

        lock (state)
        {
            if (state.Required is null || !string.Equals(state.Head, headCommit, StringComparison.Ordinal))
            {
                return null;
            }

            var unread = new List<string>();
            foreach (var file in state.Required)
            {
                if (!state.Covered.Contains(file))
                {
                    unread.Add(file);
                }
            }

            unread.Sort(StringComparer.Ordinal);
            return unread;
        }
    }

    /// <summary>The HEAD of the last unfiltered read, or null.</summary>
    public string? LastReviewed(string sessionId, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(workingDirectory))
        {
            return null;
        }

        if (!bySession.TryGetValue(sessionId, out var paths)
            || !paths.TryGetValue(WorkspacePaths.Normalize(workingDirectory), out var state))
        {
            return null;
        }

        lock (state)
        {
            return state.Required is not null ? state.Head : null;
        }
    }

    private State StateFor(string sessionId, string workingDirectory, string headCommit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(headCommit);
        var paths = bySession.GetOrAdd(sessionId, static _ => new ConcurrentDictionary<string, State>(PathComparer));
        return paths.GetOrAdd(WorkspacePaths.Normalize(workingDirectory), static _ => new State());
    }

    /// <summary>Switches the state to <paramref name="headCommit"/>; false when that would go back to an older read's HEAD.</summary>
    private static bool ResetOnNewHead(State state, string headCommit, long ticket)
    {
        if (string.Equals(state.Head, headCommit, StringComparison.Ordinal))
        {
            state.Ticket = Math.Max(state.Ticket, ticket);
            return true;
        }

        if (ticket < state.Ticket)
        {
            return false;
        }

        state.Head = headCommit;
        state.Ticket = ticket;
        state.Required = null;
        state.Covered.Clear();
        return true;
    }
}

/// <summary>
/// The agent's branch and remote tools. Every call works in <see cref="ToolContext.WorkingDirectory"/> (the session's
/// worktree). Read-only: <c>git_status</c>, <c>git_log</c>, <c>git_diff</c>, <c>git_fetch</c> (updates remote-tracking
/// refs only). Write: <c>git_branch</c> (create, switch, set upstream, delete) and <c>git_sync</c> (pull, push, rebase,
/// merge, continue, abort). Split by side effect instead of resolving it per call, so the approval policy sees a fixed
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

    private readonly GitReviewLedger ledger;

    /// <param name="commitScopes">
    /// Where a session may commit and over which paths; null leaves <c>git_commit</c> unregistered, which is what a host without
    /// a session store (a test, a standalone tool set) gets.
    /// </param>
    public GitTools(GitCli git, GitToolSettings settings, GitReviewLedger ledger, ISessionCommitScopeSource? commitScopes = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(ledger);

        this.ledger = ledger;
        Status = new GitStatusTool(git);
        Log = new GitLogTool(git);
        Diff = new GitDiffTool(git, ledger, settings.InlineChars);
        Fetch = new GitFetchTool(git, settings);
        Branch = new GitBranchTool(git);
        Sync = new GitSyncTool(git, settings);
        Commit = commitScopes is null ? null : new GitCommitTool(git, commitScopes);
        All = Commit is null ? [Status, Log, Diff, Fetch, Branch, Sync] : [Status, Log, Diff, Fetch, Branch, Sync, Commit];
    }

    /// <summary>
    /// <c>{}</c> → branch, HEAD, upstream, ahead/behind (as of the last fetch), remotes, in-progress operation,
    /// conflicted paths, and changed files (porcelain, capped at 200 with a count of the rest).
    /// </summary>
    public ITool Status { get; }

    /// <summary>Forgets per-session review-ledger state once a session is archived or closed.</summary>
    public void RemoveSession(string sessionId) => ledger.RemoveSession(sessionId);

    /// <summary>
    /// <c>{"revision"?: string, "limit"?: int (default 20, max 200)}</c> → exactly one line per commit
    /// (<c>shortsha subject</c>), newest first, no header and no trailing summary line. The description tells the agent to
    /// read the last 20 subjects before writing a commit subject and to follow the repository's style
    /// (Conventional Commits or prose).
    /// </summary>
    public ITool Log { get; }

    /// <summary>
    /// <c>{"base"?: string, "paths"?: string[], "stat_only"?: bool}</c> → <c>git diff &lt;base&gt;...HEAD</c> followed by the
    /// uncommitted working-tree diff (untracked files included). <c>base</c> defaults to the repository's default branch.
    /// The tool caps its own text (<see cref="GitDiffTool"/>): whole-file diffs are shown while they fit and the files left
    /// out are named, so nothing is spilled to an artifact and the model knows what it has not seen. A non-stat read
    /// against the default base records the files it showed in the <see cref="GitReviewLedger"/> (an unfiltered one also the
    /// full file list); <c>stat_only</c> and a non-default base never do.
    /// </summary>
    public ITool Diff { get; }

    /// <summary><c>{"remote"?: string}</c> → fetches and reports the new ahead/behind.</summary>
    public ITool Fetch { get; }

    /// <summary>
    /// <c>{"operation": "create"|"switch"|"set_upstream"|"delete", "name"?: string, "start_point"?: string,
    /// "upstream"?: string, "force"?: bool}</c>. Delete refuses the current branch and a branch checked out in any
    /// worktree.
    /// </summary>
    public ITool Branch { get; }

    /// <summary>
    /// <c>{"operation": "pull"|"push"|"rebase"|"merge"|"continue"|"abort", "onto"?: string, "remote"?: string,
    /// "set_upstream"?: bool, "force_with_lease"?: bool}</c>. Pull only fast-forwards when the strategy is ff-only,
    /// rebase or merge otherwise, per <see cref="GitToolSettings.PullStrategy"/>; the strategy is never taken from this
    /// call's arguments – the user owns it in settings. Push always re-reads the remote tip with ls-remote immediately
    /// before pushing and uses it as the lease; <c>set_upstream</c> defaults to true when the branch has no upstream.
    /// Rebase/merge do <b>not</b> fetch: they rebase onto <c>onto</c>, which defaults to the current branch's upstream and
    /// otherwise to <c>origin/&lt;default branch&gt;</c> as it was last fetched, so a fetch is the caller's explicit step
    /// (rationale: never rebase onto something you did not just look at). On conflicts the result lists the conflicted
    /// files and tells the agent to read both sides' history (<c>git log -p</c>) before resolving, then <c>continue</c>.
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
