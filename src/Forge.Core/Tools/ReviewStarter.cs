using System.Collections.Concurrent;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Logging;

namespace Forge.Core.Tools;

/// <summary>How one attempt to start a step review ended.</summary>
public enum ReviewStartStatus
{
    /// <summary>The reviewer is reading in the background; its report arrives through the session's seam.</summary>
    Started,

    /// <summary>The step already has a review in flight (or the plan queue is running with nothing new to add).</summary>
    Busy,

    /// <summary>There was nothing left to judge: the change set came back empty, so no reviewer ran and no verdict changed. Not a failure.</summary>
    NothingToReview,

    /// <summary>The review could not be started at all; <see cref="ReviewStartResult.Reason"/> says why, in user-readable English.</summary>
    Refused,
}

/// <summary>
/// What <see cref="IReviewStarter.StartStepReviewAsync"/> answered. <see cref="AgentId"/> and <see cref="ChildSessionId"/> name
/// the running reviewer (a session the window can show, and the stop control's handle) and are set only when it started.
/// </summary>
public sealed record ReviewStartResult(
    ReviewStartStatus Status,
    string? AgentId = null,
    string? ChildSessionId = null,
    string? Reason = null,
    int QueuedCount = 0)
{
    /// <summary>A reviewer of that step is running in the background.</summary>
    public static ReviewStartResult Started(string agentId, string childSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(childSessionId);
        return new ReviewStartResult(ReviewStartStatus.Started, agentId, childSessionId);
    }

    /// <summary>The serial Review All queue accepted <paramref name="count"/> targets; the reviewers start in the background.</summary>
    public static ReviewStartResult Queued(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        return new ReviewStartResult(ReviewStartStatus.Started, QueuedCount: count);
    }

    /// <summary>Another review of this step or plan is still running.</summary>
    public static ReviewStartResult Busy { get; } = new(
        ReviewStartStatus.Busy,
        Reason: "This step or plan already has a review running: wait for its report before starting another one.");

    /// <summary>Nothing was left to judge: the window says so as a plain notice, not a failure.</summary>
    public static ReviewStartResult Empty { get; } = new(ReviewStartStatus.NothingToReview);

    /// <summary>The review could not be started; <paramref name="reason"/> is what the window shows.</summary>
    public static ReviewStartResult Refused(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new ReviewStartResult(ReviewStartStatus.Refused, Reason: reason);
    }

    /// <summary>True when a reviewer is reading; the other two answers never have an agent to show or stop.</summary>
    public bool IsStarted => Status == ReviewStartStatus.Started;
}

/// <summary>
/// Starting a review of one checklist step from outside an agent turn: what the review panel's "review this step" needs, and
/// what an automatic re-review after a fix runs. It runs the same <see cref="ReviewRunner"/> a model's Reviewer spawn runs, so the
/// package, the verdict, the findings and the ledger entry are the ones a review started by a model leaves behind; only the
/// caller differs - the verdict updates the plan/review state, a delivered fix package reaches the session, and a failure or
/// unstructured result still arrives as a background report.
/// </summary>
public interface IReviewStarter
{
    /// <summary>
    /// Starts one review of <paramref name="stepId"/>, reading the step's change set in <paramref name="workingDirectory"/> and
    /// handing it to the read-only Reviewer in the background. Returns as soon as the reviewer is started; its verdict lands in
    /// the plan/review state, and a changes-requested review with a live auto-fix budget delivers a fix package to the session.
    /// <para>Only the step's own record is read here: argument rules, the intent, the ledger's pending mark and the delta base
    /// are the runner's business, so a review started this way cannot disagree with one the model asked for.</para>
    /// </summary>
    /// <param name="sessionId">The session whose checklist the step belongs to; its report lands there.</param>
    /// <param name="workingDirectory">The session's worktree; together with <paramref name="sessionId"/> it keys the plan queue.</param>
    /// <param name="stepId">The checklist step to review.</param>
    /// <param name="ct">Cancels the start, never a reviewer already running.</param>
    Task<ReviewStartResult> StartStepReviewAsync(string sessionId, string workingDirectory, string stepId, CancellationToken ct);

