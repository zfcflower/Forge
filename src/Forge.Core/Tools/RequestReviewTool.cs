using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;

namespace Forge.Core.Tools;

/// <summary>
/// <c>request_review</c>: reads one change set through <see cref="IReviewChangeSetSource"/>, renders it as a review package
/// and hands it to an independent, read-only <c>Reviewer</c> sub-agent, which runs in the background like every other child a
/// model starts. The call returns as soon as that reviewer is started; its findings and normalised verdict arrive later as a
/// session-reply message, shaped by <see cref="SubAgentScheduler.StartBackgroundAsync"/>'s report hook. It is read-only in
/// nature: a read of git plus a read-only child agent, like <c>spawn_agent</c>. The verdict blocks nothing by itself; the step
/// completion gate and the caller still have to act on it.
/// </summary>
public sealed class RequestReviewTool : ITool
{
    public const string Name = "request_review";

    private const string ReviewerKind = "Reviewer";
    private const string ResultSeparator = "\n\n---\n\n";

    private const string SchemaJson =
        """{"type":"object","properties":{"step_id":{"type":"string","description":"Checklist step id from the todo tool; the review then covers exactly that step's own commit."},"intent":{"type":"string","description":"What the change is supposed to do; required when step_id is absent."},"base":{"type":"string","description":"Commit or ref to review against; default the repository's default branch. Cannot be combined with step_id."},"paths":{"type":"array","items":{"type":"string"},"description":"Limit the change set to these paths."},"focus":{"type":"string","description":"What the reviewer should concentrate on."}},"additionalProperties":false}""";

    private const string Description =
        "Start an independent, read-only Reviewer sub-agent over one change set. It runs in the background: this call returns as soon as the review is started, and its findings, its verdict line and the next step arrive later as a session-reply message in this conversation. "
        + "With step_id the change set is exactly that checklist step's own commit; without it the change set is base (default: the repository's default branch) plus the uncommitted tree, and intent is then required. "
        + "paths narrows the change set and focus says what to concentrate on. "
        + "The verdict of a step review (step_id) is what the step completion gate reads: that step cannot be marked done while the review runs or without an approve verdict covering the current content, and a request changes verdict must be acted on - fix the findings, commit, and call request_review again at the new HEAD. "
        + "An approving review does not replace the session's own git_diff read before pr_create, and the reviewer is read-only: it never edits files.";

    private readonly SubAgentScheduler scheduler;
    private readonly IReviewChangeSetSource changeSets;
    private readonly ITodoStore? todos;
    private readonly Func<ReviewPackageLimits>? limits;
    private readonly IReviewConclusionStore? conclusions;
    private readonly StepReviewLedger? ledger;
    private readonly Func<ReviewFixPolicy>? fixPolicy;
    private readonly IStepChangeProbe? changeProbe;
    private readonly IReviewFindingWriter? findingWriter;

    /// <param name="scheduler">Runs the read-only Reviewer sub-agent.</param>
    /// <param name="changeSets">The git side of the review (Core has no git).</param>
    /// <param name="todos">The checklist, when the host has one; a step review needs it.</param>
    /// <param name="limits">Reads how much of a change set the package carries.</param>
    /// <param name="conclusions">
    /// Where each finished review is recorded (wave W17b). Null records nothing: the tool behaves exactly as it did before
    /// conclusions were stored, which is what a host without a store gets.
    /// </param>
    /// <param name="ledger">Where a step review's verdict is recorded for the step completion gate; null = nothing records verdicts.</param>
    /// <param name="fixPolicy">The auto-fix loop settings, read on every result; null = the default wording without a round limit.</param>
    /// <param name="changeProbe">Takes the worktree fingerprint a step review's verdict is bound to; null = the verdict carries none, which the step gate never accepts.</param>
    /// <param name="findingWriter">
    /// Where the reviewer's structured findings are stored as review comments of the session; null stores none, which leaves
    /// the report (with one sentence saying they were not recorded) and the verdict exactly as they were before findings
    /// were stored.
    /// </param>
    public RequestReviewTool(
        SubAgentScheduler scheduler,
        IReviewChangeSetSource changeSets,
        ITodoStore? todos = null,
        Func<ReviewPackageLimits>? limits = null,
        IReviewConclusionStore? conclusions = null,
        StepReviewLedger? ledger = null,
        Func<ReviewFixPolicy>? fixPolicy = null,
        IStepChangeProbe? changeProbe = null,
        IReviewFindingWriter? findingWriter = null)
    {
        this.fixPolicy = fixPolicy;
        this.changeProbe = changeProbe;
        this.findingWriter = findingWriter;
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(changeSets);
        this.scheduler = scheduler;
        this.changeSets = changeSets;
        this.todos = todos;
        this.limits = limits;
        this.conclusions = conclusions;
        this.ledger = ledger;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (AgentScope.Current is not { } scope)
        {
            return new ToolResult("request_review is only available inside a running agent.", IsError: true);
        }

        // The built-in Reviewer does not list this tool, so the guard only catches an agent kind a user overrode that way:
        // a review that can ask for a review would nest until the depth limit, spending tokens to review itself.
        if (string.Equals(context.AgentName, ReviewerKind, StringComparison.OrdinalIgnoreCase))
        {
            return new ToolResult(
                "A review cannot ask for another review: the Reviewer is read-only and reports findings to the agent that asked. Report what you found instead.",
                IsError: true);
        }

        ReviewRequestArguments arguments;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            if (TryReadArguments(document.RootElement, out var error) is not { } parsed)
            {
                return new ToolResult(error!, IsError: true);
            }

            arguments = parsed;
        }
        catch (JsonException exception)
        {
            return new ToolResult($"{Name} arguments are invalid: {exception.Message}", IsError: true);
        }

