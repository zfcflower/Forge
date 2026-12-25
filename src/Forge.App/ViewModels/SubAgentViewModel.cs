using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Automations;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.IO;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// One sub-agent of a session: its status line, its elapsed time and tokens, and its read-only transcript. There is no
/// input box - steering, queueing and stopping belong to the main agent (plus the user's single Stop button).
/// </summary>
internal sealed class SubAgentViewModel : NotifyingObject, IDisposable
{
    private readonly Action<string>? stopRequested;
    private readonly string kind;
    private readonly string parentTitle;
    private readonly Action? backToParent;
    private SubAgentStatus status = SubAgentStatus.Queued;
    private DateTimeOffset startedAt;
    private DateTimeOffset? finishedAt;
    private TimeSpan elapsed;
    private LocText error;
    private LocText statusNote = SessionStrings.SubagentWaitingSlotText();
    private bool isReadOnly;
    private bool isStopRequested;
    private bool outcomeUnknown;
    private ISessionStore? historyStore;
    private ITurnMetricsStore? historyMetricStore;
    private IReadOnlyList<TurnMetric> historyMetrics = [];
    private long historyBeforeSeq = long.MaxValue;
    private long historyTurnsBefore;
    private int historyPagesLoaded;
    private bool historyLoaded;
    private bool loadingOlderHistory;
    private bool hasOlderHistory;
    private bool olderLoadFailed;
    private int historyGeneration;

    /// <param name="stopRequested">Asks the host to stop this run; null when the row has nothing to stop (a replay).</param>
    /// <param name="parentAgentId">The agent that spawned this one; null for a direct child of the main session.</param>
    /// <param name="parentTitle">The title of the session (or agent) this tab hangs under; the breadcrumb's first segment.</param>
    /// <param name="backToParent">Switch the shell back to the parent's tab; null hides the breadcrumb's way back.</param>
    /// <param name="sources">The shared instrument sources; null (a standalone view) reads a null object.</param>
    /// <param name="providerId">The connected provider serving this child's model, as the start event carried it.</param>
    /// <param name="childInfo">The child's own stored session row, when the caller has one; a synthetic stand-in otherwise.</param>
    public SubAgentViewModel(
        string sessionId,
        string agentId,
        string childSessionId,
        string kind,
        string task,
        string model,
        Action<string>? stopRequested,
        string? parentAgentId = null,
        string? parentTitle = null,
        Action? backToParent = null,
        ISessionInstrumentSources? sources = null,
        string? providerId = null,
        SessionInfo? childInfo = null)
    {
        SessionId = sessionId;
        AgentId = agentId;
        ChildSessionId = childSessionId;
        ParentAgentId = parentAgentId;
        this.kind = kind;
        this.parentTitle = parentTitle ?? string.Empty;
        this.backToParent = backToParent;
        Task = task;
        derivedName = SessionTitles.NameFromTask(task, kind.Length == 0 ? null : kind);
        this.model = model;
        this.stopRequested = stopRequested;
        Transcript = new TranscriptViewModel(collapseOlderTurns: true);
        // Every turn card this transcript begins names the model that ran it - and the reasoning step it ran with: the run's
        // model from AgentSubAgentStarted, the same stamp the root's turns carry, so a round's model line above its task
        // bubble and its round-end row read the same reference.
        Transcript.StampTurnModel = card => card.NoteModel(providerId, model.Length == 0 ? null : model, Thinking);
        StopCommand = new RelayCommand(RequestStop, () => CanStop);
        // A sub-agent is its own session with its own spend, context window and account meter, so it reads them off the
        // same instruments the root's strip uses - one class, one rendering, one set of strings - scoped to this child's
        // agent id and fed by the events routed to it. Built on first use: the history rows a session restores would
        // otherwise pay a turn-metrics read each, for readouts only an opened tab ever reads.
        this.providerId = providerId;
        instrumentsSession = childInfo ?? new SessionInfo(ChildSessionId, string.Empty, kind, DateTimeOffset.UnixEpoch);
        instrumentsSources = sources ?? EmptySessionInstrumentSources.Instance;
        BackToParentCommand = new RelayCommand(
            () => this.backToParent?.Invoke(),
            () => HasBackToParent);
    }

    /// <summary>The main session this sub-agent belongs to; its tab never shows under another session.</summary>
    public string SessionId { get; }

    public string AgentId { get; }