    /// <summary>
    /// Starts a serial "Review All" queue over every reviewable done or in-progress step (and adopted commit) in
    /// <paramref name="sessionId"/> that is not already being reviewed, has no approving verdict, or still has unreviewed
    /// commits. Targets are reserved synchronously and run one after another behind any review already in flight; returns
    /// <see cref="ReviewStartResult.Queued"/>, <see cref="ReviewStartResult.Busy"/> when nothing new was accepted and the plan
    /// is already running, or <see cref="ReviewStartResult.Empty"/> when every target is already reviewed.
    /// </summary>
    Task<ReviewStartResult> StartReviewAllAsync(string sessionId, string workingDirectory, CancellationToken ct) =>
        Task.FromResult(ReviewStartResult.Empty);
}

/// <summary>
/// The host's <see cref="IReviewStarter"/>: the runner plus the one thing a review started by a person has that a tool call
/// has not - no turn around it. Every entry point reserves the step's pending mark synchronously and serializes through the
/// runner's per-plan gate; the Review All queue keeps its own targets and advances one at a time until drained.
/// <para>The context is synthetic: depth 0 (so the Reviewer sits at depth 1 like any spawn), no agent id and no progress sink,
/// because no agent asked. The reviewer's events therefore have no turn channel: the scheduler routes a background child to the
/// session seam (<c>AgentHostOptions.SessionEvents</c>) when the host has one, which is what the window watches, and the sink
/// handed over below is only the fallback nobody reaches on such a host.</para>
/// <para>A step with a pending mark can never be started twice: TryReserveReviewPending is the per-step claim shared by the
/// button, Review All, automatic re-review and the model's Reviewer spawn.</para>
/// </summary>
public sealed class ReviewStarter : IReviewStarter
{
    private readonly ReviewRunner runner;
    private readonly SubAgentScheduler scheduler;
    private readonly ConcurrentDictionary<string, ReviewQueueState> queues;

