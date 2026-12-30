using System.Buffers;
using System.Globalization;
using CushtyUI;
using Forge.Abstractions;
using Forge.App.Cushty.Backend;
using Forge.App.Cushty.Models;
using Forge.UI.Cushty;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.Cushty.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private enum SidebarNodeKind
    {
        Project,
        Worktree,
        History,
        Session,
        SubAgent,
    }

    private enum SidebarAgentState
    {
        Ended,
        Queued,
        Running,
        Completed,
        Failed,
        Stopped,
    }

    private enum SidebarConnector
    {
        None,
        ParentStem,
        ChildContinue,
        ChildLast,
    }

    private sealed class SidebarNode
    {
        public required SidebarNodeKind Kind { get; init; }
        public required string Key { get; init; }
        public string DirectoryKey { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string FullTitle { get; set; } = string.Empty;
        public string ToggleId { get; set; } = string.Empty;
        public string PairRemoteId { get; set; } = string.Empty;
        public string PlusId { get; set; } = string.Empty;
        public string? Tooltip { get; set; }
        public bool StartCollapsed { get; init; }
        public List<SidebarNode> Children { get; } = [];
        public int Depth { get; set; }
        public int PanelIndex { get; set; }
        public SidebarConnector Connector { get; set; }

        // Project
        public ProjectInfo? LiveProject { get; init; }
        public string ProjectId { get; init; } = string.Empty;
        public string RootPath { get; init; } = string.Empty;
        public bool IsRepository { get; init; }
        public bool NeedsRemote { get; init; }
        public bool IsPlainProject => Kind == SidebarNodeKind.Project && !IsRepository;
        public bool HasVsCode { get; init; }
        public string? DefaultBranch { get; init; }

        // Worktree
        public string Directory { get; init; } = string.Empty;
        public string? Branch { get; init; }
        public bool IsMainCheckout { get; init; }
        public bool IsLinkedWorkspace { get; init; }
        public ForgeTreeRowMark RowMark { get; init; }
        public string? PrunableReason { get; init; }
        public GitHeadKind? HeadKind { get; init; }
        public bool MergeOrRebase { get; init; }
        public bool IsSparse { get; init; }
        public bool IsConflicted { get; init; }
        public string? ForkOfBranch { get; init; }
        public string? ForkBaseSha { get; init; }
        public string ForkLabel { get; init; } = string.Empty;
        public string MergeBackMenuLabel { get; init; } = string.Empty;
        public string SyncMenuLabel { get; init; } = string.Empty;
        public string? StaleReasonText { get; init; }

        // History
        public int HistoryCount { get; init; }

        // Session / SubAgent
        public SessionInfo? LiveSession { get; init; }
        public ForgeLiveSubAgent? LiveSubAgent { get; init; }
        public string SessionId { get; init; } = string.Empty;
        public string ChildSessionId { get; init; } = string.Empty;
        public DateTimeOffset LastActiveAt { get; init; }
        public SessionStatus SessionStatus { get; init; }
        public bool IsAutomationSession { get; init; }
        public bool IsUnread { get; set; }
        public bool IsRunning { get; init; }
        public string WorkspacePath { get; init; } = string.Empty;
        public string? WorktreePath { get; init; }
        public bool DirectoryMissing { get; init; }
        public ForgeTreeRowMark WorkspaceMark { get; init; }

        // Agent
        public string AgentId { get; init; } = string.Empty;
        public string AgentParentId { get; set; } = string.Empty;
        public string AgentSessionId { get; init; } = string.Empty;
        public string ParentSessionId { get; init; } = string.Empty;
        public SidebarAgentState AgentState { get; init; }
        public string? AgentStatusText { get; init; }

        public bool HasToggle => (Kind is SidebarNodeKind.Session or SidebarNodeKind.Project
                                      or SidebarNodeKind.Worktree or SidebarNodeKind.History
                                      or SidebarNodeKind.SubAgent)
                                 && Children.Count > 0;
    }

    private readonly Dictionary<string, bool> _sidebarExpanded = new(StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> EmptySidebarSessionDirectories = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string, SidebarNode> _sidebarNodesByKey = new(StringComparer.Ordinal);
    private readonly List<SidebarNode> _sidebarProjectRoots = [];
    private readonly List<SidebarNode> _sidebarGeneralRoots = [];
    private readonly List<SidebarNode> _sidebarProjectRows = [];
    private readonly List<SidebarNode> _sidebarGeneralRows = [];
    private IReadOnlyList<ForgeProjectSnapshot> _lastSidebarSnapshots = [];
    private readonly HashSet<string> _clearedUnreadIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _locallyUnreadIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sidebarConflictedDirectories = new(PathComparer);
    private string? _runningLiveSessionId = string.Empty;
    private string? _sidebarProjectSelectedKey;
    private string? _sidebarGeneralSelectedKey;
    private string? _sidebarSyncedActiveSessionId;
    private int _sidebarProjectPageRows = 1;
    private int _sidebarGeneralPageRows = 1;

    // Left column chrome state (kept here so both the sidebar and the window layout read one source).
    private bool _leftPinned = true;
    private bool _leftProjectMinimized;
    private bool _leftGeneralMinimized;
    private double _leftSplitRatio = 0.5;
    private double _dragStartLeftSplitRatio;
    private int _leftDrawerPanel = -1;
    private float _lastLeftRegionHeight;
    private readonly ForgeSidebarDrawerControlState _leftDrawerControl = new();
    private readonly PointerDrag _splitterLeftDrawerDrag = new();

    private static string SidebarPathKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private static StringComparison SidebarPathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool SidebarSameDirectory(string? left, string? right)
    {
        var leftKey = SidebarPathKey(left);
        var rightKey = SidebarPathKey(right);
        return leftKey.Length > 0 && rightKey.Length > 0 && string.Equals(leftKey, rightKey, SidebarPathComparison);
    }

    private bool IsSidebarNodeExpanded(SidebarNode node) =>
        _sidebarExpanded.TryGetValue(node.Key, out var value) ? value : !node.StartCollapsed;

    private bool IsSidebarSessionUnread(SessionInfo session) =>
        (session.Unread || _locallyUnreadIds.Contains(session.Id))
        && !_clearedUnreadIds.Contains(session.Id);

    /// <summary>
    /// Whether the tree draws this session as running: a turn of its own, a background turn, a background shell or script
    /// job, a spawned child still running, or a receipt on its way in. The reading is the backend's live-work one, so a
    /// session that is not on screen is drawn by the same rule as the one that is.
    /// </summary>
    private bool IsSidebarLiveSessionRunning(string sessionId) =>
        !string.IsNullOrEmpty(sessionId)
        && (string.Equals(_runningLiveSessionId, sessionId, StringComparison.Ordinal)
            || (_backend?.HasLiveWork(sessionId) ?? false));

    private IReadOnlyList<ForgeProjectSnapshot> IncludeActiveSessionInSnapshots(IReadOnlyList<ForgeProjectSnapshot> snapshots)
    {
        if (_activeLiveSession is not { } active || !string.IsNullOrEmpty(active.ParentSessionId))
        {
            return snapshots;
        }

        return IncludeSessionInSnapshots(snapshots, active);
    }

    private static IReadOnlyList<ForgeProjectSnapshot> IncludeSessionInSnapshots(
        IReadOnlyList<ForgeProjectSnapshot> snapshots,
        SessionInfo session,
        ProjectInfo? missingProject = null)
    {
        if (string.IsNullOrEmpty(session.Id))
        {
            return snapshots;
        }

        var projectIndex = FindSidebarSnapshotIndex(snapshots, session);
        if (projectIndex >= 0)
        {
            return AddSessionsToProjectSnapshots(snapshots, projectIndex, [session]);
        }

        if (missingProject is null
            || string.IsNullOrEmpty(session.ProjectId)
            || !string.Equals(missingProject.Id, session.ProjectId, StringComparison.Ordinal))
        {
            return snapshots;
        }

        var created = new ForgeProjectSnapshot(
            missingProject,
            [session],
            [],
            missingProject.Kind == ProjectKind.Repository,
            false,
            null,
            ForgeBackendService.HasVsCode,
            EmptySidebarSessionDirectories);
        var copy = new List<ForgeProjectSnapshot>(snapshots.Count + 1);
        copy.AddRange(snapshots);
        copy.Add(created);
        return copy;
    }

    private static int FindSidebarSnapshotIndex(IReadOnlyList<ForgeProjectSnapshot> snapshots, SessionInfo session)
    {
        for (var p = 0; p < snapshots.Count; p++)
        {
            if (!string.IsNullOrEmpty(session.ProjectId)
                && string.Equals(session.ProjectId, snapshots[p].Project.Id, StringComparison.Ordinal))
            {
                return p;
            }
        }

        if (!string.IsNullOrEmpty(session.ProjectId))
        {
            return -1;
        }

        var directory = session.WorktreePath is { Length: > 0 } worktreePath
            ? worktreePath
            : session.WorkspacePath;
        for (var p = 0; p < snapshots.Count; p++)
        {
            if (SidebarSameDirectory(snapshots[p].Project.RootPath, directory))
            {
                return p;
            }
        }

        return -1;
    }

    private static IReadOnlyList<ForgeProjectSnapshot> AddSidebarSessionsToSnapshots(IReadOnlyList<ForgeProjectSnapshot> snapshots, IReadOnlyList<SessionInfo> sessions)
    {
        if (sessions.Count == 0 || snapshots.Count == 0)
        {
            return snapshots;
        }

        List<ForgeProjectSnapshot>? copy = null;
        for (var p = 0; p < snapshots.Count; p++)
        {
            var snapshot = snapshots[p];
            HashSet<string>? ids = null;
            List<SessionInfo>? extra = null;
            for (var s = 0; s < sessions.Count; s++)
            {
                var session = sessions[s];
                if (!string.Equals(session.ProjectId, snapshot.Project.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                if (ids is null)
                {
                    ids = new HashSet<string>(StringComparer.Ordinal);
                    for (var i = 0; i < snapshot.Sessions.Count; i++)
                    {
                        ids.Add(snapshot.Sessions[i].Id);
                    }
                }

                if (!ids.Add(session.Id))
                {
                    continue;
                }

                (extra ??= []).Add(session);
            }

            if (extra is null)
            {
                continue;
            }

            copy ??= [.. snapshots];
            var current = copy[p];
            var combined = new List<SessionInfo>(current.Sessions.Count + extra.Count);
            combined.AddRange(current.Sessions);
            combined.AddRange(extra);
            copy[p] = current with { Sessions = combined };
        }

        return copy ?? snapshots;
    }

    private static IReadOnlyList<ForgeProjectSnapshot> AddSessionsToProjectSnapshots(
        IReadOnlyList<ForgeProjectSnapshot> snapshots,
        int projectIndex,
        IReadOnlyList<SessionInfo> sessions)
    {
        var snapshot = snapshots[projectIndex];
        HashSet<string>? ids = null;
        List<SessionInfo>? extra = null;
        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (ids is null)
            {
                ids = new HashSet<string>(StringComparer.Ordinal);
                for (var s = 0; s < snapshot.Sessions.Count; s++)
                {
                    ids.Add(snapshot.Sessions[s].Id);
                }
            }

            if (!ids.Add(session.Id))
            {
                continue;
            }

            (extra ??= []).Add(session);
        }

        if (extra is null)
        {
            return snapshots;
        }

        var combined = new List<SessionInfo>(snapshot.Sessions.Count + extra.Count);
        combined.AddRange(snapshot.Sessions);
        combined.AddRange(extra);
        var copy = new List<ForgeProjectSnapshot>(snapshots.Count);
        copy.AddRange(snapshots);
        copy[projectIndex] = snapshot with { Sessions = combined };
        return copy;
    }

    private bool SidebarSnapshotsContainSession(string sessionId)
    {
        for (var p = 0; p < _lastSidebarSnapshots.Count; p++)
        {
            var sessions = _lastSidebarSnapshots[p].Sessions;
            for (var s = 0; s < sessions.Count; s++)
            {
                if (string.Equals(sessions[s].Id, sessionId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void RefreshSidebarChildSessions(string parentSessionId, string childSessionId)
    {
        if (_backend is null || string.IsNullOrEmpty(parentSessionId) || string.IsNullOrEmpty(childSessionId)
            || SidebarSnapshotsContainSession(childSessionId))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var children = await _backend.LoadChildSessionsAsync(parentSessionId).ConfigureAwait(false);
                if (children.Count == 0)
                {
                    return;
                }

                var states = await _backend.LoadSubAgentStatesAsync(parentSessionId).ConfigureAwait(false);
                var agentIdBySession = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var i = 0; i < states.Count; i++)
                {
                    var state = states[i].State;
                    if (!string.IsNullOrEmpty(state.AgentId))
                    {
                        agentIdBySession[state.SessionId] = state.AgentId;
                    }
                }

                var effective = new List<SessionInfo>(children.Count);
                var keptByAgent = new Dictionary<string, SessionInfo>(StringComparer.Ordinal);
                for (var i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    if (child.ParentSessionId is { } childParentId
                        && agentIdBySession.TryGetValue(child.Id, out var agentId))
                    {
                        var key = string.Concat(childParentId, "\u0000", agentId);
                        if (keptByAgent.TryGetValue(key, out var kept))
                        {
                            if (IsNewerSidebarSession(child, kept))
                            {
                                var index = effective.IndexOf(kept);
                                if (index >= 0)
                                {
                                    effective[index] = child;
                                }
                                else
                                {
                                    effective.Add(child);
                                }

                                keptByAgent[key] = child;
                            }

                            continue;
                        }

                        keptByAgent[key] = child;
                    }

                    effective.Add(child);
                }

                if (effective.Count == 0)
                {
                    return;
                }

                EnqueueUiUpdate(() =>
                {
                    var updated = AddSidebarSessionsToSnapshots(_lastSidebarSnapshots, effective);
                    if (ReferenceEquals(updated, _lastSidebarSnapshots))
                    {
                        return;
                    }

                    _lastSidebarSnapshots = updated;
                    RefreshLiveSidebarTree();
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("tree", $"loading child sessions of '{parentSessionId}' failed: {exception.Message}", exception);
            }
        });
    }

    private static bool IsNewerSidebarSession(SessionInfo candidate, SessionInfo existing)
    {
        if (candidate.LastActiveAt != existing.LastActiveAt)
        {
            return candidate.LastActiveAt > existing.LastActiveAt;
        }

        if (candidate.CreatedAt != existing.CreatedAt)
        {
            return candidate.CreatedAt > existing.CreatedAt;
        }

        return string.CompareOrdinal(candidate.Id, existing.Id) > 0;
    }

    private void RefreshSidebarProjectAndSessionLists(IReadOnlyList<ForgeProjectSnapshot> snapshots)
    {
        _lastSidebarSnapshots = snapshots;
        _sidebarConflictedDirectories.Clear();
        if (_clearedUnreadIds.Count > 0 || _locallyUnreadIds.Count > 0)
        {
            var presentSessionIds = new HashSet<string>(StringComparer.Ordinal);
            for (var p = 0; p < snapshots.Count; p++)
            {
                var snapshotSessions = snapshots[p].Sessions;
                for (var s = 0; s < snapshotSessions.Count; s++)
                {
                    var snapshotSession = snapshotSessions[s];
                    presentSessionIds.Add(snapshotSession.Id);
                    if (!snapshotSession.Unread)
                    {
                        _clearedUnreadIds.Remove(snapshotSession.Id);
                    }
                }
            }

            _clearedUnreadIds.RemoveWhere(id => !presentSessionIds.Contains(id));
            _locallyUnreadIds.RemoveWhere(id => !presentSessionIds.Contains(id));
        }

        for (var p = 0; p < snapshots.Count; p++)
        {
            var worktrees = snapshots[p].Worktrees;
            for (var w = 0; w < worktrees.Count; w++)
            {
                if (worktrees[w].Conflicted)
                {
                    _sidebarConflictedDirectories.Add(SidebarPathKey(worktrees[w].Path));
                }
            }
        }

        _liveProjects.Clear();
        _liveSessions.Clear();
        _sessions.Clear();
        _regularChats.Clear();

        for (var p = 0; p < snapshots.Count; p++)
        {
            var snapshot = snapshots[p];
            var project = snapshot.Project;
            if (project.Kind == ProjectKind.General)
            {
                for (var s = 0; s < snapshot.Sessions.Count; s++)
                {
                    var session = snapshot.Sessions[s];
                    if (session.ParentSessionId is not null
                        || session.Status == SessionStatus.Deleted
                        || _regularChats.Any(existing => string.Equals(existing.Id, session.Id, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    _regularChats.Add(new RegularChatEntry
                    {
                        Id = session.Id,
                        Title = SidebarSessionName(session.Title) ?? session.Title,
                        TimeText = FormatRelativeTime(session.LastActiveAt),
                        IsRunning = false,
                        HasUnread = IsSidebarSessionUnread(session),
                        IsArchived = session.Status == SessionStatus.Archived,
                        LiveSession = session,
                    });
                }

                continue;
            }

            _liveProjects.Add(project);
            for (var s = 0; s < snapshot.Sessions.Count; s++)
            {
                var session = snapshot.Sessions[s];
                if (session.ParentSessionId is not null || session.Status == SessionStatus.Deleted)
                {
                    continue;
                }

                _liveSessions.Add(session);
                _sessions.Add(new SessionEntry
                {
                    Id = session.Id,
                    Title = SidebarSessionName(session.Title) ?? session.Title,
                    Subtitle = project.Name + (string.IsNullOrWhiteSpace(session.Branch) ? string.Empty : " · " + session.Branch),
                    TimeText = FormatRelativeTime(session.LastActiveAt),
                    IsRunning = IsSidebarLiveSessionRunning(session.Id),
                    HasUnread = IsSidebarSessionUnread(session),
                    IsArchived = session.Status == SessionStatus.Archived,
                });
            }
        }

        BuildSidebarTreeFromSnapshots(snapshots);
    }

    private void BuildSidebarTreeFromSnapshots(IReadOnlyList<ForgeProjectSnapshot> snapshots)
    {
        _sidebarProjectRoots.Clear();
        _sidebarGeneralRoots.Clear();

        var projects = new List<ForgeProjectSnapshot>(snapshots.Count);
        var general = new List<ForgeProjectSnapshot>();
        for (var i = 0; i < snapshots.Count; i++)
        {
            if (snapshots[i].Project.Kind == ProjectKind.Repository)
            {
                projects.Add(snapshots[i]);
            }
            else
            {
                general.Add(snapshots[i]);
            }
        }

        projects.Sort(static (a, b) => a.Project.SortOrder.CompareTo(b.Project.SortOrder));
        general.Sort(static (a, b) => a.Project.SortOrder.CompareTo(b.Project.SortOrder));
        for (var i = 0; i < general.Count; i++)
        {
            BuildGeneralSidebarNodes(general[i], _sidebarGeneralRoots);
        }

        for (var i = 0; i < projects.Count; i++)
        {
            _sidebarProjectRoots.Add(BuildProjectSidebarNode(projects[i]));
        }

        FinishSidebarTreeRebuild();
    }

    private void BuildGeneralSidebarNodes(ForgeProjectSnapshot snapshot, List<SidebarNode> target)
    {
        var sessions = snapshot.Sessions
            .Where(static session => session.ParentSessionId is null)
            .OrderByDescending(static session => session.CreatedAt)
            .ThenBy(static session => session.Id, StringComparer.Ordinal)
            .ToList();
        var byParent = snapshot.Sessions
            .Where(static session => !string.IsNullOrEmpty(session.ParentSessionId))
            .ToLookup(static session => session.ParentSessionId!, StringComparer.Ordinal);

        for (var i = 0; i < sessions.Count; i++)
        {
            if (sessions[i].Status == SessionStatus.Active)
            {
                target.Add(BuildSessionSidebarNode(snapshot.Project, sessions[i], byParent, sessions[i].WorktreePath ?? sessions[i].WorkspacePath, snapshot.MissingSessionDirectories));
            }
        }

        var history = BuildHistorySidebarNode(snapshot.Project, snapshot.Project.RootPath, sessions, byParent, ForgeTreeRowMark.None, null, snapshot.MissingSessionDirectories);
        if (history is not null)
        {
            target.Add(history);
        }
    }

    private SidebarNode BuildProjectSidebarNode(ForgeProjectSnapshot snapshot)
    {
        var project = snapshot.Project;
        var rootSessions = snapshot.Sessions
            .Where(static session => session.ParentSessionId is null)
            .OrderByDescending(static session => session.CreatedAt)
            .ThenBy(static session => session.Id, StringComparer.Ordinal)
            .ToList();
        var byParent = snapshot.Sessions
            .Where(static session => !string.IsNullOrEmpty(session.ParentSessionId))
            .ToLookup(static session => session.ParentSessionId!, StringComparer.Ordinal);

        var groups = rootSessions
            .GroupBy(session => string.IsNullOrEmpty(session.WorktreePath) ? project.RootPath : session.WorktreePath!, PathComparer)
            .OrderByDescending(group => group.Max(static session => session.CreatedAt))
            .ToList();

        var node = new SidebarNode
        {
            Kind = SidebarNodeKind.Project,
            Key = "project:" + project.Id,
            Title = project.Name,
            FullTitle = project.Name,
            ProjectId = project.Id,
            RootPath = project.RootPath,
            LiveProject = project,
            IsRepository = snapshot.IsRepository,
            NeedsRemote = snapshot.NeedsRemote,
            HasVsCode = snapshot.HasVsCode,
            DefaultBranch = snapshot.DefaultBranch,
        };

        ForgeWorktreeSnapshot? mainMeta = null;
        if (snapshot.IsRepository)
        {
            for (var i = 0; i < snapshot.Worktrees.Count; i++)
            {
                if (snapshot.Worktrees[i].IsMainCheckout)
                {
                    mainMeta = snapshot.Worktrees[i];
                    break;
                }
            }
        }

        var usedDirectories = new HashSet<string>(PathComparer);
        if (snapshot.IsRepository)
        {
            var mainSessions = groups
                .FirstOrDefault(group => SidebarSameDirectory(group.Key, project.RootPath))
                ?.ToList();
            if (mainSessions is not null)
            {
                usedDirectories.Add(SidebarPathKey(mainSessions[0].WorktreePath ?? project.RootPath));
            }

            if (mainMeta is not null)
            {
                node.Children.Add(BuildMainCheckoutNode(project, snapshot, mainMeta, mainSessions ?? [], byParent));
            }
        }

        foreach (var group in groups)
        {
            if (snapshot.IsRepository && mainMeta is not null && SidebarSameDirectory(group.Key, project.RootPath))
            {
                continue;
            }

            var directory = group.Key;
            usedDirectories.Add(SidebarPathKey(directory));
            ForgeWorktreeSnapshot? meta = null;
            for (var i = 0; i < snapshot.Worktrees.Count; i++)
            {
                if (!snapshot.Worktrees[i].IsMainCheckout && SidebarSameDirectory(snapshot.Worktrees[i].Path, directory))
                {
                    meta = snapshot.Worktrees[i];
                    break;
                }
            }

            node.Children.Add(BuildWorktreeNode(project, snapshot, directory, group.ToList(), meta, byParent));
        }

        if (snapshot.IsRepository)
        {
            foreach (var meta in snapshot.Worktrees
                         .OrderBy(static worktree => worktree.Path, StringComparer.OrdinalIgnoreCase))
            {
                if (meta.IsMainCheckout || usedDirectories.Contains(SidebarPathKey(meta.Path)))
                {
                    continue;
                }

                usedDirectories.Add(SidebarPathKey(meta.Path));
                var title = string.IsNullOrWhiteSpace(meta.Branch) ? Path.GetFileName(meta.Path) : meta.Branch!;
                var worktree = new SidebarNode
                {
                    Kind = SidebarNodeKind.Worktree,
                    Key = "worktree:" + project.Id + "|" + meta.Path,
                    Title = title,
                    FullTitle = title,
                    ProjectId = project.Id,
                    RootPath = project.RootPath,
                    LiveProject = project,
                    Directory = meta.Path,
                    Branch = meta.Branch,
                    IsMainCheckout = false,
                    IsLinkedWorkspace = true,
                    IsRepository = true,
                    RowMark = meta.Mark,
                    PrunableReason = meta.PrunableReason,
                    HeadKind = meta.HeadKind,
                    MergeOrRebase = meta.MergeOrRebase,
                    IsSparse = meta.IsSparse,
                    IsConflicted = meta.Conflicted,
                    StaleReasonText = SidebarStaleReasonForMark(meta.Mark, meta.PrunableReason),
                    DefaultBranch = snapshot.DefaultBranch,
                    HasVsCode = snapshot.HasVsCode,
                };
                node.Children.Add(worktree);
            }
        }

        return node;
    }

    private SidebarNode BuildMainCheckoutNode(
        ProjectInfo project,
        ForgeProjectSnapshot snapshot,
        ForgeWorktreeSnapshot meta,
        IReadOnlyList<SessionInfo> sessions,
        ILookup<string, SessionInfo> byParent)
    {
        var title = meta.HeadKind == GitHeadKind.Detached ? ForgeSidebarText.MainCheckoutDetached() : meta.Branch ?? string.Empty;
        if (title.Length == 0)
        {
            title = ForgeSidebarText.MainCheckoutDetached();
        }

        var fork = ForkOf(project, sessions);
        var node = new SidebarNode
        {
            Kind = SidebarNodeKind.Worktree,
            Key = "main:" + project.Id,
            Title = title,
            FullTitle = meta.Branch ?? title,
            ProjectId = project.Id,
            RootPath = project.RootPath,
            LiveProject = project,
            Directory = project.RootPath,
            Branch = meta.Branch,
            IsMainCheckout = true,
            IsRepository = true,
            RowMark = ForgeTreeRowMark.None,
            HeadKind = meta.HeadKind,
            MergeOrRebase = meta.MergeOrRebase,
            IsConflicted = meta.Conflicted,
            DefaultBranch = snapshot.DefaultBranch,
            HasVsCode = snapshot.HasVsCode,
            ForkOfBranch = fork,
            ForkBaseSha = ForkBaseSha(project, sessions),
            ForkLabel = ForkLabelOf(fork),
            MergeBackMenuLabel = fork is { Length: > 0 } ? "并回到 " + fork + "…" : string.Empty,
            SyncMenuLabel = fork is { Length: > 0 } ? "从 " + fork + " 同步…" : string.Empty,
        };
        FillWorktreeChildren(node, project, project.RootPath, sessions, byParent, ForgeTreeRowMark.None, null, snapshot.IsRepository, snapshot.MissingSessionDirectories);
        return node;
    }

    private SidebarNode BuildWorktreeNode(
        ProjectInfo project,
        ForgeProjectSnapshot snapshot,
        string directory,
        IReadOnlyList<SessionInfo> sessions,
        ForgeWorktreeSnapshot? meta,
        ILookup<string, SessionInfo> byParent)
    {
        var branch = sessions.Count > 0 ? sessions[0].Branch : meta?.Branch;
        var title = string.IsNullOrWhiteSpace(branch) ? Path.GetFileName(directory.TrimEnd('\\', '/')) : branch!;
        if (title.Length == 0)
        {
            title = directory;
        }

        var isLinked = snapshot.IsRepository && !SidebarSameDirectory(directory, project.RootPath);
        var mark = meta?.Mark ?? ForgeTreeRowMark.None;
        var fork = mark == ForgeTreeRowMark.Recycled ? null : ForkOf(project, sessions);
        var staleReason = SidebarStaleReasonForMark(mark, meta?.PrunableReason);
        var node = new SidebarNode
        {
            Kind = SidebarNodeKind.Worktree,
            Key = "worktree:" + project.Id + "|" + directory,
            Title = title,
            FullTitle = branch ?? title,
            ProjectId = project.Id,
            RootPath = project.RootPath,
            LiveProject = project,
            Directory = directory,
            Branch = branch,
            IsMainCheckout = false,
            IsLinkedWorkspace = isLinked,
            IsRepository = snapshot.IsRepository,
            RowMark = mark,
            PrunableReason = meta?.PrunableReason,
            StaleReasonText = staleReason,
            HeadKind = meta?.HeadKind,
            MergeOrRebase = meta?.MergeOrRebase == true,
            IsSparse = meta?.IsSparse == true,
            IsConflicted = meta?.Conflicted == true,
            DefaultBranch = snapshot.DefaultBranch,
            HasVsCode = snapshot.HasVsCode,
            ForkOfBranch = fork,
            ForkBaseSha = mark == ForgeTreeRowMark.Recycled ? null : ForkBaseSha(project, sessions),
            ForkLabel = ForkLabelOf(fork),
            MergeBackMenuLabel = fork is { Length: > 0 } ? "并回到 " + fork + "…" : string.Empty,
            SyncMenuLabel = fork is { Length: > 0 } ? "从 " + fork + " 同步…" : string.Empty,
        };
        FillWorktreeChildren(node, project, directory, sessions, byParent, mark, meta?.PrunableReason, snapshot.IsRepository, snapshot.MissingSessionDirectories);
        return node;
    }

    private void FillWorktreeChildren(
        SidebarNode worktree,
        ProjectInfo project,
        string directory,
        IReadOnlyList<SessionInfo> sessions,
        ILookup<string, SessionInfo> byParent,
        ForgeTreeRowMark parentMark,
        string? prunableReason,
        bool isRepository,
        IReadOnlySet<string> missingSessionDirectories)
    {
        var ordered = sessions
            .Where(static session => session.ParentSessionId is null)
            .OrderByDescending(static session => session.CreatedAt)
            .ThenBy(static session => session.Id, StringComparer.Ordinal)
            .ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Status == SessionStatus.Active)
            {
                worktree.Children.Add(BuildSessionSidebarNode(project, ordered[i], byParent, directory, missingSessionDirectories));
            }
        }

        var history = BuildHistorySidebarNode(project, directory, ordered, byParent, parentMark, prunableReason, missingSessionDirectories);
        if (history is not null)
        {
            worktree.Children.Add(history);
        }
    }

    private SidebarNode? BuildHistorySidebarNode(
        ProjectInfo project,
        string directory,
        IReadOnlyList<SessionInfo> rootSessions,
        ILookup<string, SessionInfo> byParent,
        ForgeTreeRowMark parentMark,
        string? prunableReason,
        IReadOnlySet<string> missingSessionDirectories)
    {
        var historySessions = rootSessions
            .Where(static session => session.Status != SessionStatus.Active)
            .OrderBy(static session => session.Status == SessionStatus.Deleted ? 1 : 0)
            .ToList();
        if (historySessions.Count == 0)
        {
            return null;
        }

        var node = new SidebarNode
        {
            Kind = SidebarNodeKind.History,
            Key = "history:" + project.Id + "|" + directory,
            Title = "历史 (" + historySessions.Count.ToString(CultureInfo.InvariantCulture) + ")",
            FullTitle = "历史 (" + historySessions.Count.ToString(CultureInfo.InvariantCulture) + ")",
            StartCollapsed = true,
            ProjectId = project.Id,
            RootPath = project.RootPath,
            LiveProject = project,
            Directory = directory,
            HistoryCount = historySessions.Count,
            IsRepository = project.Kind == ProjectKind.Repository,
        };
        for (var i = 0; i < historySessions.Count; i++)
        {
            var child = BuildSessionSidebarNode(project, historySessions[i], byParent, directory, missingSessionDirectories);
            if (parentMark is ForgeTreeRowMark.Prunable or ForgeTreeRowMark.Unregistered
                && historySessions[i].Status is SessionStatus.Archived or SessionStatus.Deleted)
            {
                child = CopySessionNode(child, parentMark, prunableReason);
            }

            node.Children.Add(child);
        }

        return node;
    }

    private static SidebarNode CopySessionNode(SidebarNode source, ForgeTreeRowMark workspaceMark, string? prunableReason)
    {
        var copy = new SidebarNode
        {
            Kind = source.Kind,
            Key = source.Key,
            Title = source.Title,
            FullTitle = source.FullTitle,
            Tooltip = source.Tooltip,
            LiveSession = source.LiveSession,
            SessionId = source.SessionId,
            SessionStatus = source.SessionStatus,
            LastActiveAt = source.LastActiveAt,
            IsUnread = source.IsUnread,
            IsRunning = source.IsRunning,
            IsAutomationSession = source.IsAutomationSession,
            WorkspacePath = source.WorkspacePath,
            WorktreePath = source.WorktreePath,
            DirectoryMissing = source.DirectoryMissing,
            RowMark = source.RowMark,
            WorkspaceMark = workspaceMark,
            PrunableReason = prunableReason,
            StaleReasonText = SidebarStaleReasonForMark(workspaceMark, prunableReason),
            ProjectId = source.ProjectId,
            RootPath = source.RootPath,
            LiveProject = source.LiveProject,
            IsRepository = source.IsRepository,
            HasVsCode = source.HasVsCode,
            DefaultBranch = source.DefaultBranch,
        };
        copy.Children.AddRange(source.Children);
        return copy;
    }

    private SidebarNode BuildSessionSidebarNode(
        ProjectInfo project,
        SessionInfo session,
        ILookup<string, SessionInfo> byParent,
        string directory,
        IReadOnlySet<string> missingSessionDirectories)
    {
        var displayTitle = SidebarSessionName(session.Title) ?? session.Title;
        var key = "session:" + session.Id;
        var directoryExists = !missingSessionDirectories.Contains(session.Id);
        var rowMark = session.Status == SessionStatus.Deleted
            ? directoryExists ? ForgeTreeRowMark.Removed : ForgeTreeRowMark.DirectoryRecycled
            : ForgeTreeRowMark.None;
        var node = new SidebarNode
        {
            Kind = SidebarNodeKind.Session,
            Key = key,
            Title = displayTitle,
            FullTitle = session.Title,
            Tooltip = !string.Equals(displayTitle, session.Title, StringComparison.Ordinal) ? session.Title : null,
            LiveSession = session,
            SessionId = session.Id,
            SessionStatus = session.Status,
            LastActiveAt = session.LastActiveAt,
            IsAutomationSession = session.AutomationId is not null,
            IsUnread = IsSidebarSessionUnread(session),
            WorkspacePath = session.WorkspacePath,
            WorktreePath = session.WorktreePath,
            Directory = directory,
            RowMark = rowMark,
            DirectoryMissing = session.Status == SessionStatus.Archived
                              && session.ParentSessionId is null
                              && !directoryExists,
            ProjectId = project.Id,
            RootPath = project.RootPath,
            LiveProject = project,
        };
        var storedAgentNodes = BuildStoredAgentNodes(project, session.Id, session.Id, "root", byParent);
        var liveAgentNodes = _activeLiveSession is { } active
                             && string.Equals(active.Id, session.Id, StringComparison.Ordinal)
            ? BuildLiveAgentNodes(project, session)
            : null;
        node.Children.AddRange(liveAgentNodes is { Count: > 0 }
            ? MergeLiveAgentNodes(storedAgentNodes, liveAgentNodes)
            : storedAgentNodes);
        return node;
    }

    private void RefreshLiveSidebarTree()
    {
        _lastSidebarSnapshots = IncludeActiveSessionInSnapshots(_lastSidebarSnapshots);
        BuildSidebarTreeFromSnapshots(_lastSidebarSnapshots);
    }

    private List<SidebarNode> BuildLiveAgentNodes(ProjectInfo project, SessionInfo parentSession)
    {
        var parentSessionId = parentSession.Id;
        var agents = new List<ForgeLiveSubAgent>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var seenAgentIds = new HashSet<string>(StringComparer.Ordinal);
        var seenChildSessionIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            if (!string.Equals(sub.ParentSessionId, parentSessionId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(sub.ChildSessionId) && !seenChildSessionIds.Add(sub.ChildSessionId))
            {
                continue;
            }

            var parentAgentId = string.IsNullOrEmpty(sub.ParentAgentId) ? "root" : sub.ParentAgentId;
            if (!seenAgentIds.Add(string.Concat(parentAgentId, "\u0000", sub.AgentId)))
            {
                continue;
            }

            agents.Add(sub);
            ids.Add(sub.AgentId);
        }

        if (agents.Count == 0)
        {
            return [];
        }

        var byParent = new Dictionary<string, List<ForgeLiveSubAgent>>(StringComparer.Ordinal);
        for (var i = 0; i < agents.Count; i++)
        {
            var parent = string.IsNullOrEmpty(agents[i].ParentAgentId) ? "root" : agents[i].ParentAgentId;
            if (!byParent.TryGetValue(parent, out var siblings))
            {
                siblings = [];
                byParent[parent] = siblings;
            }

            siblings.Add(agents[i]);
        }

        var nodes = new List<SidebarNode>(agents.Count);
        var built = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < agents.Count; i++)
        {
            var sub = agents[i];
            var parent = string.IsNullOrEmpty(sub.ParentAgentId) ? "root" : sub.ParentAgentId;
            if (parent == "root" || !ids.Contains(parent))
            {
                nodes.Add(BuildLiveAgentNode(project, parentSession, sub, byParent, built));
            }
        }

        return nodes;
    }

    private static List<SidebarNode> MergeLiveAgentNodes(List<SidebarNode> stored, List<SidebarNode> live)
    {
        if (stored.Count == 0)
        {
            return live;
        }

        if (live.Count == 0)
        {
            return stored;
        }

        var result = new List<SidebarNode>(stored.Count + live.Count);
        var usedLive = new bool[live.Count];
        for (var i = 0; i < stored.Count; i++)
        {
            var storedNode = stored[i];
            var liveIndex = FindMatchingLiveAgent(live, usedLive, storedNode);
            if (liveIndex < 0)
            {
                result.Add(storedNode);
                continue;
            }

            usedLive[liveIndex] = true;
            var liveNode = live[liveIndex];
            if (storedNode.Children.Count > 0)
            {
                var mergedChildren = MergeLiveAgentNodes(storedNode.Children, liveNode.Children);
                liveNode.Children.Clear();
                liveNode.Children.AddRange(mergedChildren);
            }

            result.Add(liveNode);
        }

        for (var i = 0; i < live.Count; i++)
        {
            if (!usedLive[i])
            {
                result.Add(live[i]);
            }
        }

        return result;
    }

    private static int FindMatchingLiveAgent(List<SidebarNode> live, bool[] usedLive, SidebarNode stored)
    {
        for (var i = 0; i < live.Count; i++)
        {
            if (usedLive[i])
            {
                continue;
            }

            var candidate = live[i];
            if (!string.IsNullOrEmpty(candidate.ChildSessionId)
                && string.Equals(candidate.ChildSessionId, stored.ChildSessionId, StringComparison.Ordinal))
            {
                return i;
            }

            if (string.IsNullOrEmpty(candidate.ChildSessionId)
                && string.Equals(candidate.AgentId, stored.AgentId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static SidebarNode BuildLiveAgentNode(
        ProjectInfo project,
        SessionInfo parentSession,
        ForgeLiveSubAgent sub,
        Dictionary<string, List<ForgeLiveSubAgent>> byParent,
        HashSet<string> built)
    {
        var title = sub.DisplayName;
        if (string.IsNullOrEmpty(title))
        {
            title = Loc.Instance["subagent.title"];
        }

        var state = sub.OutcomeUnknown
            ? SidebarAgentState.Ended
            : sub.Status switch
            {
                SubAgentStatus.Queued => SidebarAgentState.Queued,
                SubAgentStatus.Running => SidebarAgentState.Running,
                SubAgentStatus.Completed => SidebarAgentState.Completed,
                SubAgentStatus.Stopped => SidebarAgentState.Stopped,
                SubAgentStatus.Failed => SidebarAgentState.Failed,
                _ => SidebarAgentState.Ended,
            };
        var node = new SidebarNode
        {
            Kind = SidebarNodeKind.SubAgent,
            Key = "agent:" + (string.IsNullOrEmpty(sub.ChildSessionId) ? sub.AgentId : sub.ChildSessionId),
            Title = title,
            FullTitle = title,
            Tooltip = null,
            LiveSubAgent = sub,
            ParentSessionId = sub.ParentSessionId,
            AgentParentId = string.IsNullOrEmpty(sub.ParentAgentId) ? "root" : sub.ParentAgentId,
            ChildSessionId = sub.ChildSessionId,
            SessionId = sub.ChildSessionId,
            AgentId = sub.AgentId,
            AgentSessionId = sub.ParentSessionId,
            WorkspacePath = parentSession.WorkspacePath,
            WorktreePath = parentSession.WorktreePath,
            AgentState = state,
            AgentStatusText = sub.OutcomeUnknown ? Loc.Instance["subagent.ended"] : SidebarAgentStatusText(state),
            IsRunning = !sub.OutcomeUnknown && sub.Status is SubAgentStatus.Queued or SubAgentStatus.Running,
            ProjectId = project.Id,
            RootPath = project.RootPath,
            LiveProject = project,
            IsRepository = project.Kind == ProjectKind.Repository,
        };
        built.Add(sub.AgentId);
        if (byParent.TryGetValue(sub.AgentId, out var children))
        {
            for (var i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (!built.Contains(child.AgentId))
                {
                    node.Children.Add(BuildLiveAgentNode(project, parentSession, child, byParent, built));
                }
            }
        }

        return node;
    }

    private static string SidebarAgentStatusText(SidebarAgentState state) => state switch
    {
        SidebarAgentState.Failed => Loc.Instance["automations.settings.status.failed"],
        SidebarAgentState.Running => Loc.Instance["automations.settings.global.running"],
        SidebarAgentState.Completed => Loc.Instance["changes.diff.viewed"],
        SidebarAgentState.Stopped => Loc.Instance["settings.mcp.row.stopped"],
        SidebarAgentState.Queued => Loc.Instance["subagent.queued"],
        _ => string.Empty,
    };

    private List<SidebarNode> BuildStoredAgentNodes(
        ProjectInfo project,
        string parentSessionId,
        string rootSessionId,
        string parentAgentId,
        ILookup<string, SessionInfo> byParent)
    {
        var children = new List<SidebarNode>();
        foreach (var child in byParent[parentSessionId])
        {
            var title = SidebarSessionNameFromTask(child.Task, child.AgentKind)
                        ?? (string.IsNullOrWhiteSpace(child.AgentKind) ? Loc.Instance["subagent.title"] : child.AgentKind);
            var node = new SidebarNode
            {
                Kind = SidebarNodeKind.SubAgent,
                Key = "agent:" + child.Id,
                Title = title,
                FullTitle = title,
                LiveSession = child,
                ParentSessionId = rootSessionId,
                ChildSessionId = child.Id,
                SessionId = child.Id,
                AgentId = child.Id,
                AgentParentId = parentAgentId,
                AgentSessionId = rootSessionId,
                WorkspacePath = child.WorkspacePath,
                WorktreePath = child.WorktreePath,
                AgentState = SidebarAgentState.Ended,
                AgentStatusText = null,
                IsRunning = IsSidebarLiveSessionRunning(child.Id),
                ProjectId = project.Id,
                RootPath = project.RootPath,
                LiveProject = project,
                IsRepository = project.Kind == ProjectKind.Repository,
            };
            var nested = BuildStoredAgentNodes(project, child.Id, rootSessionId, child.Id, byParent);
            node.Children.AddRange(nested);
            children.Add(node);
        }

        return children;
    }

    private static string? ForkOf(ProjectInfo project, IEnumerable<SessionInfo> sessions)
    {
        SessionInfo? best = null;
        foreach (var session in sessions)
        {
            if (session.ParentSessionId is null
                && !string.IsNullOrEmpty(session.ForkOfBranch)
                && (best is null || session.CreatedAt > best.CreatedAt))
            {
                best = session;
            }
        }

        return best?.ForkOfBranch;
    }

    private static string? ForkBaseSha(ProjectInfo project, IEnumerable<SessionInfo> sessions)
    {
        SessionInfo? best = null;
        foreach (var session in sessions)
        {
            if (session.ParentSessionId is null
                && !string.IsNullOrEmpty(session.ForkOfBranch)
                && (best is null || session.CreatedAt > best.CreatedAt))
            {
                best = session;
            }
        }

        return best?.ForkBaseSha;
    }

    private static string ForkLabelOf(string? fork) =>
        string.IsNullOrEmpty(fork) ? string.Empty : "⑂ 分叉自 " + fork;

    private void FinishSidebarTreeRebuild()
    {
        _sidebarNodesByKey.Clear();
        CollectSidebarKeys(_sidebarProjectRoots, 0);
        CollectSidebarKeys(_sidebarGeneralRoots, 1);

        if (_sidebarExpanded.Count > 0)
        {
            List<string>? stale = null;
            foreach (var key in _sidebarExpanded.Keys)
            {
                if (!_sidebarNodesByKey.ContainsKey(key))
                {
                    (stale ??= []).Add(key);
                }
            }

            if (stale is not null)
            {
                for (var i = 0; i < stale.Count; i++)
                {
                    _sidebarExpanded.Remove(stale[i]);
                }
            }
        }

        if (_sidebarContextRowKey is { } contextKey && !_sidebarNodesByKey.ContainsKey(contextKey))
        {
            _sidebarContextRowKey = null;
        }

        if (_sidebarPlusMenuRowKey is { } plusKey && !_sidebarNodesByKey.ContainsKey(plusKey))
        {
            _sidebarPlusMenuRowKey = null;
        }

        if (_sidebarProjectSelectedKey is { } selectedProjectKey && !_sidebarNodesByKey.ContainsKey(selectedProjectKey))
        {
            _sidebarProjectSelectedKey = null;
        }

        if (_sidebarGeneralSelectedKey is { } selectedGeneralKey && !_sidebarNodesByKey.ContainsKey(selectedGeneralKey))
        {
            _sidebarGeneralSelectedKey = null;
        }

        RebuildSidebarRows();
        SyncSidebarSelectionToActiveSessionIfChanged();
    }

    private void CollectSidebarKeys(IReadOnlyList<SidebarNode> roots, int panelIndex)
    {
        for (var i = 0; i < roots.Count; i++)
        {
            var node = roots[i];
            node.PanelIndex = panelIndex;
            node.ToggleId = node.Key + "_toggle";
            node.PairRemoteId = "sidebar_pair_remote_" + node.Key;
            node.PlusId = "sidebar_plus_" + node.Key;
            var keyPath = node.Kind switch
            {
                SidebarNodeKind.Project => node.RootPath,
                SidebarNodeKind.Session or SidebarNodeKind.SubAgent =>
                    node.LiveSession is { } live
                        ? live.WorktreePath is { Length: > 0 } worktreePath ? worktreePath : live.WorkspacePath
                        : node.WorktreePath is { Length: > 0 } nodeWorktree ? nodeWorktree : node.WorkspacePath,
                _ => node.Directory,
            };
            node.DirectoryKey = SidebarPathKey(keyPath);
            _sidebarNodesByKey[node.Key] = node;
            if (node.Children.Count > 0)
            {
                CollectSidebarKeys(node.Children, panelIndex);
            }
        }
    }

    private void RebuildSidebarRows()
    {
        _sidebarProjectRows.Clear();
        _sidebarGeneralRows.Clear();
        for (var i = 0; i < _sidebarProjectRoots.Count; i++)
        {
            AppendSidebarRows(_sidebarProjectRoots[i], _sidebarProjectRows, 0, SidebarConnector.None);
        }

        for (var i = 0; i < _sidebarGeneralRoots.Count; i++)
        {
            AppendSidebarRows(_sidebarGeneralRoots[i], _sidebarGeneralRows, 0, SidebarConnector.None);
        }
    }

    private void AppendSidebarRows(SidebarNode node, List<SidebarNode> target, int depth, SidebarConnector connector)
    {
        node.Depth = depth;
        node.Connector = connector;
        target.Add(node);
        if (node.Children.Count == 0 || !IsSidebarNodeExpanded(node))
        {
            if (node.Kind == SidebarNodeKind.Session)
            {
                node.Connector = SidebarConnector.None;
            }

            return;
        }

        if (node.Kind == SidebarNodeKind.Session)
        {
            node.Connector = SidebarConnector.ParentStem;
        }

        for (var i = 0; i < node.Children.Count; i++)
        {
            var child = node.Children[i];
            var childConnector = SidebarConnector.None;
            if (node.Kind == SidebarNodeKind.Session && child.Kind == SidebarNodeKind.SubAgent)
            {
                var hasLater = false;
                for (var j = i + 1; j < node.Children.Count; j++)
                {
                    if (node.Children[j].Kind == SidebarNodeKind.SubAgent)
                    {
                        hasLater = true;
                        break;
                    }
                }

                childConnector = hasLater ? SidebarConnector.ChildContinue : SidebarConnector.ChildLast;
            }

            AppendSidebarRows(child, target, depth + 1, childConnector);
        }
    }

    private static string? SidebarSessionName(string? raw, string? agentKind = null)
    {
        var text = FoldSidebarTitle(raw);
        if (text is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(agentKind))
        {
            return text.Length <= 24 ? text : CutSidebarTitle(text, 24);
        }

        var kind = FoldSidebarTitle(agentKind);
        if (kind is null)
        {
            return text.Length <= 24 ? text : CutSidebarTitle(text, 24);
        }

        var suffix = " · " + kind;
        var budget = 24 - suffix.Length;
        if (budget < 1)
        {
            return CutSidebarTitle(text + suffix, 24);
        }

        return (text.Length <= budget ? text : CutSidebarTitle(text, budget)) + suffix;
    }

    internal static string? SidebarSessionNameFromTask(string? task, string? agentKind)
    {
        var words = DeriveSidebarWords(task);
        return words is null ? null : SidebarSessionName(words, agentKind);
    }

    private static readonly char[] SidebarTitleEdges =
        [' ', '\t', '.', ',', ':', ';', '!', '?', '(', ')', '[', ']', '"', '\'', '`', '，', '。', '、', '：', '；', '！', '？', '（', '）', '「', '」', '“', '”'];

    private static readonly char[] SidebarTitleSentenceBreaks =
        ['，', '。', '、', '：', '；', '！', '？', '（', '）', '「', '」', '“', '”', ',', ';', '!', '?', '(', ')', '[', ']', '"'];

    private static readonly char[] SidebarTitleCutBreaks =
        ['，', '。', '、', '；', '！', '？', ',', ';', '!', '?'];

    private static readonly SearchValues<char> SidebarTitleCutBreakSet = SearchValues.Create(SidebarTitleCutBreaks);

    private static string? FoldSidebarTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var text = string.Join(' ', parts).Trim(SidebarTitleEdges);
        if (text.Length == 0)
        {
            return null;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsLetterOrDigit(text[i]))
            {
                return text;
            }
        }

        return null;
    }

    private static string CutSidebarTitle(string title, int maxLength)
    {
        var probe = title[..SafeSidebarPrefix(title, maxLength + 1)];
        var clause = probe.AsSpan().IndexOfAny(SidebarTitleCutBreakSet);
        if (clause > 1)
        {
            var trimmed = probe[..clause].TrimEnd(SidebarTitleEdges);
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        var boundary = probe.LastIndexOf(' ');
        var hard = title[..SafeSidebarPrefix(title, maxLength)];
        var result = (boundary > 0 ? probe[..boundary] : hard).TrimEnd(SidebarTitleEdges);
        return result.Length == 0 ? hard.TrimEnd(SidebarTitleEdges) : result;
    }

    private static int SafeSidebarPrefix(string text, int limit)
    {
        if (limit >= text.Length)
        {
            return text.Length;
        }

        if (limit <= 0)
        {
            return 0;
        }

        return char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
    }

    private static string? DeriveSidebarWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string? line = null;
        foreach (var raw in text.Split('\n'))
        {
            var candidate = raw.TrimStart(' ', '\t', '-', '*', '>', '#', '\r').Trim();
            if (candidate.StartsWith("```", StringComparison.Ordinal))
            {
                continue;
            }

            var readable = false;
            for (var i = 0; i < candidate.Length; i++)
            {
                if (char.IsLetterOrDigit(candidate[i]))
                {
                    readable = true;
                    break;
                }
            }

            if (readable)
            {
                line = candidate;
                break;
            }
        }

        if (line is null)
        {
            return null;
        }

        var kept = new List<string>();
        foreach (var word in line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var part in word.Split(SidebarTitleSentenceBreaks, StringSplitOptions.RemoveEmptyEntries))
            {
                if (IsSidebarReference(part) || !SidebarKeepsMeaning(part))
                {
                    continue;
                }

                var trimmed = part.Trim(SidebarTitleEdges);
                if (trimmed.Length > 0)
                {
                    kept.Add(trimmed);
                }
            }
        }

        return kept.Count == 0 ? null : string.Join(' ', kept);
    }

    private static bool IsSidebarReference(string word) =>
        word.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
        || word.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
        || word.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
        || word.Contains("://", StringComparison.Ordinal)
        || word.Contains('/') || word.Contains('\\') || word.Contains('`')
        || word.StartsWith('@') || word.StartsWith('#');

    private static bool SidebarKeepsMeaning(string word)
    {
        var dot = word.LastIndexOf('.');
        if (dot > 0 && word.Length - dot is > 1 and <= 6)
        {
            var allLetters = true;
            for (var i = dot + 1; i < word.Length; i++)
            {
                if (!char.IsLetter(word[i]))
                {
                    allLetters = false;
                    break;
                }
            }

            if (allLetters)
            {
                return false;
            }
        }

        for (var i = 0; i < word.Length; i++)
        {
            if (char.IsLetter(word[i]))
            {
                return true;
            }
        }

        return false;
    }
}

internal sealed class ForgeSidebarDrawerControlState : ControlState
{
    protected override void OnPressOutside() => Send();
}
