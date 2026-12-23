using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Review;
using Forge.Core.Tools;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// The plan panel: one session's plan. It shows the plan summary the agent wrote, the steps with the summary, verification
/// and last review verdict recorded for each, the step to work on next, and the ways out of the panel - copy the plan,
/// export it, or open the pull request whose body it already is.
/// <para>The panel never writes the plan: step statuses, step commits and the plan summary belong to the agent's <c>todo</c>
/// calls, so the only action a step offers hands it back to the agent through the session's composer.</para>
/// <para>Threading: every public method runs on the UI thread. The store reads run on the thread pool through
/// <see cref="BackgroundRead"/> and come back with <c>ConfigureAwait(true)</c>; a read that a newer one overtook is dropped,
/// and reads are coalesced - a store change arriving during a read schedules one follow-up read instead of a second read
/// running beside it. Rows are patched in place, so a refresh keeps the list's scroll position while the agent works.</para>
/// </summary>
internal sealed class PlanPanelViewModel : NotifyingObject, IDisposable, ICopyableText
{
    private const string LooseSectionKey = "group:loose";
    private const string AdoptedSectionKey = "group:adopted";

    /// <summary>Longest suggested file name (without the extension) the export offers.</summary>
    private const int SuggestedNameLength = 60;

    /// <summary>What a step with no open reviewer findings answers with; shared, because it is the common case.</summary>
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
    private PlanRowViewModel? nextStep;
    private PlanNextActionKind nextActionKind;
    private int nextActionCount;
    private PlanRowViewModel? nextActionTarget;
    private int reviewSettledCount;
    private int reviewTotalCount;
    private bool isReviewingAny;
    private int generation;
    private bool refreshing;
    private bool refreshQueued;
    private bool isLoading;
    private bool disposed;

    internal enum PlanNextActionKind { None, Fix, Review }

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
        CloseCommand = new RelayCommand(() => this.host.ClosePlan());
        RefreshCommand = new AsyncRelayCommand(
            RefreshAsync,
            () => !refreshing,
            exception => SetStatus(LocText.Literal(exception.Message), failure: true));
        OpenPullRequestCommand = new RelayCommand(
            () => this.host.OpenPlanPullRequest(),
            () => this.host.CanOpenPlanPullRequest);
        NextActionCommand = new AsyncRelayCommand(NextActionAsync, () => CanRunNextAction, exception => SetStatus(LocText.Literal(exception.Message), failure: true));
        this.store.Changed += OnStoreChanged;
        if (this.reviewComments is { } comments)
        {
            comments.Changed += OnReviewChanged;
        }

        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The plan's rows, in the order the PR body renders them: a group's header row, its steps, then the queue.</summary>
    public ObservableCollection<PlanRowViewModel> Rows { get; } = [];

    /// <summary>Closes the overlay.</summary>
    public RelayCommand CloseCommand { get; }

    /// <summary>Reads the plan again; disabled while a read is running.</summary>
    public AsyncRelayCommand RefreshCommand { get; }

    /// <summary>Opens the pull-request compose dialog, whose body already starts with this plan.</summary>
    public RelayCommand OpenPullRequestCommand { get; }

    /// <summary>The banner's one button: "Show step" for changes requested, otherwise "Check All".</summary>
    public AsyncRelayCommand NextActionCommand { get; }

    /// <summary>Raised when the fix banner asks the view to scroll one row into view.</summary>
    public event Action<PlanRowViewModel>? FocusRowRequested;

    public bool HasNextAction => nextActionKind != PlanNextActionKind.None;

    public bool NextActionIsFix => nextActionKind == PlanNextActionKind.Fix;

    public bool NextActionIsReview => nextActionKind == PlanNextActionKind.Review;

    /// <summary>"2 steps need fixes — the review requested changes." / "1 step awaits review — run the agent reviewer."</summary>
    public string NextActionText => nextActionKind switch
    {
        PlanNextActionKind.Fix => PlanStrings.PlanNextFix(nextActionCount),
        PlanNextActionKind.Review => PlanStrings.PlanNextReview(nextActionCount),
        _ => string.Empty,
    };

