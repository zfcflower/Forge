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
/// its own "it is running" line - the tool's line speaks to a model, the host's to a window.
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
/// reviewer's events go. The runner adds what its callers must not each decide (the delta base, the worktree fingerprint, the
/// ledger's pending mark), so a model's review and the host's starter cannot drift apart.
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
    /// Called exactly once when this review is over - its report has been shaped and is being handed over, or it never
    /// started at all - so a queued caller can advance to its next target. Null counts nothing.
    /// </summary>
    public Action? OnEnded { get; init; }

    /// <summary>
    /// The model and thinking step this one review runs on, when its caller names one (a <c>spawn_agent</c> override). Null
    /// keeps the Reviewer kind's definition, which the scheduler resolves from the host's current definitions - so a settings
    /// change reaches the next review without a rebuild. Auto-reuse only matches an earlier reviewer running on the exact
    /// same effective settings.
    /// </summary>
    public ModelSettings? Model { get; init; }

    /// <summary>Finished Reviewer agent id to resume explicitly across the review pipeline (optional).</summary>
    public string? ResumeId { get; init; }

    /// <summary>Whether this spawn may auto-reuse an idle matching Reviewer within the reuse window (false when <c>fresh: true</c>).</summary>
    public bool AllowAutoReuse { get; init; } = true;

    /// <summary>
    /// True for a person/host-triggered step review (the Review button, Review All, automatic re-review): on request changes
    /// with a live auto-fix budget the fix package is delivered to the session, and a failed delivery rolls the optimistic
    /// round back to terminal with the findings kept as drafts. False for a model's <c>spawn_agent</c> review, whose report is
    /// delivered to the model instead.
    /// </summary>
    public bool DeliverFix { get; init; }

    /// <summary>A pending mark already reserved by the queued starter, so the step reads as checking the moment it is queued.</summary>
    internal string? PendingToken { get; init; }
}

