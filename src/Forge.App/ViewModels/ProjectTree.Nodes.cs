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

internal enum TreeNodeKind
{
    General,
    Project,
    Worktree,
    History,
    Session,
    MainAgent,
    SubAgent
}

/// <summary>
/// What one project-tree panel shows. General chats and registered projects are two docked panels of the left column, so
/// each owns its own tree (and its own refresh, commands and header tools) over the same registry and session catalog.
/// </summary>
internal enum TreeScope
{
    /// <summary>Both areas in one tree, as a single panel shows them.</summary>
    Both,

    /// <summary>Only the general workspace and its sessions.</summary>
    General,

    /// <summary>Only the registered projects, with their worktrees, sessions and history.</summary>
    Projects,
}

/// <summary>The state of an agent row, classified from its stored status text.</summary>
internal enum AgentState
{
    /// <summary>Finished but the stored messages do not say how, or the row has no agent status.</summary>
    Ended,
    Queued,
    Running,
    Completed,
    Failed,
    Stopped,
}

internal static class AgentStateClassifier
{
    /// <summary>
    /// Maps the status text of an agent row to its state; anything unknown is neutral "ended". The texts are compared in
    /// the current language: the snapshots are built at the same moment and rebuilt on a language switch, so the two
    /// always agree. Not constants any more, because the texts follow the UI language.
    /// </summary>
    public static AgentState Classify(string statusText)
    {
        if (Matches(statusText, SessionStrings.SubagentQueued))
        {
            return AgentState.Queued;
        }

        if (Matches(statusText, SessionStrings.SubagentRunning))
        {
            return AgentState.Running;
        }

        if (Matches(statusText, SessionStrings.SubagentCompleted))
        {
            return AgentState.Completed;
        }

        if (Matches(statusText, SessionStrings.SubagentFailed))
        {
            return AgentState.Failed;
        }

        return Matches(statusText, SessionStrings.SubagentStopped) ? AgentState.Stopped : AgentState.Ended;
    }

    private static bool Matches(string statusText, string candidate) =>
        string.Equals(statusText, candidate, StringComparison.Ordinal);
}

/// <summary>
/// One row of the left project tree. A single node type keeps the view to one template: projects hold worktrees,
/// worktrees hold sessions plus a collapsible history group, and the general section holds sessions only.
/// </summary>
/// <summary>The state mark after a row's title (lifecycle 5.1, 7.3-7.5); resolved in the current language on read.</summary>
internal enum TreeRowMark
{
    None,

    /// <summary>A workspace row whose sessions were all removed and whose directory is gone: greyed, restore workspace only.</summary>
    Recycled,

    /// <summary>A workspace row whose directory no longer exists while it still has sessions (5.3 "目录缺失").</summary>
    Missing,

    /// <summary>A removed (Deleted) session whose directory is gone.</summary>
    DirectoryRecycled,

    /// <summary>
    /// A workspace row whose directory exists but which <c>git worktree list --porcelain</c> marks prunable (its <c>.git</c>
    /// link no longer leads to the repository). Stale, unlike <see cref="Missing"/>: the folder is still there.
    /// </summary>
    Prunable,

    /// <summary>A workspace row whose directory exists but which the repository's worktree list does not name.</summary>
    Unregistered,

    /// <summary>
    /// A workspace row whose directory exists but whose git registration could not be read (the list failed): neither
    /// "normal" nor "stale", so nothing is disabled for it and the flows check after the click.
    /// </summary>
    Unverified,

    /// <summary>A removed (Deleted) session whose directory is still there (kept, shared, or rebuilt).</summary>
    Removed,
}

/// <summary>
/// The corner connector a parent session's child sessions hang on. A session row draws only the short stem that leaves its
/// expand chevron while its child sessions are shown; every child session row draws the vertical run under that chevron
/// plus the elbow turning into its own row, and the last child ends the run instead of carrying it on into the row below.
/// </summary>
internal enum TreeConnector
{
    None,

    /// <summary>A session row whose child sessions are on screen: the stem from its expand chevron to the row's bottom edge.</summary>
    ParentStem,

    /// <summary>A child session row with another child session below it: the vertical run goes through the whole row.</summary>
    ChildContinue,