        if (string.IsNullOrWhiteSpace(context.WorkingDirectory))
        {
            return new ToolResult("The session has no working directory, so there is nothing to review.", IsError: true);
        }

        if (arguments.StepId is null && arguments.Intent is null)
        {
            return new ToolResult(
                $"{Name} requires 'step_id' (review a checklist step's own commit) or 'intent' (say what the change is supposed to do).",
                IsError: true);
        }

        if (arguments.StepId is not null && arguments.Base is not null)
        {
            return new ToolResult(
                "step_id and base cannot be combined: a step review compares the step's own commit with its parent.",
                IsError: true);
        }

        var step = arguments.StepId is null ? null : await FindStepAsync(context.SessionId, arguments.StepId, ct).ConfigureAwait(false);
        if (arguments.StepId is not null && step is null)
        {
            return todos is null
                ? new ToolResult(
                    "This session has no checklist, so step_id cannot be resolved; pass 'intent' instead and review the branch against base.",
                    IsError: true)
                : new ToolResult(
                    $"No checklist step '{arguments.StepId}' in this session; step_id must be the id of one of this session's steps as the todo tool lists them.",
                    IsError: true);
        }

        var brief = step is null
            ? new ReviewBrief(arguments.Intent!, Focus: arguments.Focus)
            : new ReviewBrief(
                WithCommitNote(arguments.Intent ?? "Finish the checklist step: " + step.Title, step),
                step.Title,
                step.Summary,
                step.Verification,
                arguments.Focus);

        var request = new ReviewChangeSetRequest
        {
            WorkingDirectory = context.WorkingDirectory,
            SessionId = context.SessionId,
            Base = step is null ? arguments.Base : null,
            Commit = step?.CommitId,
            Paths = arguments.Paths,
        };

        // The fingerprint covers what the session may commit and is taken before the change set is read, so an edit landing in
        // between is never inside the fingerprint without being in the diff. A review narrowed with paths saw only part of
        // that, so it carries no fingerprint and the step gate never accepts it.
        var tree = arguments.StepId is not null && arguments.Paths.Count == 0
            ? await TakeTreeAsync(context, ct).ConfigureAwait(false)
            : null;

        var result = await changeSets.BuildAsync(request, ct).ConfigureAwait(false);
        if (result.ChangeSet is not { } changeSet)
        {
            return new ToolResult(
                "The change set could not be read: " + (result.Error ?? "the change set source returned no change set."),
                IsError: true);
        }

        if (changeSet.Files.Count == 0 && changeSet.Commits.Count == 0 && changeSet.DiffText.Length == 0)
        {
            // The gate can ask for a review of a worktree whose content differs from the step's baseline although the change set
            // is empty (edits made and undone, a file touched back to its old bytes). Nothing is left for a reviewer to judge, so
            // the empty set is recorded as the approval of this fingerprint; otherwise the step could never be marked done.
            if (arguments.StepId is not null && ledger is not null && tree is not null)
            {
                await ledger.EnsureLoadedAsync(context.SessionId, CancellationToken.None).ConfigureAwait(false);
                ledger.Record(context.SessionId, arguments.StepId, ReviewVerdict.Approve, changeSet.HeadCommit, tree);
            }

            return new ToolResult($"Nothing to review: {DescribeEmpty(changeSet, request.Commit is not null)}. No reviewer was started.");
        }

