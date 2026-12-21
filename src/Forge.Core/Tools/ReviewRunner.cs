using System.Globalization;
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
    bool Resumed = false);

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

    /// <summary>
    /// Take the worktree fingerprint before the change set is read and bind the verdict to it, which is what the step gate
    /// compares later. A review narrowed with <c>paths</c> saw only part of that worktree, so its caller leaves this false.
    /// </summary>
    public bool BindToTree { get; init; }

    /// <summary>The session asking for the review: the ledger key of a step review, and the session its report lands in.</summary>
    public required ToolContext Context { get; init; }

    /// <summary>The agent the reviewer is spawned under, which is what its report names as the parent.</summary>
    public required string ParentAgentId { get; init; }

    /// <summary>Fallback destination of the reviewer's events; the host's session seam takes them first when it has one.</summary>
    public required IAgentEventSink Sink { get; init; }

    /// <summary>
    /// Called exactly once when this review is over - its report has been shaped and is being handed over, or it never
    /// started at all - so a caller that allows one review per working directory can release its slot. Null counts nothing.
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
}

/// <summary>
/// One review from change set to verdict, beyond what its caller settles: renders the package, starts the read-only
/// <c>Reviewer</c> in the background, and when the report arrives parses it, stores the findings, records the ledger entry and
/// the conclusion, and hands the parent a shaped report. It is the same run whether a model asked for it (<c>spawn_agent</c>'s
/// Reviewer kind) or a person did (the host's starter) - the difference stays in the callers, which is what keeps the review
/// entry from growing a second, slightly different copy of this.
/// <para>A review started from a tool call belongs to the session's background, not to the turn: nothing here is linked to the
/// caller's token once the reviewer is read, and the report arrives through
/// <see cref="SubAgentScheduler.BackgroundReports"/> whenever the reviewer ends.</para>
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

    private readonly SubAgentScheduler scheduler;
    private readonly IReviewChangeSetSource changeSets;
    private readonly ITodoStore? todos;
    private readonly Func<ReviewPackageLimits>? limits;
    private readonly IReviewConclusionStore? conclusions;
    private readonly StepReviewLedger? ledger;
    private readonly Func<ReviewFixPolicy>? fixPolicy;
    private readonly IStepChangeProbe? changeProbe;
    private readonly IReviewFindingWriter? findingWriter;
    private readonly IReviewGuideWriter? guideWriter;
    private readonly Action<ReviewCompletion>? reviewCompleted;
    private readonly IReviewFindings? openFindings;

    /// <param name="scheduler">Runs the read-only Reviewer sub-agent.</param>
    /// <param name="changeSets">The git side of the review (Core has no git).</param>
    /// <param name="todos">The checklist, when the host has one; a step review needs it.</param>
    /// <param name="limits">Reads how much of a change set the package carries.</param>
    /// <param name="conclusions">Where each finished review is recorded; null records nothing.</param>
    /// <param name="ledger">Where a step review's verdict is recorded for the step completion gate, and where its last one is read from for a delta re-review; null = nothing is recorded or read.</param>
    /// <param name="fixPolicy">The auto-fix loop settings, read on every result; null = the default wording without a round limit.</param>
    /// <param name="changeProbe">Takes the worktree fingerprint a step review's verdict is bound to; null = the verdict carries none, which the step gate never accepts.</param>
    /// <param name="findingWriter">Where the reviewer's structured findings are stored as review comments of the session; null stores none, which leaves the report and the verdict exactly as they were before findings were stored.</param>
    /// <param name="guideWriter">Where the reviewer's summary and suggested reading order are stored for the next person who opens this review; null stores no guide, which leaves the report and the verdict unchanged.</param>
    /// <param name="openFindings">Reads the step's still-open blocking/major findings, so an approving report that leaves earlier findings open is reported as not settled and does not record the approval; null treats every approval as settled.</param>
    public ReviewRunner(
        SubAgentScheduler scheduler,
        IReviewChangeSetSource changeSets,
        ITodoStore? todos = null,
        Func<ReviewPackageLimits>? limits = null,
        IReviewConclusionStore? conclusions = null,
        StepReviewLedger? ledger = null,
        Func<ReviewFixPolicy>? fixPolicy = null,
        IStepChangeProbe? changeProbe = null,
        IReviewFindingWriter? findingWriter = null,
        IReviewGuideWriter? guideWriter = null,
        Action<ReviewCompletion>? reviewCompleted = null,
        IReviewFindings? openFindings = null)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(changeSets);
        this.scheduler = scheduler;
        this.changeSets = changeSets;
        this.todos = todos;
        this.limits = limits;
        this.conclusions = conclusions;
        this.ledger = ledger;
        this.fixPolicy = fixPolicy;
        this.changeProbe = changeProbe;
        this.findingWriter = findingWriter;
        this.guideWriter = guideWriter;
        this.reviewCompleted = reviewCompleted;
        this.openFindings = openFindings;
    }

    /// <summary>Whether a finished step review's findings are stored as review comments at all (the tool's start line says so).</summary>
    public bool RecordsFindings => findingWriter is not null;

    /// <summary>
    /// The request a review of the session's current work runs with: the branch plus the uncommitted tree, no step, so no
    /// ledger entry and no gate to answer. <c>spawn_agent</c> builds it when its Reviewer kind carries no <c>review.stepId</c>,
    /// so a model's branch review reads one change set through one construction path.
    /// </summary>
    /// <param name="context">The session asking for the review; the change set is read in its working directory.</param>
    /// <param name="parentAgentId">The agent the reviewer is spawned under, which is what its report names as the parent.</param>
    /// <param name="sink">Fallback destination of the reviewer's events; the host's session seam takes them first when it has one.</param>
    /// <param name="intent">What the change is supposed to do: the tool's <c>task</c> argument.</param>
    /// <param name="focus">What the caller wants concentrated on; null leaves the reviewer undirected.</param>
    /// <param name="againstBase">Commit or ref to review against; null means the repository's default branch.</param>
    /// <param name="paths">Limits the change set to these paths; null or empty means the whole change set.</param>
    public static ReviewRunRequest BranchReview(
        ToolContext context,
        string parentAgentId,
        IAgentEventSink sink,
        string intent,
        string? focus = null,
        string? againstBase = null,
        IReadOnlyList<string>? paths = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(parentAgentId);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentException.ThrowIfNullOrWhiteSpace(intent);
        return new ReviewRunRequest
        {
            Brief = new ReviewBrief(intent, Focus: focus),
            ChangeSet = new ReviewChangeSetRequest
            {
                WorkingDirectory = context.WorkingDirectory,
                SessionId = context.SessionId,
                Base = againstBase,
                Paths = paths ?? [],
            },
            Step = null,
            // A review without a step binds nothing: there is no gate to answer, so the worktree fingerprint the step
            // path takes would be a probe nobody reads.
            BindToTree = false,
            Context = context,
            ParentAgentId = parentAgentId,
            Sink = sink,
        };
    }

    /// <summary>
    /// The request a review of one checklist step runs with: the step's own commit when it has one, otherwise the branch
    /// plus the uncommitted tree, with the step itself so the runner reserves its pending mark, reads the delta since the
    /// last review and records the verdict the completion gate reads. <paramref name="paths"/> narrows the change set and
    /// therefore drops the worktree binding: a review that saw part of the tree cannot certify all of it.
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
        var narrowed = paths ?? [];
        var stepCommits = step.AllCommitIds();
        return new ReviewRunRequest
        {
            Brief = StepBrief(step, focus, intent),
            ChangeSet = new ReviewChangeSetRequest
            {
                WorkingDirectory = context.WorkingDirectory,
                SessionId = context.SessionId,
                Commit = stepCommits.Count == 1 ? stepCommits[0] : null,
                Commits = stepCommits,
                Paths = narrowed,
            },
            Step = step,
            // Only a review of the whole worktree can certify it: a path-filtered review saw part of the content, so its
            // verdict carries no fingerprint and the completion gate never accepts it.
            BindToTree = narrowed.Count == 0,
            Context = context,
            ParentAgentId = parentAgentId,
            Sink = sink,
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
            .Append(started.Resumed ? ", keeping prior context) is reading " : ") is reading ");
        if (string.IsNullOrWhiteSpace(changeSet.HeadCommit))
        {
            builder.Append("the change set (HEAD is unknown)");
        }
        else
        {
            builder.Append(changeSet.Files.Count == 1 ? "1 file" : changeSet.Files.Count + " files")
                .Append(" at ").Append(ReviewPackageText.ShortSha(changeSet.HeadCommit));
            if (!string.IsNullOrWhiteSpace(changeSet.Base))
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
                .Append(" cannot be marked done before that report is here: the completion gate reads the verdict from it.");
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
        var ended = Once(request.OnEnded);
        var context = request.Context;
        var running = false;
        string? token = null;
        try
        {
            // Atomically reserve the pending slot before any async work (delta lookup, tree probe, git diff) so two
            // concurrent calls for the same (session, step) cannot both slip past a check-then-act window.
            if (request.Step is { } pendingStep && ledger is not null)
            {
                token = Guid.NewGuid().ToString("n");
                if (!ledger.TryReserveReviewPending(context.SessionId, pendingStep.Id, token))
                {
                    token = null;
                    return new ReviewRunResult(
                        ReviewRunStatus.Failed,
                        $"Step '{pendingStep.Id}' already has a review in flight. Wait for its `<background-result kind=\"subagent\">` report before starting another review.");
                }
            }

            // The fingerprint covers what the session may commit and is taken before the change set is read, so an edit
            // landing in between is never inside the fingerprint without being in the diff.
            var tree = request.BindToTree ? await TakeTreeAsync(context, ct).ConfigureAwait(false) : null;
            if (token is not null)
            {
                ledger!.UpdateReviewPendingTree(context.SessionId, request.Step!.Id, token, tree);
            }

            var (brief, wanted, deltaFrom) = await WithDeltaAsync(request, tree, ct).ConfigureAwait(false);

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
                     && wanted.FromTree is null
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

            if (changeSet.Files.Count == 0 && changeSet.Commits.Count == 0 && changeSet.DiffText.Length == 0)
            {
                // The gate can ask for a review of a worktree whose content differs from the step's baseline although the change
                // set is empty (edits made and undone, a file touched back to its old bytes). Nothing is left for a reviewer to judge,
                // so the empty set is recorded as the approval of this fingerprint; otherwise the step could never be marked done.
                // A delta review is the exception: it covers only what changed since the last one, so an empty delta says nothing
                // about that work - the verdict it already recorded does, and a second one could only turn a request into a pass.
                var step = request.Step;
                if (deltaFrom is null && step is not null && ledger is not null && tree is not null)
                {
                    await ledger.EnsureLoadedAsync(context.SessionId, CancellationToken.None).ConfigureAwait(false);
                    ledger.Record(context.SessionId, step.Id, ReviewVerdict.Approve, changeSet.HeadCommit, tree);
                }

                var nothing = $"Nothing to review: {DescribeEmpty(changeSet, wanted.Commit is not null)}. No reviewer was started.";
                if (deltaFrom is not null)
                {
                    nothing += " Its last recorded verdict stands: nothing changed since " + ReviewPackageText.ShortSha(deltaFrom) + ".";
                }

                NotifyCompleted(context, step, ReviewCompletionStatus.NothingToReview, ReviewVerdict.Unstructured, nothing);
                return new ReviewRunResult(ReviewRunStatus.NothingToReview, nothing, changeSet);
            }

            var package = ReviewPackageText.Render(brief, changeSet, limits?.Invoke());

            SubAgentScheduler.BackgroundSpawn started;
            try
            {
                started = await scheduler
                    .StartBackgroundAsync(
                        ReviewerKind,
                        package.Text,
                        resumeId: request.ResumeId,
                        context,
                        request.Sink,
                        request.ParentAgentId,
                        shapeReport: outcome => ReviewReportAsync(
                            context, request.Step, changeSet, package, tree, token, outcome, ended),

                        model: request.Model,

                        // The slot goes back on the scheduler's own completion path too: a run cancelled before it shaped a
                        // report never reaches the hook above, and a caller counting "one review per directory" would sit on a
                        // busy answer forever. `ended` is once-only, so whichever path fires first releases it.
                        onCompleted: ended,
                        allowAutoReuse: request.AllowAutoReuse,
                        ct: ct)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Whatever ended the start, no reviewer is running: the mark must not outlive this call, or the gate would refuse
                // the step forever waiting for a report that will never come.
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
                Resumed: !string.IsNullOrWhiteSpace(request.ResumeId) || started.Reused);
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
    /// The one checklist item with this id, or null when the store has none or there is no store at all. Both callers resolve
    /// their step the same way and word their own answer to a missing one.
    /// </summary>
    public async ValueTask<TodoItem?> FindStepAsync(string sessionId, string id, CancellationToken ct)
    {
        if (todos is null)
        {
            return null;
        }

        var items = await todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        for (var index = 0; index < items.Count; index++)
        {
            if (string.Equals(items[index].Id, id, StringComparison.Ordinal))
            {
                return items[index];
            }
        }

        return null;
    }

    /// <summary>Whether this runner can resolve a checklist step at all (its host has a todo store).</summary>
    public bool HasChecklist => todos is not null;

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
        return new ReviewBrief(
            WithCommitNote(intent ?? "Finish the checklist step: " + step.Title, step),
            step.Title,
            step.Note,
            step.Summary,
            step.Verification,
            focus);
    }

    /// <summary>
    /// The change set this review reads, rebased on the last review of the same step: an uncommitted step with both the
    /// previously reviewed snapshot tree and <paramref name="currentTree"/> takes the tree-to-tree delta between them;
    /// otherwise a step whose last review recorded a commit diffs from that commit to the working tree. Without a usable
    /// baseline, the review reads the full step change set.
    /// </summary>
    private async ValueTask<(ReviewBrief Brief, ReviewChangeSetRequest ChangeSet, string? DeltaFrom)> WithDeltaAsync(
        ReviewRunRequest request,
        string? currentTree,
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
                request.ChangeSet with
                {
                    Commit = unreviewed.Count == 1 ? unreviewed[0] : null,
                    Commits = unreviewed,
                    Base = null,
                },
                watermark);
        }

        if (string.IsNullOrWhiteSpace(step.CommitId)
            && !string.IsNullOrWhiteSpace(last.Tree)
            && !string.IsNullOrWhiteSpace(currentTree))
        {
            var fromTree = last.Tree.Trim();
            return (
                request.Brief with { Focus = TreeDeltaRereviewFocus(request.Brief.Focus, fromTree) },
                request.ChangeSet with { Commit = null, Commits = [], Base = null, FromTree = fromTree, ToTree = currentTree.Trim() },
                fromTree);
        }

        if (string.IsNullOrWhiteSpace(last.CommitId))
        {
            return (request.Brief, request.ChangeSet, null);
        }

        var from = last.CommitId.Trim();
        return (
            request.Brief with { Focus = RereviewFocus(request.Brief.Focus, from) },

            // Range form, not a commit: the delta runs from the reviewed commit to the working tree, so the step's own commit
            // is not what is reviewed again (and a request carrying both would be read as the single-commit form, which ignores
            // the base and would silently review the same commit a second time).
            request.ChangeSet with { Commit = null, Commits = [], Base = from },
            from);
    }

    /// <summary>The sentence for a delta whose base no longer resolves: the review reads everything again, and says why.</summary>
    private static string BaseLostFocus(string? focus, string baselineId)
    {
        var line = "RE-REVIEW BASE LOST: the prior review baseline (" + ReviewPackageText.ShortSha(baselineId)
            + ") no longer resolves, so this review covers the whole change set again.";
        return string.IsNullOrWhiteSpace(focus) ? line : string.Concat(focus.TrimEnd(), Environment.NewLine, line);
    }

    /// <summary>The sentence the reviewer reads when re-reviewing an uncommitted step via snapshot tree delta.</summary>
    private static string TreeDeltaRereviewFocus(string? focus, string treeSha)
    {
        var line = "RE-REVIEW: only what changed since reviewed snapshot " + ReviewPackageText.ShortSha(treeSha)
            + " is new; earlier findings that are already resolved stay closed.";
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

    private async ValueTask<string> ReviewReportAsync(
        ToolContext context,
        TodoItem? step,
        ReviewChangeSet changeSet,
        ReviewPackageBuild package,
        string? tree,
        string? token,
        SubAgentOutcome outcome,
        Action ended)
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

            // The findings land before the verdict is recorded: a step marked done on this report has to see the findings the same
            // review left open, or the gate would pass it before the panel shows what the reviewer found. A step forgotten while
            // the reviewer read records nothing, the same rule its verdict follows. Branch reviews store their findings as
            // branch-level notes in the same panel.
            var findings = FindingsRecord.None;
            string? findingsNote = null;
            string? guideNote = null;
            if (readable)
            {
                guideNote = await RecordGuideAsync(context, step, changeSet, report.Guide).ConfigureAwait(false);
                if (ownsStep)
                {
                    findings = await RecordFindingsAsync(context, step, changeSet, report).ConfigureAwait(false);
                    findingsNote = findings.Note;
                }
                else if (report.Findings.Count > 0)
                {
                    findingsNote = "Findings were not recorded: the step was no longer active when the review finished.";
                }
            }

            // An approving verdict does not settle a step whose earlier blocking/major findings are still open: the approval is
            // not recorded (the step must be reviewed again after they close), the conclusion says so and the report tells the
            // caller the step is not settled. A failed read of those findings is the same answer, not a pass.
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
            var conclusion = !readable
                ? ReviewConclusionOutcome.Unstructured
                : approveBlocked
                    ? ReviewConclusionOutcome.ApproveBlocked
                    : OutcomeOf(verdict);
            await RecordAsync(context, step, changeSet, conclusion, outcome.Text).ConfigureAwait(false);

            // Only a settled step review feeds the completion gate, under the step it reviewed: an invalid report or an
            // approval-blocked verdict has no settled verdict to record, and the empty change set returned above started no review.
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

                ledger.Record(context.SessionId, step.Id, verdict, changeSet.HeadCommit, tree, reviewedShas);
            }

            if (ownsStep && step is not null)
            {
                // Release the worktree slot before announcing completion so any listener (such as an auto re-review or UI
                // action reacting to completion) never races the slot release. `ended` is once-only.
                ended();
                // One signal per finished step review, after the ledger is written: the window turns it into a notice, and a
                // notice that arrives before the verdict would be reporting the wrong round.
                NotifyCompleted(
                    context,
                    step,
                    approveBlocked ? ReviewCompletionStatus.ApproveBlocked : ReviewCompletionStatus.Finished,
                    verdict);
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
                if (!string.IsNullOrWhiteSpace(changeSet.Base))
                {
                    builder.Append(" · base ").Append(ReviewPackageText.ShortSha(changeSet.Base));
                }
            }

            if (package.DiffCut)
            {
                builder.Append('\n').Append(HarnessMarkers.Fact("diff cut · the reviewer was told how to read the rest with git_diff"));
            }

            var round = step is not null && ledger is not null ? ledger.Rounds(context.SessionId, step.Id) : 0;
            builder.Append("\n\n").Append(ReviewReportText.NextStep(
                verdict,
                fixPolicy?.Invoke(),
                round,
                approveBlocked ? open.Count : 0,
                openFindingsError,
                step is not null));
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
    /// Stores the reviewer's structured findings, so they reach the review panel and the gate's open-findings condition. Best
    /// effort by contract: the verdict is what the caller waits for, so a failing store only adds one sentence to the report -
    /// the review itself still arrives. Nothing is said when there is nothing to store (no writer, the reviewer reported no
    /// finding): that is the ordinary case, not a problem. Findings without a path or line are stored too: the app writer
    /// records them as review-level comments; branch reviews (<paramref name="step"/> null) store them as branch-level notes.
    /// <para>Not cancellable: the review is already over, and a turn that ends a moment later must not be the reason a finding
    /// never lands.</para>
    /// </summary>
    /// <returns>The stored findings with their review-comment ids, or the sentence saying why they are missing.</returns>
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

        try
        {
            var stored = await findingWriter
                .RecordAsync(context.SessionId, step?.Id, changeSet.WorkingDirectory, requested, CancellationToken.None)
                .ConfigureAwait(false);
            if (stored.Count != requested.Length)
            {
                return new FindingsRecord(
                    null,
                    "Findings were not recorded: the store returned " + stored.Count.ToString(CultureInfo.InvariantCulture)
                        + " comments for " + requested.Length.ToString(CultureInfo.InvariantCulture) + " findings.");
            }

            return new FindingsRecord(stored, null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Deliberately swallowed: the review is what the caller waits for, and the sentence below is what tells it that the
            // findings are missing from the panel.
            return new FindingsRecord(null, "Findings were not recorded: " + exception.Message);
        }
    }

    private sealed record FindingsRecord(IReadOnlyList<RecordedReviewFinding>? Recorded, string? Note)
    {
        public static FindingsRecord None { get; } = new(null, null);
    }

    /// <summary>
    /// Stores the reviewer's guide (summary and suggested reading order) for the review target, so whoever reopens this review
    /// sees what the change does and where to start. A failure never fails the review: it comes back as one sentence the
    /// report carries beside the findings note.
    /// </summary>
    private async ValueTask<string?> RecordGuideAsync(ToolContext context, TodoItem? step, ReviewChangeSet changeSet, ReviewGuide guide)
    {
        if (guideWriter is null || guide.IsEmpty)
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
            // Swallowed on purpose, like the findings writer: the review is what the caller is waiting for.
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

    /// <summary>The worktree fingerprint the step verdict is bound to; null when there is no probe or it cannot tell. Only cancellation throws.</summary>
    private async Task<string?> TakeTreeAsync(ToolContext context, CancellationToken ct)
    {
        if (changeProbe is null)
        {
            return null;
        }

        try
        {
            var answer = await changeProbe.ProbeAsync(context.SessionId, context.WorkingDirectory, ct).ConfigureAwait(false);
            return answer.State is StepChangeState.Clean or StepChangeState.Dirty ? answer.Tree : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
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
            // Deliberately swallowed: Core has no logger of its own, and the review result is what the caller asked for.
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
    /// Why there was nothing to review. <paramref name="commitReview"/> says the caller asked for one commit, so the empty
    /// answer is about that commit against its parent rather than about a branch; saying the wrong one would read as if the
    /// review had happened and found nothing wrong.
    /// </summary>
    private static string DescribeEmpty(ReviewChangeSet changeSet, bool commitReview)
    {
        if (commitReview)
        {
            return $"commit {ReviewPackageText.ShortSha(changeSet.HeadCommit)} changes nothing against its parent";
        }

        return string.IsNullOrWhiteSpace(changeSet.Base)
            ? "the branch and the uncommitted tree contain no change"
            : $"the branch and the uncommitted tree against {ReviewPackageText.ShortSha(changeSet.Base)} contain no change";
    }

    /// <summary>
    /// A callback that runs at most once, whatever order the end paths reach it in: a review ends in its report hook, but the
    /// same run can also end before it started (a refusal, an unreadable change set, a cancelled start) - and a caller counting
    /// reviews per directory must not be released twice for one review.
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
    /// The reviewer's report block approved, but blocking/major findings of the same step were still open: the approval is not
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
