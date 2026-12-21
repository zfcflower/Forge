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

    /// <summary>A review started from the same working directory is still running, so this one was not started.</summary>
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
    string? Reason = null)
{
    /// <summary>A reviewer of that step is running in the background.</summary>
    public static ReviewStartResult Started(string agentId, string childSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(childSessionId);
        return new ReviewStartResult(ReviewStartStatus.Started, agentId, childSessionId);
    }

    /// <summary>Another review started from the same working directory has not reported yet.</summary>
    public static ReviewStartResult Busy { get; } = new(
        ReviewStartStatus.Busy,
        Reason: "A review in this working directory is still running: wait for its report before starting another one.");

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
/// caller differs - and the report lands in the session as a reply message instead of in a tool result.
/// </summary>
public interface IReviewStarter
{
    /// <summary>
    /// Starts one review of <paramref name="stepId"/>, reading the step's change set in <paramref name="workingDirectory"/> and
    /// handing it to the read-only Reviewer in the background. Returns as soon as the reviewer is started; its report arrives
    /// later through the session it was asked for.
    /// <para>Only the step's own record is read here: argument rules, the intent, the ledger's pending mark and the delta base
    /// are the runner's business, so a review started this way cannot disagree with one the model asked for.</para>
    /// </summary>
    /// <param name="sessionId">The session whose checklist the step belongs to; its report lands there.</param>
    /// <param name="workingDirectory">The session's worktree, which is also the "one review at a time" key.</param>
    /// <param name="stepId">The checklist step to review.</param>
    /// <param name="ct">Cancels the start, never a reviewer already running.</param>
    Task<ReviewStartResult> StartStepReviewAsync(string sessionId, string workingDirectory, string stepId, CancellationToken ct);

    /// <summary>
    /// Starts a serial "Review All" queue over every completed step in <paramref name="sessionId"/> that has no approving
    /// verdict or still has unreviewed commits. Returns the result of the first queued step (or <see cref="ReviewStartResult.Empty"/>
    /// when every completed step is already approved at its latest commit).
    /// </summary>
    Task<ReviewStartResult> StartReviewAllAsync(string sessionId, string workingDirectory, CancellationToken ct) =>
        Task.FromResult(ReviewStartResult.Empty);
}

/// <summary>
/// The host's <see cref="IReviewStarter"/>: the runner plus the one thing a review started by a person has that a tool call has
/// not - no turn around it. Two consequences live here.
/// <para>The context is synthetic: depth 0 (so the Reviewer sits at depth 1 like any spawn), no agent id and no progress sink,
/// because no agent asked. The reviewer's events therefore have no turn channel: the scheduler routes a background child to the
/// session seam (<c>AgentHostOptions.SessionEvents</c>) when the host has one, which is what the window watches, and the sink
/// handed over below is only the fallback nobody reaches on such a host.</para>
/// <para>"One at a time" is counted per working directory, in memory, and only for reviews started here: a model's Reviewer
/// has its own pending mark and gate, and a model asking twice is the gate's business, not this count's. The count is released
/// by the runner the moment a review is over (its report shaped, or it never started), so a review that ends never blocks the
/// next one - and a process that dies loses the count with the reviews it stood for.</para>
/// </summary>
public sealed class ReviewStarter : IReviewStarter
{
    private readonly ReviewRunner runner;
    private readonly SubAgentScheduler scheduler;
    private readonly ConcurrentDictionary<string, int> running;
    private readonly ConcurrentDictionary<string, ReviewQueueState> queues;

    /// <param name="runner">The one review pipeline a model's Reviewer spawn uses too.</param>
    /// <param name="scheduler">Names the agent a review's report is filed under (its own session's, or the root's).</param>
    public ReviewStarter(ReviewRunner runner, SubAgentScheduler scheduler)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(scheduler);
        this.runner = runner;
        this.scheduler = scheduler;
        running = new ConcurrentDictionary<string, int>(PathComparer);
        queues = new ConcurrentDictionary<string, ReviewQueueState>(PathComparer);
    }

    /// <summary>
    /// See <see cref="IReviewStarter.StartStepReviewAsync"/>. A blank session, directory or step is refused before anything is
    /// read, exactly as the tool refuses an argument it cannot honour.
    /// </summary>
    public Task<ReviewStartResult> StartStepReviewAsync(
        string sessionId,
        string workingDirectory,
        string stepId,
        CancellationToken ct) =>
        StartStepReviewCoreAsync(sessionId, workingDirectory, stepId, onAfterRelease: null, ct);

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

        if (runner.Ledger is { } ledger)
        {
            await ledger.EnsureLoadedAsync(sessionId, ct).ConfigureAwait(false);
        }

        var items = await todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        var stepIds = new List<string>();
        for (var index = 0; index < items.Count; index++)
        {
            var step = items[index];
            if (step.Status != TodoStatus.Done || string.IsNullOrEmpty(step.GroupId))
            {
                continue;
            }

            if (IsStepReviewNeeded(sessionId, step))
            {
                stepIds.Add(step.Id);
            }
        }

        if (stepIds.Count == 0)
        {
            return ReviewStartResult.Empty;
        }

        var key = Key(workingDirectory);
        var queueState = queues.GetOrAdd(key, static _ => new ReviewQueueState());
        lock (queueState)
        {
            if (queueState.Active || running.ContainsKey(key))
            {
                return ReviewStartResult.Busy;
            }

            queueState.Active = true;
            queueState.Remaining.Clear();
            for (var index = 0; index < stepIds.Count; index++)
            {
                queueState.Remaining.Enqueue(stepIds[index]);
            }
        }

        return await DrainReviewQueueAsync(sessionId, workingDirectory, queueState, ct).ConfigureAwait(false);
    }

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

    private async Task<ReviewStartResult> DrainReviewQueueAsync(
        string sessionId,
        string workingDirectory,
        ReviewQueueState queueState,
        CancellationToken ct)
    {
        try
        {
            while (true)
            {
                string nextStepId;
                bool hasMore;
                lock (queueState)
                {
                    if (queueState.Remaining.Count == 0)
                    {
                        queueState.Active = false;
                        return ReviewStartResult.Empty;
                    }

                    nextStepId = queueState.Remaining.Dequeue();
                    hasMore = queueState.Remaining.Count > 0;
                }

                var result = await StartStepReviewCoreAsync(
                        sessionId,
                        workingDirectory,
                        nextStepId,
                        onAfterRelease: () =>
                        {
                            if (hasMore)
                            {
                                ScheduleNextInQueue(sessionId, workingDirectory, queueState);
                            }
                            else
                            {
                                ClearQueue(queueState);
                            }
                        },
                        ct)
                    .ConfigureAwait(false);

                if (result.Status == ReviewStartStatus.NothingToReview)
                {
                    continue;
                }

                if (result.Status != ReviewStartStatus.Started)
                {
                    ClearQueue(queueState);
                }

                return result;
            }
        }
        catch (Exception)
        {
            ClearQueue(queueState);
            throw;
        }
    }

    private void ScheduleNextInQueue(string sessionId, string workingDirectory, ReviewQueueState queueState)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await DrainReviewQueueAsync(sessionId, workingDirectory, queueState, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ClearQueue(queueState);
                ForgeLog.Warn("review", $"Review All queue continuation failed: {exception.Message}");
            }
        });
    }

    private static void ClearQueue(ReviewQueueState queueState)
    {
        lock (queueState)
        {
            queueState.Remaining.Clear();
            queueState.Active = false;
        }
    }

    private async Task<ReviewStartResult> StartStepReviewCoreAsync(
        string sessionId,
        string workingDirectory,
        string stepId,
        Action? onAfterRelease,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return ReviewStartResult.Refused("The review names no session, so its step cannot be found.");
        }

        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return ReviewStartResult.Refused("The session has no working directory, so there is nothing to review.");
        }

        if (string.IsNullOrWhiteSpace(stepId))
        {
            return ReviewStartResult.Refused("The review names no checklist step.");
        }

        if (!runner.HasChecklist)
        {
            return ReviewStartResult.Refused("This session has no checklist, so there is no step to review.");
        }

        var step = await runner.FindStepAsync(sessionId, stepId, ct).ConfigureAwait(false);
        if (step is null)
        {
            return ReviewStartResult.Refused(
                $"No checklist step '{stepId}' in this session: a step review needs the id of one of this session's steps.");
        }

        var key = Key(workingDirectory);
        if (!TryBegin(key))
        {
            return ReviewStartResult.Busy;
        }

        var stepCommits = step.AllCommitIds();
        var startedGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ReviewRunResult result;
        try
        {
            // The runner closes the slot on every path it can leave by - a review that never started releases it before this await
            // returns, one that did releases it when its report is shaped - so nothing here has to guard the count itself.
            result = await runner.RunAsync(
                new ReviewRunRequest
                {
                    Brief = ReviewRunner.StepBrief(step, focus: null),
                    ChangeSet = new ReviewChangeSetRequest
                    {
                        WorkingDirectory = workingDirectory,
                        SessionId = sessionId,
                        Commit = stepCommits.Count == 1 ? stepCommits[0] : null,
                        Commits = stepCommits,
                    },
                    Step = step,
                    // A step review is the one the gate reads, so its verdict is bound to the content it was shown. Nothing narrows
                    // it here (no paths), so the fingerprint always covers the change set the reviewer got.
                    BindToTree = true,
                    Context = new ToolContext(sessionId, workingDirectory, AgentDepth: 0),
                    ParentAgentId = scheduler.RootAgentId,
                    Sink = UnobservedSink.Instance,
                    OnEnded = () =>
                    {
                        Release(key);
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

    /// <summary>
    /// Takes the directory's one slot, or answers false when a review started from it is still running. Kept as a count rather
    /// than a set because the question - and the answer the window shows - is "how many of this directory's reviews are in
    /// flight", which one review at a time pins to 0 or 1.
    /// </summary>
    private bool TryBegin(string key) => running.TryAdd(key, 1);

    /// <summary>Frees the slot; a key that is already gone is not an error, because the runner - not the caller - closes it.</summary>
    private void Release(string key) => running.TryRemove(key, out _);

    /// <summary>
    /// Paths come from the session the window is showing, so this only has to survive a trailing separator and, on Windows, a
    /// difference in case: a review is one per worktree, not one per spelling of its path.
    /// </summary>
    private static string Key(string workingDirectory) =>
        Path.TrimEndingDirectorySeparator(workingDirectory.Trim());

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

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
        public Queue<string> Remaining { get; } = new();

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