        var package = ReviewPackageText.Render(brief, changeSet, limits?.Invoke());

        // The token ties this spawn to the mark the gate reads and to the report that drops it, so two reviews of one step can
        // never clear each other's state. Only a step review has a gate to answer.
        var token = step is not null && ledger is not null ? Guid.NewGuid().ToString("n") : null;
        if (token is not null)
        {
            ledger!.MarkReviewPending(context.SessionId, step!.Id, token, tree);
        }

        SubAgentScheduler.BackgroundSpawn started;
        try
        {
            started = await scheduler
                .StartBackgroundAsync(
                    ReviewerKind,
                    package.Text,
                    resumeId: null,
                    context,
                    scope.Sink,
                    scope.AgentId,
                    shapeReport: outcome => ReviewReportAsync(context, step, changeSet, package, tree, token, outcome),
                    ct: ct)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Whatever ended the start, no reviewer is running: the mark must not outlive this call, or the gate would refuse
            // the step forever waiting for a report that will never come.
            ClearReviewPending(ledger, context, step, token);
            throw;
        }

        if (started.Refusal is { } refusal)
        {
            if (started.Instance is not null)
            {
                // It was started and is being stopped: its own report still arrives and records how it ended (and drops the
                // step's pending mark), so recording a second conclusion here would contradict it.
                return new ToolResult(refusal.Text, IsError: true);
            }

            ClearReviewPending(ledger, context, step, token);
            // The scheduler's refusals (depth limit, unknown kind, a stopped child) name the mechanism, not this call.
            await RecordAsync(context, step, changeSet, ReviewConclusionOutcome.Failed, "The review could not be started: " + refusal.Text)
                .ConfigureAwait(false);
            return new ToolResult("The review could not be started: " + refusal.Text, IsError: true);
        }

