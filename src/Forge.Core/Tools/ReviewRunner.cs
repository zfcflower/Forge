using System.Globalization;
using System.Collections.Concurrent;
using System.Text;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Core.Agents;

namespace Forge.Core.Tools;

/// <summary>How one review run ended, as both of its callers read it.</summary>
public enum ReviewRunStatus
{
    /// <summary>A reviewer is reading the change set and its report will arrive later through the session's seam.</summary>
    Started,

    /// <summary>There was nothing to review, so no reviewer was started; this is an ordinary answer, not a failure.</summary>
    NothingToReview,

    /// <summary>The change set could not be read or the reviewer could not be started; <see cref="ReviewRunResult.Text"/> says why.</summary>
    Failed,
}

/// <summary>
/// What one <see cref="ReviewRunner.RunAsync"/> answered. <see cref="Text"/> is what the caller shows when no reviewer is
/// running (why the review is over, or why it never started); when it <em>is</em> running, the ids name it and the caller words
/// its own "it is running" line - the tool's line speaks to a model.
/// </summary>
public sealed record ReviewRunResult(
    ReviewRunStatus Status,
    string Text,
    ReviewChangeSet? ChangeSet = null,
    string? AgentId = null,
    string? ChildSessionId = null,
    bool Resumed = false,
    bool Restored = false);

/// <summary>
/// One review a caller has already settled: what it is about, which change set to read, whose report it is and where the
/// reviewer's events go. The runner adds what its callers must not each decide (the delta base, the ledger's pending mark),
/// so every review entry point reads one pipeline.
/// </summary>
public sealed record ReviewRunRequest
{
    /// <summary>What the reviewer is told before it reads anything.</summary>
    public required ReviewBrief Brief { get; init; }

    /// <summary>The change set to read; the runner may rebase it on the last review of the same step (delta re-review).</summary>
    public required ReviewChangeSetRequest ChangeSet { get; init; }

    /// <summary>The checklist step this review answers, or null for a review of the branch; only a step review has a ledger entry.</summary>
    public TodoItem? Step { get; init; }

    /// <summary>The session asking for the review: the ledger key of a step review, and the session its report lands in.</summary>
    public required ToolContext Context { get; init; }

    /// <summary>The agent the reviewer is spawned under, which is what its report names as the parent.</summary>
    public required string ParentAgentId { get; init; }

    /// <summary>Fallback destination of the reviewer's events; the host's session seam takes them first when it has one.</summary>
    public required IAgentEventSink Sink { get; init; }

    /// <summary>
    /// The model and thinking step this one review runs on, when its caller names one (a <c>spawn_agent</c> override). Null
    /// keeps the Reviewer kind's definition, which the scheduler resolves from the host's current definitions - so a settings
    /// change reaches the next review without a rebuild. Auto-reuse only matches an earlier reviewer running on the exact
    /// same effective settings.
    /// </summary>
    public ModelSettings? Model { get; init; }

    /// <summary>Finished Reviewer agent id to resume explicitly across the review pipeline (optional).</summary>
    public string? ResumeId { get; init; }

    /// <summary>Whether this spawn may auto-reuse an idle matching Reviewer within the reuse window (false by default: a fresh review is a new reviewer).</summary>
    public bool AllowAutoReuse { get; init; }
}

/// <summary>
/// One review from change set to verdict, beyond what its caller settles: renders the package, starts the read-only
/// <c>Reviewer</c> in the background, and when the report arrives parses it, stores the findings, records the ledger entry and
/// the conclusion, and hands the parent a shaped report. It is the one pipeline behind <c>spawn_agent</c>'s Reviewer kind.
/// <para>A review started from a tool call belongs to the session's background, not to the turn: nothing here is linked to the
/// caller's token once the reviewer is read, and the report arrives through
/// <see cref="SubAgentScheduler.BackgroundReports"/> whenever the reviewer ends. After a delivered automatic fix round the
/// host starts the next review itself when the worker marks the step done; the report's next step says so.</para>
/// </summary>
public sealed class ReviewRunner
{
    internal const string ReviewerKind = "Reviewer";

    /// <summary>
    /// The refusal a tool answers when the reviewer itself asks for another review: nesting would spend tokens reviewing
    /// reviews until the depth limit ends it. Both ways a model starts a review answer with this one sentence.
    /// </summary>
    public const string NestedReviewRefusal =
        "A review cannot ask for another review: the Reviewer is read-only and reports findings to the agent that asked. Report what you found instead.";

    private const string ResultSeparator = "\n\n---\n\n";

    // One review per plan/session at a time (the ThinkRail plan review chain): a second review of another step waits for the
    // running one, while the pending-step reservation refuses a duplicate review of the same step immediately. Reviewer
    // runs still go through the scheduler's own parallel-agent slot pool once started.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> planGates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly SubAgentScheduler scheduler;
    private readonly IReviewChangeSetSource changeSets;
    private readonly ITodoStore? todos;
    private readonly IReviewConclusionStore? conclusions;
    private readonly StepReviewLedger? ledger;
    private readonly Func<ReviewFixPolicy>? fixPolicy;
    private readonly IReviewFindingWriter? findingWriter;
    private readonly IReviewGuideWriter? guideWriter;
    private readonly Action<ReviewCompletion>? reviewCompleted;
    private readonly IReviewFindings? openFindings;
    private readonly IAdoptedCommitSource? adoptedCommits;
    private readonly IReviewWorkspaceLock workspaceLock;
    private readonly ConcurrentDictionary<string, PendingReviewDelivery> pendingDeliveries = new(StringComparer.Ordinal);

