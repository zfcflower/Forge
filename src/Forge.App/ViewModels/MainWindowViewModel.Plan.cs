using Forge.Core.Agents;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Logging;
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

    private bool planAwaitsApproval;
    private int planBadgeGeneration;
    private bool planDisposed;

    /// <summary>
    /// True while the active session's plan waits for the user's approval (the preference asks for it, a plan summary exists and
    /// the approval does not match it); the title-bar plan button shows a dot. Re-read when the active session changes and
    /// whenever its checklist or plan summary changes, so switching the preference on shows the dot at the next change.
    /// </summary>
    public bool PlanAwaitsApproval
    {
        get => planAwaitsApproval;
        private set
        {
            if (Set(ref planAwaitsApproval, value))
            {
                // The TODO panel carries the plan button now: its reminder dot follows the same answer.
                Todos.RefreshPlanBadge();
            }
        }
    }

    /// <summary>Called once from the constructor, before the window binds the overlay.</summary>
    private void InitializePlan()
    {
        OpenPlanCommand = new RelayCommand(TogglePlan, () => activeSession is not null);
        PropertyChanged += OnPlanActiveSessionChanged;
        composition.Todos.Changed += OnPlanTodosChanged;
        composition.Preferences.PropertyChanged += OnPlanPreferencesChanged;
    }

    private void DisposePlan()
    {
        composition.Todos.Changed -= OnPlanTodosChanged;
        composition.Preferences.PropertyChanged -= OnPlanPreferencesChanged;
        planDisposed = true;
    }

    private void OnPlanPreferencesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!planDisposed && e.PropertyName == nameof(Preferences.AppPreferences.PlanApprovalRequired))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!planDisposed)
                {
                    _ = RefreshPlanBadgeAsync();
                    plan?.RefreshApprovalPreference();
                }
            });
        }
    }

    /// <summary>
    /// Hard gate before opening a PR/MR from the app: when <c>planApprovalRequired</c> is on, the snapshotted session's plan
    /// must be approved (even if no summary or steps exist yet). Returns a localized refusal message when blocked, or null.
    /// </summary>
    private Task<string?> CheckPullRequestPlanApprovalAsync(string sessionId, CancellationToken ct) =>
        EvaluatePullRequestPlanApprovalAsync(composition.Preferences, composition.Todos, sessionId, ct);

    internal static async Task<string?> EvaluatePullRequestPlanApprovalAsync(
        Preferences.AppPreferences preferences,
        ITodoStore todos,
        string? sessionId,
        CancellationToken ct)
    {
        if (!preferences.PlanApprovalRequired || string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var state = await BackgroundRead.RunAsync(
            async token => PlanApproval.Evaluate(
                await todos.GetPlanSummaryAsync(sessionId, token).ConfigureAwait(false),
                await todos.ListAsync(sessionId, token).ConfigureAwait(false)),
            ct).ConfigureAwait(true);

        return state == PlanApprovalState.Approved ? null : Localization.GitStrings.GitShipPlanApprovalRequired;
    }

    private void OnPlanTodosChanged(string changedSessionId)
    {
        // Raised from whichever thread wrote the store; the badge belongs to the UI thread.
        Dispatcher.UIThread.Post(() =>
        {
            if (!planDisposed && string.Equals(changedSessionId, activeSession?.SessionId, StringComparison.Ordinal))
            {
                _ = RefreshPlanBadgeAsync();
            }
        });
    }

    private async Task RefreshPlanBadgeAsync()
    {
        var generation = Interlocked.Increment(ref planBadgeGeneration);
        var sessionId = activeSession?.SessionId;
        var awaiting = false;
        if (sessionId is not null && composition.Preferences.PlanApprovalRequired)
        {
            try
            {
                // The store reads run on the thread pool: forge.db is busy with the session store's writes, and the UI thread must not wait for it.
                var todos = composition.Todos;
                awaiting = await BackgroundRead.RunAsync(
                    async token => PlanApproval.Evaluate(
                        await todos.GetPlanSummaryAsync(sessionId, token).ConfigureAwait(false),
                        await todos.ListAsync(sessionId, token).ConfigureAwait(false)) == PlanApprovalState.Pending,
                    CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                AppLogs.Session.ZLogWarning($"could not read the plan approval of session '{sessionId}': {exception.Message}");
            }
        }

        // A newer read, or a session switch while this one ran, owns the answer.
        if (!planDisposed && generation == Volatile.Read(ref planBadgeGeneration))
        {
            PlanAwaitsApproval = awaiting;
        }
    }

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
        _ = RefreshPlanBadgeAsync();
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
            ? new PlanPanelSession(session.SessionId, session.Title, session.IsReadOnlyView)
            : null;

    bool IPlanPanelHost.PlanApprovalRequired => composition.Preferences.PlanApprovalRequired;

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

    /// <summary>
    /// Starts one review of a step of the plan the panel shows, on the active session's runtime (see
    /// <see cref="StartStepReviewAsync(string?, string, CancellationToken)"/>). The panel names the step and nothing else: the
    /// session is the one it reads, because that is the one whose checklist the step belongs to.
    /// </summary>
    Task<ReviewStartResult> IPlanPanelHost.StartStepReviewAsync(string stepId, CancellationToken ct) =>
        StartStepReviewAsync(activeSession?.SessionId, stepId, ct);

    /// <summary>
    /// The one entry both UI doors use for a step review without a turn: the plan panel's row and the review panel's "review all
    /// steps". The session's runtime is resolved (never built here) and asked; everything else - the checklist lookup, the one
    /// review per working directory, the package - is Core's, so a review started by a person cannot disagree with one the
    /// model asked for. A session this window cannot run answers <see cref="ReviewStartResult.Refused(string)"/> instead of
    /// throwing into a click handler.
    /// </summary>
    private async Task<ReviewStartResult> StartStepReviewAsync(string? sessionId, string stepId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return ReviewStartResult.Refused("This window shows no session, so there is no step to review.");
        }

        // A session the user opened under another one runs on its root's runtime and its steps live in its own checklist: that
        // runtime would look the step up in the root's checklist and refuse it. The root's tab is where such a step is reviewed.
        if (activeSession is { IsAgentSession: true } child && string.Equals(child.SessionId, sessionId, StringComparison.Ordinal))
        {
            return ReviewStartResult.Refused(
                "This is an agent session's plan: its steps are reviewed from its root session's plan, which reads the same worktree.");
        }

        // Archived and deleted sessions have no runtime left to review anything (RuntimeOfAsync answers null for them).
        var runtime = await RuntimeOfAsync(sessionId).ConfigureAwait(true);
        return runtime is null
            ? ReviewStartResult.Refused($"Session '{sessionId}' has no runtime in this window, so its steps cannot be reviewed.")
            : await runtime.StartStepReviewAsync(stepId, ct).ConfigureAwait(true);
    }

    /// <summary>
    /// The panel's "finish round": a person's own approval, recorded by the host against the worktree it reads now - the same
    /// coverage a reviewer's approve leaves - so the panel can close a round nobody was going to re-review.
    /// </summary>
    private async Task<StepReviewApproval> ApproveStepReviewAsync(string? sessionId, string stepId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return new StepReviewApproval(false, "This window shows no session, so there is no step to approve.");
        }

        if (activeSession is { IsAgentSession: true } child && string.Equals(child.SessionId, sessionId, StringComparison.Ordinal))
        {
            return new StepReviewApproval(false, "This is an agent session's plan: its steps are approved from its root session's plan.");
        }

        var runtime = await RuntimeOfAsync(sessionId).ConfigureAwait(true);
        return runtime is null
            ? new StepReviewApproval(false, $"Session '{sessionId}' has no runtime in this window, so its steps cannot be approved.")
            : await runtime.ApproveStepReviewAsync(stepId, ct).ConfigureAwait(true);
    }

    // ---------------------------------------------------------------- ITodoPanelHost

    void ITodoPanelHost.OpenPlan() => OpenPlanCommand.Execute(null);

    bool ITodoPanelHost.PlanAwaitsApproval => PlanAwaitsApproval;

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
            session.Cancel();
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
