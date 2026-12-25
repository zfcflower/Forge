using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using Avalonia.Media;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Lifecycle;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.Workspace;
using ICommand = System.Windows.Input.ICommand;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>The result of one tree plan: its rows, plus the child-session lookup later incremental refreshes reuse.</summary>
internal sealed record PlannedTree(
    List<TreeNodePlan> Plans,
    ILookup<string, SessionInfo> StoredChildren);

/// <summary>The project roots' HEAD as one refresh read it, and whether a stale cached answer was served for any of them.</summary>
internal sealed record ProjectHeadReads(IReadOnlyDictionary<string, GitHead> Heads, bool StaleUsed);

/// <summary>One planned node of a rebuild; plain data, so the tree can be planned on a pool thread.</summary>
internal sealed record TreeNodePlan(
    TreeNodeKind Kind,
    string Key,
    string Title,
    string Subtitle,
    bool IsRunning,
    ProjectInfo? Project,
    SessionInfo? Session,
    string WorktreePath,
    string? Branch,
    bool StartCollapsed,
    IReadOnlyList<TreeNodePlan> Children)
{
    /// <summary>The run state shown on an agent row, empty when the row has none.</summary>
    public string StatusText { get; init; } = string.Empty;

    /// <summary>Archived sessions of a history row; the row formats its title from it in the current language.</summary>
    public int HistoryCount { get; init; }

    /// <summary>Agent id of an agent row, empty for every other row; a click on the row opens that agent's tab.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Session an agent row belongs to, empty for every other row; the row needs it to find its agent again.</summary>
    public string AgentSessionId { get; init; } = string.Empty;

    /// <summary>True for an archived session row, whose subtitle is the archived label instead of the last-active stamp.</summary>
    public bool IsArchived { get; init; }

    /// <summary>
    /// True for the repository root checkout row: it reuses <see cref="TreeNodeKind.Worktree"/> so expansion, activation
    /// and the row's tools behave like any worktree, and only the icon and the detached label name the difference.
    /// </summary>
    public bool IsMainCheckout { get; init; }

    /// <summary>A workspace row's fork source branch (5.4 rule 6); null when the workspace is not a fork.</summary>
    public string? ForkOfBranch { get; init; }

    /// <summary>The fork's start commit, recorded with <see cref="ForkOfBranch"/>.</summary>
    public string? ForkBaseSha { get; init; }

    /// <summary>The workspace's active session, if any: the source of a fork from the workspace row.</summary>
    public SessionInfo? ActiveSession { get; init; }

    /// <summary>The main checkout's HEAD kind; a detached or unborn HEAD cannot be forked (5.3).</summary>
    public GitHeadKind? HeadKind { get; init; }

    /// <summary>The row's state mark, decided while planning (the directory probes run on the planning thread, never on a menu).</summary>
    public TreeRowMark RowMark { get; init; }

    /// <summary>A linked workspace's checkout state as the refresh read it; null when it was not read (5.3).</summary>
    public WorkspaceGitState? GitState { get; init; }

    /// <summary>The workspace has the repository's default branch checked out: no "rename branch" (5.4 rule 2).</summary>
    public bool IsDefaultBranch { get; init; }

    /// <summary>An archived session whose directory is gone: the row still offers restore, which rebuilds it (6.3). Probed while planning.</summary>
    public bool DirectoryMissing { get; init; }

    /// <summary>Git's reason for a <see cref="TreeRowMark.Prunable"/> workspace row (or its archived sessions), from the worktree list.</summary>
    public string? PrunableReason { get; init; }

    /// <summary>
    /// An archived session's workspace mark when git no longer treats it as a worktree (<see cref="TreeRowMark.Prunable"/>
    /// or <see cref="TreeRowMark.Unregistered"/>): restore is disabled with git's reason. None otherwise.
    /// </summary>
    public TreeRowMark WorkspaceMark { get; init; }

    /// <summary>
    /// The workspace's directory exists but git no longer treats it as a worktree (<see cref="TreeRowMark.Prunable"/> or
    /// <see cref="TreeRowMark.Unregistered"/>): what runs git in it is disabled, as for a missing directory.
    /// </summary>
    public bool IsStaleWorktree => RowMark is TreeRowMark.Prunable or TreeRowMark.Unregistered;
}

/// <summary>One agent of a session as the left panel shows it: the main agent, or a sub-agent and its parent link.</summary>
internal sealed record AgentNodeSnapshot(
    string AgentId,
    string? ParentAgentId,
    string Name,
    string StatusText,
    bool IsLive,
    bool IsMain);
