using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Editor.Text;
using Forge.IO;
using Forge.IO.Tools;
using Forge.Logging;
using Forge.TerminalHost;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.Backend;

internal enum ForgeTreeRowMark
{
    None,
    Recycled,
    Missing,
    DirectoryRecycled,
    Prunable,
    Unregistered,
    Unverified,
    Removed,
}

internal sealed record ForgeWorktreeSnapshot(
    string Path,
    string? Branch,
    bool IsMainCheckout,
    ForgeTreeRowMark Mark,
    string? PrunableReason,
    GitHeadKind? HeadKind,
    bool MergeOrRebase,
    bool IsSparse,
    bool Conflicted);

internal sealed record ForgeProjectSnapshot(
    ProjectInfo Project,
    IReadOnlyList<SessionInfo> Sessions,
    IReadOnlyList<ForgeWorktreeSnapshot> Worktrees,
    bool IsRepository,
    bool NeedsRemote,
    string? DefaultBranch,
    bool HasVsCode,
    IReadOnlySet<string> MissingSessionDirectories);

internal sealed record ForgeSidebarLoadResult(
    IReadOnlyList<ForgeProjectSnapshot> Snapshots,
    bool UsedStaleGitState);

internal sealed record ForgeGitChangeSnapshot(
    string? Branch,
    IReadOnlyList<GitStatusEntry> Entries,
    string? Error,
    bool HasRepository = false,
    bool HasRemote = false,
    bool HasUpstream = false,
    bool IsDetached = false,
    int Ahead = 0,
    int Behind = 0,
    string DefaultBranch = "main",
    IReadOnlyList<ForgeGitFileChange>? FileChanges = null,
    GitOperationKind Operation = GitOperationKind.None,
    IReadOnlyList<string>? ConflictedPaths = null,
    string? FromRef = null,
    string? ToRef = null,
    bool IncludeUntracked = false,
    string? Upstream = null,
    string? HeadShort = null)
{
    public IReadOnlyList<ForgeGitFileChange> Changes => FileChanges ?? [];
}

internal sealed record ForgeGitFileChange(
    string Path,
    string? OriginalPath,
    string StatusCode,
    bool IsStaged,
    bool IsUnstaged,
    bool IsUntracked,
    bool IsBinary,
    int Added,
    int Removed,
    string Fingerprint = "",
    bool IsNewFile = false);

internal sealed record ForgeGitBranchInfo(string Name, string RefName, bool IsRemote, bool IsCurrent, bool IsDefault);

internal sealed record ForgeWorkspaceFileList(IReadOnlyList<string> Paths, string? Error);

internal sealed record ForgeDirectoryEntry(
    string FullPath,
    string RelativePath,
    string Name,
    bool IsDirectory);

internal sealed record ForgeArtifactFileEntry(
    string FullPath,
    string RelativePath,
    bool IsCurrentSession,
    string? WorkspaceRoot = null,
    string? ContextRelativePath = null);

internal sealed record ForgeSessionUsageSeed(
    TokenUsage Cumulative,
    int ToolCalls,
    int? SpillCount,
    long? SpillBytes,
    int TurnCount,
    long TotalDurationMs,
    int LastContextTokens,
    IReadOnlyDictionary<string, int> ToolCallsByName,
    long MaxMetricLastSeq);

internal sealed record ForgeGitMergeResult(bool Ok, string Message, bool NeedsMergeCommitConfirmation = false);

internal sealed record ForgeSessionPageLoad(
    SessionPage Page,
    IReadOnlyList<TurnMetric> Metrics,
    IReadOnlyList<CompactionRecord> Compactions,
    long? LatestCompletedCompactionSeq,
    bool MetricsKnown);

/// <summary>One open session as the session-watch automation sees it.</summary>
internal sealed record ForgeAutomationSessionActivity(
    string SessionId,
    string Title,
    bool IsRunning,
    DateTimeOffset LastActivityAt,
    bool IsToolRunning,
    DateTimeOffset? WaitingSince);

/// <summary>
/// The live picture of one session's work as the backend knows it: the round in flight and the output that is not in the
/// store yet. A window opening a running session draws its running turn and its live rows from this, instead of showing the
/// session idle until the next event happens to arrive.
/// </summary>
internal sealed record ForgeSessionLiveState(
    bool IsRunning,
    bool HasActiveTurn,
    long ActiveTurnUserSeq,
    int TurnNumber,
    DateTimeOffset? TurnStartedAt,
    int StepCount,
    int StageCount,
    int ToolCount,
    string PartialText,
    string PartialThinking,
    IReadOnlyList<ToolCall> ActiveTools,
    IReadOnlyList<ForgeTurnLiveStep> Steps)
{
    public static readonly ForgeSessionLiveState Idle = new(
        IsRunning: false,
        HasActiveTurn: false,
        ActiveTurnUserSeq: 0,
        TurnNumber: 0,
        TurnStartedAt: null,
        StepCount: 0,
        StageCount: 0,
        ToolCount: 0,
        PartialText: string.Empty,
        PartialThinking: string.Empty,
        ActiveTools: [],
        Steps: []);
}

/// <summary>One approval prompt waiting for the user, as a reopened window draws it again.</summary>
internal sealed record ForgePendingApproval(string Id, ApprovalRequest Request, DateTimeOffset CreatedAt);

/// <summary>One question prompt waiting for the user, as a reopened window draws it again.</summary>
internal sealed record ForgePendingQuestion(string Id, UserQuestionRequest Request, DateTimeOffset CreatedAt);

