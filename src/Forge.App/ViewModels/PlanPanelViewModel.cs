using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.Core.Tools;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// The plan panel: one session's plan. It shows the plan summary the agent wrote (and, on demand, any version it
/// replaced), the steps with the summary, verification and last review verdict recorded for each, the step to work on next,
/// the user's approval of the plan, and the ways out of the panel - copy the plan, export it, or open the pull request whose
/// body it already is.
/// <para>The panel never writes the plan: step statuses, step commits and the plan summary belong to the agent's <c>todo</c>
/// calls, so the only action a step offers hands it back to the agent through the session's composer. The one thing it
/// writes is the user's approval record (approve, revoke, send back), always before the message that tells the agent, so the
/// record - not the message - is what the agent's gate reads. An approval is taken for the summary and steps the panel
/// showed (<see cref="PlanApproval"/>), never for a fresh read at click time.</para>
/// <para>Threading: every public method runs on the UI thread. The store reads and the approval writes run on the thread pool through
/// <see cref="BackgroundRead"/> and come back with <c>ConfigureAwait(true)</c>; a read that a newer one overtook is dropped,
/// and reads are coalesced - a store change arriving during a read schedules one follow-up read instead of a second read
/// running beside it. Rows are patched in place, so a refresh keeps the list's scroll position while the agent works.</para>
/// </summary>
internal sealed class PlanPanelViewModel : NotifyingObject, IDisposable, ICopyableText
{
    /// <summary>How many replaced versions the panel asks the store for (the store keeps no more than this per session).</summary>
    internal const int RevisionTake = 50;

    private const string LooseSectionKey = "group:loose";

    /// <summary>Longest suggested file name (without the extension) the export offers.</summary>
    private const int SuggestedNameLength = 60;

    /// <summary>What a step with no open blocking findings answers with; shared, because it is the common case.</summary>
    private static readonly IReadOnlyDictionary<string, int> NoOpenFindings = new Dictionary<string, int>(StringComparer.Ordinal);

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;
    private readonly IPlanStore? planStore;
    private readonly IPlanPanelHost host;
    private readonly IStepReviewStore? reviews;

    /// <summary>
    /// The review comments of this session (<c>reviews.db</c>), when the panel was given one: a resolve, a dismissal or a
    /// finding the reviewer just reported changes what the step's review says, so the panel re-reads its verdict rows on every
    /// change of its own session. Null: the panel only follows the checklist.
    /// </summary>
    private readonly ReviewStore? reviewComments;

    private PlanApprovalState approvalState = PlanApprovalState.NoSummary;
    private string approvedStamp = string.Empty;
    private string shownTextHash = string.Empty;
    private string shownFingerprint = string.Empty;
    private string rejectReason = string.Empty;
    private PlanPanelSession? session;
    private PlanSummary? summary;
    private string planMarkdown = string.Empty;
    private string summaryText = string.Empty;
    private string summaryStamp = string.Empty;
    private int progressDone;
    private int progressTotal;
    private LocText statusText;
    private bool statusIsFailure;
    private bool statusIsReadFailure;
    private PlanRevisionViewModel? viewingRevision;
    private PlanRowViewModel? nextStep;
    private int generation;
    private bool refreshing;
    private bool refreshQueued;
    private bool isLoading;
    private bool disposed;