        return new ToolResult(StartedText(started, step, changeSet));
    }

    /// <summary>
    /// What the caller reads while the reviewer runs: it is started, nothing has been judged yet, and a step review holds the
    /// step's completion back until the report lands.
    /// </summary>
    private string StartedText(SubAgentScheduler.BackgroundSpawn started, TodoItem? step, ReviewChangeSet changeSet)
    {
        var builder = new StringBuilder(320);
        builder.Append("Review started: Reviewer '").Append(started.AgentId).Append("' (session ").Append(started.ChildSessionId)
            .Append(") is reading ");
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

        builder.Append(". It runs in the background, so there is no verdict yet: its findings and the verdict line arrive later as a ")
            .Append("session-reply message in this conversation, and you can keep working meanwhile (subagent_stop '")
            .Append(started.AgentId).Append("' ends it).");
        if (step is not null)
        {
            builder.Append("\nStep #").Append(step.Id)
                .Append(" cannot be marked done before that report is here: the completion gate reads the verdict from it.");
            if (findingWriter is not null)
            {
                builder.Append("\nIts findings land as review comments of this session (the review panel, review_comments), so each one can be resolved or pushed back like any other.");
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// What the parent session reads when the reviewer ends, and the one place a review leaves its traces: the pending mark is
    /// dropped, the step ledger (what the gate reads) and the conclusion store are written - all before the report lands - so a
    /// step can never be marked done on a verdict only the model has read. The text has the shape the tool result itself used to
    /// have: the verdict line, what was reviewed and the next step, then the reviewer's own words.
    /// </summary>
    private async ValueTask<ShapedReport> ReviewReportAsync(
        ToolContext context,
        TodoItem? step,
        ReviewChangeSet changeSet,
        ReviewPackageBuild package,
        string? tree,
        string? token,
        SubAgentOutcome outcome)
    {
        // A review whose mark is gone lost the right to record a verdict: the step was forgotten (left done, reopened, removed)
        // while this review was still reading, so its late approve must not pass for a review of that work.
        var ownsStep = token is null || step is null || ledger is null || ledger.TryCompleteReview(context.SessionId, step.Id, token);
        var label = LabelOf(step, changeSet);

        if (outcome.IsError)
        {
            await RecordAsync(context, step, changeSet, ReviewConclusionOutcome.Failed, "The review ended without a verdict: " + outcome.Text)
                .ConfigureAwait(false);
            return new ShapedReport(label, "The review could not be run to a verdict: " + outcome.Text);
        }

        if (outcome.Stopped)
        {
            // A stopped reviewer's partial text can already hold a verdict line it wrote before it read everything (or one
            // quoted from its instructions); reading it would turn an unfinished review into an approval.
            await RecordAsync(context, step, changeSet, ReviewConclusionOutcome.Stopped, outcome.Text).ConfigureAwait(false);
            return new ShapedReport(
                label,
                new StringBuilder(160 + Math.Min(outcome.Text.Length, RequestReviewVerdict.MaxReviewChars))
                    .Append("The review was stopped before it finished, so it has no verdict and is not an approval: ask for another review before relying on it.")
                    .Append(ResultSeparator)
                    .Append(RequestReviewVerdict.Clamp(outcome.Text))
                    .Append(outcome.AgentId.Length > 0 ? "\n\n[agent_id: " + outcome.AgentId + "]" : string.Empty)
                    .ToString());
        }

        if (string.IsNullOrWhiteSpace(outcome.Text))
        {
            await RecordAsync(context, step, changeSet, ReviewConclusionOutcome.Failed, "The reviewer returned no text; nothing was reviewed.")
                .ConfigureAwait(false);
            return new ShapedReport(label, "The reviewer returned no text; nothing was reviewed.");
        }

        var verdict = RequestReviewVerdict.Parse(outcome.Text);

        // The findings land before the verdict is recorded: a step marked done on this report has to see the findings the same
        // review left open, or the gate would pass it before the panel shows what the reviewer found. A step forgotten while
        // the reviewer read records nothing, the same rule its verdict follows.
        var findingsNote = ownsStep
            ? await RecordFindingsAsync(context, step, outcome.Text).ConfigureAwait(false)
            : null;

        await RecordAsync(context, step, changeSet, OutcomeOf(verdict), outcome.Text).ConfigureAwait(false);

        // Only a finished step review feeds the completion gate, under the step it reviewed: the empty change set returned
        // above started no review, and a stopped one has no verdict, so neither may overwrite an earlier verdict with a
        // weaker one.
        if (ownsStep && step is not null && ledger is not null)
        {
            // Stored rounds are loaded first so the count keeps growing across a restart instead of starting over.
            // Not cancellable: the reviewer already finished, and a stopped turn must not make its verdict disappear.
            await ledger.EnsureLoadedAsync(context.SessionId, CancellationToken.None).ConfigureAwait(false);
            ledger.Record(context.SessionId, step.Id, verdict, changeSet.HeadCommit, tree);
        }

        var builder = new StringBuilder(384 + Math.Min(outcome.Text.Length, RequestReviewVerdict.MaxReviewChars));
        builder.Append(RequestReviewVerdict.VerdictLine(verdict)).Append('\n');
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
            builder.Append("\nnote: the diff was cut and the reviewer was told how to read the rest with git_diff.");
        }

        var round = step is not null && ledger is not null ? ledger.Rounds(context.SessionId, step.Id) : 0;
        builder.Append("\n\n").Append(RequestReviewVerdict.NextStep(verdict, fixPolicy?.Invoke(), round))
            .Append(ResultSeparator)
            .Append(RequestReviewVerdict.Clamp(outcome.Text));
        if (outcome.AgentId.Length > 0)
        {
            builder.Append("\n\n[agent_id: ").Append(outcome.AgentId).Append(']');
        }

        if (findingsNote is { } note)
        {
            builder.Append('\n').Append(note);
        }

        return new ShapedReport(label, builder.ToString());
    }

    /// <summary>
    /// Stores the reviewer's structured findings, so they reach the review panel and the gate's open-findings condition. Best
    /// effort by contract: the verdict is what the caller waits for, so a text without a readable block and a failing store
    /// only add one sentence to the report - the review itself still arrives. Nothing is said when there is nothing to store
    /// (no writer, no step, the reviewer reported no finding): that is the ordinary case, not a problem.
    /// <para>Not cancellable: the review is already over, and a turn that ends a moment later must not be the reason a finding
    /// never lands.</para>
    /// </summary>
    /// <returns>The sentence the report ends with, or null when there is nothing to say.</returns>
    private async ValueTask<string?> RecordFindingsAsync(ToolContext context, TodoItem? step, string text)
    {
        if (findingWriter is null || step is null)
        {
            return null;
        }

        if (!ReviewFindings.TryParse(text, out var findings, out var error))
        {
            return "Findings were not recorded: " + (error ?? "the reviewer's text carries no readable findings block.");
        }

        if (findings.Count == 0)
        {
            return error is null ? null : "Findings were not recorded: " + error;
        }

        var pathless = 0;
        var recorded = new NewReviewFinding[findings.Count];
        for (var index = 0; index < findings.Count; index++)
        {
            var finding = findings[index];
            if (string.IsNullOrWhiteSpace(finding.Path))
            {
                pathless++;
            }

            recorded[index] = new NewReviewFinding(finding.Path, finding.StartLine, finding.EndLine, finding.Severity, finding.Body);
        }

        try
        {
            await findingWriter.RecordAsync(context.SessionId, step.Id, recorded, CancellationToken.None).ConfigureAwait(false);
            if (error is null && pathless == 0)
            {
                return null;
            }

            // Stored what could be stored; the sentence names what could not, so a person reading the report knows the panel is
            // not the whole story.
            var note = new StringBuilder("Findings not recorded: ");
            if (error is not null)
            {
                note.Append(error);
            }

            if (pathless > 0)
            {
                note.Append(pathless == 1 ? " 1 finding named no file." : $" {pathless} findings named no file.");
            }

            return note.ToString();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Deliberately swallowed: the review is what the caller waits for, and the sentence below is what tells it that the
            // findings are missing from the panel.
            return "Findings were not recorded: " + exception.Message;
        }
    }

    /// <summary>The receipt's task label: which step, or which change set, this review is about.</summary>
    private static string LabelOf(TodoItem? step, ReviewChangeSet changeSet) =>
        step is not null
            ? "Review step #" + step.Id + ": " + step.Title
            : "Review " + (string.IsNullOrWhiteSpace(changeSet.Base)
                ? "the branch and the uncommitted tree"
                : "the branch against " + ReviewPackageText.ShortSha(changeSet.Base));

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
            Text = RequestReviewVerdict.Clamp(text),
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

    /// <summary>The one checklist item with this id, or null when the store has none or there is no store at all.</summary>
    private async ValueTask<TodoItem?> FindStepAsync(string sessionId, string id, CancellationToken ct)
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
    /// Reads the arguments, rejecting anything this tool does not know. Returns null and sets <paramref name="error"/> on
    /// the first problem, so the caller reads one message instead of a list.
    /// </summary>
    private static ReviewRequestArguments? TryReadArguments(JsonElement root, out string? error)
    {
        error = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = $"{Name} arguments must be a JSON object.";
            return null;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (!IsKnown(property.Name))
            {
                error = $"{Name} got an unknown property '{property.Name}'; it takes base, focus, intent, paths and step_id.";
                return null;
            }

            // A value of the wrong JSON type is an error, never a silent default: {"step_id": 5} must not turn into a
            // branch review that looks like the step review the caller asked for.
            if (!string.Equals(property.Name, "paths", StringComparison.Ordinal) && property.Value.ValueKind != JsonValueKind.String)
            {
                error = $"{Name} '{property.Name}' must be a string.";
                return null;
            }
        }

        IReadOnlyList<string> paths = [];
        if (root.TryGetProperty("paths", out var pathsElement))
        {
            if (pathsElement.ValueKind != JsonValueKind.Array)
            {
                error = $"{Name} 'paths' must be an array of strings.";
                return null;
            }

            var list = new List<string>(pathsElement.GetArrayLength());
            foreach (var element in pathsElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                {
                    error = $"{Name} 'paths' must be an array of strings.";
                    return null;
                }

                var path = element.GetString();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    list.Add(path);
                }
            }

            paths = list;
        }

        return new ReviewRequestArguments(
            Present(JsonArguments.OptionalString(root, "step_id")),
            Present(JsonArguments.OptionalString(root, "intent")),
            Present(JsonArguments.OptionalString(root, "base")),
            Present(JsonArguments.OptionalString(root, "focus")),
            paths);
    }

    private static bool IsKnown(string name) =>
        string.Equals(name, "step_id", StringComparison.Ordinal)
        || string.Equals(name, "intent", StringComparison.Ordinal)
        || string.Equals(name, "base", StringComparison.Ordinal)
        || string.Equals(name, "paths", StringComparison.Ordinal)
        || string.Equals(name, "focus", StringComparison.Ordinal);

    /// <summary>An argument the caller left out or left empty, so an all-whitespace string counts as absent.</summary>
    private static string? Present(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record ReviewRequestArguments(string? StepId, string? Intent, string? Base, string? Focus, IReadOnlyList<string> Paths);
}
