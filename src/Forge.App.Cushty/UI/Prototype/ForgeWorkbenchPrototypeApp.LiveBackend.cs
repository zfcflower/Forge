using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CushtyUI;
using Forge.Abstractions;
using Forge.App.Cushty.Backend;
using Forge.App.Cushty.Models;
using Forge.Core.Agents;
using Forge.UI.Cushty;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.Cushty.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp : IDisposable
{
    private readonly ForgeBackendService? _backend;
    private readonly List<ForgeConfiguredModel> _configuredModels = [];
    private readonly Lock _configuredModelsLock = new();
    private readonly List<ProjectInfo> _liveProjects = [];
    private readonly List<SessionInfo> _liveSessions = [];
    private readonly List<TodoItem> _liveTodos = [];
    private readonly List<string> _terminalOutputLines = [];
    private readonly TextEditor _terminalInputEditor = new() { Multiline = false };

    private ForgeComposerOption[] _activeModelOptions = [];
    private readonly List<ChangedFileEntry> _activeChangedFiles = [];
    private SessionInfo? _activeLiveSession;
    private string _activeGitBranch = "main";
    private bool _gitHasRepository;
    private bool _gitHasRemote;
    private bool _gitHasUpstream;
    private bool _gitIsDetached;
    private int _gitAheadCount;
    private int _gitBehindCount;
    private string _gitDefaultBranch = "main";
    private string _gitUpstreamText = string.Empty;
    private string _gitHeadShort = string.Empty;
    private GhPullRequest? _gitPullRequest;
    private bool _gitLabAvailable;
    private CancellationTokenSource? _gitShipReadCts;
    private long _gitShipStateGeneration;
    private bool _backendLoaded;
    private Task? _liveBackendLoadTask;
    private bool _terminalStarted;
    private long _sessionLoadGeneration;
    private long _gitRefreshGeneration;

    private sealed record ChangedFileEntry(
        string Id,
        string Path,
        string Added,
        string Removed,
        string Code,
        bool Untracked,
        bool IsStaged,
        bool IsUnstaged = true,
        int AddedLines = 0,
        int RemovedLines = 0,
        bool IsBinary = false,
        string? OriginalPath = null,
        string Fingerprint = "",
        bool IsNewFile = false);

    internal bool IsBackendLoadedForTest => _backendLoaded;
    internal Task WaitForInitialBackendLoadAsync() => _liveBackendLoadTask ?? Task.CompletedTask;
    internal int LiveSessionCountForTest => _liveSessions.Count;
    internal int ActiveChangedFileCountForTest => _activeChangedFiles.Count;
    internal int ConfiguredModelCountForTest => _configuredModels.Count;
    internal int ReadyModelCountForTest => _configuredModels.Count(m => m.IsConfigured);

    internal bool IsGitShipStateReadInFlightForTest => Volatile.Read(ref _gitShipReadCts) is not null;

    private void InitializeLiveBackend()
    {
        if (_backend is null)
        {
            return;
        }

        _liveSessionLoading = true;
        _backend.TodoChanged += OnBackendTodoChanged;
        _backend.ReviewsChanged += OnBackendReviewChanged;
        _backend.PlanReviewPendingChanged += OnBackendPlanReviewPendingChanged;
        _backend.ReviewCompleted += OnBackendReviewCompleted;
        LoadPersistedThemePreference();
        _backend.SessionOwnedEvents = (sid, ev) => EnqueueAgentEvent(ev, null, sid, 0, sessionOwned: true);
        // The window is where a receipt becomes the session's next task: Core hands every background result, sub-agent
        // report and message_session delivery to it instead of only writing it down.
        _backend.SessionMessagesEndpoint = this;
        var providerResult = _backend.LoadProviders();
        lock (_configuredModelsLock)
        {
            _configuredModels.Clear();
            _configuredModels.AddRange(providerResult.Models);
        }

        if (_configuredModels.Count > 0)
        {
            var opts = new ForgeComposerOption[_configuredModels.Count];
            for (var i = 0; i < _configuredModels.Count; i++)
            {
                var m = _configuredModels[i];
                var badge = m.IsConfigured ? m.ProviderLabel : m.ProviderLabel + " · 未配置Key";
                opts[i] = new ForgeComposerOption(m.ProviderId + ":" + m.ModelId, m.DisplayName, badge);
            }

            _activeModelOptions = opts;
            _selectedModelIndex = Math.Clamp(providerResult.DefaultModelIndex, 0, opts.Length - 1);
        }

        OnComposerProvidersLoaded(providerResult.DefaultModelIndex);
        _statusMessage = "正在加载 FORGE 数据库与工作区…";

        _liveBackendLoadTask = Task.Run(async () =>
        {
            try
            {
                var snapshots = await _backend.LoadProjectsAndSessionsAsync().ConfigureAwait(false);
                ProjectInfo? activeProject = snapshots.Count > 0 ? snapshots[0].Project : null;
                SessionInfo? activeSession = null;
                for (var i = 0; i < snapshots.Count; i++)
                {
                    if (snapshots[i].Sessions.Count > 0)
                    {
                        activeProject = snapshots[i].Project;
                        activeSession = snapshots[i].Sessions[0];
                        break;
                    }
                }

                if (activeSession is null && activeProject is not null)
                {
                    activeSession = await _backend.CreateSessionAsync(activeProject, "默认会话").ConfigureAwait(false);
                    snapshots = await _backend.LoadProjectsAndSessionsAsync().ConfigureAwait(false);
                }

                ForgeSessionPageLoad? pageLoad = activeSession is not null
                    ? await _backend.LoadSessionPageAsync(activeSession.Id, long.MaxValue, 100, null).ConfigureAwait(false)
                    : null;
                IReadOnlyList<TodoItem> initialTodos = activeSession is not null
                    ? await _backend.LoadTodosAsync(activeSession.Id).ConfigureAwait(false)
                    : [];
                IReadOnlyList<TodoGroup> initialTodoGroups = activeSession is not null
                    ? await _backend.LoadTodoGroupsAsync(activeSession.Id).ConfigureAwait(false)
                    : [];
                var workspaceDir = activeSession?.WorkspacePath ?? activeProject?.RootPath ?? _backend.Paths.WorkspaceDirectory;
                var gitSnapshot = await _backend.LoadGitChangesAsync(workspaceDir).ConfigureAwait(false);
                var mappedRows = pageLoad is null
                    ? []
                    : ForgeTranscriptMapper.MapMessages(
                        pageLoad.Page.Messages,
                        pageLoad.Compactions,
                        pageLoad.LatestCompletedCompactionSeq,
                        pageLoad.Metrics,
                        turnsBefore: pageLoad.Page.TurnsBefore,
                        resolveCost: ResolveTurnCostText);
                var initialUsage = pageLoad is null
                    ? default
                    : ForgeTranscriptMapper.AggregateSessionUsage(pageLoad.Page.Messages, pageLoad.Metrics);
                var usageSeed = activeSession is not null && pageLoad is not null
                    ? await _backend.LoadSessionUsageSeedAsync(
                        activeSession.Id,
                        pageLoad.Page.Messages,
                        pageLoad.Metrics,
                        pageLoad.Compactions).ConfigureAwait(false)
                    : null;
                var backgroundJobs = activeSession is not null
                    ? _backend.LoadBackgroundJobSnapshots(activeSession.Id)
                    : [];

                EnqueueUiUpdate(() =>
                {
                    ApplyLoadedWorkspace(snapshots, activeSession, mappedRows, initialUsage, initialTodos, initialTodoGroups, gitSnapshot, providerResult.StatusSummary);
                    StartGitShipStateRead(
                        _activeLiveSession?.Id,
                        _activeLiveSession?.WorkspacePath ?? workspaceDir,
                        _activeLiveSession is { Status: not SessionStatus.Active });
                    if (activeSession is not null)
                    {
                        ApplyLiveBackgroundJobSnapshots(activeSession.Id, backgroundJobs);
                    }
                    if (pageLoad is not null && activeSession is not null)
                    {
                        _liveOldestSeq = pageLoad.Page.Messages.Count > 0 ? pageLoad.Page.Messages[0].Seq : 0;
                        _liveHistoryPagesLoaded = 1;
                        _liveTurnsBefore = pageLoad.Page.TurnsBefore;
                        _liveHasOlderMessages = pageLoad.Page.HasMore && _liveHistoryPagesLoaded < LiveHistoryPageLimit;
                        _liveSessionMetrics = _liveHasOlderMessages ? pageLoad.Metrics : null;
                        _liveOlderLoadFailed = false;
                        _liveLoadedSessionId = activeSession.Id;
                    }

                    RestoreComposerSelectionForSession(activeSession, pageLoad?.Metrics);
                    if (usageSeed is not null)
                    {
                        ApplySessionUsageSeed(usageSeed, GetActiveModelContextWindow());
                    }

                    RefreshOrchestrationAndResources(workspaceDir);
                    OnComposerSessionChanged();
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    _backendLoaded = true;
                    _liveSessionLoading = false;
                    _sidebarProjectStatus = ForgeSidebarText.ProjectTreeFailed(ex.Message);
                    _statusMessage = "加载 FORGE 后端失败：" + ex.Message;
                });
            }
        });
    }

    private void ApplyLoadedWorkspace(
        IReadOnlyList<ForgeProjectSnapshot> snapshots,
        SessionInfo? activeSession,
        List<ForgeTranscriptItem> mappedRows,
        ForgeSessionUsageTotals historicalUsage,
        IReadOnlyList<TodoItem> todos,
        IReadOnlyList<TodoGroup> todoGroups,
        ForgeGitChangeSnapshot gitSnapshot,
        string providerSummary)
    {
        _sidebarProjectStatus = string.Empty;
        _sidebarGeneralStatus = string.Empty;
        RebuildLiveProjectAndSessionLists(snapshots, activeSession);
        var rootDir = _activeLiveSession?.WorkspacePath ?? (_liveProjects.Count > 0 ? _liveProjects[0].RootPath : _backend?.Paths.WorkspaceDirectory);
        if (!string.IsNullOrWhiteSpace(rootDir))
        {
            InitializeChangedScopeForWorkspace(rootDir);
            LoadLiveWorkspaceFileTreeRoot(rootDir, loadArtifacts: false);
        }

        if (_activeLiveSession is not null)
        {
            EnsureSessionTab(_activeLiveSession, activate: true);
            FollowHomeProject(_activeLiveSession.ProjectId);
            UpdatePrimaryTabTitle(string.IsNullOrWhiteSpace(_activeLiveSession.Title) ? "当前会话" : _activeLiveSession.Title);
        }

        ApplyTranscriptRows(mappedRows, _activeLiveSession);
        if (!string.IsNullOrWhiteSpace(rootDir))
        {
            LoadLiveArtifactsTree(rootDir);
        }

        ApplyHistoricalSessionUsage(historicalUsage, GetActiveModelContextWindow());
        ApplyLiveTodos(todos, todoGroups);
        ApplyGitSnapshot(gitSnapshot);
        LoadLiveReviewMarks();
        InitializeReviewContext();
        LoadLiveSpecTreeForActiveSession();
        _backendLoaded = true;
        _liveSessionLoading = false;
        _statusMessage = $"已连接 forge.db（{_liveSessions.Count} 个项目会话 · {_regularChats.Count} 个常规对话 · {_activeGitBranch}）· {providerSummary}";
        RefreshTelemetryText();
    }

    private int GetActiveModelContextWindow() =>
        _selectedModelIndex >= 0 && _selectedModelIndex < _configuredModels.Count
            ? _configuredModels[_selectedModelIndex].ContextWindowTokens
            : 200_000;

    private void ApplyTranscriptRows(List<ForgeTranscriptItem> rows, SessionInfo? session)
    {
        AdoptLiveBackgroundJobsForSession(session?.Id);
        ClearLiveSessionTranscriptState();
        ApplyTranscriptRowsClean(rows, session);
    }

    private bool GitSnapshotMatches(ForgeGitChangeSnapshot snapshot)
    {
        var branch = string.IsNullOrWhiteSpace(snapshot.Branch) ? "main" : snapshot.Branch;
        var defaultBranch = string.IsNullOrWhiteSpace(snapshot.DefaultBranch) ? "main" : snapshot.DefaultBranch;
        if (!string.Equals(snapshot.Error ?? string.Empty, _gitSnapshotError ?? string.Empty, StringComparison.Ordinal)
            || !string.Equals(branch, _activeGitBranch, StringComparison.Ordinal)
            || snapshot.HasRepository != _gitHasRepository
            || snapshot.HasRemote != _gitHasRemote
            || snapshot.HasUpstream != _gitHasUpstream
            || snapshot.IsDetached != _gitIsDetached
            || snapshot.Ahead != _gitAheadCount
            || snapshot.Behind != _gitBehindCount
            || !string.Equals(defaultBranch, _gitDefaultBranch, StringComparison.Ordinal)
            || !string.Equals(snapshot.Upstream ?? string.Empty, _gitUpstreamText, StringComparison.Ordinal)
            || !string.Equals(snapshot.HeadShort ?? string.Empty, _gitHeadShort, StringComparison.Ordinal)
            || snapshot.Operation != _gitOperation
            || !string.Equals(snapshot.FromRef ?? string.Empty, _uncommittedFromRef ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        var conflicts = snapshot.ConflictedPaths;
        var conflictCount = conflicts?.Count ?? 0;
        if (conflictCount != _gitConflictedPaths.Count)
        {
            return false;
        }

        for (var i = 0; i < conflictCount; i++)
        {
            if (!string.Equals(NormalizeRelativePath(conflicts![i]), _gitConflictedPaths[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        var changes = snapshot.Changes;
        if (changes.Count != _uncommittedChangedFiles.Count)
        {
            return false;
        }

        for (var i = 0; i < changes.Count; i++)
        {
            var e = changes[i];
            var existing = _uncommittedChangedFiles[i];
            if (!string.Equals(existing.Path, NormalizeRelativePath(e.Path), StringComparison.Ordinal)
                || existing.Code != e.StatusCode
                || existing.IsStaged != e.IsStaged
                || existing.IsUnstaged != e.IsUnstaged
                || existing.Untracked != e.IsUntracked
                || existing.IsBinary != e.IsBinary
                || existing.AddedLines != e.Added
                || existing.RemovedLines != e.Removed
                || !string.Equals(existing.Fingerprint, e.Fingerprint, StringComparison.Ordinal)
                || existing.IsNewFile != e.IsNewFile
                || !string.Equals(
                    existing.OriginalPath ?? string.Empty,
                    e.OriginalPath is { Length: > 0 } original ? NormalizeRelativePath(original) : string.Empty,
                    StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void ApplyGitSnapshot(ForgeGitChangeSnapshot snapshot)
    {
        if (GitSnapshotMatches(snapshot))
        {
            return;
        }

        _gitSnapshotError = string.IsNullOrEmpty(snapshot.Error) ? null : snapshot.Error;
        _activeGitBranch = string.IsNullOrWhiteSpace(snapshot.Branch) ? "main" : snapshot.Branch;
        _gitHasRepository = snapshot.HasRepository;
        _gitHasRemote = snapshot.HasRemote;
        _gitHasUpstream = snapshot.HasUpstream;
        _gitIsDetached = snapshot.IsDetached;
        _gitAheadCount = snapshot.Ahead;
        _gitBehindCount = snapshot.Behind;
        _gitDefaultBranch = string.IsNullOrWhiteSpace(snapshot.DefaultBranch) ? "main" : snapshot.DefaultBranch;
        _gitUpstreamText = snapshot.Upstream ?? string.Empty;
        _gitHeadShort = snapshot.HeadShort ?? string.Empty;

        DescribeGitOperation(snapshot.Operation);
        _gitConflictedPaths.Clear();
        if (snapshot.ConflictedPaths is { } conflicts)
        {
            for (var i = 0; i < conflicts.Count; i++)
            {
                _gitConflictedPaths.Add(NormalizeRelativePath(conflicts[i]));
            }
        }

        var previousSelection = SelectedChangedPath();
        _uncommittedChangedFiles.Clear();
        var changes = snapshot.Changes;
        for (var i = 0; i < changes.Count; i++)
        {
            var e = changes[i];
            _uncommittedChangedFiles.Add(new ChangedFileEntry(
                "git_" + i.ToString(CultureInfo.InvariantCulture),
                NormalizeRelativePath(e.Path),
                e.IsBinary ? string.Empty : FormatChangeCount('+', e.Added),
                e.IsBinary ? string.Empty : FormatChangeCount('−', e.Removed),
                e.StatusCode,
                e.IsUntracked,
                e.IsStaged,
                e.IsUnstaged,
                e.Added,
                e.Removed,
                e.IsBinary,
                e.OriginalPath is { Length: > 0 } original ? NormalizeRelativePath(original) : null,
                e.Fingerprint,
                e.IsNewFile));
        }

        _uncommittedFromRef = snapshot.FromRef;

        RebuildGitStatusMaps();
        ApplyFileTreeGitStatus();

        if (_changedScopeMode == ChangedScopeMode.Uncommitted || !_changedScopeChosen)
        {
            _activeChangedFiles.Clear();
            _activeChangedFiles.AddRange(_uncommittedChangedFiles);
            _scopeFromRef = snapshot.FromRef;
            _scopeToRef = null;
            _scopeIncludeUntracked = true;
            _scopeIsWorkingTree = true;
            RestoreSelectedChangedPath(previousSelection);
        }

        if (!_changedScopeChosen)
        {
            if (_uncommittedChangedFiles.Count > 0)
            {
                if (_changedScopeMode != ChangedScopeMode.Uncommitted)
                {
                    _changedScopeMode = ChangedScopeMode.Uncommitted;
                    _changedScopeLoadGeneration++;
                    _changedScopeLoading = false;
                    RefreshChangedScopeLabels();
                }
            }
            else if (_changedScopeMode == ChangedScopeMode.Uncommitted
                && _gitHasRepository
                && _compareBranchRef.Length > 0)
            {
                _changedScopeMode = ChangedScopeMode.AllChanges;
                RefreshChangedScopeLabels();
                StartLoadCommittedScope();
            }
        }

        PruneChangedPicks();
        RecomputeChangedStatsSummary();
        RefreshGitTextCaches();

        _changedTreeDirty = true;
        if (_changedScopeMode == ChangedScopeMode.Uncommitted || !_changedScopeChosen)
        {
            ReloadChangesDocumentForScopeIfOpen();
        }
    }

    private void RecomputeChangedStatsSummary()
    {
        if (_activeChangedFiles.Count == 0)
        {
            _changedStatsSummary = "工作区干净";
            return;
        }

        var staged = 0;
        var unstaged = 0;
        for (var i = 0; i < _activeChangedFiles.Count; i++)
        {
            if (_activeChangedFiles[i].IsStaged) staged++;
            if (_activeChangedFiles[i].IsUnstaged || _activeChangedFiles[i].Untracked) unstaged++;
        }

        _changedStatsSummary = $"已暂存 {staged} · 未暂存 {unstaged}";
    }

    private void RefreshLiveGitSnapshot(bool readShipState = true)
    {
        if (_backend is null)
        {
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        if (readShipState)
        {
            StartGitShipStateRead(_activeLiveSession?.Id, workspaceDir, _activeLiveSessionReadOnly);
        }

        var gen = Interlocked.Increment(ref _gitRefreshGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                var git = await _backend.LoadGitChangesAsync(workspaceDir).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (gen != Interlocked.Read(ref _gitRefreshGeneration))
                    {
                        return;
                    }

                    ApplyGitSnapshot(git);
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _statusMessage = "刷新 Git 状态失败：" + ex.Message);
            }
        });
    }

    private void StartGitShipStateRead(string? sessionId, string workspaceDir, bool readOnly)
    {
        if (_backend is null)
        {
            return;
        }

        var expectedGeneration = Interlocked.Increment(ref _gitShipStateGeneration);
        var previousPullRequest = _gitPullRequest;
        var previousGlabAvailable = _gitLabAvailable;
        var cts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _gitShipReadCts, cts);
        previousCts?.Cancel();
        var ct = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var state = await ReadGitShipStateAsync(workspaceDir, readOnly, ct).ConfigureAwait(false);
                if (expectedGeneration != Interlocked.Read(ref _gitShipStateGeneration)
                    || (Equals(previousPullRequest, state.PullRequest) && previousGlabAvailable == state.GlabAvailable))
                {
                    return;
                }

                EnqueueUiUpdate(() =>
                {
                    if (expectedGeneration != Interlocked.Read(ref _gitShipStateGeneration)
                        || !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    ApplyGitShipState(state.PullRequest, state.GlabAvailable);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Forge.Logging.ForgeLog.Warn("ship", $"could not refresh the pull-request status: {ex.Message}");
            }
            finally
            {
                Interlocked.CompareExchange(ref _gitShipReadCts, null, cts);
                cts.Dispose();
            }
        });
    }

    private async Task<(GhPullRequest? PullRequest, bool GlabAvailable)> ReadGitShipStateAsync(
        string workspaceDir,
        bool readOnly,
        CancellationToken ct)
    {
        if (_backend is null || readOnly || string.IsNullOrWhiteSpace(workspaceDir))
        {
            return (null, false);
        }

        var pullRequestTask = _backend.ReadPullRequestAsync(workspaceDir, ct);
        var glabTask = _backend.IsGlabAvailableAsync(workspaceDir, ct);
        await Task.WhenAll(pullRequestTask, glabTask).ConfigureAwait(false);
        return (pullRequestTask.Result, glabTask.Result);
    }

    private void ApplyGitShipState(GhPullRequest? pullRequest, bool glabAvailable)
    {
        if (Equals(_gitPullRequest, pullRequest) && _gitLabAvailable == glabAvailable)
        {
            return;
        }

        _gitPullRequest = pullRequest;
        _gitLabAvailable = glabAvailable;
    }

    private void ResetGitShipState()
    {
        Interlocked.Increment(ref _gitShipStateGeneration);
        var previous = Interlocked.Exchange(ref _gitShipReadCts, null);
        previous?.Cancel();
        _gitPullRequest = null;
        _gitLabAvailable = false;
    }

    private void LoadLiveSession(int index)
    {
        if (_backend is null || index < 0 || index >= _liveSessions.Count)
        {
            return;
        }

        LoadLiveSessionCore(_liveSessions[index]);
    }

    private void LoadLiveRegularSession(int index)
    {
        if (_backend is null || index < 0 || index >= _regularChats.Count || _regularChats[index].LiveSession is not { } session)
        {
            return;
        }

        LoadLiveSessionCore(session);
    }

    private void ActivateSessionUi(SessionInfo session)
    {
        var previousSessionId = _activeLiveSession?.Id;
        if (!string.IsNullOrEmpty(previousSessionId) &&
            !string.Equals(previousSessionId, session.Id, StringComparison.Ordinal))
        {
            if (!_liveSessionLoading)
            {
                CaptureActiveSessionUiState(previousSessionId);
            }

            ClearLiveSessionTranscriptState();
            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            _pendingRevert = null;
            _contextMenuRowIndex = -1;
        }

        _activeLiveSession = session;
        FollowHomeProject(session.ProjectId);
        InitializeComposerForSessionSwitch();
    }

    private void LoadLiveSessionCore(SessionInfo session, Action? afterLoaded = null, Action? afterLoadFailed = null)
    {
        if (_backend is null)
        {
            return;
        }

        AdoptBottomGroupWishForSession(session.Id);
        ActivateSessionUi(session);
        AdoptLiveBackgroundJobsForSession(session.Id);
        ResetTodoPanelForSession();
        var loadGen = Interlocked.Increment(ref _sessionLoadGeneration);
        var readOnly = _activeLiveSessionReadOnly;
        Interlocked.Increment(ref _gitRefreshGeneration);
        ResetGitShipState();
        UpdatePrimaryTabTitle(string.IsNullOrWhiteSpace(session.Title) ? "当前会话" : session.Title);
        InitializeChangedScopeForWorkspace(session.WorkspacePath);
        LoadLiveWorkspaceFileTreeRoot(session.WorkspacePath, loadArtifacts: false);
        LoadLiveArtifactsTree(session.WorkspacePath);
        LoadLiveReviewMarks();
        InitializeReviewContext();
        LoadLiveSpecTreeForActiveSession();

        if (_sessionUiStates.ContainsKey(session.Id))
        {
            OnComposerSessionChanged();
            TryRestoreSessionUiState(session);
            _ = Task.Run(async () =>
            {
                try
                {
                    var todos = await _backend.LoadTodosAsync(session.Id).ConfigureAwait(false);
                    var todoGroups = await _backend.LoadTodoGroupsAsync(session.Id).ConfigureAwait(false);
                    var git = await _backend.LoadGitChangesAsync(session.WorkspacePath).ConfigureAwait(false);
                    var backgroundJobs = _backend.LoadBackgroundJobSnapshots(session.Id);
                    EnqueueUiUpdate(() =>
                    {
                        if (loadGen != Interlocked.Read(ref _sessionLoadGeneration) || _activeLiveSession?.Id != session.Id)
                        {
                            afterLoadFailed?.Invoke();
                            return;
                        }

                        ApplyLiveBackgroundJobSnapshots(session.Id, backgroundJobs);
                        LoadLiveArtifactsTree(session.WorkspacePath);
                        ApplyLiveTodos(todos, todoGroups);
                        ApplyGitSnapshot(git);
                        StartGitShipStateRead(session.Id, session.WorkspacePath, readOnly);
                        RefreshTelemetryText();
                        afterLoaded?.Invoke();
                    });
                }
                catch (Exception ex)
                {
                    EnqueueUiUpdate(() =>
                    {
                        if (loadGen == Interlocked.Read(ref _sessionLoadGeneration) && _activeLiveSession?.Id == session.Id)
                        {
                            _statusMessage = "刷新会话状态失败：" + ex.Message;
                            afterLoaded?.Invoke();
                        }
                    });
                }
            });
            return;
        }

        _liveSessionLoading = true;
        ApplyTranscriptRows([], session);

        _ = Task.Run(async () =>
        {
            try
            {
                var pageLoad = await _backend.LoadSessionPageAsync(session.Id, long.MaxValue, 100, null).ConfigureAwait(false);
                var todos = await _backend.LoadTodosAsync(session.Id).ConfigureAwait(false);
                var todoGroups = await _backend.LoadTodoGroupsAsync(session.Id).ConfigureAwait(false);
                var git = await _backend.LoadGitChangesAsync(session.WorkspacePath).ConfigureAwait(false);
                var mapped = ForgeTranscriptMapper.MapMessages(
                    pageLoad.Page.Messages,
                    pageLoad.Compactions,
                    pageLoad.LatestCompletedCompactionSeq,
                    pageLoad.Metrics,
                    turnsBefore: pageLoad.Page.TurnsBefore,
                    resolveCost: ResolveTurnCostText);
                var sessionUsage = ForgeTranscriptMapper.AggregateSessionUsage(pageLoad.Page.Messages, pageLoad.Metrics);
                var usageSeed = await _backend.LoadSessionUsageSeedAsync(
                    session.Id,
                    pageLoad.Page.Messages,
                    pageLoad.Metrics,
                    pageLoad.Compactions).ConfigureAwait(false);
                var backgroundJobs = _backend.LoadBackgroundJobSnapshots(session.Id);

                EnqueueUiUpdate(() =>
                {
                    if (loadGen != Interlocked.Read(ref _sessionLoadGeneration) || _activeLiveSession?.Id != session.Id)
                    {
                        afterLoadFailed?.Invoke();
                        return;
                    }

                    _liveSessionLoading = false;
                    ApplyTranscriptRows(mapped, session);
                    ApplyLiveBackgroundJobSnapshots(session.Id, backgroundJobs);
                    _liveOldestSeq = pageLoad.Page.Messages.Count > 0 ? pageLoad.Page.Messages[0].Seq : 0;
                    _liveHistoryPagesLoaded = 1;
                    _liveTurnsBefore = pageLoad.Page.TurnsBefore;
                    _liveHasOlderMessages = pageLoad.Page.HasMore && _liveHistoryPagesLoaded < LiveHistoryPageLimit;
                    _liveSessionMetrics = _liveHasOlderMessages ? pageLoad.Metrics : null;
                    _liveOlderLoadFailed = false;
                    _liveLoadedSessionId = session.Id;
                    LoadLiveArtifactsTree(session.WorkspacePath);
                    RestoreComposerSelectionForSession(session, pageLoad.Metrics);
                    ApplyHistoricalSessionUsage(sessionUsage, GetActiveModelContextWindow());
                    ApplySessionUsageSeed(usageSeed, GetActiveModelContextWindow());
                    ApplyLiveTodos(todos, todoGroups);
                    ApplyGitSnapshot(git);
                    StartGitShipStateRead(session.Id, session.WorkspacePath, readOnly);
                    RefreshOrchestrationAndResources(session.WorkspacePath);
                    OnComposerSessionChanged();
                    afterLoaded?.Invoke();
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    if (loadGen == Interlocked.Read(ref _sessionLoadGeneration) && _activeLiveSession?.Id == session.Id)
                    {
                        _liveSessionLoading = false;
                        ApplyTranscriptRows([], session);
                        var errorRow = new ForgeTranscriptItem
                        {
                            Id = "load_failed_" + Guid.NewGuid().ToString("N")[..8],
                            Kind = ForgeTranscriptRowKind.Notice,
                            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                            Text = "加载会话失败：" + ex.Message,
                            IsError = true,
                        };
                        _transcriptItems.Add(errorRow);
                        _transcriptRows.Add(1);
                        _statusMessage = "加载会话失败：" + ex.Message;
                        afterLoadFailed?.Invoke();
                    }
                });
            }
        });
    }

    private void CreateLiveRegularChat()
    {
        if (_backend is null)
        {
            return;
        }

        var createGen = Interlocked.Increment(ref _sessionLoadGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                var created = await _backend.CreateGeneralSessionAsync().ConfigureAwait(false);
                var project = await _backend.LoadProjectAsync(created.ProjectId ?? string.Empty).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (project is not null)
                    {
                        _lastSidebarSnapshots = IncludeSessionInSnapshots(_lastSidebarSnapshots, created, project);
                    }

                    _regularChats.Insert(0, new RegularChatEntry
                    {
                        Id = created.Id,
                        Title = created.Title,
                        TimeText = Loc.Instance["changes.picker.ago.now"],
                        LiveSession = created,
                    });
                    _activeLiveSessionReadOnly = false;
                    if (createGen == Interlocked.Read(ref _sessionLoadGeneration))
                    {
                        _selectedRegularChatIndex = 0;
                        _selectedSessionIndex = -1;
                        EnsureSessionTab(created, activate: true);
                        ActivateSessionUi(created);
                        PersistentComposerModelSelection();
                        UpdatePrimaryTabTitle(created.Title);
                        ApplyTranscriptRows([], created);
                        ApplyLiveTodos([], []);
                    }
                    else if (_selectedRegularChatIndex >= 0)
                    {
                        _selectedRegularChatIndex++;
                    }

                    _statusMessage = "已新建常规对话：" + created.Title;
                    ReloadLiveSidebarAsync(created.Id, openPreferred: true, _statusMessage);
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _sidebarGeneralStatus = ex.Message);
            }
        });
    }

    private void ReloadLiveProjectsAndSessions(SessionInfo? preferredSession = null)
    {
        if (_backend is null)
        {
            return;
        }

        var targetPreferred = preferredSession ?? _activeLiveSession;
        var workspaceDir = targetPreferred?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var readOnly = _activeLiveSessionReadOnly;
        var gen = Interlocked.Increment(ref _gitRefreshGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                var snapshots = await _backend.LoadProjectsAndSessionsAsync().ConfigureAwait(false);
                var git = await _backend.LoadGitChangesAsync(workspaceDir).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (gen != Interlocked.Read(ref _gitRefreshGeneration))
                    {
                        return;
                    }

                    RebuildLiveProjectAndSessionLists(snapshots, targetPreferred);
                    ApplyGitSnapshot(git);
                    StartGitShipStateRead(
                        _activeLiveSession?.Id,
                        _activeLiveSession?.WorkspacePath ?? workspaceDir,
                        readOnly);
                    _statusMessage = $"已刷新项目与会话树（{_liveProjects.Count} 个项目 · {_sessions.Count} 个会话 · {_regularChats.Count} 个常规对话）";
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _statusMessage = "刷新项目树失败：" + ex.Message);
            }
        });
    }

    private void CreateLiveSession()
    {
        var project = _liveProjects.Count > 0 ? _liveProjects[0] : null;
        if (project is not null)
        {
            CreateLiveSessionForProject(project);
        }
    }

    private void CreateLiveSessionForProject(ProjectInfo project)
    {
        if (_backend is null)
        {
            return;
        }

        var loadGen = Interlocked.Increment(ref _sessionLoadGeneration);
        var gitGen = Interlocked.Increment(ref _gitRefreshGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                var created = await _backend.CreateSessionAsync(project).ConfigureAwait(false);
                var git = await _backend.LoadGitChangesAsync(created.WorkspacePath).ConfigureAwait(false);
                EnqueueUiUpdate(() => InstallCreatedLiveSession(
                    created,
                    project,
                    git,
                    loadGen,
                    gitGen,
                    "已创建持久化会话：" + created.Title));
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _statusMessage = "创建会话失败：" + ex.Message);
            }
        });
    }

    private void InstallCreatedLiveSession(
        SessionInfo created,
        ProjectInfo project,
        ForgeGitChangeSnapshot git,
        long loadGen,
        long gitGen,
        string statusMessage)
    {
        _liveSessions.Insert(0, created);
        _sessions.Insert(0, new SessionEntry
        {
            Id = created.Id,
            Title = created.Title,
            Subtitle = project.Name,
            TimeText = Loc.Instance["changes.picker.ago.now"],
        });
        if (loadGen != Interlocked.Read(ref _sessionLoadGeneration))
        {
            return;
        }

        _lastSidebarSnapshots = IncludeSessionInSnapshots(_lastSidebarSnapshots, created, project);
        _selectedSessionIndex = 0;
        _selectedRegularChatIndex = -1;
        _activeLiveSessionReadOnly = false;
        EnsureSessionTab(created, activate: true);
        ActivateSessionUi(created);
        PersistentComposerModelSelection();
        UpdatePrimaryTabTitle(created.Title);
        ApplyTranscriptRows([], created);
        ApplyLiveTodos([], []);
        InitializeChangedScopeForWorkspace(created.WorkspacePath);
        if (gitGen == Interlocked.Read(ref _gitRefreshGeneration))
        {
            ResetGitShipState();
            ApplyGitSnapshot(git);
            StartGitShipStateRead(created.Id, created.WorkspacePath, readOnly: false);
        }

        LoadLiveWorkspaceFileTreeRoot(created.WorkspacePath);
        LoadLiveReviewMarks();
        InitializeReviewContext();
        LoadLiveSpecTreeForActiveSession();
        _statusMessage = statusMessage;
        ReloadLiveSidebarAsync(created.Id, openPreferred: false, _statusMessage);
    }

    private long _todosSyncVersion;

    private void SendLivePrompt(string content)
    {
        if (_activeLiveSessionReadOnly)
        {
            _statusMessage = "历史会话为只读视图，不能发送消息";
            return;
        }

        StartComposerLivePrompt(new ComposerPromptState(
            content.Trim(),
            [],
            [],
            ForgeOrchestrationChoice.Auto,
            null,
            null,
            null,
            null));
    }

    private void ResolveLiveApproval(int rowIndex, bool allow)
    {
        HandleLiveApprovalDecision(rowIndex, allow);
    }

    [Command]
    private void StartLiveTerminal()
    {
        if (_backend is null || _terminalStarted)
        {
            return;
        }

        var dir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        if (_backend.TryStartTerminal(
            dir,
            chunk => EnqueueUiUpdate(() => AppendTerminalOutput(chunk)),
            exitCode => EnqueueUiUpdate(() => AppendTerminalOutput($"\n[终端已退出，退出码: {exitCode?.ToString(CultureInfo.InvariantCulture) ?? "N/A"}]\n")),
            out var err))
        {
            _terminalStarted = true;
            SyncLiveTerminalSize();
            _terminalOutputLines.Add($"[FORGE PTY 终端已启动 · {dir}]");
        }
        else
        {
            _terminalOutputLines.Add("[启动终端失败] " + (err ?? "未知错误"));
        }
    }

    [Command]
    private void SendTerminalCommand()
    {
        if (_backend is null || _terminalInputEditor.Text.IsEmpty)
        {
            return;
        }

        var cmd = _terminalInputEditor.Text.ToString().Trim();
        _terminalInputEditor.SetText(string.Empty);
        if (cmd.Length == 0)
        {
            return;
        }

        if (!_terminalStarted)
        {
            StartLiveTerminal();
        }

        _ = _backend.WriteTerminalLineAsync(cmd);
    }

    private void RenderLiveTerminalBody(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column().Grow().MinHeight(0f).Fill(p.SurfaceInput))
        {
            using (ui.Column()
                .Grow()
                .MinHeight(0f)
                .Pad(10f)
                .Gap(3f)
                .ScrollY()
                .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                .Selectable(true))
            {
                if (_terminalOutputLines.Count == 0)
                {
                    ui.Text("点击右侧「启动终端」或在下方输入命令并回车，即可运行真实 PTY 终端。")
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Wrap();
                }
                else
                {
                    for (var i = 0; i < _terminalOutputLines.Count; i++)
                    {
                        ui.Text(_terminalOutputLines[i], id: i)
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextSecondary)
                            .Wrap();
                    }
                }
            }

            using (ui.Row()
                .FillWidth()
                .Height(30f)
                .PadX(8f)
                .Gap(6f)
                .Fill(p.CardBg)
                .BorderTop(1f, p.Border)
                .ItemsCenter())
            {
                ui.Text("$").Font(ForgeFonts.CodeBold).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.BrandAction);
                ui.ForgeTextField(
                    _terminalInputEditor,
                    "输入 Shell 命令并回车…",
                    grow: true,
                    onSubmit: SendTerminalCommandCommand,
                    id: "live_terminal_input");
                ui.ForgeButton(
                    _terminalStarted ? Loc.Instance["review.panel.send"] : "启动终端",
                    _terminalStarted ? SendTerminalCommandCommand : StartLiveTerminalCommand,
                    ForgeButtonTier.Flat,
                    ForgeButtonSize.Compact);
            }
        }
    }

    private void AppendTerminalOutput(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        var clean = chunk.Replace("\r", string.Empty, StringComparison.Ordinal);
        var parts = clean.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i == 0 && _terminalOutputLines.Count > 0)
            {
                _terminalOutputLines[^1] += parts[i];
            }
            else if (parts[i].Length > 0 || i < parts.Length - 1)
            {
                _terminalOutputLines.Add(parts[i]);
            }
        }

        const int maxLines = 400;
        if (_terminalOutputLines.Count > maxLines)
        {
            _terminalOutputLines.RemoveRange(0, _terminalOutputLines.Count - maxLines);
        }
    }

    private static string FormatRelativeTime(DateTimeOffset at)
    {
        var diff = DateTimeOffset.UtcNow - at;
        if (diff.TotalMinutes < 2)
        {
            return Loc.Instance["changes.picker.ago.now"];
        }

        if (diff.TotalHours < 1)
        {
            return ((int)diff.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " 分钟前";
        }

        if (diff.TotalDays < 1)
        {
            return ((int)diff.TotalHours).ToString(CultureInfo.InvariantCulture) + " 小时前";
        }

        return at.ToLocalTime().ToString("MM-dd", CultureInfo.InvariantCulture);
    }

    private System.Threading.Timer? _idleTrimTimer;
    private readonly Lock _idleTrimLock = new();

    private void ScheduleIdleTrim()
    {
        if (Volatile.Read(ref _disposedFlag) != 0)
        {
            return;
        }

        lock (_idleTrimLock)
        {
            if (_idleTrimTimer is null)
            {
                _idleTrimTimer = new System.Threading.Timer(
                    static state => ((ForgeWorkbenchPrototypeApp)state!).OnIdleTrimTimer(),
                    this,
                    TimeSpan.FromSeconds(15),
                    Timeout.InfiniteTimeSpan);
            }
            else
            {
                _idleTrimTimer.Change(TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void DisposeIdleTrimTimer()
    {
        System.Threading.Timer? timer;
        lock (_idleTrimLock)
        {
            timer = _idleTrimTimer;
            _idleTrimTimer = null;
        }

        timer?.Dispose();
    }

    private void OnIdleTrimTimer()
    {
        if (Volatile.Read(ref _disposedFlag) != 0)
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            if (!_isRunning)
            {
                TrimIdleCaches();
            }
        });
    }

    private void TrimIdleCaches()
    {
        ForgeMarkdownCache.ClearIfOver(8);
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            if (_transcriptItems.IsRealRow(i))
            {
                _transcriptItems[i].ReleaseClosedDrawerDetails();
            }
        }

        TrimTranscriptImageCache(8);
        ForgeMermaid.ClearCache();
        ForgeFontCatalog.ClearCache();
        ForgeWavyLine.TrimCache();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private int _disposedFlag;

    public override void OnClosed(CushtyUI.UiContext ui)
    {
        ForgeFonts.UnregisterWindow(this);
        base.OnClosed(ui);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposedFlag, 1);
        DisposeIdleTrimTimer();
        ForgeFonts.UnregisterWindow(this);
        ForgeMarkdownCache.Clear();
        ClearTranscriptImageCache();
        DisposeSessionStateCaches();
        DisposeComposerParity();
        DisposeParityA();
        ResetGitShipState();
        _backend?.Dispose();
    }
}