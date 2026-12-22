using Forge.Core.Agents;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.App.Workbench;
using Forge.Core.Tools;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// The window's plan panel slot (wave W7 owns this file). <see cref="Plan"/> is the overlay the window shows: null hides it,
/// an instance is drawn by the template registered for its type in <c>App.axaml</c>. The panel is created when it is opened
/// and disposed when it closes, so a closed panel holds no store or language subscription.
/// <para>The shell is also the panel's host (<see cref="IPlanPanelHost"/>): it names the session the panel reads, runs the
/// pull-request flow, and writes a hand-off message into that session's composer - the three things the panel needs and must
/// not own.</para>
/// </summary>
internal sealed partial class MainWindowViewModel : IPlanPanelHost, ITodoPanelHost
{
    private PlanPanelViewModel? plan;

    /// <summary>The plan overlay's view model; null while the panel is closed.</summary>
    public PlanPanelViewModel? Plan
    {
        get => plan;
        private set => Set(ref plan, value);
    }

    /// <summary>The title-bar plan button: opens the panel, or closes it when it is already open.</summary>
    public RelayCommand OpenPlanCommand { get; private set; } = null!;

    /// <summary>Called once from the constructor, before the window binds the overlay.</summary>
    private void InitializePlan()
    {
        OpenPlanCommand = new RelayCommand(TogglePlan, () => activeSession is not null);
        PropertyChanged += OnPlanActiveSessionChanged;
    }

    private void DisposePlan() => PropertyChanged -= OnPlanActiveSessionChanged;