    /// <param name="runner">The one review pipeline a model's Reviewer spawn uses too.</param>
    /// <param name="scheduler">Names the agent a review's report is filed under (its own session's, or the root's).</param>
    public ReviewStarter(ReviewRunner runner, SubAgentScheduler scheduler)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(scheduler);
        this.runner = runner;
        this.scheduler = scheduler;
        queues = new ConcurrentDictionary<string, ReviewQueueState>(PathComparer);
    }

    /// <summary>
    /// Queues one review behind the plan's current review without waiting for it, so an automatic re-review is never dropped
    /// because another review (a button press, Review All or a model Reviewer) is still reading. The runner's per-plan gate
    /// serializes it with the review in flight; blank arguments are refused, and a queued review that cannot start logs its
    /// refusal. Returns true when the review was queued.
    /// </summary>
    public bool EnqueueStepReview(string sessionId, string workingDirectory, string stepId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(workingDirectory) || string.IsNullOrWhiteSpace(stepId))
        {
            return false;
        }

        string? pendingToken = null;
        if (runner.Ledger is { } ledger)
        {
            pendingToken = Guid.NewGuid().ToString("n");
            if (!ledger.TryReserveReviewPending(sessionId, stepId, pendingToken))
            {
                return false;
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await StartStepReviewCoreAsync(
                        sessionId,
                        workingDirectory,
                        stepId,
                        onAfterRelease: null,
                        pendingToken,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                if (result.Status == ReviewStartStatus.Refused)
                {
                    ForgeLog.Warn("review", $"queued review of step '{stepId}' was refused: {result.Reason}");
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (pendingToken is not null)
                {
                    runner.Ledger?.ClearReviewPending(sessionId, stepId, pendingToken);
                }

                ForgeLog.Warn("review", $"queued review of step '{stepId}' failed: {exception.Message}");
            }
        });
        return true;
    }

    /// <summary>
    /// See <see cref="IReviewStarter.StartStepReviewAsync"/>. A blank session, directory or step is refused before anything is
    /// read, exactly as the tool refuses an argument it cannot honour. The step's pending mark is reserved synchronously so a
    /// concurrent Review All skips it, and the run queues behind any review already holding the plan gate.
    /// </summary>
    public Task<ReviewStartResult> StartStepReviewAsync(
        string sessionId,
        string workingDirectory,
        string stepId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId)
            || string.IsNullOrWhiteSpace(workingDirectory)
            || string.IsNullOrWhiteSpace(stepId))
        {
            return StartStepReviewCoreAsync(sessionId, workingDirectory, stepId, onAfterRelease: null, pendingToken: null, ct);
        }

        string? pendingToken = null;
        if (runner.Ledger is { } ledger)
        {
            pendingToken = Guid.NewGuid().ToString("n");
            if (!ledger.TryReserveReviewPending(sessionId, stepId, pendingToken))
            {
                return Task.FromResult(ReviewStartResult.Busy);
            }
        }

        return StartReservedStepReviewAsync(sessionId, workingDirectory, stepId, pendingToken, ct);
    }

    private async Task<ReviewStartResult> StartReservedStepReviewAsync(
        string sessionId,
        string workingDirectory,
        string stepId,
        string? pendingToken,
        CancellationToken ct)
    {
        try
        {
            return await StartStepReviewCoreAsync(
                    sessionId,
                    workingDirectory,
                    stepId,
                    onAfterRelease: null,
                    pendingToken,
                    ct)
                .ConfigureAwait(false);
        }
        catch
        {
            if (pendingToken is not null)
            {
                runner.Ledger?.ClearReviewPending(sessionId, stepId, pendingToken);
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async Task<ReviewStartResult> StartReviewAllAsync(
        string sessionId,
        string workingDirectory,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return ReviewStartResult.Refused("The review names no session, so its steps cannot be found.");
        }

        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return ReviewStartResult.Refused("The session has no working directory, so there is nothing to review.");
        }

        if (runner.Todos is not { } todos)
        {
            return ReviewStartResult.Refused("This session has no checklist, so there are no steps to review.");
        }

        var ledger = runner.Ledger;
        if (ledger is not null)
        {
            await ledger.EnsureLoadedAsync(sessionId, ct).ConfigureAwait(false);
        }

        var items = await todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        IReadOnlyList<TodoGroup> groups = todos is ITodoGroupStore groupStore
            ? await groupStore.ListGroupsAsync(sessionId, ct).ConfigureAwait(false)
            : [];
        var groupOrder = groups
            .OrderBy(static group => group.Order)
            .ThenBy(static group => group.Id, StringComparer.Ordinal)
            .Select(static (group, index) => (group.Id, Index: index))
            .ToDictionary(static entry => entry.Id, static entry => entry.Index, StringComparer.Ordinal);
        var ordered = items
            .OrderBy(item => item.GroupId is { Length: > 0 } gid && groupOrder.TryGetValue(gid, out var index) ? index : int.MaxValue)
            .ThenBy(static item => item.Order)
            .ThenBy(static item => item.Id, StringComparer.Ordinal);

        var candidates = new List<TodoItem>();
        foreach (var step in ordered)
        {
            if (step.Status is not (TodoStatus.Done or TodoStatus.InProgress) || !step.HasReviewableChange)
            {
                continue;
            }

            if (IsStepReviewNeeded(sessionId, step))
            {
                candidates.Add(step);
            }
        }

        if (runner.AdoptedCommits is { } adoptedCommits)
        {
            var adopted = await adoptedCommits.ListAsync(sessionId, workingDirectory, ct).ConfigureAwait(false);
            foreach (var commit in adopted)
            {
                var item = AdoptedCommitItem.Create(sessionId, commit);
                if (IsStepReviewNeeded(sessionId, item))
                {
                    candidates.Add(item);
                }
            }
        }

        var queueState = queues.GetOrAdd(QueueKey(sessionId, workingDirectory), static _ => new ReviewQueueState());
        var accepted = new List<QueueTarget>();
        try
        {
            foreach (var candidate in candidates)
            {
                string? pendingToken = null;
                if (ledger is not null)
                {
                    pendingToken = Guid.NewGuid().ToString("n");
                    if (!ledger.TryReserveReviewPending(sessionId, candidate.Id, pendingToken))
                    {
                        continue;
                    }
                }

                accepted.Add(new QueueTarget(candidate.Id, pendingToken));
            }

            bool start;
            int queued;
            lock (queueState)
            {
                if (accepted.Count == 0)
                {
                    return queueState.Active || HasPendingReview(sessionId) ? ReviewStartResult.Busy : ReviewStartResult.Empty;
                }

                var enqueued = 0;
                foreach (var target in accepted)
                {
                    if (!queueState.InQueue.Add(target.StepId))
                    {
                        ClearPending(sessionId, target);
                        continue;
                    }

                    queueState.Remaining.Enqueue(target);
                    enqueued++;
                }

                if (enqueued == 0)
                {
                    return queueState.Active || HasPendingReview(sessionId) ? ReviewStartResult.Busy : ReviewStartResult.Empty;
                }

                queued = enqueued;
                start = !queueState.Active;
                queueState.Active = true;
            }

            if (start)
            {
                _ = Task.Run(() => RunReviewQueueAsync(sessionId, workingDirectory, queueState), CancellationToken.None);
            }

            return ReviewStartResult.Queued(queued);
        }
        catch
        {
            foreach (var target in accepted)
            {
                ClearPending(sessionId, target);
            }

            throw;
        }
    }

    /// <summary>Whether any review of this session is in flight, including one that did not come from the Review All queue.</summary>
    private bool HasPendingReview(string sessionId) =>
        runner.Ledger?.ReviewingStepIds(sessionId).Count > 0;

    private bool IsStepReviewNeeded(string sessionId, TodoItem step)
    {
        if (runner.Ledger is not { } ledger)
        {
            return true;
        }

        var record = ledger.Find(sessionId, step.Id);
        if (record is null || record.Verdict != ReviewVerdict.Approve)
        {
            return true;
        }

        return ledger.UnreviewedShas(sessionId, step).Count > 0;
    }

    private async Task RunReviewQueueAsync(
        string sessionId,
        string workingDirectory,
        ReviewQueueState queueState)
    {
        try
        {
            while (true)
            {
                QueueTarget target;
                lock (queueState)
                {
                    if (queueState.Remaining.Count == 0)
                    {
                        queueState.Active = false;
                        queueState.InQueue.Clear();
                        return;
                    }

                    target = queueState.Remaining.Dequeue();
                }

                ReviewStartResult result;
                try
                {
                    result = await StartStepReviewCoreAsync(
                            sessionId,
                            workingDirectory,
                            target.StepId,
                            onAfterRelease: () => ContinueReviewQueue(sessionId, workingDirectory, queueState, target.StepId),
                            pendingToken: target.PendingToken,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ClearPending(sessionId, target);
                    ForgeLog.Warn("review", $"Review All: step '{target.StepId}' failed to start: {exception.Message}");
                    continue;
                }

                if (result.Status == ReviewStartStatus.Started)
                {
                    // The remaining targets advance from the review's OnEnded callback.
                    return;
                }

                ClearPending(sessionId, target);
                if (result.Status == ReviewStartStatus.Refused)
                {
                    ForgeLog.Warn("review", $"Review All: step '{target.StepId}' was refused: {result.Reason}");
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ClearQueue(sessionId, queueState);
            ForgeLog.Warn("review", $"Review All queue failed: {exception.Message}");
        }
    }

    private void ContinueReviewQueue(
        string sessionId,
        string workingDirectory,
        ReviewQueueState queueState,
        string completedStepId)
    {
        bool more;
        lock (queueState)
        {
            queueState.InQueue.Remove(completedStepId);
            more = queueState.Remaining.Count > 0;
        }

        if (!more)
        {
            ClearQueue(sessionId, queueState);
            return;
        }

        _ = Task.Run(() => RunReviewQueueAsync(sessionId, workingDirectory, queueState), CancellationToken.None);
    }

    private void ClearQueue(string sessionId, ReviewQueueState queueState)
    {
        QueueTarget[] remaining;
        lock (queueState)
        {
            remaining = [.. queueState.Remaining];
            queueState.Remaining.Clear();
            queueState.InQueue.Clear();
            queueState.Active = false;
        }

        foreach (var target in remaining)
        {
            ClearPending(sessionId, target);
        }
    }

    private void ClearPending(string sessionId, QueueTarget target)
    {
        if (target.PendingToken is not null)
        {
            runner.Ledger?.ClearReviewPending(sessionId, target.StepId, target.PendingToken);
        }
    }

    private async Task<ReviewStartResult> StartStepReviewCoreAsync(
        string sessionId,
        string workingDirectory,
        string stepId,
        Action? onAfterRelease,
        string? pendingToken,
        CancellationToken ct)
    {
        ReviewStartResult Refuse(string reason)
        {
            if (pendingToken is not null)
            {
                runner.Ledger?.ClearReviewPending(sessionId, stepId, pendingToken);
            }

            return ReviewStartResult.Refused(reason);
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Refuse("The review names no session, so its step cannot be found.");
        }

        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Refuse("The session has no working directory, so there is nothing to review.");
        }

        if (string.IsNullOrWhiteSpace(stepId))
        {
            return Refuse("The review names no checklist step.");
        }

        if (!runner.HasChecklist)
        {
            return Refuse("This session has no checklist, so there is no step to review.");
        }

        var step = await runner.FindStepAsync(sessionId, stepId, workingDirectory, ct).ConfigureAwait(false);
        if (step is null)
        {
            return Refuse(
                $"No checklist step '{stepId}' in this session: a step review needs the id of one of this session's steps.");
        }

        var startedGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ReviewRunResult result;
        try
        {
            // The runner closes the plan gate on every path it can leave by - a review that never started releases it before
            // this await returns, one that did releases it when its report is shaped - so nothing here has to guard the count.
            result = await runner.RunAsync(
                new ReviewRunRequest
                {
                    Brief = ReviewRunner.StepBrief(step, focus: null),
                    ChangeSet = ReviewRunner.StepChangeSetRequest(step, workingDirectory, sessionId),
                    Step = step,
                    Context = new ToolContext(sessionId, workingDirectory, AgentDepth: 0),
                    ParentAgentId = scheduler.RootAgentId,
                    Sink = UnobservedSink.Instance,
                    DeliverFix = true,
                    PendingToken = pendingToken,
                    OnEnded = () =>
                    {
                        if (onAfterRelease is not null)
                        {
                            _ = ContinueAfterStartAsync(startedGate.Task, onAfterRelease);
                        }
                    },
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            startedGate.TrySetResult(false);
            throw;
        }

        var started = result.Status == ReviewRunStatus.Started
            && !string.IsNullOrEmpty(result.AgentId)
            && !string.IsNullOrEmpty(result.ChildSessionId);
        startedGate.TrySetResult(started);

        if (started)
        {
            return ReviewStartResult.Started(result.AgentId!, result.ChildSessionId!);
        }

        if (result.Status == ReviewRunStatus.NothingToReview)
        {
            return ReviewStartResult.Empty;
        }

        // A start that produced no agent is a refusal: nothing is running, so there is nothing to show or wait for.
        return ReviewStartResult.Refused(
            result.Text.Length > 0 ? result.Text : "The reviewer was started without an agent to name, so it cannot be shown or stopped.");
    }

    private static async Task ContinueAfterStartAsync(Task<bool> startedTask, Action onAfterRelease)
    {
        try
        {
            if (await startedTask.ConfigureAwait(false))
            {
                onAfterRelease();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("review", $"queued review continuation failed: {exception.Message}");
        }
    }

    /// <summary>One review's queue identity: a session's plan in a worktree, ignoring trailing separators and Windows case.</summary>
    private static string QueueKey(string sessionId, string workingDirectory) =>
        sessionId + "\u001f" + Path.TrimEndingDirectorySeparator(workingDirectory.Trim());

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record QueueTarget(string StepId, string? PendingToken);

    /// <summary>
    /// The sink of a run nobody opened a turn for. A background child's events belong to its session - the scheduler hands them
    /// to <c>AgentHostOptions.SessionEvents</c> first, and a host with that seam never reaches this class. Without one there is
    /// no observer to hand an event to at all, which is what this instance stands for: the start path requires a sink
    /// (<c>SubAgentScheduler.PrepareAsync</c> asserts it), and dropping an unobserved event is exactly the truth of a host with
    /// no session seam. Nothing a review is owed travels this way: its verdict, findings, ledger entry and receipt are the
    /// report hook's, which needs no sink.
    /// </summary>
    private sealed class ReviewQueueState
    {
        public Queue<QueueTarget> Remaining { get; } = new();

        public HashSet<string> InQueue { get; } = new(StringComparer.Ordinal);

        public bool Active { get; set; }
    }

    private sealed class UnobservedSink : IAgentEventSink
    {
        public static UnobservedSink Instance { get; } = new();

        public void Emit(AgentEvent value)
        {
        }
    }
}