    /// <param name="scheduler">Runs the read-only Reviewer sub-agent.</param>
    /// <param name="changeSets">The git side of the review (Core has no git).</param>
    /// <param name="todos">The checklist, when the host has one; a step review needs it.</param>
    /// <param name="conclusions">Where each finished review is recorded; null records nothing.</param>
    /// <param name="ledger">Where a step review's verdict is recorded, and where its last one is read from for a delta re-review; null = nothing is recorded or read.</param>
    /// <param name="fixPolicy">The auto-fix loop settings, read on every result; null = <see cref="ReviewFixPolicy.Default"/> (auto-fix off, three-round cap).</param>
    /// <param name="findingWriter">Where the reviewer's structured findings are stored as review comments of the session; null stores none, which leaves the report and the verdict exactly as they were before findings were stored.</param>
    /// <param name="guideWriter">Where the reviewer's summary and suggested reading order are stored for the next person who opens this review; null stores no guide, which leaves the report and the verdict unchanged.</param>
    /// <param name="openFindings">Reads the step's still-open reviewer findings, so an approving report that leaves earlier findings open is reported as not settled and does not record the approval; null treats every approval as settled.</param>
    /// <param name="workspaceLock">The workspace-scoped review writer lock shared with the app's review panel; null creates a private one.</param>
    public ReviewRunner(
        SubAgentScheduler scheduler,
        IReviewChangeSetSource changeSets,
        ITodoStore? todos = null,
        IReviewConclusionStore? conclusions = null,
        StepReviewLedger? ledger = null,
        Func<ReviewFixPolicy>? fixPolicy = null,
        IReviewFindingWriter? findingWriter = null,
        IReviewGuideWriter? guideWriter = null,
        Action<ReviewCompletion>? reviewCompleted = null,
        IReviewFindings? openFindings = null,
        IAdoptedCommitSource? adoptedCommits = null,
        IReviewWorkspaceLock? workspaceLock = null)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(changeSets);
        this.scheduler = scheduler;
        this.changeSets = changeSets;
        this.todos = todos;
        this.conclusions = conclusions;
        this.ledger = ledger;
        this.fixPolicy = fixPolicy;
        this.findingWriter = findingWriter;
        this.guideWriter = guideWriter;
        this.reviewCompleted = reviewCompleted;
        this.openFindings = openFindings;
        this.adoptedCommits = adoptedCommits;
        this.workspaceLock = workspaceLock ?? new ReviewWorkspaceLock();
        this.scheduler.ReportAccepted = OnReportAcceptedAsync;
        this.scheduler.ReportDeliveryFailed = OnReportDeliveryFailedAsync;
    }

    /// <summary>Whether a finished step review's findings are stored as review comments at all (the tool's start line says so).</summary>
    public bool RecordsFindings => findingWriter is not null;

    /// <summary>
    /// The request a review of an explicit scope runs with: no checklist step, so no step ledger entry - the scope is the
    /// range the caller named (branch, uncommitted tree, one commit, a commit range, or a step's commits), so a scope review
    /// and a step review read one change set through one construction path.
    /// </summary>
    /// <param name="context">The session asking for the review; the change set is read in its working directory.</param>
    /// <param name="parentAgentId">The agent the reviewer is spawned under, which is what its report names as the parent.</param>
    /// <param name="sink">Fallback destination of the reviewer's events; the host's session seam takes them first when it has one.</param>
    /// <param name="intent">What the change is supposed to do: the tool's <c>task</c> argument.</param>
    /// <param name="scope">The range to read.</param>
    /// <param name="focus">What the caller wants concentrated on; null leaves the reviewer undirected.</param>
    /// <param name="paths">Limits the change set to these paths; null or empty means the whole change set.</param>
    public static ReviewRunRequest ScopeReview(
        ToolContext context,
        string parentAgentId,
        IAgentEventSink sink,
        string intent,
        ReviewScope scope,
        string? focus = null,
        IReadOnlyList<string>? paths = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(parentAgentId);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentException.ThrowIfNullOrWhiteSpace(intent);
        ArgumentNullException.ThrowIfNull(scope);
        return new ReviewRunRequest
        {
            Brief = new ReviewBrief(intent, Focus: focus),
            ChangeSet = new ReviewChangeSetRequest
            {
                WorkingDirectory = context.WorkingDirectory,
                SessionId = context.SessionId,
                Scope = scope,
                Paths = paths ?? [],
            },
            Step = null,
            Context = context,
            ParentAgentId = parentAgentId,
            Sink = sink,
        };
    }

    /// <summary>
    /// The request a review of one checklist step runs with: the step's own commit when it has one, otherwise the branch
    /// plus the uncommitted tree, with the step itself so the runner reserves its pending mark, reads the delta since the
    /// last review and records the verdict.
    /// </summary>
    /// <param name="context">The session asking for the review; the change set is read in its working directory.</param>
    /// <param name="parentAgentId">The agent the reviewer is spawned under, which is what its report names as the parent.</param>
    /// <param name="sink">Fallback destination of the reviewer's events; the host's session seam takes them first when it has one.</param>
    /// <param name="step">The checklist step being reviewed; its id keys the ledger entry and the findings.</param>
    /// <param name="intent">What the caller says the step is supposed to do; null falls back to the step's title.</param>
    /// <param name="focus">What the caller wants concentrated on; null leaves the reviewer undirected.</param>
    /// <param name="paths">Limits the change set to these paths; null or empty means the whole step change set.</param>
    public static ReviewRunRequest StepReview(
        ToolContext context,
        string parentAgentId,
        IAgentEventSink sink,
        TodoItem step,
        string? intent = null,
        string? focus = null,
        IReadOnlyList<string>? paths = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(parentAgentId);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(step);
        return new ReviewRunRequest
        {
            Brief = StepBrief(step, focus, intent),
            ChangeSet = StepChangeSetRequest(step, context.WorkingDirectory, context.SessionId, paths),
            Step = step,
            Context = context,
            ParentAgentId = parentAgentId,
            Sink = sink,
        };
    }

    /// <summary>
    /// The change set request a step review reads: its own commits when it has any; otherwise the changed paths recorded as
    /// artifacts (or the caller's explicit path narrowing) in the working tree, and the session's own paths when neither
    /// names one - so a commitless step never reviews the whole branch by accident.
    /// </summary>
    internal static ReviewChangeSetRequest StepChangeSetRequest(
        TodoItem step,
        string workingDirectory,
        string? sessionId,
        IReadOnlyList<string>? paths = null)
    {
        ArgumentNullException.ThrowIfNull(step);
        var stepCommits = step.AllCommitIds();
        var changePaths = ChangePathArtifacts(step);
        if (stepCommits.Count > 0)
        {
            var request = new ReviewChangeSetRequest
            {
                WorkingDirectory = workingDirectory,
                SessionId = sessionId,
                Scope = new ReviewScope.CommitSet(stepCommits),
                Paths = paths ?? [],
            };
            if (changePaths.Count > 0)
            {
                var worktreePaths = paths is { Count: > 0 } ? IntersectPaths(changePaths, paths) : changePaths;
                if (worktreePaths.Count > 0)
                {
                    request = request with { WorktreePaths = worktreePaths };
                }
            }

            return request;
        }

        IReadOnlyList<string> narrowed = paths is { Count: > 0 } ? paths : changePaths;
        return new ReviewChangeSetRequest
        {
            WorkingDirectory = workingDirectory,
            SessionId = sessionId,
            Scope = new ReviewScope.Branch(),
            NarrowToSession = true,
            Paths = narrowed,
        };
    }

    private static IReadOnlyList<string> ChangePathArtifacts(TodoItem step)
    {
        var changePaths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (step.Artifacts is not null)
        {
            for (var index = 0; index < step.Artifacts.Count; index++)
            {
                var artifact = step.Artifacts[index];
                if (artifact.Kind == TodoArtifactKind.Change
                    && !string.IsNullOrWhiteSpace(artifact.Value)
                    && seen.Add(artifact.Value.Trim()))
                {
                    changePaths.Add(artifact.Value.Trim());
                }
            }
        }

        return changePaths;
    }

    private static IReadOnlyList<string> IntersectPaths(IReadOnlyList<string> stepPaths, IReadOnlyList<string> requestedPaths)
    {
        var requested = new HashSet<string>(requestedPaths, StringComparer.Ordinal);
        var selected = new List<string>();
        for (var index = 0; index < stepPaths.Count; index++)
        {
            if (requested.Contains(stepPaths[index]))
            {
                selected.Add(stepPaths[index]);
            }
        }

        return selected;
    }

    /// <summary>
    /// The line a model reads while a review it started runs: which reviewer is reading what, that the verdict arrives
    /// later as a `<background-result kind=\"subagent\">` message, and how to stop it. The step's own two lines are appended by the caller that knows
    /// the step.
    /// </summary>
    public string StartText(ReviewRunResult started, TodoItem? step)
    {
        ArgumentNullException.ThrowIfNull(started);
        var changeSet = started.ChangeSet!;
        var builder = new StringBuilder(320);
        builder.Append(started.Resumed ? "Review resumed: Reviewer '" : "Review started: Reviewer '")
            .Append(started.AgentId)
            .Append("' (session ")
            .Append(started.ChildSessionId)
            .Append(started.Resumed
                ? started.Restored ? ", keeping prior context, restored from saved history) is reading " : ", keeping prior context) is reading "
                : ") is reading ");
        if (string.IsNullOrWhiteSpace(changeSet.HeadCommit))
        {
            builder.Append("the change set (HEAD is unknown)");
        }
        else
        {
            builder.Append(changeSet.Files.Count == 1 ? "1 file" : changeSet.Files.Count + " files")
                .Append(" at ").Append(ReviewPackageText.ShortSha(changeSet.HeadCommit));
            // Base == HEAD is the uncommitted or commitless branch diff, and a split commit set was read per commit: in
            // neither case is there one base this review ran against.
            if (!string.IsNullOrWhiteSpace(changeSet.Base)
                && changeSet.SingleSpan
                && !string.Equals(changeSet.Base, changeSet.HeadCommit, StringComparison.Ordinal))
            {
                builder.Append(" against ").Append(ReviewPackageText.ShortSha(changeSet.Base));
            }
        }

        builder.Append(". It runs in the background, so there is no verdict yet: its verdict, findings and guide arrive later as a ")
            .Append("`<background-result kind=\"subagent\">` message in this conversation. Advance other work of the task while it reads; when nothing else is left, end your turn instead of waiting - the report starts your next turn (subagent {\"action\":\"stop\",\"agentId\":\"")
            .Append(started.AgentId).Append("\"} ends it).");
        if (step is not null)
        {
            builder.Append("\nStep #").Append(step.Id)
                .Append(" has a review in flight; its report carries the verdict and findings.");
        }

        if (RecordsFindings)
        {
            builder.Append("\nIts findings land as review comments of this session (the review panel, review_comments), so each one can be resolved or pushed back like any other.");
        }

        return builder.ToString();
    }

    /// <summary>
    /// Runs one review to the point where it either has a reviewer reading in the background or has already answered. The
    /// reviewer's end is not awaited: its verdict, findings and receipt arrive later, through the scheduler's report hook.
    /// <para>Expected failures are <see cref="ReviewRunStatus"/> values, never exceptions; only cancellation propagates, and
    /// only before the reviewer is started (a run already started is nobody's token).</para>
    /// </summary>
    public async ValueTask<ReviewRunResult> RunAsync(ReviewRunRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var context = request.Context;
        SemaphoreSlim? planGate = null;
        var planGateHeld = 0;
        var ended = Once(() =>
        {
            if (Interlocked.Exchange(ref planGateHeld, 0) == 1)
            {
                planGate!.Release();
            }
        });
        var running = false;
        string? token = null;
        try
        {
            // Atomically reserve the pending slot before any async work (delta lookup, git diff) so two
            // concurrent calls for the same (session, step) cannot both slip past a check-then-act window.
            if (request.Step is { } pendingStep && ledger is not null)
            {
                token = Guid.NewGuid().ToString("n");
                if (!ledger.TryReserveReviewPending(context.SessionId, pendingStep.Id, token, pendingStep.AllCommitIds()))
                {
                    token = null;
                    return new ReviewRunResult(
                        ReviewRunStatus.Failed,
                        $"Step '{pendingStep.Id}' already has a review in flight. Wait for its `<background-result kind=\"subagent\">` report before starting another review.");
                }
            }

            if (request.Step is { HasReviewableChange: false } noChange)
            {
                var reason = $"TODO \"{noChange.Id}\" has no change set to review.";
                NotifyCompleted(context, noChange, ReviewCompletionStatus.Failed, ReviewVerdict.Unstructured, reason);
                return new ReviewRunResult(ReviewRunStatus.Failed, reason);
            }

            // A scope review that names checklist steps resolves them here, against the session's plan, before anything is
            // read: the change set is their commits (or their changed paths when no step has a commit).
            if (request.Step is null && request.ChangeSet.Scope is ReviewScope.StepSet stepSet)
            {
                var resolution = await ResolveStepSetAsync(context.SessionId, stepSet, request.ChangeSet, ct).ConfigureAwait(false);
                if (resolution.Error is { } stepSetError)
                {
                    return new ReviewRunResult(ReviewRunStatus.Failed, stepSetError);
                }

                request = request with
                {
                    ChangeSet = resolution.Request,
                    Brief = request.Brief with { CoveredSteps = resolution.Covered },
                };
            }

            // One review per plan at a time: both entry points serialize on the plan's chain, so a second step waits for
            // the running review (and the same step was already refused by its pending reservation above). While actually
            // queued, yield the caller's parallelism slot so the running reviewer can finish even when the cap is one.
            planGate = planGates.GetOrAdd(PlanKey(context.SessionId, context.WorkingDirectory), static _ => new SemaphoreSlim(1, 1));
            if (await planGate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref planGateHeld, 1);
            }
            else
            {
                var yielded = context.YieldSlot?.Invoke(ct);
                try
                {
                    await planGate.WaitAsync(ct).ConfigureAwait(false);
                    Interlocked.Exchange(ref planGateHeld, 1);
                }
                finally
                {
                    if (yielded is not null)
                    {
                        await yielded.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }

            var (brief, wanted, deltaFrom) = await WithDeltaAsync(request, ct).ConfigureAwait(false);

            var result = await changeSets.BuildAsync(wanted, ct).ConfigureAwait(false);
            if (result.ChangeSet is null && result.CanFallbackToFull && deltaFrom is not null)
            {
                // The reviewed commit or tree is gone (rebased away, amended, collected). Refusing here would leave the step
                // with no way to ever earn a new verdict: every later attempt would ask for the same dead base. The full change
                // set is the one answer that still lets this step be reviewed, and the package says the cut-off no longer applies.
                brief = request.Brief with { Focus = BaseLostFocus(request.Brief.Focus, deltaFrom) };
                wanted = request.ChangeSet;
                deltaFrom = null;
                result = await changeSets.BuildAsync(wanted, ct).ConfigureAwait(false);
            }
            else if (result.ChangeSet is { } deltaSet
                     && deltaFrom is not null
                     && request.Step is { CommitId: null }
                     && string.Equals(deltaSet.HeadCommit, deltaFrom, StringComparison.Ordinal))
            {
                // An uncommitted step whose HEAD has not moved since the last review and had no snapshot tree baseline:
                // diffing against HEAD would drop earlier branch commits and falsely claim only post-HEAD edits
                // are new. Fall back to the full step change set instead.
                brief = request.Brief with { Focus = UncommittedRereviewFocus(request.Brief.Focus) };
                wanted = request.ChangeSet;
                deltaFrom = null;
                result = await changeSets.BuildAsync(wanted, ct).ConfigureAwait(false);
            }

            if (result.ChangeSet is not { } changeSet)
            {
                var reason = "The change set could not be read: " + (result.Error ?? "the change set source returned no change set.");
                NotifyCompleted(context, request.Step, ReviewCompletionStatus.Failed, ReviewVerdict.Unstructured, reason);
                return new ReviewRunResult(ReviewRunStatus.Failed, reason);
            }

            if (changeSet.Files.Count == 0
                && deltaFrom is not null
                && request.Step is { } reviewedStep
                && ledger is not null
                && (ledger.Find(context.SessionId, reviewedStep.Id) is not { Verdict: ReviewVerdict.Approve }
                    || ledger.UnreviewedShas(context.SessionId, reviewedStep).Count > 0))
            {
                // A delta that changes no files (the findings were resolved or dismissed without an edit, or a net-zero
                // commit) would leave a non-approving verdict standing forever, or leave an approved step with unreviewed
                // commits that can never clear: review the full step change set again so the step can earn a new verdict
                // covering every commit.
                const string fullAgain = "RE-REVIEW: no new changes since the last review; reviewing the full step change set again under the current findings.";
                brief = request.Brief with
                {
                    Focus = string.IsNullOrWhiteSpace(request.Brief.Focus)
                        ? fullAgain
                        : request.Brief.Focus.TrimEnd() + Environment.NewLine + fullAgain,
                };
                wanted = request.ChangeSet;
                deltaFrom = null;
                result = await changeSets.BuildAsync(wanted, ct).ConfigureAwait(false);
                if (result.ChangeSet is not { } fullSet)
                {
                    var reason = "The change set could not be read: " + (result.Error ?? "the change set source returned no change set.");
                    NotifyCompleted(context, request.Step, ReviewCompletionStatus.Failed, ReviewVerdict.Unstructured, reason);
                    return new ReviewRunResult(ReviewRunStatus.Failed, reason);
                }

                changeSet = fullSet;
            }

            // An empty change set is no change set at all: git can still list commits (an empty commit, a net-zero
            // range, a path filter that removed every change), so the changed paths decide, not the commit list.
            if (changeSet.Files.Count == 0)
            {
                var step = request.Step;
                var nothing = step is not null && deltaFrom is null
                    ? $"TODO \"{step.Id}\" has no change set to review. No reviewer was started."
                    : $"Nothing to review: {DescribeEmpty(changeSet)}. No reviewer was started.{EmptyPointer(changeSet)}";
                if (deltaFrom is not null)
                {
                    nothing += " Its last recorded verdict stands: nothing changed since " + ReviewPackageText.ShortSha(deltaFrom) + ".";
                }

                NotifyCompleted(context, step, ReviewCompletionStatus.NothingToReview, ReviewVerdict.Unstructured, nothing);
                return new ReviewRunResult(ReviewRunStatus.NothingToReview, nothing, changeSet);
            }

            var package = ReviewPackageText.Render(brief, changeSet);

            SubAgentScheduler.BackgroundSpawn started;
            try
            {
                started = await scheduler
                    .StartBackgroundAsync(
                        ReviewerKind,
                        package,
                        resumeId: request.ResumeId,
                        context,
                        request.Sink,
                        request.ParentAgentId,
                        shapeReport: (outcome, childSessionId) => ReviewReportAsync(
                            context, request.Step, changeSet, token, outcome, childSessionId, ended),

                        model: request.Model,

                        // The plan gate goes back on the scheduler's own completion path too: a run cancelled before it shaped a
                        // report never reaches the hook above, and the queue would wait on it forever. `ended` is once-only, so
                        // whichever path fires first releases it.
                        onCompleted: ended,
                        allowAutoReuse: request.AllowAutoReuse,
                        ct: ct)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Whatever ended the start, no reviewer is running: the mark must not outlive this call, or the step would
                // wait for a report that will never come.
                ClearReviewPending(ledger, context, request.Step, token);
                throw;
            }

            if (started.Refusal is { } refusal)
            {
                if (started.Instance is not null)
                {
                    // It was started and is being stopped: its own report still arrives and records how it ended (and drops the
                    // step's pending mark), so recording a second conclusion here would contradict it.
                    running = true;
                    return new ReviewRunResult(ReviewRunStatus.Failed, refusal.Text);
                }

                ClearReviewPending(ledger, context, request.Step, token);
                // The scheduler's refusals (depth limit, unknown kind, a stopped child) name the mechanism, not this call.
                var failed = "The review could not be started: " + refusal.Text;
                await RecordAsync(context, request.Step, changeSet, ReviewConclusionOutcome.Failed, failed)
                    .ConfigureAwait(false);
                NotifyCompleted(context, request.Step, ReviewCompletionStatus.Failed, ReviewVerdict.Unstructured, failed);
                return new ReviewRunResult(ReviewRunStatus.Failed, failed);
            }

            running = true;
            return new ReviewRunResult(
                ReviewRunStatus.Started,
                string.Empty,
                changeSet,
                started.AgentId,
                started.ChildSessionId,
                Resumed: !string.IsNullOrWhiteSpace(request.ResumeId) || started.Reused,
                Restored: started.Restored);
        }
        finally
        {
            // A review that never got a reviewer running owes its caller both the pending-mark and slot release right here;
            // one that did releases them from the report hook, which every started run reaches.
            if (!running)
            {
                ClearReviewPending(ledger, context, request.Step, token);
                ended();
            }
        }
    }

    /// <summary>
    /// The one checklist item with this id, or the synthetic step of an unowned branch commit (<c>commit:&lt;sha&gt;</c>),
    /// or null when neither exists. Both callers resolve their step the same way and word their own answer to a missing one.
    /// </summary>
    public async ValueTask<TodoItem?> FindStepAsync(string sessionId, string id, string workingDirectory, CancellationToken ct)
    {
        if (todos is not null)
        {
            var items = await todos.ListAsync(sessionId, ct).ConfigureAwait(false);
            for (var index = 0; index < items.Count; index++)
            {
                if (string.Equals(items[index].Id, id, StringComparison.Ordinal))
                {
                    return items[index];
                }
            }
        }

        if (adoptedCommits is not null
            && AdoptedCommitItem.TryParseId(id, out var sha)
            && await adoptedCommits.FindAsync(sessionId, workingDirectory, sha, ct).ConfigureAwait(false) is { } commit)
        {
            return AdoptedCommitItem.Create(sessionId, commit);
        }

        return null;
    }

    /// <summary>Whether this runner can resolve a checklist step at all (its host has a todo store).</summary>
    public bool HasChecklist => todos is not null;

    /// <summary>
    /// Resolves a <see cref="ReviewScope.StepSet"/> against the session's checklist: the commits of the named steps as one
    /// <see cref="ReviewScope.CommitSet"/>, or, when no step has a commit, their changed paths in the working tree as a branch
    /// scope narrowed to those paths. Each resolved step is described for the reviewer (title, commits, summary, verification
    /// claim) so the package states what the range covers. A step that cannot be found, steps with no changes at all, and a
    /// set that mixes committed and uncommitted steps (no one scope covers both) fail with words the caller can act on.
    /// </summary>
    private async ValueTask<(ReviewChangeSetRequest Request, IReadOnlyList<ReviewCoveredStep> Covered, string? Error)> ResolveStepSetAsync(
        string sessionId,
        ReviewScope.StepSet set,
        ReviewChangeSetRequest changeSet,
        CancellationToken ct)
    {
        var commits = new List<string>();
        var committedSteps = new List<string>();
        var paths = new List<string>();
        var committedWorktreePaths = new List<string>();
        var uncommittedSteps = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var seenCommittedWorktreePaths = new HashSet<string>(StringComparer.Ordinal);
        var covered = new List<ReviewCoveredStep>(set.StepIds.Count);
        foreach (var id in set.StepIds)
        {
            var step = await FindStepAsync(sessionId, id, changeSet.WorkingDirectory, ct).ConfigureAwait(false);
            if (step is null)
            {
                return (changeSet, [],
                    $"No checklist step '{id}' in this session; 'review.steps' must be ids of this session's steps as `todo_list` reports them.");
            }

            var stepCommits = step.AllCommitIds();
            var stepChangePaths = ChangePathArtifacts(step);
            if (stepCommits.Count > 0)
            {
                committedSteps.Add(step.Id);
                foreach (var sha in stepCommits)
                {
                    if (!commits.Contains(sha, StringComparer.Ordinal))
                    {
                        commits.Add(sha);
                    }
                }

                foreach (var path in stepChangePaths)
                {
                    if (seenCommittedWorktreePaths.Add(path))
                    {
                        committedWorktreePaths.Add(path);
                    }
                }
            }
            else
            {
                var added = false;
                foreach (var path in stepChangePaths)
                {
                    if (seenPaths.Add(path))
                    {
                        paths.Add(path);
                        added = true;
                    }
                }

                if (added)
                {
                    uncommittedSteps.Add(step.Id);
                }
            }

            covered.Add(new ReviewCoveredStep(
                step.Id,
                step.Title,
                stepCommits.Count > 0
                    ? string.Join(", ", stepCommits.Select(static sha => ReviewPackageText.ShortSha(sha)))
                    : null,
                step.Summary,
                step.Verification));
        }

        if (commits.Count > 0 && paths.Count > 0)
        {
            // Commits are read with no working tree and uncommitted steps only in the worktree: one scope cannot cover
            // both, and returning only the commits would list the uncommitted steps as covered while reading none of them.
            return (changeSet, covered,
                "'review.steps' mixes committed steps (" + string.Join(", ", committedSteps)
                + ") with uncommitted steps (" + string.Join(", ", uncommittedSteps)
                + "); review them as two requests - 'review.steps' with the committed steps, and 'review.uncommitted' with 'paths' for the rest - or review the branch.");
        }

        if (commits.Count > 0)
        {
            var committed = changeSet with { Scope = new ReviewScope.CommitSet(commits), NarrowToSession = false };
            if (committedWorktreePaths.Count > 0)
            {
                var worktreePaths = changeSet.Paths.Count > 0
                    ? IntersectPaths(committedWorktreePaths, changeSet.Paths)
                    : committedWorktreePaths;
                if (worktreePaths.Count > 0)
                {
                    committed = committed with { WorktreePaths = worktreePaths };
                }
            }

            return (committed, covered, null);
        }

        if (paths.Count == 0)
        {
            return (changeSet, covered, "The steps named in 'review.steps' have no changes to review.");
        }

        return (changeSet with
        {
            Scope = new ReviewScope.Branch(),
            NarrowToSession = false,
            Paths = changeSet.Paths.Count > 0 ? changeSet.Paths : paths,
        }, covered, null);
    }

    /// <summary>
    /// What a step review is told: the step's own record, and what the caller wants concentrated on. A step whose commit never
    /// landed (step commits switched off, or nothing to commit) is reviewed as the branch plus the working tree, and the intent
    /// says so - the package would otherwise read as if the reviewed commit were the step's own.
    /// </summary>
    public static ReviewBrief StepBrief(TodoItem step, string? focus, string? intent = null)
    {
        ArgumentNullException.ThrowIfNull(step);
        var defaultIntent = AdoptedCommitItem.TryParseId(step.Id, out var adoptedSha)
            ? "Commit " + AdoptedCommitItem.ShortSha(adoptedSha) + " (" + step.Title + ") belongs to no plan step and awaits review."
            : "Finish the checklist step: " + step.Title;
        return new ReviewBrief(
            WithCommitNote(intent ?? defaultIntent, step),
            step.Title,
            step.Note,
            step.Summary,
            step.Verification,
            focus);
    }

    /// <summary>
    /// The change set this review reads, rebased on the last review of the same step: when the step has new commits not yet
    /// in <see cref="StepReviewRecord.ReviewedShas"/>, review only those; otherwise a step whose last review recorded a commit
    /// diffs from that commit to the working tree. Without a usable last verdict, the review reads the full step change set.
    /// </summary>
    private async ValueTask<(ReviewBrief Brief, ReviewChangeSetRequest ChangeSet, string? DeltaFrom)> WithDeltaAsync(
        ReviewRunRequest request,
        CancellationToken ct)
    {
        if (ledger is null || request.Step is not { } step)
        {
            return (request.Brief, request.ChangeSet, null);
        }

        // Stored verdicts are loaded first: a restarted host has the last review's commit/tree in the store, not in memory.
        await ledger.EnsureLoadedAsync(request.Context.SessionId, ct).ConfigureAwait(false);
        if (ledger.Find(request.Context.SessionId, step.Id) is not { } last)
        {
            return (request.Brief, request.ChangeSet, null);
        }

        var unreviewed = ledger.UnreviewedShas(request.Context.SessionId, step);
        if (unreviewed.Count > 0 && step.AllCommitIds().Count > unreviewed.Count)
        {
            var watermark = !string.IsNullOrWhiteSpace(last.CommitId)
                ? last.CommitId
                : (last.ReviewedShas is { Count: > 0 } ? last.ReviewedShas[^1] : unreviewed[0]);
            return (
                request.Brief with { Focus = RereviewFocus(request.Brief.Focus, watermark) },
                request.ChangeSet with { Scope = new ReviewScope.CommitSet(unreviewed) },
                watermark);
        }

        if (string.IsNullOrWhiteSpace(last.CommitId))
        {
            return (request.Brief, request.ChangeSet, null);
        }

        var from = last.CommitId.Trim();
        return (
            request.Brief with { Focus = RereviewFocus(request.Brief.Focus, from) },

            // Branch form, not a commit: the delta runs from the reviewed commit to the working tree, so the step's own commit
            // is not what is reviewed again.
            request.ChangeSet with { Scope = new ReviewScope.Branch(from), NarrowToSession = true },
            from);
    }

    /// <summary>The sentence for a delta whose base no longer resolves: the review reads everything again, and says why.</summary>
    private static string BaseLostFocus(string? focus, string baselineId)
    {
        var line = "RE-REVIEW BASE LOST: the prior review baseline (" + ReviewPackageText.ShortSha(baselineId)
            + ") no longer resolves, so this review covers the whole change set again.";
        return string.IsNullOrWhiteSpace(focus) ? line : string.Concat(focus.TrimEnd(), Environment.NewLine, line);
    }

    /// <summary>The sentence the reviewer reads at the end of its focus: which commit is the cut-off, and what an earlier round still decides.</summary>
    private static string RereviewFocus(string? focus, string commitId)
    {
        var line = "RE-REVIEW: only what changed since " + ReviewPackageText.ShortSha(commitId)
            + " is new; earlier findings that are already resolved stay closed.";
        return string.IsNullOrWhiteSpace(focus) ? line : string.Concat(focus.TrimEnd(), Environment.NewLine, line);
    }

    /// <summary>Honest focus note when re-reviewing an uncommitted step whose HEAD has not advanced since the prior round.</summary>
    private static string UncommittedRereviewFocus(string? focus)
    {
        const string line = "RE-REVIEW: the working tree was updated without a new commit since the last review; reviewing the full change set. Earlier findings that are already resolved stay closed.";
        return string.IsNullOrWhiteSpace(focus) ? line : string.Concat(focus.TrimEnd(), Environment.NewLine, line);
    }

    /// <summary>Hands one finished review to the window without ever letting that hand-off break the report itself.</summary>
    private void NotifyCompleted(ToolContext context, TodoItem? step, ReviewCompletionStatus status, ReviewVerdict verdict, string? detail = null)
    {
        try
        {
            reviewCompleted?.Invoke(new ReviewCompletion(context.SessionId, step?.Id, status, verdict, detail));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The verdict and its ledger row are already written; a listener that throws is logged, not propagated into the
            // report shape the parent waits for.
            ForgeLog.Warn("review", $"the completion notice for step '{step?.Id}' threw: {exception.Message}");
        }
    }

    private async ValueTask<string?> ReviewReportAsync(
        ToolContext context,
        TodoItem? step,
        ReviewChangeSet changeSet,
        string? token,
        SubAgentOutcome outcome,
        string childSessionId,
        Action ended)
    {
        return await workspaceLock
            .RunAsync(
                changeSet.WorkingDirectory,
                () => ReviewReportCoreAsync(context, step, changeSet, token, outcome, childSessionId, ended),
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task<string?> ReviewReportCoreAsync(
        ToolContext context,
        TodoItem? step,
        ReviewChangeSet changeSet,
        string? token,
        SubAgentOutcome outcome,
        string childSessionId,
        Action ended)
    {
        try
        {
            // A review whose mark is gone lost the right to record a verdict: the step was forgotten (removed) while this
            // review was still reading, so its late approve must not pass for a review of that work. The pending record
            // carries the start-time commit shas, which are the watermark an agent verdict records.
            StepReviewPending pendingRecord = new([]);
            var ownsStep = token is null || step is null || ledger is null;
            if (!ownsStep && ledger!.TryPeekReviewPending(context.SessionId, step!.Id, token!, out var peeked))
            {
                ownsStep = true;
                pendingRecord = peeked;
            }

            if (outcome.IsError)
            {
                var failed = "The review ended without a verdict: " + outcome.Text;
                await RecordAsync(context, step, changeSet, ReviewConclusionOutcome.Failed, failed)
                    .ConfigureAwait(false);
                ended();
                NotifyCompleted(context, step, ReviewCompletionStatus.Failed, ReviewVerdict.Unstructured, failed);
                return "The review could not be run to a verdict: " + outcome.Text;
            }

            if (outcome.Stopped)
            {
                // A stopped reviewer's partial text can already hold a report block it wrote before it read everything (or one
                // quoted from its instructions); reading it would turn an unfinished review into an approval.
                await RecordAsync(context, step, changeSet, ReviewConclusionOutcome.Stopped, outcome.Text).ConfigureAwait(false);
                ended();
                NotifyCompleted(context, step, ReviewCompletionStatus.Stopped, ReviewVerdict.Unstructured, outcome.Text);
                return new StringBuilder(160 + Math.Min(outcome.Text.Length, ReviewReportText.MaxReviewChars))
                    .Append("The review was stopped before it finished, so it has no verdict and is not an approval: ask for another review before relying on it.")
                    .Append(ResultSeparator)
                    .Append(ReviewReportText.Clamp(outcome.Text))
                    .ToString();
            }

            // A reviewer that ends with no text now arrives as an error outcome from the scheduler, which fails the run
            // ("ended without any text") instead of completing it; the error branch above is where that lands.

            // The block is the whole contract: when it is missing or invalid this review has no verdict, so nothing is recorded
            // as a verdict or as findings - the report says what was wrong with it and the step is reviewed again.
            var readable = ReviewReportParser.TryParse(outcome.Text, out var report, out var reportError);
            var verdict = readable ? report.Verdict : ReviewVerdict.Unstructured;
            var policy = fixPolicy?.Invoke() ?? ReviewFixPolicy.Default;

            var priorRounds = 0;
            if (ownsStep && step is not null && ledger is not null)
            {
                await ledger.EnsureLoadedAsync(context.SessionId, CancellationToken.None).ConfigureAwait(false);
                priorRounds = ledger.Rounds(context.SessionId, step.Id);
            }

            var reviewRound = priorRounds == StepReviewLedger.TerminalRounds ? StepReviewLedger.TerminalRounds : priorRounds + 1;
            // The fix budget belongs to a checklist step (its ledger counts the rounds). A scope review has no rounds to spend:
            // with auto-fix on, its findings are handed over the same way and the worker re-requests the same scope after
            // fixing; with it off, they stay drafts for the user to send or dismiss.
            var autoFixAllowed = readable
                && verdict == ReviewVerdict.RequestChanges
                && ownsStep
                && findingWriter is not null
                && policy.AutoFix
                && (step is null || (reviewRound != StepReviewLedger.TerminalRounds && reviewRound <= Math.Max(1, policy.MaxRounds)));

            // An approving verdict does not settle a step whose earlier reviewer findings are still open: the approval is
            // not recorded (the step must be reviewed again after they close), the conclusion says so and the report tells the
            // caller the step is not settled. A failed read of those findings is the same answer, not a pass. This check runs
            // before any side effect of acceptance (findings, guide, verdict), so a blocked approval leaves the earlier guide
            // unchanged.
            IReadOnlyList<BlockingReviewFinding> open = [];
            string? openFindingsError = null;
            if (readable && verdict == ReviewVerdict.Approve && ownsStep && step is not null && openFindings is { } openReader)
            {
                try
                {
                    open = await openReader.OpenBlockingAsync(context.SessionId, step.Id, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
                {
                    openFindingsError = exception.Message;
                    ForgeLog.Warn("review", $"could not read the open findings of step '{step.Id}' for the approval: {exception.Message}");
                }
            }

            var approveBlocked = readable && verdict == ReviewVerdict.Approve && (open.Count > 0 || openFindingsError is not null);
            var blockedRounds = 0;
            if (approveBlocked && ownsStep && step is not null && ledger is not null)
            {
                blockedRounds = ledger.NoteBlockedApproval(context.SessionId, step.Id);
            }

            var findings = FindingsRecord.None;
            string? findingsNote = null;
            if (readable)
            {
                if (ownsStep)
                {
                    if (verdict != ReviewVerdict.Approve || step is null)
                    {
                        findings = await RecordFindingsAsync(context, step, changeSet, report).ConfigureAwait(false);
                        if (findings.Error is { } findingsError)
                        {
                            var failed = "The review could not record its findings: " + findingsError;
                            ForgeLog.Warn("review", failed);
                            await RecordAsync(context, step, changeSet, ReviewConclusionOutcome.Failed, failed).ConfigureAwait(false);
                            ended();
                            NotifyCompleted(context, step, ReviewCompletionStatus.Failed, ReviewVerdict.Unstructured, failed);
                            return failed;
                        }
                    }
                }
                else if (report.Findings.Count > 0)
                {
                    findingsNote = "Findings were not recorded: the step was no longer active when the review finished.";
                }
            }

            // Every accepted verdict replaces the guide (an empty guide clears the earlier one); a rejected report or a
            // blocked approval leaves the previous guide untouched. Guide persistence stays best-effort after acceptance.
            string? guideNote = null;
            if (readable && !approveBlocked)
            {
                guideNote = await RecordGuideAsync(context, step, changeSet, report.Guide).ConfigureAwait(false);
            }

            var conclusion = !readable
                ? ReviewConclusionOutcome.Unstructured
                : approveBlocked
                    ? ReviewConclusionOutcome.ApproveBlocked
                    : OutcomeOf(verdict);
            await RecordAsync(context, step, changeSet, conclusion, outcome.Text).ConfigureAwait(false);

            // Only a settled step review records a step verdict, under the step it reviewed: an invalid report or an
            // approval-blocked verdict has no settled verdict to record, and the empty change set returned above started no review.
            var round = 0;
            if (ownsStep && step is not null && ledger is not null && readable && !approveBlocked)
            {
                // Stored rounds are loaded first so the count keeps growing across a restart instead of starting over.
                // Not cancellable: the reviewer already finished, and a stopped turn must not make its verdict disappear.
                await ledger.EnsureLoadedAsync(context.SessionId, CancellationToken.None).ConfigureAwait(false);
                var reviewedShas = pendingRecord.Shas;
                var reviewedCommit = reviewedShas.Count > 0 ? reviewedShas[^1] : null;
                if (token is not null)
                {
                    ownsStep = ledger.TryRecordReview(
                        context.SessionId,
                        step.Id,
                        token,
                        verdict,
                        reviewedCommit,
                        reviewedShas,
                        out round);
                }
                else
                {
                    ledger.Record(context.SessionId, step.Id, verdict, reviewedCommit, reviewedShas);
                    round = ledger.Rounds(context.SessionId, step.Id);
                }

                if (ownsStep && verdict == ReviewVerdict.RequestChanges && !autoFixAllowed)
                {
                    ledger.MarkTerminal(context.SessionId, step.Id);
                    // A per-round cap keeps its "beyond the limit" wording; any other blocked auto-fix (off, no writer) is
                    // terminal from the first round and must not read as a live fix instruction.
                    if (round <= Math.Max(1, policy.MaxRounds))
                    {
                        round = StepReviewLedger.TerminalRounds;
                    }
                }

                if (!ownsStep)
                {
                    autoFixAllowed = false;
                }

                // The ledger writes behind a task chain; wait for it before the workspace lock is released, so the next
                // review-panel mutation under the same lock cannot read or write around an unfinished ledger row.
                await ledger.FlushAsync().ConfigureAwait(false);
            }

            if (ownsStep && step is not null)
            {
                // Release the plan gate before announcing completion so any listener never races the release. `ended` is
                // once-only.
                ended();
                // One signal per finished step review, after the ledger is written: the window turns it into a notice, and a
                // notice that arrives before the verdict would be reporting the wrong round.
                var completionStatus = approveBlocked
                    ? ReviewCompletionStatus.ApproveBlocked
                    : !readable
                        ? ReviewCompletionStatus.Failed
                        : ReviewCompletionStatus.Finished;
                var completionVerdict = !readable ? ReviewVerdict.Unstructured : verdict;
                var completionDetail = !readable ? reportError : null;
                NotifyCompleted(context, step, completionStatus, completionVerdict, completionDetail);
            }

            var builder = new StringBuilder(640);
            builder.Append(ReviewReportText.VerdictLine(verdict)).Append('\n');
            if (string.IsNullOrWhiteSpace(changeSet.HeadCommit))
            {
                builder.Append("reviewed: unknown HEAD");
            }
            else
            {
                builder.Append("reviewed: ").Append(ReviewPackageText.ShortSha(changeSet.HeadCommit))
                    .Append(" · ").Append(changeSet.Files.Count == 1 ? "1 file" : changeSet.Files.Count + " files");
                if (!string.IsNullOrWhiteSpace(changeSet.Base)
                    && changeSet.SingleSpan
                    && !string.Equals(changeSet.Base, changeSet.HeadCommit, StringComparison.Ordinal))
                {
                    builder.Append(" · base ").Append(ReviewPackageText.ShortSha(changeSet.Base));
                }
            }

            builder.Append("\n\n").Append(ReviewReportText.NextStep(
                verdict,
                policy,
                round,
                approveBlocked ? open : [],
                blockedRounds,
                openFindingsError,
                step is not null,
                step is not null && AdoptedCommitItem.TryParseId(step.Id, out _)));
            if (step is not null && readable && verdict == ReviewVerdict.RequestChanges && autoFixAllowed)
            {
                builder.Append("\n\n").Append(ReviewReportText.FixPackage(step, changeSet, report.Guide.Summary));
            }

            if (approveBlocked && open.Count > 0)
            {
                builder.Append("\n\n").Append(ReviewReportText.OpenFindingsBlock(open));
            }

            if (readable)
            {
                var body = new StringBuilder(256);
                if (!string.IsNullOrWhiteSpace(report.Guide.Summary))
                {
                    body.Append(report.Guide.Summary.Trim());
                }

                if (report.Findings.Count > 0)
                {
                    if (body.Length > 0)
                    {
                        body.Append("\n\n");
                    }

                    body.Append("findings:");
                    if (findings.Recorded is { } recorded)
                    {
                        for (var index = 0; index < recorded.Count; index++)
                        {
                            var finding = recorded[index];
                            body.Append('\n').Append(ReviewReportText.FindingLine(
                                finding.Id,
                                finding.Path,
                                finding.StartLine,
                                finding.EndLine,
                                finding.Severity,
                                finding.Body));
                        }
                    }
                    else
                    {
                        for (var index = 0; index < report.Findings.Count; index++)
                        {
                            var finding = report.Findings[index];
                            body.Append('\n').Append(ReviewReportText.FindingLine(
                                null,
                                finding.Path,
                                finding.StartLine,
                                finding.EndLine,
                                finding.Severity,
                                finding.Body));
                        }
                    }
                }

                if (findingsNote is { } note)
                {
                    if (body.Length > 0)
                    {
                        body.Append('\n');
                    }

                    body.Append(HarnessMarkers.Fact(note));
                }

                if (guideNote is { } guide)
                {
                    if (body.Length > 0)
                    {
                        body.Append('\n');
                    }

                    body.Append(HarnessMarkers.Fact(guide));
                }

                if (body.Length > 0)
                {
                    builder.Append(ResultSeparator).Append(body);
                }
            }
            else
            {
                builder.Append(ResultSeparator)
                    .Append(HarnessMarkers.Fact("report error: " + (reportError ?? "the reviewer returned no valid report block")))
                    .Append('\n')
                    .Append(ReviewReportText.Clamp(outcome.Text));
            }

            if (autoFixAllowed && ownsStep && findings.Recorded is { Count: > 0 } recordedFindings)
            {
                pendingDeliveries[childSessionId] = new PendingReviewDelivery(
                    changeSet.WorkingDirectory,
                    [.. recordedFindings.Select(static finding => finding.Id)]);
            }

            return builder.ToString();
        }
        finally
        {
            // Any branch that did not record a verdict leaves its pending mark here; success already removed it atomically.
            ClearReviewPending(ledger, context, step, token);
            // The review is over the moment its report is shaped: the caller's slot is free before the delivery even starts, so
            // the next review of the same directory is not refused for a run that has already ended.
            ended();
        }
    }

    private async ValueTask OnReportAcceptedAsync(string childSessionId)
    {
        if (!pendingDeliveries.TryRemove(childSessionId, out var pending) || pending.CommentIds.Count == 0)
        {
            return;
        }

        if (findingWriter is null)
        {
            return;
        }

        await workspaceLock
            .RunAsync(
                pending.WorkspacePath,
                async () =>
                {
                    try
                    {
                        await findingWriter.MarkSentAsync(pending.CommentIds, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        // The report is already accepted: a failed mark leaves the findings as drafts, never falsely sent.
                        ForgeLog.Warn("review", $"findings of review '{childSessionId}' could not be marked sent: {exception.Message}");
                    }
                },
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private ValueTask OnReportDeliveryFailedAsync(string childSessionId)
    {
        if (pendingDeliveries.TryRemove(childSessionId, out _))
        {
            ForgeLog.Warn("review", $"the report of review '{childSessionId}' was not delivered; its findings stay drafts");
        }

        return ValueTask.CompletedTask;
    }

    private sealed record PendingReviewDelivery(string WorkspacePath, IReadOnlyList<long> CommentIds);

    /// <summary>
    /// Stores the reviewer's structured findings, so they reach the review panel and the approval settlement's open-findings condition.
    /// All-or-nothing: a writer failure or a short answer comes back as an error and cancels the review before any verdict,
    /// round, guide or fix request is recorded. Nothing is stored when there is no writer or no finding. Findings without a
    /// path or line are stored too: the app writer records them as review-level comments; branch reviews
    /// (<paramref name="step"/> null) store them as branch-level notes.
    /// <para>Not cancellable: the review is already over, and a turn that ends a moment later must not be the reason a finding
    /// never lands.</para>
    /// </summary>
    /// <returns>The stored findings with their review-comment ids, or the error saying why filing failed.</returns>
    private async ValueTask<FindingsRecord> RecordFindingsAsync(
        ToolContext context,
        TodoItem? step,
        ReviewChangeSet changeSet,
        ReviewReport report)
    {
        if (findingWriter is null || report.Findings.Count == 0)
        {
            return FindingsRecord.None;
        }

        var requested = new NewReviewFinding[report.Findings.Count];
        for (var index = 0; index < report.Findings.Count; index++)
        {
            var finding = report.Findings[index];
            requested[index] = new NewReviewFinding(finding.Path, finding.StartLine, finding.EndLine, finding.Severity, finding.Body);
        }

        var stepCommits = step?.AllCommitIds();
        var reviewedSha = step is null
            ? changeSet.HeadCommit
            : stepCommits is { Count: > 0 } ? stepCommits[^1] : null;
        try
        {
            var stored = await findingWriter
                .RecordAsync(context.SessionId, step?.Id, changeSet.WorkingDirectory, requested, reviewedSha, sent: false, CancellationToken.None)
                .ConfigureAwait(false);
            if (stored.Count != requested.Length)
            {
                return new FindingsRecord(
                    null,
                    "the store returned " + stored.Count.ToString(CultureInfo.InvariantCulture)
                        + " comments for " + requested.Length.ToString(CultureInfo.InvariantCulture) + " findings.");
            }

            return new FindingsRecord(stored, null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new FindingsRecord(null, exception.Message);
        }
    }

    private sealed record FindingsRecord(IReadOnlyList<RecordedReviewFinding>? Recorded, string? Error)
    {
        public static FindingsRecord None { get; } = new(null, null);
    }

    /// <summary>
    /// Stores the reviewer's guide (summary and suggested reading order) for the review target, so whoever reopens this review
    /// sees what the change does and where to start. An accepted review always replaces the earlier guide, including with an
    /// empty one. Guide persistence is best-effort after acceptance: a failure is logged and returned as a note for the report.
    /// </summary>
    private async ValueTask<string?> RecordGuideAsync(ToolContext context, TodoItem? step, ReviewChangeSet changeSet, ReviewGuide guide)
    {
        if (guideWriter is null)
        {
            return null;
        }

        try
        {
            await guideWriter
                .RecordAsync(context.SessionId, step?.Id, changeSet.WorkingDirectory, guide, changeSet.HeadCommit, CancellationToken.None)
                .ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("review", $"the review guide of step '{step?.Id ?? "(branch)"}' was not recorded: {exception.Message}");
            return "The review guide was not recorded: " + exception.Message;
        }
    }

    /// <summary>Drops a review's pending mark when it never started; one that runs clears its own mark in the report hook.</summary>
    private static void ClearReviewPending(StepReviewLedger? ledger, ToolContext context, TodoItem? step, string? token)
    {
        if (token is not null && step is not null && ledger is not null)
        {
            ledger.ClearReviewPending(context.SessionId, step.Id, token);
        }
    }

    /// <summary>
    /// Records what the review ended with, so the verdict outlives the turn (wave W17b). Best effort by contract: a store
    /// that fails leaves the tool result exactly as it is, because a review that ran must reach the caller even when the
    /// row cannot be written - and a review that did not run (bad arguments, an unreadable change set, an empty one) is not
    /// recorded at all: no row is better than a row that reads like a review.
    /// <para>The write ignores the caller's cancellation: the review is already over, and cancelling the turn a moment later
    /// must not be the reason a verdict disappears from the history.</para>
    /// </summary>
    private async ValueTask RecordAsync(
        ToolContext context,
        TodoItem? step,
        ReviewChangeSet changeSet,
        ReviewConclusionOutcome conclusion,
        string text)
    {
        if (conclusions is null)
        {
            return;
        }

        var record = new NewReviewConclusion
        {
            WorkspacePath = context.WorkingDirectory,
            SessionId = context.SessionId,
            StepId = step?.Id,
            Base = changeSet.Base,
            HeadCommit = changeSet.HeadCommit,
            Outcome = conclusion,
            Text = ReviewReportText.Clamp(text),
        };

        try
        {
            await conclusions.AddAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Best effort after the review result is already decided; the failure is logged, never propagated into the report.
            ForgeLog.Warn("review", $"could not record the review conclusion for step '{step?.Id ?? "(branch)"}': {exception.Message}");
        }
    }

    /// <summary>The stored outcome of a parsed verdict: the three states a finished review can have.</summary>
    private static ReviewConclusionOutcome OutcomeOf(ReviewVerdict verdict) => verdict switch
    {
        ReviewVerdict.Approve => ReviewConclusionOutcome.Approve,
        ReviewVerdict.RequestChanges => ReviewConclusionOutcome.RequestChanges,
        _ => ReviewConclusionOutcome.Unstructured,
    };

    /// <summary>
    /// A step whose commit never landed (step commits switched off, or nothing to commit) is reviewed as the branch plus the
    /// working tree. The package would otherwise read as if the reviewed commit were the step's own, so the intent says which
    /// change set the reviewer actually got.
    /// </summary>
    private static string WithCommitNote(string intent, TodoItem step) =>
        step.AllCommitIds().Count == 0
            ? intent + " (this step has no commit of its own, so the change set is the branch and the uncommitted tree)"
            : intent;

    /// <summary>
    /// Why there was nothing to review, worded for the scope that came back empty so the caller cannot mistake it for a
    /// review that ran and found nothing wrong.
    /// </summary>
    private static string DescribeEmpty(ReviewChangeSet changeSet)
    {
        var narrowed = changeSet.Paths.Count > 0 ? " in the narrowed paths" : string.Empty;
        return changeSet.Scope switch
        {
            ReviewScope.Uncommitted =>
                $"the working tree has no uncommitted changes against HEAD ({ReviewPackageText.ShortSha(changeSet.HeadCommit)}){narrowed}",
            ReviewScope.Commit when string.IsNullOrWhiteSpace(changeSet.Base) =>
                $"commit {ReviewPackageText.ShortSha(changeSet.HeadCommit)} is a root commit with no changes{narrowed}",
            ReviewScope.Commit =>
                $"commit {ReviewPackageText.ShortSha(changeSet.HeadCommit)} changes nothing against its parent{narrowed}",
            ReviewScope.CommitRange =>
                $"commits {ReviewPackageText.ShortSha(changeSet.Base)}..{ReviewPackageText.ShortSha(changeSet.HeadCommit)} contain no net file changes{narrowed}",
            ReviewScope.CommitSet when !changeSet.SingleSpan =>
                $"the {CommitCount(changeSet.Commits.Count)} contain no net file changes{narrowed}{WorktreeEmptyNote(changeSet)}",
            ReviewScope.CommitSet when string.IsNullOrWhiteSpace(changeSet.Base) =>
                $"the step commits up to {ReviewPackageText.ShortSha(changeSet.HeadCommit)} contain no net file changes{narrowed}{WorktreeEmptyNote(changeSet)}",
            ReviewScope.CommitSet =>
                $"the step commits {ReviewPackageText.ShortSha(changeSet.Base)}..{ReviewPackageText.ShortSha(changeSet.HeadCommit)} contain no net file changes{narrowed}{WorktreeEmptyNote(changeSet)}",
            _ => string.IsNullOrWhiteSpace(changeSet.Base)
                || string.Equals(changeSet.Base, changeSet.HeadCommit, StringComparison.Ordinal)
                ? $"the branch and the uncommitted tree contain no change{narrowed}"
                : $"the branch and the uncommitted tree against {ReviewPackageText.ShortSha(changeSet.Base)} contain no change{narrowed}",
        };
    }

    private static string CommitCount(int count) =>
        count == 1 ? "1 commit" : count.ToString(CultureInfo.InvariantCulture) + " commits";

    private static string WorktreeEmptyNote(ReviewChangeSet changeSet) =>
        changeSet.WorktreePaths.Count > 0
            ? " (nor the working-tree changes in " + string.Join(", ", changeSet.WorktreePaths) + ")"
            : string.Empty;

    /// <summary>
    /// The way out of an empty scope review: name the range differently instead of leaving the caller stuck on "nothing to
    /// review". Empty when the scope was already explicit enough that only a different target helps.
    /// </summary>
    private static string EmptyPointer(ReviewChangeSet changeSet) => changeSet.Scope switch
    {
        ReviewScope.Uncommitted =>
            " If the work is already committed, pass review.commit, review.base + review.to, or review.steps, or omit review.uncommitted to review the branch.",
        ReviewScope.Branch =>
            " If those commits already landed, review them by scope: pass review.commit, review.base + review.to, or review.steps.",
        _ => string.Empty,
    };

    /// <summary>One key per plan/session and worktree, so every review entry point serializes on the same gate.</summary>
    private static string PlanKey(string sessionId, string workingDirectory) =>
        sessionId + "\u001f" + ReviewWorkspaceLock.NormalizeKey(workingDirectory);

    /// <summary>
    /// A callback that runs at most once, whatever order the end paths reach it in: a review ends in its report hook, but the
    /// same run can also end before it started (a refusal, an unreadable change set, a cancelled start) - and the plan gate
    /// must not be released twice for one review.
    /// </summary>
    private static Action Once(Action? action)
    {
        if (action is null)
        {
            return static () => { };
        }

        var fired = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref fired, 1) == 0)
            {
                action();
            }
        };
    }
}

/// <summary>How a finished review ended, as the one notice a window shows for it reads it. Only <see cref="Finished"/> has a verdict; the other three are the early ends that used to leave a person wondering whether anything had happened, and none of them is an approval.</summary>
public enum ReviewCompletionStatus
{
    /// <summary>The reviewer read the change set and answered with a valid report block.</summary>
    Finished = 0,

    /// <summary>The reviewer was stopped before it finished, so it has no verdict; a report block it wrote early is not one.</summary>
    Stopped = 1,

    /// <summary>The review could not be run to a verdict: the change set was unreadable, the start was refused, or the reviewer returned nothing.</summary>
    Failed = 2,

    /// <summary>There was nothing to review, so no reviewer was started at all.</summary>
    NothingToReview = 3,

    /// <summary>
    /// The reviewer's report block approved, but reviewer findings of the same step were still open: the approval is not
    /// settled and was not recorded in the ledger.
    /// </summary>
    ApproveBlocked = 4,
}

/// <summary>
/// One finished review, as the host's window hears about it: which session and step (empty for a review of the branch rather
/// than a step), how it ended, and the verdict it reached. <see cref="Verdict"/> is <see cref="ReviewVerdict.Unstructured"/>
/// whenever <see cref="Status"/> is neither <see cref="ReviewCompletionStatus.Finished"/> nor
/// <see cref="ReviewCompletionStatus.ApproveBlocked"/> - the status is what tells those apart.
/// </summary>
public sealed record ReviewCompletion(
    string SessionId,
    string? StepId,
    ReviewCompletionStatus Status,
    ReviewVerdict Verdict,
    string? Detail = null);