    /// <summary>
    /// A session switch closes the panel: it reads one session's plan, and leaving the previous session's plan on screen
    /// would report the wrong checklist. The open command follows the same fact - without an active session there is nothing
    /// to show.
    /// </summary>
    private void OnPlanActiveSessionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ActiveSession))
        {
            return;
        }

        OpenPlanCommand.NotifyCanExecuteChanged();
        ClosePlan();
    }

    private void TogglePlan()
    {
        if (plan is not null)
        {
            ClosePlan();
            return;
        }

        if (activeSession is null)
        {
            return;
        }

        var panel = new PlanPanelViewModel(composition.Todos, this, composition.StepReviews, reviews);
        Plan = panel;
        GitSync.ComposePullRequestCommand.CanExecuteChanged += OnPlanPullRequestGateChanged;
        panel.Open();
    }

    private void ClosePlan()
    {
        if (plan is not { } closing)
        {
            return;
        }

        GitSync.ComposePullRequestCommand.CanExecuteChanged -= OnPlanPullRequestGateChanged;
        Plan = null;
        closing.Dispose();
    }

    // ---------------------------------------------------------------- IPlanPanelHost

    PlanPanelSession? IPlanPanelHost.PlanSession =>
        activeSession is { } session
            ? new PlanPanelSession(session.SessionId, session.Info.Title, session.IsReadOnlyView)
            : null;

    /// <summary>
    /// The changed-file counts the plan panel shows, cached per (worktree, commit): a plan of ten committed steps costs ten git
    /// reads on its first open and none after that, across refreshes and re-opens. A failed read is not cached, so the next
    /// refresh tries again instead of remembering an error as a fact.
    /// </summary>
    private readonly Dictionary<(string WorkDir, string Sha), int> stepFileCounts = [];
    private readonly Lock stepFileCountLock = new();

    /// <summary>How many counts are kept before the cache starts over; a session's plan is far below this.</summary>
    private const int StepFileCountCacheLimit = 256;

    async Task<int?> IPlanPanelHost.StepCommitFileCountAsync(string commitId, CancellationToken ct)
    {
        if (activeSession is not { WorkDir: { Length: > 0 } workDir })
        {
            return null;
        }

        var key = (workDir, commitId);
        lock (stepFileCountLock)
        {
            if (stepFileCounts.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        int count;
        try
        {
            // Called from the panel's pool read already, but the git call must not ride the UI thread if that ever changes.
            var changes = await Task.Run(() => composition.Git.GetCommitChangesAsync(workDir, commitId, ct), ct).ConfigureAwait(false);
            count = changes.Count;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLogs.Session.ZLogWarning($"could not read the files of step commit '{commitId}': {exception.Message}");
            return null;
        }

        lock (stepFileCountLock)
        {
            if (stepFileCounts.Count >= StepFileCountCacheLimit)
            {
                stepFileCounts.Clear();
            }

            stepFileCounts[key] = count;
        }

        return count;
    }

    /// <summary>The same gate <see cref="IPlanPanelHost.OpenPlanPullRequest"/> runs through (it includes the row's busy state).</summary>
    bool IPlanPanelHost.CanOpenPlanPullRequest => GitSync.ComposePullRequestCommand.CanExecute(null);

    /// <summary>The git row's pull-request gate moved (a push finished, a PR appeared): the open panel's button follows it.</summary>
    private void OnPlanPullRequestGateChanged(object? sender, EventArgs e) => plan?.OpenPullRequestCommand.NotifyCanExecuteChanged();

    void IPlanPanelHost.OpenPlanPullRequest()
    {
        // The same command the ship-target row runs, so the dialog, its body (this plan) and its checks stay one path.
        if (GitSync.ComposePullRequestCommand.CanExecute(null))
        {
            GitSync.ComposePullRequestCommand.Execute(null);
        }
    }

    void IPlanPanelHost.ClosePlan() => ClosePlan();

    /// <summary>A review ended anywhere in the app: an open plan panel re-reads its reviewing/verdict state and a failure is surfaced.</summary>
    private void OnReviewCompleted(ReviewCompletion notice)
    {
        if (disposed)
        {
            return;
        }

        if (notice.Status is ReviewCompletionStatus.Failed or ReviewCompletionStatus.Stopped)
        {
            var subject = notice.StepId is { Length: > 0 } stepId ? "step #" + stepId : "this review";
            var detail = string.IsNullOrWhiteSpace(notice.Detail) ? notice.Status.ToString() : notice.Detail;
            composition.Notifications.Notify(
                NotificationLevel.Error,
                NotificationsStrings.NotificationsTitleReviewFailedText(),
                NotificationsStrings.NotificationsBodyReviewFailedText(subject, detail),
                "review-failed:" + notice.SessionId + ":" + notice.StepId);
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && plan is not null)
            {
                _ = plan.RefreshAsync(CancellationToken.None);
            }
        });
    }

    /// <summary>A step's review pending mark changed: an open plan panel re-reads its "Checking…" rows.</summary>
    private void OnReviewPendingChanged(string sessionId)
    {
        if (disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && plan is not null)
            {
                _ = plan.RefreshAsync(CancellationToken.None);
            }
        });
    }

    /// <summary>
    /// Starts one review of a step of the plan the panel shows, on the active session's runtime (see
    /// <see cref="StartStepReviewAsync(string?, string, CancellationToken)"/>). The panel names the step and nothing else: the
    /// session is the one it reads, because that is the one whose checklist the step belongs to.
    /// </summary>
    Task<ReviewStartResult> IPlanPanelHost.StartStepReviewAsync(string stepId, CancellationToken ct) =>
        StartStepReviewAsync(activeSession?.SessionId, stepId, ct);

    async Task<IReadOnlySet<string>> IPlanPanelHost.ReviewingStepIdsAsync(CancellationToken ct)
    {
        if (activeSession?.SessionId is not { Length: > 0 } sessionId)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        try
        {
            var runtime = await RuntimeOfAsync(sessionId).ConfigureAwait(true);
            return runtime is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : await runtime.ReviewingStepIdsAsync(ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLogs.Session.ZLogWarning($"could not read the in-flight reviews of session '{sessionId}': {exception.Message}");
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    async Task<IReadOnlyList<Forge.Core.Tools.AdoptedCommit>> IPlanPanelHost.AdoptedCommitsAsync(CancellationToken ct)
    {
        if (activeSession is not
            {
                SessionId: { Length: > 0 } sessionId,
                WorkDir: { Length: > 0 } workDir,
                Info.ProjectId: { Length: > 0 } projectId,
            })
        {
            return [];
        }

        try
        {
            var projects = await composition.Projects.ListAsync(ct).ConfigureAwait(false);
            if (projects.Any(project => string.Equals(project.Id, projectId, StringComparison.Ordinal)
                    && project.Kind == ProjectKind.General))
            {
                // General sessions share one repository; its commits are not this session's adopted work.
                return [];
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLogs.Session.ZLogWarning($"could not determine whether session '{sessionId}' is a General session: {exception.Message}");
            return [];
        }

        return await composition.AdoptedCommits.ListAsync(sessionId, workDir, ct).ConfigureAwait(false);
    }

    Task<ReviewStartResult> IPlanPanelHost.StartReviewAllAsync(CancellationToken ct) =>
        StartReviewAllForSessionAsync(activeSession?.SessionId, ct);

    /// <summary>Starts the serial Review All queue of one session's plan, through its runtime's host.</summary>
    private async Task<ReviewStartResult> StartReviewAllForSessionAsync(string? sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return ReviewStartResult.Refused("This window shows no session, so there are no steps to review.");
        }

        var runtime = await RuntimeOfAsync(sessionId).ConfigureAwait(true);
        return runtime is null
            ? ReviewStartResult.Refused($"Session '{sessionId}' has no runtime in this window, so its steps cannot be reviewed.")
            : await runtime.StartReviewAllAsync(ct).ConfigureAwait(true);
    }

    void IPlanPanelHost.OpenReviewPanel()
    {
        ClosePlan();
        ActivateWorkbenchTab(WorkbenchIds.ReviewTab);
    }

    /// <summary>
    /// The one entry both UI doors use for a step review without a turn: the plan panel's row and the review panel's "review
    /// all". The session's runtime is resolved (never built here) and asked; everything else - the checklist lookup, the plan
    /// queue, the package - is Core's, so a review started by a person cannot disagree with one the model asked for. A session
    /// this window cannot run answers <see cref="ReviewStartResult.Refused(string)"/> instead of throwing into a click
    /// handler.
    /// </summary>
    private async Task<ReviewStartResult> StartStepReviewAsync(string? sessionId, string stepId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return ReviewStartResult.Refused("This window shows no session, so there is no step to review.");
        }

        // Archived and deleted sessions have no runtime left to review anything (RuntimeOfAsync answers null for them).
        var runtime = await RuntimeOfAsync(sessionId).ConfigureAwait(true);
        return runtime is null
            ? ReviewStartResult.Refused($"Session '{sessionId}' has no runtime in this window, so its steps cannot be reviewed.")
            : await runtime.StartStepReviewAsync(stepId, ct).ConfigureAwait(true);
    }

    // ---------------------------------------------------------------- ITodoPanelHost

    void ITodoPanelHost.OpenPlan() => OpenPlanCommand.Execute(null);

    bool ITodoPanelHost.IsRunning => activeSession is { IsRunning: true };

    bool ITodoPanelHost.HasQueuedWork => activeSession is { HasQueued: true };

    /// <summary>
    /// Handing an item the user just queued to the agent: the same path the plan panel's hand-off runs (a draft is never
    /// overwritten, a read-only or handing-over session takes nothing), so a todo turns into a turn the user can see.
    /// </summary>
    AgentHandoff ITodoPanelHost.HandoffToAgent(string prompt) => HandoffToAgent(prompt);

    /// <summary>
    /// Stops the turn the panel started. It runs the same stop the composer's stop button runs, so the turn ends the way a stop
    /// always ends (partial text kept, the session reported as stopped) instead of being cut off at the token.
    /// </summary>
    void ITodoPanelHost.StopTurn()
    {
        if (activeSession is { IsRunning: true } session)
        {
            session.Cancel(allowTakeBack: false);
        }
    }

    /// <summary>
    /// Writes the hand-off message into the session's composer and sends it, or queues it while a turn runs. An unsent draft
    /// the user typed (text or attachments) is never overwritten or sent along: the panel reports that instead. A read-only view, a handing-over session and a
    /// composer that cannot send (compacting, gated) all report "unavailable" and leave nothing behind.
    /// </summary>
    AgentHandoff IPlanPanelHost.HandoffToAgent(string prompt) => HandoffToAgent(prompt);

    private AgentHandoff HandoffToAgent(string prompt)
    {
        if (activeSession is not { } session || session.IsReadOnlyView || session.IsHandingOver)
        {
            return AgentHandoff.Unavailable;
        }

        // Attachments count as unsent input too: the send would take them into the hand-off message.
        if (!string.IsNullOrWhiteSpace(session.Draft) || session.Composer.HasAttachments)
        {
            return AgentHandoff.BlockedByDraft;
        }

        session.Composer.ClearSlotSession();
        session.Draft = prompt;
        if (session.IsRunning)
        {
            if (!session.QueueCommand.CanExecute(null))
            {
                session.Draft = string.Empty;
                return AgentHandoff.Unavailable;
            }

            session.QueueCommand.Execute(null);
            return AgentHandoff.Queued;
        }

        if (!session.SendCommand.CanExecute(null))
        {
            session.Draft = string.Empty;
            return AgentHandoff.Unavailable;
        }

        session.SendCommand.Execute(null);
        return AgentHandoff.Sent;
    }
}