internal sealed partial class ForgeBackendService : IAsyncDisposable, IDisposable
{
    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".vs",
        ".idea",
        "bin",
        "obj",
        "node_modules",
        "TestResults",
    };

    private readonly ForgeAppPaths _paths;
    private readonly ForgeAppRuntime _runtime;
    private readonly SqliteProjectRegistry _projects;
    private readonly SqliteSessionStore _sessions;
    private readonly SqliteTodoStore _todos;
    private readonly SqliteTurnMetricsStore _turnMetrics;
    private readonly ReviewStore _reviews;
    private readonly ReviewWorkspaceLock _reviewLock = new();
    private readonly ForgeStepReviewStore _stepReviewStore;
    private readonly record struct ModelCatalogKey(string ProviderId, string ProviderLabel, string ModelId);

    private readonly Lock _modelCatalogLock = new();
    private ModelMetadataTable? _modelMetadataTable;
    private DateTime _modelCatalogWriteTimeUtc = DateTime.MinValue;
    private ModelCatalogSnapshot? _modelCatalogSnapshot;
    private ModelCatalogView? _modelCatalogView;
    private bool _modelCatalogLoaded;
    private readonly GitCli _git;
    private readonly ForgeSessionCommitScopeSource _commitScopes;
    private readonly ForgeStepCommitter _stepCommitter;
    private readonly ForgeTurnCheckpointService _turnCheckpointService;
    private readonly ForgeReviewChangeSetSource _reviewChangeSets;
    private readonly ForgeReviewConclusionStore _reviewConclusions;
    private readonly ForgeReviewFindingSeam _reviewFindings;
    private readonly ForgeAdoptedCommitSource _adoptedCommits;
    private readonly ProcessRunner _processRunner = new();
    private readonly AgentConcurrencyBudget _agentSlots = new(DefaultAgentConcurrency);
    private readonly Lock _sharedToolLock = new();
    private FileTools? _sharedFileTools;
    private SpecTools? _sharedSpecTools;
    private readonly WorktreeManager _worktrees;
    private readonly HttpClient _httpClient;
    private readonly InteractiveApprovalHandler _approvalHandler;
    private readonly InteractiveQuestionHandler _questionHandler;
    private readonly BackgroundJobTracker _backgroundJobTracker;
    private readonly FileToolOutputStore _toolOutputs;
    private readonly ConcurrentDictionary<string, AgentHost> _hostByKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<AgentHost, Lazy<Task>> _hostRestoreTasks = new();
    private readonly ConcurrentDictionary<string, ForgeConfiguredModel> _hostModels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentHost> _hostBySession = new(StringComparer.Ordinal);
    private readonly Lock _sessionHostLifecycleLock = new();
    private readonly Dictionary<string, HashSet<AgentHost>> _sessionHosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentHost[]> _sessionHostSnapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<AgentHost, string> _detachedHosts = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Sessions whose hosts have to be released as soon as their running turn ends: an archive or a purge that arrived
    /// while a turn was in flight cannot pull the host out from under that turn, so the release is deferred to
    /// <see cref="EndSessionTurn"/> instead of being dropped. Value 1 marks a release deferred by closing a session's UI
    /// tab, which a reopen cancels; 0 marks an archive or purge that goes ahead once the work settles.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _pendingHostReleases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _forkingSessions = new(StringComparer.Ordinal);

    /// <summary>
    /// How many receipts are being handed to a session right now. A background job ending and the turn its receipt starts
    /// are two steps: without counting the hand-over the session reads idle in between (the previous app's
    /// <c>pendingDeliveries</c>).
    /// </summary>
    private readonly ConcurrentDictionary<string, int> _pendingDeliveries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentInstance> _rootBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Action<AgentEvent>> _sessionEventCallbacks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (Action<string> OnOutput, Action<int> OnExit)> _terminalCallbacks = new(StringComparer.Ordinal);
    private readonly Lock _terminalHostLock = new();
    private readonly SemaphoreSlim _generalProjectLock = new(1, 1);
    private TerminalHostService? _terminalHost;
    private string? _activeTerminalId;
    private int _lastTermCols = 120;
    private int _lastTermRows = 24;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeTurnCtsBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _activeTurnUserSeqBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ModelSettings> _activeTurnModelBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long LatestSeq, string ResolutionKey, long? ActiveSeq)> _activeCompactionSeqCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Turn sources whose durable run claim is not theirs to release when they end: a turn the closing app cancels keeps
    /// its claim so the next startup resumes it. Only a turn that really ended - its own outcome or the user stopping it -
    /// deletes its claim.
    /// </summary>
    private readonly ConcurrentDictionary<CancellationTokenSource, byte> _turnSourcesKeepingClaim = new();
    private readonly ConcurrentDictionary<CancellationTokenSource, byte> _turnSourcesStoppedByUser = new();
    private readonly ConcurrentDictionary<CancellationTokenSource, TurnClaimGate> _turnClaimGates = new();

    /// <summary>
    /// Serializes one turn's durable claim write, its stop-time release and its end release, so a stop can never leave a
    /// claim that a racing write queued after the stop's delete.
    /// </summary>
    private sealed class TurnClaimGate
    {
        private readonly record struct Pending(Func<Task> Action, bool SkipWhenStopped, TaskCompletionSource Completion);

        private readonly Lock gate = new();
        private readonly Queue<Pending> queue = new();
        private bool running;
        private bool stopped;

        public Task WriteClaimAsync(Func<Task> write) => EnqueueAsync(write, skipWhenStopped: true, stop: false);

        public Task StopAsync(Func<Task> release) => EnqueueAsync(release, skipWhenStopped: false, stop: true);

        public Task ReleaseAsync(Func<Task> release) => EnqueueAsync(release, skipWhenStopped: false, stop: false);

        private Task EnqueueAsync(Func<Task> action, bool skipWhenStopped, bool stop)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (stop)
                {
                    stopped = true;
                }

                queue.Enqueue(new Pending(action, skipWhenStopped, completion));
                if (running)
                {
                    return completion.Task;
                }

                running = true;
            }

            _ = PumpAsync();
            return completion.Task;
        }

        private async Task PumpAsync()
        {
            while (true)
            {
                Pending item;
                bool skip;
                lock (gate)
                {
                    if (queue.Count == 0)
                    {
                        running = false;
                        return;
                    }

                    item = queue.Dequeue();
                    skip = item.SkipWhenStopped && stopped;
                }

                if (skip)
                {
                    item.Completion.TrySetResult();
                    continue;
                }

                try
                {
                    await item.Action().ConfigureAwait(false);
                    item.Completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    item.Completion.TrySetException(exception);
                }
            }
        }
    }
    private readonly ConcurrentDictionary<string, byte> _uiOpenSessions = new(StringComparer.Ordinal);
    private readonly SessionActivityTracker _sessionActivity = new();
    private int _disposed;

    private sealed class SessionActivityTracker
    {
        private sealed class Entry
        {
            public string Title = string.Empty;
            public int ActiveTurns;
            public DateTimeOffset LastActivityAt;
            public int TurnNumber;
            public DateTimeOffset TurnStartedAt;
            public ForgeTurnStepTracker? Steps;

            /// <summary>Tool calls started and not finished yet, in start order, with the agent that started them.</summary>
            public readonly List<(string AgentId, ToolCall Call)> ActiveTools = [];

            /// <summary>The root's text streamed since its last persisted assistant message: the part a reloaded transcript has no stored row for.</summary>
            public readonly StringBuilder PartialText = new();

            /// <summary>The root's reasoning streamed since its last persisted assistant message.</summary>
            public readonly StringBuilder PartialThinking = new();

            public void NoteTool(string agentId, ToolCall call)
            {
                for (var i = 0; i < ActiveTools.Count; i++)
                {
                    if (string.Equals(ActiveTools[i].Call.Id, call.Id, StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                ActiveTools.Add((agentId, call));
            }

            public void RemoveTool(string callId)
            {
                for (var i = 0; i < ActiveTools.Count; i++)
                {
                    if (string.Equals(ActiveTools[i].Call.Id, callId, StringComparison.Ordinal))
                    {
                        ActiveTools.RemoveAt(i);
                        return;
                    }
                }
            }

            public void RemoveToolsFor(string agentId)
            {
                ActiveTools.RemoveAll(tool => string.Equals(tool.AgentId, agentId, StringComparison.Ordinal));
            }
        }

        /// <summary>The round in flight of one session: what a window reopening it needs to attach its running turn.</summary>
        public readonly record struct LiveTurnSnapshot(
            int TurnNumber,
            DateTimeOffset? StartedAt,
            int StepCount,
            int StageCount,
            int ToolCount,
            string PartialText,
            string PartialThinking,
            IReadOnlyList<ToolCall> ActiveTools,
            IReadOnlyList<ForgeTurnLiveStep> Steps);

        private readonly Lock _gate = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

        public void BeginTurn(string sessionId, string title)
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(sessionId, out var entry))
                {
                    entry = new Entry();
                    _entries[sessionId] = entry;
                }

                entry.Title = title;
                entry.ActiveTurns++;
                entry.LastActivityAt = DateTimeOffset.UtcNow;
            }
        }

        /// <summary>Names the round in flight and the step tracker counting it, so a snapshot reports the round a window attaches to.</summary>
        public void AttachTurn(string sessionId, int turnNumber, DateTimeOffset startedAt, ForgeTurnStepTracker steps)
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(sessionId, out var entry))
                {
                    return;
                }

                entry.TurnNumber = turnNumber;
                entry.TurnStartedAt = startedAt;
                entry.Steps = steps;
            }
        }

        public void Note(string sessionId, AgentEvent ev)
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(sessionId, out var entry))
                {
                    entry = new Entry();
                    _entries[sessionId] = entry;
                }

                NoteLocked(entry, ev);
            }
        }

        /// <summary>Records that a session's running work changed, keeping its idle clock current.</summary>
        public void Touch(string sessionId)
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(sessionId, out var entry))
                {
                    entry = new Entry();
                    _entries[sessionId] = entry;
                }

                entry.LastActivityAt = DateTimeOffset.UtcNow;
            }
        }

        private static void NoteLocked(Entry entry, AgentEvent ev)
        {
            entry.LastActivityAt = DateTimeOffset.UtcNow;
            var isRoot = string.Equals(ev.AgentId, "root", StringComparison.Ordinal);
            switch (ev)
            {
                case AgentToolStarted started:
                    entry.NoteTool(started.AgentId, started.Call);
                    break;
                case AgentToolRunning running:
                    entry.NoteTool(running.AgentId, running.Call);
                    break;
                case AgentToolFinished finished:
                    entry.RemoveTool(finished.Call.Id);
                    break;
                case AgentApprovalDenied denied:
                    entry.RemoveTool(denied.Call.Id);
                    break;
                case AgentSubAgentFinished finished:
                    entry.RemoveToolsFor(finished.AgentId);
                    break;
                case AgentFailed failed:
                    entry.RemoveToolsFor(failed.AgentId);
                    break;
                case AgentTextDelta text when isRoot:
                    entry.PartialText.Append(text.Text);
                    break;
                case AgentThinkingDelta thinking when isRoot:
                    entry.PartialThinking.Append(thinking.Text);
                    break;
                case AgentRetryWait { ResetPartial: true } when isRoot:
                    ClearPartialBuffer(entry.PartialText);
                    ClearPartialBuffer(entry.PartialThinking);
                    break;
                case AgentAssistantPersisted when isRoot:
                    // The answer is in the store now: a reopened transcript reads it there and must not draw it twice.
                    ClearPartialBuffer(entry.PartialText);
                    ClearPartialBuffer(entry.PartialThinking);
                    break;
            }
        }

        /// <summary>The round in flight of <paramref name="sessionId"/>: zeroes and empty text when it runs no turn.</summary>
        public LiveTurnSnapshot LiveTurn(string sessionId)
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(sessionId, out var entry) || entry.ActiveTurns <= 0)
                {
                    return new LiveTurnSnapshot(0, null, 0, 0, 0, string.Empty, string.Empty, [], []);
                }

                List<ToolCall>? rootTools = null;
                for (var i = 0; i < entry.ActiveTools.Count; i++)
                {
                    if (string.Equals(entry.ActiveTools[i].AgentId, "root", StringComparison.Ordinal))
                    {
                        (rootTools ??= []).Add(entry.ActiveTools[i].Call);
                    }
                }

                var steps = entry.Steps;
                return new LiveTurnSnapshot(
                    entry.TurnNumber,
                    entry.TurnStartedAt == default ? null : entry.TurnStartedAt,
                    steps?.StepCount ?? 0,
                    steps?.StageCount ?? 0,
                    steps?.ToolCount ?? 0,
                    entry.PartialText.ToString(),
                    entry.PartialThinking.ToString(),
                    rootTools ?? [],
                    steps?.Snapshot() ?? []);
            }
        }

        public void EndTurn(string sessionId)
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue(sessionId, out var entry))
                {
                    return;
                }

                entry.ActiveTurns = Math.Max(0, entry.ActiveTurns - 1);
                entry.LastActivityAt = DateTimeOffset.UtcNow;
                if (entry.ActiveTurns == 0)
                {
                    entry.ActiveTools.RemoveAll(static tool => string.Equals(tool.AgentId, "root", StringComparison.Ordinal));
                    ClearPartialBuffer(entry.PartialText);
                    ClearPartialBuffer(entry.PartialThinking);
                    entry.Steps = null;
                    entry.TurnNumber = 0;
                    entry.TurnStartedAt = default;
                }
            }
        }

        private static void ClearPartialBuffer(StringBuilder buffer)
        {
            buffer.Clear();
            if (buffer.Capacity > 16 * 1024)
            {
                buffer.Capacity = 0;
            }
        }

        public void PruneIdle(string sessionId, Func<bool> hasLiveWork)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(sessionId, out var entry)
                    && entry.ActiveTurns <= 0
                    && !hasLiveWork())
                {
                    _entries.Remove(sessionId);
                }
            }
        }

        public IReadOnlyList<ForgeAutomationSessionActivity> Snapshot(
            IReadOnlyList<(string SessionId, DateTimeOffset CreatedAt)> pendingApprovals,
            IReadOnlyList<(string SessionId, DateTimeOffset CreatedAt)> pendingQuestions,
            Func<string, bool> hasLiveWork)
        {
            lock (_gate)
            {
                var list = new List<ForgeAutomationSessionActivity>(_entries.Count + pendingApprovals.Count);
                List<string>? stale = null;
                foreach (var pair in _entries)
                {
                    var entry = pair.Value;
                    var live = entry.ActiveTurns > 0 || hasLiveWork(pair.Key);
                    if (!live)
                    {
                        (stale ??= []).Add(pair.Key);
                        continue;
                    }

                    var waitingSince = EarliestWaiting(pair.Key, pendingApprovals, pendingQuestions);
                    list.Add(new ForgeAutomationSessionActivity(
                        pair.Key,
                        entry.Title,
                        IsRunning: true,
                        entry.LastActivityAt,
                        entry.ActiveTools.Count > 0,
                        waitingSince));
                }

                if (stale is not null)
                {
                    for (var i = 0; i < stale.Count; i++)
                    {
                        _entries.Remove(stale[i]);
                    }
                }

                CollectPendingWithoutTurn(list, pendingApprovals, pendingQuestions);
                return list;
            }
        }

        private void CollectPendingWithoutTurn(
            List<ForgeAutomationSessionActivity> list,
            IReadOnlyList<(string SessionId, DateTimeOffset CreatedAt)> pendingApprovals,
            IReadOnlyList<(string SessionId, DateTimeOffset CreatedAt)> pendingQuestions)
        {
            Collect(pendingApprovals);
            Collect(pendingQuestions);

            void Collect(IReadOnlyList<(string SessionId, DateTimeOffset CreatedAt)> pending)
            {
                foreach (var (sessionId, createdAt) in pending)
                {
                    if (string.IsNullOrEmpty(sessionId) || _entries.ContainsKey(sessionId))
                    {
                        continue;
                    }

                    var existing = list.FindIndex(item => string.Equals(item.SessionId, sessionId, StringComparison.Ordinal));
                    if (existing >= 0)
                    {
                        var current = list[existing];
                        if (current.WaitingSince is null || createdAt < current.WaitingSince)
                        {
                            list[existing] = current with { WaitingSince = createdAt };
                        }

                        continue;
                    }

                    list.Add(new ForgeAutomationSessionActivity(sessionId, string.Empty, false, createdAt, false, createdAt));
                }
            }
        }

        private static DateTimeOffset? EarliestWaiting(
            string sessionId,
            IReadOnlyList<(string SessionId, DateTimeOffset CreatedAt)> approvals,
            IReadOnlyList<(string SessionId, DateTimeOffset CreatedAt)> questions)
        {
            DateTimeOffset? earliest = null;
            foreach (var (id, at) in approvals)
            {
                if (string.Equals(id, sessionId, StringComparison.Ordinal) && (earliest is null || at < earliest))
                {
                    earliest = at;
                }
            }

            foreach (var (id, at) in questions)
            {
                if (string.Equals(id, sessionId, StringComparison.Ordinal) && (earliest is null || at < earliest))
                {
                    earliest = at;
                }
            }

            return earliest;
        }
    }

    public ForgeBackendService(ForgeAppPaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        Directory.CreateDirectory(_paths.UserDataDirectory);
        _agentSlots.SetLimit(Math.Clamp(ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath).AgentsMaxParallelSubAgents, 1, 16));
        ForgeNetworkRuntime.Initialize(_paths.SettingsPath);
        _runtime = new ForgeAppRuntime(_paths);
        _runtime.McpChanged += OnRuntimeMcpChanged;

        _projects = new SqliteProjectRegistry(_paths.UserDataDirectory);
        _sessions = new SqliteSessionStore(_paths.UserDataDirectory);
        _todos = new SqliteTodoStore(_paths.UserDataDirectory);
        _todos.Changed += OnTodoStoreChanged;
        _turnMetrics = new SqliteTurnMetricsStore(_paths.UserDataDirectory);
        _reviews = new ReviewStore(ReviewsDirectory);
        _reviews.Changed += OnReviewStoreChanged;
        _stepReviewStore = new ForgeStepReviewStore(_reviews);
        _git = new GitCli();
        _turnCheckpoints = new SqliteTurnCheckpointStore(_paths.UserDataDirectory);
        _commitScopes = new ForgeSessionCommitScopeSource(_sessions, _turnCheckpoints, _git);
        _stepCommitter = new ForgeStepCommitter(
            _git,
            _todos,
            _sessions,
            _turnCheckpoints,
            () => ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath).GitStepCommits,
            Path.Combine(_paths.UserDataDirectory, "step-windows"));
        _turnCheckpointService = new ForgeTurnCheckpointService(
            _git,
            _turnCheckpoints,
            _turnMetrics,
            onBeginFailed: (sessionId, reason) => _commitScopes.NoteCheckpointFailure(sessionId, reason));
        _reviewChangeSets = new ForgeReviewChangeSetSource(_git, _commitScopes);
        _reviewConclusions = new ForgeReviewConclusionStore(_reviews);
        _reviewFindings = new ForgeReviewFindingSeam(_reviews, _todos, _git);
        _adoptedCommits = new ForgeAdoptedCommitSource(_git, _todos);
        _worktrees = new WorktreeManager(_git, new WorktreeOptions { Layout = WorktreeLayout.SiblingOfRepository });
        _httpClient = ForgeNetworkRuntime.CreateStreamingClient();
        _approvalHandler = new InteractiveApprovalHandler();
        _questionHandler = new InteractiveQuestionHandler();
        _toolOutputs = new FileToolOutputStore(Path.Combine(_paths.UserDataDirectory, FileToolOutputStore.FolderName));
        _backgroundJobTracker = new BackgroundJobTracker(
            RouteBackgroundJobEvent,
            DeliverBackgroundJobResultAsync,
            _sessions,
            _toolOutputs,
            () => InlineOutputBudget);
        _backgroundJobTracker.MembershipChanged += OnBackgroundJobsMembershipChanged;
        _verificationPolicies = new ForgeVerificationPolicyService(_paths.SettingsPath);
        _sessionReverts = new ForgeSessionRevertService(_sessions, _sessions, _turnCheckpointService);
        _workingTreeChanges = new ForgeGitWorkingTreeChanges(_git);
        _webTools = new ForgeWebTools(_paths.SettingsPath, _paths.UserDataDirectory);
        _sessionTitles = CreateTitleService();
        _sessionTitles.TitleNamed += (sessionId, title, _) => SessionTitled?.Invoke(sessionId, title);
        InitializeHostServices();
    }

    /// <summary>
    /// The one inline-output budget of this backend: the host's tools and the background job tracker read the same object,
    /// so "the answer was cut" and "the answer was moved out" cannot mean two different lengths. Read from the same
    /// <c>preferences.chatArtifactSpillBytes</c> the settings window writes, clamped there to the range it offers.
    /// </summary>
    private OutputBudget InlineOutputBudget =>
        OutputBudget.Create(ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath).ChatArtifactSpillBytes);

    public ForgeAppPaths Paths => _paths;

    public ForgeAppRuntime Runtime => _runtime;

    public Action<string, AgentEvent>? SessionOwnedEvents { get; set; }

    private ISessionMessageEndpoint? sessionMessagesEndpoint;

    /// <summary>
    /// The window's side of session delivery (<see cref="ISessionMessageEndpoint"/>): Core hands every receipt, every
    /// sub-agent report and every <c>message_session</c> turn to it. Set by the window when it is built; null leaves the
    /// host with nobody to hand a receipt to, which is what a headless run looks like. Setting it after startup recovery
    /// replays the durable outbox that startup could not hand over yet.
    /// </summary>
    public ISessionMessageEndpoint? SessionMessagesEndpoint
    {
        get => Volatile.Read(ref sessionMessagesEndpoint);
        set
        {
            var previous = Interlocked.Exchange(ref sessionMessagesEndpoint, value);
            if (value is not null && !ReferenceEquals(previous, value))
            {
                OnSessionMessagesEndpointAttached();
            }
        }
    }

    private void OnBackgroundJobsMembershipChanged(string sessionId)
    {
        // The job that left names its owner session, but a job a child agent started is recorded against the child
        // session too: every deferred release re-reads its own session's live work, so none of them is left waiting.
        foreach (var pendingRelease in _pendingHostReleases.Keys)
        {
            RetryPendingHostRelease(pendingRelease);
        }

        _sessionActivity.Touch(sessionId);
        // A job leaving can be the last work of the session (a cancelled job suppresses delivery, so no receipt settles
        // it): announce it as settled so automation idle waiters and window idle waiters wake up.
        if (HasLiveWork(sessionId))
        {
            ReleaseIdleDetachedHosts(sessionId);
            ReleaseIdleSupersededHosts(sessionId);
            NotifySessionLiveWorkChanged(sessionId);
        }
        else
        {
            NotifySessionLiveWorkSettled(sessionId);
        }
    }

    /// <summary>Tells the window a session's live work ended, so its waiters re-read it.</summary>
    private void NotifySessionLiveWorkSettled(string sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            ReleaseIdleDetachedHosts(sessionId);
            ReleaseIdleSupersededHosts(sessionId);
        }

        SessionLiveWorkSettled?.Invoke(sessionId);
        NotifySessionLiveWorkChanged(sessionId);
        if (!string.IsNullOrEmpty(sessionId))
        {
            _sessionActivity.PruneIdle(sessionId, () => HasLiveWork(sessionId));
            RetryPendingHostRelease(sessionId);
        }
    }

    /// <summary>Tells the window a session's running mark may have changed.</summary>
    private void NotifySessionLiveWorkChanged(string sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            SessionLiveWorkChanged?.Invoke(sessionId);
        }
    }

    private void RouteBackgroundJobEvent(AgentEvent ev)
    {
        var sessionId = ev switch
        {
            AgentBackgroundJobStarted started => started.ResolvedOwnerSessionId,
            AgentBackgroundJobProgress progress => string.IsNullOrEmpty(progress.OwnerSessionId) ? progress.SessionId : progress.OwnerSessionId,
            AgentBackgroundJobFinished finished => finished.ResolvedOwnerSessionId,
            _ => string.Empty,
        };

        if (string.IsNullOrEmpty(sessionId))
        {
            // An event with no owning session has no view to reach: the job's own row in the store is what a reopened
            // session replays, and the model still reads the receipt through the delivery path.
            ForgeLog.Warn("background-job", $"a background job event with no owning session was not routed: {ev.GetType().Name}");
            return;
        }

        _sessionActivity.Note(sessionId, ev);
        SessionOwnedEvents?.Invoke(sessionId, ev);
    }

    private async ValueTask DeliverBackgroundJobResultAsync(string sessionId, ChatMessage message)
    {
        // The job has already left the tracker, but its receipt is not in the session yet: counting the hand-over keeps the
        // session reading busy, so a host release or a host-cache clear cannot slip into that window.
        _pendingDeliveries.AddOrUpdate(sessionId, 1, static (_, count) => count + 1);
        NotifySessionLiveWorkChanged(sessionId);
        try
        {
            if (_hostBySession.TryGetValue(sessionId, out var host))
            {
                await host.DeliverBackgroundJobResultAsync(sessionId, message).ConfigureAwait(false);
                return;
            }

            await _sessions.AppendAsync(sessionId, message, null, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            while (_pendingDeliveries.TryGetValue(sessionId, out var count))
            {
                if (count <= 1)
                {
                    if (_pendingDeliveries.TryRemove(new KeyValuePair<string, int>(sessionId, count)))
                    {
                        break;
                    }
                }
                else if (_pendingDeliveries.TryUpdate(sessionId, count - 1, count))
                {
                    break;
                }
            }

            NotifySessionLiveWorkSettled(sessionId);
            RetryPendingHostRelease(sessionId);
        }
    }

    /// <summary>Snapshot of active turns and waiting approvals/questions for the session-watch automation.</summary>
    public IReadOnlyList<ForgeAutomationSessionActivity> LoadAutomationActivity() =>
        _sessionActivity.Snapshot(_approvalHandler.PendingSnapshots(), _questionHandler.PendingSnapshots(), HasLiveWork);

    /// <summary>
    /// Whether this session still has work: a turn of its own, a background shell or script job, a spawned child still
    /// running, or a receipt being handed to it right now. It is the session's running mark: the window draws the tree's
    /// running dot from <see cref="GetSessionLiveState"/> (which carries it) and reads it for its own quiescence; the
    /// backend reads it to decide when a released session or a host-cache clear is safe.
    /// </summary>
    public bool HasLiveWork(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        if (HasActiveTurn(sessionId) || _pendingDeliveries.GetValueOrDefault(sessionId) > 0)
        {
            return true;
        }

        if (_compactionsBySession.ContainsKey(sessionId) || _scoutSpawnsBySession.ContainsKey(sessionId) ||
            _forkingSessions.ContainsKey(sessionId))
        {
            return true;
        }

        if (_backgroundJobTracker.HasOutstanding(sessionId))
        {
            return true;
        }

        return HasLiveSubAgents(sessionId);
    }

    /// <summary>Whether any host of this session still has a live child agent (or a spawn/report still owed).</summary>
    public bool HasLiveSubAgents(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        var hosts = HostsForSession(sessionId);
        for (var i = 0; i < hosts.Length; i++)
        {
            if (hosts[i].HasLiveSubAgents)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether this session still has a running background shell/script job.</summary>
    public bool HasOutstandingBackgroundJobs(string sessionId) =>
        !string.IsNullOrEmpty(sessionId) && _backgroundJobTracker.HasOutstanding(sessionId);

    /// <summary>Whether this backend is compacting the session right now.</summary>
    public bool IsCompacting(string sessionId) =>
        !string.IsNullOrEmpty(sessionId) && _compactionsBySession.ContainsKey(sessionId);

    /// <summary>
    /// Hands one message to a session outside a turn: a running turn takes it at its next tool-batch boundary, an idle one
    /// gets it appended to its history (store and live instance alike) so its next turn reads it like a typed message.
    /// </summary>
    public Task AppendSessionMessageAsync(string sessionId, ChatMessage message, CancellationToken ct = default) =>
        _hostBySession.TryGetValue(sessionId, out var host)
            ? host.AppendSessionMessageAsync(sessionId, message, ct)
            : _sessions.AppendAsync(sessionId, message, null, ct);

    public string ReviewsDirectory => Path.Combine(_paths.UserDataDirectory, "reviews");

    public event Action<string>? TodoChanged;

    public event Action<string, string>? ReviewsChanged;

    /// <summary>Raised when a background title request named a session: the session id and the accepted title.</summary>
    public event Action<string, string>? SessionTitled;

    /// <summary>Raised after a pending receipt hand-over settled, so a window waiter can re-read live work.</summary>
    public event Action<string>? SessionLiveWorkSettled;

    /// <summary>
    /// Raised (on any thread) whenever a session's live work may have started or ended: a turn, a spawn, a receipt
    /// hand-over, a sub-agent run or a background job leaving the live set (a job can only start while its session
    /// already has work, so its start is already covered by a turn or a run). It is also raised whenever
    /// <see cref="SessionLiveWorkSettled"/> is, so a window that asks "is this session still running" subscribes to this
    /// one event only.
    /// </summary>
    public event Action<string>? SessionLiveWorkChanged;

    /// <summary>Raised after housekeeping archived sessions outside the window, so the sidebar can drop them.</summary>
    public event Action<IReadOnlyList<string>>? SessionsArchived;

    /// <summary>Raised after the model catalog refresh service updated the catalog or provider model lists.</summary>
    public event Action? ModelCatalogRefreshed;

    /// <summary>
    /// The window's live automation delivery seam: runs one automation turn inside the session's UI view (transcript,
    /// stop button, approval cards, unread state), or returns null when the window has no view of the session so the
    /// caller falls back to a backend-only turn.
    /// </summary>
    public Func<string, string, string, AgentDefinition?, IProgress<bool>?, CancellationToken, Task<MailboxResult?>>? AutomationTurnRunner { get; set; }

    /// <summary>
    /// Makes sure the session is known to the window (sidebar snapshot and tab) before an automation turn or child agent
    /// targets it; a window without it (headless runtime) runs through the backend only.
    /// </summary>
    public Func<string, CancellationToken, Task>? AutomationSessionVisibility { get; set; }

    public void NotifyModelCatalogRefreshed() => ModelCatalogRefreshed?.Invoke();

    public void MarkSessionOpenInUi(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        lock (_sessionHostLifecycleLock)
        {
            _uiOpenSessions[sessionId] = 0;
            if (_pendingHostReleases.TryGetValue(sessionId, out var reason) && reason == 1)
            {
                _pendingHostReleases.TryRemove(sessionId, out _);
            }
        }
    }

    public bool IsSessionOpenInUi(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        lock (_sessionHostLifecycleLock)
        {
            return _uiOpenSessions.ContainsKey(sessionId);
        }
    }

    public void MarkSessionClosedInUi(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        lock (_sessionHostLifecycleLock)
        {
            _uiOpenSessions.TryRemove(sessionId, out _);
            SetPendingHostReleaseLocked(sessionId, 1);
        }

        RetryPendingHostRelease(sessionId);
    }

    public void NotifySessionsArchivedExternally(IReadOnlyList<string> sessionIds)
    {
        if (sessionIds.Count == 0)
        {
            return;
        }

        for (var i = 0; i < sessionIds.Count; i++)
        {
            ReleaseSidebarSessionHosts(sessionIds[i]);
        }

        SessionsArchived?.Invoke(sessionIds);
    }

    public event Action<string>? PlanReviewPendingChanged;

    public event Action<ReviewCompletion>? ReviewCompleted;

    private void OnTodoStoreChanged(string sessionId)
    {
        TodoChanged?.Invoke(sessionId);
    }

    private void OnReviewStoreChanged(object? sender, ReviewChangedEventArgs e) => ReviewsChanged?.Invoke(e.WorkspacePath, e.SessionId);

    public HttpClient SpeechHttpClient => _httpClient;

    public ForgeProviderLoadResult LoadProviders() =>
        ForgeProviderConfigReader.Load(_paths.SettingsPath, _paths.UserDataDirectory);

    public Forge.App.Speech.ForgeSpeechConfigResult LoadSpeechConfig() =>
        ForgeProviderConfigReader.LoadSpeechConfig(_paths.SettingsPath, _paths.UserDataDirectory);

    public void ClearAgentHostCache()
    {
        List<(string SessionId, AgentHost Host)> removed = [];
        lock (_sessionHostLifecycleLock)
        {
            foreach (var key in _hostByKey.Keys.ToArray())
            {
                if (_hostByKey.TryRemove(key, out var host))
                {
                    _hostModels.TryRemove(key, out _);
                    removed.Add((SessionOfHostKey(key), host));
                }
            }
        }

        foreach (var (sessionId, host) in removed)
        {
            var current = _hostBySession.TryGetValue(sessionId, out var live) && ReferenceEquals(live, host);
            if (host.HasLiveSubAgents
                || (SurfaceOf(host)?.ActiveLeases ?? 0) > 0
                || (current && HasLiveWork(sessionId)))
            {
                // A host that still carries work stays alive and tracked after its cache key leaves, so live status,
                // sub-agent control and its own callbacks keep reaching it. It is disposed once it turns idle.
                lock (_sessionHostLifecycleLock)
                {
                    _detachedHosts[host] = sessionId;
                }

                continue;
            }

            lock (_sessionHostLifecycleLock)
            {
                _detachedHosts.Remove(host);
            }

            var wasCurrent = current && _hostBySession.TryGetValue(sessionId, out var still) && ReferenceEquals(still, host);
            ReleaseHostSurface(sessionId, host);
            host.Dispose();
            if (wasCurrent)
            {
                lock (_sessionHostLifecycleLock)
                {
                    if (_hostBySession.TryGetValue(sessionId, out var pointer) && ReferenceEquals(pointer, host))
                    {
                        _hostBySession.TryRemove(sessionId, out _);
                        _rootBySession.TryRemove(sessionId, out _);
                    }
                }
            }
        }

        ReleaseAllIdleDetachedHosts();
    }

    private AgentHost[] HostsForSession(string sessionId) =>
        !string.IsNullOrEmpty(sessionId) && _sessionHostSnapshots.TryGetValue(sessionId, out var hosts)
            ? hosts
            : [];

    private bool IsHostUnderSessionKeyLocked(string sessionId, AgentHost host)
    {
        var prefix = sessionId + "|";
        foreach (var pair in _hostByKey)
        {
            if (pair.Key.StartsWith(prefix, StringComparison.Ordinal) && ReferenceEquals(pair.Value, host))
            {
                return true;
            }
        }

        return false;
    }

    private void PublishSessionHostsLocked(string sessionId, HashSet<AgentHost> hosts)
    {
        if (hosts.Count == 0)
        {
            _sessionHostSnapshots.TryRemove(sessionId, out _);
            return;
        }

        var snapshot = new AgentHost[hosts.Count];
        hosts.CopyTo(snapshot);
        _sessionHostSnapshots[sessionId] = snapshot;
    }

    private void TrackHostLocked(string sessionId, AgentHost host)
    {
        if (!_sessionHosts.TryGetValue(sessionId, out var hosts))
        {
            hosts = new HashSet<AgentHost>(ReferenceEqualityComparer.Instance);
            _sessionHosts[sessionId] = hosts;
        }

        if (hosts.Add(host))
        {
            PublishSessionHostsLocked(sessionId, hosts);
        }
    }

    private void UntrackHostLocked(string sessionId, AgentHost host)
    {
        if (_sessionHosts.TryGetValue(sessionId, out var hosts) && hosts.Remove(host))
        {
            if (hosts.Count == 0)
            {
                _sessionHosts.Remove(sessionId);
            }

            PublishSessionHostsLocked(sessionId, hosts);
        }
    }

    private void ReleaseAllIdleDetachedHosts()
    {
        HashSet<string>? sessions = null;
        lock (_sessionHostLifecycleLock)
        {
            foreach (var sessionId in _detachedHosts.Values)
            {
                (sessions ??= new HashSet<string>(StringComparer.Ordinal)).Add(sessionId);
            }
        }

        if (sessions is null)
        {
            return;
        }

        foreach (var sessionId in sessions)
        {
            ReleaseIdleDetachedHosts(sessionId);
        }
    }

    private AgentHost[] AllTrackedHosts()
    {
        List<AgentHost>? hosts = null;
        lock (_sessionHostLifecycleLock)
        {
            foreach (var set in _sessionHosts.Values)
            {
                foreach (var host in set)
                {
                    (hosts ??= []).Add(host);
                }
            }
        }

        return hosts is null ? [] : [.. hosts];
    }

    private void ReleaseIdleDetachedHosts(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        List<AgentHost>? toDispose = null;
        lock (_sessionHostLifecycleLock)
        {
            if (_detachedHosts.Count == 0)
            {
                return;
            }

            List<AgentHost>? candidates = null;
            foreach (var pair in _detachedHosts)
            {
                if (string.Equals(pair.Value, sessionId, StringComparison.Ordinal))
                {
                    (candidates ??= []).Add(pair.Key);
                }
            }

            if (candidates is null)
            {
                return;
            }

            foreach (var host in candidates)
            {
                if (!_detachedHosts.TryGetValue(host, out var owner) || !string.Equals(owner, sessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (host.HasLiveSubAgents || (SurfaceOf(host)?.ActiveLeases ?? 0) > 0)
                {
                    continue;
                }

                var isCurrent = _hostBySession.TryGetValue(sessionId, out var live) && ReferenceEquals(live, host);
                if (isCurrent && HasLiveWork(sessionId))
                {
                    continue;
                }

                _detachedHosts.Remove(host);
                UntrackHostLocked(sessionId, host);
                if (isCurrent)
                {
                    _hostBySession.TryRemove(sessionId, out _);
                    _rootBySession.TryRemove(sessionId, out _);
                }

                (toDispose ??= []).Add(host);
            }
        }

        if (toDispose is null)
        {
            return;
        }

        for (var i = 0; i < toDispose.Count; i++)
        {
            ReleaseHostSurface(sessionId, toDispose[i]);
            toDispose[i].Dispose();
        }
    }

    /// <summary>
    /// Disposes old hosts superseded by a newer host of the same session once they have no live child or active lease, and
    /// removes their stale cache keys. The current host and a host that is merely between leases are left alone.
    /// </summary>
    private void ReleaseIdleSupersededHosts(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        var hosts = HostsForSession(sessionId);
        if (hosts.Length == 0)
        {
            return;
        }

        List<AgentHost>? toDispose = null;
        lock (_sessionHostLifecycleLock)
        {
            foreach (var host in hosts)
            {
                if ((_hostBySession.TryGetValue(sessionId, out var live) && ReferenceEquals(live, host))
                    || !_sessionHosts.TryGetValue(sessionId, out var tracked)
                    || !tracked.Contains(host)
                    || host.HasLiveSubAgents
                    || (SurfaceOf(host)?.ActiveLeases ?? 0) > 0)
                {
                    continue;
                }

                var prefix = sessionId + "|";
                foreach (var key in _hostByKey.Keys)
                {
                    if (key.StartsWith(prefix, StringComparison.Ordinal)
                        && _hostByKey.TryGetValue(key, out var mapped)
                        && ReferenceEquals(mapped, host)
                        && _hostByKey.TryRemove(key, out _))
                    {
                        _hostModels.TryRemove(key, out _);
                    }
                }

                _detachedHosts.Remove(host);
                UntrackHostLocked(sessionId, host);
                (toDispose ??= []).Add(host);
            }
        }

        if (toDispose is null)
        {
            return;
        }

        for (var i = 0; i < toDispose.Count; i++)
        {
            ReleaseHostSurface(sessionId, toDispose[i]);
            toDispose[i].Dispose();
        }
    }

    private SessionHostLease? TryLeaseSessionHost(string sessionId, AgentHost host)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        lock (_sessionHostLifecycleLock)
        {
            if (!_sessionHosts.TryGetValue(sessionId, out var tracked) || !tracked.Contains(host))
            {
                return null;
            }

            var surface = SurfaceOf(host);
            if (surface is null)
            {
                return null;
            }

            surface.ActiveLeases++;
            return new SessionHostLease(this, sessionId, surface, host);
        }
    }

    private readonly struct SessionHostLease(ForgeBackendService owner, string sessionId, ForgeHostSurface? surface, AgentHost host) : IDisposable
    {
        public AgentHost Host => host;

        public void Dispose()
        {
            if (surface is null)
            {
                return;
            }

            lock (owner._sessionHostLifecycleLock)
            {
                if (surface.ActiveLeases > 0)
                {
                    surface.ActiveLeases--;
                }
            }

            owner.ReleaseIdleDetachedHosts(sessionId);
            owner.ReleaseIdleSupersededHosts(sessionId);
            owner.RetryPendingHostRelease(sessionId);
        }
    }

    public void TrimIdleHosts(string? activeSessionId)
    {
        foreach (var pair in _hostBySession)
        {
            var sessionId = pair.Key;
            var host = pair.Value;
            if (!IsSessionOpenInUi(sessionId) && !HasLiveWork(sessionId))
            {
                TryDisposeIdleSessionHosts(sessionId);
            }
            else
            {
                var keep = string.Equals(sessionId, activeSessionId, StringComparison.Ordinal) ? 1 : 0;
                host.TrimIdleSubAgents(keepPerSession: keep);
            }
        }

        foreach (var sessionId in _sessionHostSnapshots.Keys.ToArray())
        {
            ReleaseIdleSupersededHosts(sessionId);
        }

        ReleaseAllIdleDetachedHosts();

        foreach (var sessionId in _pendingHostReleases.Keys.ToArray())
        {
            RetryPendingHostRelease(sessionId);
        }
    }

    private SessionHostLease AcquireSessionHostLease(
        string sessionId,
        string hostKey,
        ForgeConfiguredModel model,
        string workspaceDir,
        bool gitEnabled)
    {
        while (true)
        {
            _hostModels[hostKey] = model;
            var candidate = _hostByKey.GetOrAdd(hostKey, _ => BuildAgentHost(hostKey, model, workspaceDir, sessionId, gitEnabled));
            List<AgentHost>? toDispose = null;
            ForgeHostSurface? surface;
            lock (_sessionHostLifecycleLock)
            {
                if (!_hostByKey.TryGetValue(hostKey, out var current) || !ReferenceEquals(current, candidate))
                {
                    continue;
                }

                TrackHostLocked(sessionId, candidate);
                surface = SurfaceOf(candidate);
                if (surface is not null)
                {
                    surface.ActiveLeases++;
                }

                var prefix = sessionId + "|";
                foreach (var key in _hostByKey.Keys)
                {
                    if (string.Equals(key, hostKey, StringComparison.Ordinal) || !key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (_hostByKey.TryGetValue(key, out var other)
                        && !ReferenceEquals(other, candidate)
                        && !other.HasLiveSubAgents
                        && (SurfaceOf(other)?.ActiveLeases ?? 0) == 0
                        && _hostByKey.TryRemove(key, out var removed))
                    {
                        UntrackHostLocked(sessionId, removed);
                        (toDispose ??= []).Add(removed);
                        _hostModels.TryRemove(key, out _);
                    }
                }

                if (_hostBySession.TryGetValue(sessionId, out var previous) && !ReferenceEquals(previous, candidate))
                {
                    _rootBySession.TryRemove(sessionId, out _);
                    if (!previous.HasLiveSubAgents
                        && (SurfaceOf(previous)?.ActiveLeases ?? 0) == 0
                        && (toDispose is null || !toDispose.Contains(previous)))
                    {
                        UntrackHostLocked(sessionId, previous);
                        (toDispose ??= []).Add(previous);
                    }
                    else
                    {
                        TrackHostLocked(sessionId, previous);
                        if (!IsHostUnderSessionKeyLocked(sessionId, previous))
                        {
                            _detachedHosts[previous] = sessionId;
                        }
                    }
                }

                _hostBySession[sessionId] = candidate;
            }

            if (toDispose is not null)
            {
                for (var i = 0; i < toDispose.Count; i++)
                {
                    ReleaseHostSurface(sessionId, toDispose[i]);
                    toDispose[i].Dispose();
                }
            }

            return new SessionHostLease(this, sessionId, surface, candidate);
        }
    }

    private static bool SameRootDefinition(AgentDefinition a, AgentDefinition b) =>
        string.Equals(a.Name, b.Name, StringComparison.Ordinal)
        && string.Equals(a.Description, b.Description, StringComparison.Ordinal)
        && string.Equals(a.Prompt, b.Prompt, StringComparison.Ordinal)
        && Equals(a.Model, b.Model)
        && Equals(a.Permissions, b.Permissions);

    /// <summary>The session a host cache key belongs to (the key is <c>session|provider|model|workspace</c>).</summary>
    private static string SessionOfHostKey(string hostKey)
    {
        var bar = hostKey.IndexOf('|', StringComparison.Ordinal);
        return bar < 0 ? hostKey : hostKey[..bar];
    }

    private Task RestoreHostSubAgentsOnceAsync(AgentHost host, string sessionId)
    {
        var lazy = _hostRestoreTasks.GetOrAdd(
            host,
            h => new Lazy<Task>(
                () => h.RestoreSubAgentIndexAsync(sessionId, CancellationToken.None),
                LazyThreadSafetyMode.ExecutionAndPublication));
        return lazy.Value;
    }

    /// <summary>
    /// The metadata every surface budgets and displays a model with: the catalogue snapshot, what the provider reported,
    /// the user's per-model override (window, output cap, prices) and the global
    /// <c>modelCatalog.defaultContextWindow</c>, resolved by the same rule the agent runtime uses. The answer is cached
    /// per catalogue write time and dropped by <see cref="ReloadCompactionPolicySettings"/> when a settings edit lands,
    /// so an edit reaches the composer gauge and the cost readout without waiting for another catalogue refresh.
    /// </summary>
    public ModelMetadata GetModelMetadata(ForgeConfiguredModel? model)
    {
        if (model is null || string.IsNullOrWhiteSpace(model.ModelId))
        {
            return ModelMetadata.Unknown;
        }

        var key = new ModelCatalogKey(
            model.ProviderId ?? string.Empty,
            model.ProviderLabel ?? string.Empty,
            model.ModelId);
        var (catalogWriteTime, _, view) = GetCachedModelCatalog();
        var table = CurrentModelMetadataTable(catalogWriteTime, view);
        lock (_modelCatalogLock)
        {
            if (table.Resolved.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var resolved = table.Resolve(model.ProviderId ?? string.Empty, model.ProviderLabel ?? string.Empty, model.ModelId);
        lock (_modelCatalogLock)
        {
            table.Resolved[key] = resolved;
        }

        return resolved;
    }

    private ModelMetadataTable CurrentModelMetadataTable(DateTime catalogWriteTime, ModelCatalogView? view)
    {
        // Nothing here stats a file per call: the catalogue's write time and view come from the cache the caller has
        // already refreshed, and an edit to settings.json or provider-models.json arrives through
        // ReloadCompactionPolicySettings (the settings window's save path), which drops this table outright.
        lock (_modelCatalogLock)
        {
            if (_modelMetadataTable is { } current && current.CatalogWriteTimeUtc == catalogWriteTime)
            {
                return current;
            }
        }

        var providers = new Dictionary<string, ForgeEditableProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in ForgeSettingsStore.ListEditableProviders(_paths.SettingsPath, _paths.UserDataDirectory))
        {
            providers[provider.Id] = provider;
        }

        var table = new ModelMetadataTable(
            catalogWriteTime,
            view,
            providers,
            _paths.UserDataDirectory,
            ForgeModelWindow.ReadDefault(_paths.SettingsPath));
        lock (_modelCatalogLock)
        {
            _modelMetadataTable = table;
        }

        return table;
    }

    /// <summary>
    /// The inputs the model metadata rule reads, snapshotted together so one (catalogue, settings, probe) state answers
    /// every model question instead of re-reading files per model.
    /// </summary>
    private sealed class ModelMetadataTable(
        DateTime catalogWriteTimeUtc,
        ModelCatalogView? catalog,
        Dictionary<string, ForgeEditableProvider> providers,
        string dataDirectory,
        ForgeWindowDefault defaultWindow)
    {
        private readonly Dictionary<string, IReadOnlyDictionary<string, ModelMetadata>> _probed = new(StringComparer.OrdinalIgnoreCase);
        private readonly Lock _probedLock = new();

        public DateTime CatalogWriteTimeUtc { get; } = catalogWriteTimeUtc;

        public Dictionary<ModelCatalogKey, ModelMetadata> Resolved { get; } = [];

        public ModelMetadata Resolve(string providerId, string providerLabel, string modelId)
        {
            providers.TryGetValue(providerId, out var provider);
            ForgeModelMetaOverride? overridden = null;
            if (provider?.ModelMeta is { } meta && meta.TryGetValue(modelId, out var entry))
            {
                overridden = entry;
            }

            var snapshot = catalog is null
                ? ModelMetadata.Unknown
                : catalog.Lookup(provider?.PresetId, providerId, providerLabel, modelId);
            Probed(providerId).TryGetValue(modelId, out var reported);
            var resolved = ModelMetadataResolver.Resolve(
                modelId,
                snapshot,
                reported,
                ForgeModelWindow.OverrideMetadata(overridden));
            return ForgeModelWindow.Apply(resolved, overridden?.ContextWindow is > 0, defaultWindow).Metadata;
        }

        private IReadOnlyDictionary<string, ModelMetadata> Probed(string providerId)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                return EmptyProbe;
            }

            lock (_probedLock)
            {
                if (!_probed.TryGetValue(providerId, out var table))
                {
                    table = ForgeProviderProbe.ReadCachedModelMetadata(dataDirectory, providerId);
                    _probed[providerId] = table;
                }

                return table;
            }
        }

        private static readonly Dictionary<string, ModelMetadata> EmptyProbe = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// The thinking steps the app accepts for one model on one provider: what an ACP agent reported for the model (its own
    /// thought levels), else the built-in table, else the fetched model catalog. Every surface asks this one question, so the
    /// reasoning dial, the settings picker, the agent defaults, the models tool and spawn_agent's clamp cannot drift apart.
    /// </summary>
    public IReadOnlyList<ThinkingEffort> ResolveThinkingSteps(
        string? modelId,
        string? providerId,
        string? providerLabel,
        bool isAcp = false)
    {
        var providerSteps = isAcp
            ? ForgeProviderProbe.ReadCachedAcpThinkingSteps(_paths.UserDataDirectory, providerId ?? string.Empty, modelId)
            : null;
        var (_, _, view) = GetCachedModelCatalog();
        var catalogSteps = view?.ReasoningStepsFor(null, providerId, providerLabel, modelId);
        return ThinkingLevels.Resolve(modelId, providerSteps, catalogSteps);
    }

    public Task<TokenUsage> LoadSessionTokenUsageAsync(string sessionId, long beforeSeq, CancellationToken ct) =>
        _sessions.GetTokenUsageAsync(sessionId, beforeSeq, ct);

    public async Task<ForgeSessionUsageSeed> LoadSessionUsageSeedAsync(
        string sessionId,
        IReadOnlyList<StoredMessage> fallbackMessages,
        IReadOnlyList<TurnMetric> cachedMetrics,
        IReadOnlyList<CompactionRecord> cachedCompactions,
        bool metricsKnown,
        CancellationToken ct = default)
    {
        var cumulative = TokenUsage.Empty;
        try
        {
            cumulative = await _sessions.GetTokenUsageAsync(sessionId, long.MaxValue, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("session.usage", $"token usage for session '{sessionId}' could not be read: {exception.Message}", exception);
        }

        var toolCalls = 0;
        var callsByName = new Dictionary<string, int>(StringComparer.Ordinal);
        IReadOnlyList<ToolCallCount>? toolCallRows = null;
        try
        {
            toolCallRows = await _sessions.ToolCallsAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("session.usage", $"tool call counts for session '{sessionId}' could not be read: {exception.Message}", exception);
        }

        if (toolCallRows is { Count: > 0 })
        {
            for (var i = 0; i < toolCallRows.Count; i++)
            {
                var entry = toolCallRows[i];
                if (entry.Calls <= 0)
                {
                    continue;
                }

                toolCalls += entry.Calls;
                if (!string.IsNullOrEmpty(entry.Name))
                {
                    callsByName[entry.Name] = callsByName.TryGetValue(entry.Name, out var prev)
                        ? prev + entry.Calls
                        : entry.Calls;
                }
            }
        }
        else
        {
            for (var i = 0; i < fallbackMessages.Count; i++)
            {
                var msg = fallbackMessages[i].Message;
                if (msg.Role != MessageRole.Assistant)
                {
                    continue;
                }

                for (var c = 0; c < msg.Content.Count; c++)
                {
                    if (msg.Content[c] is not ToolCallBlock call)
                    {
                        continue;
                    }

                    toolCalls++;
                    if (!string.IsNullOrEmpty(call.Name))
                    {
                        callsByName[call.Name] = callsByName.TryGetValue(call.Name, out var prev) ? prev + 1 : 1;
                    }
                }
            }
        }

        var lastContextTokens = 0;
        StoredMessage? anchor = null;
        for (var i = fallbackMessages.Count - 1; i >= 0; i--)
        {
            if (fallbackMessages[i].Message.Role == MessageRole.Assistant
                && fallbackMessages[i].Usage is { InputTokens: > 0 })
            {
                anchor = fallbackMessages[i];
                break;
            }
        }

        if (anchor is not null)
        {
            var compactedAfterAnchor = false;
            for (var i = 0; i < cachedCompactions.Count; i++)
            {
                if (cachedCompactions[i].Status == CompactionStatus.Completed && cachedCompactions[i].Seq > anchor.Seq)
                {
                    compactedAfterAnchor = true;
                    break;
                }
            }

            if (!compactedAfterAnchor)
            {
                var usage = anchor.Usage!.Value;
                lastContextTokens = (int)Math.Min(int.MaxValue, (long)usage.InputTokens + usage.OutputTokens);
            }
        }

        var turnCount = 0;
        long totalDurationMs = 0;
        long maxMetricLastSeq = 0;
        int? spillCount = null;
        long? spillBytes = null;
        var hasMetricsTable = false;
        try
        {
            hasMetricsTable = await HasTurnMetricsAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("session.usage", $"turn metrics availability for session '{sessionId}' could not be read: {exception.Message}", exception);
        }

        if (hasMetricsTable && !metricsKnown)
        {
            try
            {
                cachedMetrics = await _turnMetrics.ListAsync(sessionId, ct).ConfigureAwait(false);
                metricsKnown = true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("session.usage", $"turn metrics for session '{sessionId}' could not be read: {exception.Message}", exception);
            }
        }

        if (hasMetricsTable && metricsKnown)
        {
            var spillCountKnown = true;
            var spillBytesKnown = true;
            long spillCountSum = 0;
            long spillBytesSum = 0;
            for (var i = 0; i < cachedMetrics.Count; i++)
            {
                var metric = cachedMetrics[i];
                turnCount++;
                if (metric.EndedAt > metric.StartedAt)
                {
                    totalDurationMs += (long)(metric.EndedAt - metric.StartedAt).TotalMilliseconds;
                }

                if (metric.LastSeq is { } lastSeq && lastSeq > maxMetricLastSeq)
                {
                    maxMetricLastSeq = lastSeq;
                }

                if (metric.SpillCount is { } count)
                {
                    spillCountSum += count;
                }
                else
                {
                    spillCountKnown = false;
                }

                if (metric.SpillBytes is { } bytes)
                {
                    spillBytesSum += bytes;
                }
                else
                {
                    spillBytesKnown = false;
                }
            }

            if (spillCountKnown)
            {
                spillCount = (int)Math.Min(int.MaxValue, spillCountSum);
            }

            if (spillBytesKnown)
            {
                spillBytes = spillBytesSum;
            }
        }
        else if (_turnCheckpoints is { } checkpointStore)
        {
            try
            {
                var checkpoints = await checkpointStore.ListAsync(sessionId, ct).ConfigureAwait(false);
                for (var i = 0; i < checkpoints.Count; i++)
                {
                    var checkpoint = checkpoints[i];
                    if (checkpoint.Turn <= 0)
                    {
                        continue;
                    }

                    turnCount++;
                    if (checkpoint.EndedAt is { } ended && ended > checkpoint.StartedAt)
                    {
                        totalDurationMs += (long)(ended - checkpoint.StartedAt).TotalMilliseconds;
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("session.usage", $"turn checkpoints for session '{sessionId}' could not be read: {exception.Message}", exception);
            }
        }

        return new ForgeSessionUsageSeed(
            cumulative,
            toolCalls,
            spillCount,
            spillBytes,
            turnCount,
            totalDurationMs,
            lastContextTokens,
            callsByName,
            maxMetricLastSeq);
    }

    private (DateTime WriteTimeUtc, ModelCatalogSnapshot? Snapshot, ModelCatalogView? View) GetCachedModelCatalog()
    {
        var path = Path.Combine(_paths.UserDataDirectory, "model-catalog.json");
        var writeTime = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        lock (_modelCatalogLock)
        {
            if (_modelCatalogLoaded && writeTime == _modelCatalogWriteTimeUtc)
            {
                return (_modelCatalogWriteTimeUtc, _modelCatalogSnapshot, _modelCatalogView);
            }
        }

        var snapshot = writeTime != DateTime.MinValue ? LoadModelCatalog(_paths.UserDataDirectory) : null;
        var view = snapshot is not null ? ModelCatalogView.Create(snapshot) : null;
        lock (_modelCatalogLock)
        {
            _modelCatalogWriteTimeUtc = writeTime;
            _modelCatalogSnapshot = snapshot;
            _modelCatalogView = view;
            _modelCatalogLoaded = true;
            return (writeTime, snapshot, view);
        }
    }

    private static ModelCatalogSnapshot? LoadModelCatalog(string userDataDirectory)
    {
        var path = Path.Combine(userDataDirectory, "model-catalog.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            return ModelCatalogJson.TryRead(bytes, out var snapshot, out _) ? snapshot : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<ForgeProjectSnapshot>> LoadProjectsAndSessionsAsync(CancellationToken ct = default) =>
        (await LoadProjectsAndSessionsWithStaleAsync(reuseStaleGitState: false, ct).ConfigureAwait(false)).Snapshots;

    public async Task<ForgeSidebarLoadResult> LoadProjectsAndSessionsWithStaleAsync(
        bool reuseStaleGitState,
        CancellationToken ct = default)
    {
        await EnsureStartupRecoveryAsync(ct).ConfigureAwait(false);
        var projects = await _projects.ListAsync(ct).ConfigureAwait(false);
        if (projects.Count == 0)
        {
            var defaultName = Path.GetFileName(_paths.WorkspaceDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(defaultName))
            {
                defaultName = "Workspace";
            }

            var added = await _projects.AddAsync(_paths.WorkspaceDirectory, defaultName, ProjectKind.Repository, ct).ConfigureAwait(false);
            projects = [added];
        }

        var readState = new SidebarGitReadState(reuseStaleGitState);
        var snapshots = await BuildProjectSnapshotsAsync(projects, readState, ct).ConfigureAwait(false);
        return new ForgeSidebarLoadResult(snapshots, readState.UsedStale);
    }

    public async Task<SessionInfo> CreateSessionAsync(ProjectInfo project, string? title = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var sessionTitle = string.IsNullOrWhiteSpace(title)
            ? Loc.Instance.Format("backend.defaultSessionTitle", DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture))
            : title.Trim();
        var req = new SessionCreate(project.RootPath, sessionTitle)
        {
            ProjectId = project.Id,
            WorktreePath = project.Kind == ProjectKind.General ? null : project.RootPath,
        };
        return await _sessions.CreateAsync(req, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, ProjectInfo? Project, string Message)> AddProjectAsync(string rootPath, string? name = null, CancellationToken ct = default)
    {
        var trimmed = (rootPath ?? string.Empty).Trim();
        if (trimmed.Length == 0 || !Directory.Exists(trimmed))
        {
            return (false, null, Loc.Instance.Format("backend.directoryMissing", trimmed));
        }

        try
        {
            var fullPath = Path.GetFullPath(trimmed);
            var displayName = string.IsNullOrWhiteSpace(name)
                ? Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : name.Trim();
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = "Workspace";
            }

            var project = await _projects.AddAsync(fullPath, displayName, ProjectKind.Repository, ct).ConfigureAwait(false);
            return (true, project, Loc.Instance.Format("backend.projectAdded", project.Name));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, Loc.Instance.Format("backend.addProjectFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, ProjectInfo? Project, string Message)> CloneAndAddProjectAsync(
        string url,
        string parentDirectory,
        string projectName,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var trimmedUrl = (url ?? string.Empty).Trim();
        var trimmedParent = (parentDirectory ?? string.Empty).Trim();
        var trimmedName = (projectName ?? string.Empty).Trim();
        if (trimmedUrl.Length == 0)
        {
            return (false, null, Loc.Instance["backend.clone.urlRequired"]);
        }

        if (trimmedParent.Length == 0 || !Path.IsPathRooted(trimmedParent))
        {
            return (false, null, Loc.Instance["backend.parentDirectoryInvalid"]);
        }

        if (trimmedName.Length == 0 || trimmedName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmedName is "." or "..")
        {
            return (false, null, Loc.Instance["backend.projectNameInvalid"]);
        }

        string destination;
        try
        {
            destination = Path.GetFullPath(Path.Combine(trimmedParent, trimmedName));
            if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            {
                return (false, null, Loc.Instance.Format("backend.destinationNotEmpty", destination));
            }

            Directory.CreateDirectory(trimmedParent);
            await _git.CloneAsync(
                trimmedUrl,
                destination,
                new GitCloneOptions
                {
                    OnProgress = progress =>
                    {
                        var pct = progress.Percent is { } p ? $" {p}%" : string.Empty;
                        var detail = string.IsNullOrEmpty(progress.Detail) ? string.Empty : " · " + progress.Detail;
                        onProgress?.Invoke($"{progress.Phase}{pct}{detail}");
                    },
                },
                ct).ConfigureAwait(false);

            var project = await _projects.AddAsync(destination, trimmedName, ProjectKind.Repository, ct).ConfigureAwait(false);
            return (true, project, Loc.Instance.Format("backend.projectClonedAdded", project.Name));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, Loc.Instance.Format("backend.cloneFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, ProjectInfo? Project, string Message)> CreateNewGitProjectAsync(
        string parentDirectory,
        string projectName,
        CancellationToken ct = default)
    {
        var trimmedParent = (parentDirectory ?? string.Empty).Trim();
        var trimmedName = (projectName ?? string.Empty).Trim();
        if (trimmedParent.Length == 0 || !Path.IsPathRooted(trimmedParent))
        {
            return (false, null, Loc.Instance["backend.parentDirectoryInvalid"]);
        }

        if (trimmedName.Length == 0 || trimmedName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmedName is "." or "..")
        {
            return (false, null, Loc.Instance["backend.projectNameInvalid"]);
        }

        var createdHere = false;
        string destination;
        try
        {
            destination = Path.GetFullPath(Path.Combine(trimmedParent, trimmedName));
            if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            {
                return (false, null, Loc.Instance.Format("backend.destinationNotEmpty", destination));
            }

            createdHere = !Directory.Exists(destination);
            Directory.CreateDirectory(destination);
            var init = await _git.RunAsync(destination, ["init"], ct).ConfigureAwait(false);
            if (!init.Success)
            {
                var err = !string.IsNullOrWhiteSpace(init.StandardError) ? init.StandardError.Trim() : init.StandardOutput.Trim();
                await GitCli.DeleteTreeQuietlyAsync(destination, keepRoot: !createdHere).ConfigureAwait(false);
                return (false, null, Loc.Instance.Format("backend.gitInitFailed", err));
            }

            var project = await _projects.AddAsync(destination, trimmedName, ProjectKind.Repository, ct).ConfigureAwait(false);
            return (true, project, Loc.Instance.Format("backend.projectCreatedAdded", project.Name));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, Loc.Instance.Format("backend.createProjectFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> RemoveProjectAsync(string projectId, CancellationToken ct = default)
    {
        try
        {
            await _projects.RemoveAsync(projectId, ct).ConfigureAwait(false);
            return (true, Loc.Instance["backend.projectRemoved"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.removeProjectFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> RenameProjectAsync(string projectId, string newName, CancellationToken ct = default)
    {
        var trimmed = (newName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return (false, Loc.Instance["backend.projectNameEmpty"]);
        }

        try
        {
            var renamed = await _projects.RenameAsync(projectId, trimmed, ct).ConfigureAwait(false);
            return renamed ? (true, Loc.Instance.Format("backend.projectRenamed", trimmed)) : (false, Loc.Instance["backend.projectNotFound"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    public async Task<SessionInfo> CreateGeneralSessionAsync(string? title = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(_paths.GeneralWorkspaceDirectory);
        ProjectInfo? general = null;
        await _generalProjectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var projects = await _projects.ListAsync(ct).ConfigureAwait(false);
            for (var i = 0; i < projects.Count; i++)
            {
                if (projects[i].Kind == ProjectKind.General)
                {
                    general = projects[i];
                    break;
                }
            }

            general ??= await _projects.AddAsync(_paths.GeneralWorkspaceDirectory, Loc.Instance["skills.root.regular"], ProjectKind.General, ct).ConfigureAwait(false);
        }
        finally
        {
            _generalProjectLock.Release();
        }

        var sessionTitle = string.IsNullOrWhiteSpace(title)
            ? Loc.Instance.Format("project.sessionTitle.general", DateTime.Now.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture))
            : title.Trim();
        var scratch = CreateGeneralScratchFolder(general.RootPath, sessionTitle);
        var req = new SessionCreate(scratch, sessionTitle)
        {
            ProjectId = general.Id,
        };
        return await _sessions.CreateAsync(req, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string Message)> RenameSessionAsync(string sessionId, string newTitle, CancellationToken ct = default)
    {
        var trimmed = (newTitle ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return (false, Loc.Instance["backend.sessionTitleEmpty"]);
        }

        try
        {
            await _sessions.RenameAsync(sessionId, trimmed, ct).ConfigureAwait(false);
            return (true, Loc.Instance.Format("backend.sessionRenamed", trimmed));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> ArchiveSessionAsync(string sessionId, CancellationToken ct = default)
    {
        try
        {
            await _sessionReverts.UndoAsync(sessionId, ct).ConfigureAwait(false);
            await _sessions.SetStatusAsync(sessionId, SessionStatus.Archived, ct).ConfigureAwait(false);
            ReleaseSidebarSessionHosts(sessionId);
            return (true, Loc.Instance["backend.sessionArchived"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string Message, bool SessionMissing)> RestoreSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var rebuilt = false;
        try
        {
            var current = await _sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
            if (current is null)
            {
                return (false, ForgeSidebarText.RemoveChanged(), true);
            }

            if (current.Status == SessionStatus.Active)
            {
                return (true, Loc.Instance["backend.sessionAlreadyActive"], false);
            }

            var projects = await _projects.ListAsync(ct).ConfigureAwait(false);
            ProjectInfo? project = null;
            if (current.ProjectId is { Length: > 0 } projectId)
            {
                for (var i = 0; i < projects.Count; i++)
                {
                    if (string.Equals(projects[i].Id, projectId, StringComparison.Ordinal))
                    {
                        project = projects[i];
                        break;
                    }
                }
            }

            var directory = current.WorktreePath ?? current.WorkspacePath;
            if (!Directory.Exists(directory))
            {
                var (ok, error) = await RebuildRestoreDirectoryAsync(directory, project, current.Branch, ct).ConfigureAwait(false);
                if (!ok)
                {
                    return (false, error!, false);
                }

                rebuilt = true;
            }
            else
            {
                var block = await RestoreBlockAsync(current, project, ct).ConfigureAwait(false);
                if (block is not null)
                {
                    return (false, block, false);
                }
            }

            var restored = false;
            string? activateError = null;
            try
            {
                restored = await _sessions.ActivateAsync(sessionId, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                activateError = exception.Message;
            }

            if (!restored)
            {
                return (false, rebuilt
                    ? activateError is null
                        ? ForgeSidebarText.RestoreNotActivatedCancelled()
                        : ForgeSidebarText.RestoreNotActivated(activateError)
                    : activateError ?? ForgeSidebarText.RemoveChanged(), false);
            }

            return (true, rebuilt && project is { Kind: ProjectKind.Repository }
                ? ForgeSidebarText.RestoreRebuiltWorktree(directory)
                : Loc.Instance["backend.sessionRestored"], false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message, false);
        }
        finally
        {
            if (rebuilt)
            {
                InvalidateSidebarGitState();
            }
        }
    }

    public async Task<(bool Ok, string Message)> DeleteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var current = await _sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        if (current is null)
        {
            return (false, ForgeSidebarText.RemoveChanged());
        }

        if (current.Status == SessionStatus.Active)
        {
            return (false, ForgeSidebarText.RemoveArchiveFirst());
        }

        try
        {
            await _sessionReverts.UndoAsync(sessionId, ct).ConfigureAwait(false);
            var (_, warning, error) = await PurgeSidebarSessionAsync(current, ct).ConfigureAwait(false);
            if (error is not null)
            {
                return (false, error);
            }

            return (true, warning ?? string.Empty);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var reason = ex is OperationCanceledException ? ForgeSidebarText.Cancelled() : ex.Message;
            return (false, ForgeSidebarText.PurgeFailed(current.Title, reason));
        }
    }

    public static (bool Ok, string Message) RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (false, Loc.Instance["backend.pathEmpty"]);
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows())
            {
                if (Directory.Exists(fullPath))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = fullPath,
                        UseShellExecute = true,
                    });
                }
                else if (File.Exists(fullPath))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = "/select,\"" + fullPath + "\"",
                        UseShellExecute = true,
                    });
                }
                else
                {
                    return (false, Loc.Instance.Format("backend.directoryOrFileMissing", fullPath));
                }
            }
            else
            {
                var target = File.Exists(fullPath) ? Path.GetDirectoryName(fullPath) ?? fullPath : fullPath;
                if (!Directory.Exists(target))
                {
                    return (false, Loc.Instance.Format("backend.directoryMissing", target));
                }

                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
            }

            return (true, Loc.Instance.Format("backend.revealedInFileManager", fullPath));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (false, Loc.Instance.Format("backend.openFileManagerFailed", ex.Message));
        }
    }

    public static (bool Ok, string Message) OpenInVsCode(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (false, Loc.Instance["backend.targetPathEmpty"]);
        }

        if (ResolvedVsCode.Value is not { Length: > 0 } executable)
        {
            return (false, Loc.Instance["backend.vscodeNotFound"]);
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(executable)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add(path);
            System.Diagnostics.Process.Start(psi);
            return (true, Loc.Instance.Format("backend.openedInVsCode", path));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            Forge.Logging.ForgeLog.Warn("shell.open", $"could not open '{path}' in VS Code: {ex.Message}");
            return (false, Loc.Instance.Format("backend.launchVsCodeFailed", ex.Message));
        }
    }

    public async Task<IReadOnlyList<StoredMessage>> LoadSessionMessagesAsync(string sessionId, int maxMessages = 500, CancellationToken ct = default)
    {
        var page = await _sessions.ReadTailAsync(sessionId, long.MaxValue, maxMessages, ct).ConfigureAwait(false);
        return page.Messages;
    }

    public Task<SessionSearchResult> SearchSessionsAsync(SessionSearchQuery query, CancellationToken ct = default) =>
        _sessions.SearchSessionsAsync(query, ct);

    public async Task<IReadOnlyList<TurnMetric>> LoadSessionTurnMetricsAsync(string sessionId, CancellationToken ct = default)
    {
        try
        {
            return await _turnMetrics.ListAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("turn-metrics", $"reading turn metrics for session '{sessionId}' failed: {exception.Message}", exception);
            return [];
        }
    }

    public async Task<StoredMessage?> ReadMessageAsync(string sessionId, long seq, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(sessionId) || seq <= 0)
        {
            return null;
        }

        await foreach (var message in _sessions.ReadAsync(sessionId, seq, seq, ct).ConfigureAwait(false))
        {
            // Attachment previews and draft restore read one stored row and need its inline payload; history itself keeps
            // only the lightweight media reference.
            return message with { Message = MediaPayloads.Materialize(_sessions, message.Message, ct) };
        }

        return null;
    }

    public async Task<long> AppendMessageAsync(string sessionId, ChatMessage message, string? modelKey = null, CancellationToken ct = default)
    {
        var seq = await _sessions.AppendAsync(sessionId, message, usage: null, ct, modelKey).ConfigureAwait(false);
        _rootBySession.TryRemove(sessionId, out _);
        return seq;
    }

    /// <summary>
    /// Reads one backward page of a session (messages, metrics, compactions, and the newest replayable completed boundary)
    /// with the alignment rule: a page that lands inside a turn is moved back to the turn's opening user message.
    /// </summary>
    public async Task<ForgeSessionPageLoad> LoadSessionPageAsync(
        string sessionId,
        long beforeSeq = long.MaxValue,
        int maxMessages = 100,
        long? turnsAboveBeforeSeq = null,
        IReadOnlyList<TurnMetric>? cachedMetrics = null,
        CancellationToken ct = default)
    {
        await SettleStaleCompactionsForReadAsync(sessionId, beforeSeq, ct).ConfigureAwait(false);
        IReadOnlyList<TurnMetric> metrics;
        var metricsKnown = true;
        if (cachedMetrics is not null)
        {
            metrics = cachedMetrics;
        }
        else
        {
            try
            {
                metrics = await _turnMetrics.ListAsync(sessionId, ct).ConfigureAwait(false);
                metricsKnown = await HasTurnMetricsAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("turn-metrics", $"reading turn metrics for session '{sessionId}' failed: {exception.Message}", exception);
                metrics = [];
                metricsKnown = false;
            }
        }

        var ends = new List<TurnMetric>(metrics.Count);
        for (var i = 0; i < metrics.Count; i++)
        {
            if (metrics[i].LastSeq is > 0)
            {
                ends.Add(metrics[i]);
            }
        }

        ends.Sort(static (a, b) => a.LastSeq!.Value.CompareTo(b.LastSeq!.Value));

        var page = await _sessions.ReadTailAsync(sessionId, beforeSeq, maxMessages, turnsAboveBeforeSeq, ct).ConfigureAwait(false);
        page = await AlignPageToOpeningTurnAsync(sessionId, page, ends, ct).ConfigureAwait(false);

        var compactions = page.Messages.Count == 0
            ? (IReadOnlyList<CompactionRecord>)[]
            : await _sessions.GetCompactionSummariesAsync(sessionId, page.Messages[0].Seq, beforeSeq, ct).ConfigureAwait(false);
        long? latestCompleted = null;
        if (beforeSeq == long.MaxValue)
        {
            // Prime the session's active-compaction resolution when the session opens, so scrolling older pages only reads
            // this cache instead of resolving the model credentials and the latest full compaction row again.
            latestCompleted = await ResolveActiveCompactionSeqAsync(sessionId, metrics, ct).ConfigureAwait(false);
        }
        else
        {
            for (var i = 0; i < compactions.Count; i++)
            {
                if (compactions[i].Status == CompactionStatus.Completed)
                {
                    latestCompleted = await ResolveActiveCompactionSeqAsync(sessionId, metrics, ct).ConfigureAwait(false);
                    break;
                }
            }
        }

        return new ForgeSessionPageLoad(page, metrics, compactions, latestCompleted, metricsKnown);
    }

    /// <summary>
    /// Opening a session without live work must not leave a crashed process's Running compaction row marked active: only
    /// the first page read settles the session's still-running rows, and only while neither this backend nor another live
    /// process holds a claim on the session. The store's status-guarded update leaves a compaction completed meanwhile intact.
    /// </summary>
    private async Task SettleStaleCompactionsForReadAsync(string sessionId, long beforeSeq, CancellationToken ct)
    {
        if (beforeSeq != long.MaxValue
            || string.IsNullOrEmpty(sessionId)
            || HasActiveTurn(sessionId)
            || _compactionsBySession.ContainsKey(sessionId)
            || HasLiveSubAgents(sessionId))
        {
            return;
        }

        var claims = await _sessions.ListRunClaimsAsync(ct).ConfigureAwait(false);
        foreach (var claim in claims)
        {
            if (claim.Owner.IsAlive()
                && (string.Equals(claim.Scope, sessionId, StringComparison.Ordinal)
                    || string.Equals(claim.Target, sessionId, StringComparison.Ordinal)))
            {
                return;
            }
        }

        await _sessions.SettleRunningCompactionsAsync(sessionId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The completed compaction the session's current model and credential actually replay. A text checkpoint always
    /// replays; a provider-native window only replays for the provider/model/credential that produced it, so the marker
    /// must follow the same rule the history loader uses instead of only taking the newest completed row.
    /// </summary>
    private async Task<long?> ResolveActiveCompactionSeqAsync(
        string sessionId,
        IReadOnlyList<TurnMetric> metrics,
        CancellationToken ct)
    {
        var latestSeq = await _sessions.GetLatestCompletedCompactionSeqAsync(sessionId, ct).ConfigureAwait(false);
        if (latestSeq is null)
        {
            _activeCompactionSeqCache.TryRemove(sessionId, out _);
            return null;
        }

        var (resolutionKey, session) = await BuildReplayResolutionKeyAsync(sessionId, metrics, ct).ConfigureAwait(false);
        if (_activeCompactionSeqCache.TryGetValue(sessionId, out var cached)
            && cached.LatestSeq == latestSeq.Value
            && string.Equals(cached.ResolutionKey, resolutionKey, StringComparison.Ordinal))
        {
            return cached.ActiveSeq;
        }

        var latest = await _sessions.GetLatestCompletedCompactionAsync(sessionId, ct).ConfigureAwait(false);
        if (latest is null)
        {
            _activeCompactionSeqCache.TryRemove(sessionId, out _);
            return null;
        }

        var model = ResolveReplayModel(sessionId, session, metrics);
        if (model is not null
            && string.IsNullOrEmpty(model.ProviderId)
            && !string.IsNullOrEmpty(latest.Model)
            && string.Equals(model.Model, latest.Model, StringComparison.Ordinal))
        {
            // An automation definition naming only a model lets the provider follow the model; when no configured provider
            // matched, the native record's own provider is the one that produced the window being checked.
            model = model with { ProviderId = latest.ProviderId };
        }

        long? active;
        if (string.IsNullOrEmpty(latest.NativeJson))
        {
            active = latest.Seq;
        }
        else if (model is null)
        {
            // A text checkpoint replays without any model or credential; only native windows need them.
            var allText = await _sessions.GetCompactionsAsync(sessionId, ct).ConfigureAwait(false);
            active = null;
            for (var index = allText.Count - 1; index >= 0; index--)
            {
                if (allText[index].Status == CompactionStatus.Completed
                    && string.IsNullOrEmpty(allText[index].NativeJson))
                {
                    active = allText[index].Seq;
                    break;
                }
            }
        }
        else
        {
            var credentialId = CreateModelRuntime().CredentialId(model);
            if (CompactionReplay.IsReplayable(latest, model, credentialId))
            {
                active = latest.Seq;
            }
            else
            {
                var all = await _sessions.GetCompactionsAsync(sessionId, ct).ConfigureAwait(false);
                active = CompactionReplay.LatestReplayableCompletedSeq(all, model, credentialId);
            }
        }

        _activeCompactionSeqCache[sessionId] = (latest.Seq, resolutionKey, active);
        return active;
    }

    private async Task<(string ResolutionKey, SessionInfo? Session)> BuildReplayResolutionKeyAsync(
        string sessionId,
        IReadOnlyList<TurnMetric> metrics,
        CancellationToken ct)
    {
        // A running turn uses the root definition it was launched with (for example an automation agent's explicit model).
        if (_activeTurnModelBySession.TryGetValue(sessionId, out var activeModel) && activeModel.Model.Length > 0)
        {
            return (string.Concat("active\u001f", ModelIdentity(activeModel)), null);
        }

        var session = await _sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        var key = new StringBuilder("session\u001f");
        key.Append(ModelIdentity(session?.Model));
        key.Append('\u001f').Append(session?.AutomationId ?? string.Empty);
        if (!string.IsNullOrEmpty(session?.AutomationId))
        {
            // Automation definitions are outside the session row: their config revision changes the explicit model.
            key.Append('\u001f').Append(_runtime.AutomationConfigRevision.ToString(CultureInfo.InvariantCulture));
        }

        key.Append('\u001f').Append(LatestMetricModelIdentity(metrics));
        return (key.ToString(), session);
    }

    private static string ModelIdentity(ModelSettings? model) =>
        model is null
            ? string.Empty
            : string.Concat(
                model.ProviderId,
                "\u001f",
                model.Model,
                "\u001f",
                ((int)model.Thinking).ToString(CultureInfo.InvariantCulture));

    private static string LatestMetricModelIdentity(IReadOnlyList<TurnMetric> metrics)
    {
        for (var index = metrics.Count - 1; index >= 0; index--)
        {
            var metric = metrics[index];
            if (!string.IsNullOrWhiteSpace(metric.Model))
            {
                return string.Concat(
                    metric.Provider,
                    "\u001f",
                    metric.Model,
                    "\u001f",
                    ((int)(metric.Effort ?? ThinkingEffort.Off)).ToString(CultureInfo.InvariantCulture));
            }
        }

        return string.Empty;
    }

    private ModelSettings? ResolveReplayModel(
        string sessionId,
        SessionInfo? session,
        IReadOnlyList<TurnMetric> metrics)
    {
        if (_activeTurnModelBySession.TryGetValue(sessionId, out var activeModel) && activeModel.Model.Length > 0)
        {
            return activeModel;
        }

        // An automation session whose definition pins a model always replays that explicit model, even before/after a run.
        if (session?.AutomationId is { Length: > 0 } automationId &&
            _runtime.EnsureAutomationRuntime().ExplicitModelForAutomation(automationId) is { Model.Length: > 0 } automationModel)
        {
            return automationModel;
        }

        if (session?.Model is { Model.Length: > 0 } stored)
        {
            return stored;
        }

        for (var index = metrics.Count - 1; index >= 0; index--)
        {
            var metric = metrics[index];
            if (!string.IsNullOrWhiteSpace(metric.Model))
            {
                return new ModelSettings(
                    Model: metric.Model,
                    Thinking: metric.Effort ?? ThinkingEffort.Off,
                    ProviderId: metric.Provider);
            }
        }

        var loaded = LoadProviders();
        if (loaded.Models.Count == 0)
        {
            return null;
        }

        var configured = loaded.Models[Math.Clamp(loaded.DefaultModelIndex, 0, loaded.Models.Count - 1)];
        if (!configured.IsConfigured)
        {
            for (var index = 0; index < loaded.Models.Count; index++)
            {
                if (loaded.Models[index].IsConfigured)
                {
                    configured = loaded.Models[index];
                    break;
                }
            }
        }

        return new ModelSettings(
            Model: configured.ModelId,
            Thinking: configured.DefaultThinking,
            ProviderId: configured.ProviderId);
    }

    private async Task<SessionPage> AlignPageToOpeningTurnAsync(
        string sessionId,
        SessionPage page,
        IReadOnlyList<TurnMetric> sortedMetrics,
        CancellationToken ct)
    {
        if (page.Messages.Count == 0 || page.Messages[0].Message.Role != MessageRole.User || sortedMetrics.Count == 0)
        {
            return page;
        }

        var first = page.Messages[0].Seq;
        var landedIn = -1;
        for (var i = 0; i < sortedMetrics.Count; i++)
        {
            if (sortedMetrics[i].LastSeq!.Value >= first)
            {
                landedIn = i;
                break;
            }
        }

        if (landedIn < 0)
        {
            return page;
        }

        var spanStart = landedIn == 0 ? 1 : sortedMetrics[landedIn - 1].LastSeq!.Value + 1;
        if (spanStart >= first)
        {
            return page;
        }

        var prefix = new List<StoredMessage>();
        await foreach (var stored in _sessions.ReadAsync(sessionId, spanStart, first - 1, ct).ConfigureAwait(false))
        {
            prefix.Add(stored);
        }

        if (prefix.Count == 0 || prefix[0].Message.Role != MessageRole.User)
        {
            return page;
        }

        var messages = new List<StoredMessage>(prefix.Count + page.Messages.Count);
        messages.AddRange(prefix);
        messages.AddRange(page.Messages);
        long insideTurns = 0;
        for (var i = 0; i < prefix.Count; i++)
        {
            var m = prefix[i].Message;
            if (m.Role == MessageRole.User && m.Kind is not (MessageKind.Shell or MessageKind.LocationSwitched))
            {
                insideTurns++;
            }
        }

        return page with
        {
            Messages = messages,
            TurnsBefore = Math.Max(0, page.TurnsBefore - insideTurns),
            HasMore = spanStart > 1,
        };
    }

    public async Task<IReadOnlyList<SessionInfo>> LoadChildSessionsAsync(string parentSessionId, CancellationToken ct = default)
    {
        var rows = await _sessions.QueryAsync(new SessionQuery { ParentSessionId = parentSessionId }, ct).ConfigureAwait(false);
        return rows;
    }

    /// <summary>One session's row, for a delivery that arrives for a session the window has never opened.</summary>
    public Task<SessionInfo?> LoadSessionAsync(string sessionId, CancellationToken ct = default) =>
        _sessions.GetSessionAsync(sessionId, ct);

    public Task<IReadOnlyList<SessionInboxItem>> LoadInboxAsync(string sessionId, CancellationToken ct = default) =>
        ((ISessionInboxStore)_sessions).ListInboxAsync(sessionId, ct);

    public Task<SessionInboxEnqueueResult> EnqueueInboxAsync(SessionInboxItem item, CancellationToken ct = default) =>
        ((ISessionInboxStore)_sessions).EnqueueAsync(item, ct);

    public Task<bool> RemoveInboxAsync(string itemId, CancellationToken ct = default) =>
        ((ISessionInboxStore)_sessions).RemoveAsync(itemId, ct);

    public Task<bool> CancelInboxAsync(string sessionId, string itemId, CancellationToken ct = default) =>
        ((ISessionInboxStore)_sessions).CancelAsync(sessionId, itemId, ct);

    public Task<bool> ChangeInboxDeliveryAsync(string sessionId, string itemId, SessionInboxDelivery delivery, CancellationToken ct = default) =>
        ((ISessionInboxStore)_sessions).ChangeDeliveryAsync(sessionId, itemId, delivery, ct);

    public Task<IReadOnlyList<RestorableSubAgent>> LoadSubAgentStatesAsync(string rootSessionId, CancellationToken ct = default) =>
        _sessions.LoadSubAgentStatesAsync(rootSessionId, ct);

    /// <summary>The scheduler's agent id for the child session's live run; null when no run of it is in flight in this process.</summary>
    public string? LiveAgentIdForChildSession(string rootSessionId, string childSessionId)
    {
        if (string.IsNullOrEmpty(rootSessionId) || string.IsNullOrEmpty(childSessionId))
        {
            return null;
        }

        var hosts = HostsForSession(rootSessionId);
        for (var i = 0; i < hosts.Length; i++)
        {
            if (hosts[i].SubAgents.LiveAgentIdForSession(childSessionId) is { } liveAgentId)
            {
                return liveAgentId;
            }
        }

        return null;
    }

    /// <summary>
    /// The live status of the child named by its child session id (or, when that is unknown, its agent id) across every host
    /// that belongs to the root session; null when no run of it is in flight.
    /// </summary>
    public SubAgentStatus? LiveSubAgentStatus(string rootSessionId, string? childSessionId, string? agentId = null)
    {
        if (string.IsNullOrEmpty(rootSessionId))
        {
            return null;
        }

        var hosts = HostsForSession(rootSessionId);
        for (var i = 0; i < hosts.Length; i++)
        {
            var scheduler = hosts[i].SubAgents;
            if (!string.IsNullOrEmpty(childSessionId)
                && scheduler.LiveStatusFor(childSessionId) is { } bySession)
            {
                return bySession;
            }

            if (!string.IsNullOrEmpty(agentId)
                && scheduler.LiveStatusFor(agentId) is { } byAgent)
            {
                return byAgent;
            }
        }

        return null;
    }

    /// <summary>
    /// What a sub-agent row rebuilt from storage may say about the child's run. The scheduler's live run comes first (with the
    /// agent id that run's events name); without one the child's stored state row says whether a run was left unfinished, and
    /// the last recorded turn decides the outcome. The message tail never decides for a child with a state row: a turn still
    /// running ends its stored history with a tool call, and a finished child can receive later synthetic notices.
    /// </summary>
    public async Task<SubAgentRestore> DeriveSubAgentStateAsync(string rootSessionId, string childSessionId, CancellationToken ct = default)
    {
        if (LiveAgentIdForChildSession(rootSessionId, childSessionId) is { } liveAgentId)
        {
            return new SubAgentRestore(SubAgentRestoreState.Running, liveAgentId);
        }

        if (!await HasTurnMetricsAsync().ConfigureAwait(false))
        {
            // A database from before turn metrics records no ending at all: nothing may be claimed.
            return new SubAgentRestore(SubAgentRestoreState.Unknown, null);
        }

        var lastSeq = await _sessions.LastSeqAsync(childSessionId, ct).ConfigureAwait(false);
        var metrics = await _turnMetrics.ListAsync(childSessionId, ct).ConfigureAwait(false);
        var state = await _sessions.FindSubAgentStateAsync(rootSessionId, childSessionId, ct).ConfigureAwait(false);
        return new SubAgentRestore(
            ForgeSubAgentRestore.Decide(live: false, state?.State, metrics.Count > 0 ? metrics[^1] : null, lastSeq),
            LiveAgentId: null);
    }

    /// <summary>Reads the stored arguments JSON of a tool call from its assistant message.</summary>
    public Task<string?> ReadToolArgumentsAsync(string sessionId, long seq, string callId, CancellationToken ct = default) =>
        Task.Run(
            async () =>
            {
                await foreach (var stored in _sessions.ReadAsync(sessionId, seq, seq, ct).ConfigureAwait(false))
                {
                    foreach (var block in stored.Message.Content)
                    {
                        if (block is ToolCallBlock call && string.Equals(call.Id, callId, StringComparison.Ordinal))
                        {
                            return call.ArgumentsJson;
                        }
                    }
                }

                return null;
            },
            ct);

    /// <summary>Reads the flattened result text of a tool call from its tool message.</summary>
    public Task<string?> ReadToolResultAsync(string sessionId, long seq, string callId, CancellationToken ct = default) =>
        Task.Run(
            async () =>
            {
                await foreach (var stored in _sessions.ReadAsync(sessionId, seq, seq, ct).ConfigureAwait(false))
                {
                    foreach (var block in stored.Message.Content)
                    {
                        if (block is ToolResultBlock result && string.Equals(result.CallId, callId, StringComparison.Ordinal))
                        {
                            return result.Content;
                        }
                    }
                }

                return null;
            },
            ct);

    /// <summary>Reads one reasoning block of a stored assistant message.</summary>
    public Task<string?> ReadThinkingAsync(string sessionId, long seq, int blockIndex, CancellationToken ct = default) =>
        Task.Run(
            async () =>
            {
                await foreach (var stored in _sessions.ReadAsync(sessionId, seq, seq, ct).ConfigureAwait(false))
                {
                    var seen = 0;
                    foreach (var block in stored.Message.Content)
                    {
                        if (block is ThinkingBlock thinking && thinking.Text.Length > 0)
                        {
                            if (seen == blockIndex)
                            {
                                return thinking.Text;
                            }

                            seen++;
                        }
                    }
                }

                return null;
            },
            ct);

    public void ResolveQuestion(string questionId, UserQuestionResponse response) =>
        _questionHandler.Resolve(questionId, response);

    public void CancelPendingQuestions() => _questionHandler.CancelPending();

    /// <summary>Cancels the active turn's pending background sub-agents and root loop of one session.</summary>
    public void StopSubAgent(string sessionId, string agentId, string? reason = null)
    {
        var hosts = HostsForSession(sessionId);
        for (var i = 0; i < hosts.Length; i++)
        {
            if (hosts[i].SubAgentControl.Stop(agentId, reason ?? "stopped by user") == SubAgentControlResult.Accepted)
            {
                return;
            }
        }
    }

    public SubAgentControlResult SteerSubAgent(string sessionId, string agentId, string instruction) =>
        RouteSubAgentControl(sessionId, host => host.SubAgentControl.Steer(agentId, instruction));

    public SubAgentControlResult FollowUpSubAgent(string sessionId, string agentId, string instruction) =>
        RouteSubAgentControl(sessionId, host => host.SubAgentControl.FollowUp(agentId, instruction));

    private SubAgentControlResult RouteSubAgentControl(string sessionId, Func<AgentHost, SubAgentControlResult> action)
    {
        var hosts = HostsForSession(sessionId);
        var finished = false;
        for (var i = 0; i < hosts.Length; i++)
        {
            var result = action(hosts[i]);
            if (result == SubAgentControlResult.Accepted)
            {
                return result;
            }

            if (result == SubAgentControlResult.AlreadyFinished)
            {
                finished = true;
            }
        }

        return finished ? SubAgentControlResult.AlreadyFinished : SubAgentControlResult.NotFound;
    }

    private const string ForkNoticeText = """
        <fork-notice>
        This conversation is a fork of another conversation, copied up to the previous message. The original conversation keeps going on its own and may be active right now, as may other forks of it.
        - Work started before the fork belongs to the original: background subagents, background shells, schedules, and follow-ups promised there. Their results and notifications go to the original, never here, and you can't continue those subagents. Don't wait for them, redo them, or report their results as yours; if it matters, check what already happened (files, git, PRs, CI).
        - Files, repositories, branches and external services are shared with the original. Before changing something the original was working on (its uncommitted changes, branches, worktrees, PRs, deploys, messages), check its current state, and put work that diverges from it on a new branch or worktree.
        - Otherwise work normally: new tasks need no extra checks, branches or questions.
        - If it's unclear whether this fork or the original should do something, ask.
        </fork-notice>
        """;

    private async Task<SessionInfo> RequireActiveMainSessionAsync(string sessionId, string notActiveKey, CancellationToken ct)
    {
        var current = await _sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        if (current is null || current.Status != SessionStatus.Active || current.ParentSessionId is not null)
        {
            throw new InvalidOperationException(Loc.Instance[notActiveKey]);
        }

        return current;
    }

    private async Task<StoredMessage?> FindStoredMessageAsync(string sessionId, long seq, CancellationToken ct)
    {
        await foreach (var message in _sessions.ReadAsync(sessionId, seq, seq, ct).ConfigureAwait(false))
        {
            return message;
        }

        return null;
    }

    /// <summary>Forks a session strictly before <paramref name="boundarySeq"/> (long.MaxValue = whole history).</summary>
    public async Task<SessionInfo> ForkSessionAsync(SessionInfo source, long boundarySeq, string title, CancellationToken ct = default)
    {
        var current = await _sessions.GetSessionAsync(source.Id, ct).ConfigureAwait(false);
        if (current is null)
        {
            throw new InvalidOperationException(Loc.Instance["backend.fork.sessionMissing"]);
        }

        if (current.Status != SessionStatus.Active || current.ParentSessionId is not null)
        {
            throw new InvalidOperationException(Loc.Instance["session.message.forkNotActive"]);
        }

        if (HasLiveWork(current.Id))
        {
            throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
        }

        if (await _sessionReverts.GetStagedAsync(current.Id, ct).ConfigureAwait(false) is not null)
        {
            throw new InvalidOperationException(Loc.Instance["session.message.forkPendingRevert"]);
        }

        if (boundarySeq != long.MaxValue)
        {
            var boundary = await FindStoredMessageAsync(current.Id, boundarySeq, ct).ConfigureAwait(false);
            if (boundary is null || boundary.Message.Role != MessageRole.User ||
                boundary.Message.Kind is not (MessageKind.Standard or MessageKind.Skill))
            {
                throw new InvalidOperationException(Loc.Instance["session.message.forkBoundaryInvalid"]);
            }
        }

        if (!_forkingSessions.TryAdd(current.Id, 0))
        {
            throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
        }

        NotifySessionLiveWorkChanged(current.Id);

        try
        {
            var create = new SessionCreate(current.WorkspacePath, title)
            {
                ProjectId = current.ProjectId,
                WorktreePath = current.WorktreePath,
                Branch = current.Branch,
                WorkingDirectory = current.WorkingDirectory,
                Model = current.Model,
                AgentKind = current.AgentKind,
                ForkSessionId = current.Id,
                ForkBoundarySeq = boundarySeq,
            };
            var created = await _sessions.CreateAsync(create, ct).ConfigureAwait(false);
            try
            {
                var copied = await _sessions.CopyHistoryBeforeAsync(current.Id, created.Id, boundarySeq, ct).ConfigureAwait(false);
                if (!copied)
                {
                    throw new InvalidOperationException(Loc.Instance["backend.fork.sessionMissing"]);
                }

                var renamed = await _sessions.RenameAsync(created.Id, title, ct).ConfigureAwait(false);
                if (!renamed)
                {
                    throw new InvalidOperationException(Loc.Instance["backend.fork.renameFailed"]);
                }

                await _sessions.AppendAsync(
                    created.Id,
                    ChatMessage.Synthetic(
                        ForkNoticeText,
                        description: Loc.Instance["session.message.forkNotice"],
                        source: SyntheticSources.Fork),
                    null,
                    ct).ConfigureAwait(false);
                return created with { Title = title, TitleSource = SessionTitleSource.User };
            }
            catch
            {
                try
                {
                    await _sessions.SoftDeleteAsync([created.Id], CancellationToken.None).ConfigureAwait(false);
                    await _sessions.PurgeAsync(created.Id, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
                {
                    Forge.Logging.ForgeLog.Warn("fork", $"failed fork '{created.Id}' could not be removed: {cleanup.Message}");
                }

                throw;
            }
        }
        finally
        {
            _forkingSessions.TryRemove(current.Id, out _);
            NotifySessionLiveWorkSettled(current.Id);
        }
    }

    /// <summary>Stages a rewind of a session at <paramref name="fromSeq"/>; nothing is deleted until it is committed.</summary>
    public async Task StageRevertAsync(string sessionId, long fromSeq, int fromTurn, CancellationToken ct = default)
    {
        var current = await RequireActiveMainSessionAsync(sessionId, "session.message.revertNotActive", ct).ConfigureAwait(false);
        if (HasLiveWork(current.Id))
        {
            throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
        }

        var target = await FindStoredMessageAsync(current.Id, fromSeq, ct).ConfigureAwait(false);
        if (target is null || target.Message.Role != MessageRole.User ||
            target.Message.Kind is not (MessageKind.Standard or MessageKind.Skill))
        {
            throw new InvalidOperationException(Loc.Instance["session.message.revertTargetInvalid"]);
        }

        var boundaryTurn = fromTurn;
        foreach (var metric in await _turnMetrics.ListAsync(current.Id, ct).ConfigureAwait(false))
        {
            if (metric.LastSeq is { } lastSeq && lastSeq >= fromSeq)
            {
                boundaryTurn = metric.Turn;
                break;
            }
        }

        await _sessionReverts.StageAsync(current.Id, fromSeq, boundaryTurn, ct).ConfigureAwait(false);
    }

    /// <summary>Commits a staged rewind: deletes the stored messages at/after the staged position and clears the stage row.</summary>
    public async Task<bool> CommitRevertAsync(string sessionId, CancellationToken ct = default)
    {
        var current = await RequireActiveMainSessionAsync(sessionId, "session.message.revertNotActive", ct).ConfigureAwait(false);
        if (HasLiveWork(current.Id))
        {
            throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
        }

        var committed = await _sessionReverts.CommitAsync(current.Id, ct).ConfigureAwait(false);
        if (committed)
        {
            // The live root still holds the deleted tail; drop it so the next turn or compaction reloads from the store.
            _rootBySession.TryRemove(sessionId, out _);
            ReleaseAcpHandlesForSession(sessionId);
        }

        return committed;
    }

    public async Task<bool> UndoRevertAsync(string sessionId, CancellationToken ct = default)
    {
        var current = await _sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        if (current is null)
        {
            return false;
        }

        if (HasLiveWork(current.Id))
        {
            throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
        }

        return await _sessionReverts.UndoAsync(current.Id, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteSessionTailAsync(string sessionId, long fromSeq, int fromTurn, CancellationToken ct = default)
    {
        var deleted = await _sessions.DeleteTurnAsync(sessionId, fromSeq, fromTurn, ct).ConfigureAwait(false);
        if (deleted)
        {
            _rootBySession.TryRemove(sessionId, out _);
        }

        return deleted;
    }

    public Task<IReadOnlyList<TodoItem>> LoadTodosAsync(string sessionId, CancellationToken ct = default) =>
        _todos.ListAsync(sessionId, ct);

    public Task<TodoItem> AddTodoAsync(string sessionId, string title, CancellationToken ct = default) =>
        _todos.AddAsync(new TodoAddRequest(sessionId, title, Note: null, AfterId: null, Origin: TodoOrigin.User), ct);

    public async Task ToggleTodoStatusAsync(string sessionId, TodoItem item, CancellationToken ct = default)
    {
        var next = item.Status == TodoStatus.Done ? TodoStatus.Pending : TodoStatus.Done;
        var outcome = await _todos.UpdateAsync(item.Id, title: null, status: next, note: item.Note, ct).ConfigureAwait(false);
        if (outcome is null)
        {
            return;
        }

        if (next == TodoStatus.Done)
        {
            StepCommitResult? commit = null;
            if (item.Status == TodoStatus.InProgress)
            {
                commit = await _stepCommitter.CommitStepAsync(outcome.Item, ct).ConfigureAwait(false);
                await DropStepReviewVerdictsAsync(sessionId, PathFallbackStepIds(commit, outcome.Item.Id), ct).ConfigureAwait(false);
            }

            if (commit is not { Outcome: StepCommitOutcome.Failed or StepCommitOutcome.Skipped })
            {
                await TryTriggerAutoStepReviewFromPanelAsync(sessionId, item.Id, ct).ConfigureAwait(false);
            }
        }
        else
        {
            // A done item toggled back drops any stale window left by an interrupted commit; the review watermark stays.
            await _stepCommitter.StepRemovedAsync(outcome.Item, ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> DeleteTodoAsync(string sessionId, string todoId, CancellationToken ct = default)
    {
        var items = await _todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        var item = items.FirstOrDefault(candidate => string.Equals(candidate.Id, todoId, StringComparison.Ordinal));
        if (item is null || !await _todos.RemoveAsync(todoId, ct).ConfigureAwait(false))
        {
            return false;
        }

        await _stepCommitter.StepRemovedAsync(item, ct).ConfigureAwait(false);
        var workspace = await ReviewWorkspaceOfSessionAsync(sessionId, ct).ConfigureAwait(false);
        await RunReviewMutationAsync(
                workspace,
                async () =>
                {
                    foreach (var host in HostsForSession(sessionId))
                    {
                        await host.ForgetStepReviewAsync(sessionId, todoId, ct).ConfigureAwait(false);
                    }

                    await _reviews.DeleteStepVerdictAsync(sessionId, todoId, ct).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
        return true;
    }

    public Task<IReadOnlyList<TodoGroup>> LoadTodoGroupsAsync(string sessionId, CancellationToken ct = default) =>
        _todos.ListGroupsAsync(sessionId, ct);

    public Task<PlanSummary?> LoadPlanSummaryAsync(string sessionId, CancellationToken ct = default) =>
        _todos.GetPlanSummaryAsync(sessionId, ct);

    public Task<PlanSummary> SavePlanSummaryAsync(string sessionId, string text, CancellationToken ct = default) =>
        _todos.SetPlanSummaryAsync(sessionId, text, ct);

    public async Task<(bool Ok, string Message)> RetryTodoCommitAsync(
        string sessionId,
        string todoId,
        CancellationToken ct = default)
    {
        TodoItem? item = null;
        var items = await _todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].Id, todoId, StringComparison.Ordinal))
            {
                item = items[i];
                break;
            }
        }

        if (item is null)
        {
            return (false, Loc.Instance["backend.todo.notFound"]);
        }

        if (item.Status != TodoStatus.Done && string.IsNullOrWhiteSpace(item.CommitError))
        {
            return (false, Loc.Instance["backend.todo.notDone"]);
        }

        var result = await _stepCommitter.CommitStepAsync(item, ct).ConfigureAwait(false);
        await DropStepReviewVerdictsAsync(sessionId, PathFallbackStepIds(result, item.Id), ct).ConfigureAwait(false);
        if (result.Outcome is StepCommitOutcome.Committed or StepCommitOutcome.NoChanges)
        {
            await TryTriggerAutoStepReviewFromPanelAsync(sessionId, item.Id, ct).ConfigureAwait(false);
        }

        return result.Outcome switch
        {
            StepCommitOutcome.Committed => (true, Loc.Instance.Format("backend.todo.committed", ShortCommit(result.CommitId))),
            StepCommitOutcome.NoChanges when result.ChangePathsAttached => (true, Loc.Instance["backend.todo.pathsAttached"]),
            StepCommitOutcome.NoChanges => (true, Loc.Instance["backend.todo.noChanges"]),
            StepCommitOutcome.Failed => (false, Loc.Instance.Format("backend.commitFailed", result.Message)),
            _ => (false, result.Message),
        };
    }

    private static IReadOnlyList<string> PathFallbackStepIds(StepCommitResult result, string currentStepId)
    {
        var ids = new List<string>(result.PathFallbackStepIds);
        if (result.ChangePathsAttached && !ids.Contains(currentStepId, StringComparer.Ordinal))
        {
            ids.Add(currentStepId);
        }

        return ids;
    }

    private async Task DropStepReviewVerdictsAsync(string sessionId, IReadOnlyList<string> stepIds, CancellationToken ct)
    {
        if (stepIds.Count == 0)
        {
            return;
        }

        var workspace = await ReviewWorkspaceOfSessionAsync(sessionId, ct).ConfigureAwait(false);
        await RunReviewMutationAsync(
                workspace,
                async () =>
                {
                    var hosts = HostsForSession(sessionId);
                    for (var index = 0; index < stepIds.Count; index++)
                    {
                        var stepId = stepIds[index];
                        if (hosts.Length > 0)
                        {
                            foreach (var host in hosts)
                            {
                                await host.DropStepReviewVerdictAsync(sessionId, stepId, ct).ConfigureAwait(false);
                            }
                        }

                        var rows = await _reviews.GetStepVerdictsAsync(sessionId, ct).ConfigureAwait(false);
                        foreach (var row in rows)
                        {
                            if (string.Equals(row.StepId, stepId, StringComparison.Ordinal)
                                && row.Verdict != (int)ReviewVerdict.Unstructured)
                            {
                                await _reviews.SaveStepVerdictAsync(
                                        row with
                                        {
                                            Verdict = (int)ReviewVerdict.Unstructured,
                                            CommitId = null,
                                            ReviewedShas = null,
                                        },
                                        ct)
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                },
                ct)
            .ConfigureAwait(false);
    }

    private static string ShortCommit(string? commitId) =>
        string.IsNullOrEmpty(commitId) ? string.Empty : commitId.Length <= 7 ? commitId : commitId[..7];

    public async Task<IReadOnlyList<ReviewComment>> LoadReviewsAsync(string workspacePath, string sessionId, CancellationToken ct = default)
    {
        var comments = await _reviews.QueryAsync(
            new ReviewQuery
            {
                WorkspacePath = workspacePath,
                SessionId = sessionId,
                Limit = int.MaxValue,
            },
            ct).ConfigureAwait(false);
        return await ForgeReviewSupport.MarkStaleAsync(_reviews, _todos, workspacePath, sessionId, comments, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ReviewComment>> LoadReviewDraftsAsync(
        string workspacePath,
        string sessionId,
        CancellationToken ct = default) =>
        _reviews.GetDraftsAsync(workspacePath, sessionId, ct);

    public Task<IReadOnlyList<FileBlockingCount>> LoadOpenReviewBlockingAsync(
        string workspacePath,
        string sessionId,
        CancellationToken ct = default) =>
        ForgeReviewSupport.OpenBlockingByFileAsync(_reviews, _todos, workspacePath, sessionId, ct);

    public Task<IReadOnlyList<ReviewMark>> LoadReviewMarksAsync(string workspacePath, string sessionId, CancellationToken ct = default) =>
        _reviews.GetMarksAsync(workspacePath, sessionId, ct);

    public async Task SetReviewedMarkAsync(
        string workspacePath,
        string sessionId,
        string filePath,
        string fingerprint,
        bool viewed,
        CancellationToken ct = default)
    {
        if (viewed)
        {
            await RunReviewMutationAsync(
                workspacePath,
                () => _reviews.SetMarkAsync(workspacePath, sessionId, ReviewMarkKind.Viewed, filePath, fingerprint, ct),
                ct).ConfigureAwait(false);
        }
        else
        {
            await RunReviewMutationAsync(
                workspacePath,
                async () => { _ = await _reviews.ClearMarkAsync(workspacePath, sessionId, ReviewMarkKind.Viewed, filePath, fingerprint, ct).ConfigureAwait(false); },
                ct).ConfigureAwait(false);
        }
    }

    public async Task<ReviewComment> AddReviewDraftAsync(
        string workspacePath,
        string sessionId,
        string filePath,
        int lineStart,
        int lineEnd,
        string body,
        CancellationToken ct = default)
    {
        var start = Math.Max(1, lineStart);
        var end = Math.Max(start, lineEnd);
        var lines = ReadWorktreeLines(workspacePath, filePath);
        DiffAnchor? anchor = null;
        if (lines is { Length: > 0 })
        {
            end = Math.Min(end, lines.Length);
            start = Math.Min(start, end);
            anchor = ForgeReviewTextAnchors.Create(filePath, lines[(start - 1)..end], start);
        }

        string? stepId = null;
        var items = await _todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Status == TodoStatus.InProgress)
            {
                stepId = items[i].Id;
                break;
            }
        }

        return await RunReviewMutationAsync(
            workspacePath,
            () => _reviews.AddAsync(
                new NewReviewComment
                {
                    WorkspacePath = workspacePath,
                    SessionId = sessionId,
                    FilePath = filePath,
                    NewLineStart = start,
                    NewLineEnd = end,
                    Body = body,
                    Anchor = anchor,
                    StepId = stepId,
                },
                ct),
            ct).ConfigureAwait(false);
    }

    public async Task<bool> ResolveReviewAsync(long id, bool resolved, CancellationToken ct = default)
    {
        var workspace = await ReviewWorkspaceOfIdAsync(id, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(
            workspace,
            () => resolved
                ? _reviews.ResolveAsync(id, "user", ct)
                : _reviews.SetResolvedAsync(id, false, ct),
            ct).ConfigureAwait(false);
    }

    public async Task<bool> DismissReviewAsync(long id, CancellationToken ct = default)
    {
        var workspace = await ReviewWorkspaceOfIdAsync(id, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(workspace, () => _reviews.DismissAsync(id, ct), ct).ConfigureAwait(false);
    }

    public async Task<bool> AdjudicateReviewAsync(long id, bool accept, CancellationToken ct = default)
    {
        var workspace = await ReviewWorkspaceOfIdAsync(id, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(workspace, () => _reviews.AdjudicateAsync(id, accept, ct), ct).ConfigureAwait(false);
    }

    public async Task<bool> AnswerReviewAsync(long id, CancellationToken ct = default)
    {
        var workspace = await ReviewWorkspaceOfIdAsync(id, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(workspace, () => _reviews.AnswerAsync(id, ct), ct).ConfigureAwait(false);
    }

    public async Task<int> ArchiveReviewsAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        var workspaces = await ReviewWorkspaceOfIdsAsync(ids, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(workspaces, () => _reviews.ArchiveAsync(ids, ct), ct).ConfigureAwait(false);
    }

    public async Task<int> DeleteDraftReviewsAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        var workspaces = await ReviewWorkspaceOfIdsAsync(ids, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(workspaces, () => _reviews.DeleteDraftsAsync(ids, ct), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReviewComment>> MarkReviewsSentAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        var workspaces = await ReviewWorkspaceOfIdsAsync(ids, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(workspaces, () => _reviews.MarkSentAsync(ids, ct), ct).ConfigureAwait(false);
    }

    public async Task<int> RestoreReviewDraftsAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        var workspaces = await ReviewWorkspaceOfIdsAsync(ids, ct).ConfigureAwait(false);
        return await RunReviewMutationAsync(workspaces, () => _reviews.RestoreDraftsAsync(ids, ct), ct).ConfigureAwait(false);
    }

    public static Task<IReadOnlyList<long>> LoadOutdatedRegionIdsAsync(
        string workspacePath,
        IReadOnlyList<ReviewComment> comments,
        CancellationToken ct = default) =>
        ForgeReviewSupport.OutdatedRegionIdsAsync(workspacePath, comments, ct);

    public async Task<ReviewDispatch?> BuildReviewDispatchAsync(
        string workspacePath,
        string sessionId,
        string filePath,
        IReadOnlyList<long> ids,
        CancellationToken ct = default)
    {
        var drafts = await _reviews.GetDraftsAsync(workspacePath, sessionId, ct).ConfigureAwait(false);
        var wanted = new HashSet<long>(ids);
        var selected = new List<long>(ids.Count);
        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            if (wanted.Contains(draft.Id)
                && string.Equals(draft.FilePath, filePath, StringComparison.Ordinal))
            {
                selected.Add(draft.Id);
            }
        }

        if (selected.Count == 0)
        {
            return null;
        }

        var lines = ReadWorktreeLines(workspacePath, filePath);
        string? Quote(ReviewComment comment) => QuoteLines(lines, comment);
        var dispatcher = new ReviewDispatcher(_reviews);
        return await dispatcher
            .BuildSelectedAsync(selected, liveQuote: lines is null ? null : Quote, ct: ct)
            .ConfigureAwait(false);
    }

    private const long MaxReviewQuoteFileBytes = 2 * 1024 * 1024;
    private const int ReviewQuoteContextLines = 2;

    private static string[]? ReadWorktreeLines(string workspacePath, string filePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        try
        {
            var root = Path.GetFullPath(workspacePath);
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, filePath.Replace('/', Path.DirectorySeparatorChar)));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(prefix, comparison))
            {
                return null;
            }

            var info = new FileInfo(full);
            if (!info.Exists || info.Length > MaxReviewQuoteFileBytes)
            {
                return null;
            }

            return File.ReadAllLines(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? QuoteLines(string[]? lines, ReviewComment comment)
    {
        if (lines is null || lines.Length == 0 || comment.Region is not null || comment.Side != ReviewCommentSide.Worktree
            || comment.NewLineStart < 1)
        {
            return null;
        }

        var start = Math.Clamp(comment.NewLineStart - ReviewQuoteContextLines, 1, lines.Length);
        var end = Math.Clamp(Math.Max(comment.NewLineStart, comment.NewLineEnd) + ReviewQuoteContextLines, start, lines.Length);
        return string.Join('\n', lines[(start - 1)..end]);
    }

    public Task<IReadOnlyList<string>> LoadSessionReplyTextsAsync(string sessionId, CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            var texts = new List<string>();
            await foreach (var stored in _sessions.ReadAsync(sessionId, 1, null, ct).ConfigureAwait(false))
            {
                if (stored.Message.Role != MessageRole.Assistant)
                {
                    continue;
                }

                foreach (var block in stored.Message.Content)
                {
                    if (block is TextBlock text && text.Text.Length > 0)
                    {
                        texts.Add(text.Text);
                    }
                }
            }

            return (IReadOnlyList<string>)texts;
        }, ct);

    public async Task<(bool Ok, string Message)> StageAllAsync(string workingDirectory, CancellationToken ct = default)
    {
        try
        {
            var res = await _git.RunAsync(workingDirectory, ["add", "-A"], ct).ConfigureAwait(false);
            return res.ExitCode == 0
                ? (true, Loc.Instance["backend.stagedAll"])
                : (false, Loc.Instance.Format("backend.stageAllFailed", (string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError).Trim()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.stageAllFailed", ex.Message));
        }
    }

    private static readonly string[] DefaultBranchCandidates = ["main", "master"];
    private static readonly ITrashService SharedTrash = TrashService.CreateDefault();

    public async Task<ForgeGitChangeSnapshot> LoadGitChangesAsync(string workingDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new ForgeGitChangeSnapshot(null, [], Loc.Instance["backend.workspaceMissing"]);
        }

        try
        {
            var scope = await ResolveGitRepoScopeAsync(workingDirectory, ct).ConfigureAwait(false);
            if (scope is null)
            {
                return new ForgeGitChangeSnapshot(null, [], null, HasRepository: false);
            }

            var statusTask = _git.GetBranchStatusAsync(workingDirectory, ct);
            var entriesTask = _git.GetStatusAsync(workingDirectory, includeUntracked: true, ct);
            var remotesTask = _git.RunAsync(workingDirectory, ["remote"], ct);
            var defaultBranchTask = ResolveDefaultBranchAsync(workingDirectory, ct);
            var conflictTask = _git.GetConflictStateAsync(workingDirectory, ct);
            await Task.WhenAll(statusTask, entriesTask, remotesTask, defaultBranchTask, conflictTask).ConfigureAwait(false);

            var status = statusTask.Result;
            var entries = entriesTask.Result;
            var remotesRes = remotesTask.Result;
            var defaultBranch = defaultBranchTask.Result;
            var conflict = conflictTask.Result;
            var visibleEntries = FilterAndStripGitEntries(entries, scope.Prefix);
            var (fileChanges, head) = await BuildUncommittedFileChangesAsync(workingDirectory, scope, entries, ct).ConfigureAwait(false);
            var hasRemote = remotesRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(remotesRes.StandardOutput);
            var ahead = status.Ahead ?? 0;
            var behind = status.Behind ?? 0;
            if (status.Upstream is null && !status.IsDetached && !string.IsNullOrWhiteSpace(defaultBranch) && !string.Equals(status.Branch, defaultBranch, StringComparison.Ordinal))
            {
                var aheadRes = await _git.RunAsync(workingDirectory, ["rev-list", "--count", defaultBranch + "..HEAD"], ct).ConfigureAwait(false);
                if (aheadRes.ExitCode == 0 && int.TryParse(aheadRes.StandardOutput.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAhead))
                {
                    ahead = parsedAhead;
                }
            }

            var branchLabel = !string.IsNullOrWhiteSpace(status.Branch)
                ? status.Branch
                : (status.IsDetached && !string.IsNullOrWhiteSpace(status.HeadCommit)
                    ? "HEAD@" + status.HeadCommit[..Math.Min(7, status.HeadCommit.Length)]
                    : null);

            return new ForgeGitChangeSnapshot(
                branchLabel,
                visibleEntries,
                null,
                HasRepository: true,
                HasRemote: hasRemote,
                HasUpstream: !string.IsNullOrWhiteSpace(status.Upstream) && !status.UpstreamGone,
                IsDetached: status.IsDetached,
                Ahead: ahead,
                Behind: behind,
                DefaultBranch: defaultBranch,
                FileChanges: fileChanges,
                Operation: conflict.Operation,
                ConflictedPaths: StripGitScopePaths(conflict.ConflictedPaths, scope.Prefix),
                FromRef: head,
                ToRef: null,
                IncludeUntracked: true,
                Upstream: status.UpstreamGone ? null : status.Upstream,
                HeadShort: status.HeadCommit is { Length: > 0 } headCommit ? headCommit[..Math.Min(7, headCommit.Length)] : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ForgeGitChangeSnapshot(null, [], ex.Message);
        }
    }

    private async Task<(IReadOnlyList<ForgeGitFileChange> Changes, string? Head)> BuildUncommittedFileChangesAsync(
        string workingDirectory,
        ForgeGitRepoScope scope,
        IReadOnlyList<GitStatusEntry> entries,
        CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return ([], null);
        }

        IReadOnlyList<FileDiff> diffs;
        string? head = null;
        var hasUntracked = false;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Kind == GitStatusKind.Untracked)
            {
                hasUntracked = true;
                break;
            }
        }

        try
        {
            head = await _git.RevParseAsync(workingDirectory, "HEAD", ct).ConfigureAwait(false);
            diffs = await _git.GetDiffAsync(
                workingDirectory,
                new GitDiffOptions
                {
                    From = head is null ? null : "HEAD",
                    IncludeUntracked = false,
                    Paths = ["."],
                    ContextLines = 0,
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            diffs = [];
        }

        var byPath = new Dictionary<string, FileDiff>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (var i = 0; i < diffs.Count; i++)
        {
            var diff = diffs[i];
            if (TryStripGitScopePath(diff.Path, scope.Prefix, out var path) && path.Length > 0)
            {
                byPath[path] = diff;
            }
        }

        var changes = new List<ForgeGitFileChange>(entries.Count);
        string? repoRoot = null;
        byte[]? readBuf = null;
        char[]? charBuf = null;
        byte[]? encodeBuf = null;
        try
        {
            if (hasUntracked)
            {
                repoRoot = await _git.GetRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false) ?? workingDirectory;
                readBuf = ArrayPool<byte>.Shared.Rent(16 * 1024);
                charBuf = ArrayPool<char>.Shared.Rent(16 * 1024);
                encodeBuf = ArrayPool<byte>.Shared.Rent(16 * 1024);
            }

            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (!TryStripGitScopePath(entry.Path, scope.Prefix, out var path) || path.Length == 0)
                {
                    continue;
                }

                bool isBinary;
                int addedLines;
                int removedLines;
                string fingerprint;
                if (byPath.TryGetValue(path, out var diff))
                {
                    isBinary = diff.IsBinary;
                    addedLines = isBinary ? 0 : diff.AddedLineCount;
                    removedLines = isBinary ? 0 : diff.RemovedLineCount;
                    fingerprint = DiffBlocks.Fingerprint(diff);
                }
                else if (entry.Kind == GitStatusKind.Untracked && repoRoot is not null && readBuf is not null && charBuf is not null && encodeBuf is not null)
                {
                    var summary = await TryComputeUntrackedFileSummaryAsync(
                        repoRoot,
                        entry.Path,
                        maxBytes: 1024 * 1024,
                        readBuf,
                        charBuf,
                        encodeBuf,
                        ct).ConfigureAwait(false);
                    if (summary is { } s)
                    {
                        isBinary = s.IsBinary;
                        addedLines = s.AddedLines;
                        removedLines = 0;
                        fingerprint = s.Fingerprint;
                    }
                    else
                    {
                        isBinary = false;
                        addedLines = 0;
                        removedLines = 0;
                        fingerprint = string.Empty;
                    }
                }
                else
                {
                    isBinary = false;
                    addedLines = 0;
                    removedLines = 0;
                    fingerprint = string.Empty;
                }

                changes.Add(new ForgeGitFileChange(
                    path,
                    entry.OriginalPath is { Length: > 0 } original ? StripGitScopePathIfPresent(original, scope.Prefix) : null,
                    StatusCodeFor(entry),
                    entry.IsStaged,
                    entry.IsUnstaged,
                    entry.Kind == GitStatusKind.Untracked,
                    isBinary,
                    addedLines,
                    removedLines,
                    fingerprint,
                    IsNewFileEntry(entry)));
            }
        }
        finally
        {
            if (readBuf is not null) ArrayPool<byte>.Shared.Return(readBuf);
            if (charBuf is not null) ArrayPool<char>.Shared.Return(charBuf);
            if (encodeBuf is not null) ArrayPool<byte>.Shared.Return(encodeBuf);
        }

        return (changes, head);
    }

    private static async Task<(bool IsBinary, int AddedLines, string Fingerprint)?> TryComputeUntrackedFileSummaryAsync(
        string repoRoot,
        string relativePath,
        int maxBytes,
        byte[] readBuf,
        char[] charBuf,
        byte[] encodeBuf,
        CancellationToken ct)
    {
        const int BinaryScanBytes = 8000;
        var fullPath = Path.Combine(repoRoot, relativePath);
        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var normPath = relativePath.Replace('\\', '/');
        var remainingToRead = (int)Math.Min(info.Length, Math.Max(maxBytes, 0));
        if (remainingToRead == 0)
        {
            return (false, 0, ComputeAddedFileFingerprint(normPath, isBinary: false, blockHash: null, encodeBuf));
        }

        var scannedBytes = 0;
        var totalBytesRead = 0;
        var addedLines = 0;
        var atLineStart = true;
        var lineHasChars = false;
        var pendingCr = false;
        var decoder = Encoding.UTF8.GetDecoder();
        var encoder = Encoding.UTF8.GetEncoder();

        using var blockHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendHashUtf8(blockHasher, normPath, encodeBuf);
        AppendHashByte(blockHasher, (byte)'\n');

        try
        {
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
            while (remainingToRead > 0)
            {
                var toRead = Math.Min(remainingToRead, readBuf.Length);
                var chunk = await stream.ReadAsync(readBuf.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (chunk == 0)
                {
                    break;
                }

                totalBytesRead += chunk;
                remainingToRead -= chunk;

                if (scannedBytes < BinaryScanBytes)
                {
                    var checkLen = Math.Min(chunk, BinaryScanBytes - scannedBytes);
                    if (readBuf.AsSpan(0, checkLen).Contains((byte)0))
                    {
                        return (true, 0, ComputeAddedFileFingerprint(normPath, isBinary: true, blockHash: null, encodeBuf));
                    }

                    scannedBytes += checkLen;
                }

                var byteOffset = 0;
                while (byteOffset < chunk)
                {
                    decoder.Convert(
                        readBuf,
                        byteOffset,
                        chunk - byteOffset,
                        charBuf,
                        0,
                        charBuf.Length,
                        flush: remainingToRead == 0,
                        out var bytesUsed,
                        out var charsUsed,
                        out _);
                    byteOffset += bytesUsed;
                    ProcessUntrackedChars(
                        charBuf.AsSpan(0, charsUsed),
                        blockHasher,
                        encoder,
                        encodeBuf,
                        ref addedLines,
                        ref atLineStart,
                        ref lineHasChars,
                        ref pendingCr);
                }
            }

            if (totalBytesRead == 0)
            {
                return (false, 0, ComputeAddedFileFingerprint(normPath, isBinary: false, blockHash: null, encodeBuf));
            }

            // Flush any trailing buffered bytes in the UTF-8 decoder (matches Encoding.UTF8.GetString).
            decoder.Convert([], 0, 0, charBuf, 0, charBuf.Length, flush: true, out _, out var finalChars, out _);
            if (finalChars > 0)
            {
                ProcessUntrackedChars(
                    charBuf.AsSpan(0, finalChars),
                    blockHasher,
                    encoder,
                    encodeBuf,
                    ref addedLines,
                    ref atLineStart,
                    ref lineHasChars,
                    ref pendingCr);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        // Flush final line matching FileDiffFactory: a trailing empty slice (or bare "\r") with no newline is skipped.
        if (lineHasChars)
        {
            FlushHashEncoder(blockHasher, encoder, encodeBuf, flush: true);
            AppendHashByte(blockHasher, (byte)'\n');
            addedLines++;
        }

        if (addedLines == 0)
        {
            return (false, 0, ComputeAddedFileFingerprint(normPath, isBinary: false, blockHash: null, encodeBuf));
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        blockHasher.GetHashAndReset(digest);
        var blockHash = Convert.ToHexStringLower(digest);
        return (false, addedLines, ComputeAddedFileFingerprint(normPath, isBinary: false, blockHash, encodeBuf));
    }

    private static void ProcessUntrackedChars(
        ReadOnlySpan<char> chars,
        IncrementalHash hasher,
        Encoder encoder,
        byte[] encodeBuf,
        ref int addedLines,
        ref bool atLineStart,
        ref bool lineHasChars,
        ref bool pendingCr)
    {
        var runStart = 0;
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (c == '\r')
            {
                if (i > runStart)
                {
                    if (atLineStart)
                    {
                        AppendHashByte(hasher, (byte)'+');
                        atLineStart = false;
                    }

                    lineHasChars = true;
                    AppendHashChars(hasher, chars[runStart..i], encoder, encodeBuf);
                }

                if (pendingCr)
                {
                    if (atLineStart)
                    {
                        AppendHashByte(hasher, (byte)'+');
                        atLineStart = false;
                    }

                    lineHasChars = true;
                    AppendHashByte(hasher, (byte)'\r');
                }

                pendingCr = true;
                runStart = i + 1;
            }
            else if (c == '\n')
            {
                if (pendingCr)
                {
                    pendingCr = false;
                }

                if (i > runStart)
                {
                    if (atLineStart)
                    {
                        AppendHashByte(hasher, (byte)'+');
                    }

                    AppendHashChars(hasher, chars[runStart..i], encoder, encodeBuf);
                }
                else if (atLineStart)
                {
                    AppendHashByte(hasher, (byte)'+');
                }

                FlushHashEncoder(hasher, encoder, encodeBuf, flush: true);
                AppendHashByte(hasher, (byte)'\n');
                addedLines++;
                atLineStart = true;
                lineHasChars = false;
                runStart = i + 1;
            }
            else if (pendingCr)
            {
                pendingCr = false;
                if (atLineStart)
                {
                    AppendHashByte(hasher, (byte)'+');
                    atLineStart = false;
                }

                lineHasChars = true;
                AppendHashByte(hasher, (byte)'\r');
                runStart = i;
            }
        }

        if (runStart < chars.Length)
        {
            if (atLineStart)
            {
                AppendHashByte(hasher, (byte)'+');
                atLineStart = false;
            }

            lineHasChars = true;
            AppendHashChars(hasher, chars[runStart..], encoder, encodeBuf);
        }
    }

    private static string ComputeAddedFileFingerprint(string normPath, bool isBinary, string? blockHash, byte[] encodeBuf)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendHashUtf8(hasher, normPath, encodeBuf);
        AppendHashUtf8(hasher, isBinary ? "\nAdded\n\n1\n" : "\nAdded\n\n0\n", encodeBuf);
        if (blockHash is not null)
        {
            AppendHashUtf8(hasher, blockHash, encodeBuf);
            AppendHashByte(hasher, (byte)'\n');
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hasher.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    private static void AppendHashByte(IncrementalHash hasher, byte value)
    {
        ReadOnlySpan<byte> single = [value];
        hasher.AppendData(single);
    }

    private static void AppendHashUtf8(IncrementalHash hasher, string text, byte[] buffer)
    {
        var remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            var status = System.Text.Unicode.Utf8.FromUtf16(
                remaining,
                buffer,
                out var charsRead,
                out var bytesWritten,
                replaceInvalidSequences: true);
            if (bytesWritten > 0)
            {
                hasher.AppendData(buffer.AsSpan(0, bytesWritten));
            }

            if (status == OperationStatus.Done)
            {
                break;
            }

            remaining = remaining[charsRead..];
        }
    }

    private static void AppendHashChars(IncrementalHash hasher, ReadOnlySpan<char> chars, Encoder encoder, byte[] encodeBuf)
    {
        var remaining = chars;
        while (!remaining.IsEmpty)
        {
            encoder.Convert(remaining, encodeBuf, flush: false, out var charsUsed, out var bytesUsed, out _);
            if (bytesUsed > 0)
            {
                hasher.AppendData(encodeBuf.AsSpan(0, bytesUsed));
            }

            remaining = remaining[charsUsed..];
        }
    }

    private static void FlushHashEncoder(IncrementalHash hasher, Encoder encoder, byte[] encodeBuf, bool flush)
    {
        while (true)
        {
            encoder.Convert([], encodeBuf, flush, out _, out var bytesUsed, out var completed);
            if (bytesUsed > 0)
            {
                hasher.AppendData(encodeBuf.AsSpan(0, bytesUsed));
            }

            if (completed)
            {
                break;
            }
        }
    }

    private static bool IsNewFileEntry(GitStatusEntry entry) =>
        entry.Kind == GitStatusKind.Untracked
        || entry.IndexStatus == GitEntryStatus.Added
        || entry.WorkTreeStatus == GitEntryStatus.Added
        || entry.OriginalPath is not null;

    private static string StatusCodeFor(GitStatusEntry entry) => entry.Kind switch
    {
        GitStatusKind.Untracked => "A",
        GitStatusKind.Renamed => "R",
        GitStatusKind.Copied => "C",
        GitStatusKind.Unmerged => "U",
        _ => entry.IsStaged
            ? entry.IndexStatus switch
            {
                GitEntryStatus.Added => "A",
                GitEntryStatus.Deleted => "D",
                GitEntryStatus.Renamed => "R",
                _ => "M",
            }
            : entry.WorkTreeStatus switch
            {
                GitEntryStatus.Added => "A",
                GitEntryStatus.Deleted => "D",
                GitEntryStatus.Renamed => "R",
                _ => "M",
            },
    };

    private static string NormalizeGitPath(string path) => path.Replace('\\', '/');

    public async Task<ForgeGitChangeSnapshot> LoadCommittedChangesAsync(
        string workingDirectory,
        string compareRef,
        string toRef,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new ForgeGitChangeSnapshot(null, [], Loc.Instance["backend.workspaceMissing"], HasRepository: false);
        }

        try
        {
            var defaultBranchTask = ResolveDefaultBranchAsync(workingDirectory, ct);
            var headTask = _git.RevParseAsync(workingDirectory, toRef, ct);
            await defaultBranchTask.ConfigureAwait(false);
            var target = await headTask.ConfigureAwait(false);
            var defaultBranch = defaultBranchTask.Result;
            var mergeBase = target is null
                ? null
                : await _git.GetMergeBaseAsync(workingDirectory, compareRef, target, ct).ConfigureAwait(false);
            if (mergeBase is null)
            {
                return new ForgeGitChangeSnapshot("", [], Loc.Instance["backend.noComparableHistory"], HasRepository: true, DefaultBranch: defaultBranch);
            }

            var diffs = await _git.GetDiffAsync(
                workingDirectory,
                new GitDiffOptions
                {
                    From = mergeBase,
                    To = target,
                    Paths = ["."],
                    ContextLines = 0,
                },
                ct).ConfigureAwait(false);
            var prefix = (await ResolveGitRepoScopeAsync(workingDirectory, ct).ConfigureAwait(false))?.Prefix ?? string.Empty;
            var changes = new List<ForgeGitFileChange>(diffs.Count);
            for (var i = 0; i < diffs.Count; i++)
            {
                var diff = diffs[i];
                var status = diff.Status switch
                {
                    FileDiffStatus.Added => "A",
                    FileDiffStatus.Deleted => "D",
                    FileDiffStatus.Renamed => "R",
                    FileDiffStatus.Copied => "C",
                    _ => "M",
                };
                changes.Add(new ForgeGitFileChange(
                    StripGitScopePathIfPresent(diff.Path, prefix),
                    diff.OldPath is { Length: > 0 } oldPath ? StripGitScopePathIfPresent(oldPath, prefix) : null,
                    status,
                    IsStaged: false,
                    IsUnstaged: false,
                    IsUntracked: false,
                    diff.IsBinary,
                    diff.IsBinary ? 0 : diff.AddedLineCount,
                    diff.IsBinary ? 0 : diff.RemovedLineCount,
                    DiffBlocks.Fingerprint(diff),
                    diff.Status is FileDiffStatus.Added or FileDiffStatus.Renamed or FileDiffStatus.Copied));
            }

            var branch = await _git.RunAsync(workingDirectory, ["rev-parse", "--abbrev-ref", "HEAD"], ct).ConfigureAwait(false);
            var branchLabel = branch.ExitCode == 0 ? branch.StandardOutput.Trim() : string.Empty;
            return new ForgeGitChangeSnapshot(
                branchLabel,
                [],
                null,
                HasRepository: true,
                DefaultBranch: defaultBranch,
                FileChanges: changes,
                FromRef: mergeBase,
                ToRef: target);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ForgeGitChangeSnapshot(null, [], ex.Message);
        }
    }

    public async Task<IReadOnlyList<ForgeGitBranchInfo>> LoadGitBranchesAsync(string workingDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return [];
        }

        try
        {
            var branches = await _git.GetBranchesAsync(workingDirectory, includeRemote: true, ct).ConfigureAwait(false);
            var defaultBranch = await _git.GetDefaultBranchAsync(workingDirectory, ct).ConfigureAwait(false);
            var result = new List<ForgeGitBranchInfo>(branches.Count);
            for (var i = 0; i < branches.Count; i++)
            {
                var branch = branches[i];
                if (branch.IsRemote
                    && (branch.RefName.EndsWith("/HEAD", StringComparison.Ordinal)
                        || branch.Name.EndsWith("/HEAD", StringComparison.Ordinal)
                        || !branch.Name.Contains('/', StringComparison.Ordinal)))
                {
                    continue;
                }

                var isDefault = !string.IsNullOrWhiteSpace(defaultBranch)
                    && string.Equals(branch.Name, defaultBranch, StringComparison.Ordinal);
                result.Add(new ForgeGitBranchInfo(branch.Name, branch.RefName, branch.IsRemote, branch.IsCurrent, isDefault));
            }

            return result;
        }
        catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public async Task<(bool Ok, string Message)> ContinueGitOperationAsync(string workingDirectory, CancellationToken ct = default)
    {
        try
        {
            var res = await _git.ContinueOperationAsync(workingDirectory, ct).ConfigureAwait(false);
            InvalidateSidebarGitState();
            return (res.Success, res.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> AbortGitOperationAsync(string workingDirectory, CancellationToken ct = default)
    {
        try
        {
            var res = await _git.AbortOperationAsync(workingDirectory, ct).ConfigureAwait(false);
            InvalidateSidebarGitState();
            return (res.Success, res.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    public async Task<ForgeWorkspaceFileList> LoadWorkspaceFilePathsAsync(string rootDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
        {
            return new ForgeWorkspaceFileList([], Loc.Instance["backend.workspaceMissing"]);
        }

        try
        {
            var paths = new List<string>();
            var listed = false;
            if (await _git.IsRepositoryAsync(rootDirectory, ct).ConfigureAwait(false))
            {
                var result = await _git.RunAsync(
                    rootDirectory,
                    ["ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                    ct).ConfigureAwait(false);
                if (result.ExitCode == 0)
                {
                    var records = result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    for (var i = 0; i < records.Length; i++)
                    {
                        var record = records[i].Replace('\\', '/');
                        if (record.Length > 0)
                        {
                            paths.Add(record);
                        }
                    }

                    listed = true;
                }
            }

            if (!listed)
            {
                var stack = new Stack<string>();
                stack.Push(rootDirectory);
                while (stack.Count > 0)
                {
                    var dir = stack.Pop();
                    try
                    {
                        var subDirs = Directory.GetDirectories(dir);
                        for (var i = 0; i < subDirs.Length; i++)
                        {
                            var name = Path.GetFileName(subDirs[i]);
                            if (!string.IsNullOrEmpty(name) && !IgnoredDirectoryNames.Contains(name))
                            {
                                stack.Push(subDirs[i]);
                            }
                        }

                        var files = Directory.GetFiles(dir);
                        for (var i = 0; i < files.Length; i++)
                        {
                            paths.Add(Path.GetRelativePath(rootDirectory, files[i]).Replace('\\', '/'));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // An unreadable directory contributes no paths.
                    }
                }
            }

            return new ForgeWorkspaceFileList(paths, null);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or GitException)
        {
            return new ForgeWorkspaceFileList([], ex.Message);
        }
    }

    private async Task<string> ResolveDefaultBranchAsync(string workingDirectory, CancellationToken ct)
    {
        var sym = await _git.RunAsync(workingDirectory, ["symbolic-ref", "--short", "refs/remotes/origin/HEAD"], ct).ConfigureAwait(false);
        if (sym.ExitCode == 0)
        {
            var text = sym.StandardOutput.Trim();
            if (text.StartsWith("origin/", StringComparison.Ordinal))
            {
                return text["origin/".Length..];
            }

            if (text.Length > 0)
            {
                return text;
            }
        }

        for (var i = 0; i < DefaultBranchCandidates.Length; i++)
        {
            var candidate = DefaultBranchCandidates[i];
            var check = await _git.RunAsync(workingDirectory, ["rev-parse", "--verify", "--quiet", $"refs/heads/{candidate}"], ct).ConfigureAwait(false);
            if (check.ExitCode == 0)
            {
                return candidate;
            }
        }

        return "main";
    }

    public async Task<(bool Ok, string Message)> CommitAsync(string workingDirectory, string message, bool amend, bool push, bool hasUpstream = false, CancellationToken ct = default)
    {
        if (!amend && string.IsNullOrWhiteSpace(message))
        {
            return (false, Loc.Instance["backend.commitMessageRequired"]);
        }

        try
        {
            var addRes = await _git.RunAsync(workingDirectory, ["add", "-A"], ct).ConfigureAwait(false);
            if (addRes.ExitCode != 0)
            {
                return (false, Loc.Instance.Format("backend.stageFailed", FirstErrorLine(addRes)));
            }

            string[] args = amend
                ? (string.IsNullOrWhiteSpace(message) ? ["commit", "--amend", "--no-edit"] : ["commit", "--amend", "-m", message])
                : ["commit", "-m", message];
            var commitRes = await _git.RunAsync(workingDirectory, args, ct).ConfigureAwait(false);
            if (commitRes.ExitCode != 0)
            {
                return (false, Loc.Instance.Format(amend ? "backend.amendFailed" : "backend.commitFailed", FirstErrorLine(commitRes)));
            }

            InvalidateSidebarGitState();
            if (push)
            {
                var pushRes = await PushAsync(workingDirectory, setUpstream: !hasUpstream, ct).ConfigureAwait(false);
                return pushRes.Ok
                    ? (true, Loc.Instance["backend.committedAndPushed"])
                    : (false, Loc.Instance.Format("backend.committedPushFailed", pushRes.Message));
            }

            return (true, amend ? Loc.Instance["git.dock.resultAmended"] : Loc.Instance["backend.committed"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.commitFailed", ex.Message));
        }
    }

    private GitNetworkOptions CurrentGitNetworkOptions()
    {
        var prefs = ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath);
        return new GitNetworkOptions
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(prefs.GitNetworkTimeoutSeconds, 10, 600)),
        };
    }

    private GitPullStrategy CurrentGitPullStrategy()
    {
        var prefs = ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath);
        return prefs.GitPullStrategy switch
        {
            "rebase" => GitPullStrategy.Rebase,
            "merge" => GitPullStrategy.Merge,
            _ => GitPullStrategy.FastForwardOnly,
        };
    }

    public async Task<(bool Ok, string Message)> FetchAsync(string workingDirectory, CancellationToken ct = default)
    {
        try
        {
            var res = await _git.FetchAsync(workingDirectory, remote: null, CurrentGitNetworkOptions(), ct).ConfigureAwait(false);
            if (res.Success)
            {
                InvalidateSidebarGitState();
                return (true, Loc.Instance["backend.fetched"]);
            }

            return (false, Loc.Instance.Format("backend.fetchFailed", res.Message));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.fetchFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> PullAsync(string workingDirectory, CancellationToken ct = default)
    {
        try
        {
            var res = await _git.PullAsync(workingDirectory, CurrentGitPullStrategy(), CurrentGitNetworkOptions(), ct)
                .ConfigureAwait(false);
            if (res.Success)
            {
                InvalidateSidebarGitState();
                return (true, Loc.Instance["backend.pulled"]);
            }

            return (false, Loc.Instance.Format("backend.pullFailed", res.Message));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.pullFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> PushAsync(string workingDirectory, bool setUpstream, CancellationToken ct = default)
    {
        try
        {
            var res = await _git.PushAsync(
                workingDirectory,
                new GitPushOptions { SetUpstream = setUpstream },
                CurrentGitNetworkOptions(),
                ct).ConfigureAwait(false);
            if (res.Success)
            {
                InvalidateSidebarGitState();
                return (true, setUpstream ? Loc.Instance["backend.publishedBranch"] : Loc.Instance["backend.pushed"]);
            }

            return (false, Loc.Instance.Format("backend.pushFailed", res.Message));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.pushFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> StashAsync(string workingDirectory, CancellationToken ct = default)
    {
        try
        {
            var res = await _git.RunAsync(workingDirectory, ["stash", "push", "-u"], ct).ConfigureAwait(false);
            return res.ExitCode == 0
                ? (true, Loc.Instance["backend.stashed"])
                : (false, Loc.Instance.Format("backend.stashFailed", FirstErrorLine(res)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.stashFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> DiscardAllAsync(
        string workingDirectory,
        IReadOnlyList<(string Path, bool Untracked)> entries,
        CancellationToken ct = default)
    {
        try
        {
            var tracked = new List<string>();
            var untracked = new List<string>();
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i].Untracked)
                {
                    untracked.Add(entries[i].Path);
                }
                else
                {
                    tracked.Add(entries[i].Path);
                }
            }

            if (untracked.Count > 0)
            {
                for (var i = 0; i < untracked.Count; i++)
                {
                    if (TryResolveWithinRoot(workingDirectory, untracked[i], out var full) && Path.Exists(full))
                    {
                        await SharedTrash.MoveToTrashAsync(full, ct).ConfigureAwait(false);
                    }
                }

                await _git.DiscardPathsAsync(workingDirectory, restore: [], forget: untracked, ct).ConfigureAwait(false);
            }

            if (tracked.Count > 0)
            {
                await _git.DiscardPathsAsync(workingDirectory, restore: tracked, forget: [], ct).ConfigureAwait(false);
            }

            return (true, Loc.Instance["git.dock.resultDiscarded"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.discardAllFailed", ex.Message));
        }
    }

    public async Task<ForgeGitMergeResult> MergeLocallyAsync(
        string workingDirectory,
        string targetBranch,
        bool allowMergeCommit = false,
        CancellationToken ct = default)
    {
        try
        {
            var branch = await _git.GetCurrentBranchAsync(workingDirectory, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(branch))
            {
                return new ForgeGitMergeResult(false, Loc.Instance["backend.merge.detached"]);
            }

            if (string.Equals(branch, targetBranch, StringComparison.Ordinal))
            {
                return new ForgeGitMergeResult(false, Loc.Instance.Format("backend.merge.alreadyOnBranch", targetBranch));
            }

            var root = await ResolveMainWorktreeRootAsync(workingDirectory, ct).ConfigureAwait(false);
            if (await _git.IsAncestorAsync(root, branch, targetBranch, ct).ConfigureAwait(false))
            {
                return new ForgeGitMergeResult(true, Loc.Instance.Format("backend.merge.alreadyContains", branch, targetBranch));
            }

            var rootBranch = await _git.GetCurrentBranchAsync(root, ct).ConfigureAwait(false);
            if (!string.Equals(rootBranch, targetBranch, StringComparison.Ordinal))
            {
                return new ForgeGitMergeResult(
                    false,
                    Loc.Instance.Format("backend.merge.rootWrongBranch", root, rootBranch ?? "(detached)", targetBranch));
            }

            var rootChanges = await _git.GetStatusAsync(root, includeUntracked: true, ct).ConfigureAwait(false);
            if (rootChanges.Count > 0)
            {
                return new ForgeGitMergeResult(
                    false,
                    Loc.Instance.Format("backend.merge.rootDirty", root, rootChanges.Count));
            }

            var fastForward = await _git.MergeAsync(root, branch, noFastForward: allowMergeCommit, ct).ConfigureAwait(false);
            InvalidateSidebarGitState();
            if (fastForward.Success)
            {
                return new ForgeGitMergeResult(true, fastForward.Message);
            }

            if (!allowMergeCommit
                && fastForward.Failure is not (GitRemoteFailureKind.Conflict or GitRemoteFailureKind.DirtyWorkTree))
            {
                return new ForgeGitMergeResult(false, fastForward.Message, NeedsMergeCommitConfirmation: true);
            }

            return new ForgeGitMergeResult(false, fastForward.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ForgeGitMergeResult(false, Loc.Instance.Format("backend.merge.failed", ex.Message));
        }
    }

    private async Task<string> ResolveMainWorktreeRootAsync(string workingDirectory, CancellationToken ct)
    {
        var res = await _git.RunAsync(workingDirectory, ["worktree", "list", "--porcelain"], ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            foreach (var rawLine in res.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                {
                    var path = line["worktree ".Length..].Trim();
                    if (path.Length > 0 && Directory.Exists(path))
                    {
                        return path;
                    }

                    break;
                }
            }
        }

        return workingDirectory;
    }

    public async Task<(bool Ok, string Message)> DeleteRemoteBranchAsync(
        string workingDirectory,
        string remote,
        string branch,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remote)
            || string.IsNullOrWhiteSpace(branch)
            || string.Equals(branch, "HEAD", StringComparison.Ordinal))
        {
            return (false, Loc.Instance["backend.deleteRemoteBranch.invalidBranch"]);
        }

        try
        {
            var res = await _git.DeleteRemoteBranchAsync(workingDirectory, remote, branch, ct).ConfigureAwait(false);
            if (res.Success)
            {
                InvalidateSidebarGitState();
                return (true, Loc.Instance.Format("backend.remoteBranchDeleted", branch));
            }

            return (false, Loc.Instance.Format("backend.deleteRemoteBranchFailed", res.Message));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.deleteRemoteBranchFailed", ex.Message));
        }
    }

    private static string FirstErrorLine(GitCommandResult res)
    {
        var raw = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Loc.Instance["backend.unknownError"];
        }

        var idx = raw.IndexOfAny(['\r', '\n']);
        return (idx >= 0 ? raw[..idx] : raw).Trim();
    }

    public async Task<string> LoadFileOrDiffPreviewAsync(
        string workingDirectory,
        string relativePath,
        bool untracked,
        bool ignoreWhitespace = false,
        CancellationToken ct = default)
    {
        try
        {
            if (!untracked)
            {
                if (ignoreWhitespace)
                {
                    var res = await _git.RunAsync(
                        workingDirectory,
                        ["--literal-pathspecs", "diff", "-w", "HEAD", "--", relativePath],
                        ct).ConfigureAwait(false);
                    if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StandardOutput))
                    {
                        return res.StandardOutput;
                    }
                }
                else
                {
                    var diff = await _git.GetDiffTextAsync(
                        workingDirectory,
                        new GitDiffOptions { Paths = [relativePath], IncludeUntracked = true },
                        ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(diff))
                    {
                        return diff;
                    }

                    // If staged-only changes exist, diff against HEAD
                    var headRes = await _git.RunAsync(
                        workingDirectory,
                        ["--literal-pathspecs", "diff", "HEAD", "--", relativePath],
                        ct).ConfigureAwait(false);
                    if (headRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(headRes.StandardOutput))
                    {
                        return headRes.StandardOutput;
                    }
                }
            }

            if (TryResolveWithinRoot(workingDirectory, relativePath, out var fullPath) && File.Exists(fullPath))
            {
                var text = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
                return text.Length > 120_000 ? text[..120_000] + Loc.Instance["backend.previewTruncated"] : text;
            }

            return string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Loc.Instance.Format("backend.diffReadFailed", ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> StageFileAsync(string workingDirectory, string relativePath, CancellationToken ct = default)
    {
        try
        {
            var res = await _git.RunAsync(workingDirectory, ["--literal-pathspecs", "add", "--", relativePath], ct).ConfigureAwait(false);
            return res.ExitCode == 0
                ? (true, Loc.Instance.Format("backend.fileStaged", relativePath))
                : (false, Loc.Instance.Format("backend.stageFailed", (string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError).Trim()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.stageFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> UnstageFileAsync(string workingDirectory, string relativePath, CancellationToken ct = default)
    {
        try
        {
            var res = await _git.RunAsync(workingDirectory, ["--literal-pathspecs", "restore", "--staged", "--", relativePath], ct).ConfigureAwait(false);
            return res.ExitCode == 0
                ? (true, Loc.Instance.Format("backend.fileUnstaged", relativePath))
                : (false, Loc.Instance.Format("backend.unstageFailed", (string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError).Trim()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.unstageFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> DiscardFileAsync(string workingDirectory, string relativePath, bool isUntracked, CancellationToken ct = default)
    {
        try
        {
            if (isUntracked)
            {
                if (!TryResolveWithinRoot(workingDirectory, relativePath, out var fullPath))
                {
                    return (false, Loc.Instance.Format("backend.rejectDeleteOutside", relativePath));
                }

                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                }

                await _git.DiscardPathsAsync(workingDirectory, restore: [], forget: [relativePath], ct).ConfigureAwait(false);
                return (true, Loc.Instance.Format("backend.untrackedRemoved", relativePath));
            }

            await _git.DiscardPathsAsync(workingDirectory, restore: [relativePath], forget: [], ct).ConfigureAwait(false);
            return (true, Loc.Instance.Format("backend.fileRestored", relativePath));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.restoreFailed", ex.Message));
        }
    }

    public static Task<IReadOnlyList<ForgeDirectoryEntry>> ListDirectoryEntriesAsync(
        string rootDirectory,
        string targetDirectory,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<ForgeDirectoryEntry>>(() =>
        {
            var entries = new List<ForgeDirectoryEntry>();
            if (string.IsNullOrWhiteSpace(targetDirectory) ||
                !TryResolveWithinRoot(rootDirectory, targetDirectory, out var safeTarget) ||
                !Directory.Exists(safeTarget))
            {
                return entries;
            }
            targetDirectory = safeTarget;

            try
            {
                var dirs = Directory.GetDirectories(targetDirectory);
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < dirs.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(dirs[i]);
                    if (string.IsNullOrEmpty(name) || IgnoredDirectoryNames.Contains(name))
                    {
                        continue;
                    }

                    var rel = Path.GetRelativePath(rootDirectory, dirs[i]).Replace('\\', '/');
                    entries.Add(new ForgeDirectoryEntry(dirs[i], rel, name, IsDirectory: true));
                }

                var files = Directory.GetFiles(targetDirectory);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < files.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(files[i]);
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }

                    var rel = Path.GetRelativePath(rootDirectory, files[i]).Replace('\\', '/');
                    entries.Add(new ForgeDirectoryEntry(files[i], rel, name, IsDirectory: false));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Debug("files", $"ListDirectoryEntriesAsync skipped unreadable directory '{targetDirectory}': {ex.Message}");
            }

            return entries;
        }, ct);
    }

    public static Task<int> CountWorkspaceFilesAsync(string rootDirectory, CancellationToken ct = default)
    {
        const int maxWalkedFiles = 20000;
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
            {
                return 0;
            }

            if (TryCountWithGitLsFiles(rootDirectory, ct, out var gitCount))
            {
                return gitCount;
            }

            var total = 0;
            var stack = new Stack<string>();
            stack.Push(rootDirectory);
            while (stack.Count > 0 && total < maxWalkedFiles)
            {
                ct.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                try
                {
                    foreach (var _ in Directory.EnumerateFiles(dir))
                    {
                        total++;
                        if (total >= maxWalkedFiles)
                        {
                            return maxWalkedFiles;
                        }
                    }

                    foreach (var subDir in Directory.EnumerateDirectories(dir))
                    {
                        var name = Path.GetFileName(subDir);
                        if (!string.IsNullOrEmpty(name) && !IgnoredDirectoryNames.Contains(name))
                        {
                            stack.Push(subDir);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ForgeLog.Debug("files", $"CountWorkspaceFilesAsync skipped unreadable directory '{dir}': {ex.Message}");
                }
            }

            return total;
        }, ct);
    }

    private static bool TryCountWithGitLsFiles(string rootDirectory, CancellationToken ct, out int count)
    {
        count = 0;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = rootDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            psi.ArgumentList.Add("ls-files");
            psi.ArgumentList.Add("-z");
            psi.ArgumentList.Add("--cached");
            psi.ArgumentList.Add("--others");
            psi.ArgumentList.Add("--exclude-standard");

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            proc.ErrorDataReceived += static (_, _) => { };
            proc.BeginErrorReadLine();
            var total = 0;
            var hasEntryBytes = false;
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                var stream = proc.StandardOutput.BaseStream;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (ct.IsCancellationRequested)
                    {
                        try
                        {
                            proc.Kill(entireProcessTree: true);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                        {
                        }

                        ct.ThrowIfCancellationRequested();
                    }

                    for (var i = 0; i < read; i++)
                    {
                        if (buffer[i] == 0)
                        {
                            if (hasEntryBytes)
                            {
                                total++;
                                hasEntryBytes = false;
                            }
                        }
                        else
                        {
                            hasEntryBytes = true;
                        }
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }

            if (hasEntryBytes)
            {
                total++;
            }

            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                return false;
            }

            count = total;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ForgeLog.Debug("files", $"TryCountWithGitLsFiles fallback for '{rootDirectory}': {ex.Message}");
            return false;
        }
    }

    public static Task<IReadOnlyList<ForgeArtifactFileEntry>> LoadArtifactsFilesAsync(
        string currentWorkspace,
        IReadOnlyList<string> allWorkspaces,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<ForgeArtifactFileEntry>>(() =>
        {
            var results = new List<ForgeArtifactFileEntry>();
            var seenWorkspaces = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var orderedWorkspaces = new List<string>();
            var currentFull = string.IsNullOrWhiteSpace(currentWorkspace) ? string.Empty : Path.GetFullPath(currentWorkspace);
            if (currentFull.Length > 0 && seenWorkspaces.Add(currentFull))
            {
                orderedWorkspaces.Add(currentFull);
            }

            for (var i = 0; i < allWorkspaces.Count; i++)
            {
                var ws = allWorkspaces[i];
                if (!string.IsNullOrWhiteSpace(ws))
                {
                    var fullWs = Path.GetFullPath(ws);
                    if (seenWorkspaces.Add(fullWs))
                    {
                        orderedWorkspaces.Add(fullWs);
                    }
                }
            }
            var multiple = orderedWorkspaces.Count > 1;
            for (var w = 0; w < orderedWorkspaces.Count; w++)
            {
                ct.ThrowIfCancellationRequested();
                var ws = orderedWorkspaces[w];
                var contextDir = WorkspaceLayout.ContextPath(ws);
                if (!Directory.Exists(contextDir))
                {
                    continue;
                }

                var isCurrent = string.Equals(ws, currentFull, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                var prefix = multiple ? Path.GetFileName(ws.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) : string.Empty;
                var stack = new Stack<string>();
                stack.Push(contextDir);
                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var dir = stack.Pop();
                    try
                    {
                        var files = Directory.GetFiles(dir);
                        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                        for (var f = 0; f < files.Length; f++)
                        {
                            var name = Path.GetFileName(files[f]);
                            if (string.Equals(name, ".gitignore", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var rel = Path.GetRelativePath(contextDir, files[f]).Replace('\\', '/');
                            var displayRel = string.IsNullOrEmpty(prefix) ? rel : prefix + "/" + rel;
                            results.Add(new ForgeArtifactFileEntry(files[f], displayRel, isCurrent, ws, rel));
                        }

                        var subDirs = Directory.GetDirectories(dir);
                        Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
                        for (var d = 0; d < subDirs.Length; d++)
                        {
                            stack.Push(subDirs[d]);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Skip unreadable artifact subdirectories.
                    }
                }
            }

            return results;
        }, ct);
    }

    public static async Task<(bool Ok, string? CreatedPath, string Message)> PastePathIntoDirectoryAsync(
        string sourcePath,
        string targetDirectory,
        string allowedRoot,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetDirectory))
        {
            return (false, null, Loc.Instance["backend.paste.invalid"]);
        }

        if (!TryResolveWithinRoot(allowedRoot, targetDirectory, out var safeTargetDir) || !Directory.Exists(safeTargetDir))
        {
            return (false, null, Loc.Instance.Format("backend.paste.outside", targetDirectory));
        }

        var sourceIsDir = Directory.Exists(sourcePath);
        if (!sourceIsDir && !File.Exists(sourcePath))
        {
            return (false, null, Loc.Instance.Format("backend.paste.sourceMissing", sourcePath));
        }

        if (sourceIsDir)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var fullSource = Path.GetFullPath(sourcePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullTargetDir = Path.GetFullPath(safeTargetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var sourcePrefix = fullSource + Path.DirectorySeparatorChar;
            if (string.Equals(fullTargetDir, fullSource, comparison) || fullTargetDir.StartsWith(sourcePrefix, comparison))
            {
                return (false, null, Loc.Instance["backend.paste.intoItself"]);
            }
        }

        try
        {
            var targetPath = FindFreeCopyPath(safeTargetDir, Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), sourceIsDir);
            if (sourceIsDir)
            {
                await Task.Run(() => CopyDirectoryRecursive(sourcePath, targetPath, ct), ct).ConfigureAwait(false);
            }
            else
            {
                await Task.Run(() => File.Copy(sourcePath, targetPath), ct).ConfigureAwait(false);
            }

            return (true, targetPath, Loc.Instance.Format("backend.pasted", Path.GetFileName(targetPath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, null, Loc.Instance.Format("backend.pasteFailed", ex.Message));
        }
    }

    public static async Task<(bool Ok, string Message)> MoveToTrashAsync(
        string path,
        string allowedRoot,
        CancellationToken ct = default)
    {
        if (!TryResolveWithinRoot(allowedRoot, path, out var safePath))
        {
            return (false, Loc.Instance.Format("backend.rejectDeleteOutside", path));
        }

        if (!File.Exists(safePath) && !Directory.Exists(safePath))
        {
            return (false, Loc.Instance.Format("backend.pathMissing", path));
        }

        try
        {
            await SharedTrash.MoveToTrashAsync(safePath, ct).ConfigureAwait(false);
            return (true, Loc.Instance.Format("backend.movedToTrash", Path.GetFileName(safePath)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.deleteFailed", ex.Message));
        }
    }

    private static string FindFreeCopyPath(string directory, string name, bool isDirectory)
    {
        var candidate = Path.Combine(directory, name);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        var stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
        var ext = isDirectory ? string.Empty : Path.GetExtension(name);
        for (var i = 2; ; i++)
        {
            candidate = Path.Combine(directory, $"{stem} - copy{i.ToString(CultureInfo.InvariantCulture)}{ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static void CopyDirectoryRecursive(string source, string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            ct.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectoryRecursive(dir, Path.Combine(target, Path.GetFileName(dir)), ct);
        }
    }

    public static async Task<(bool Ok, string Content, string? Error)> ReadWorkspaceFileAsync(
        string rootDirectory,
        string fullPath,
        CancellationToken ct = default)
    {
        try
        {
            var safePath = Path.IsPathFullyQualified(fullPath)
                ? Path.GetFullPath(fullPath)
                : !string.IsNullOrWhiteSpace(rootDirectory)
                    ? Path.GetFullPath(Path.Combine(rootDirectory, fullPath))
                    : Path.GetFullPath(fullPath);

            if (!File.Exists(safePath))
            {
                return (false, string.Empty, Loc.Instance.Format("backend.fileMissing", safePath));
            }

            var info = new FileInfo(safePath);
            if (info.Length > 8 * 1024 * 1024)
            {
                return (false, string.Empty, Loc.Instance["backend.fileTooLarge"]);
            }

            var data = TextFileCodec.Decode(await File.ReadAllBytesAsync(safePath, ct).ConfigureAwait(false));
            if (data.IsBinary)
            {
                return (false, string.Empty, Loc.Instance["files.preview.binary.reason"]);
            }

            return (true, data.Text, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (false, string.Empty, ex.Message);
        }
    }

    public async Task<(byte[]? Bytes, string? Error)> ReadPreviewImageAsync(
        string fullPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            return (null, Loc.Instance.Format("backend.fileMissing", fullPath));
        }

        var limit = Math.Clamp(
            ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath).FilesImagePreviewMaxMegabytes,
            1,
            256) * 1024 * 1024;
        var info = new FileInfo(fullPath);
        if (info.Length > limit)
        {
            return (null, Loc.Instance.Format("backend.imagePreviewOverLimit", limit / (1024 * 1024)));
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
            return (bytes, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, ex.Message);
        }
    }

    public static async Task<(bool Ok, string Message)> SaveWorkspaceFileAsync(
        string rootDirectory,
        string fullPath,
        string content,
        CancellationToken ct = default)
    {
        try
        {
            if (!TryResolveWithinRoot(rootDirectory, fullPath, out var safePath))
            {
                return (false, Loc.Instance.Format("backend.rejectWriteOutside", fullPath));
            }

            await File.WriteAllTextAsync(safePath, content, ct).ConfigureAwait(false);
            return (true, Loc.Instance.Format("backend.saved", Path.GetFileName(safePath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, Loc.Instance.Format("backend.saveFailed", ex.Message));
        }
    }

    private static bool TryResolveWithinRoot(string rootDirectory, string candidatePath, out string resolvedFullPath)
    {
        resolvedFullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rootDirectory) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        try
        {
            var rootFull = Path.GetFullPath(rootDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var combined = Path.IsPathFullyQualified(candidatePath)
                ? Path.GetFullPath(candidatePath)
                : Path.GetFullPath(Path.Combine(rootFull, candidatePath));
            var normalized = combined.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!IsWithinNormalizedRoot(normalized, rootFull, comparison))
            {
                return false;
            }

            // Reject reparse points / symlinks (target or intermediate directory) that resolve outside rootFull.
            var probe = normalized;
            while (!string.IsNullOrEmpty(probe) && !string.Equals(probe, rootFull, comparison))
            {
                if (Path.Exists(probe))
                {
                    var attrs = File.GetAttributes(probe);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        FileSystemInfo? target = (attrs & FileAttributes.Directory) != 0
                            ? Directory.ResolveLinkTarget(probe, returnFinalTarget: true)
                            : File.ResolveLinkTarget(probe, returnFinalTarget: true);
                        if (target is null)
                        {
                            return false;
                        }

                        var targetNorm = Path.GetFullPath(target.FullName)
                            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (!IsWithinNormalizedRoot(targetNorm, rootFull, comparison))
                        {
                            return false;
                        }
                    }
                }

                var parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, comparison))
                {
                    break;
                }

                probe = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            resolvedFullPath = combined;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            Forge.Logging.ForgeLog.Warn("workspace", $"could not resolve path within root: {ex.Message}");
        }

        return false;
    }

    private static bool IsWithinNormalizedRoot(string normalizedPath, string normalizedRoot, StringComparison comparison) =>
        string.Equals(normalizedPath, normalizedRoot, comparison) ||
        normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, comparison);

    public async Task RunAgentTurnAsync(
        SessionInfo session,
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        string userPrompt,
        Action<AgentEvent> onEvent,
        Action<ApprovalRequest, string> onApprovalRequested,
        AgentDefinition? rootDefinition = null,
        Action<UserQuestionRequest, string>? onQuestionRequested = null,
        Action<AgentEvent>? onSessionEvent = null,
        IReadOnlyList<ContentBlock>? userBlocks = null,
        bool generateTitle = true,
        bool receiptTurn = false,
        CancellationToken externalCt = default)
    {
        ChatMessage userMessage;
        if (userBlocks is { Count: > 0 })
        {
            var blocks = new List<ContentBlock>(userBlocks.Count + 1);
            if (!string.IsNullOrEmpty(userPrompt))
            {
                blocks.Add(new TextBlock(userPrompt));
            }

            blocks.AddRange(userBlocks);
            userMessage = new ChatMessage(MessageRole.User, blocks);
        }
        else
        {
            userMessage = ChatMessage.User(userPrompt);
        }

        await RunAgentTurnAsync(
            session,
            model,
            effort,
            userMessage,
            onEvent,
            onApprovalRequested,
            rootDefinition,
            onQuestionRequested,
            onSessionEvent,
            generateTitle,
            receiptTurn,
            externalCt).ConfigureAwait(false);
    }

    private string ResolveSessionWorkingDirectory(SessionInfo session)
    {
        var chosen = string.IsNullOrWhiteSpace(session.WorkingDirectory)
            ? session.WorkspacePath
            : session.WorkingDirectory;
        return Directory.Exists(chosen) ? chosen : _paths.WorkspaceDirectory;
    }

    internal Task<ChatMessage> ExternalizeUserMessageAsync(ChatMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return MessageMedia.ExternalizeAsync(_sessions, message, ct);
    }

    public async Task RunAgentTurnAsync(
        SessionInfo session,
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        ChatMessage userMessage,
        Action<AgentEvent> onEvent,
        Action<ApprovalRequest, string> onApprovalRequested,
        AgentDefinition? rootDefinition = null,
        Action<UserQuestionRequest, string>? onQuestionRequested = null,
        Action<AgentEvent>? onSessionEvent = null,
        bool generateTitle = true,
        bool receiptTurn = false,
        CancellationToken externalCt = default)
    {
        ArgumentNullException.ThrowIfNull(userMessage);
        userMessage = await MessageMedia.ExternalizeAsync(_sessions, userMessage, externalCt).ConfigureAwait(false);

        if (_forkingSessions.ContainsKey(session.Id))
        {
            throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
        }

        if (HasActiveTurn(session.Id))
        {
            throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
        }

        model = await ResolveTurnModelAsync(model, externalCt).ConfigureAwait(false);
        // Opened after the first await so the caller's flow does not inherit it; everything this turn logs, across awaits
        // and from the Core loop and its tools, then carries the session it belongs to as a column of its own.
        using var turnScope = ForgeLog.Scope(session.Id);
        var workspaceDir = ResolveSessionWorkingDirectory(session);
        var turnCts = BeginSessionTurn(session.Id, onApprovalRequested, onQuestionRequested, onSessionEvent, externalCt);
        var checkpointTurn = 0;
        AgentHost? replacedHost = null;
        var modelSettings = new ModelSettings(
            Model: model.ModelId,
            Thinking: effort,
            ProviderId: model.ProviderId);
        var activeTurnModel = rootDefinition?.Model is { } requestedModel &&
                              !string.IsNullOrWhiteSpace(requestedModel.Model) &&
                              !string.Equals(requestedModel.Model, "default", StringComparison.OrdinalIgnoreCase)
            ? requestedModel
            : modelSettings;
        try
        {
            // Pages opened while the turn is still wiring its host must already resolve native compaction replay against
            // the model this turn runs with (an automation agent may pin a non-session model).
            _activeTurnModelBySession[session.Id] = activeTurnModel;
            _activeCompactionSeqCache.TryRemove(session.Id, out _);
            replacedHost = ApplyPendingPromptReload(session.Id);
            _sessionActivity.BeginTurn(session.Id, session.Title);
            if (onSessionEvent is not null)
            {
                _sessionEventCallbacks[session.Id] = onSessionEvent;
            }
            else
            {
                _sessionEventCallbacks.TryRemove(session.Id, out _);
            }

            checkpointTurn = await TryBeginTurnCheckpointAsync(session.Id, workspaceDir).ConfigureAwait(false);
            var hostKey = session.Id + "|" + model.ProviderId + "|" + model.ModelId + "|" + workspaceDir;
            var gitEnabled = !await IsGeneralWorkspaceAsync(workspaceDir, turnCts.Token).ConfigureAwait(false);
            await WaitForPluginCatalogAsync(turnCts.Token).ConfigureAwait(false);
            using var activeHostLease = AcquireSessionHostLease(session.Id, hostKey, model, workspaceDir, gitEnabled);
            var host = activeHostLease.Host;

            CompletePromptReload(session.Id, replacedHost, host);
            replacedHost = null;
            _hostBySession[session.Id] = host;
            var surface = SurfaceOf(host);
            if (surface is not null)
            {
                RefreshHostForTurn(host, surface, MessageFocusText(userMessage));
            }

            ApplyLiveAgentReview(host, gitEnabled);
            await RestoreHostSubAgentsOnceAsync(host, session.Id).WaitAsync(turnCts.Token).ConfigureAwait(false);

            var definition = ResolveTurnRootDefinition(session, workspaceDir, modelSettings, model, rootDefinition, surface?.Skills);
            AgentInstance root;
            if (_rootBySession.TryGetValue(session.Id, out var existingRoot)
                && host.IsRootReusable(existingRoot)
                && string.Equals(existingRoot.WorkingDirectory, Path.GetFullPath(workspaceDir), StringComparison.Ordinal)
                && SameRootDefinition(existingRoot.Definition, definition)
                && existingRoot.LastPersistedSeq == await _sessions.GetLastSeqAsync(session.Id, turnCts.Token).ConfigureAwait(false))
            {
                root = existingRoot;
                root.ResetCounters();
            }
            else
            {
                root = await host.ResumeRootAsync(
                    session.Id,
                    workspaceDir,
                    turnCts.Token,
                    definition).ConfigureAwait(false);
                _rootBySession[session.Id] = root;
            }

            root.ReceiptTurn = receiptTurn;
            ResourceStateChanged?.Invoke();

            var turnStartedAt = DateTimeOffset.UtcNow;
            var (turnStartUsage, turnStartStreamElapsed) = root.ReadCounters();
            var turnStartSeq = root.LastPersistedSeq;
            var rootTracker = new ForgeTurnStepTracker(turnStartedAt);
            _sessionActivity.AttachTurn(session.Id, checkpointTurn, turnStartedAt, rootTracker);
            var metricRecorded = false;
            var titleStarted = false;
            try
            {
                await foreach (var ev in host.RunAsync(root, userMessage, turnCts.Token).ConfigureAwait(false))
                {
                    _sessionActivity.Note(session.Id, ev);
                    ObserveSubAgentEvent(session.Id, ev);
                    if (string.Equals(ev.AgentId, "root", StringComparison.Ordinal))
                    {
                        rootTracker.Observe(ev);
                    }

                    if (ev is AgentUserMessagePersisted { AgentId: "root" } persistedUser)
                    {
                        // The round in flight is the one this message opened, so a reloaded transcript reads it from
                        // here instead of guessing the running round from the last round the page happens to carry.
                        _activeTurnUserSeqBySession[session.Id] = persistedUser.Seq;
                        // The turn is running from the moment its input message is stored: the claim written here is
                        // what a later startup finds when this process dies before the turn really ends. Written
                        // after the message, never before, so a claim is never left without the prompt it continues.
                        // The gate serializes this write against a concurrent user stop: a stop either lands before the
                        // write (the write is skipped) or waits for it and deletes the claim after it.
                        if (OwnsActiveTurn(session.Id, turnCts)
                            && _turnClaimGates.TryGetValue(turnCts, out var claimGate))
                        {
                            await claimGate.WriteClaimAsync(
                                    () => _sessions.ClaimTurnRunAsync(session.Id, CancellationToken.None))
                                .ConfigureAwait(false);
                        }
                    }

                    if (generateTitle
                        && !titleStarted
                        && ev is AgentUserMessagePersisted { AgentId: "root" })
                    {
                        titleStarted = true;
                        StartTitleGeneration(session, model, effort);
                    }

                    if (!metricRecorded && ev is AgentTurnCompleted completed && completed.AgentId == "root")
                    {
                        var endedAt = completed.EndedAt != default ? completed.EndedAt : DateTimeOffset.UtcNow;
                        var origin = completed.StartedAt != default ? completed.StartedAt : turnStartedAt;
                        var summary = rootTracker.Finish(endedAt, origin);
                        await RecordCompletedRootTurnMetricAsync(
                            session,
                            checkpointTurn,
                            model,
                            effort,
                            turnStartUsage,
                            turnStartStreamElapsed,
                            turnStartSeq,
                            root,
                            completed,
                            endedAt,
                            summary).ConfigureAwait(false);
                        metricRecorded = true;
                    }
                    else if (!metricRecorded && ev is AgentFailed failed && failed.AgentId == "root")
                    {
                        var endedAt = DateTimeOffset.UtcNow;
                        var summary = rootTracker.Finish(endedAt, turnStartedAt);
                        await RecordIncompleteRootTurnMetricAsync(
                            session,
                            checkpointTurn,
                            model,
                            effort,
                            turnStartUsage,
                            turnStartStreamElapsed,
                            turnStartSeq,
                            root,
                            turnStartedAt,
                            TurnMetricStatus.Failed,
                            failed.Error,
                            endedAt,
                            summary).ConfigureAwait(false);
                        metricRecorded = true;
                    }

                    onEvent(ev);
                }
            }
            catch (OperationCanceledException)
            {
                if (!metricRecorded)
                {
                    var endedAt = DateTimeOffset.UtcNow;
                    var summary = rootTracker.Finish(endedAt, turnStartedAt);
                    await RecordIncompleteRootTurnMetricAsync(
                        session,
                        checkpointTurn,
                        model,
                        effort,
                        turnStartUsage,
                        turnStartStreamElapsed,
                        turnStartSeq,
                        root,
                        turnStartedAt,
                        TurnMetricStatus.Stopped,
                        error: null,
                        endedAt,
                        summary).ConfigureAwait(false);
                    metricRecorded = true;
                }

                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (!metricRecorded)
                {
                    var endedAt = DateTimeOffset.UtcNow;
                    var summary = rootTracker.Finish(endedAt, turnStartedAt);
                    var status = turnCts.IsCancellationRequested
                        ? TurnMetricStatus.Stopped
                        : TurnMetricStatus.Failed;
                    await RecordIncompleteRootTurnMetricAsync(
                        session,
                        checkpointTurn,
                        model,
                        effort,
                        turnStartUsage,
                        turnStartStreamElapsed,
                        turnStartSeq,
                        root,
                        turnStartedAt,
                        status,
                        status == TurnMetricStatus.Stopped ? null : exception.Message,
                        endedAt,
                        summary).ConfigureAwait(false);
                    metricRecorded = true;
                }

                throw;
            }

            if (!metricRecorded)
            {
                var endedAt = DateTimeOffset.UtcNow;
                var summary = rootTracker.Finish(endedAt, turnStartedAt);
                var status = turnCts.IsCancellationRequested
                    ? TurnMetricStatus.Stopped
                    : TurnMetricStatus.Completed;
                await RecordIncompleteRootTurnMetricAsync(
                    session,
                    checkpointTurn,
                    model,
                    effort,
                    turnStartUsage,
                    turnStartStreamElapsed,
                    turnStartSeq,
                    root,
                    turnStartedAt,
                    status,
                    error: null,
                    endedAt,
                    summary).ConfigureAwait(false);
            }
        }
        finally
        {
            if (replacedHost is not null)
            {
                ReleaseHostSurface(session.Id, replacedHost);
                replacedHost.Dispose();
            }

            _sessionActivity.EndTurn(session.Id);
            await TryCompleteTurnCheckpointAsync(session.Id, checkpointTurn, workspaceDir).ConfigureAwait(false);
            // The claim is released only for a turn that really ended: one the closing app cancelled keeps its claim for
            // the next startup. A user-stopped turn also reaches here after unwinding (the stop leaves its active entry
            // in place), deleting any claim a write racing the stop may have written.
            var keepingClaim = _turnSourcesKeepingClaim.TryRemove(turnCts, out _);
            if (!keepingClaim && OwnsActiveTurn(session.Id, turnCts))
            {
                if (_turnClaimGates.TryGetValue(turnCts, out var claimGate))
                {
                    await claimGate.ReleaseAsync(() => TryReleaseTurnRunClaimAsync(session.Id)).ConfigureAwait(false);
                }
                else
                {
                    await TryReleaseTurnRunClaimAsync(session.Id).ConfigureAwait(false);
                }
            }

            EndSessionTurn(session.Id, turnCts);

            ResourceStateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Deletes the session's durable turn claim when its turn really ended. A failed write is logged and leaves the claim:
    /// a startup then resumes a turn that already finished rather than losing one that did not.
    /// </summary>
    private async Task TryReleaseTurnRunClaimAsync(string sessionId)
    {
        try
        {
            await _sessions.ReleaseTurnRunAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("session", $"the run claim of session '{sessionId}' was not released: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Runs one read-only Scout child under the target session, outside a model turn (the automation Scout placement).
    /// Resumes the target's root when it is not loaded yet and returns the child's final text and usage.
    /// </summary>
    public async Task<ChildAgentResult> SpawnScoutAsync(
        SessionInfo session,
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        string task,
        Action<AgentEvent> onEvent,
        int? maxOutputTokens,
        CancellationToken externalCt = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        ArgumentNullException.ThrowIfNull(onEvent);
        EnterResourceBusy(_scoutSpawnsBySession, session.Id);
        AgentHost? scoutHost = null;
        try
        {
            model = await ResolveTurnModelAsync(model, externalCt).ConfigureAwait(false);
            // The child runs under this session's root, so its lines name the session the user is looking at.
            using var scoutScope = ForgeLog.Scope(session.Id);
            var workspaceDir = ResolveSessionWorkingDirectory(session);
            var replacedHost = ApplyPendingPromptReload(session.Id);
            var hostKey = session.Id + "|" + model.ProviderId + "|" + model.ModelId + "|" + workspaceDir;
            var gitEnabled = !await IsGeneralWorkspaceAsync(workspaceDir, externalCt).ConfigureAwait(false);
            SessionHostLease hostLease;
            try
            {
                hostLease = AcquireSessionHostLease(session.Id, hostKey, model, workspaceDir, gitEnabled);
            }
            catch
            {
                if (replacedHost is not null)
                {
                    ReleaseHostSurface(session.Id, replacedHost);
                    replacedHost.Dispose();
                }

                throw;
            }

            using var activeHostLease = hostLease;
            var host = activeHostLease.Host;

            scoutHost = host;
            CompletePromptReload(session.Id, replacedHost, host);
            _hostBySession[session.Id] = host;
            var surface = SurfaceOf(host);
            if (surface is not null)
            {
                RefreshHostForTurn(host, surface, task);
            }

            ApplyLiveAgentReview(host, gitEnabled);
            await RestoreHostSubAgentsOnceAsync(host, session.Id).WaitAsync(externalCt).ConfigureAwait(false);
            if (!_rootBySession.TryGetValue(session.Id, out var root))
            {
                var modelSettings = new ModelSettings(
                    Model: model.ModelId,
                    Thinking: effort,
                    MaxOutputTokens: maxOutputTokens,
                    ProviderId: model.ProviderId);
                var definition = ResolveTurnRootDefinition(session, workspaceDir, modelSettings, model, null, surface?.Skills);
                root = await host.ResumeRootAsync(session.Id, workspaceDir, externalCt, definition).ConfigureAwait(false);
                _rootBySession[session.Id] = root;
            }

            ResourceStateChanged?.Invoke();
            return await host.SpawnChildAsync(
                    root,
                    "Scout",
                    task,
                    new ActionEventSink(ev =>
                    {
                        ObserveSubAgentEvent(session.Id, ev);
                        onEvent(ev);
                        var forwarded = ev is AgentSubAgentStarted started
                            && string.Equals(started.AgentId, "root", StringComparison.Ordinal)
                                ? started with { Source = SyntheticSources.Automation }
                                : ev;
                        if (_sessionEventCallbacks.TryGetValue(session.Id, out var callback))
                        {
                            callback(forwarded);
                        }
                        else
                        {
                            SessionOwnedEvents?.Invoke(session.Id, forwarded);
                        }
                    }),
                    externalCt)
                .ConfigureAwait(false);
        }
        finally
        {
            scoutHost?.TrimIdleSubAgents(keepPerSession: scoutHost.Options.SubAgentIdleLimit);
            ExitResourceBusy(_scoutSpawnsBySession, session.Id);
        }
    }

    private async Task<int> TryBeginTurnCheckpointAsync(string sessionId, string workingDirectory)
    {
        try
        {
            var turn = await _turnCheckpointService.NextTurnNumberAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            await _turnCheckpointService.BeginAsync(sessionId, turn, workingDirectory, CancellationToken.None).ConfigureAwait(false);
            return turn;
        }
        catch (Exception exception) when (IsCheckpointFailure(exception))
        {
            _turnCheckpointService.ReportBeginFailure(sessionId, exception.Message);
            _commitScopes.NoteCheckpointFailure(sessionId, exception.Message);
            Forge.Logging.ForgeLog.Warn("checkpoint", $"could not record the start checkpoint of session '{sessionId}': {exception.Message}", exception);
            return 0;
        }
    }

    private async Task TryCompleteTurnCheckpointAsync(string sessionId, int turn, string workingDirectory)
    {
        if (turn <= 0)
        {
            return;
        }

        try
        {
            await _turnCheckpointService.CompleteAsync(sessionId, turn, workingDirectory, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsCheckpointFailure(exception))
        {
            _commitScopes.NoteCheckpointFailure(sessionId, exception.Message);
            Forge.Logging.ForgeLog.Warn("checkpoint", $"could not record the end checkpoint of session '{sessionId}' turn {turn}: {exception.Message}", exception);
        }
    }

    private static bool IsCheckpointFailure(Exception exception) =>
        exception is GitException or InvalidOperationException or IOException or InvalidDataException or ArgumentException or
        System.Data.Common.DbException or UnauthorizedAccessException;

    public async Task<bool> SaveSessionSelectionAsync(
        string sessionId,
        ModelSettings model,
        string? agentKind,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(model);
        var modelTask = _sessions.SetModelAsync(sessionId, model, ct);
        var kindTask = _sessions.SetAgentKindAsync(sessionId, agentKind, ct);
        var saved = await Task.WhenAll(modelTask, kindTask).ConfigureAwait(false);
        _activeCompactionSeqCache.TryRemove(sessionId, out _);
        return saved[0] || saved[1];
    }

    public async Task<(string Output, bool IsError)> RunUserShellCommandAsync(
        SessionInfo session,
        string command,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var workDir = ResolveSessionWorkingDirectory(session);
        using var runner = new ProcessRunner();
        var shell = new ShellTool(runner);
        var context = new ToolContext(session.Id, workDir)
        {
            OwnerSessionId = session.Id,
            ScratchDirectory = WorkspaceLayout.SessionScratchPath(workDir, session.Id),
        };
        var result = await shell.RunUserCommandAsync(command, context, ct).ConfigureAwait(false);
        await AppendSessionMessageAsync(session.Id, ChatMessage.Shell(command, result.Content), ct).ConfigureAwait(false);
        return (result.Content, result.IsError);
    }

    public async Task<string> MoveSessionWorkingDirectoryAsync(
        SessionInfo session,
        string requested,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requested);
        var current = ResolveSessionWorkingDirectory(session);
        string resolved;
        try
        {
            resolved = WorkspacePath.Resolve(current, requested, rootIsReal: false, allowOutside: true);
        }
        catch (WorkspacePathException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }

        if (!Directory.Exists(resolved))
        {
            throw new InvalidOperationException(Loc.Instance.Format("backend.directoryMissing", resolved));
        }

        if (WorkspacePath.SamePath(resolved, current))
        {
            return resolved;
        }

        var stored = WorkspacePath.SamePath(resolved, session.WorkspacePath) ? null : resolved;
        if (!await _sessions.MoveWorkingDirectoryAsync(session.Id, stored, ChatMessage.LocationSwitched(resolved), ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException(Loc.Instance["backend.workingDirectorySaveFailed"]);
        }

        RemoveSessionHosts(session.Id);
        return resolved;
    }

    public void ResolveQuestionCallback(string questionId, UserQuestionResponse response) =>
        _questionHandler.Resolve(questionId, response);

    /// <summary>
    /// Runs a manual compaction of the session's root context. Events (started/delta/ended/failed) go to
    /// <paramref name="onEvent"/> from a worker thread. Returns the compaction result, or null when nothing was compacted.
    /// </summary>
    public async Task<CompactionResult?> CompactSessionAsync(
        SessionInfo session,
        ForgeConfiguredModel model,
        ThinkingEffort effort,
        Action<AgentEvent> onEvent,
        AgentDefinition? rootDefinition = null,
        CancellationToken ct = default)
    {
        if (_forkingSessions.ContainsKey(session.Id))
        {
            throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
        }

        EnterResourceBusy(_compactionsBySession, session.Id);
        try
        {
            model = await ResolveTurnModelAsync(model, ct).ConfigureAwait(false);
            var workspaceDir = ResolveSessionWorkingDirectory(session);
            var replacedHost = ApplyPendingPromptReload(session.Id);
            var hostKey = session.Id + "|" + model.ProviderId + "|" + model.ModelId + "|" + workspaceDir;
            SessionHostLease hostLease;
            try
            {
                var gitEnabled = !await IsGeneralWorkspaceAsync(workspaceDir, ct).ConfigureAwait(false);
                hostLease = AcquireSessionHostLease(session.Id, hostKey, model, workspaceDir, gitEnabled);
            }
            catch
            {
                if (replacedHost is not null)
                {
                    ReleaseHostSurface(session.Id, replacedHost);
                    replacedHost.Dispose();
                }

                throw;
            }

            using var activeHostLease = hostLease;
            var host = activeHostLease.Host;

            CompletePromptReload(session.Id, replacedHost, host);
            _hostBySession[session.Id] = host;
            var surface = SurfaceOf(host);
            if (surface is not null)
            {
                RefreshHostForTurn(host, surface, string.Empty);
            }

            await RestoreHostSubAgentsOnceAsync(host, session.Id).WaitAsync(ct).ConfigureAwait(false);
            if (!_rootBySession.TryGetValue(session.Id, out var root))
            {
                var modelSettings = new ModelSettings(Model: model.ModelId, Thinking: effort, ProviderId: model.ProviderId);
                var definition = ResolveTurnRootDefinition(session, workspaceDir, modelSettings, model, rootDefinition, surface?.Skills);
                root = await host.ResumeRootAsync(session.Id, workspaceDir, ct, definition).ConfigureAwait(false);
                _rootBySession[session.Id] = root;
            }

            return await host.CompactAsync(root, new ActionEventSink(onEvent), ct).ConfigureAwait(false);
        }
        finally
        {
            ExitResourceBusy(_compactionsBySession, session.Id);
        }
    }

    private sealed class ActionEventSink(Action<AgentEvent> onEvent) : IAgentEventSink
    {
        public void Emit(AgentEvent value) => onEvent(value);
    }

    public Interjection? TryInterject(string sessionId, string text)
    {
        if (!HasActiveTurn(sessionId) || !_rootBySession.TryGetValue(sessionId, out var root))
        {
            return null;
        }

        if (_hostBySession.TryGetValue(sessionId, out var host))
        {
            // The host owns the delivery gate: once the turn has decremented its running count, the message must not enter
            // an inbox nobody will read again.
            return host.InterjectRoot(sessionId, ChatMessage.User(text));
        }

        try
        {
            return root.Interject(ChatMessage.User(text));
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public Interjection? TryInterject(string sessionId, IReadOnlyList<ContentBlock> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!HasActiveTurn(sessionId) || !_rootBySession.TryGetValue(sessionId, out var root))
        {
            return null;
        }

        if (_hostBySession.TryGetValue(sessionId, out var host))
        {
            return host.InterjectRoot(sessionId, content);
        }

        try
        {
            return root.Interject(content);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Hands one receipt to a turn that is already running: delivered at its next tool-batch boundary, and once the model
    /// reads it the turn refuses to deliver straight back to <paramref name="fromSessionId"/>.
    /// </summary>
    public bool TryInterjectReply(string sessionId, ChatMessage message, string? fromSessionId)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!HasActiveTurn(sessionId) || !_rootBySession.TryGetValue(sessionId, out var root))
        {
            return false;
        }

        if (_hostBySession.TryGetValue(sessionId, out var host))
        {
            return host.TryInterjectRoot(sessionId, message, fromSessionId);
        }

        try
        {
            if (fromSessionId is { Length: > 0 } from)
            {
                root.InterjectReply(message, from);
            }
            else
            {
                root.Interject(message);
            }

            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Replays queued synthetic deliveries for a session once its turn reads idle (or at startup).</summary>
    public async Task FlushPendingSessionMessagesAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        try
        {
            if (_hostBySession.TryGetValue(sessionId, out var host))
            {
                await host.FlushPendingMessagesAsync(sessionId, ct).ConfigureAwait(false);
            }
            else
            {
                await FlushPendingOutboxThroughEndpointAsync(sessionId, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("message-outbox", $"pending messages of session '{sessionId}' could not be flushed: {exception.Message}");
        }
    }

    public bool TryWithdrawInterjection(string sessionId, Interjection interjection)
    {
        ArgumentNullException.ThrowIfNull(interjection);
        if (!_rootBySession.TryGetValue(sessionId, out var root))
        {
            return false;
        }

        try
        {
            return root.Withdraw(interjection);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public bool HasLiveHost(string sessionId) => HostsForSession(sessionId).Length > 0;

    public IReadOnlyList<BackgroundJobSnapshot> LoadBackgroundJobSnapshots(string ownerSessionId) =>
        _backgroundJobTracker.SnapshotJobs(ownerSessionId);

    public BackgroundJobCancelOutcome CancelBackgroundJob(string sessionId, string jobId) =>
        _backgroundJobTracker.Cancel(sessionId, sessionId, jobId);

    public void ResolveApproval(string approvalId, bool allow, bool grantDirectory = false) =>
        _approvalHandler.Resolve(approvalId, allow ? ApprovalDecision.Allow : ApprovalDecision.Deny, grantDirectory);

    private CancellationTokenSource BeginSessionTurn(
        string sessionId,
        Action<ApprovalRequest, string> onApprovalRequested,
        Action<UserQuestionRequest, string>? onQuestionRequested,
        Action<AgentEvent>? onSessionEvent,
        CancellationToken externalCt)
    {
        _ = onSessionEvent;
        var turnCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        // The gate is published before the active-turn entry, so a stop that finds the entry always finds its gate too.
        _turnClaimGates[turnCts] = new TurnClaimGate();
        if (!_activeTurnCtsBySession.TryAdd(sessionId, turnCts))
        {
            _turnClaimGates.TryRemove(turnCts, out _);
            turnCts.Dispose();
            throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
        }

        _activeTurnUserSeqBySession.TryRemove(sessionId, out _);
        _approvalHandler.SetCallback(onApprovalRequested, sessionId);
        _questionHandler.SetCallback(onQuestionRequested, sessionId);
        NotifySessionLiveWorkChanged(sessionId);
        return turnCts;
    }

    private bool OwnsActiveTurn(string sessionId, CancellationTokenSource turnCts) =>
        _activeTurnCtsBySession.TryGetValue(sessionId, out var current) && ReferenceEquals(current, turnCts);

    private void EndSessionTurn(string sessionId, CancellationTokenSource turnCts)
    {
        _turnSourcesStoppedByUser.TryRemove(turnCts, out _);
        _turnClaimGates.TryRemove(turnCts, out _);
        if (OwnsActiveTurn(sessionId, turnCts))
        {
            _activeTurnCtsBySession.TryRemove(sessionId, out _);
            _activeTurnUserSeqBySession.TryRemove(sessionId, out _);
            _activeTurnModelBySession.TryRemove(sessionId, out _);
            _activeCompactionSeqCache.TryRemove(sessionId, out _);
            _approvalHandler.SetCallback(null, sessionId);
            _questionHandler.SetCallback(null, sessionId);
            _approvalHandler.CancelPending(sessionId);
            _questionHandler.CancelPending(sessionId);
        }

        turnCts.Dispose();

        // A session archived or purged while this turn ran: its hosts were kept for the turn and go as soon as nothing
        // else is left of it.
        RetryPendingHostRelease(sessionId);
        NotifySessionLiveWorkSettled(sessionId);
    }

    private static void CancelTurnSource(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void CancelActiveTurn() => CancelActiveTurn(null);

    public void CancelActiveTurn(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            // The app is closing: every cancelled turn except one the user already stopped keeps its claim, so the next
            // startup resumes the interrupted work instead of reading it as stopped.
            foreach (var kv in _activeTurnCtsBySession)
            {
                if (!_turnSourcesStoppedByUser.ContainsKey(kv.Value))
                {
                    _turnSourcesKeepingClaim.TryAdd(kv.Value, 0);
                }

                CancelTurnSource(kv.Value);
            }

            _approvalHandler.CancelPending();
            _questionHandler.CancelPending();
            return;
        }

        if (_activeTurnCtsBySession.TryGetValue(sessionId, out var cts))
        {
            _turnSourcesStoppedByUser.TryAdd(cts, 0);
            // The user stopped the turn: release its durable claim now, serialized with the turn's claim write through the
            // same gate. The active-turn entry stays until EndSessionTurn unwinds the run, so the session keeps reading as
            // busy and no newer turn can start meanwhile.
            if (_turnClaimGates.TryGetValue(cts, out var claimGate))
            {
                _ = claimGate.StopAsync(() => TryReleaseTurnRunClaimAsync(sessionId));
            }
            else
            {
                _ = TryReleaseTurnRunClaimAsync(sessionId);
            }

            CancelTurnSource(cts);
        }

        _approvalHandler.CancelPending(sessionId);
        _questionHandler.CancelPending(sessionId);
    }

    public bool HasActiveTurn(string sessionId) => _activeTurnCtsBySession.ContainsKey(sessionId);

    /// <summary>
    /// The stored seq of the user message that opened the turn in flight for <paramref name="sessionId"/>: the round a
    /// reloaded transcript has to attach to. Zero when no turn is in flight or its message is not stored yet.
    /// </summary>
    public long ActiveTurnUserSeq(string sessionId) =>
        !string.IsNullOrEmpty(sessionId)
        && _activeTurnCtsBySession.ContainsKey(sessionId)
        && _activeTurnUserSeqBySession.TryGetValue(sessionId, out var seq)
            ? seq
            : 0;

    /// <summary>
    /// The live picture of <paramref name="sessionId"/>: whether it still has work, the round in flight, and the output
    /// that is not in the store yet. A window opening a running session draws its running turn and its live rows from
    /// this instead of reading the session as idle until the next event happens to arrive.
    /// </summary>
    public ForgeSessionLiveState GetSessionLiveState(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return ForgeSessionLiveState.Idle;
        }

        var hasActiveTurn = HasActiveTurn(sessionId);
        var turn = hasActiveTurn
            ? _sessionActivity.LiveTurn(sessionId)
            : new SessionActivityTracker.LiveTurnSnapshot(0, null, 0, 0, 0, string.Empty, string.Empty, [], []);
        return new ForgeSessionLiveState(
            IsRunning: HasLiveWork(sessionId),
            HasActiveTurn: hasActiveTurn,
            ActiveTurnUserSeq: ActiveTurnUserSeq(sessionId),
            TurnNumber: turn.TurnNumber,
            TurnStartedAt: turn.StartedAt,
            StepCount: turn.StepCount,
            StageCount: turn.StageCount,
            ToolCount: turn.ToolCount,
            PartialText: turn.PartialText,
            PartialThinking: turn.PartialThinking,
            ActiveTools: turn.ActiveTools,
            Steps: turn.Steps);
    }

    /// <summary>The approval prompts waiting for the user in <paramref name="sessionId"/>, so a reopened window draws them again.</summary>
    public IReadOnlyList<ForgePendingApproval> PendingApprovals(string sessionId) =>
        _approvalHandler.PendingForSession(sessionId);

    /// <summary>The question prompts waiting for the user in <paramref name="sessionId"/>, so a reopened window draws them again.</summary>
    public IReadOnlyList<ForgePendingQuestion> PendingQuestions(string sessionId) =>
        _questionHandler.PendingForSession(sessionId);

    /// <summary>
    /// Verification entry point: registers a turn in flight for <paramref name="sessionId"/> the way launching one does, so a
    /// headless check can meet the backend signal of a running turn. Disposing it ends the turn the way the turn itself does.
    /// </summary>
    internal IDisposable BeginActiveTurnForTest(string sessionId, long userSeq = 0)
    {
        var turnCts = BeginSessionTurn(sessionId, static (_, _) => { }, null, null, CancellationToken.None);
        _sessionActivity.BeginTurn(sessionId, sessionId);
        if (userSeq > 0)
        {
            _activeTurnUserSeqBySession[sessionId] = userSeq;
        }

        return new ActiveTurnForTest(this, sessionId, turnCts);
    }

    /// <summary>Verification entry point: feeds one event of a turn in flight into the live picture, as the turn loop does.</summary>
    internal void NoteLiveTurnEventForTest(string sessionId, AgentEvent ev) => _sessionActivity.Note(sessionId, ev);

    /// <summary>Verification entry point: names the round in flight and the step tracker counting it, as the turn loop does.</summary>
    internal void AttachLiveTurnForTest(string sessionId, int turnNumber, DateTimeOffset startedAt, ForgeTurnStepTracker steps) =>
        _sessionActivity.AttachTurn(sessionId, turnNumber, startedAt, steps);

    /// <summary>Verification entry point: asks for approval in <paramref name="sessionId"/> the way a tool call does, leaving the prompt waiting for the user.</summary>
    internal Task<ApprovalDecision> BeginPendingApprovalForTest(string sessionId, ApprovalRequest request)
    {
        _approvalHandler.SetCallback(static (_, _) => { }, sessionId);
        return _approvalHandler.RequestAsync(sessionId, request, CancellationToken.None).AsTask();
    }

    /// <summary>Verification entry point: asks the user a question in <paramref name="sessionId"/> the way a tool call does, leaving the prompt waiting for the user.</summary>
    internal Task<UserQuestionResponse> BeginPendingQuestionForTest(string sessionId, UserQuestionRequest request)
    {
        _questionHandler.SetCallback(static (_, _) => { }, sessionId);
        return _questionHandler.AskAsync(sessionId, request, CancellationToken.None).AsTask();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal WeakReference AcquireSessionHostForTest(string sessionId, ForgeConfiguredModel model, string workspaceDir)
    {
        var key = $"{sessionId}|{model.ProviderId}|{model.ModelId}|{workspaceDir}";
        using var lease = AcquireSessionHostLease(sessionId, key, model, workspaceDir, false);
        return new WeakReference(lease.Host);
    }

    /// <summary>Verification entry point: returns the live host of a session for a test that drives its scheduler directly.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal AgentHost AcquireSessionHostInstanceForTest(string sessionId, ForgeConfiguredModel model, string workspaceDir)
    {
        var key = $"{sessionId}|{model.ProviderId}|{model.ModelId}|{workspaceDir}";
        using var lease = AcquireSessionHostLease(sessionId, key, model, workspaceDir, false);
        return lease.Host;
    }

    internal IDisposable LeaseSessionHostForTest(string sessionId, ForgeConfiguredModel model, string workspaceDir)
    {
        var key = $"{sessionId}|{model.ProviderId}|{model.ModelId}|{workspaceDir}";
        return AcquireSessionHostLease(sessionId, key, model, workspaceDir, false);
    }

    internal bool IsToolRouterRegisteredForTest(string sessionId) => _toolRouter.ContainsSession(sessionId);

    internal int CachedHostCountForTest => _hostByKey.Count;

    internal bool HasCachedHostForTest(string sessionId, ForgeConfiguredModel model, string workspaceDir) =>
        _hostByKey.ContainsKey($"{sessionId}|{model.ProviderId}|{model.ModelId}|{workspaceDir}");

    private sealed class ActiveTurnForTest(ForgeBackendService owner, string sessionId, CancellationTokenSource turnCts) : IDisposable
    {
        // EndSessionTurn owns the source: it disposes it.
        public void Dispose()
        {
            owner._sessionActivity.EndTurn(sessionId);
            owner.EndSessionTurn(sessionId, turnCts);
        }
    }

    public bool TryStartTerminalTab(
        string workingDirectory,
        Action<string> onOutput,
        Action<int> onExited,
        out string? terminalId,
        out string? error,
        int columns = 120,
        int rows = 30,
        string? shell = null,
        IReadOnlyList<string>? arguments = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        terminalId = null;
        error = null;
        try
        {
            var dir = Directory.Exists(workingDirectory) ? workingDirectory : _paths.WorkspaceDirectory;
            lock (_terminalHostLock)
            {
                _terminalHost ??= new TerminalHostService(new MultiTerminalListener(this));
                var started = _terminalHost.Start(new TerminalStartOptions(
                    WorkingDirectory: dir,
                    Columns: Math.Clamp(columns, 1, 1000),
                    Rows: Math.Clamp(rows, 1, 500),
                    Shell: string.IsNullOrWhiteSpace(shell) ? null : shell.Trim(),
                    Arguments: arguments,
                    Environment: environment));
                terminalId = started.TerminalId;
                _terminalCallbacks[terminalId] = (onOutput, onExited);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void WriteTerminalTabInput(string terminalId, string text)
    {
        var host = _terminalHost;
        if (host is null || string.IsNullOrEmpty(terminalId) || string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            host.WriteInput(terminalId, bytes);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    public void WriteTerminalTabInputBytes(string terminalId, ReadOnlySpan<byte> bytes)
    {
        var host = _terminalHost;
        if (host is null || string.IsNullOrEmpty(terminalId) || bytes.IsEmpty)
        {
            return;
        }

        try
        {
            host.WriteInput(terminalId, bytes.ToArray());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Forge.Logging.ForgeLog.Warn("terminal", $"terminal input write failed: {ex.Message}", ex);
        }
    }

    public void ResizeTerminalTab(string terminalId, int columns, int rows)
    {
        if (_terminalHost is null || string.IsNullOrEmpty(terminalId))
        {
            return;
        }

        try
        {
            _terminalHost.Resize(terminalId, Math.Clamp(columns, 1, 1000), Math.Clamp(rows, 1, 500));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("terminal", $"terminal resize failed for '{terminalId}': {ex.Message}", ex);
        }
    }

    public bool HasTerminalTabForegroundChild(string terminalId)
    {
        if (_terminalHost is null || string.IsNullOrEmpty(terminalId))
        {
            return false;
        }

        try
        {
            return _terminalHost.HasForegroundChild(terminalId);
        }
        catch
        {
            return false;
        }
    }

    public async Task StopTerminalTabAsync(string terminalId)
    {
        if (string.IsNullOrEmpty(terminalId))
        {
            return;
        }

        _terminalCallbacks.TryRemove(terminalId, out _);
        if (_terminalHost is null)
        {
            return;
        }

        try
        {
            await _terminalHost.StopAsync(terminalId).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public bool TryStartTerminal(
        string workingDirectory,
        Action<string> onOutput,
        Action<int?> onExited,
        out string? error)
    {
        error = null;
        if (!string.IsNullOrEmpty(_activeTerminalId))
        {
            return true;
        }

        if (TryStartTerminalTab(workingDirectory, onOutput, code => onExited(code), out var id, out error))
        {
            _activeTerminalId = id;
            return true;
        }

        return false;
    }

    public Task WriteTerminalLineAsync(string line, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(_activeTerminalId))
        {
            WriteTerminalTabInput(_activeTerminalId, line + "\r\n");
        }

        return Task.CompletedTask;
    }

    public void ResizeTerminal(int columns, int rows)
    {
        var cols = Math.Clamp(columns, 20, 300);
        var clampedRows = Math.Clamp(rows, 4, 120);
        if (cols == _lastTermCols && clampedRows == _lastTermRows)
        {
            return;
        }

        _lastTermCols = cols;
        _lastTermRows = clampedRows;
        if (!string.IsNullOrEmpty(_activeTerminalId))
        {
            ResizeTerminalTab(_activeTerminalId, cols, clampedRows);
        }
    }

    private void ApplyLiveAgentReview(AgentHost host, bool gitEnabled)
    {
        if (gitEnabled)
        {
            host.SetAgentReview(ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath).AgentReviewEnabled);
        }
    }

    private async Task<ForgeConfiguredModel> ResolveTurnModelAsync(ForgeConfiguredModel model, CancellationToken ct)
    {
        if (model.AuthKind is not ("github-copilot" or "kimi-code" or "xai-subscription" or "meta-subscription" or "chatgpt-subscription"))
        {
            return model;
        }

        var dataDir = _paths.UserDataDirectory;
        if (model.AuthKind == "github-copilot")
        {
            var session = await ForgeProviderAuthService
                .ResolveCopilotSessionAsync(dataDir, model.ProviderId, ct)
                .ConfigureAwait(false);
            var headers = model.Headers is not null
                ? new Dictionary<string, string>(model.Headers, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers["Copilot-Integration-Id"] = CopilotAuthentication.IntegrationId;
            headers["Editor-Version"] = "Forge/1.0";
            headers["Editor-Plugin-Version"] = "forge/1.0";
            return model with
            {
                BaseUrl = session.ApiBaseUrl,
                ApiKey = session.Token,
                Headers = headers,
                AuthStyle = ProviderAuthStyle.Default,
            };
        }

        var (token, accountId) = await ForgeProviderAuthService
            .ResolveSubscriptionTokenAsync(dataDir, model.AuthKind, model.ProviderId, ct)
            .ConfigureAwait(false);
        if (model.AuthKind == "chatgpt-subscription")
        {
            var headers = model.Headers is not null
                ? new Dictionary<string, string>(model.Headers, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers["chatgpt-account-id"] = accountId ?? string.Empty;
            headers["OpenAI-Beta"] = "responses=experimental";
            headers["accept"] = "text/event-stream";
            return model with { ApiKey = token, Headers = headers };
        }

        return model with { ApiKey = token };
    }


    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelActiveTurn();
        _runtime.DisposeAutomationRuntime();
        DisposeAllRegisteredHosts();
        DisposePromptWatchers();
        _backgroundJobTracker.Dispose();
        _titleLifetime.Cancel();
        try
        {
            await _sessionReverts.RecoverStagedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("revert", "rolling back staged rewinds on dispose failed: " + exception.Message, exception);
        }

        if (_terminalHost is not null)
        {
            await _terminalHost.DisposeAsync().ConfigureAwait(false);
        }

        await DisposeAcpAsync().ConfigureAwait(false);
        await DisposeHostServicesAsync().ConfigureAwait(false);
        _todos.Changed -= OnTodoStoreChanged;
        _reviews.Changed -= OnReviewStoreChanged;
        _reviews.Dispose();
        if (_turnCheckpoints is not null)
        {
            await _turnCheckpoints.DisposeAsync().ConfigureAwait(false);
        }

        await DrainTurnMetricWritesAsync().ConfigureAwait(false);
        await _turnMetrics.DisposeAsync().ConfigureAwait(false);
        await _todos.DisposeAsync().ConfigureAwait(false);
        _hostRestoreTasks.Clear();
        await _sessions.DisposeAsync().ConfigureAwait(false);
        await _projects.DisposeAsync().ConfigureAwait(false);
        _sessionReverts.Dispose();
        _httpClient.Dispose();
        _generalProjectLock.Dispose();
        _titleLifetime.Dispose();
        _runtime.McpChanged -= OnRuntimeMcpChanged;
        _runtime.Dispose();
    }

    private void DisposeAllRegisteredHosts()
    {
        List<(string SessionId, AgentHost Host)> tracked = [];
        lock (_sessionHostLifecycleLock)
        {
            foreach (var pair in _sessionHosts)
            {
                foreach (var host in pair.Value)
                {
                    tracked.Add((pair.Key, host));
                }
            }
        }

        var seen = new HashSet<AgentHost>(ReferenceEqualityComparer.Instance);
        foreach (var (sessionId, host) in tracked)
        {
            if (seen.Add(host))
            {
                ReleaseHostSurface(sessionId, host);
                host.CloseBackgroundChildren("the app is closing");
                host.Dispose();
            }
        }

        lock (_sessionHostLifecycleLock)
        {
            _sessionHosts.Clear();
            _sessionHostSnapshots.Clear();
            _detachedHosts.Clear();
        }

        _hostByKey.Clear();
        _hostModels.Clear();
        _hostBySession.Clear();
        _rootBySession.Clear();
    }

    private async ValueTask DisposeHostServicesAsync()
    {
        ForgePluginToolCatalog? pluginCatalog;
        Forge.PluginRuntime.PluginRuntimeService? pluginRuntime;
        lock (_pluginCatalogGate)
        {
            pluginCatalog = _pluginCatalog;
            pluginRuntime = _pluginCatalogRuntime;
            _pluginCatalog = null;
            _pluginCatalogRuntime = null;
        }

        if (pluginRuntime is not null)
        {
            pluginRuntime.Changed -= OnPluginRuntimeChanged;
        }

        _extensionAuthoring = null;
        _extensionTool = null;
        pluginCatalog?.Dispose();
        if (_runCode is not null)
        {
            await _runCode.DisposeAsync().ConfigureAwait(false);
        }

        if (_scriptWorkers is not null)
        {
            await _scriptWorkers.DisposeAsync().ConfigureAwait(false);
        }

        if (Interlocked.Exchange(ref _languagePool, null) is { } languagePool)
        {
            await languagePool.DisposeAsync().ConfigureAwait(false);
        }

        _webTools.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelActiveTurn();
        _runtime.DisposeAutomationRuntime();
        DisposeAllRegisteredHosts();

        try
        {
            Task.Run(async () => await _sessionReverts.RecoverStagedAsync(CancellationToken.None).ConfigureAwait(false))
                .GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("revert", "rolling back staged rewinds on dispose failed: " + exception.Message, exception);
        }

        _sessionReverts.Dispose();
        if (_terminalHost is not null)
        {
            _ = _terminalHost.DisposeAsync().AsTask()
                .ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        _titleLifetime.Cancel();
        DisposePromptWatchers();
        _todos.Changed -= OnTodoStoreChanged;
        _reviews.Changed -= OnReviewStoreChanged;
        _reviews.Dispose();
        _turnCheckpoints?.Dispose();
        _backgroundJobTracker.Dispose();
        try
        {
            Task.Run(async () => await DisposeAcpAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("acp", "disposing ACP handles failed: " + exception.Message, exception);
        }

        try
        {
            Task.Run(async () => await DisposeHostServicesAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("codemode", "disposing run_code failed: " + exception.Message, exception);
        }

        DisposeTurnMetrics();
        _todos.Dispose();
        _sessions.Dispose();
        _projects.Dispose();
        _httpClient.Dispose();
        _generalProjectLock.Dispose();
        _titleLifetime.Dispose();
        _runtime.McpChanged -= OnRuntimeMcpChanged;
        _runtime.Dispose();
    }

    private sealed class InteractiveApprovalHandler
    {
        private sealed record PendingApproval(
            TaskCompletionSource<ApprovalDecision> Completion,
            string SessionId,
            string SessionKey,
            IReadOnlyList<string>? OfferedDirectories,
            ApprovalRequest Request,
            DateTimeOffset CreatedAt);

        private readonly ConcurrentDictionary<string, PendingApproval> _pending = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ForgeOutsideDirectoryGrants> _grants =
            new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Action<ApprovalRequest, string>> _callbacks = new(StringComparer.Ordinal);
        private long _nextId;

        public IApprovalHandler ForSession(string sessionId) => new SessionApprovalHandler(this, sessionId);

        public void SetCallback(Action<ApprovalRequest, string>? callback, string? sessionId = null)
        {
            var key = string.IsNullOrWhiteSpace(sessionId) ? string.Empty : sessionId;
            if (callback is null)
            {
                _callbacks.TryRemove(key, out _);
            }
            else
            {
                _callbacks[key] = callback;
            }
        }

        public async ValueTask<ApprovalDecision> RequestAsync(string? sessionId, ApprovalRequest request, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
            {
                return ApprovalDecision.Deny;
            }

            var key = string.IsNullOrWhiteSpace(sessionId) ? string.Empty : sessionId;
            var sessionKey = key.Length > 0 ? key : request.WorkingDirectory;
            if (request.Scope == ToolCallScope.OutsideWorkspace &&
                _grants.TryGetValue(sessionKey, out var grants) &&
                grants.Covers(request))
            {
                return ApprovalDecision.Allow;
            }

            if (!_callbacks.TryGetValue(key, out var cb))
            {
                return ApprovalDecision.Deny;
            }

            var id = "apr_" + Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
            var tcs = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            var offered = request.Scope == ToolCallScope.OutsideWorkspace
                ? ForgeOutsideDirectoryGrants.Offer(request)
                : null;
            _pending[id] = new PendingApproval(tcs, key, sessionKey, offered, request, DateTimeOffset.UtcNow);

            using var reg = ct.Register(() =>
            {
                if (_pending.TryRemove(id, out var removed))
                {
                    removed.Completion.TrySetResult(ApprovalDecision.Deny);
                }
            });
            if (ct.IsCancellationRequested)
            {
                if (_pending.TryRemove(id, out var removed))
                {
                    removed.Completion.TrySetResult(ApprovalDecision.Deny);
                }

                return await tcs.Task.ConfigureAwait(false);
            }

            cb(request, id);
            return await tcs.Task.ConfigureAwait(false);
        }

        public void ReleaseSession(string sessionId)
        {
            CancelPending(sessionId);
            _callbacks.TryRemove(sessionId, out _);
            _grants.TryRemove(sessionId, out _);
        }

        public void Resolve(string id, ApprovalDecision decision, bool grantDirectories = false)
        {
            if (!_pending.TryRemove(id, out var pending))
            {
                return;
            }

            if (decision == ApprovalDecision.Allow && grantDirectories && pending.OfferedDirectories is { Count: > 0 } offered)
            {
                var grants = _grants.GetOrAdd(pending.SessionKey, static _ => new ForgeOutsideDirectoryGrants());
                grants.Allow(offered);
            }

            pending.Completion.TrySetResult(decision);
        }

        public void CancelPending() => CancelPendingCore(null);

        public void CancelPending(string sessionId) => CancelPendingCore(sessionId);

        public IReadOnlyList<(string SessionId, DateTimeOffset CreatedAt)> PendingSnapshots()
        {
            var list = new List<(string, DateTimeOffset)>();
            foreach (var pair in _pending)
            {
                list.Add((pair.Value.SessionId, pair.Value.CreatedAt));
            }

            return list;
        }

        /// <summary>The approval prompts waiting for the user in <paramref name="sessionId"/>, with the request as it was shown.</summary>
        public IReadOnlyList<ForgePendingApproval> PendingForSession(string sessionId)
        {
            var list = new List<ForgePendingApproval>();
            if (string.IsNullOrEmpty(sessionId))
            {
                return list;
            }

            foreach (var pair in _pending)
            {
                if (string.Equals(pair.Value.SessionId, sessionId, StringComparison.Ordinal))
                {
                    list.Add(new ForgePendingApproval(pair.Key, pair.Value.Request, pair.Value.CreatedAt));
                }
            }

            list.Sort(static (left, right) =>
            {
                var byTime = left.CreatedAt.CompareTo(right.CreatedAt);
                return byTime != 0 ? byTime : string.CompareOrdinal(left.Id, right.Id);
            });
            return list;
        }

        private void CancelPendingCore(string? sessionId)
        {
            foreach (var kv in _pending)
            {
                if (sessionId is not null && !string.Equals(kv.Value.SessionId, sessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (_pending.TryRemove(kv.Key, out var pending))
                {
                    pending.Completion.TrySetResult(ApprovalDecision.Deny);
                }
            }
        }

        private sealed class SessionApprovalHandler(InteractiveApprovalHandler owner, string sessionId) : IApprovalHandler
        {
            public ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct) =>
                owner.RequestAsync(sessionId, request, ct);
        }
    }

    private sealed class InteractiveQuestionHandler
    {
        private sealed record PendingQuestion(
            TaskCompletionSource<UserQuestionResponse> Completion,
            string SessionId,
            UserQuestionRequest Request,
            DateTimeOffset CreatedAt);

        private readonly ConcurrentDictionary<string, PendingQuestion> _pending = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Action<UserQuestionRequest, string>> _callbacks = new(StringComparer.Ordinal);
        private long _nextId;

        public IUserQuestionHandler ForSession(string sessionId) => new SessionQuestionHandler(this, sessionId);

        public void SetCallback(Action<UserQuestionRequest, string>? callback, string? rootSessionId = null)
        {
            var key = string.IsNullOrWhiteSpace(rootSessionId) ? string.Empty : rootSessionId;
            if (callback is null)
            {
                _callbacks.TryRemove(key, out _);
            }
            else
            {
                _callbacks[key] = callback;
            }
        }

        public async ValueTask<UserQuestionResponse> AskAsync(string? rootSessionId, UserQuestionRequest request, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
            {
                return UserQuestionResponse.Abandoned;
            }

            var key = string.IsNullOrWhiteSpace(rootSessionId) ? request.SessionId : rootSessionId;
            if (!_callbacks.TryGetValue(key, out var cb))
            {
                return UserQuestionResponse.Declined;
            }

            var id = "q_" + Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
            var tcs = new TaskCompletionSource<UserQuestionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var routed = rootSessionId is { Length: > 0 }
                ? request with { SessionId = rootSessionId }
                : request;
            _pending[id] = new PendingQuestion(tcs, key, routed, DateTimeOffset.UtcNow);
            using var reg = ct.Register(() =>
            {
                if (_pending.TryRemove(id, out var removed))
                {
                    removed.Completion.TrySetResult(UserQuestionResponse.Abandoned);
                }
            });
            if (ct.IsCancellationRequested)
            {
                if (_pending.TryRemove(id, out var cancelled))
                {
                    cancelled.Completion.TrySetResult(UserQuestionResponse.Abandoned);
                }

                return await tcs.Task.ConfigureAwait(false);
            }

            try
            {
                cb(routed, id);
            }
            catch (Exception)
            {
                if (_pending.TryRemove(id, out var failed))
                {
                    failed.Completion.TrySetResult(UserQuestionResponse.Abandoned);
                }

                throw;
            }

            return await tcs.Task.ConfigureAwait(false);
        }

        public void Resolve(string id, UserQuestionResponse response)
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.Completion.TrySetResult(response);
            }
        }

        public void CancelPending() => CancelPendingCore(null);

        public void CancelPending(string sessionId) => CancelPendingCore(sessionId);

        public IReadOnlyList<(string SessionId, DateTimeOffset CreatedAt)> PendingSnapshots()
        {
            var list = new List<(string, DateTimeOffset)>();
            foreach (var pair in _pending)
            {
                list.Add((pair.Value.SessionId, pair.Value.CreatedAt));
            }

            return list;
        }

        /// <summary>The question prompts waiting for the user in <paramref name="sessionId"/>, with the request as it was shown.</summary>
        public IReadOnlyList<ForgePendingQuestion> PendingForSession(string sessionId)
        {
            var list = new List<ForgePendingQuestion>();
            if (string.IsNullOrEmpty(sessionId))
            {
                return list;
            }

            foreach (var pair in _pending)
            {
                if (string.Equals(pair.Value.SessionId, sessionId, StringComparison.Ordinal))
                {
                    list.Add(new ForgePendingQuestion(pair.Key, pair.Value.Request, pair.Value.CreatedAt));
                }
            }

            list.Sort(static (left, right) =>
            {
                var byTime = left.CreatedAt.CompareTo(right.CreatedAt);
                return byTime != 0 ? byTime : string.CompareOrdinal(left.Id, right.Id);
            });
            return list;
        }

        public void ReleaseSession(string sessionId)
        {
            CancelPending(sessionId);
            _callbacks.TryRemove(sessionId, out _);
        }

        private void CancelPendingCore(string? sessionId)
        {
            foreach (var kv in _pending)
            {
                if (sessionId is not null && !string.Equals(kv.Value.SessionId, sessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (_pending.TryRemove(kv.Key, out var pending))
                {
                    pending.Completion.TrySetResult(UserQuestionResponse.Abandoned);
                }
            }
        }

        private sealed class SessionQuestionHandler(InteractiveQuestionHandler owner, string sessionId) : IUserQuestionHandler
        {
            public ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct) =>
                owner.AskAsync(sessionId, request, ct);
        }
    }

    private sealed class MultiTerminalListener(ForgeBackendService owner) : ITerminalHostListener
    {
        public ValueTask OnOutputAsync(TerminalOutput output, CancellationToken ct)
        {
            if (output.Data.IsEmpty)
            {
                return ValueTask.CompletedTask;
            }

            (Action<string> OnOutput, Action<int> OnExit) cb;
            bool found;
            lock (owner._terminalHostLock)
            {
                found = owner._terminalCallbacks.TryGetValue(output.TerminalId, out cb);
            }

            if (found)
            {
                var text = System.Text.Encoding.UTF8.GetString(output.Data.Span);
                cb.OnOutput(text);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask OnExitAsync(TerminalExit exit, CancellationToken ct)
        {
            (Action<string> OnOutput, Action<int> OnExit) cb;
            bool found;
            lock (owner._terminalHostLock)
            {
                found = owner._terminalCallbacks.TryRemove(exit.TerminalId, out cb);
            }

            if (found)
            {
                cb.OnExit(exit.ExitCode);
            }

            return ValueTask.CompletedTask;
        }
    }
}