    public string NextActionButtonText => nextActionKind == PlanNextActionKind.Fix
        ? PlanStrings.PlanNextShowStep
        : PlanStrings.PlanReviewAll;

    private bool CanRunNextAction => nextActionKind switch
    {
        PlanNextActionKind.Fix => nextActionTarget is not null,
        PlanNextActionKind.Review => !isReviewingAny,
        _ => false,
    };

    /// <summary>"2/5 reviewed" of the reviewable steps and adopted commits; empty when none are reviewable.</summary>
    public string ReviewProgressText => reviewTotalCount == 0
        ? string.Empty
        : PlanStrings.ReviewProgress(reviewSettledCount, reviewTotalCount);

    public bool HasReviewProgress => reviewTotalCount > 0;

    /// <summary>True while any reviewable row is being reviewed (Review All and per-row buttons stand down).</summary>
    public bool IsReviewingAny => isReviewingAny;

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
    /// The Markdown the summary area renders: the stored plan summary. The view turns it into controls, so the panel itself
    /// never builds a visual tree and stays testable without a window.
    /// </summary>
    public string SummaryText => summaryText;

    /// <summary>True when the summary area has text at all (otherwise the view shows why it is empty).</summary>
    public bool HasSummary => SummaryText.Length > 0;

    /// <summary>"Updated 06-01 12:00": when the current summary was written.</summary>
    public string SummaryStamp => summaryStamp;

    /// <summary>The stamp with the wording the panel shows beside the summary's heading; empty when there is nothing to say.</summary>
    public string SummaryUpdatedText => SummaryStamp is { Length: > 0 } stamp ? PlanStrings.PlanSummaryUpdatedText(stamp).Resolve() : string.Empty;

    public bool HasSummaryStamp => SummaryUpdatedText.Length > 0;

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
                await RefreshAsync(ct).ConfigureAwait(true);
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

    /// <summary>Switches to the Review panel where the findings are.</summary>
    internal void OpenReview() => host.OpenReviewPanel();

    /// <summary>Starts one serial Review All pass (the review banner's action) and reports its outcome in the status line.</summary>
    internal async Task ReviewAllAsync(CancellationToken ct)
    {
        if (host.PlanSession is { IsReadOnly: true })
        {
            SetStatus(PlanStrings.PlanStepReviewReadOnlyText(), failure: true);
            return;
        }

        var result = await host.StartReviewAllAsync(ct).ConfigureAwait(true);
        switch (result.Status)
        {
            case ReviewStartStatus.Started:
                SetStatus(PlanStrings.PlanReviewAllStartedText(
                    result.QueuedCount > 0
                        ? result.QueuedCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : result.AgentId ?? string.Empty));
                await RefreshAsync(ct).ConfigureAwait(true);
                break;
            case ReviewStartStatus.Busy:
                SetStatus(PlanStrings.PlanStepReviewBusyText(), failure: true);
                break;
            case ReviewStartStatus.NothingToReview:
                SetStatus(PlanStrings.PlanReviewAllNoneText());
                break;
            default:
                SetStatus(
                    result.Reason is { Length: > 0 } reason ? LocText.Literal(reason) : PlanStrings.PlanStepReviewRefusedText(),
                    failure: true);
                break;
        }
    }

