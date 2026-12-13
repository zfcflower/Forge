using System.Collections.Concurrent;
using Forge.Abstractions;
using Forge.Core.Agents;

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

    /// <param name="runner">The one review pipeline a model's Reviewer spawn uses too.</param>
    /// <param name="scheduler">Names the agent a review's report is filed under (its own session's, or the root's).</param>
    public ReviewStarter(ReviewRunner runner, SubAgentScheduler scheduler)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(scheduler);
        this.runner = runner;
        this.scheduler = scheduler;
        running = new ConcurrentDictionary<string, int>(PathComparer);
    }

    /// <summary>
    /// See <see cref="IReviewStarter.StartStepReviewAsync"/>. A blank session, directory or step is refused before anything is
    /// read, exactly as the tool refuses an argument it cannot honour.
    /// </summary>
    public async Task<ReviewStartResult> StartStepReviewAsync(
        string sessionId,
        string workingDirectory,
        string stepId,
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

        // The runner closes the slot on every path it can leave by - a review that never started releases it before this await
        // returns, one that did releases it when its report is shaped - so nothing here has to guard the count itself.
        var result = await runner.RunAsync(
            new ReviewRunRequest
            {
                Brief = ReviewRunner.StepBrief(step, focus: null),
                ChangeSet = new ReviewChangeSetRequest
                {
                    WorkingDirectory = workingDirectory,
                    SessionId = sessionId,
                    Commit = step.CommitId,
                },
                Step = step,
                // A step review is the one the gate reads, so its verdict is bound to the content it was shown. Nothing narrows
                // it here (no paths), so the fingerprint always covers the change set the reviewer got.
                BindToTree = true,
                Context = new ToolContext(sessionId, workingDirectory, AgentDepth: 0),
                ParentAgentId = ParentAgentOf(sessionId),
                Sink = UnobservedSink.Instance,
                OnEnded = () => Release(key),
            },
            ct).ConfigureAwait(false);

        if (result.Status == ReviewRunStatus.Started
            && !string.IsNullOrEmpty(result.AgentId)
            && !string.IsNullOrEmpty(result.ChildSessionId))
        {
            return ReviewStartResult.Started(result.AgentId, result.ChildSessionId);
        }

        if (result.Status == ReviewRunStatus.NothingToReview)
        {
            return ReviewStartResult.Empty;
        }

        // A start that produced no agent is a refusal: nothing is running, so there is nothing to show or wait for.
        return ReviewStartResult.Refused(
            result.Text.Length > 0 ? result.Text : "The reviewer was started without an agent to name, so it cannot be shown or stopped.");
    }

    /// <summary>
    /// The agent a review's report is filed under: the id of the user-driven session when this host holds it as one, otherwise
    /// the tree's root. Nothing else keys anything on it - the receipt goes to the session id the run was asked for - but a
    /// report whose parent is unknown to the host would be stored instead of reaching that session's tab.
    /// </summary>
    private string ParentAgentOf(string sessionId) =>
        scheduler.TryGetUserSession(sessionId, out var session) ? session.Id : scheduler.RootAgentId;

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
    private sealed class UnobservedSink : IAgentEventSink
    {
        public static UnobservedSink Instance { get; } = new();

        public void Emit(AgentEvent value)
        {
        }
    }
}
