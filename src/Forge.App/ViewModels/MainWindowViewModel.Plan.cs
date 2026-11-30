using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Logging;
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
internal sealed partial class MainWindowViewModel : IPlanPanelHost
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
        private set => Set(ref planAwaitsApproval, value);
    }

    /// <summary>Called once from the constructor, before the window binds the overlay.</summary>
    private void InitializePlan()
    {
        OpenPlanCommand = new RelayCommand(TogglePlan, () => activeSession is not null);
        PropertyChanged += OnPlanActiveSessionChanged;
        composition.Todos.Changed += OnPlanTodosChanged;
    }

    private void DisposePlan()
    {
        composition.Todos.Changed -= OnPlanTodosChanged;
        planDisposed = true;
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

        var panel = new PlanPanelViewModel(composition.Todos, this, composition.StepReviews);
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
    /// Writes the hand-off message into the session's composer and sends it, or queues it while a turn runs. An unsent draft
    /// the user typed (text or attachments) is never overwritten or sent along: the panel reports that instead. A read-only view, a handing-over session and a
    /// composer that cannot send (compacting, gated) all report "unavailable" and leave nothing behind.
    /// </summary>
    PlanHandoff IPlanPanelHost.HandoffToAgent(string prompt)
    {
        if (activeSession is not { } session || session.IsReadOnlyView || session.IsHandingOver)
        {
            return PlanHandoff.Unavailable;
        }

        // Attachments count as unsent input too: the send would take them into the hand-off message.
        if (!string.IsNullOrWhiteSpace(session.Draft) || session.Composer.HasAttachments)
        {
            return PlanHandoff.BlockedByDraft;
        }

        session.Draft = prompt;
        if (session.IsRunning)
        {
            if (!session.QueueCommand.CanExecute(null))
            {
                session.Draft = string.Empty;
                return PlanHandoff.Unavailable;
            }

            session.QueueCommand.Execute(null);
            return PlanHandoff.Queued;
        }

        if (!session.SendCommand.CanExecute(null))
        {
            session.Draft = string.Empty;
            return PlanHandoff.Unavailable;
        }

        session.SendCommand.Execute(null);
        return PlanHandoff.Sent;
    }
}