    /// <summary>The session this sub-agent's own messages are stored under; the run id and the session id differ.</summary>
    public string ChildSessionId { get; }

    /// <summary>The agent that spawned this one; null for a child that was spawned by the root agent.</summary>
    public string? ParentAgentId { get; }

    /// <summary>
    /// True for a child an automation started outside any turn (the CI chain's Scout, a prompt automation); false for one the
    /// session's own agent spawned. The resource window lists only the former, because the latter already have a tab and the
    /// sub-agent strip.
    /// </summary>
    public bool IsAutomation { get; init; }

    /// <summary>An automation child that is queued or running: the rows the resource window lists and that hold back a prompt reload.</summary>
    internal bool IsLiveAutomation => IsAutomation && IsLive;

    /// <summary>The kind the store recorded; a stored child without one is named after the region, in the current language.</summary>
    public string Kind => kind.Length == 0 ? SessionStrings.SubagentTitle : kind;

    public string Task { get; }

    /// <summary>The model this child runs. A live child's comes from the start event; a stored row's is seeded from its
    /// own last recorded turn, so its instruments price and window against the model that actually ran.</summary>
    public string Model => model;

    private string model;

    private string? providerId;

    /// <summary>
    /// The reasoning step the child runs with, as the start event carried it: without it a round's model line (and its
    /// round-end row) could only print <c>provider/model</c>, while a replayed round prints <c>provider/model:step</c> from
    /// its metrics row. A resumed run adopts the step the new run was started with; a stored row's comes from its own state.
    /// Null when nothing named one.
    /// </summary>
    internal ThinkingEffort? Thinking { get; set; }

    /// <summary>The task-derived label with its kind, cached because it is read on every roster refresh.</summary>
    private readonly string? derivedName;

    public string TaskSummary => ToolRowViewModel.Compact(Task, 120);

    /// <summary>
    /// The label the finished menu shows: a task-derived name already carries the task, so only an id/kind fallback
    /// appends the task summary for disambiguation.
    /// </summary>
    public string HistoryName =>
        Task.Length == 0 || derivedName is not null
            ? DisplayName
            : DisplayName + " · " + TaskSummary;

    /// <summary>
    /// The finished menu's row hover: the whole task, and - for a row that was a live tab of this app run, whose dot
    /// wears the live tint instead of its fate colour - the outcome's words underneath, so the fate the dot no longer
    /// spells out stays one hover away. A replayed row's dot already says how it ended; its hover is the task alone.
    /// </summary>
    public string HistoryToolTip => WasLiveTab ? Task + "\n" + StatusText : Task;

    /// <summary>
    /// True for a child this app run watched live: every child a live start event created, and a stored row the
    /// scheduler pulled back out of the menu and ran again (<see cref="MarkLiveThisRun"/>). A row the store replayed
    /// into the menu and nothing ran since, never did - which is what the menu's dot says with its colour: lived tabs
    /// wear the shell's live tint, replayed rows keep the colour of their recorded fate.
    /// </summary>
    public bool WasLiveTab => wasLiveThisRun || !FromStoredRow;

    private bool wasLiveThisRun;

    /// <summary>
    /// Sets the lived mark the finished menu's dot reads. The resume of a stored row calls it: the run it is about to
    /// take makes that row a live tab of this app run, whatever it was before the pull-back.
    /// </summary>
    internal void MarkLiveThisRun() => wasLiveThisRun = true;

    public TranscriptViewModel Transcript { get; }

    public RelayCommand StopCommand { get; }

    /// <summary>
    /// True while stopping this run would do something: it holds a run slot and no stop was requested yet. A queued child has
    /// no run to stop (<c>SubAgentControl.Stop</c> answers "not found" for it), so the buttons hide instead of doing nothing.
    /// </summary>
    public bool CanStop => status == SubAgentStatus.Running && !isStopRequested;

    /// <summary>
    /// The name the tab and the breadcrumb share: the label derived from the task + kind, else the id Core issued.
    /// </summary>
    public string DisplayName
    {
        get
        {
            if (derivedName is not null)
            {
                return derivedName;
            }

            // A row replayed from the store now carries the agent id the store kept, so it is named exactly like the tab it
            // was before the restart - the parent can name it again by that same id.
            if (AgentId.Length == 0 || string.Equals(AgentId, ChildSessionId, StringComparison.Ordinal))
            {
                return Kind;
            }

            return AgentId.StartsWith(Kind, StringComparison.OrdinalIgnoreCase)
                ? AgentId
                : Kind + " · " + AgentId;
        }
    }