    /// <summary>The last child session row: the vertical run stops where its own elbow turns into the row.</summary>
    ChildLast,
}

/// <summary>A repository workspace row as the removal and restore commands see it (7.3, 7.5).</summary>
internal sealed record WorkspaceTarget(ProjectInfo Project, string Directory, string? Branch, string? ForkOfBranch);

internal sealed partial class TreeNodeViewModel : NotifyingObject, IFlatTreeNode<TreeNodeViewModel>
{
    internal TreeNodePlan? CurrentPlan { get; set; }

    internal AsyncRelayCommand? CachedOpenCommand { get; set; }
    internal AsyncRelayCommand? CachedNewSessionCommand { get; set; }
    internal AsyncRelayCommand? CachedArchiveCommand { get; set; }
    internal AsyncRelayCommand? CachedRenameCommand { get; set; }
    internal AsyncRelayCommand? CachedRevealCommand { get; set; }
    internal AsyncRelayCommand? CachedRemoveCommand { get; set; }
    internal AsyncRelayCommand? CachedPairRemoteCommand { get; set; }
    internal AsyncRelayCommand? CachedRestoreCommand { get; set; }
    internal AsyncRelayCommand? CachedForkCommand { get; set; }
    internal AsyncRelayCommand? CachedForkSessionCommand { get; set; }
    internal AsyncRelayCommand? CachedMergeBackCommand { get; set; }
    internal AsyncRelayCommand? CachedSyncCommand { get; set; }
    internal AsyncRelayCommand? CachedAbortMergeCommand { get; set; }
    internal AsyncRelayCommand? CachedLinkCommand { get; set; }
    internal AsyncRelayCommand? CachedRenameBranchCommand { get; set; }
    internal RelayCommand? CachedVsCodeCommand { get; set; }
    internal Action? CachedFocused { get; set; }

    private bool isExpanded = true;
    private bool isRunning;
    private bool isActiveSession;
    private bool isActiveAgent;
    private string title = string.Empty;
    private string fullTitle = string.Empty;
    private string subtitle = string.Empty;
    private string statusText = string.Empty;
    private AgentState agentState = AgentState.Ended;
    private Geometry icon = TreeIcons.Session;
    private Geometry newSessionGlyph = TreeIcons.ChatAdd;
    private double newSessionGlyphSize = 12d;
    private string newSessionTipKey = ProjectStrings.Keys.ProjectNewSessionTooltip;
    private int historyCount;
    private bool needsRemote;
    private bool archived;
    private bool isMainCheckout;
    private string? forkOfBranch;
    private bool automationSession;
    private bool isConflicted;
    private bool isUnread;
    private bool hasQuestion;
    private TreeRowMark rowMark;

    public TreeNodeViewModel(TreeNodeKind kind)
    {
        Kind = kind;
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
    }

    /// <summary>Stable identity across rebuilds, so a refresh keeps this instance (and its expansion state).</summary>
    public string Key { get; init; } = string.Empty;

    public TreeNodeKind Kind { get; }

    public List<TreeNodeViewModel> Children { get; } = [];

    /// <summary>The flat row list the panel virtualizes; a tree node only knows its own subtree.</summary>
    IReadOnlyList<TreeNodeViewModel> IFlatTreeNode<TreeNodeViewModel>.Children => Children;

    /// <summary>Told by the panel when this row expands or collapses, so the flat row list splices its subtree.</summary>
    public Action<TreeNodeViewModel>? ExpansionChanged { get; set; }

    /// <summary>The icon of the row: a folder/project/session shape, or the shape of the agent kind for an agent.</summary>
    public Geometry Icon
    {
        get => icon;
        set => Set(ref icon, value);
    }

    /// <summary>
    /// Both weights of the row's glyph: the outlined one at rest and the filled twin while the row is the one in front
    /// (the active session, or the agent whose tab the bottom group shows). A row without a filled twin keeps the outlined
    /// glyph in both states - only the conversation shapes have one.
    /// </summary>
    public void SetGlyphs(Geometry resting, Geometry? active)
    {
        glyph = resting;
        glyphActive = active ?? resting;
        RefreshGlyph();
    }