    private async Task NextActionAsync(CancellationToken ct)
    {
        if (nextActionKind == PlanNextActionKind.Fix)
        {
            if (nextActionTarget is { } row)
            {
                row.Expand();
                FocusRowRequested?.Invoke(row);
            }

            return;
        }

        if (nextActionKind == PlanNextActionKind.Review)
        {
            await ReviewAllAsync(ct).ConfigureAwait(true);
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
                    var adopted = await ReadAdoptedAsync(readToken).ConfigureAwait(false);
                    var stepsById = new Dictionary<string, TodoItem>(StringComparer.Ordinal);
                    foreach (var item in items)
                    {
                        stepsById[item.Id] = item;
                    }

                    var adoptedItems = new List<TodoItem>(adopted.Count);
                    foreach (var commit in adopted)
                    {
                        var synthetic = AdoptedCommitItem.Create(id, commit);
                        adoptedItems.Add(synthetic);
                        stepsById[synthetic.Id] = synthetic;
                    }

                    var verdicts = await ReadVerdictsAsync(id, readToken).ConfigureAwait(false);
                    var openFindings = await ReadOpenFindingsAsync(id, stepsById, readToken).ConfigureAwait(false);
                    var reviewing = await host.ReviewingStepIdsAsync(readToken).ConfigureAwait(false);
                    var files = await ReadStepFilesAsync([.. items, .. adoptedItems], readToken).ConfigureAwait(false);
                    return new PlanLoad(planSummary, items, groups, adopted, verdicts, openFindings, files, reviewing);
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
    /// The branch commits no step owns; a host that cannot read git costs the adopted section, never the plan.
    /// </summary>
    private async Task<IReadOnlyList<AdoptedCommit>> ReadAdoptedAsync(CancellationToken ct)
    {
        try
        {
            return await host.AdoptedCommitsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLogs.Session.ZLogWarning($"could not read the adopted commits of session '{session?.Id}': {exception.Message}");
            return [];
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
    /// How many open reviewer findings each step of this session still has, by step id: one read for the whole plan (the
    /// store groups them by step), taken in the same pass as the verdicts, and one store change later they are on screen.
    /// The panel knows only its session, so it asks for the session's comments as a whole - a session's comments all belong
    /// to its own directory. A store that cannot be read costs the counts, never the plan.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, int>> ReadOpenFindingsAsync(
        string sessionId,
        IReadOnlyDictionary<string, TodoItem> stepsById,
        CancellationToken ct)
    {
        if (reviewComments is null)
        {
            return NoOpenFindings;
        }

        try
        {
            var comments = await reviewComments
                .QueryAsync(new ReviewQuery { SessionId = sessionId, Limit = int.MaxValue }, ct)
                .ConfigureAwait(false);
            var marked = await ReviewStaleness.MarkStaleAsync(comments, stepsById, ct).ConfigureAwait(false);
            var byStep = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var comment in marked)
            {
                if (comment.Author != ReviewAuthor.Reviewer
                    || !comment.IsOpen
                    || comment.Stale
                    || comment.StepId is not { Length: > 0 } stepId)
                {
                    continue;
                }

                byStep[stepId] = byStep.GetValueOrDefault(stepId) + 1;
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

    /// <summary>Puts the read plan on screen: the summary, the rows, the next step and the rendered body.</summary>
    private void Apply(PlanLoad load)
    {
        var summaryChanged = !string.Equals(summary?.Text, load.Summary?.Text, StringComparison.Ordinal)
                             || summary?.UpdatedAt != load.Summary?.UpdatedAt;
        summary = load.Summary;
        summaryText = load.Summary?.Text ?? string.Empty;
        summaryStamp = load.Summary is { } written ? TextFormat.ShortStamp(written.UpdatedAt) : string.Empty;
        planMarkdown = PrBodyRenderer.Render(load.Summary, load.Items, load.Groups);

        SyncRows(load.Items, load.Groups, load.Adopted);
        foreach (var row in Rows)
        {
            if (row is not { IsStepRow: true, Id: { } stepId })
            {
                continue;
            }

            row.SetReview(load.Verdicts.TryGetValue(stepId, out var entry) ? entry : null);
            row.SetOpenBlocking(load.OpenFindings.TryGetValue(stepId, out var open) ? open : 0);
            row.SetReviewing(load.Reviewing.Contains(stepId));
            row.UpdateFileCount(load.StepFiles.TryGetValue(stepId, out var files) ? files : null);
        }

        NextStep = Rows.FirstOrDefault(static row => row.IsNext);
        ApplyProgress(load.Items);
        ApplyReviewState();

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
        SyncRows([], [], []);
        NextStep = null;
        ApplyProgress([]);
        ApplyReviewState();
        RaiseSummaryChanged();
    }

    /// <summary>
    /// Brings the row list to the plan's order, patching the rows it already holds: a row whose key still exists keeps its
    /// element (and so the list's scroll position), a row that moved is moved, a new one is inserted, and the leftovers are
    /// dropped from the tail.
    /// </summary>
    private void SyncRows(IReadOnlyList<TodoItem> items, IReadOnlyList<TodoGroup> groups, IReadOnlyList<AdoptedCommit> adopted)
    {
        var fresh = BuildRows(items, groups, adopted);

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
            if (live.Key == AdoptedSectionKey)
            {
                live.UpdateAdoptedSection(fresh.Title, fresh.AdoptedCount);
            }
            else
            {
                live.UpdateGroup(fresh.Title, fresh.Done, fresh.Total, fresh.Status);
            }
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
    private List<PlanRowViewModel> BuildRows(
        IReadOnlyList<TodoItem> items,
        IReadOnlyList<TodoGroup> groups,
        IReadOnlyList<AdoptedCommit> adopted)
    {
        var rows = new List<PlanRowViewModel>(items.Count + groups.Count + adopted.Count + 2);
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

        if (adopted.Count > 0)
        {
            var adoptedRow = new PlanRowViewModel(AdoptedSectionKey, PlanStrings.PlanAdoptedTitle, isLooseSection: false, isAdoptedSection: true);
            adoptedRow.UpdateAdoptedSection(PlanStrings.PlanAdoptedTitle, adopted.Count);
            rows.Add(adoptedRow);
            foreach (var commit in adopted)
            {
                rows.Add(new PlanRowViewModel(this, AdoptedCommitItem.Create(session?.Id ?? string.Empty, commit), PlanStrings.PlanAdoptedTitle));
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

    private void ApplyReviewState()
    {
        var reviewable = new List<PlanRowViewModel>();
        foreach (var row in Rows)
        {
            if (row.IsReviewable)
            {
                reviewable.Add(row);
            }
        }

        var settled = 0;
        var flagged = new List<PlanRowViewModel>();
        var unsettled = new List<PlanRowViewModel>();
        var reviewingAny = false;
        foreach (var row in reviewable)
        {
            if (row.IsReviewSettled)
            {
                settled++;
            }
            else
            {
                unsettled.Add(row);
            }

            if (row.IsReviewing)
            {
                reviewingAny = true;
            }

            if (row.NeedsFix)
            {
                flagged.Add(row);
            }
        }

        reviewSettledCount = settled;
        reviewTotalCount = reviewable.Count;
        isReviewingAny = reviewingAny;

        if (flagged.Count > 0)
        {
            nextActionKind = PlanNextActionKind.Fix;
            nextActionCount = flagged.Count;
            nextActionTarget = flagged[0];
        }
        else if (unsettled.Count > 0)
        {
            nextActionKind = PlanNextActionKind.Review;
            nextActionCount = unsettled.Count;
            nextActionTarget = null;
        }
        else
        {
            nextActionKind = PlanNextActionKind.None;
            nextActionCount = 0;
            nextActionTarget = null;
        }

        foreach (var row in Rows)
        {
            row.ReviewCommand?.NotifyCanExecuteChanged();
        }

        OnPropertyChanged(nameof(HasNextAction));
        OnPropertyChanged(nameof(NextActionIsFix));
        OnPropertyChanged(nameof(NextActionIsReview));
        OnPropertyChanged(nameof(NextActionText));
        OnPropertyChanged(nameof(NextActionButtonText));
        OnPropertyChanged(nameof(ReviewProgressText));
        OnPropertyChanged(nameof(HasReviewProgress));
        OnPropertyChanged(nameof(IsReviewingAny));
        NextActionCommand.NotifyCanExecuteChanged();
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
        OnPropertyChanged(nameof(SummaryUpdatedText));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(ReviewProgressText));
        OnPropertyChanged(nameof(NextActionText));
        OnPropertyChanged(nameof(NextActionButtonText));
        OnPropertyChanged(nameof(SuggestedExportName));
        NextActionCommand.NotifyCanExecuteChanged();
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
        IReadOnlyList<AdoptedCommit> Adopted,
        IReadOnlyDictionary<string, StepReviewEntry> Verdicts,
        IReadOnlyDictionary<string, int> OpenFindings,
        IReadOnlyDictionary<string, int?> StepFiles,
        IReadOnlySet<string> Reviewing);
}