    /// <summary>True when this row came from the store rather than a live start event.</summary>
    internal bool FromStoredRow { get; init; }

    /// <summary>
    /// The tab's title: the sub-agent's own name, nothing in front of it. The read-only/history state is a colour on the
    /// tab icon (the shell's tab header) instead of a glyph in the text - a prefix character pushed the name off the tab
    /// strip's baseline grid and had to be stripped again wherever the name was used.
    /// </summary>
    public string TabTitle => DisplayName;

    // ---------------------------------------------------------------- breadcrumb

    /// <summary>The session this sub-agent runs under, as its tab title reads it: the breadcrumb's first segment.</summary>
    public string ParentSessionTitle => parentTitle;

    /// <summary>The sub-agent's own name in the breadcrumb: the same word its tab is titled by.</summary>
    public string BreadcrumbName => DisplayName;

    /// <summary>True when there is a parent tab to switch back to and the shell wired the way there.</summary>
    public bool HasBackToParent => backToParent is not null && parentTitle.Length > 0;

    /// <summary>"Back to &lt;parent title&gt;": the parent segment's tooltip and accessible name.</summary>
    public string BackToParentText => SessionStrings.SessionBreadcrumbBackToParent(ParentSessionTitle);

    /// <summary>Selects the parent's tab again; the sub-agent tab stays where it is.</summary>
    public RelayCommand BackToParentCommand { get; }

    public bool IsReadOnly
    {
        get => isReadOnly;
        set => SetAndNotify(ref isReadOnly, value, nameof(TabTitle));
    }

