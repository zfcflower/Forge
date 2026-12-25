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

/// <summary>
/// The left panel: the general conversation area on top, then registered projects with their worktrees, sessions and the
/// archived history of each worktree. A new session on a project creates an isolated worktree; on a worktree it shares it.
/// A refresh is planned off the dispatcher and merged into the existing nodes, so expansion and scroll position survive.
/// </summary>
internal sealed partial class ProjectTreeViewModel : ObservableObject, IDisposable
{
    private readonly IProjectRegistry projects;
    private readonly ISessionCatalog catalog;
    private readonly WorktreeService worktrees;
    private readonly Func<string, CancellationToken, Task<GitHead>> readHead;
    private readonly Func<string, CancellationToken, Task> openSession;
    private readonly Func<Func<CancellationToken, Task<SessionInfo>>, Task<bool>> createSession;
    private readonly Func<string, string, Task<string?>> promptText;
    private readonly Func<NewBranchRequest, CancellationToken, Task<NewBranchChoice?>> pickNewBranch;
    private readonly Func<string, Task> reveal;
    private readonly Func<CancellationToken, Task> addProject;
    private readonly TreeScope scope;
    private readonly FlatTree<TreeNodeViewModel> tree = new();

    /// <summary>The thread the tree was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private bool busy;
    private bool refreshPending;
    private LocText status;
    private string activeSessionId = string.Empty;
    private ILookup<string, SessionInfo> storedChildren = Array.Empty<SessionInfo>().ToLookup(static session => session.ParentSessionId ?? string.Empty);
    private string activeAgentId = string.Empty;
    private string activeAgentSessionId = string.Empty;

    /// <summary>Upper bound of the concurrent HEAD reads of one refresh: a refresh must not fan out over every project at once.</summary>
    private const int MaxConcurrentHeadReads = 4;