/// <summary>
/// One review from change set to verdict, beyond what its caller settles: renders the package, starts the read-only
/// <c>Reviewer</c> in the background, and when the report arrives parses it, stores the findings, records the ledger entry and
/// the conclusion, and hands the parent a shaped report. It is the same run whether a model asked for it (<c>spawn_agent</c>'s
/// Reviewer kind) or a person did (the host's starter) - the difference stays in the callers, which is what keeps the review
/// entry from growing a second, slightly different copy of this.
/// <para>A review started from a tool call belongs to the session's background, not to the turn: nothing here is linked to the
/// caller's token once the reviewer is read, and the report arrives through
/// <see cref="SubAgentScheduler.BackgroundReports"/> whenever the reviewer ends. A user/host-started step review
/// (<see cref="ReviewRunRequest.DeliverFix"/>) instead delivers a fix package on request changes, rolling its optimistic
/// round back to terminal and findings to drafts when delivery fails.</para>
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

    // One review per plan/session at a time, shared by the model Reviewer path, the review panel and automatic re-review.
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
    private readonly Func<ReviewFixPackage, CancellationToken, ValueTask<bool>>? deliverFix;
    private readonly IAdoptedCommitSource? adoptedCommits;

    /// <param name="scheduler">Runs the read-only Reviewer sub-agent.</param>
    /// <param name="changeSets">The git side of the review (Core has no git).</param>
    /// <param name="todos">The checklist, when the host has one; a step review needs it.</param>
    /// <param name="conclusions">Where each finished review is recorded; null records nothing.</param>
    /// <param name="ledger">Where a step review's verdict is recorded, and where its last one is read from for a delta re-review; null = nothing is recorded or read.</param>
    /// <param name="fixPolicy">The auto-fix loop settings, read on every result; null = <see cref="ReviewFixPolicy.Default"/> (auto-fix off, three-round cap).</param>
    /// <param name="findingWriter">Where the reviewer's structured findings are stored as review comments of the session; null stores none, which leaves the report and the verdict exactly as they were before findings were stored.</param>
    /// <param name="guideWriter">Where the reviewer's summary and suggested reading order are stored for the next person who opens this review; null stores no guide, which leaves the report and the verdict unchanged.</param>
    /// <param name="openFindings">Reads the step's still-open reviewer findings, so an approving report that leaves earlier findings open is reported as not settled and does not record the approval; null treats every approval as settled.</param>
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
        Func<ReviewFixPackage, CancellationToken, ValueTask<bool>>? deliverFix = null,
        IAdoptedCommitSource? adoptedCommits = null)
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
        this.deliverFix = deliverFix;
        this.adoptedCommits = adoptedCommits;
    }

    internal IAdoptedCommitSource? AdoptedCommits => adoptedCommits;

    /// <summary>Whether a finished step review's findings are stored as review comments at all (the tool's start line says so).</summary>
    public bool RecordsFindings => findingWriter is not null;

    /// <summary>
    /// The request a review of an explicit scope runs with: no checklist step, so no ledger entry and no automatic re-review
    /// - the scope is the range the caller named (branch, uncommitted tree, one commit, a commit range, or a step's commits),
    /// so a scope review and a step review read one change set through one construction path.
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
        if (stepCommits.Count > 0)
        {
            return new ReviewChangeSetRequest
            {
                WorkingDirectory = workingDirectory,
                SessionId = sessionId,
                Scope = new ReviewScope.CommitSet(stepCommits),
                Paths = paths ?? [],
            };
        }

        IReadOnlyList<string> narrowed;
        if (paths is { Count: > 0 })
        {
            narrowed = paths;
        }
        else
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

            narrowed = changePaths;
        }

        return new ReviewChangeSetRequest
        {
            WorkingDirectory = workingDirectory,
            SessionId = sessionId,
            Scope = new ReviewScope.Branch(),
            NarrowToSession = true,
            Paths = narrowed,
        };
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
        var gateHeld = 0;
        var originalEnded = Once(request.OnEnded);
        var ended = Once(() =>
        {
            if (Interlocked.Exchange(ref gateHeld, 0) == 1)
            {
                planGate!.Release();
            }

            originalEnded();
        });
        var running = false;
        string? token = null;
        try
        {
            // Atomically reserve the pending slot before any async work (delta lookup, git diff) so two
            // concurrent calls for the same (session, step) cannot both slip past a check-then-act window.
            if (request.Step is { } pendingStep && ledger is not null)
            {
                if (request.PendingToken is { Length: > 0 } reserved)
                {
                    token = reserved;
                }
                else
                {
                    token = Guid.NewGuid().ToString("n");
                    if (!ledger.TryReserveReviewPending(
                            context.SessionId,
                            pendingStep.Id,
                            token,
                            reportsToConversation: !request.DeliverFix))
                    {
                        token = null;
                        // Only a model's own spawn reports its verdict back here as a background-result; a host-started review
                        // (the plan's review, Review All, the automatic re-review after a fix commit) records it in the plan and
                        // review panel and suppresses the conversation report, so telling the model to wait for one would
                        // leave it waiting for a message that never arrives.
                        var reportsHere = ledger.TryGetReviewPending(context.SessionId, pendingStep.Id, out var pendingReview)
                            && pendingReview.ReportsToConversation;
                        var reserveRefusal = reportsHere
                            ? $"Step '{pendingStep.Id}' already has a review in flight. Wait for its `<background-result kind=\"subagent\">` report before starting another review."
                            : $"Step '{pendingStep.Id}' already has a review in flight that the host started (the plan's review or the automatic re-review after the step's commit): its verdict lands in the plan and review panel, not in this conversation, so no `<background-result kind=\"subagent\">` report will arrive here. Do not wait for one; check the step's review state before starting another review.";
                        return new ReviewRunResult(ReviewRunStatus.Failed, reserveRefusal);
                    }
                }
            }

            // A step review needs a step change set (a commit or changed-path artifact). Without one the request would fall
            // through to a branch review, so refuse it before reading anything (ThinkRail's reviewableItem guard).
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

            // Reviews of one plan are serialized across every entry point; a different step queues behind the active one
            // instead of starting a second provider stream or being dropped as busy.
            planGate = planGates.GetOrAdd(PlanKey(context.SessionId, context.WorkingDirectory), static _ => new SemaphoreSlim(1, 1));
            await planGate.WaitAsync(ct).ConfigureAwait(false);
            Interlocked.Exchange(ref gateHeld, 1);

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

            // An empty change set is no change set at all: git can still list commits (an empty commit, a net-zero
            // range, a path filter that removed every change), so the changed paths decide, not the commit list.
            if (changeSet.Files.Count == 0)
            {
                // A step with no change set is not reviewable (ThinkRail refuses it rather than recording a verdict). A delta
                // review that found no new changes is the exception: its earlier verdict stands and nothing new is recorded.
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
                        shapeReport: outcome => ReviewReportAsync(
                            context, request.Step, changeSet, token, outcome, ended, request.DeliverFix, request.ParentAgentId),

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
        var uncommittedSteps = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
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
            }
            else
            {
                var added = false;
                foreach (var artifact in step.Artifacts ?? [])
                {
                    if (artifact.Kind == TodoArtifactKind.Change
                        && !string.IsNullOrWhiteSpace(artifact.Value)
                        && seenPaths.Add(artifact.Value.Trim()))
                    {
                        paths.Add(artifact.Value.Trim());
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
            return (changeSet with { Scope = new ReviewScope.CommitSet(commits), NarrowToSession = false }, covered, null);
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

    internal ITodoStore? Todos => todos;

    internal StepReviewLedger? Ledger => ledger;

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

        // Multi-commit watermark delta (ThinkRail reviewedShas): when the step has new commits not yet in ReviewedShas,
        // review only those unreviewed commits.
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

    /// <summary>
    /// What the parent session reads when the reviewer ends, and the one place a review leaves its traces: the pending mark is
    /// dropped, the step ledger (what the gate reads) and the conclusion store are written - all before the report lands - so a
    /// step can never be marked done on a verdict only the model has read. The text has the shape the tool result itself used to
    /// have: the verdict head line, what was reviewed and the next step, then the reviewer's own words.
    /// </summary>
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
        Action ended,
        bool requestDeliverFix,
        string parentAgentId)
    {
        try
        {
            // A review whose mark is gone lost the right to record a verdict: the step was forgotten (left done, reopened, removed)
            // while this review was still reading, so its late approve must not pass for a review of that work.
            var ownsStep = token is null || step is null || ledger is null || ledger.TryCompleteReview(context.SessionId, step.Id, token);

            if (outcome.IsError)
            {
                var failed = "The review ended without a verdict: " + outcome.Text;
                await RecordAsync(context, step, changeSet, ReviewConclusionOutcome.Failed, failed)
                    .ConfigureAwait(false);
                ended();
                NotifyCompleted(context, step, ReviewCompletionStatus.Failed, ReviewVerdict.Unstructured, failed);
                return requestDeliverFix ? null : "The review could not be run to a verdict: " + outcome.Text;
            }

            if (outcome.Stopped)
            {
                // A stopped reviewer's partial text can already hold a report block it wrote before it read everything (or one
                // quoted from its instructions); reading it would turn an unfinished review into an approval.
                await RecordAsync(context, step, changeSet, ReviewConclusionOutcome.Stopped, outcome.Text).ConfigureAwait(false);
                ended();
                NotifyCompleted(context, step, ReviewCompletionStatus.Stopped, ReviewVerdict.Unstructured, outcome.Text);
                if (requestDeliverFix)
                {
                    return null;
                }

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

            // A finding is sent only when the review hands the step back to the worker for an automatic fix round. With
            // auto-fix off or the round budget spent, findings stay drafts for the user to resolve or dismiss (ThinkRail).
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
                && (!requestDeliverFix || deliverFix is not null)
                && policy.AutoFix
                && (step is null || (reviewRound != StepReviewLedger.TerminalRounds && reviewRound <= Math.Max(1, policy.MaxRounds)));
            var sentFindings = autoFixAllowed;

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

            // The findings land before the verdict is recorded: a step marked done on this report has to see the findings the same
            // review left open, or the gate would pass it before the panel shows what the reviewer found. Filing is all-or-nothing
            // and a failure cancels the review before any round, guide or fix request can be recorded (ThinkRail). A step
            // forgotten while the reviewer read records nothing, the same rule its verdict follows. An approval's advisory
            // findings stay in the report and are not filed as open comments; branch reviews store their findings as branch-level
            // notes in the same panel.
            var findings = FindingsRecord.None;
            string? findingsNote = null;
            if (readable)
            {
                if (ownsStep)
                {
                    if (verdict != ReviewVerdict.Approve || step is null)
                    {
                        findings = await RecordFindingsAsync(context, step, changeSet, report, sentFindings).ConfigureAwait(false);
                        if (findings.Error is { } findingsError)
                        {
                            var failed = "The review could not record its findings: " + findingsError;
                            ForgeLog.Warn("review", failed);
                            await RecordAsync(context, step, changeSet, ReviewConclusionOutcome.Failed, failed).ConfigureAwait(false);
                            ended();
                            NotifyCompleted(context, step, ReviewCompletionStatus.Failed, ReviewVerdict.Unstructured, failed);
                            return requestDeliverFix ? null : failed;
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

            // Only a settled step review feeds the completion gate, under the step it reviewed: an invalid report or an
            // approval-blocked verdict has no settled verdict to record, and the empty change set returned above started no review.
            var round = 0;
            if (ownsStep && step is not null && ledger is not null && readable && !approveBlocked)
            {
                // Stored rounds are loaded first so the count keeps growing across a restart instead of starting over.
                // Not cancellable: the reviewer already finished, and a stopped turn must not make its verdict disappear.
                await ledger.EnsureLoadedAsync(context.SessionId, CancellationToken.None).ConfigureAwait(false);
                var reviewedShas = new List<string>(changeSet.Commits.Count + 1);
                // changeSet.Commits is newest-first; store ReviewedShas chronologically (oldest -> newest).
                for (var index = changeSet.Commits.Count - 1; index >= 0; index--)
                {
                    reviewedShas.Add(changeSet.Commits[index].Sha);
                }

                ledger.Record(context.SessionId, step.Id, verdict, changeSet.HeadCommit, reviewedShas);
                round = ledger.Rounds(context.SessionId, step.Id);
                if (verdict == ReviewVerdict.RequestChanges && !autoFixAllowed)
                {
                    ledger.MarkTerminal(context.SessionId, step.Id);
                    // A per-round cap keeps its "beyond the limit" wording; any other blocked auto-fix (off, no writer) is
                    // terminal from the first round and must not read as a live fix instruction.
                    if (round <= Math.Max(1, policy.MaxRounds))
                    {
                        round = StepReviewLedger.TerminalRounds;
                    }
                }
            }

            var fixDeliveryFailed = false;
            string? failureDetail = null;
            if (requestDeliverFix && deliverFix is not null && step is not null && autoFixAllowed)
            {
                var fixText = ReviewFixPackageText.Build(step, changeSet, report, findings.Recorded);
                bool delivered;
                try
                {
                    delivered = await deliverFix(
                            new ReviewFixPackage(context.SessionId, parentAgentId, step.Id, fixText),
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn("review", $"the fix request for step '{step.Id}' could not be delivered: {exception.Message}");
                    delivered = false;
                }

                if (delivered)
                {
                    if (ownsStep)
                    {
                        ended();
                        NotifyCompleted(context, step, ReviewCompletionStatus.Finished, verdict);
                    }

                    // The fix package is the worker-facing message of a button-path review; the generic reviewer report
                    // would deliver the same findings twice and start a second turn.
                    return null;
                }

                if (findings.Recorded is { Count: > 0 } recorded && findingWriter is not null)
                {
                    try
                    {
                        await findingWriter
                            .RestoreDraftsAsync(recorded.Select(static finding => finding.Id).ToArray(), CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        ForgeLog.Warn("review", $"findings of step '{step.Id}' could not be rolled back to drafts: {exception.Message}");
                    }
                }

                ledger?.MarkTerminal(context.SessionId, step.Id);
                round = StepReviewLedger.TerminalRounds;
                fixDeliveryFailed = true;
                failureDetail = "The fix request could not be delivered to the session; the findings stay in Review as drafts.";
                findingsNote = string.IsNullOrWhiteSpace(findingsNote) ? failureDetail : findingsNote + " " + failureDetail;
            }

            if (ownsStep && step is not null)
            {
                // Release the plan gate before announcing completion so any listener (such as an auto re-review or the next
                // queued target) never races the release. `ended` is once-only.
                ended();
                // One signal per finished step review, after the ledger is written: the window turns it into a notice, and a
                // notice that arrives before the verdict would be reporting the wrong round.
                var completionStatus = approveBlocked
                    ? ReviewCompletionStatus.ApproveBlocked
                    : !readable || fixDeliveryFailed
                        ? ReviewCompletionStatus.Failed
                        : ReviewCompletionStatus.Finished;
                var completionVerdict = !readable || fixDeliveryFailed
                    ? ReviewVerdict.Unstructured
                    : verdict;
                var completionDetail = fixDeliveryFailed ? failureDetail : !readable ? reportError : null;
                NotifyCompleted(context, step, completionStatus, completionVerdict, completionDetail);
            }

            if (requestDeliverFix)
            {
                // A button/auto review never wakes the worker with a generic reviewer report, whatever its outcome: the
                // plan/review state and completion notice carry it (plus the fix package when one was sent).
                return null;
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
                approveBlocked ? open.Count : 0,
                openFindingsError,
                step is not null,
                step is not null && AdoptedCommitItem.TryParseId(step.Id, out _)));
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

            return builder.ToString();
        }
        finally
        {
            // The review is over the moment its report is shaped: the caller's slot is free before the delivery even starts, so
            // the next review of the same directory is not refused for a run that has already ended.
            ended();
        }
    }

    /// <summary>
    /// Stores the reviewer's structured findings, so they reach the review panel and the gate's open-findings condition.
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
        ReviewReport report,
        bool sent)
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
                .RecordAsync(context.SessionId, step?.Id, changeSet.WorkingDirectory, requested, reviewedSha, sent, CancellationToken.None)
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
        step.CommitId is null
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
                $"the {CommitCount(changeSet.Commits.Count)} contain no net file changes{narrowed}",
            ReviewScope.CommitSet when string.IsNullOrWhiteSpace(changeSet.Base) =>
                $"the step commits up to {ReviewPackageText.ShortSha(changeSet.HeadCommit)} contain no net file changes{narrowed}",
            ReviewScope.CommitSet =>
                $"the step commits {ReviewPackageText.ShortSha(changeSet.Base)}..{ReviewPackageText.ShortSha(changeSet.HeadCommit)} contain no net file changes{narrowed}",
            _ => string.IsNullOrWhiteSpace(changeSet.Base)
                || string.Equals(changeSet.Base, changeSet.HeadCommit, StringComparison.Ordinal)
                ? $"the branch and the uncommitted tree contain no change{narrowed}"
                : $"the branch and the uncommitted tree against {ReviewPackageText.ShortSha(changeSet.Base)} contain no change{narrowed}",
        };
    }

    private static string CommitCount(int count) =>
        count == 1 ? "1 commit" : count.ToString(CultureInfo.InvariantCulture) + " commits";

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
        sessionId + "\u001f" + Path.TrimEndingDirectorySeparator(workingDirectory.Trim());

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