    /// <summary>Repaints the glyph after the row became, or stopped being, the active one.</summary>
    public void RefreshGlyph() => Icon = IsActiveRow ? glyphActive : glyph;

    private Geometry glyph = TreeIcons.Session;
    private Geometry glyphActive = TreeIcons.Session;

    /// <summary>Indent step count; agent rows indent by level only and get no guide lines.</summary>
    public int Depth { get; private set; }

    public bool IsAgent => Kind is TreeNodeKind.MainAgent or TreeNodeKind.SubAgent;

    /// <summary>True for a project row: the heading of one registered project's subtree.</summary>
    public bool IsProject => Kind == TreeNodeKind.Project;

    /// <summary>True for a workspace row, the row that names its branch (the main checkout included).</summary>
    public bool IsWorktree => Kind == TreeNodeKind.Worktree;

    /// <summary>
    /// False for the rows that name a branch (a workspace row, the root checkout included - both are worktree rows): their
    /// menu is flat, with no bold default entry, because its first group is already ordered by the one entry the trailing
    /// "+" runs.
    /// </summary>
    public bool BoldsMenuDefault => Kind != TreeNodeKind.Worktree;

    /// <summary>
    /// True for the rows that head a subtree rather than name something you can be "on": a project and its workspaces.
    /// They expand and collapse; the pick belongs to the sessions and agents underneath.
    /// </summary>
    public bool IsHeadingRow => IsProject || IsWorktree;

    public void SetDepth(int depth)
    {
        if (Depth == depth)
        {
            return;
        }

        Depth = depth;
        OnPropertyChanged(nameof(Depth));
    }

    /// <summary>
    /// The row label. Project, worktree, session and agent rows show stored data (a name, a title, a task); the general
    /// and history rows have no data of their own, so their label is resolved in the current language on every read.
    /// </summary>
    public string Title
    {
        get
        {
            var label = Kind switch
            {
                TreeNodeKind.General => ProjectStrings.ProjectGeneralSection,
                TreeNodeKind.History => ProjectStrings.HistoryTitle(historyCount),
                // The repository root checkout has no branch name while HEAD is detached, so the plan leaves its stored title
                // empty and the label is resolved from the string table on every read, like the general and history rows.
                TreeNodeKind.Worktree when isMainCheckout && title.Length == 0 => ProjectStrings.ProjectMainCheckoutDetached,
                _ => title,
            };
            // The unread mark is not part of the text: the row draws it as a dot in front of the name, so it wears its own
            // colour instead of the label's.
            return label;
        }
        set => SetAndNotify(ref title, value, nameof(TitleTip));
    }

    /// <summary>The stored session title in full, shown in the row's tooltip when the label had to be shortened.</summary>
    public string? TitleTip =>
        Kind == TreeNodeKind.Session
        && fullTitle.Length > 0
        && !string.Equals(fullTitle, Title, StringComparison.Ordinal)
            ? fullTitle
            : null;

    /// <summary>The row's stored title before display shortening; only session rows carry one.</summary>
    public string FullTitle
    {
        get => fullTitle;
        set => SetAndNotify(ref fullTitle, value, nameof(TitleTip));
    }

    /// <summary>
    /// A session row whose whole turn ended while the user was looking somewhere else. The row draws it as a purple dot in
    /// front of the name and drops it as soon as the tab is shown; the shell writes it in place, so the row does not wait for a
    /// tree read. A part of a turn - a sub-agent finishing, a receipt landing - is not a turn end and does not raise it.
    /// </summary>
    public bool IsUnread
    {
        get => isUnread;
        set => SetAndNotify(ref isUnread, value, nameof(Title));
    }

    /// <summary>
    /// The row's agent is waiting for the user's answer (`ask_user_question`): a mark in front of its name, so a question docked behind
    /// another tab is still visible from the tree. Written in place by the shell from the approval queue, and re-read from it on
    /// every rebuild.
    /// </summary>
    public bool HasQuestion
    {
        get => hasQuestion;
        set => Set(ref hasQuestion, value);
    }