    public SubAgentStatus Status
    {
        get => status;
        private set
        {
            if (SetAndNotify(ref status, value, nameof(StatusText)))
            {
                OnPropertyChanged(nameof(IsFinished));
                OnPropertyChanged(nameof(IsLive));
                OnPropertyChanged(nameof(EndedCompleted));
                OnPropertyChanged(nameof(EndedFailed));
                OnPropertyChanged(nameof(EndedStopped));
                OnPropertyChanged(nameof(CanStop));
                StopCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string StatusText => outcomeUnknown
        ? SessionStrings.SubagentEnded
        : status switch
        {
            SubAgentStatus.Queued => SessionStrings.SubagentQueued,
            SubAgentStatus.Running => SessionStrings.SubagentRunning,
            SubAgentStatus.Completed => SessionStrings.SubagentCompleted,
            SubAgentStatus.Stopped => SessionStrings.SubagentStopped,
            _ => SessionStrings.SubagentFailed,
        };

    public bool IsFinished => outcomeUnknown || status is SubAgentStatus.Completed or SubAgentStatus.Stopped or SubAgentStatus.Failed;

    /// <summary>
    /// How the run ended, one flag per colour the finished menu's dot wears. The dot carries the state and the words move to
    /// the row's tooltip, so a list of finished agents reads at a glance instead of spelling the same status out on every row.
    /// </summary>
    public bool EndedCompleted => !outcomeUnknown && status == SubAgentStatus.Completed;

    public bool EndedFailed => !outcomeUnknown && status == SubAgentStatus.Failed;

    public bool EndedStopped => !outcomeUnknown && status == SubAgentStatus.Stopped;

    /// <summary>
    /// When the run acquired a run slot (Core's <c>AgentSubAgentRunning.At</c>); <see cref="DateTimeOffset.MinValue"/> while it
    /// still waits for one. The elapsed reading counts from here, and the resource inspector orders its rows by it.
    /// </summary>
    public DateTimeOffset StartedAt => startedAt;

    public bool IsLive => !IsFinished;

    /// <summary>The one-line note beside the status, in the current language; empty when there is nothing to say.</summary>
    public string StatusNote => statusNote.Resolve();

    public bool HasStatusNote => !statusNote.IsEmpty;

    public string ElapsedText =>
        IsFinished || status == SubAgentStatus.Running ? TextFormat.Elapsed(elapsed) : TextFormat.None;

    /// <summary>The connected provider serving this child's model, as the start event carried it (null: the default).</summary>
    public string? ProviderId => providerId;

    /// <summary>The child's own readings - the same instruments class the root's strip uses, scoped to this agent.</summary>
    public SessionInstrumentsViewModel Instruments => instruments ??= new SessionInstrumentsViewModel(
        instrumentsSession,
        instrumentsSources,
        () => model,
        () => providerId,
        agentId: AgentId);

    /// <summary>Whether the child's instruments were ever built: the lazy gate the session's close respects.</summary>
    internal bool InstrumentsBuilt => instruments is not null;

    /// <summary>Releases the child's instruments, and only if they were ever built.</summary>
    /// <summary>
    /// Ends this row's resources: its instruments and the pictures its transcript decoded. Called once, when the session
    /// closes — not when the row retires into the finished menu, because a retired row can be resumed and its transcript
    /// reused, and <see cref="ImageThumbnailViewModel.Release"/> is final.
    /// </summary>
    public void Dispose()
    {
        instruments?.Dispose();
        Transcript.ReleaseImages();
    }

    /// <summary>
    /// Drops the replayed transcript and readings of a finished child the scheduler no longer holds in memory - it left
    /// the reuse window, or a trim / idle-limit eviction moved it to its stored state. The row stays in the finished
    /// menu; opening it replays its stored messages again (<see cref="SessionWorkspaceViewModel.OpenFinished"/>), and a
    /// later spawn or resume rebuilds the child from that state. Never called for a child the scheduler still holds,
    /// whose transcript the next run continues.
    /// </summary>
    internal void UnloadTranscript()
    {
        Transcript.Clear();
        ResetHistory();
        instruments?.Dispose();
        instruments = null;
    }

    /// <summary>Whether the child's stored transcript has turns older than the page currently replayed.</summary>
    public bool HasOlderHistory
    {
        get => hasOlderHistory;
        private set => Set(ref hasOlderHistory, value);
    }

    /// <summary>Whether the last older-page read failed; the tab shows the retry line until a later read succeeds.</summary>
    public bool OlderLoadFailed
    {
        get => olderLoadFailed;
        private set => Set(ref olderLoadFailed, value);
    }

    /// <summary>
    /// Replays the newest page of this child's stored transcript into the empty tab and remembers the cursor so older
    /// pages can be loaded on demand. Returns the summed usage and the last measured context reading for the caller's
    /// instruments; both empty when the child stored nothing.
    /// </summary>
    internal async Task<(TokenUsage Usage, int? ContextTokens)> ReplayHistoryAsync(
        ISessionStore store,
        ITurnMetricsStore? turnMetrics,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ResetHistory();
        var load = await TranscriptReplay
            .ReadPageAsync(store, turnMetrics, ChildSessionId, long.MaxValue, SessionWorkspaceViewModel.HistoryPageMessages, ct)
            .ConfigureAwait(true);
        historyLoaded = true;
        if (load.Page.Messages.Count == 0)
        {
            return (TokenUsage.Empty, null);
        }

        historyStore = store;
        historyMetricStore = turnMetrics;
        historyMetrics = load.Metrics;
        historyBeforeSeq = load.Page.Messages[0].Seq;
        historyTurnsBefore = load.Page.TurnsBefore;
        historyPagesLoaded = 1;
        HasOlderHistory = load.Page.HasMore && historyPagesLoaded < SessionWorkspaceViewModel.HistoryPageLimit;
        Transcript.MessageSource ??= TranscriptMessageSource.Create(store, ChildSessionId);
        var usage = TranscriptReplay.Apply(Transcript, load.Page.Messages, load.Metrics, load.Compactions, load.LatestCompletedCompactionSeq);
        // The page's last card still names the model the child ran with, and then leaves the transcript: a child's
        // transcript isolates its turns, so the run resumed under this tab opens a card of its own in the new task's round
        // instead of continuing the closed card above it.
        if (Transcript.Current is { ModelName: { Length: > 0 } storedModel } last)
        {
            SeedStoredModel(last.ProviderName, storedModel);
        }

        Transcript.ForgetClosedTurn();
        return (usage, TranscriptReplay.LastMeasuredContextTokens(load.Page.Messages, load.Compactions));
    }

    /// <summary>
    /// Reads the page before the oldest round on screen and prepends it, reusing the metrics rows read with the first
    /// page so paging back costs one bounded page rather than a pass over the child session.
    /// </summary>
    public async Task<SessionWorkspaceViewModel.OlderPageLoad> LoadOlderHistoryAsync(CancellationToken ct)
    {
        if (!historyLoaded)
        {
            return SessionWorkspaceViewModel.OlderPageLoad.NotReady;
        }

        if (historyStore is null || !HasOlderHistory)
        {
            return SessionWorkspaceViewModel.OlderPageLoad.Exhausted;
        }

        if (loadingOlderHistory)
        {
            return SessionWorkspaceViewModel.OlderPageLoad.NotReady;
        }

        if (historyPagesLoaded >= SessionWorkspaceViewModel.HistoryPageLimit)
        {
            HasOlderHistory = false;
            historyMetrics = [];
            AppLogs.Session.ZLogInformation(
                $"older history capped at {SessionWorkspaceViewModel.HistoryPageLimit} pages for session {ChildSessionId}");
            return SessionWorkspaceViewModel.OlderPageLoad.Exhausted;
        }

        loadingOlderHistory = true;
        var generation = historyGeneration;
        try
        {
            var load = await TranscriptReplay
                .ReadPageAsync(
                    historyStore,
                    historyMetricStore,
                    ChildSessionId,
                    historyBeforeSeq,
                    SessionWorkspaceViewModel.HistoryPageMessages,
                    ct,
                    historyMetrics,
                    historyTurnsBefore)
                .ConfigureAwait(true);
            if (generation != historyGeneration)
            {
                return SessionWorkspaceViewModel.OlderPageLoad.NotReady;
            }

            OlderLoadFailed = false;
            if (load.Page.Messages.Count == 0)
            {
                HasOlderHistory = false;
                return SessionWorkspaceViewModel.OlderPageLoad.Exhausted;
            }

            var (older, _) = TranscriptReplay.ReplayPage(load, messageSource: Transcript.MessageSource);
            Transcript.PrependRounds(older);
            historyPagesLoaded++;
            historyBeforeSeq = load.Page.Messages[0].Seq;
            historyTurnsBefore = load.Page.TurnsBefore;
            HasOlderHistory = load.Page.HasMore && historyPagesLoaded < SessionWorkspaceViewModel.HistoryPageLimit;
            if (load.Page.HasMore && historyPagesLoaded >= SessionWorkspaceViewModel.HistoryPageLimit)
            {
                historyMetrics = [];
                AppLogs.Session.ZLogInformation(
                    $"older history capped at {SessionWorkspaceViewModel.HistoryPageLimit} pages for session {ChildSessionId}");
            }

            return SessionWorkspaceViewModel.OlderPageLoad.Loaded;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException)
        {
            AppLogs.Session.ZLogWarning($"older history read failed: {exception.Message}");
            OlderLoadFailed = true;
            return SessionWorkspaceViewModel.OlderPageLoad.Failed;
        }
        finally
        {
            loadingOlderHistory = false;
        }
    }

    private void ResetHistory()
    {
        historyGeneration++;
        historyLoaded = false;
        historyStore = null;
        historyMetricStore = null;
        historyMetrics = [];
        historyBeforeSeq = long.MaxValue;
        historyTurnsBefore = 0;
        historyPagesLoaded = 0;
        HasOlderHistory = false;
        OlderLoadFailed = false;
        loadingOlderHistory = false;
    }

    private SessionInstrumentsViewModel? instruments;
    private readonly SessionInfo instrumentsSession;
    private readonly ISessionInstrumentSources instrumentsSources;

    /// <summary>
    /// A stored row learns who it ran from its own last recorded turn: the replay already seeded that turn's divider with
    /// the metrics row's provider and model, and the instruments read the same pair so the window and the cost of a history
    /// tab are the model that actually ran, not an empty guess.
    /// </summary>
    public void SeedStoredModel(string? provider, string storedModel)
    {
        providerId = provider;
        model = storedModel;
    }

    /// <summary>The run's failure message, untranslated; null when the run did not fail.</summary>
    public string? Error => error.IsEmpty ? null : error.Resolve();

    public void MarkQueued()
    {
        Status = SubAgentStatus.Queued;
        SetStatusNote(SessionStrings.SubagentWaitingSlotText());
    }

    /// <summary>Clears the note: the status text itself already shows the running state.</summary>
    public void MarkRunning(DateTimeOffset at)
    {
        startedAt = at;
        Status = SubAgentStatus.Running;
        SetStatusNote(default);
    }

    public void MarkSteered(string instruction, int droppedToolCalls)
    {
        SetStatusNote(SessionStrings.SubAgentSteeredNote(droppedToolCalls));
        Transcript.AddNotice(SessionStrings.TurnSteeredNoticeText(ToolRowViewModel.Compact(instruction, 160)));
    }

    public void MarkFollowUp(string instruction, int pending)
    {
        SetStatusNote(SessionStrings.SubAgentFollowUpNote(pending));
        Transcript.AddNotice(SessionStrings.TurnFollowUpNoticeText(ToolRowViewModel.Compact(instruction, 160)));
    }

    /// <summary>
    /// When this child's last run ended, null while it has not run yet. It is what the roster window counts from: a finished
    /// child keeps its tab (and stays a reuse candidate for the scheduler) for <see cref="AgentOptions.DefaultSubAgentReuseWindow"/>,
    /// not until the next refresh.
    /// </summary>
    public DateTimeOffset? FinishedAt
    {
        get => finishedAt;
        private set => Set(ref finishedAt, value);
    }

    public void Finish(SubAgentStatus finalStatus, TimeSpan finalElapsed, string? finalError, DateTimeOffset at)
    {
        Status = finalStatus;
        FinishedAt = at;
        elapsed = finalElapsed;
        error = finalError is null ? default : LocText.Literal(finalError);
        // The terminal reason is the turn footnote's material, not the stats row's: the row says the state in one
        // word, and a failure's reason is the toast's to carry (see FinishSubAgent).
        SetStatusNote(default);
        // Isolated: the run is over, nothing more may append to its turn's card - a resumed run's next content must
        // begin a fresh one instead of piling into the closed (and possibly failed) card that "current" still names.
        Transcript.EndIsolatedTurn(finalElapsed, error);
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(ElapsedText));
        StopCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// The parent handed this child its next task: the per-run state starts clean. The stop gate reopens (a stop that was
    /// requested closed it for that run's life), the last run's error stops being the footnote, the unknown-outcome mark
    /// lifts - the new run will say how it went. The task and the model stay: a resumed run continues the same work.
    /// </summary>
    internal void MarkResumed()
    {
        isStopRequested = false;
        error = default;
        outcomeUnknown = false;
        FinishedAt = null;
        // Not finished any more, from this line on: a resumed run queues for a slot, and leaving the last run's status in
        // place would read as "ended" until its first event arrives (and would be indistinguishable from a duplicate
        // terminal event in FinishSubAgent).
        Status = SubAgentStatus.Queued;
        SetStatusNote(default);
        OnPropertyChanged(nameof(Error));
        StopCommand.NotifyCanExecuteChanged();
    }

    public void Tick()
    {
        if (IsFinished)
        {
            return;
        }

        if (status == SubAgentStatus.Running && startedAt != default)
        {
            elapsed = DateTimeOffset.Now - startedAt;
            OnPropertyChanged(nameof(ElapsedText));
            // The running round's model line counts from the same beat: one clock per tab, not one timer per row.
            Transcript.TickTurnClock();
        }
    }

    /// <summary>
    /// Re-raises every text this tab shows after a language switch. The values are all derived in the getters, so this only
    /// notifies; the owning session calls it for each of its sub-agents.
    /// </summary>
    public void RefreshText()
    {
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(TabTitle));
        OnPropertyChanged(nameof(HistoryName));
        OnPropertyChanged(nameof(HistoryToolTip));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusNote));
        OnPropertyChanged(nameof(HasStatusNote));
        // The child's own instruments follow the language switch by themselves (they subscribe like the root's do).
        OnPropertyChanged(nameof(ElapsedText));
        OnPropertyChanged(nameof(BreadcrumbName));
        OnPropertyChanged(nameof(BackToParentText));
        Transcript.RefreshText();
    }