    /// <summary>The thread the panel was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    /// <param name="reviews">Where each step's last review verdict is read from; null shows no verdicts.</param>
    /// <param name="reviewComments">
    /// The session's review comments; their change events make the panel re-read the verdict rows, because a comment that was
    /// just resolved or dismissed is a different answer from the one the rows show. Null: nothing is subscribed.
    /// </param>
    public PlanPanelViewModel(ITodoStore store, IPlanPanelHost host, IStepReviewStore? reviews = null, ReviewStore? reviewComments = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        groupStore = store as ITodoGroupStore;
        planStore = store as IPlanStore;
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.reviews = reviews;
        this.reviewComments = reviewComments;
        ApproveCommand = new AsyncRelayCommand(ApproveAsync, () => CanApprove, ReportFailure);
        RevokeCommand = new AsyncRelayCommand(RevokeAsync, () => CanRevoke, ReportFailure);
        RejectCommand = new AsyncRelayCommand(RejectAsync, () => CanReject, ReportFailure);
        CloseCommand = new RelayCommand(() => this.host.ClosePlan());
        RefreshCommand = new AsyncRelayCommand(
            RefreshAsync,
            () => !refreshing,
            exception => SetStatus(LocText.Literal(exception.Message), failure: true));
        OpenPullRequestCommand = new RelayCommand(
            () => this.host.OpenPlanPullRequest(),
            () => this.host.CanOpenPlanPullRequest);
        BackToSummaryCommand = new RelayCommand(() => PreviewRevision(null));
        this.store.Changed += OnStoreChanged;
        if (this.reviewComments is { } comments)
        {
            comments.Changed += OnReviewChanged;
        }

        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The plan's rows, in the order the PR body renders them: a group's header row, its steps, then the queue.</summary>
    public ObservableCollection<PlanRowViewModel> Rows { get; } = [];

    /// <summary>The replaced versions of the plan summary, newest first.</summary>
    public ObservableCollection<PlanRevisionViewModel> Revisions { get; } = [];

    /// <summary>Closes the overlay.</summary>
    public RelayCommand CloseCommand { get; }

    /// <summary>Reads the plan again; disabled while a read is running.</summary>
    public AsyncRelayCommand RefreshCommand { get; }

    /// <summary>Opens the pull-request compose dialog, whose body already starts with this plan.</summary>
    public RelayCommand OpenPullRequestCommand { get; }

    /// <summary>Leaves the revision preview and shows the current summary again.</summary>
    public RelayCommand BackToSummaryCommand { get; }

    /// <summary>Approves the summary and steps the panel shows, then tells the agent.</summary>
    public AsyncRelayCommand ApproveCommand { get; }

    /// <summary>Withdraws the approval, then tells the agent.</summary>
    public AsyncRelayCommand RevokeCommand { get; }

    /// <summary>Withdraws the approval and sends the plan back to the agent with <see cref="RejectReason"/>.</summary>
    public AsyncRelayCommand RejectCommand { get; }

    /// <summary>Re-evaluates approval visibility and commands after the user toggles <c>planApprovalRequired</c> while the panel is open.</summary>
    internal void RefreshApprovalPreference() => RaiseApproval();

    /// <summary>True when the user asked for plan approval (the preference); the approval block is only drawn then.</summary>
    public bool ShowApproval => host.PlanApprovalRequired && session is not null;

    /// <summary>What the approval block says: nothing to approve yet, waiting, or approved and when.</summary>
    public string ApprovalText => approvalState switch
    {
        PlanApprovalState.Approved => PlanStrings.PlanApprovalApprovedText(approvedStamp).Resolve(),
        PlanApprovalState.Pending => PlanStrings.PlanApprovalPending,
        _ => PlanStrings.PlanApprovalNoSummary,
    };

    public bool IsApproved => approvalState == PlanApprovalState.Approved;

    /// <summary>
    /// The user's reason for sending the plan back; kept in the box while the agent could not be told, so a blocked
    /// hand-off never loses it.
    /// </summary>
    public string RejectReason
    {
        get => rejectReason;
        set
        {
            if (Set(ref rejectReason, value ?? string.Empty))
            {
                RejectCommand.NotifyCanExecuteChanged();
            }
        }
    }

    // A version in the preview is not what the agent works from, and a read-only session cannot take the message.
    private bool CanApprove => ShowApproval && approvalState == PlanApprovalState.Pending && viewingRevision is null && session is { IsReadOnly: false };

    private bool CanRevoke => ShowApproval && approvalState == PlanApprovalState.Approved && session is { IsReadOnly: false };

    private bool CanReject =>
        ShowApproval && approvalState != PlanApprovalState.NoSummary && rejectReason.Trim().Length > 0 && session is { IsReadOnly: false };

    /// <summary>The session the panel shows, for its header; empty when the window has none.</summary>
    public string SessionTitle => session is { } current
        ? SessionTitles.Name(current.Title) ?? current.Title
        : string.Empty;

    /// <summary>The session's stored title in full, for the header's tooltip when the label had to be shortened.</summary>
    public string? SessionTitleTip => session is { } current
        && !string.Equals(current.Title, SessionTitle, StringComparison.Ordinal)
            ? current.Title
            : null;

    /// <summary>True when there is a session to read (otherwise the panel says so instead of showing an empty plan).</summary>
    public bool HasSession => session is not null;

    /// <summary>
    /// The Markdown the summary area renders: the current plan summary, or the version being previewed. The view turns it
    /// into controls, so the panel itself never builds a visual tree and stays testable without a window.
    /// </summary>
    public string SummaryText => viewingRevision?.Text ?? summaryText;

    /// <summary>True when the summary area has text at all (otherwise the view shows why it is empty).</summary>
    public bool HasSummary => SummaryText.Length > 0;

    /// <summary>"Updated 06-01 12:00": when the current summary was written; empty while a revision is previewed.</summary>
    public string SummaryStamp => viewingRevision is null ? summaryStamp : string.Empty;

    /// <summary>The stamp with the wording the panel shows beside the summary's heading; empty when there is nothing to say.</summary>
    public string SummaryUpdatedText => SummaryStamp is { Length: > 0 } stamp ? PlanStrings.PlanSummaryUpdatedText(stamp).Resolve() : string.Empty;

    public bool HasSummaryStamp => SummaryUpdatedText.Length > 0;

    /// <summary>True while an older version is on screen; the banner then says when it was replaced.</summary>
    public bool IsViewingRevision => viewingRevision is not null;

    /// <summary>The banner above the summary while a revision is previewed.</summary>
    public string RevisionBanner => viewingRevision is null ? string.Empty : PlanStrings.PlanRevisionBannerText(viewingRevision.TimeText).Resolve();

    /// <summary>"3/7 done" of the whole plan; empty when it has no steps.</summary>
    public string ProgressText => progressTotal == 0 ? string.Empty : PlanStrings.Progress(progressDone, progressTotal).Resolve();

    public bool HasProgress => progressTotal > 0;

    /// <summary>True when the plan has at least one step.</summary>
    public bool HasSteps => hasSteps;

    private bool hasSteps;

    /// <summary>The step the plan should work on next: the first in-progress one, else the first pending one.</summary>
    public PlanRowViewModel? NextStep
    {
        get => nextStep;
        private set => SetAndNotify(ref nextStep, value, nameof(HasNextStep));
    }

    public bool HasNextStep => nextStep is not null;

    /// <summary>"4 versions"; empty when nothing was replaced yet.</summary>
    public string RevisionsCountText => Revisions.Count == 0 ? string.Empty : PlanStrings.RevisionCount(Revisions.Count).Resolve();

    public bool HasRevisions => Revisions.Count > 0;

    /// <summary>The panel's one line of feedback: a failed read, a hand-off, an export; empty when there is nothing to say.</summary>
    public string StatusText
    {
        get
        {
            if (statusText.IsEmpty && isLoading && !HasSummary && Rows.Count == 0)
            {
                return PlanStrings.PlanStatusLoading;
            }

            return statusText.Resolve();
        }
    }

    public bool HasStatus => statusText.IsEmpty ? isLoading && !HasSummary && Rows.Count == 0 : true;

    /// <summary>True when the status line reports a failure (the view draws it in the danger colour).</summary>
    public bool StatusIsFailure => statusIsFailure;

    /// <summary>The rendered plan exactly as the pull request body carries it; what the copy button puts on the clipboard.</summary>
    public string CopyText => planMarkdown;

    /// <summary>The file name the export suggests: the session's title, reduced to characters a file name can hold.</summary>
    public string SuggestedExportName => SuggestFileName(session?.Title) + "-plan.md";

    /// <summary>Reads the session's plan for the first time; the shell calls this right after it creates the panel.</summary>
    public void Open()
    {
        session = host.PlanSession;
        OnPropertyChanged(nameof(SessionTitle));
        OnPropertyChanged(nameof(SessionTitleTip));
        OnPropertyChanged(nameof(HasSession));
        OnPropertyChanged(nameof(SuggestedExportName));
        _ = RefreshAsync(CancellationToken.None);
    }

    /// <summary>
    /// Reads the summary, the items, the groups and the replaced versions, then patches the panel. A read that a newer one
    /// overtook is dropped; a failure lands in the status line instead of leaving the panel empty without a word.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (disposed)
        {
            return;
        }

        if (refreshing)
        {
            refreshQueued = true;
            return;
        }

        refreshing = true;
        RefreshCommand.NotifyCanExecuteChanged();
        try
        {
            do
            {
                refreshQueued = false;
                await LoadAsync(ct).ConfigureAwait(true);
            }
            while (refreshQueued && !disposed);
        }
        finally
        {
            refreshing = false;
            RefreshCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Shows one replaced version in the summary area, or the current summary again when null.</summary>
    internal void PreviewRevision(PlanRevisionViewModel? revision)
    {
        viewingRevision = revision;
        RaiseSummaryChanged();
        OnPropertyChanged(nameof(IsViewingRevision));
        OnPropertyChanged(nameof(RevisionBanner));
        ApproveCommand.NotifyCanExecuteChanged();
    }

    // ---------------------------------------------------------------- approval

    /// <summary>
    /// Records the approval of exactly what the panel showed, and only then tells the agent. The store compares the shown
    /// hashes with the plan as it is now inside one transaction, so a plan the agent rewrote a moment ago is refused: the
    /// panel reads again and asks the user to look at it before approving.
    /// </summary>
    internal async Task ApproveAsync(CancellationToken ct)
    {
        if (session is not { } current)
        {
            return;
        }

        // The store writes on the thread pool: its transaction waits for forge.db, which the session store is writing all the time.
        var (id, textHash, fingerprint) = (current.Id, shownTextHash, shownFingerprint);
        if (planStore is null || !await BackgroundRead.RunAsync(token => planStore.SetPlanApprovalAsync(id, textHash, fingerprint, token), ct).ConfigureAwait(true))
        {
            SetStatus(PlanStrings.PlanApprovalStaleText(), failure: true);
            await RefreshAsync(ct).ConfigureAwait(true);
            return;
        }

        // The refresh the store's change raises is a read away; until it lands the buttons must already say what was written,
        // or a second click would write and send the same message again.
        SetApprovalState(PlanApprovalState.Approved);
        ReportTold(host.HandoffToAgent(PlanStrings.ApprovedPrompt), PlanStrings.PlanApprovalToldApprovedText());
    }

    /// <summary>Clears the approval first (the safe direction), then tells the agent, whatever it was doing.</summary>
    internal async Task RevokeAsync(CancellationToken ct)
    {
        if (session is not { } current)
        {
            return;
        }

        var id = current.Id;
        if (planStore is not null)
        {
            await BackgroundRead.RunAsync(token => planStore.ClearPlanApprovalAsync(id, token), ct).ConfigureAwait(true);
        }
        SetApprovalState(PlanApprovalState.Pending);
        ReportTold(host.HandoffToAgent(PlanStrings.RevokedPrompt), PlanStrings.PlanApprovalToldRevokedText());
    }

    /// <summary>
    /// Clears the approval and sends the user's reason. A reason the agent could not be handed (an unsent draft in the
    /// composer, a session that cannot take a message) stays in the box.
    /// </summary>
    internal async Task RejectAsync(CancellationToken ct)
    {
        if (session is not { } current)
        {
            return;
        }

        var reason = rejectReason.Trim();
        var id = current.Id;
        if (planStore is not null)
        {
            await BackgroundRead.RunAsync(token => planStore.ClearPlanApprovalAsync(id, token), ct).ConfigureAwait(true);
        }
        SetApprovalState(PlanApprovalState.Pending);
        var outcome = host.HandoffToAgent(PlanStrings.RejectedPrompt(reason));
        if (outcome is AgentHandoff.Sent or AgentHandoff.Queued)
        {
            RejectReason = string.Empty;
        }

        ReportTold(outcome, PlanStrings.PlanApprovalToldRejectedText());
    }

    private void ReportTold(AgentHandoff outcome, LocText told)
    {
        var delivered = outcome is AgentHandoff.Sent or AgentHandoff.Queued;
        SetStatus(delivered ? told : PlanStrings.PlanApprovalNotToldText(), failure: !delivered);
    }

    private void ReportFailure(Exception exception)
    {
        AppLogs.Session.ZLogWarning($"plan approval failed: {exception.Message}");
        SetStatus(LocText.Literal(exception.Message), failure: true);
    }

    private void SetApprovalState(PlanApprovalState state)
    {
        approvalState = state;
        RaiseApproval();
    }

    private void RaiseApproval()
    {
        OnPropertyChanged(nameof(ShowApproval));
        OnPropertyChanged(nameof(ApprovalText));
        OnPropertyChanged(nameof(IsApproved));
        ApproveCommand.NotifyCanExecuteChanged();
        RevokeCommand.NotifyCanExecuteChanged();
        RejectCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Hands one step back to the agent: the message names the step's id (so the agent's <c>todo</c> call finds it) and asks
    /// for the done mark with its summary and verification. The outcome is reported in the status line.
    /// </summary>
    internal void Handoff(PlanRowViewModel step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.IsDone)
        {
            return;
        }

        if (host.PlanSession is not { } current || current.IsReadOnly)
        {
            SetStatus(PlanStrings.PlanHandoffReadOnlyText(), failure: true);
            return;
        }

        var outcome = host.HandoffToAgent(PlanStrings.HandoffPrompt(step.Title, step.Id ?? string.Empty, step.GroupTitle, step.Note));
        SetStatus(
            outcome switch
            {
                AgentHandoff.Sent => PlanStrings.PlanHandoffSentText(step.Title),
                AgentHandoff.Queued => PlanStrings.PlanHandoffQueuedText(step.Title),
                AgentHandoff.BlockedByDraft => PlanStrings.PlanHandoffBlockedText(),
                _ => PlanStrings.PlanHandoffUnavailableText(),
            },
            failure: outcome is not (AgentHandoff.Sent or AgentHandoff.Queued));
    }

    /// <summary>
    /// Starts one review of <paramref name="step"/> without a turn: Core's reviewer reads the step's change set in the
    /// background and its report reaches the session as a reply, so nothing here starts a turn or waits for the reviewer. The
    /// three answers land in the status line - who is reading, that this working directory already has one, or why it could
    /// not start - and the refusal's own words are shown as they came, because they name the step or the missing change set.
    /// </summary>
    internal async Task ReviewAsync(PlanRowViewModel step, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.Id is not { Length: > 0 } stepId)
        {
            return;
        }

        if (host.PlanSession is { IsReadOnly: true })
        {
            SetStatus(PlanStrings.PlanStepReviewReadOnlyText(), failure: true);
            return;
        }

        ReviewStartResult result;
        try
        {
            result = await host.StartStepReviewAsync(stepId, ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLogs.Session.ZLogWarning($"could not start the review of step '{stepId}': {exception.Message}");
            SetStatus(LocText.Literal(exception.Message), failure: true);
            return;
        }

        switch (result.Status)
        {
            case ReviewStartStatus.Started:
                SetStatus(PlanStrings.PlanStepReviewStartedText(result.AgentId ?? string.Empty));
                break;
            case ReviewStartStatus.Busy:
                SetStatus(PlanStrings.PlanStepReviewBusyText(), failure: true);
                break;
            case ReviewStartStatus.NothingToReview:
                // Nothing changed since the last look: an ordinary answer, not a failure (forge-core-sessions).
                SetStatus(PlanStrings.PlanStepReviewNothingText());
                break;
            default:
                SetStatus(
                    result.Reason is { Length: > 0 } reason ? LocText.Literal(reason) : PlanStrings.PlanStepReviewRefusedText(),
                    failure: true);
                break;
        }
    }

    /// <summary>Writes the rendered plan to <paramref name="path"/>; the outcome is reported in the status line.</summary>
    public async Task ExportAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            await File.WriteAllTextAsync(path, planMarkdown, ct).ConfigureAwait(true);
            SetStatus(PlanStrings.PlanExportDoneText(path));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            AppLogs.Session.ZLogWarning($"could not export the plan to '{path}': {exception.Message}");
            SetStatus(PlanStrings.PlanExportFailedText(exception.Message), failure: true);
        }
    }

    /// <summary>Drops the store and language subscriptions; a closed panel must be refreshed by neither.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        store.Changed -= OnStoreChanged;
        if (reviewComments is { } comments)
        {
            comments.Changed -= OnReviewChanged;
        }

        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    // ---------------------------------------------------------------- reading

    private async Task LoadAsync(CancellationToken ct)
    {
        if (host.PlanSession is not { } current)
        {
            session = null;
            OnPropertyChanged(nameof(SessionTitle));
            OnPropertyChanged(nameof(SessionTitleTip));
            OnPropertyChanged(nameof(HasSession));
            ApplyEmpty();
            return;
        }

        if (!current.Equals(session))
        {
            session = current;
            OnPropertyChanged(nameof(SessionTitle));
            OnPropertyChanged(nameof(SessionTitleTip));
            OnPropertyChanged(nameof(HasSession));
            OnPropertyChanged(nameof(SuggestedExportName));
        }

        var token = Interlocked.Increment(ref generation);
        SetLoading(true);
        try
        {
            var id = current.Id;
            var load = await BackgroundRead.RunAsync(
                async readToken =>
                {
                    var planSummary = planStore is not null ? await planStore.GetPlanSummaryAsync(id, readToken).ConfigureAwait(false) : null;
                    var items = await store.ListAsync(id, readToken).ConfigureAwait(false);
                    var groups = groupStore is not null ? await groupStore.ListGroupsAsync(id, readToken).ConfigureAwait(false) : [];
                    var revisions = planStore is not null ? await planStore.ListPlanRevisionsAsync(id, RevisionTake, readToken).ConfigureAwait(false) : [];
                    var verdicts = await ReadVerdictsAsync(id, readToken).ConfigureAwait(false);
                    var openFindings = await ReadOpenFindingsAsync(id, readToken).ConfigureAwait(false);
                    var files = await ReadStepFilesAsync(items, readToken).ConfigureAwait(false);
                    return new PlanLoad(planSummary, items, groups, revisions, verdicts, openFindings, files);
                },
                ct).ConfigureAwait(true);

            if (token != Volatile.Read(ref generation) || disposed)
            {
                return;
            }

            Apply(load);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"could not read the plan of session '{current.Id}': {exception.Message}");
            SetStatus(PlanStrings.PlanStatusFailedText(exception.Message), failure: true);
            statusIsReadFailure = true;
        }
        finally
        {
            if (token == Volatile.Read(ref generation))
            {
                SetLoading(false);
            }
        }
    }

    /// <summary>
    /// Each step's last review verdict by step id. A store that cannot be read costs the verdict rows, never the plan: the
    /// ledger documents that its store may throw.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, StepReviewEntry>> ReadVerdictsAsync(string sessionId, CancellationToken ct)
    {
        if (reviews is null)
        {
            return new Dictionary<string, StepReviewEntry>();
        }

        try
        {
            var entries = await reviews.LoadAsync(sessionId, ct).ConfigureAwait(false);
            return entries.ToDictionary(static entry => entry.StepId, StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLogs.Session.ZLogWarning($"could not read the review verdicts of session '{sessionId}': {exception.Message}");
            return new Dictionary<string, StepReviewEntry>();
        }
    }

    /// <summary>
    /// How many blocking review comments each step of this session still has, by step id: one read for the whole plan (the
    /// store groups them by step), taken in the same pass as the verdicts, and one store change later they are on screen.
    /// The panel knows only its session, so it asks for the session's comments as a whole - a session's comments all belong
    /// to its own directory. A store that cannot be read costs the counts, never the plan.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, int>> ReadOpenFindingsAsync(string sessionId, CancellationToken ct)
    {
        if (reviewComments is null)
        {
            return NoOpenFindings;
        }

        try
        {
            var counts = await reviewComments.OpenBlockingByStepAsync(string.Empty, sessionId, ct).ConfigureAwait(false);
            if (counts.Count == 0)
            {
                return NoOpenFindings;
            }

            var byStep = new Dictionary<string, int>(counts.Count, StringComparer.Ordinal);
            foreach (var count in counts)
            {
                byStep[count.StepId] = count.Count;
            }

            return byStep;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLogs.Session.ZLogWarning($"could not read the open review findings of session '{sessionId}': {exception.Message}");
            return NoOpenFindings;
        }
    }

    /// <summary>
    /// How many files each committed step changed, by step id: one git read per commit, which the host caches per commit, so a
    /// refresh after the first costs nothing. Only committed steps are asked about - an uncommitted step has no change set to
    /// count - and a commit git cannot read costs its row's count, never the plan.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, int?>> ReadStepFilesAsync(IReadOnlyList<TodoItem> items, CancellationToken ct)
    {
        var files = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item.CommitId is not { Length: > 0 } commit)
            {
                continue;
            }

            files[item.Id] = await host.StepCommitFileCountAsync(commit, ct).ConfigureAwait(false);
        }

        return files;
    }

    /// <summary>Puts the read plan on screen: the summary, the rows, the next step, the revisions and the rendered body.</summary>
    private void Apply(PlanLoad load)
    {
        approvalState = PlanApproval.Evaluate(load.Summary, load.Items);
        approvedStamp = load.Summary?.ApprovedAt is { } approvedAt ? TextFormat.ShortStamp(approvedAt) : string.Empty;
        shownTextHash = load.Summary is { } shown ? PlanApproval.TextHash(shown.Text) : string.Empty;
        shownFingerprint = PlanApproval.StepsFingerprint(load.Items);
        RaiseApproval();

        var summaryChanged = !string.Equals(summary?.Text, load.Summary?.Text, StringComparison.Ordinal)
                             || summary?.UpdatedAt != load.Summary?.UpdatedAt;
        summary = load.Summary;
        summaryText = load.Summary?.Text ?? string.Empty;
        summaryStamp = load.Summary is { } written ? TextFormat.ShortStamp(written.UpdatedAt) : string.Empty;
        planMarkdown = PrBodyRenderer.Render(load.Summary, load.Items, load.Groups);

        SyncRows(load.Items, load.Groups);
        foreach (var row in Rows)
        {
            if (row is not { IsStepRow: true, Id: { } stepId })
            {
                continue;
            }

            row.SetReview(load.Verdicts.TryGetValue(stepId, out var entry) ? entry : null);
            row.SetOpenBlocking(load.OpenFindings.TryGetValue(stepId, out var open) ? open : 0);
            row.UpdateFileCount(load.StepFiles.TryGetValue(stepId, out var files) ? files : null);
        }

        NextStep = Rows.FirstOrDefault(static row => row.IsNext);
        ApplyProgress(load.Items);

        // A previewed version the store no longer holds (the history was trimmed) cannot stay on screen.
        if (viewingRevision is not null &&
            !load.Revisions.Any(revision => revision.ReplacedAt == viewingRevision.ReplacedAt &&
                                            string.Equals(revision.Text, viewingRevision.Text, StringComparison.Ordinal)))
        {
            viewingRevision = null;
            OnPropertyChanged(nameof(IsViewingRevision));
            OnPropertyChanged(nameof(RevisionBanner));
        }

        SyncRevisions(load.Revisions);

        // A read that succeeds again retires the report of the one that failed; a hand-off or export report stays.
        if (statusIsReadFailure)
        {
            SetStatus(default);
        }

        if (summaryChanged)
        {
            RaiseSummaryChanged();
        }

        OpenPullRequestCommand.NotifyCanExecuteChanged();
    }

    private void ApplyEmpty()
    {
        summary = null;
        summaryText = string.Empty;
        summaryStamp = string.Empty;
        planMarkdown = string.Empty;
        approvalState = PlanApprovalState.NoSummary;
        approvedStamp = string.Empty;
        shownTextHash = string.Empty;
        shownFingerprint = string.Empty;
        RaiseApproval();
        viewingRevision = null;
        SyncRows([], []);
        Revisions.Clear();
        NextStep = null;
        ApplyProgress([]);
        OnPropertyChanged(nameof(HasRevisions));
        OnPropertyChanged(nameof(RevisionsCountText));
        RaiseSummaryChanged();
        OnPropertyChanged(nameof(IsViewingRevision));
        OnPropertyChanged(nameof(RevisionBanner));
    }

    /// <summary>
    /// Brings the row list to the plan's order, patching the rows it already holds: a row whose key still exists keeps its
    /// element (and so the list's scroll position), a row that moved is moved, a new one is inserted, and the leftovers are
    /// dropped from the tail.
    /// </summary>
    private void SyncRows(IReadOnlyList<TodoItem> items, IReadOnlyList<TodoGroup> groups)
    {
        var fresh = BuildRows(items, groups);

        // The step to work on next: the first in-progress row, else the first pending one, in plan order.
        var nextKey = string.Empty;
        foreach (var row in fresh)
        {
            if (row is { IsStepRow: true, IsDone: false } candidate)
            {
                if (candidate.IsInProgress)
                {
                    nextKey = candidate.Key;
                    break;
                }

                if (nextKey.Length == 0 && candidate.IsPending)
                {
                    nextKey = candidate.Key;
                }
            }
        }

        var index = 0;
        while (index < fresh.Count)
        {
            var wanted = fresh[index];
            if (index >= Rows.Count || !string.Equals(Rows[index].Key, wanted.Key, StringComparison.Ordinal))
            {
                var existing = -1;
                for (var probe = index + 1; probe < Rows.Count; probe++)
                {
                    if (string.Equals(Rows[probe].Key, wanted.Key, StringComparison.Ordinal))
                    {
                        existing = probe;
                        break;
                    }
                }

                if (existing >= 0)
                {
                    Rows.Move(existing, index);
                }
                else
                {
                    Rows.Insert(index, wanted);
                }
            }

            // A row that was just inserted is patched as well: it is the one that carries the next-step mark when the plan's
            // next step is new.
            Patch(Rows[index], wanted, string.Equals(wanted.Key, nextKey, StringComparison.Ordinal));
            index++;
        }

        while (Rows.Count > fresh.Count)
        {
            Rows.RemoveAt(Rows.Count - 1);
        }

        var steps = fresh.Count(static row => row.IsStepRow);
        if (hasSteps != steps > 0)
        {
            hasSteps = steps > 0;
            OnPropertyChanged(nameof(HasSteps));
        }
    }

    /// <summary>Patches one live row from the freshly built one; a row that was just inserted is already its own value.</summary>
    private static void Patch(PlanRowViewModel live, PlanRowViewModel fresh, bool isNext)
    {
        if (live.IsGroupRow)
        {
            live.UpdateGroup(fresh.Title, fresh.Done, fresh.Total, fresh.Status);
        }
        else if (fresh.Source is { } item)
        {
            live.UpdateStep(item, isNext);
        }
    }

    /// <summary>
    /// Flattens the checklist into rows in the order <c>PrBodyRenderer</c> renders the plan: one header row per group that
    /// has steps (group order), each followed by its steps in their own order, then the steps that belong to no group under
    /// the loose section's heading. A step whose group is missing from the read falls back to the queue instead of vanishing.
    /// </summary>
    private List<PlanRowViewModel> BuildRows(IReadOnlyList<TodoItem> items, IReadOnlyList<TodoGroup> groups)
    {
        var rows = new List<PlanRowViewModel>(items.Count + groups.Count + 1);
        var grouped = new Dictionary<string, List<TodoItem>>(StringComparer.Ordinal);
        var loose = new List<TodoItem>();
        var orderedGroups = groups.OrderBy(static group => group.Order).ThenBy(static group => group.Id, StringComparer.Ordinal).ToList();
        foreach (var group in orderedGroups)
        {
            grouped[group.Id] = [];
        }

        foreach (var item in items.OrderBy(static item => item.Order).ThenBy(static item => item.Id, StringComparer.Ordinal))
        {
            if (item.GroupId is { Length: > 0 } groupId && grouped.TryGetValue(groupId, out var steps))
            {
                steps.Add(item);
            }
            else
            {
                loose.Add(item);
            }
        }

        foreach (var group in orderedGroups)
        {
            if (grouped[group.Id] is not { Count: > 0 } steps)
            {
                continue;
            }

            rows.Add(BuildGroupRow("group:" + group.Id, group.Title, isLooseSection: false, steps));
            foreach (var step in steps)
            {
                rows.Add(new PlanRowViewModel(this, step, group.Title));
            }
        }

        if (loose.Count > 0)
        {
            rows.Add(BuildGroupRow(LooseSectionKey, PlanStrings.PlanOtherSteps, isLooseSection: true, loose));
            foreach (var step in loose)
            {
                rows.Add(new PlanRowViewModel(this, step, null));
            }
        }

        return rows;
    }

    private static PlanRowViewModel BuildGroupRow(string key, string title, bool isLooseSection, IReadOnlyList<TodoItem> steps)
    {
        var row = new PlanRowViewModel(key, title, isLooseSection);
        row.UpdateGroup(
            title,
            steps.Count(static step => step.Status == TodoStatus.Done),
            steps.Count,
            TodoStatusRule.Derive(steps, static step => step.Status));
        return row;
    }

    private void ApplyProgress(IReadOnlyList<TodoItem> items)
    {
        var done = items.Count(static item => item.Status == TodoStatus.Done);
        if (progressDone == done && progressTotal == items.Count)
        {
            return;
        }

        progressDone = done;
        progressTotal = items.Count;
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(HasProgress));
    }

    private void SyncRevisions(IReadOnlyList<PlanRevision> revisions)
    {
        var same = revisions.Count == Revisions.Count;
        if (same)
        {
            for (var index = 0; index < revisions.Count; index++)
            {
                if (revisions[index].ReplacedAt != Revisions[index].ReplacedAt ||
                    !string.Equals(revisions[index].Text, Revisions[index].Text, StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }
        }

        if (same)
        {
            return;
        }

        // The store's order (newest recorded first) is the order; re-sorting by time would disagree with the comparison above
        // whenever two stamps are out of order (a clock step back) and rebuild the list on every read.
        Revisions.Clear();
        foreach (var revision in revisions)
        {
            Revisions.Add(new PlanRevisionViewModel(this, revision));
        }

        OnPropertyChanged(nameof(RevisionsCountText));
        OnPropertyChanged(nameof(HasRevisions));
    }

    // ---------------------------------------------------------------- reports and texts

    private void RaiseSummaryChanged()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(HasSummary));
        OnPropertyChanged(nameof(SummaryStamp));
        OnPropertyChanged(nameof(SummaryUpdatedText));
        OnPropertyChanged(nameof(HasSummaryStamp));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(StatusText));
    }

    private void SetLoading(bool value)
    {
        if (isLoading == value)
        {
            return;
        }

        isLoading = value;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
    }

    private void SetStatus(LocText text, bool failure = false)
    {
        statusText = text;
        statusIsReadFailure = false;
        statusIsFailure = failure;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(StatusIsFailure));
    }

    private void OnStoreChanged(string changedSessionId)
    {
        if (disposed || !string.Equals(changedSessionId, session?.Id, StringComparison.Ordinal))
        {
            return;
        }

        Dispatcher.UIThread.Post(() => _ = RefreshAsync(CancellationToken.None));
    }

    /// <summary>
    /// A review comment of this session was written or closed (<c>reviews.db</c>), which is what a step's verdict row reports:
    /// re-read it. Read by session id alone - the plan panel knows one session, and an id names exactly one - and posted to the
    /// UI thread, because the store raises the event on the thread that committed the write.
    /// </summary>
    private void OnReviewChanged(object? sender, ReviewChangedEventArgs e)
    {
        if (disposed || !string.Equals(e.SessionId, session?.Id, StringComparison.Ordinal))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && string.Equals(e.SessionId, session?.Id, StringComparison.Ordinal))
            {
                _ = RefreshAsync(CancellationToken.None);
            }
        });
    }

    /// <summary>The derived texts are resolved when they are read, so a language switch re-reads them without a new load.</summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the rows and the status line
        // are bound on the thread that built the panel.
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        foreach (var row in Rows)
        {
            row.RefreshTexts();
        }

        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(RevisionBanner));
        OnPropertyChanged(nameof(SummaryUpdatedText));
        OnPropertyChanged(nameof(ApprovalText));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(RevisionsCountText));
        OnPropertyChanged(nameof(SuggestedExportName));
    }

    /// <summary>The session title cut down to what a file name holds; empty titles suggest "plan".</summary>
    private static string SuggestFileName(string? title)
    {
        var builder = new StringBuilder(SuggestedNameLength);
        foreach (var character in title ?? string.Empty)
        {
            if (builder.Length == SuggestedNameLength)
            {
                break;
            }

            builder.Append(char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '-');
        }

        var name = builder.ToString().Trim('-', '_');
        return name.Length == 0 ? "plan" : name;
    }

    /// <summary>One read of the plan: the queries a refresh needs, together, so a mid-way failure has nothing to apply.</summary>
    private readonly record struct PlanLoad(
        PlanSummary? Summary,
        IReadOnlyList<TodoItem> Items,
        IReadOnlyList<TodoGroup> Groups,
        IReadOnlyList<PlanRevision> Revisions,
        IReadOnlyDictionary<string, StepReviewEntry> Verdicts,
        IReadOnlyDictionary<string, int> OpenFindings,
        IReadOnlyDictionary<string, int?> StepFiles);
}