    /// <summary>
    /// True for the repository root checkout row, the first child of a project row. It is a worktree row in every other
    /// way (same expansion, row action, context menu and trailing "+"), so only the icon and the detached label differ.
    /// </summary>
    public bool IsMainCheckout
    {
        get => isMainCheckout;
        set => SetAndNotify(ref isMainCheckout, value, nameof(Title));
    }

    /// <summary>Archived sessions of a history row; the row title is formatted from it, so it follows the language too.</summary>
    public int HistoryCount
    {
        get => historyCount;
        set => SetAndNotify(ref historyCount, value, nameof(Title));
    }

    /// <summary>True for an archived session row: its subtitle is the archived label, resolved on read.</summary>
    public bool IsArchived
    {
        get => archived;
        set
        {
            if (archived == value)
            {
                return;
            }

            archived = value;
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(HasSubtitle));
        }
    }

    /// <summary>The grey second line: a path, the last-active stamp, or the archived label of a session row.</summary>
    public string Subtitle
    {
        get => archived ? ProjectStrings.ProjectArchivedSubtitle : subtitle;
        set => SetAndNotify(ref subtitle, value, nameof(HasSubtitle));
    }

    public bool HasSubtitle => archived || subtitle.Length > 0;

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (SetAndNotify(ref isExpanded, value, nameof(ChevronRotated)))
            {
                ExpansionChanged?.Invoke(this);
            }
        }
    }

    /// <summary>The chevron points right when collapsed and down when expanded; the view rotates it.</summary>
    public bool ChevronRotated => isExpanded;

    public bool HasToggle => Children.Count > 0;

    /// <summary>
    /// The glyph on the row's trailing "+": the plain plus where the button starts a conversation, the branch glyph on a
    /// project row where it starts a worktree. Two different actions, so one shared plus would hide the difference.
    /// </summary>
    public Geometry NewSessionGlyph
    {
        get => newSessionGlyph;
        set => Set(ref newSessionGlyph, value);
    }

    /// <summary>
    /// Pixel size of <see cref="NewSessionGlyph"/>: the project row draws its button at 16 px, every other row at 14 px — two
    /// steps above the 12 px inline marks, so the row's one trailing tool reads as a button and not as a glyph in the text.
    /// </summary>
    public double NewSessionGlyphSize
    {
        get => newSessionGlyphSize;
        set => Set(ref newSessionGlyphSize, value);
    }

    /// <summary>The trailing "+" tooltip, resolved from its key on read so it follows a language switch like every row label.</summary>
    public string NewSessionTooltip => Loc.Instance[newSessionTipKey];

    /// <summary>The key the trailing "+" tooltip is resolved from; the project row names a branch, every other row a session.</summary>
    public string NewSessionTipKey
    {
        get => newSessionTipKey;
        set => SetAndNotify(ref newSessionTipKey, value, nameof(NewSessionTooltip));
    }

    /// <summary>True on a repository project row whose repository has no remote; shows the "pair a remote" button.</summary>
    public bool NeedsRemote
    {
        get => needsRemote;
        set => Set(ref needsRemote, value);
    }

    /// <summary>The "pair a remote" button's command; null on every row but a project row.</summary>
    public ICommand? PairRemoteCommand { get; set; }

    public string PairRemoteTooltip => PairingStrings.ProjectPairRemoteTip;

    /// <summary>The trailing "+"; a project that is not a git repository has no "new workspace…" to offer (5.2).</summary>
    public bool HasNewSession => NewSessionCommand is not null && !IsPlainProject;

    public bool IsRunning
    {
        get => isRunning;
        set => SetAndNotify(ref isRunning, value, nameof(RunningText));
    }

    /// <summary>
    /// The row's trailing running dot: this row's own run, or the run of anything under it. A session whose turn already ended
    /// still holds agents that run on, and a parent agent holds the children it delegated to - the tree is folded most of the
    /// time, so only a mark that travels up the whole subtree tells a reader that something down there is still going. Only
    /// conversation rows draw it: a row that merely groups sessions (a project name row, a branch/worktree row, the general
    /// section or the history row) never shows a run of its own.
    /// </summary>
    public bool ShowsRunningDot { get; private set; }

    /// <summary>True for the rows that draw a run mark - session rows and agent rows; the grouping rows over them do not.</summary>
    private bool ShowsRunMark => IsAgent || Kind is TreeNodeKind.Session;

    /// <summary>
    /// Re-reads <see cref="ShowsRunningDot"/> from this row and its whole subtree (bottom-up), and answers whether anything here
    /// runs. Called by the panel after a rebuild, an agent-tree refresh or a session turning - the three moments the answer moves.
    /// </summary>
    internal bool RefreshRunState()
    {
        var runs = IsRunning;
        foreach (var child in Children)
        {
            runs |= child.RefreshRunState();
        }

        var shows = runs && ShowsRunMark;
        if (ShowsRunningDot != shows)
        {
            ShowsRunningDot = shows;
            // An agent row's glyph is derived from this one: the dot takes over from the check while a child runs.
            OnPropertyChanged(nameof(ShowsRunningDot));
            OnPropertyChanged(nameof(ShowsStatusDot));
            OnPropertyChanged(nameof(ShowsStatusCheck));
        }

        return runs;
    }

    public bool IsActiveSession
    {
        get => isActiveSession;
        set => SetAndNotify(ref isActiveSession, value, nameof(IsActiveRow));
    }

    /// <summary>True for the agent row whose tab the bottom group is showing, so the tree and that group agree.</summary>
    public bool IsActiveAgent
    {
        get => isActiveAgent;
        set => SetAndNotify(ref isActiveAgent, value, nameof(IsActiveRow));
    }

    /// <summary>The row the main region (a session) or the bottom group (a sub-agent) is currently showing.</summary>
    public bool IsActiveRow => isActiveSession || isActiveAgent;

    /// <summary>Agent id of an agent row, empty for every other row; the shell matches it against the open tabs.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>
    /// The session an agent row belongs to, empty for every other row: an agent id is only unique inside its own session
    /// (each session's scheduler numbers its agents per kind from 1), so the row is identified by the pair.
    /// </summary>
    public string AgentSessionId { get; init; } = string.Empty;

    public string RunningText => isRunning ? ProjectStrings.ProjectRunning : string.Empty;

    /// <summary>
    /// Re-raises the labels this row resolves from the current language. The owning panel calls it on a language switch;
    /// a row must not subscribe to the language event itself, or every tree row would outlive the tree inside the string table.
    /// </summary>
    public void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(RunningText));
        OnPropertyChanged(nameof(NewSessionTooltip));
        OnPropertyChanged(nameof(PairRemoteTooltip));
        OnPropertyChanged(nameof(ForkLabel));
        OnPropertyChanged(nameof(MergeBackHeader));
        OnPropertyChanged(nameof(SyncHeader));
        OnPropertyChanged(nameof(AbortMergeHeader));
        OnPropertyChanged(nameof(RowMarkText));
    }

    /// <summary>The state line of the row: an agent's run state, or empty when the row has none.</summary>
    public string StatusText
    {
        get => statusText;
        set
        {
            if (Set(ref statusText, value))
            {
                if (IsAgent)
                {
                    AgentState = AgentStateClassifier.Classify(statusText);
                }

                OnPropertyChanged(nameof(HasStatusText));
                OnPropertyChanged(nameof(HasStatusGlyph));
                OnPropertyChanged(nameof(ShowsStatusDot));
                OnPropertyChanged(nameof(ShowsStatusCheck));
            }
        }
    }

    public bool HasStatusText => statusText.Length > 0;

    /// <summary>
    /// An agent row's state is drawn, not spelled: a dot while it is queued, running or ended badly, a check once it finished
    /// fine. The text stays as the row's tooltip, so nothing is lost for a reader who needs the words.
    /// </summary>
    public bool HasStatusGlyph => IsAgent && HasStatusText;

    /// <summary>
    /// The dot wears the row's fate - or its subtree's run, which wins over every fate: a finished agent whose own child still
    /// works is not a finished row, and a green check over it would say the opposite of what the tree knows.
    /// </summary>
    public bool ShowsStatusDot => HasStatusGlyph && (agentState != AgentState.Completed || ShowsRunningDot);

    public bool ShowsStatusCheck => HasStatusGlyph && agentState == AgentState.Completed && !ShowsRunningDot;

    /// <summary>The classified state of an agent row, derived from <see cref="StatusText"/>; neutral for other rows.</summary>
    public AgentState AgentState
    {
        get => agentState;
        private set
        {
            if (agentState == value)
            {
                return;
            }

            agentState = value;
            OnPropertyChanged(nameof(AgentState));
            OnPropertyChanged(nameof(IsAgentRunning));
            OnPropertyChanged(nameof(IsAgentQueued));
            OnPropertyChanged(nameof(IsAgentCompleted));
            OnPropertyChanged(nameof(IsAgentFailed));
            OnPropertyChanged(nameof(IsAgentStopped));
            OnPropertyChanged(nameof(ShowsStatusDot));
            OnPropertyChanged(nameof(ShowsStatusCheck));
        }
    }

    public bool IsAgentRunning => agentState == AgentState.Running;

    public bool IsAgentQueued => agentState == AgentState.Queued;

    public bool IsAgentCompleted => agentState == AgentState.Completed;

    public bool IsAgentFailed => agentState == AgentState.Failed;

    public bool IsAgentStopped => agentState == AgentState.Stopped;

    public string SessionId { get; init; } = string.Empty;

    public string SessionStatus { get; init; } = string.Empty;

    public ICommand ToggleCommand { get; }

    public ICommand? OpenCommand { get; private set; }

    public ICommand? NewSessionCommand { get; private set; }

    public ICommand? ArchiveCommand { get; private set; }

    public ICommand? RenameCommand { get; private set; }

    public ICommand? RevealCommand { get; private set; }

    public ICommand? RemoveCommand { get; private set; }

    /// <summary>"Parallel fork…" (a workspace row) or "parallel fork (inherit this session)…" (an active session row, 6.5).</summary>
    public ICommand? ForkCommand { get; private set; }

    /// <summary>"Fork conversation" on an active root session row: copies the whole stored history into a new session.</summary>
    public ICommand? ForkSessionCommand { get; private set; }

    /// <summary>"Merge back into &lt;source&gt;…" on a fork workspace row (6.6).</summary>
    public ICommand? MergeBackCommand { get; private set; }

    /// <summary>"Sync from &lt;source&gt;…" on a fork workspace row (6.6).</summary>
    public ICommand? SyncCommand { get; private set; }

    /// <summary>"Abort the merge" on a workspace row in the merge-conflict state (6.6 step 5).</summary>
    public ICommand? AbortMergeCommand { get; private set; }

    public bool HasFork => ForkCommand is not null;

    public bool HasMergeBack => MergeBackCommand is not null;

    public bool HasSync => SyncCommand is not null;

    /// <summary>The abort entry shows only while the row's workspace is in a merge conflict (the in-memory snapshot).</summary>
    public bool HasAbortMerge => AbortMergeCommand is not null && isConflicted;

    /// <summary>A repository workspace row's directory, the key of its in-memory states; null for every other row.</summary>
    public string? WorkspaceDirectory { get; private set; }

    /// <summary>The merge-conflict flag of <see cref="WorkspaceDirectory"/>, copied from the snapshot (section 2).</summary>
    public bool IsConflicted
    {
        get => isConflicted;
        set => SetAndNotify(ref isConflicted, value, nameof(HasAbortMerge));
    }

    public string MergeBackHeader => forkOfBranch is null ? string.Empty : ForkStrings.LifecycleMergeMenuMergeBack(forkOfBranch);

    public string SyncHeader => forkOfBranch is null ? string.Empty : ForkStrings.LifecycleMergeMenuSync(forkOfBranch);

    public static string AbortMergeHeader => ForkStrings.LifecycleMergeMenuAbort;

    /// <summary>
    /// The source branch of a fork workspace row (5.4 rule 6: the workspace's most recent session that records one,
    /// history included); null for every other row.
    /// </summary>
    public string? ForkOfBranch
    {
        get => forkOfBranch;
        set
        {
            if (SetAndNotify(ref forkOfBranch, value, nameof(ForkLabel)))
            {
                OnPropertyChanged(nameof(HasForkLabel));
                OnPropertyChanged(nameof(MergeBackHeader));
                OnPropertyChanged(nameof(SyncHeader));
            }
        }
    }

    /// <summary>A session row an automation created (a scratch run or an automation's own branch session).</summary>
    public bool IsAutomationSession
    {
        get => automationSession;
        set => Set(ref automationSession, value);
    }

    /// <summary>"⑂ forked from &lt;source&gt;" after a fork workspace row's title.</summary>
    public string ForkLabel => forkOfBranch is null ? string.Empty : ForkStrings.LifecycleForkForkedFrom(forkOfBranch);

    public bool HasForkLabel => forkOfBranch is not null;

    /// <summary>The row's state mark (recycled, directory missing, removed); <see cref="TreeRowMark.None"/> for most rows.</summary>
    public TreeRowMark RowMark
    {
        get => rowMark;
        set
        {
            if (SetAndNotify(ref rowMark, value, nameof(RowMarkText)))
            {
                OnPropertyChanged(nameof(HasRowMark));
                OnPropertyChanged(nameof(IsRecycled));
            }
        }
    }

    public string RowMarkText => rowMark switch
    {
        TreeRowMark.Recycled => RemovalStrings.LifecycleRowRecycled,
        TreeRowMark.Missing => RemovalStrings.LifecycleRowMissing,
        TreeRowMark.DirectoryRecycled => RemovalStrings.LifecycleRowDirectoryRecycled,
        TreeRowMark.Removed => RemovalStrings.LifecycleRowRemoved,
        TreeRowMark.Prunable => RemovalStrings.LifecycleRowPrunable,
        TreeRowMark.Unregistered => RemovalStrings.LifecycleRowUnregistered,
        TreeRowMark.Unverified => RemovalStrings.LifecycleRowUnverified,
        _ => string.Empty,
    };

    public bool HasRowMark => rowMark != TreeRowMark.None;

    /// <summary>A recycled workspace row: drawn greyed (5.1).</summary>
    public bool IsRecycled => rowMark == TreeRowMark.Recycled;

    /// <summary>
    /// The corner connector this row draws (see <see cref="TreeConnector"/>). The row never derives it itself: only the
    /// tree knows the siblings and the expansion state it depends on, and it sets the value when it merges rows and when a
    /// row expands or collapses.
    /// </summary>
    public TreeConnector Connector { get; private set; }

    /// <summary>Gives the row the connector it draws; set by the tree when the rows are merged or a row changes expansion.</summary>
    public void SetConnector(TreeConnector connector)
    {
        if (Connector == connector)
        {
            return;
        }

        Connector = connector;
        OnPropertyChanged(nameof(Connector));
    }

    /// <summary>"Restore session" on a history session row, "restore workspace" on a recycled workspace row (7.4, 7.5).</summary>
    public ICommand? RestoreCommand { get; private set; }

    /// <summary>Replaces the restore entry of a reused node; null hides the entry.</summary>
    public void SetRestoreCommand(ICommand? restore)
    {
        if (ReferenceEquals(RestoreCommand, restore))
        {
            return;
        }

        RestoreCommand = restore;
        OnPropertyChanged(nameof(RestoreCommand));
    }

    public void SetForkSessionCommand(ICommand? command)
    {
        if (ReferenceEquals(ForkSessionCommand, command))
        {
            return;
        }

        ForkSessionCommand = command;
        OnPropertyChanged(nameof(ForkSessionCommand));
    }

    /// <summary>Replaces the lifecycle commands (6.5, 6.6) of a reused node; null hides the entry.</summary>
    public void SetLifecycleCommands(string? workspaceDirectory, ICommand? fork, ICommand? mergeBack, ICommand? sync, ICommand? abortMerge)
    {
        WorkspaceDirectory = workspaceDirectory;
        var hadFork = HasFork;
        var hadMerge = HasMergeBack;
        var hadSync = HasSync;
        var hadAbort = HasAbortMerge;

        if (!ReferenceEquals(ForkCommand, fork))
        {
            ForkCommand = fork;
            OnPropertyChanged(nameof(ForkCommand));
        }

        if (!ReferenceEquals(MergeBackCommand, mergeBack))
        {
            MergeBackCommand = mergeBack;
            OnPropertyChanged(nameof(MergeBackCommand));
        }

        if (!ReferenceEquals(SyncCommand, sync))
        {
            SyncCommand = sync;
            OnPropertyChanged(nameof(SyncCommand));
        }

        if (!ReferenceEquals(AbortMergeCommand, abortMerge))
        {
            AbortMergeCommand = abortMerge;
            OnPropertyChanged(nameof(AbortMergeCommand));
        }

        if (hadFork != HasFork) OnPropertyChanged(nameof(HasFork));
        if (hadMerge != HasMergeBack) OnPropertyChanged(nameof(HasMergeBack));
        if (hadSync != HasSync) OnPropertyChanged(nameof(HasSync));
        if (hadAbort != HasAbortMerge) OnPropertyChanged(nameof(HasAbortMerge));
    }

    /// <summary>Re-asks every command of the row whether it can run, after an in-memory lifecycle state changed.</summary>
    public void NotifyCommandStates()
    {
        (OpenCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (NewSessionCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (ArchiveCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (RenameCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (RevealCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (RemoveCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (ForkCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (ForkSessionCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (MergeBackCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (SyncCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (AbortMergeCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (RestoreCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (LinkWorkspaceCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (RenameBranchCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
        (OpenInVsCodeCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
    }

    /// <summary>Replaces the label state of a reused node without touching its expansion state.</summary>
    public void Update(string newTitle, string newSubtitle, bool running)
    {
        Title = newTitle;
        Subtitle = newSubtitle;
        IsRunning = running;
    }

    /// <summary>Replaces the whole command set; a reused node must not keep the handlers of an older rebuild.</summary>
    public void SetCommands(
        ICommand? open,
        ICommand? newSession,
        ICommand? archive,
        ICommand? rename,
        ICommand? reveal,
        ICommand? remove)
    {
        var hadNew = HasNewSession;
        if (!ReferenceEquals(OpenCommand, open))
        {
            OpenCommand = open;
            OnPropertyChanged(nameof(OpenCommand));
        }

        if (!ReferenceEquals(NewSessionCommand, newSession))
        {
            NewSessionCommand = newSession;
            OnPropertyChanged(nameof(NewSessionCommand));
        }

        if (!ReferenceEquals(ArchiveCommand, archive))
        {
            ArchiveCommand = archive;
            OnPropertyChanged(nameof(ArchiveCommand));
        }

        if (!ReferenceEquals(RenameCommand, rename))
        {
            RenameCommand = rename;
            OnPropertyChanged(nameof(RenameCommand));
        }

        if (!ReferenceEquals(RevealCommand, reveal))
        {
            RevealCommand = reveal;
            OnPropertyChanged(nameof(RevealCommand));
        }

        if (!ReferenceEquals(RemoveCommand, remove))
        {
            RemoveCommand = remove;
            OnPropertyChanged(nameof(RemoveCommand));
        }

        if (hadNew != HasNewSession)
        {
            OnPropertyChanged(nameof(HasNewSession));
        }
    }

    public void NotifyChildrenChanged() => OnPropertyChanged(nameof(HasToggle));

    /// <summary>Told before the row's action runs: a project or workspace row makes its project the home page's project.</summary>
    public Action? Focused { get; set; }

    /// <summary>
    /// What a click anywhere on the row does: a row that opens something (a session) opens it, any other row with
    /// children expands or collapses, and a childless project/worktree/general row starts a new session. Returns false
    /// when the row has no action.
    /// </summary>
    public bool Activate()
    {
        Focused?.Invoke();
        if (OpenCommand is { } open)
        {
            if (open.CanExecute(null))
            {
                open.Execute(null);
            }

            return true;
        }

        if (HasToggle)
        {
            ToggleCommand.Execute(null);
            return true;
        }

        // A leaf container row (an empty project, worktree or the general group) starts a session, its row action.
        if (NewSessionCommand is { } create)
        {
            if (create.CanExecute(null))
            {
                create.Execute(null);
            }

            return true;
        }

        return false;
    }
}