    /// <summary>
    /// A sub-agent replayed from the store. The parent link is the agent row it hangs under ("root" for a direct child
    /// of the main session, otherwise the id of the ancestor's session). A status the store cannot prove is left unknown,
    /// which reads as a neutral "ended" instead of an invented "completed".
    /// </summary>
    public static SubAgentViewModel FromStored(
        string sessionId,
        SessionInfo session,
        string parentAgentId,
        SubAgentStatus? status,
        string? parentTitle = null,
        Action? backToParent = null,
        ISessionInstrumentSources? sources = null,
        SubAgentState? state = null)
    {
        var agent = new SubAgentViewModel(
            sessionId,
            state?.AgentId ?? session.Id,
            session.Id,
            session.AgentKind ?? string.Empty,
            session.Task ?? string.Empty,
            state?.Model.Model ?? string.Empty,
            stopRequested: null,
            parentAgentId,
            parentTitle,
            backToParent,
            sources,
            providerId: state?.Model.ProviderId,
            childInfo: session)
        {
            IsReadOnly = true,
            FromStoredRow = true,
            Thinking = state?.Model.Thinking,
        };
        var at = state?.FinishedAt ?? session.LastActiveAt;
        if (status is { } known)
        {
            agent.Finish(known, TimeSpan.Zero, null, at);
        }
        else
        {
            agent.MarkEndedUnknown();
            agent.MarkEndedAt(at);
        }

        return agent;
    }