    /// <summary>The HEAD reads of a refresh that has none to do: no projects, or a panel that plans no project rows.</summary>
    private static readonly IReadOnlyDictionary<string, GitHead> EmptyHeads =
        new Dictionary<string, GitHead>(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> EmptyRemoteless = new(StringComparer.Ordinal);

    public ProjectTreeViewModel(
        IProjectRegistry projects,
        ISessionCatalog catalog,
        WorktreeService worktrees,
        Func<string, CancellationToken, Task<GitHead>> readHead,
        Func<string, CancellationToken, Task> openSession,
        Func<Func<CancellationToken, Task<SessionInfo>>, Task<bool>> createSession,
        Func<string, string, Task<string?>> promptText,
        Func<NewBranchRequest, CancellationToken, Task<NewBranchChoice?>> pickNewBranch,
        Func<string, Task> reveal,
        Func<CancellationToken, Task> addProject,
        TreeScope scope = TreeScope.Both)
    {
        this.projects = projects;
        this.catalog = catalog;
        this.worktrees = worktrees;
        this.readHead = readHead;
        this.openSession = openSession;
        this.createSession = createSession;
        this.promptText = promptText;
        this.pickNewBranch = pickNewBranch;
        this.reveal = reveal;
        this.addProject = addProject;
        this.scope = scope;
        AddProjectCommand = new AsyncRelayCommand(ct => addProject(ct), () => true, OnFailed);
        GeneralSessionCommand = new AsyncRelayCommand(ct => CreateGeneralSessionAsync(ct), () => true, OnFailed);
        RefreshCommand = new AsyncRelayCommand(ct => RefreshAsync(ct), () => true, OnFailed);

        // The tree is a long-lived owner: it is the one that hears a language switch and pushes the rows to re-render.
        // Rows stay unsubscribed (RefreshText is called on them), so closing a window does not leave rows in the table.
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    public List<TreeNodeViewModel> Sections { get; } = [];

    /// <summary>The visible rows of the whole tree in display order, one flat list the view virtualizes. Expanding or
    /// collapsing a row splices only that subtree, so the rest of the list keeps its containers and scroll offset.</summary>
    public RangeObservableCollection<TreeNodeViewModel> Rows => tree.Rows;

    public TreeNodeViewModel? GeneralSection { get; private set; }

    public AsyncRelayCommand AddProjectCommand { get; }

    public AsyncRelayCommand GeneralSessionCommand { get; }

    public AsyncRelayCommand RefreshCommand { get; }

    public int SectionCount => Sections.Count;

    /// <summary>Ids of sessions whose turn is running, read on every rebuild so the green dot survives a refresh.</summary>
    public Func<HashSet<string>>? RunningSessions { get; set; }

    /// <summary>The agents of one session, as a flat list with parent links; called before a rebuild leaves the dispatcher.</summary>
    public Func<string, IReadOnlyList<AgentNodeSnapshot>>? AgentTrees { get; set; }

    /// <summary>
    /// Opens the session of an agent row and its tab in the main region's bottom group, by (session id, agent id). Set by the
    /// shell, which owns the session runtimes; a click on an agent row is the only way in from the tree, so without it the
    /// row does nothing.
    /// </summary>
    public Func<string, string, CancellationToken, Task>? OpenSubAgent { get; set; }

    /// <summary>"New agent session" of a worktree row: opens a draft agent tab under the row's active root session.</summary>

    /// <summary>
    /// The agent kinds a workspace offers, with <c>settings.json</c>'s model per kind: the rows of the "new agent session"
    /// submenu. Set by the shell; without it the submenu is empty and the entry stays closed.
    /// </summary>

    /// <summary>Opens (or brings forward) the tab of an agent-session row by its child session id.</summary>

    /// <summary>Whether a session has a reply the user has not looked at; read when a row is applied (UI thread).</summary>
    public Func<string, bool>? IsSessionUnread { get; set; }

    /// <summary>
    /// Whether a session's agent is waiting for the user's answer; read when a row is applied (UI thread), like the unread mark,
    /// so a rebuild keeps the question icon on the row it belongs to.
    /// </summary>
    public Func<string, bool>? IsSessionQuestion { get; set; }

    /// <summary>A session was renamed: the shell renames the open tab of it too, wherever that tab is.</summary>
    public Action<string, string>? SessionRenamed { get; set; }

    /// <summary>Called after a session was archived, so the shell can drop its runtime when nothing else uses it.</summary>
    public Action<string>? SessionArchived { get; set; }

    /// <summary>
    /// Called when an archive or a promotion handed a workspace to <c>promoted</c> (the second argument) and the archived
    /// root is the first: the shell re-homes the agent-session tabs the store moved under the new root.
    /// </summary>
    public Func<string, Task<bool>>? ArchiveGuard { get; set; }

    /// <summary>Runs the parallel fork dialog (6.5) for a source workspace with the given default context; set by the shell.</summary>
    public Func<ForkSource, CancellationToken, Task>? ForkWorkspace { get; set; }

    /// <summary>Forks an active root session's full stored conversation into a new session; set by the shell.</summary>
    public Func<string, CancellationToken, Task>? ForkSession { get; set; }

    /// <summary>Runs the merge-back / sync dialog (6.6) of a fork workspace; set by the shell.</summary>
    public Func<ForkRelation, MergeDirection, CancellationToken, Task>? MergeFork { get; set; }

    /// <summary>Aborts the merge in a conflicted workspace (6.6 step 5); set by the shell.</summary>
    public Func<string, CancellationToken, Task>? AbortMerge { get; set; }

    /// <summary>
    /// In-memory workspace state by directory (section 2): an operation under way or a merge conflict. Read when a menu
    /// asks whether a command can run, never a git or database call.
    /// </summary>
    public Func<string, bool>? IsWorkspaceBlocked { get; set; }

    /// <summary>
    /// A VS Code executable was resolved, so a project or workspace row offers "open in VS Code"; false leaves the entry out
    /// entirely (there would be nothing the user could do about a greyed one).
    /// </summary>
    public bool HasVsCode { get; set; }

    /// <summary>Opens one folder in VS Code; a failure is traced by the source, never thrown at the tree.</summary>
    public Action<string>? OpenInVsCode { get; set; }

    /// <summary>In-memory merge-conflict flag by directory, refreshed before every tree rebuild.</summary>
    public Func<string, bool>? IsWorkspaceConflicted { get; set; }

    /// <summary>True when any live tab of the directory is busy or handing over (several main sessions may share one worktree).</summary>
    public Func<string, bool>? IsWorkspaceBusy { get; set; }

    /// <summary>True when the session is busy or handing over (its open tab's flags); in memory only.</summary>
    public Func<string, bool>? IsSessionBusy { get; set; }

    /// <summary>"Remove session…" (7.2): the session row's snapshot and its project; the shell asks, re-checks and acts.</summary>
    public Func<SessionInfo, ProjectInfo, CancellationToken, Task>? RemoveSession { get; set; }

    /// <summary>"Remove workspace…" (7.3) of a repository workspace row other than the root checkout.</summary>
    public Func<WorkspaceTarget, CancellationToken, Task>? RemoveWorkspace { get; set; }

    /// <summary>"Restore session…" of a history session row (7.4): archived and removed sessions take the same flow.</summary>
    public Func<SessionInfo, ProjectInfo, CancellationToken, Task>? RestoreSession { get; set; }

    /// <summary>"Restore workspace…" of a recycled workspace row (7.5): rebuilds the directory only.</summary>
    public Func<WorkspaceTarget, CancellationToken, Task>? RestoreWorkspace { get; set; }

    /// <summary>The project row's "pair a remote" button: asks how (a URL or a new GitHub repository), runs it and reports the outcome.</summary>
    public Func<ProjectInfo, CancellationToken, Task>? PairRemote { get; set; }

    /// <summary>A project or workspace row was clicked: the shell makes that project the home page's project.</summary>
    public Action<ProjectInfo>? ProjectFocused { get; set; }

    /// <summary>The home page's "new workspace" card: the project row's own new-worktree flow.</summary>
    internal Task NewWorkspaceAsync(ProjectInfo project, CancellationToken ct) => CreateWorktreeSessionAsync(project, ct);

    /// <summary>
    /// Checks the required environment before a Git-dependent tree action. Null on hosts without a shell gate; the shell sets
    /// it so the new-workspace entry asks before the repository probe (which itself needs git) runs.
    /// </summary>
    internal Func<CancellationToken, Task<bool>>? EnsureRequiredEnvironment { get; set; }

    /// <summary>"Close project…" (7.7): the soft close; the hard <see cref="IProjectRegistry.RemoveAsync"/> is never offered.</summary>
    public Func<ProjectInfo, CancellationToken, Task>? CloseProject { get; set; }

    /// <summary>
    /// Re-reads the in-memory lifecycle states for every row: the conflict flag that shows "abort the merge", and whether
    /// each command can run. Called after the shell changed a state and after every conflict snapshot.
    /// </summary>
    public void NotifyCommandStates() => NotifyCommandStatesSubtree(Sections);

    private void NotifyCommandStatesSubtree(IReadOnlyList<TreeNodeViewModel> nodes)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.WorkspaceDirectory is { } directory)
            {
                node.IsConflicted = IsWorkspaceConflicted?.Invoke(directory) == true;
            }

            node.NotifyCommandStates();
            if (node.Children.Count > 0)
            {
                NotifyCommandStatesSubtree(node.Children);
            }
        }
    }

    /// <summary>The directories of the repository workspace rows now in the tree, for the merge-conflict snapshot.</summary>
    public IReadOnlyList<string> WorkspaceDirectories()
    {
        var directories = new List<string>();
        CollectWorkspaceDirectories(Sections, directories);
        return directories;
    }

    private static void CollectWorkspaceDirectories(IReadOnlyList<TreeNodeViewModel> nodes, List<string> target)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.WorkspaceDirectory is { } directory)
            {
                target.Add(directory);
            }

            if (node.Children.Count > 0)
            {
                CollectWorkspaceDirectories(node.Children, target);
            }
        }
    }

    /// <summary>The status line under the add-project button: stored as a key, so it re-renders when the language changes.</summary>
    public string StatusText => status.Resolve();

    public bool HasStatusText => !status.IsEmpty;

    /// <summary>
    /// Releases the language subscription. The tree is the owner the rows are refreshed from, so nothing else has to be
    /// unsubscribed; the call is idempotent.
    /// </summary>
    public void Dispose()
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    /// <summary>Registers the general workspace project and rebuilds the tree.</summary>
    public async Task InitializeAsync(string generalPath, CancellationToken ct)
    {
        try
        {
            await BackgroundRead.RunAsync(
                    token => projects.AddAsync(generalPath, WorktreeService.GeneralFolderName, ProjectKind.General, token),
                    ct)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException)
        {
            SetStatus(ProjectStrings.GeneralWorkspaceFailed(exception.Message));
        }

        await RefreshAsync(ct).ConfigureAwait(true);
    }

    /// <summary>
    /// One rebuild at a time; a request that arrives while a rebuild runs is coalesced into a single follow-up run instead
    /// of being dropped, so a turn or watcher tick during a refresh is never lost.
    /// <para><paramref name="reuseStaleGitReads"/> serves this rebuild from the cached git reads even when they are older
    /// than <see cref="GitStateLifetime"/>: a lifecycle action (archive, promotion, rename, a restore with the directory
    /// still there) changes no checkout, worktree or branch, so re-reading git before the rows can move only delays them.
    /// When any cached read was stale, one fresh rebuild follows in the background and corrects whatever changed outside
    /// Forge.</para>
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct, bool reuseStaleGitReads = false)
    {
        if (busy)
        {
            refreshPending = true;
            return;
        }

        busy = true;
        RefreshCommands();
        var staleUsed = false;
        try
        {
            do
            {
                refreshPending = false;
                staleUsed = await RefreshOnceAsync(reuseStaleGitReads, ct).ConfigureAwait(true);
            }
            while (refreshPending);
        }
        finally
        {
            busy = false;
            RefreshCommands();
        }

        if (reuseStaleGitReads && staleUsed)
        {
            _ = RefreshAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Rebuilds only the agent subtree of every session row, so a sub-agent that starts, changes state or finishes shows up
    /// without re-reading the session catalog. Both kinds of session row take the same route: the live roster when the tab is
    /// open, the store's parent links when it is not - an agent session's roster is its own (its tab is not part of the root's),
    /// and only its row's children differ in depth.
    /// </summary>
    public void RefreshAgentTrees()
    {
        var provider = AgentTrees;
        if (provider is null)
        {
            return;
        }

        var running = RunningSessionIds();
        RefreshAgentSubtree(Sections, provider, running);
        RebuildRows();
        RefreshRunStates();
    }

    private void RefreshAgentSubtree(IReadOnlyList<TreeNodeViewModel> nodes, Func<string, IReadOnlyList<AgentNodeSnapshot>> provider, HashSet<string> running)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.Kind == TreeNodeKind.Session && node.SessionId.Length > 0)
            {
                var snapshot = provider(node.SessionId);
                var rows = snapshot.Count > 0
                    ? PlanSessionAgents(snapshot, node.SessionId)
                    : PlanStoredAgents(storedChildren, node.SessionId, node.SessionId, running);

                Merge(node.Children, rows, node.Depth + 1);
                UpdateConnector(node);
                node.NotifyChildrenChanged();
                continue;
            }

            if (node.Children.Count > 0)
            {
                RefreshAgentSubtree(node.Children, provider, running);
            }
        }
    }

    public bool MarkRunning(string sessionId, bool isRunning)
    {
        var changed = false;
        MarkRunningSubtree(Sections, sessionId, isRunning, ref changed);
        if (changed)
        {
            RefreshRunStates();
        }

        return changed;
    }

    private static void MarkRunningSubtree(IReadOnlyList<TreeNodeViewModel> nodes, string sessionId, bool isRunning, ref bool changed)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.Kind == TreeNodeKind.Session
                && string.Equals(node.SessionId, sessionId, StringComparison.Ordinal)
                && node.IsRunning != isRunning)
            {
                node.IsRunning = isRunning;
                changed = true;
            }

            if (node.Children.Count > 0)
            {
                MarkRunningSubtree(node.Children, sessionId, isRunning, ref changed);
            }
        }
    }

    /// <summary>
    /// A session's row carries (or drops) the "agent is asking" mark in place: the shell mirrors the approval queue's question
    /// cards here, so the row follows a card being asked and answered without waiting for a tree read.
    /// </summary>
    public void MarkQuestion(string sessionId, bool isAsking) => MarkQuestionSubtree(Sections, sessionId, isAsking);

    private static void MarkQuestionSubtree(IReadOnlyList<TreeNodeViewModel> nodes, string sessionId, bool isAsking)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.Kind == TreeNodeKind.Session
                && string.Equals(node.SessionId, sessionId, StringComparison.Ordinal))
            {
                node.HasQuestion = isAsking;
            }

            if (node.Children.Count > 0)
            {
                MarkQuestionSubtree(node.Children, sessionId, isAsking);
            }
        }
    }

    /// <summary>
    /// A session's row carries (or drops) the unread mark in place. <see cref="RefreshAgentTrees"/> cannot do this: it replans
    /// the sub-agent rows under a session row and never the row's own label, so a mark written only through the flag would
    /// wait for a full tree read to show up (and to go away).
    /// </summary>
    public void MarkSessionUnread(string sessionId, bool unread) => MarkUnreadSubtree(Sections, sessionId, unread);

    private static void MarkUnreadSubtree(IReadOnlyList<TreeNodeViewModel> nodes, string sessionId, bool unread)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.Kind == TreeNodeKind.Session
                && string.Equals(node.SessionId, sessionId, StringComparison.Ordinal))
            {
                node.IsUnread = unread;
            }

            if (node.Children.Count > 0)
            {
                MarkUnreadSubtree(node.Children, sessionId, unread);
            }
        }
    }

    /// <summary>
    /// A session's name changed in the store: its row is relabelled in place. A root's rename never rewrites an agent session's
    /// row (that row shows the child's own name, which has its own id), and a child's own rename reaches only its row.
    /// </summary>
    public void RenameSession(string sessionId, string title) => RenameSessionSubtree(Sections, sessionId, title);

    private static void RenameSessionSubtree(IReadOnlyList<TreeNodeViewModel> nodes, string sessionId, string title)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.Kind == TreeNodeKind.Session
                && string.Equals(node.SessionId, sessionId, StringComparison.Ordinal))
            {
                node.FullTitle = title;
                node.Title = SessionTitles.Name(title) ?? title;
            }

            if (node.Children.Count > 0)
            {
                RenameSessionSubtree(node.Children, sessionId, title);
            }
        }
    }

    /// <summary>
    /// Marks the session row of the tab the main region shows: the row's icon turns filled and its name block takes the tree's
    /// one background (the view binds <see cref="TreeNodeViewModel.IsActiveSession"/> as `active-row`), and the list's
    /// selection moves to it through <see cref="ActiveRowChanged"/> - so a tab switch moves the highlight instead of leaving it
    /// on the row the user clicked last.
    /// <para>A sub-agent mark belongs to the session on screen, so it goes with a session switch: the bottom group keeps the
    /// agent tab it had, but two rows of two different sessions must never both look current.</para>
    /// </summary>
    public void SetActiveSession(string? sessionId)
    {
        activeSessionId = sessionId ?? string.Empty;
        activeAgentId = string.Empty;
        activeAgentSessionId = string.Empty;
        string? key = null;
        SetActiveSessionSubtree(Sections, activeSessionId, ref key);
        if (!string.Equals(key, ActiveRowKey, StringComparison.Ordinal))
        {
            ActiveRowKey = key;
            ActiveRowChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static void SetActiveSessionSubtree(IReadOnlyList<TreeNodeViewModel> nodes, string sessionId, ref string? key)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.Kind == TreeNodeKind.Session)
            {
                node.IsActiveSession = string.Equals(node.SessionId, sessionId, StringComparison.Ordinal);
                node.RefreshGlyph();
                if (node.IsActiveSession)
                {
                    key = node.Key;
                }
            }
            else if (node.IsAgent)
            {
                node.IsActiveAgent = false;
                node.RefreshGlyph();
            }

            if (node.Children.Count > 0)
            {
                SetActiveSessionSubtree(node.Children, sessionId, ref key);
            }
        }
    }

    /// <summary>The row of the session the main region shows; null while it shows something that is no session of this tree.</summary>
    public string? ActiveRowKey { get; private set; }

    /// <summary>
    /// Raised after <see cref="ActiveRowKey"/> changed: the view puts the list's selection on that row, so the highlight and the
    /// keyboard cursor are the same row and neither can be left behind on a session the user is no longer looking at.
    /// </summary>
    public event EventHandler? ActiveRowChanged;

    /// <summary>
    /// Marks the agent row whose tab the bottom group shows; null clears the mark. The row is addressed by the session it
    /// belongs to and its agent id, because two sessions number their agents independently and the same id names a row in each.
    /// </summary>
    public void SetActiveAgent(string? sessionId, string? agentId)
    {
        activeAgentSessionId = sessionId ?? string.Empty;
        activeAgentId = agentId ?? string.Empty;
        SetActiveAgentSubtree(Sections, activeAgentSessionId, activeAgentId);
    }

    private static bool IsActiveAgentRow(TreeNodeViewModel node, string sessionId, string agentId) =>
        node.IsAgent
        && string.Equals(node.AgentId, agentId, StringComparison.Ordinal)
        && string.Equals(node.AgentSessionId, sessionId, StringComparison.Ordinal);

    private static void SetActiveAgentSubtree(IReadOnlyList<TreeNodeViewModel> nodes, string sessionId, string agentId)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            node.IsActiveAgent = IsActiveAgentRow(node, sessionId, agentId);
            if (node.IsAgent)
            {
                node.RefreshGlyph();
            }

            if (node.Children.Count > 0)
            {
                SetActiveAgentSubtree(node.Children, sessionId, agentId);
            }
        }
    }

    /// <summary>Archives one session: it leaves the active rows and shows up under history.</summary>
    public async Task ArchiveRootAsync(string sessionId, CancellationToken ct)
    {
        if (ArchiveGuard is { } guard && !await guard(sessionId).ConfigureAwait(true))
        {
            return;
        }

        await BackgroundRead.RunAsync(token => catalog.SetStatusAsync(sessionId, SessionStatus.Archived, token), ct)
            .ConfigureAwait(true);
        SessionArchived?.Invoke(sessionId);
        await RefreshAsync(ct, reuseStaleGitReads: true).ConfigureAwait(true);
    }
    public async Task RenameAsync(string sessionId, string title, CancellationToken ct)
    {
        await BackgroundRead.RunAsync(token => catalog.RenameAsync(sessionId, title, token), ct).ConfigureAwait(true);
        SessionRenamed?.Invoke(sessionId, title);
        await RefreshAsync(ct, reuseStaleGitReads: true).ConfigureAwait(true);
    }

    private async Task<bool> RefreshOnceAsync(bool reuseStaleGitReads, CancellationToken ct)
    {
        try
        {
            var all = await BackgroundRead.RunAsync(token => projects.ListAsync(token), ct).ConfigureAwait(true);
            var sessions = await BackgroundRead.RunAsync(QueryAllSessionsAsync, ct).ConfigureAwait(true);
            var roots = sessions.Where(static session => string.IsNullOrEmpty(session.ParentSessionId)).ToArray();

            // The session rows of the tree come from collections the dispatcher owns, so both the running set and the
            // agent trees are snapshotted here, before the planning leaves the UI thread.
            var generalProjectId = scope == TreeScope.General
                ? all.FirstOrDefault(static project => project.Kind == ProjectKind.General)?.Id
                : null;
            var running = RunningSessionIds();
            var agents = SnapshotAgentTrees(sessions, generalProjectId);
            // The root HEADs and the menus' workspace reads are independent: they run side by side, not one after the other.
            var headsRead = ReadProjectHeadsAsync(all, reuseStaleGitReads, ct);
            var gitRead = ReadMenuGitStateAsync(all, roots, reuseStaleGitReads, ct);
            await Task.WhenAll(headsRead, gitRead).ConfigureAwait(true);
            var heads = await headsRead.ConfigureAwait(true);
            var git = await gitRead.ConfigureAwait(true);
            plainProjects = scope == TreeScope.General ? EmptyRemoteless : PlainProjectsOf(all, heads.Heads);
            remotelessProjects = scope == TreeScope.General
                ? EmptyRemoteless
                : await RemotelessProjectsOfAsync(all, plainProjects, ct).ConfigureAwait(true);
            var planned = await Task.Run(
                    () => Plan(all, roots, sessions, running, agents, heads.Heads, git),
                    ct)
                .ConfigureAwait(true);
            var plans = planned.Plans;
            storedChildren = planned.StoredChildren;
            Merge(Sections, plans);
            RebuildRows();
            RefreshRunStates();
            GeneralSection = Sections.FirstOrDefault(static node => node.Kind == TreeNodeKind.General);
            SetStatus(scope != TreeScope.General && all.Count <= 1 ? ProjectStrings.ProjectEmptyText() : default);
            OnPropertyChanged(nameof(SectionCount));
            return heads.StaleUsed || git.ReusedStale;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException)
        {
            SetStatus(ProjectStrings.TreeFailed(exception.Message));
            return false;
        }
    }

    /// <summary>One immutable agent list per session; must be called on the dispatcher, which owns the session view models.</summary>
    private IReadOnlyDictionary<string, IReadOnlyList<AgentNodeSnapshot>> SnapshotAgentTrees(
        IReadOnlyList<SessionInfo> sessions,
        string? onlyProjectId = null)
    {
        var provider = AgentTrees;
        var snapshot = new Dictionary<string, IReadOnlyList<AgentNodeSnapshot>>(StringComparer.Ordinal);
        if (provider is null)
        {
            return snapshot;
        }

        foreach (var session in sessions)
        {
            if (onlyProjectId is not null && !string.Equals(session.ProjectId, onlyProjectId, StringComparison.Ordinal))
            {
                continue;
            }

            var agents = provider(session.Id);
            if (agents.Count > 0)
            {
                snapshot[session.Id] = agents;
            }
        }

        return snapshot;
    }

    /// <summary>
    /// The HEAD of every registered repository, read once per refresh (and cached like the menus' workspace reads, so a
    /// refresh that changes no checkout does not pay three git processes per project again) so no row (and no render)
    /// starts a git process. The reads run on the thread pool, at most <see cref="MaxConcurrentHeadReads"/> at a time; a
    /// repository whose read fails is planned as "not a repository" and simply gets no main-checkout row. The general-chats
    /// panel plans no project rows, so it reads nothing. <paramref name="reuseStale"/> serves a cached answer even when it
    /// is older than <see cref="GitStateLifetime"/> and reports it, so the caller can revalidate in the background.
    /// </summary>
    private Task<ProjectHeadReads> ReadProjectHeadsAsync(IReadOnlyList<ProjectInfo> all, bool reuseStale, CancellationToken ct)
    {
        if (scope == TreeScope.General)
        {
            return Task.FromResult(new ProjectHeadReads(EmptyHeads, false));
        }

        var roots = new List<string>(all.Count);
        foreach (var project in all)
        {
            if (project.Kind == ProjectKind.Repository && project.RootPath.Length > 0)
            {
                roots.Add(project.RootPath);
            }
        }

        return roots.Count == 0
            ? Task.FromResult(new ProjectHeadReads(EmptyHeads, false))
            : BackgroundRead.RunAsync(token => ReadHeadsAsync(roots, reuseStale, token), ct);
    }

    private async Task<ProjectHeadReads> ReadHeadsAsync(IReadOnlyList<string> roots, bool reuseStale, CancellationToken ct)
    {
        var now = Stopwatch.GetTimestamp();
        var heads = new ConcurrentDictionary<string, GitHead>(StringComparer.OrdinalIgnoreCase);
        var reads = new List<string>(roots.Count);
        var stale = false;
        var known = new HashSet<string>(roots, StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (projectHeads.TryGetValue(root, out var cached) && (reuseStale || Fresh(cached.Stamp, now)))
            {
                if (reuseStale && !Fresh(cached.Stamp, now))
                {
                    stale = true;
                }

                heads[root] = cached.Head;
                continue;
            }

            reads.Add(root);
        }

        // A project that left the tree takes its cached HEAD with it.
        foreach (var key in projectHeads.Keys)
        {
            if (!known.Contains(key))
            {
                projectHeads.TryRemove(key, out _);
            }
        }

        if (reads.Count > 0)
        {
            await Parallel.ForEachAsync(
                    reads,
                    new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentHeadReads, CancellationToken = ct },
                    async (root, token) =>
                    {
                        GitHead head;
                        try
                        {
                            head = await readHead(root, token).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
                        {
                            // One unreadable repository must not fail the whole refresh: it plans as "not a repository",
                            // which is exactly "no main-checkout row for this project".
                            AppLogs.Tree.ZLogWarning($"could not read the HEAD of '{root}': {exception.Message}");
                            head = GitHead.NotRepository;
                        }

                        projectHeads[root] = (head, Stopwatch.GetTimestamp());
                        heads[root] = head;
                    })
                .ConfigureAwait(false);
        }

        return new ProjectHeadReads(heads, stale);
    }

    /// <summary>
    /// Builds the whole tree as plain data, so the queries and the mapping stay off the dispatcher.
    /// <paramref name="sessions"/> is every session, roots and children: the rows come from the roots, the agent rows of each
    /// session from its child links (or from <paramref name="agents"/> when that session is loaded in this run).
    /// </summary>
    private PlannedTree Plan(
        IReadOnlyList<ProjectInfo> all,
        IReadOnlyList<SessionInfo> sessions,
        IReadOnlyList<SessionInfo> every,
        HashSet<string> running,
        IReadOnlyDictionary<string, IReadOnlyList<AgentNodeSnapshot>> agents,
        IReadOnlyDictionary<string, GitHead> heads,
        MenuGitReads git)
    {
        var storedChildren = every
            .Where(static session => !string.IsNullOrEmpty(session.ParentSessionId))
            .ToLookup(static session => session.ParentSessionId!, StringComparer.Ordinal);
        var plans = new List<TreeNodePlan>(all.Count);
        var sortedProjects = new List<ProjectInfo>(all.Count);
        for (var i = 0; i < all.Count; i++)
        {
            var project = all[i];
            if (scope != TreeScope.Both && (project.Kind == ProjectKind.General) != (scope == TreeScope.General))
            {
                continue;
            }

            sortedProjects.Add(project);
        }

        if (sortedProjects.Count > 1)
        {
            sortedProjects.Sort(static (a, b) =>
            {
                var kindCmp = (a.Kind == ProjectKind.General ? 0 : 1).CompareTo(b.Kind == ProjectKind.General ? 0 : 1);
                return kindCmp != 0 ? kindCmp : a.SortOrder.CompareTo(b.SortOrder);
            });
        }

        Dictionary<string, List<SessionInfo>>? sessionsByProject = null;
        if (sortedProjects.Count > 1)
        {
            sessionsByProject = new Dictionary<string, List<SessionInfo>>(sortedProjects.Count, StringComparer.Ordinal);
            for (var i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                if (session.ProjectId is not { } pid)
                {
                    continue;
                }

                if (!sessionsByProject.TryGetValue(pid, out var bucket))
                {
                    bucket = [];
                    sessionsByProject[pid] = bucket;
                }

                bucket.Add(session);
            }
        }

        for (var i = 0; i < sortedProjects.Count; i++)
        {
            var project = sortedProjects[i];
            IReadOnlyList<SessionInfo> projectSessions;
            if (sessionsByProject is not null)
            {
                projectSessions = sessionsByProject.TryGetValue(project.Id, out var bucket) ? bucket : [];
            }
            else
            {
                var filtered = new List<SessionInfo>(sessions.Count);
                for (var s = 0; s < sessions.Count; s++)
                {
                    if (string.Equals(sessions[s].ProjectId, project.Id, StringComparison.Ordinal))
                    {
                        filtered.Add(sessions[s]);
                    }
                }

                projectSessions = filtered;
            }

            var plan = project.Kind == ProjectKind.General
                ? PlanGeneral(project, ByCreation(projectSessions), storedChildren, running, agents)
                : PlanProject(project, ByCreation(projectSessions), storedChildren, running, agents, heads, git);

            // In its own panel the general area needs no heading row: the panel title already says "常规对话", so its
            // sessions and history are the panel's rows, not a group that repeats the title.
            if (scope == TreeScope.General && plan.Kind == TreeNodeKind.General)
            {
                plans.AddRange(plan.Children);
                continue;
            }

            plans.Add(plan);
        }

        return new PlannedTree(plans, storedChildren);
    }

    /// <summary>
    /// A project's rows are ordered by creation, newest first, the id breaking ties - never by the last-active stamp the
    /// catalog hands them over in: the tree is where the reader picks a session, so a row must stay put while the session
    /// it names is clicked, opened or run (activity would otherwise lift it above its neighbours).
    /// </summary>
    private static IReadOnlyList<SessionInfo> ByCreation(IReadOnlyList<SessionInfo> sessions)
    {
        if (sessions.Count < 2)
        {
            return sessions;
        }

        var ordered = new List<SessionInfo>(sessions);
        ordered.Sort(static (left, right) =>
        {
            var byCreated = right.CreatedAt.CompareTo(left.CreatedAt);
            return byCreated != 0 ? byCreated : string.CompareOrdinal(left.Id, right.Id);
        });
        return ordered;
    }

    private static TreeNodePlan PlanGeneral(
        ProjectInfo project,
        IReadOnlyList<SessionInfo> sessions,
        ILookup<string, SessionInfo> storedChildren,
        HashSet<string> running,
        IReadOnlyDictionary<string, IReadOnlyList<AgentNodeSnapshot>> agents)
    {
        var children = new List<TreeNodePlan>();
        for (var i = 0; i < sessions.Count; i++)
        {
            if (sessions[i].Status == SessionStatus.Active)
            {
                children.Add(PlanSession(sessions[i], storedChildren, running, agents, project));
            }
        }

        foreach (var row in PlanHistory(project, project.RootPath, sessions, storedChildren, running, agents))
        {
            children.Add(row);
        }

        return new TreeNodePlan(
            TreeNodeKind.General,
            "general:" + project.Id,
            string.Empty, // the row resolves its label in the current language
            project.RootPath,
            false,
            project,
            null,
            project.RootPath,
            null,
            false,
            children);
    }

    private static TreeNodePlan PlanProject(
        ProjectInfo project,
        IReadOnlyList<SessionInfo> sessions,
        ILookup<string, SessionInfo> storedChildren,
        HashSet<string> running,
        IReadOnlyDictionary<string, IReadOnlyList<AgentNodeSnapshot>> agents,
        IReadOnlyDictionary<string, GitHead> heads,
        MenuGitReads git)
    {
        git.DefaultBranches.TryGetValue(project.RootPath, out var defaultBranch);
        var groups = sessions
            .Where(session => !string.IsNullOrEmpty(session.WorktreePath) || session.ParentSessionId is null)
            .GroupBy(session => session.WorktreePath ?? project.RootPath, StringComparer.OrdinalIgnoreCase)
            // The branch a session was newest created in leads: a branch row must not climb the list when one of its
            // sessions is clicked or runs (its sessions arrive in creation order, see ByCreation).
            .OrderByDescending(group => group.Max(static s => s.CreatedAt))
            .ToArray();

        // The repository root checkout leads the children and is always there, even with no session in it. Its sessions
        // are the ones the grouping keyed on the root path, so they belong to this row instead of a second row for the
        // same directory; without a readable HEAD (not a repository) there is no such row and the grouping stays as it was.
        GitHead? mainHead = heads.TryGetValue(project.RootPath, out var found) && found.Kind != GitHeadKind.NotRepository
            ? found
            : null;
        var children = new List<TreeNodePlan>(groups.Length + 1);
        if (mainHead is not null)
        {
            SessionInfo[] rootSessions = [];
            foreach (var group in groups)
            {
                if (string.Equals(group.Key, project.RootPath, StringComparison.OrdinalIgnoreCase))
                {
                    rootSessions = group.ToArray();
                    break;
                }
            }

            children.Add(PlanMainCheckout(project, mainHead, rootSessions, storedChildren, running, agents) with
            {
                IsDefaultBranch = GitBranchNames.IsDefault(mainHead.Branch, defaultBranch),
            });
        }

        foreach (var group in groups)
        {
            if (mainHead is not null && string.Equals(group.Key, project.RootPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var branch = group.First().Branch;

            // A Forge-owned workspace whose directory is gone: recycled when every session of it was removed (7.3 step
            // 5), "directory missing" while it still has sessions (5.3). Probed here, on the planning thread. A directory
            // that is there is then checked against the repository's worktree list read at refresh (prunable, not listed,
            // or unknown when the list could not be read).
            var mark = TreeRowMark.None;
            string? prunableReason = null;
            if (!string.Equals(group.Key, project.RootPath, StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(group.Key))
                {
                    mark = group.Any(static s => s.ParentSessionId is null && s.Status != SessionStatus.Deleted)
                        ? TreeRowMark.Missing
                        : TreeRowMark.Recycled;
                }
                else
                {
                    (mark, prunableReason) = WorktreeMark(git, project.RootPath, group.Key);
                }
            }

            var worktreeChildren = new List<TreeNodePlan>();
            foreach (var session in group)
            {
                if (session.Status == SessionStatus.Active)
                {
                    worktreeChildren.Add(PlanSession(session, storedChildren, running, agents, project));
                }
            }

            foreach (var history in PlanHistory(project, group.Key, group.ToArray(), storedChildren, running, agents))
            {
                if (mark is TreeRowMark.Prunable or TreeRowMark.Unregistered)
                {
                    // An archived session continues in this workspace: a stale worktree disables "continue" like a missing one.
                    worktreeChildren.Add(history with
                    {
                        Children = history.Children
                            .Select(child => child.Session is { Status: SessionStatus.Archived or SessionStatus.Deleted }
                                ? child with { WorkspaceMark = mark, PrunableReason = prunableReason }
                                : child)
                            .ToArray(),
                    });
                    continue;
                }

                worktreeChildren.Add(history);
            }

            var fork = ForkOf(group);
            children.Add(new TreeNodePlan(
                TreeNodeKind.Worktree,
                "worktree:" + project.Id + "|" + group.Key,
                branch ?? Path.GetFileName(group.Key),
                group.Key,
                false,
                project,
                null,
                group.Key,
                branch,
                false,
                worktreeChildren)
            {
                ForkOfBranch = fork?.ForkOfBranch,
                ForkBaseSha = fork?.ForkBaseSha,
                ActiveSession = ActiveRootOf(group),
                RowMark = mark,
                PrunableReason = prunableReason,
                GitState = git.States.TryGetValue(group.Key, out var state) ? state : null,
                IsDefaultBranch = GitBranchNames.IsDefault(branch, defaultBranch),
            });
        }

        // A worktree without a session keeps its row (7.3): the directory and the branch outlive a session removal, so the
        // tree lists every registered worktree of the project, not only the ones a session points at. Ordered after the
        // session groups (which sort by newest creation), then by path.
        foreach (var row in PlanWorktreesWithoutSessions(project, git, groups, defaultBranch))
        {
            children.Add(row);
        }

        return new TreeNodePlan(
            TreeNodeKind.Project,
            "project:" + project.Id,
            project.Name,
            project.RootPath,
            false,
            project,
            null,
            project.RootPath,
            null,
            false,
            children);
    }

    /// <summary>
    /// The rows of the project's git worktrees that no Forge session points at: an existing directory is planned like any
    /// linked workspace (its read checkout state when the refresh got one, otherwise its HEAD from the worktree list), a
    /// missing one carries 〔目录缺失〕 and only offers its removal. Bare and locked entries (Forge cannot use either) and the
    /// root checkout (its own row) are left out, and a list git could not be read (or read empty) adds nothing: an unknown
    /// list is not a source of rows.
    /// </summary>
    internal static IEnumerable<TreeNodePlan> PlanWorktreesWithoutSessions(
        ProjectInfo project,
        MenuGitReads git,
        IGrouping<string, SessionInfo>[] groups,
        string? defaultBranch)
    {
        if (!git.Worktrees.TryGetValue(project.RootPath, out var list) || list is null)
        {
            yield break;
        }

        var used = new HashSet<string>(PathComparer);

        // The root checkout is never a "worktree without a session": its own row owns it, under git's spelling and Forge's.
        used.Add(project.RootPath);
        if (WorktreeList.Find(list, project.RootPath) is { } rootEntry)
        {
            used.Add(rootEntry.Path);
        }

        foreach (var group in groups)
        {
            used.Add(group.Key);

            // The list can carry the same worktree under two spellings (git's link-resolved one and Forge's); the entry
            // the group matches is skipped under both, so one directory never gets a second, empty row.
            if (WorktreeList.Find(list, group.Key) is { } match)
            {
                used.Add(match.Path);
            }
        }

        foreach (var worktree in list.OrderBy(static worktree => worktree.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (worktree.IsBare
                || worktree.IsLocked
                || string.Equals(worktree.Path, project.RootPath, StringComparison.OrdinalIgnoreCase)
                || used.Contains(worktree.Path))
            {
                continue;
            }

            var directory = worktree.Path;
            var branch = worktree.IsDetached ? null : worktree.Branch;
            var (mark, prunableReason) = Directory.Exists(directory)
                ? WorktreeMark(git, project.RootPath, directory)
                : (TreeRowMark.Missing, (string?)null);
            var head = worktree.IsDetached
                ? GitHeadKind.Detached
                : worktree.HeadCommit is { Length: > 0 } ? GitHeadKind.Branch : GitHeadKind.UnbornBranch;
            var state = git.States.TryGetValue(directory, out var read)
                ? read
                : new WorkspaceGitState(head, false, false);

            yield return new TreeNodePlan(
                TreeNodeKind.Worktree,
                "worktree:" + project.Id + "|" + directory,
                branch ?? Path.GetFileName(directory),
                directory,
                false,
                project,
                null,
                directory,
                branch,
                false,
                [])
            {
                RowMark = mark,
                PrunableReason = prunableReason,
                GitState = state,
                IsDefaultBranch = GitBranchNames.IsDefault(branch, defaultBranch),
            };
        }
    }

    /// <summary>
    /// The repository root checkout row: a worktree row whose label is the real HEAD branch of the root directory, or the
    /// detached label (resolved in the current language by the row) when HEAD points at a commit instead of a branch.
    /// </summary>
    private static TreeNodePlan PlanMainCheckout(
        ProjectInfo project,
        GitHead head,
        IReadOnlyList<SessionInfo> sessions,
        ILookup<string, SessionInfo> storedChildren,
        HashSet<string> running,
        IReadOnlyDictionary<string, IReadOnlyList<AgentNodeSnapshot>> agents)
    {
        var children = new List<TreeNodePlan>();
        for (var i = 0; i < sessions.Count; i++)
        {
            if (sessions[i].Status == SessionStatus.Active)
            {
                children.Add(PlanSession(sessions[i], storedChildren, running, agents, project));
            }
        }

        children.AddRange(PlanHistory(project, project.RootPath, sessions, storedChildren, running, agents));

        var fork = ForkOf(sessions);
        return new TreeNodePlan(
            TreeNodeKind.Worktree,
            "main:" + project.Id,
            head.Kind == GitHeadKind.Detached ? string.Empty : head.Branch ?? string.Empty,
            project.RootPath,
            false,
            project,
            null,
            project.RootPath,
            head.Branch,
            false,
            children)
        {
            IsMainCheckout = true,
            HeadKind = head.Kind,
            ForkOfBranch = fork?.ForkOfBranch,
            ForkBaseSha = fork?.ForkBaseSha,
            ActiveSession = ActiveRootOf(sessions),
        };
    }

    /// <summary>The workspace's fork relation: its most recent session that records a fork source, history included (5.4 rule 6).</summary>
    private static SessionInfo? ForkOf(IEnumerable<SessionInfo> sessions)
    {
        SessionInfo? best = null;
        foreach (var session in sessions)
        {
            if (session.ParentSessionId is null && !string.IsNullOrEmpty(session.ForkOfBranch)
                && (best is null || session.CreatedAt > best.CreatedAt))
            {
                best = session;
            }
        }

        return best;
    }

    private static SessionInfo? ActiveRootOf(IEnumerable<SessionInfo> sessions)
    {
        SessionInfo? best = null;
        foreach (var session in sessions)
        {
            if (session.ParentSessionId is null && session.Status == SessionStatus.Active
                && (best is null || session.LastActiveAt > best.LastActiveAt))
            {
                best = session;
            }
        }

        return best;
    }

    /// <summary>
    /// One session row plus the agent sessions that run beside it: an agent session shares its root's workspace and branch, so
    /// it stands at the same level (its own row), not under the root's. Only the live ones are here; the archived and removed
    /// sessions of the branch are what <see cref="PlanHistory"/> lists.
    /// </summary>
    private static IReadOnlyList<TreeNodePlan> SessionChildren(
        string sessionId,
        ILookup<string, SessionInfo> storedChildren,
        HashSet<string> running,
        IReadOnlyDictionary<string, IReadOnlyList<AgentNodeSnapshot>> agents) =>
        agents.TryGetValue(sessionId, out var snapshot) && snapshot.Count > 0
            ? PlanSessionAgents(snapshot, sessionId)
            : PlanStoredAgents(storedChildren, sessionId, sessionId, running);
    private static List<TreeNodePlan> PlanHistory(
        ProjectInfo project,
        string worktreePath,
        IReadOnlyList<SessionInfo> sessions,
        ILookup<string, SessionInfo> storedChildren,
        HashSet<string> running,
        IReadOnlyDictionary<string, IReadOnlyList<AgentNodeSnapshot>> agents)
    {
        var rows = new List<TreeNodePlan>();
        foreach (var session in sessions
                     .Where(static s => s.ParentSessionId is null && s.Status != SessionStatus.Active)
                     .OrderBy(static s => s.Status == SessionStatus.Deleted ? 1 : 0))
        {
            rows.Add(PlanSession(session, storedChildren, running, agents, project));
        }

        return rows.Count == 0
            ? []
            : [
                new TreeNodePlan(
                    TreeNodeKind.History,
                    "history:" + project.Id + "|" + worktreePath,
                    string.Empty,
                    string.Empty,
                    false,
                    project,
                    null,
                    worktreePath,
                    null,
                    true,
                    rows)
                {
                    HistoryCount = rows.Count,
                },
            ];
    }
    private static TreeNodePlan PlanSession(
        SessionInfo session,
        ILookup<string, SessionInfo> storedChildren,
        HashSet<string> running,
        IReadOnlyDictionary<string, IReadOnlyList<AgentNodeSnapshot>> agents,
        ProjectInfo? project = null) =>
        new(
            TreeNodeKind.Session,
            "session:" + session.Id,
            SessionTitles.Name(session.Title) ?? session.Title,
            session.Status == SessionStatus.Active ? TextFormat.ShortStamp(session.LastActiveAt) : string.Empty,
            running.Contains(session.Id),
            project,
            session,
            session.WorktreePath ?? session.WorkspacePath,
            session.Branch,
            false,
            SessionChildren(session.Id, storedChildren, running, agents))
        {
            IsArchived = session.Status == SessionStatus.Archived,
            RowMark = RemovedMark(session),
            DirectoryMissing = session.Status == SessionStatus.Archived
                               && session.ParentSessionId is null
                               && !Directory.Exists(session.WorktreePath ?? session.WorkspacePath),
        };

    /// <summary>A removed session says where its directory went: gone (recycled) or still there (kept, shared, rebuilt).</summary>
    private static TreeRowMark RemovedMark(SessionInfo session) =>
        session.Status != SessionStatus.Deleted
            ? TreeRowMark.None
            : Directory.Exists(session.WorktreePath ?? session.WorkspacePath) ? TreeRowMark.Removed : TreeRowMark.DirectoryRecycled;

    /// <summary>Whether a stored child session is one the user opened under its root (an agent session) rather than a model spawn.</summary>
    /// <summary>
    /// The rows under a session that is not loaded in this run: its sub-agent sessions come straight from the store, by the
    /// parent link, so a restarted window still shows the agent rows (and the chevron that expands them). The run state lives
    /// in the transcript, which is not read here, so these rows carry no state mark until the session is opened and the live
    /// roster replaces them.
    /// </summary>
    internal static List<TreeNodePlan> PlanStoredAgents(
        ILookup<string, SessionInfo> children,
        string parentSessionId,
        string rootSessionId,
        HashSet<string> running)
    {
        List<TreeNodePlan>? plans = null;
        foreach (var child in children[parentSessionId])
        {
            // A stored child's label is the task/kind-derived name its live tab shows, else the kind alone when the task has
            // nothing usable.
            var title = SessionTitles.NameFromTask(child.Task, child.AgentKind)
                ?? (string.IsNullOrWhiteSpace(child.AgentKind) ? SessionStrings.SubagentTitle : child.AgentKind);
            (plans ??= []).Add(new TreeNodePlan(
                TreeNodeKind.SubAgent,
                "agent:" + child.Id,
                title,
                string.Empty,
                running.Contains(child.Id),
                null,
                null,
                child.WorktreePath ?? child.WorkspacePath,
                child.Branch,
                false,
                PlanStoredAgents(children, child.Id, rootSessionId, running))
            {
                AgentId = child.Id,
                AgentSessionId = rootSessionId,
            });
        }

        return plans ?? [];
    }

    /// <summary>
    /// The rows under a session: the main agent is the session itself, so its sub-agents are lifted into the session row
    /// instead of hanging under a second row that repeated the same conversation and needed a second chevron to open.
    /// </summary>
    internal static List<TreeNodePlan> PlanSessionAgents(
        IReadOnlyList<AgentNodeSnapshot> snapshot,
        string sessionId)
    {
        var plans = PlanAgents(snapshot, sessionId);
        if (plans.Count == 0)
        {
            return plans;
        }

        var lifted = new List<TreeNodePlan>(plans.Count);
        foreach (var plan in plans)
        {
            if (plan.Kind == TreeNodeKind.MainAgent)
            {
                lifted.AddRange(plan.Children);
            }
            else
            {
                lifted.Add(plan);
            }
        }

        return lifted;
    }

    /// <summary>Nests a session's agents by the parent link into child rows.</summary>
    internal static List<TreeNodePlan> PlanAgents(IReadOnlyList<AgentNodeSnapshot> snapshot, string sessionId)
    {
        if (snapshot.Count == 0)
        {
            return [];
        }

        var byParent = new Dictionary<string, List<AgentNodeSnapshot>>(StringComparer.Ordinal);
        var ids = new HashSet<string>(snapshot.Count, StringComparer.Ordinal);
        for (var i = 0; i < snapshot.Count; i++)
        {
            var agent = snapshot[i];
            ids.Add(agent.AgentId);
            if (agent.ParentAgentId is { Length: > 0 } parent)
            {
                if (!byParent.TryGetValue(parent, out var siblings))
                {
                    siblings = [];
                    byParent[parent] = siblings;
                }

                siblings.Add(agent);
            }
        }

        var plans = new List<TreeNodePlan>();
        for (var i = 0; i < snapshot.Count; i++)
        {
            if (snapshot[i].IsMain)
            {
                plans.Add(PlanAgent(snapshot[i], byParent, sessionId));
            }
        }

        for (var i = 0; i < snapshot.Count; i++)
        {
            var agent = snapshot[i];
            if (!agent.IsMain && (agent.ParentAgentId is not { Length: > 0 } parent || !ids.Contains(parent)))
            {
                plans.Add(PlanAgent(agent, byParent, sessionId));
            }
        }

        return plans;
    }

    private static TreeNodePlan PlanAgent(
        AgentNodeSnapshot agent,
        Dictionary<string, List<AgentNodeSnapshot>> byParent,
        string sessionId)
    {
        IReadOnlyList<TreeNodePlan> children;
        if (byParent.TryGetValue(agent.AgentId, out var nested) && nested.Count > 0)
        {
            var list = new List<TreeNodePlan>(nested.Count);
            for (var i = 0; i < nested.Count; i++)
            {
                list.Add(PlanAgent(nested[i], byParent, sessionId));
            }

            children = list;
        }
        else
        {
            children = [];
        }

        return new TreeNodePlan(
            agent.IsMain ? TreeNodeKind.MainAgent : TreeNodeKind.SubAgent,
            "agent:" + agent.AgentId,
            agent.Name,
            string.Empty,
            agent.IsLive,
            null,
            null,
            string.Empty,
            null,
            false,
            children)
        {
            StatusText = agent.StatusText,
            AgentId = agent.AgentId,
            AgentSessionId = sessionId,
        };
    }

    /// <summary>
    /// Applies <paramref name="plans"/> to <paramref name="target"/> while keeping every node that is still part of the
    /// tree, so expansion state and the scroll position survive a refresh. The row keys are only ever matched inside one
    /// children list, so an agent key built from the agent id alone cannot meet another session's row of the same id: the
    /// two live under different session rows. Only the active mark needs the session in the row's identity.
    /// </summary>
    private void Merge(List<TreeNodeViewModel> target, IReadOnlyList<TreeNodePlan> plans, int depth = 0)
    {
        if (target.Count == 0 && plans.Count == 0)
        {
            return;
        }

        if (plans.Count == 0)
        {
            target.Clear();
            return;
        }

        Dictionary<string, TreeNodeViewModel>? existing = null;
        if (target.Count > 0)
        {
            existing = new Dictionary<string, TreeNodeViewModel>(target.Count, StringComparer.Ordinal);
            for (var i = 0; i < target.Count; i++)
            {
                var node = target[i];
                if (node.Key.Length > 0)
                {
                    existing[node.Key] = node;
                }
            }
        }

        var ordered = new List<TreeNodeViewModel>(plans.Count);
        for (var i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            TreeNodeViewModel node;
            if (existing is not null && existing.Remove(plan.Key, out var reused))
            {
                node = reused;
                Apply(node, plan);
            }
            else
            {
                node = Create(plan);
            }

            node.SetDepth(depth);
            if (node.Children.Count > 0 || plan.Children.Count > 0)
            {
                Merge(node.Children, plan.Children, depth + 1);
            }

            UpdateConnector(node);
            node.NotifyChildrenChanged();
            ordered.Add(node);
        }

        target.Clear();
        target.AddRange(ordered);
    }

    private TreeNodeViewModel Create(TreeNodePlan plan)
    {
        var node = new TreeNodeViewModel(plan.Kind)
        {
            Key = plan.Key,
            AgentId = plan.AgentId,
            AgentSessionId = plan.AgentSessionId,
            SessionId = plan.Session?.Id ?? string.Empty,
            SessionStatus = plan.Session?.Status.ToString() ?? string.Empty,
            IsExpanded = !plan.StartCollapsed,
            ExpansionChanged = OnNodeExpansionChanged,
        };
        Apply(node, plan);
        return node;
    }

    /// <summary>Re-applies the flat row list to the merged tree, keeping the rows that are still there.</summary>
    private void RebuildRows() => CollectionSync.Sync(Rows, FlatTree<TreeNodeViewModel>.Flatten(Sections));

    /// <summary>
    /// Re-reads every row's running dot bottom-up, so a row shows that something under it runs. Called after the rows were
    /// rebuilt or replanned and after a session started or ended its turn; nothing else can move the answer.
    /// </summary>
    private void RefreshRunStates()
    {
        foreach (var section in Sections)
        {
            section.RefreshRunState();
        }
    }

    private void OnNodeExpansionChanged(TreeNodeViewModel node)
    {
        UpdateConnector(node);
        tree.ExpansionChanged(node);
    }

    /// <summary>
    /// Tells a row which piece of the child-session connector it draws: a session whose child sessions are on screen paints
    /// the stem leaving its expand chevron, and each of those child session rows paints the run under that chevron plus its
    /// own elbow - only the last child ends the run. Called after a merge and whenever a row expands or collapses, because
    /// collapsing hides the children the stem pointed at. Only a session owns child sessions: a child session row is a leaf
    /// of the connector and hands nothing down (Forge has no grandchild sessions, and its row has no stem to hang one on).
    /// </summary>
    private static void UpdateConnector(TreeNodeViewModel node)
    {
        if (node.Kind != TreeNodeKind.Session)
        {
            return;
        }

        var lastChild = -1;
        for (var i = 0; i < node.Children.Count; i++)
        {
            if (node.Children[i].Kind == TreeNodeKind.SubAgent)
            {
                lastChild = i;
            }
        }

        node.SetConnector(node.IsExpanded && lastChild >= 0 ? TreeConnector.ParentStem : TreeConnector.None);

        for (var i = 0; i < node.Children.Count; i++)
        {
            var child = node.Children[i];
            if (child.Kind == TreeNodeKind.SubAgent)
            {
                child.SetConnector(i == lastChild ? TreeConnector.ChildLast : TreeConnector.ChildContinue);
            }
        }
    }

    private static Geometry IconOf(TreeNodePlan plan) => plan.Kind switch
    {
        TreeNodeKind.General => TreeIcons.General,
        TreeNodeKind.Project => TreeIcons.Project,
        TreeNodeKind.Worktree when plan.IsMainCheckout => TreeIcons.MainCheckout,
        TreeNodeKind.Worktree => TreeIcons.Worktree,
        TreeNodeKind.History => TreeIcons.History,
        // A model-spawned sub-agent never delegates, so its row wears the lock; the agent session's own main agent
        // still delegates and keeps the conversation-and-return glyph.
        TreeNodeKind.MainAgent => TreeIcons.ChatArrowBackDown,
        TreeNodeKind.SubAgent => TreeIcons.ChatLock,
        _ => TreeIcons.Session,
    };

    /// <summary>
    /// The filled twin a row swaps in while it is the one in front - the active session, the active agent session, or the
    /// agent whose tab the bottom group shows. It is the same filled/outline pair its tab wears on the panel title bar, so
    /// tree and title bar agree on what is in front; a kind without a filled twin sends null and keeps its outline.
    /// </summary>
    private static Geometry? ActiveIconOf(TreeNodePlan plan) => plan.Kind switch
    {
        TreeNodeKind.Session => TreeIcons.BubbleFilled,
        TreeNodeKind.MainAgent => TreeIcons.ChatArrowBackDownFilled,
        TreeNodeKind.SubAgent => TreeIcons.ChatLockFilled,
        _ => null,
    };

    private void Apply(TreeNodeViewModel node, TreeNodePlan plan)
    {
        node.CurrentPlan = plan;
        node.Update(plan.Title, plan.Subtitle, plan.IsRunning);
        node.FullTitle = plan.Kind == TreeNodeKind.Session ? plan.Session?.Title ?? plan.Title : plan.Title;
        node.HistoryCount = plan.HistoryCount;
        node.IsArchived = plan.IsArchived;
        node.IsMainCheckout = plan.IsMainCheckout;
        node.IsAutomationSession = plan.Kind == TreeNodeKind.Session && plan.Session?.AutomationId is not null;
        node.ForkOfBranch = plan.Kind == TreeNodeKind.Worktree && plan.RowMark != TreeRowMark.Recycled ? plan.ForkOfBranch : null;
        node.RowMark = plan.RowMark;
        node.StatusText = plan.StatusText;
        // Replaced with every rebuild: a reused row must not keep the command of a plan that had an active root session.
        // A session row (a root's or an agent session's) carries the mark while it has a reply the user has not seen: an
        // ended agent-session turn and a receipt another session delivered to a root raise the same one.
        node.IsUnread = plan.Kind is TreeNodeKind.Session
                        && (plan.Session?.Unread == true || IsSessionUnread?.Invoke(plan.Session?.Id ?? string.Empty) == true);
        // The question icon is the same kind of state: the shell's approval queue holds it, the row only draws it.
        node.HasQuestion = plan.Kind is TreeNodeKind.Session
                           && IsSessionQuestion?.Invoke(plan.Session?.Id ?? string.Empty) == true;
        node.IsActiveSession = plan.Kind is TreeNodeKind.Session
            && string.Equals(node.SessionId, activeSessionId, StringComparison.Ordinal);
        node.IsActiveAgent = IsActiveAgentRow(node, activeAgentSessionId, activeAgentId);
        node.SetGlyphs(IconOf(plan), ActiveIconOf(plan));
        // A project's trailing button starts a worktree on a new branch (Fluent "Organization Add"); every other row's starts a
        // conversation ("Chat Add"). Both are drawn 2 px larger than the row's own micro marks so the trailing rail of the tree
        // reads at the same weight as the names, and the glyph and the tooltip name which action each button takes.
        node.NewSessionGlyph = plan.Kind == TreeNodeKind.Project ? TreeIcons.OrganizationAdd : TreeIcons.ChatAdd;
        node.NewSessionGlyphSize = plan.Kind == TreeNodeKind.Project ? 16d : 14d;
        node.NewSessionTipKey = plan.Kind == TreeNodeKind.Project
            ? ProjectStrings.Keys.ProjectNewWorkspace
            : ProjectStrings.Keys.ProjectNewSessionTooltip;
        node.Focused = plan.Kind is TreeNodeKind.Project or TreeNodeKind.Worktree && plan.Project is not null
            ? node.CachedFocused ??= () =>
            {
                if (node.CurrentPlan?.Project is { } focusedProject)
                {
                    ProjectFocused?.Invoke(focusedProject);
                }
            }
            : null;
        switch (plan.Kind)
        {
            case TreeNodeKind.General:
                node.SetCommands(
                    open: null,
                    newSession: GeneralSessionCommand,
                    archive: null,
                    rename: null,
                    reveal: node.CachedRevealCommand ??= new AsyncRelayCommand(
                        ct => node.CurrentPlan is { } p ? reveal(p.WorktreePath) : Task.CompletedTask,
                        () => true,
                        OnFailed),
                    remove: null);
                break;
            case TreeNodeKind.Project when plan.Project is { } project:
                node.NeedsRemote = IsRepository(project) && remotelessProjects.Contains(project.Id) && PairRemote is not null;
                node.PairRemoteCommand = node.CachedPairRemoteCommand ??= new AsyncRelayCommand(
                    ct => node.CurrentPlan?.Project is { } p ? PairRemote?.Invoke(p, ct) ?? Task.CompletedTask : Task.CompletedTask,
                    () => PairRemote is not null,
                    OnFailed);
                node.SetCommands(
                    open: null,
                    newSession: node.CachedNewSessionCommand ??= new AsyncRelayCommand(
                        ct => node.CurrentPlan?.Project is { } p ? CreateWorktreeSessionAsync(p, ct) : Task.CompletedTask,
                        () => true,
                        OnFailed),
                    archive: null,
                    rename: node.CachedRenameCommand ??= new AsyncRelayCommand(
                        ct => node.CurrentPlan?.Project is { } p ? RenameProjectAsync(p, ct) : Task.CompletedTask,
                        () => true,
                        OnFailed),
                    reveal: node.CachedRevealCommand ??= new AsyncRelayCommand(
                        ct => node.CurrentPlan?.Project is { } p ? reveal(p.RootPath) : Task.CompletedTask,
                        () => true,
                        OnFailed),
                    remove: node.CachedRemoveCommand ??= new AsyncRelayCommand(
                        ct => node.CurrentPlan?.Project is { } p ? CloseProject?.Invoke(p, ct) ?? Task.CompletedTask : Task.CompletedTask,
                        () => CloseProject is not null,
                        OnFailed));
                break;
            case TreeNodeKind.Worktree when plan.RowMark == TreeRowMark.Recycled:
                // A recycled workspace row (5.2): restore its directory; its sessions are removed one by one from history.
                node.SetCommands(open: null, newSession: null, archive: null, rename: null, reveal: null, remove: null);
                break;
            case TreeNodeKind.Worktree when plan.Project is { } project:
                node.SetCommands(
                    open: null,
                    newSession: node.CachedNewSessionCommand ??= new AsyncRelayCommand(
                        ct => node.CurrentPlan is { Project: { } p } cp ? CreateSessionInWorktreeAsync(p, cp.WorktreePath, cp.Branch, ct) : Task.CompletedTask,
                        () => node.CurrentPlan is { } cp && !busy && cp.RowMark != TreeRowMark.Missing && !cp.IsStaleWorktree && !Blocked(cp.WorktreePath),
                        OnFailed),
                    archive: null,
                    rename: null,
                    reveal: node.CachedRevealCommand ??= new AsyncRelayCommand(
                        ct => node.CurrentPlan is { } cp ? reveal(cp.WorktreePath) : Task.CompletedTask,
                        () => node.CurrentPlan is { } cp && cp.RowMark != TreeRowMark.Missing,
                        OnFailed),
                    remove: RemoveWorkspaceCommand(node, plan, project));
                break;
            case TreeNodeKind.Session when plan.Session is { } session:
                // A live root session is renamed or archived, never removed; a history session (archived or removed) opens
                // read-only and can be restored or removed. Removal is the irreversible direct cleanup of 7.2.
                var isDeleted = session.Status == SessionStatus.Deleted;
                node.SetCommands(
                    open: node.CachedOpenCommand ??= new AsyncRelayCommand(
                        ct => node.CurrentPlan?.Session is { } s ? OpenSessionAsync(s, ct) : Task.CompletedTask,
                        () => true,
                        OnFailed),
                    newSession: null,
                    archive: session.Status == SessionStatus.Active
                        ? node.CachedArchiveCommand ??= new AsyncRelayCommand(
                            ct => node.CurrentPlan?.Session is { } s ? ArchiveRootAsync(s.Id, ct) : Task.CompletedTask,
                            () => node.CurrentPlan?.Session is { } s && !Blocked(DirectoryOf(s)),
                            OnFailed)
                        : null,
                    rename: isDeleted
                        ? null
                        : node.CachedRenameCommand ??= new AsyncRelayCommand(
                            ct => node.CurrentPlan?.Session is { } s ? RenameSessionAsync(s, ct) : Task.CompletedTask,
                            () => node.CurrentPlan?.Session is { } s && !Blocked(DirectoryOf(s)),
                            OnFailed),
                    reveal: isDeleted
                        ? null
                        : node.CachedRevealCommand ??= new AsyncRelayCommand(
                            ct => node.CurrentPlan?.Session is { } s ? reveal(s.WorkspacePath) : Task.CompletedTask,
                            () => true,
                            OnFailed),
                    remove: session.Status != SessionStatus.Active && plan.Project is not null
                        ? node.CachedRemoveCommand ??= new AsyncRelayCommand(
                            ct => node.CurrentPlan is { Session: { } s, Project: { } owner } ? RemoveSession?.Invoke(s, owner, ct) ?? Task.CompletedTask : Task.CompletedTask,
                            () => node.CurrentPlan?.Session is { } s && RemoveSession is not null && !Blocked(DirectoryOf(s)),
                            OnFailed)
                        : null);
                break;
            case TreeNodeKind.MainAgent or TreeNodeKind.SubAgent when plan.AgentId.Length > 0:
                node.SetCommands(
                    open: node.CachedOpenCommand ??= new AsyncRelayCommand(
                        ct => node.CurrentPlan is { } cp ? OpenSubAgent?.Invoke(cp.AgentSessionId, cp.AgentId, ct) ?? Task.CompletedTask : Task.CompletedTask,
                        () => true,
                        OnFailed),
                    newSession: null,
                    archive: null,
                    rename: null,
                    reveal: null,
                    remove: null);
                break;
            default:
                node.SetCommands(open: null, newSession: null, archive: null, rename: null, reveal: null, remove: null);
                break;
        }

        ApplyLifecycleCommands(node, plan);
        ApplyRecoveryCommands(node, plan);
        ApplyMenuCommands(node, plan);
    }

    /// <summary>
    /// "Remove workspace…" of a Forge-owned repository workspace row (7.3); the root checkout (and a project root shown
    /// as a workspace row) has none. Disabled from in-memory state only: an operation or conflict on the directory, or
    /// a busy / handing-over active session.
    /// </summary>
    private AsyncRelayCommand? RemoveWorkspaceCommand(TreeNodeViewModel node, TreeNodePlan plan, ProjectInfo project)
    {
        if (plan.IsMainCheckout
            || project.Kind != ProjectKind.Repository
            || RemovalFlow.SameDirectory(plan.WorktreePath, project.RootPath))
        {
            return null;
        }

        return node.CachedRemoveCommand ??= new AsyncRelayCommand(
            ct => node.CurrentPlan is { Project: { } p } cp
                ? RemoveWorkspace?.Invoke(new WorkspaceTarget(p, cp.WorktreePath, cp.Branch, cp.ForkOfBranch), ct) ?? Task.CompletedTask
                : Task.CompletedTask,
            () => node.CurrentPlan is { } cp
                  && RemoveWorkspace is not null
                  && !Blocked(cp.WorktreePath)
                  && IsWorkspaceBusy?.Invoke(cp.WorktreePath) != true,
            OnFailed);
    }

    /// <summary>The restore entry (7.4, 7.5) of history session rows and recycled workspace rows.</summary>
    private void ApplyRecoveryCommands(TreeNodeViewModel node, TreeNodePlan plan)
    {
        ICommand? restore = null;
        if (plan.Kind is TreeNodeKind.Session
            && plan.Session is { Status: SessionStatus.Archived or SessionStatus.Deleted }
            && plan.Project is not null)
        {
            // One restore flow for archived and removed sessions, root or agent. The store puts an agent session back
            // under the branch's active root, or makes it that root when the branch has none; a stale worktree waits for
            // git to be fixed first. A missing folder does not disable it: restore rebuilds it.
            restore = node.CachedRestoreCommand ??= new AsyncRelayCommand(
                ct => node.CurrentPlan is { Session: { } s, Project: { } owner }
                    ? RestoreSession?.Invoke(s, owner, ct) ?? Task.CompletedTask
                    : Task.CompletedTask,
                () => node.CurrentPlan is { Session: { } s } cp
                      && RestoreSession is not null
                      && cp.WorkspaceMark is not (TreeRowMark.Prunable or TreeRowMark.Unregistered)
                      && !Blocked(DirectoryOf(s)),
                OnFailed);
        }
        else if (plan.Kind == TreeNodeKind.Worktree && plan.RowMark == TreeRowMark.Recycled && plan.Project is not null)
        {
            restore = node.CachedRestoreCommand ??= new AsyncRelayCommand(
                ct => node.CurrentPlan is { Project: { } p } cp
                    ? RestoreWorkspace?.Invoke(new WorkspaceTarget(p, cp.WorktreePath, cp.Branch, cp.ForkOfBranch), ct) ?? Task.CompletedTask
                    : Task.CompletedTask,
                () => node.CurrentPlan is { } cp && RestoreWorkspace is not null && !Blocked(cp.WorktreePath),
                OnFailed);
        }

        node.SetRestoreCommand(restore);
    }

    /// <summary>
    /// The fork / merge-back / sync / abort entries (6.5, 6.6), hung on the shared menu until the menu generation (A5).
    /// Whether they can run is read from in-memory state only (I3): the workspace's operation / conflict flags and the
    /// busy flags of its active session. Git is consulted by the flows after the click, never by the menu.
    /// </summary>
    private void ApplyLifecycleCommands(TreeNodeViewModel node, TreeNodePlan plan)
    {
        ICommand? fork = null;
        ICommand? mergeBack = null;
        ICommand? sync = null;
        ICommand? abort = null;
        string? workspace = null;
        if (plan.Kind == TreeNodeKind.Worktree
            && plan.RowMark != TreeRowMark.Recycled
            && plan.Project is { Kind: ProjectKind.Repository })
        {
            workspace = plan.WorktreePath;
            fork = node.CachedForkCommand ??= new AsyncRelayCommand(
                ct => node.CurrentPlan is { Project: { } p } cp
                    ? ForkWorkspace?.Invoke(new ForkSource(p, cp.WorktreePath, cp.ActiveSession), ct) ?? Task.CompletedTask
                    : Task.CompletedTask,
                () => node.CurrentPlan is { } cp
                      && cp.RowMark != TreeRowMark.Missing
                      && !cp.IsStaleWorktree
                      && cp.HeadKind is null or GitHeadKind.Branch
                      && !Blocked(cp.WorktreePath),
                OnFailed);
            if (plan.ForkOfBranch is not null)
            {
                mergeBack = node.CachedMergeBackCommand ??= new AsyncRelayCommand(
                    ct => node.CurrentPlan is { Project: { } p, ForkOfBranch: { } sb } cp
                        ? MergeFork?.Invoke(new ForkRelation(p, cp.WorktreePath, cp.Branch, sb, cp.ForkBaseSha), MergeDirection.MergeBack, ct) ?? Task.CompletedTask
                        : Task.CompletedTask,
                    () => CanMergeNode(node),
                    OnFailed);
                sync = node.CachedSyncCommand ??= new AsyncRelayCommand(
                    ct => node.CurrentPlan is { Project: { } p, ForkOfBranch: { } sb } cp
                        ? MergeFork?.Invoke(new ForkRelation(p, cp.WorktreePath, cp.Branch, sb, cp.ForkBaseSha), MergeDirection.Sync, ct) ?? Task.CompletedTask
                        : Task.CompletedTask,
                    () => CanMergeNode(node),
                    OnFailed);
            }

            // Always built; the conflict flag decides whether it shows, so a new snapshot needs no tree rebuild.
            abort = node.CachedAbortMergeCommand ??= new AsyncRelayCommand(
                ct => node.CurrentPlan is { } cp ? AbortMerge?.Invoke(cp.WorktreePath, ct) ?? Task.CompletedTask : Task.CompletedTask,
                () => true, // the shell refuses it while another operation runs there
                OnFailed);
        }

        node.SetLifecycleCommands(workspace, fork, mergeBack, sync, abort);
        ICommand? forkSession = null;
        var forkSessionHandler = ForkSession;
        if (plan.Kind == TreeNodeKind.Session
            && plan.Session is { Status: SessionStatus.Active, ParentSessionId: null }
            && forkSessionHandler is not null)
        {
            forkSession = node.CachedForkSessionCommand ??= new AsyncRelayCommand(
                ct => node.CurrentPlan?.Session is { } s ? forkSessionHandler(s.Id, ct) : Task.CompletedTask,
                () => node.CurrentPlan is { Session: { Status: SessionStatus.Active, ParentSessionId: null } } && ForkSession is not null,
                OnFailed);
        }

        node.SetForkSessionCommand(forkSession);
        node.IsConflicted = workspace is not null && IsWorkspaceConflicted?.Invoke(workspace) == true;
    }

    private bool CanMergeNode(TreeNodeViewModel node) =>
        node.CurrentPlan is { } cp
        && cp.RowMark != TreeRowMark.Missing
        && !cp.IsStaleWorktree
        && !Blocked(cp.WorktreePath)
        && IsWorkspaceBusy?.Invoke(cp.WorktreePath) != true;

    private bool Blocked(string directory) => IsWorkspaceBlocked?.Invoke(directory) == true;

    private static string DirectoryOf(SessionInfo session) => session.WorktreePath ?? session.WorkspacePath;

    private HashSet<string> RunningSessionIds() => RunningSessions?.Invoke() ?? [];

    /// <summary>Opening a row never changes the session's status (6.3): a history row opens as a read-only view.</summary>
    private async Task OpenSessionAsync(SessionInfo session, CancellationToken ct)
    {
        await openSession(session.Id, ct).ConfigureAwait(true);
        await RefreshAsync(ct).ConfigureAwait(true);
    }

    private Task CreateGeneralSessionAsync(CancellationToken ct) =>
        CreateImmediatelyAsync(
            token => BackgroundRead.RunAsync<SessionInfo?>(
                async backgroundToken =>
                {
                    var general = await projects.ListAsync(backgroundToken).ConfigureAwait(false);
                    var project = general.FirstOrDefault(static p => p.Kind == ProjectKind.General)
                                  ?? throw new InvalidOperationException(ProjectStrings.ProjectGeneralWorkspaceMissing);
                    var title = ProjectStrings.GeneralSessionTitle();
                    var scratch = WorktreeService.CreateScratchFolder(project.RootPath, title);
                    return await catalog.CreateAsync(
                            new SessionCreate(scratch, title) { ProjectId = project.Id },
                            backgroundToken)
                        .ConfigureAwait(false);
                },
                token),
            ct);

    /// <summary>
    /// A new workspace on a project gets its own worktree and branch, and - unless the dialog's "create a root session
    /// too" switch was turned off - its root session. The repository probe runs first on the thread pool, so a folder that is
    /// not a git repository is reported without ever opening the new-branch dialog; only a repository then asks for the start
    /// point, the branch name, the sparse option and the session switch in that dialog, which validates the name itself. A
    /// cancelled dialog creates nothing, and an unusable name that slipped through stops the creation and reports why through
    /// the same failure path as the rest of the flow; nothing asks a second time after the dialog. Everything after the dialog
    /// (the worktree and the session row) runs on the thread pool like the other tree operations.
    /// </summary>
    private async Task CreateWorktreeSessionAsync(ProjectInfo project, CancellationToken ct)
    {
        if (EnsureRequiredEnvironment is { } ensure && !await ensure(ct).ConfigureAwait(true))
        {
            return;
        }

        var isRepository = await BackgroundRead
            .RunAsync(token => worktrees.IsRepositoryAsync(project.RootPath, token), ct)
            .ConfigureAwait(true);
        if (!isRepository)
        {
            throw new InvalidOperationException(ProjectStrings.ProjectNotAGitRepository);
        }

        var choice = await pickNewBranch(
                new NewBranchRequest(project.RootPath, DefaultBranchName(), OfferSparse: true, OfferRootSession: true),
                ct)
            .ConfigureAwait(true);
        if (choice is null)
        {
            return;
        }

        // The dialog can outlive the command (the window closing, the flow being cancelled): nothing is created then.
        ct.ThrowIfCancellationRequested();
        await CreateImmediatelyAsync(WorktreeSessionFactory(project, choice), ct).ConfigureAwait(true);
    }

    /// <summary>
    /// The home page's flow cards, once the user chose a new workspace in the dialog: the worktree and its session are created
    /// at once - the dialog was the confirmation - and the session opens.
    /// </summary>
    internal Task NewWorktreeSessionAsync(ProjectInfo project, NewBranchChoice choice, CancellationToken ct) =>
        CreateImmediatelyAsync(WorktreeSessionFactory(project, choice), ct);

    /// <summary>
    /// Creates the worktree <paramref name="choice"/> describes, on the thread pool, plus its session row unless the
    /// dialog's switch was turned off - then the answer is null and the workspace stays without a session until one is asked
    /// for on its row.
    /// </summary>
    private Func<CancellationToken, Task<SessionInfo?>> WorktreeSessionFactory(ProjectInfo project, NewBranchChoice choice)
    {
        var branchName = choice.BranchName;
        var startPoint = choice.StartPoint;
        var sparse = choice.Sparse;
        var createsSession = choice.CreateRootSession;
        return token => BackgroundRead.RunAsync<SessionInfo?>(
            async backgroundToken =>
            {
                var title = ProjectStrings.WorktreeSessionTitle();
                WorktreeSession worktree;
                try
                {
                    worktree = await worktrees.CreateAsync(
                            project.RootPath,
                            title,
                            branchName,
                            startPoint,
                            sparse,
                            backgroundToken)
                        .ConfigureAwait(false);
                }
                catch (ArgumentException exception)
                {
                    // ArgumentException.Message ends in "(Parameter 'x')"; the user gets the branch name and a
                    // fixed reason instead, the exception stays as the inner exception for the trace.
                    throw new InvalidOperationException(
                        GitStrings.GitWorktreeBranchInvalid(branchName),
                        exception);
                }
                catch (GitException exception)
                {
                    throw new InvalidOperationException(
                        sparse is null
                            ? GitStrings.GitWorktreeBranchUnavailable(branchName, exception.Message)
                            : TreeMenuStrings.LifecycleSparseCreateFailed(branchName, exception.Message),
                        exception);
                }

                if (!createsSession)
                {
                    return null;
                }

                try
                {
                    return await catalog.CreateAsync(
                            new SessionCreate(worktree.Path, title)
                            {
                                ProjectId = project.Id,
                                WorktreePath = worktree.Path,
                                Branch = worktree.Branch,
                            },
                            backgroundToken)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The session row was not created (or the flow was cancelled right after the worktree),
                    // so nothing refers to the folder: take the fresh, untouched worktree away again.
                    await TryRemoveOrphanedWorktreeAsync(worktree).ConfigureAwait(false);
                    throw;
                }
            },
            token);
    }

    /// <summary>
    /// Best-effort cleanup of a worktree whose session row could not be written: <see cref="WorktreeService.TryRemoveCreatedAsync"/>
    /// removes the worktree without force and then the branch it created without force. A worktree or branch that holds
    /// anything stays (a leftover <c>forge/…</c> branch is visible and deletable in the Git panel). Failures are traced,
    /// never thrown: the caller is already reporting the original error.
    /// </summary>
    private Task TryRemoveOrphanedWorktreeAsync(WorktreeSession worktree) =>
        worktrees.TryRemoveCreatedAsync(worktree, CancellationToken.None);

    /// <summary>
    /// The branch name a new worktree session is prompted with: the worktree branch prefix plus a timestamped slug. The
    /// timestamp is part of the name because an explicitly typed branch is never suffixed (unlike the title-based default,
    /// whose Chinese title always reduced to <c>session</c>), so the default has to look distinct on its own.
    /// </summary>
    internal string DefaultBranchName() =>
        worktrees.Manager.Options.BranchPrefix
        + "session-"
        + DateTimeOffset.Now.ToString("MMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);

    private Task CreateSessionInWorktreeAsync(
        ProjectInfo project,
        string worktreePath,
        string? branch,
        CancellationToken ct)
    {
        var create = new SessionCreate(worktreePath, ProjectStrings.WorktreeSessionTitle())
        {
            ProjectId = project.Id,
            WorktreePath = worktreePath,
            Branch = branch,
        };
        return CreateAsync(
            token => BackgroundRead.RunAsync(token2 => catalog.CreateAsync(create, token2), token),
            ct);
    }
    /// <summary>
    /// Creates what the factory describes and opens its session: a workspace whose switch was turned off answers null, so
    /// nothing opens and the tree refreshes onto the new, sessionless row. Failures land in the status line, never thrown;
    /// the occupied cases are the shell's (they need its dialogs).
    /// </summary>
    private async Task CreateImmediatelyAsync(Func<CancellationToken, Task<SessionInfo?>> factory, CancellationToken ct)
    {
        try
        {
            if (await factory(ct).ConfigureAwait(true) is { } session)
            {
                await openSession(session.Id, ct).ConfigureAwait(true);
            }

            await RefreshAsync(ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is GitException or InvalidOperationException or IOException or ArgumentException)
        {
            SetStatus(LocText.Literal(exception.Message));
        }
    }

    private async Task CreateAsync(Func<CancellationToken, Task<SessionInfo>> factory, CancellationToken ct)
    {
        if (await createSession(factory).ConfigureAwait(true))
        {
            await RefreshAsync(ct).ConfigureAwait(true);
        }
    }

    private async Task RenameSessionAsync(SessionInfo session, CancellationToken ct)
    {
        var title = await promptText(ProjectStrings.ProjectRenameSessionTitle, session.Title).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(title))
        {
            await RenameAsync(session.Id, title.Trim(), ct).ConfigureAwait(true);
        }
    }

    private async Task RenameProjectAsync(ProjectInfo project, CancellationToken ct)
    {
        var name = await promptText(ProjectStrings.ProjectRenameProjectTitle, project.Name).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(name))
        {
            var trimmed = name.Trim();
            await BackgroundRead.RunAsync(token => projects.RenameAsync(project.Id, trimmed, token), ct).ConfigureAwait(true);
            await RefreshAsync(ct).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Every session, roots and sub-agent children alike: the child links are what draws a session's agent rows (and so its
    /// chevron) even when that session was never opened in this run.
    /// </summary>
    private async Task<IReadOnlyList<SessionInfo>> QueryAllSessionsAsync(CancellationToken ct)
    {
        // QueryAsync never returns removed sessions; the history read adds them (with their sub-agent sessions), so the
        // tree can draw the removed-session and recycled-workspace rows (5.1).
        var live = await catalog.QueryAsync(new SessionQuery(), ct).ConfigureAwait(false);
        if (catalog is not ISessionLifecycleStore lifecycle)
        {
            return live;
        }

        var history = await lifecycle.ListHistoryAsync(new SessionQuery(), ct).ConfigureAwait(false);

        List<SessionInfo>? removed = null;
        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].Status == SessionStatus.Deleted)
            {
                (removed ??= []).Add(history[i]);
            }
        }

        if (removed is null)
        {
            return live;
        }

        var combined = new SessionInfo[live.Count + removed.Count];
        for (var i = 0; i < live.Count; i++)
        {
            combined[i] = live[i];
        }

        for (var i = 0; i < removed.Count; i++)
        {
            combined[live.Count + i] = removed[i];
        }

        return combined;
    }

    private void OnFailed(Exception exception) => SetStatus(LocText.Literal(exception.Message));

    /// <summary>A language switch re-renders the stored status line and every row's label; the rows compute their text on read.</summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the flat row list is spliced and
        // bound on the thread that built the tree, so a refresh from anywhere else would mutate it under that thread.
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        RefreshStatus();
        RefreshTextSubtree(Sections);
    }

    private void SetStatus(LocText text)
    {
        status = text;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatusText));
    }

    private void RefreshCommands()
    {
        RefreshStatus();
        AddProjectCommand.NotifyCanExecuteChanged();
        GeneralSessionCommand.NotifyCanExecuteChanged();
        RefreshCommand.NotifyCanExecuteChanged();
    }

    private static void RefreshTextSubtree(IReadOnlyList<TreeNodeViewModel> nodes)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            node.RefreshText();
            if (node.Children.Count > 0)
            {
                RefreshTextSubtree(node.Children);
            }
        }
    }
}