    /// <summary>
    /// A row replayed from the store retires on the same roster window a live one does, so it needs the run end the store
    /// recorded even when the last message cannot prove how that run ended.
    /// </summary>
    internal void MarkEndedAt(DateTimeOffset at) => FinishedAt = at;

    /// <summary>Ended, with no stored evidence of how; the row then says only that it ended.</summary>
    private void MarkEndedUnknown()
    {
        outcomeUnknown = true;
        SetStatusNote(default);
        Transcript.EndIsolatedTurn(null, null);
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsFinished));
        OnPropertyChanged(nameof(IsLive));
        OnPropertyChanged(nameof(EndedCompleted));
        OnPropertyChanged(nameof(EndedFailed));
        OnPropertyChanged(nameof(EndedStopped));
        OnPropertyChanged(nameof(ElapsedText));
        StopCommand.NotifyCanExecuteChanged();
    }

    public override string ToString() => TabTitle;

    private void RequestStop()
    {
        isStopRequested = true;
        SetStatusNote(SessionStrings.SubagentStopRequestedText());
        OnPropertyChanged(nameof(CanStop));
        StopCommand.NotifyCanExecuteChanged();
        stopRequested?.Invoke(AgentId);
    }

    /// <summary>Sets the note; it keeps the key and its arguments, so a later language switch re-renders it.</summary>
    private void SetStatusNote(LocText value)
    {
        if (statusNote.Equals(value))
        {
            return;
        }

        statusNote = value;
        OnPropertyChanged(nameof(StatusNote));
        OnPropertyChanged(nameof(HasStatusNote));
    }
}

/// <summary>
/// The menu at the end of the bottom group's title bar that lists finished sub-agents, newest end first. The title bar
/// shows it as a compact button with the item count; a kept item opens its read-only tab.
/// </summary>
internal sealed class FinishedSubAgentsViewModel : ObservableObject
{
    private Action<SubAgentViewModel>? open;

    public ObservableCollection<SubAgentViewModel> Items { get; } = [];

    /// <summary>
    /// <c>已结束 (3)</c>: derived on every read so a language switch only has to re-raise it.
    /// </summary>
    public string Title => SessionStrings.FinishedAgentsMenu(Items.Count);

    public string Hint => SessionStrings.SubagentFinishedHint;

    /// <summary>Re-raises the texts after a language switch; the owning session calls this.</summary>
    public void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Hint));
    }

    /// <summary>Opens one item's read-only tab. The rows are a menu, so nothing stays selected: picking the same entry
    /// again works without a reset step.</summary>
    public void Open(SubAgentViewModel item) => open?.Invoke(item);

    /// <summary>Also enables the title-bar button: an empty menu has nothing to list.</summary>
    public bool HasItems => Items.Count > 0;

    /// <summary>
    /// Points the menu at one session's finished sub-agents; choosing one opens its read-only tab. The rows read newest
    /// first - by when each run ended, which a replayed row knows as its own last activity - so the child the user just
    /// closed sits at the top; the session's own <c>finished</c> list keeps its run-end order for everything else that
    /// reads it (the tree's snapshot, the resume scan).
    /// </summary>
    public void Bind(IEnumerable<SubAgentViewModel> items, Action<SubAgentViewModel> openAction)
    {
        open = openAction;
        Items.Clear();
        foreach (var item in items.OrderByDescending(item => item.FinishedAt ?? DateTimeOffset.MinValue))
        {
            Items.Add(item);
        }

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(Title));
    }
}

