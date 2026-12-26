using System.Text;
using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Logging;

namespace Forge.Core.Agents;

/// <summary>
/// Updates one checklist item by id (status, title, note or step fields). Marking a step done commits it when the host has a
/// step committer; leaving done clears the step's done-time fields and its approving review verdict.
/// <para>With agent-triggered step reviews on (and while this agent can start one), marking a step done first commits its
/// changes and keeps the step not done until its step review approves: the finishing call answers that the step is not done
/// yet and names the next action, and only a later call with an approval covering every step commit sets <c>done</c>. A
/// step that changed nothing finishes without a review.</para>
/// </summary>
public sealed class TodoUpdateTool : ITool
{
    public const string Name = "todo_update";

    private const string SchemaJson =
        """{"type":"object","properties":{"id":{"type":"string","description":"Item id."},"status":{"type":"string","enum":["pending","in_progress","done"],"description":"pending | in_progress | done (setting in_progress resets any other in_progress item to pending)."},"title":{"type":"string","description":"New imperative outcome title."},"note":{"type":"string","description":"New note (empty clears)."},"summary":{"type":"string","description":"Completion summary when status=done (Markdown; what/why not visible in diff; empty clears)."},"verification":{"type":"string","description":"Checks run when status=done as `check → result` (bullet list if multiple, or \"not verified\"; never claim unrun checks; empty clears)."},"commitSubject":{"type":"string","description":"Imperative commit subject in repo style when status=done (check recent commits with `git_log`; no todo/plan markers or ids; empty clears; defaults to title)."}},"required":["id"],"additionalProperties":false}""";

    private const string Description =
        "Update one TODO item by id (status, title, note, or done-time summary/verification/commitSubject). Marking `done` keeps the item as history and commits the step's changes on repo sessions.";

    private const string StepReviewHelp =
        "\n\nWith agent-triggered step reviews on, marking a step `done` commits its changes but does not complete it: the status stays as it was until its step review approves. Request the committed step's review with `spawn_agent` (`kind: \"Reviewer\"`, `review.stepId`), then call `todo_update` with status `done` again after it approves. A step that changed nothing completes without a review.";

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;
    private readonly IPlanStore? planStore;
    private readonly IStepCommitter? committer;
    private readonly StepReviewLedger? ledger;
    private readonly Func<ReviewFixPolicy>? reviewFix;
    private readonly int maxSubAgentDepth;
    private volatile bool stepReviews;
    private volatile ToolDefinition definition;

    public TodoUpdateTool(
        ITodoStore store,
        IStepCommitter? committer = null,
        StepReviewLedger? ledger = null,
        bool stepReviews = false,
        Func<ReviewFixPolicy>? reviewFix = null,
        int maxSubAgentDepth = 2)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        groupStore = store as ITodoGroupStore;
        planStore = store as IPlanStore;
        this.committer = committer;
        this.ledger = ledger;
        this.stepReviews = stepReviews;
        this.reviewFix = reviewFix;
        this.maxSubAgentDepth = maxSubAgentDepth;
        definition = BuildDefinition();
    }

    public ToolDefinition Definition => definition;

    public ToolSideEffect SideEffect => ToolSideEffect.Write;

    /// <summary>
    /// Switches the step-review gate (and its description paragraph) on a live host, so the next model request sees the
    /// current surface. The host republishes the definitions after calling it.
    /// </summary>
    public void SetStepReviews(bool enabled)
    {
        if (stepReviews == enabled)
        {
            return;
        }

        stepReviews = enabled;
        definition = BuildDefinition();
    }

    private ToolDefinition BuildDefinition() => new(
        Name,
        Description + (stepReviews ? StepReviewHelp : string.Empty),
        SchemaJson);

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.SessionId))
        {
            return new ToolResult($"{Name} needs a session.", IsError: true);
        }

        using var document = TodoToolSupport.TryParseObject(call, Name, out var parseError);
        if (document is null)
        {
            return parseError!;
        }

        var root = document.RootElement;
        string id;
        TodoStatus? status;
        string? title;
        string? note;
        string? summary;
        string? verification;
        string? commitSubject;
        try
        {
            id = TodoToolSupport.RequireString(root, Name, "id");
            status = TodoToolSupport.OptionalStatus(root, Name, "status");
            title = TodoToolSupport.OptionalText(root, Name, "title");
            note = TodoToolSupport.OptionalString(root, Name, "note");
            summary = TodoToolSupport.OptionalString(root, Name, "summary");
            verification = TodoToolSupport.OptionalString(root, Name, "verification");
            commitSubject = TodoToolSupport.OptionalString(root, Name, "commitSubject");
        }
        catch (ArgumentException exception)
        {
            return new ToolResult(exception.Message, IsError: true);
        }

        try
        {
            var beforeItems = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
            var before = beforeItems.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (before is null)
            {
                return new ToolResult($"No TODO with id \"{id}\".", IsError: true);
            }

            var finishes = status == TodoStatus.Done
                           && (before.Status != TodoStatus.Done || before.CommitError is not null);
            var step = commitSubject is null && summary is null && verification is null
                ? null
                : new TodoStepFields(commitSubject, summary, verification, null);
            TodoUpdateOutcome? outcome;
            if (status == TodoStatus.Done && before.Status != TodoStatus.Done && StepReviewGateActive(context))
            {
                // Commit first, complete only after the step's review approves: the fields land without a status change, the
                // commit gives the review an immutable change set, and the status stays as it was until an approval covers it.
                outcome = await store.UpdateAsync(id, title, null, note, step, ct).ConfigureAwait(false);
                if (outcome is null)
                {
                    return new ToolResult($"No TODO with id \"{id}\".", IsError: true);
                }

                StepCommitResult? commit = null;
                if (committer is not null)
                {
                    commit = await CommitStepAsync(context.SessionId, committer, outcome.Item, ct).ConfigureAwait(false);
                }

                var afterCommit = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
                var current = afterCommit.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal))
                              ?? outcome.Item;
                var refusal = await GateRefusalAsync(context, current, commit, ct).ConfigureAwait(false);
                if (refusal is not null)
                {
                    return new ToolResult(refusal, IsError: true);
                }

                outcome = await store.UpdateAsync(id, null, TodoStatus.Done, null, null, ct).ConfigureAwait(false);
                if (outcome is null)
                {
                    return new ToolResult($"No TODO with id \"{id}\".", IsError: true);
                }
            }
            else
            {
                outcome = await store.UpdateAsync(id, title, status, note, step, ct).ConfigureAwait(false);
                if (outcome is null)
                {
                    return new ToolResult($"No TODO with id \"{id}\".", IsError: true);
                }

                // A step that leaves done loses an existing approval (code is changing again), while preserving a
                // RequestChanges record, Rounds count, and ReviewedShas watermark so the agent's next review diffs only the
                // unreviewed fix commits.
                if (ledger is not null && before.Status == TodoStatus.Done && status is not null && status != TodoStatus.Done)
                {
                    await ledger.EnsureLoadedAsync(context.SessionId, ct).ConfigureAwait(false);
                    var existingVerdict = ledger.Find(context.SessionId, outcome.Item.Id);
                    if (existingVerdict is null || existingVerdict.Verdict == ReviewVerdict.Approve)
                    {
                        ledger.Forget(context.SessionId, outcome.Item.Id);
                    }
                }

                if (committer is not null && finishes && outcome.Item.Status == TodoStatus.Done)
                {
                    await CommitStepAsync(context.SessionId, committer, outcome.Item, ct).ConfigureAwait(false);
                }
            }

            var builder = new StringBuilder(160);
            builder.Append("Updated: ").Append(TodoToolSupport.FormatTodo(outcome.Item));
            if (outcome.Paused.Count > 0)
            {
                builder.Append("\n(paused: ");
                for (var index = 0; index < outcome.Paused.Count; index++)
                {
                    if (index > 0)
                    {
                        builder.Append(", ");
                    }

                    builder.Append(outcome.Paused[index].Id).Append(" \"").Append(outcome.Paused[index].Title).Append('"');
                }

                builder.Append(" — back to pending)");
            }

            var itemsAfter = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
            var groupsAfter = groupStore is not null
                ? await groupStore.ListGroupsAsync(context.SessionId, ct).ConfigureAwait(false)
                : [];
            var plan = TodoPlanView.Build(groupsAfter, itemsAfter);
            var next = status == TodoStatus.Done ? NextOpenStep(plan, id) : null;
            var nextNudge = next is null
                ? null
                : $"next: {next.Id} \"{next.Title}\" — mark it in_progress when you start.";
            var consistency = next is null ? plan.ConsistencyNudge() : null;
            string? planComplete = null;
            if (status == TodoStatus.Done && before.Status != TodoStatus.Done)
            {
                planComplete = await PlanCompleteNudgeAsync(context, plan, ct).ConfigureAwait(false);
            }

            var text = TodoToolSupport.WithNudges(
                builder.ToString(),
                nextNudge,
                consistency,
                planComplete);
            return new ToolResult(text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }

    /// <summary>
    /// Whether this call runs under the step-review gate: the host's step-review switch is on, this agent can start a review
    /// (root within the sub-agent depth cap, holding <c>spawn_agent</c>), and a ledger exists to read verdicts from. Any of
    /// those missing means gating would refuse a step the agent has no way to get reviewed, so the legacy path runs instead.
    /// </summary>
    private bool StepReviewGateActive(ToolContext context)
    {
        if (!stepReviews || ledger is null || !AgentHost.CanSpawnSubAgent(context.AgentDepth, maxSubAgentDepth))
        {
            return false;
        }

        return context.Tools is not { } tools || tools.TryGet(SpawnAgentTool.Name, out _);
    }

    /// <summary>The refusal text when the step cannot be marked done yet, or null when an approval covers it (or nothing changed).</summary>
    private async ValueTask<string?> GateRefusalAsync(
        ToolContext context,
        TodoItem item,
        StepCommitResult? commit,
        CancellationToken ct)
    {
        if (ledger is null)
        {
            return null;
        }

        if (commit is { Outcome: StepCommitOutcome.Failed })
        {
            return $"Step \"{item.Id}\" is not done (status stays {StatusName(item.Status)}): {commit.Message}";
        }

        var required = new List<string>(item.AllCommitIds());
        if (commit is { Outcome: StepCommitOutcome.Committed, CommitId: { Length: > 0 } committed }
            && !required.Contains(committed, StringComparer.OrdinalIgnoreCase))
        {
            required.Add(committed);
        }

        if (required.Count == 0)
        {
            // Nothing changed (or step commits are skipped): no committed change set an approval could bind to.
            return null;
        }

        await ledger.EnsureLoadedAsync(context.SessionId, ct).ConfigureAwait(false);
        var record = ledger.Find(context.SessionId, item.Id);
        var reviewed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (record is not null)
        {
            if (record.ReviewedShas is { } shas)
            {
                for (var index = 0; index < shas.Count; index++)
                {
                    if (!string.IsNullOrWhiteSpace(shas[index]))
                    {
                        reviewed.Add(shas[index].Trim());
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(record.CommitId))
            {
                reviewed.Add(record.CommitId.Trim());
            }
        }

        var unreviewed = required.Count(sha => !reviewed.Contains(sha));
        if (record is { Verdict: ReviewVerdict.Approve } && unreviewed == 0)
        {
            return null;
        }

        var limit = Math.Max(1, (reviewFix?.Invoke() ?? ReviewFixPolicy.Default).MaxRounds);
        string next;
        if (ledger.TryGetReviewPending(context.SessionId, item.Id, out _))
        {
            next = "its step review is in flight: wait for its `<background-result>` report, then retry todo_update status done.";
        }
        else if (ledger.BlockedRounds(context.SessionId, item.Id) > limit
                 && commit is not { Outcome: StepCommitOutcome.Committed })
        {
            next = $"its step review has been blocked by open findings more than {limit} times: do not request another review; summarize the open findings and ask the user with ask_user_question how to proceed.";
        }
        else if (unreviewed > 0)
        {
            next = $"its unreviewed step changes have to pass a step review first: call spawn_agent (kind \"Reviewer\", review.stepId \"{item.Id}\"), then retry todo_update status done after the review approves."
                + (ledger.Rounds(context.SessionId, item.Id) == StepReviewLedger.TerminalRounds
                    ? " Its automatic rounds are over (terminal): an approving review clears that; otherwise ask the user with ask_user_question how to proceed."
                    : string.Empty);
        }
        else if (ledger.Rounds(context.SessionId, item.Id) == StepReviewLedger.TerminalRounds)
        {
            next = "its automatic review rounds are over: do not start another review; summarize what still stands and ask the user with ask_user_question how to proceed.";
        }
        else if (record is { Verdict: ReviewVerdict.RequestChanges })
        {
            next = "its review asked for changes and no new commit covers them: fix the findings, resolve addressed ones as the review report says, then retry todo_update status done (it commits the fix) and request the step review again.";
        }
        else
        {
            next = $"it has no approving step review yet: call spawn_agent (kind \"Reviewer\", review.stepId \"{item.Id}\"), then retry todo_update status done after the review approves.";
        }

        var commitLine = commit switch
        {
            { Outcome: StepCommitOutcome.Committed } => (commit.Message ?? "Committed.") + " ",
            { Outcome: StepCommitOutcome.NoChanges } => "No uncommitted changes to commit. ",
            null => string.Empty,
            _ => (commit.Message ?? string.Empty) + " ",
        };
        return $"{commitLine}Step \"{item.Id}\" is not done (status stays {StatusName(item.Status)}): {next}";
    }

    private static string StatusName(TodoStatus status) => status switch
    {
        TodoStatus.InProgress => "in_progress",
        TodoStatus.Done => "done",
        _ => "pending",
    };

    private static TodoItem? NextOpenStep(TodoPlanView plan, string id)
    {
        foreach (var group in plan.Groups)
        {
            var steps = plan.Steps[group.Id];
            var contains = false;
            for (var index = 0; index < steps.Count; index++)
            {
                if (string.Equals(steps[index].Id, id, StringComparison.Ordinal))
                {
                    contains = true;
                    break;
                }
            }

            if (!contains)
            {
                continue;
            }

            for (var index = 0; index < steps.Count; index++)
            {
                if (steps[index].Status != TodoStatus.Done)
                {
                    return steps[index];
                }
            }

            return null;
        }

        return null;
    }

    private static string PlanCompleteText(string? existingSummary)
    {
        var existing = existingSummary?.Trim();
        if (!string.IsNullOrEmpty(existing))
        {
            return $"plan complete — a summary from an earlier completion is still here; EXTEND it with todo_plan_summary so it keeps covering EVERYTHING done across the whole plan (carry the earlier points forward, add the new work) — do not rewrite it down to only the latest step. Current summary to build on:\n{existing}";
        }

        return "plan complete — write a cumulative overall summary with todo_plan_summary covering EVERYTHING done across all tasks, not just the last step, in PR-body shape (## Summary / ## Changes / ## Testing).";
    }

    private async ValueTask<string?> PlanCompleteNudgeAsync(ToolContext context, TodoPlanView plan, CancellationToken ct)
    {
        if (plan.Count == 0
            || planStore is null
            || context.AgentDepth != 0
            || context.Tools is not { } tools
            || !tools.TryGet(TodoPlanSummaryTool.Name, out _))
        {
            return null;
        }

        var latest = DateTimeOffset.MinValue;
        for (var index = 0; index < plan.FlatItems.Count; index++)
        {
            var item = plan.FlatItems[index];
            if (item.Status != TodoStatus.Done)
            {
                return null;
            }

            if (item.UpdatedAt > latest)
            {
                latest = item.UpdatedAt;
            }
        }

        var existing = await planStore.GetPlanSummaryAsync(context.SessionId, ct).ConfigureAwait(false);
        if (existing is { } summary && !string.IsNullOrWhiteSpace(summary.Text) && summary.UpdatedAt >= latest)
        {
            return null;
        }

        return PlanCompleteText(existing?.Text);
    }

    private async ValueTask<StepCommitResult> CommitStepAsync(
        string sessionId,
        IStepCommitter stepCommitter,
        TodoItem item,
        CancellationToken ct)
    {
        try
        {
            return await stepCommitter.CommitStepAsync(item, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await TryRecordFailureAsync(sessionId, item.Id, exception.Message, ct).ConfigureAwait(false);
            return new StepCommitResult(StepCommitOutcome.Failed, null, "The step could not be committed: " + exception.Message);
        }
    }

    /// <summary>
    /// A committer that throws instead of reporting leaves no trace on the item, so the retry path would not open; record
    /// the failure here. Best effort: the tool result already carries the failure.
    /// </summary>
    private async ValueTask TryRecordFailureAsync(string sessionId, string id, string message, CancellationToken ct)
    {
        try
        {
            await store.SetCommitResultAsync(id, null, string.IsNullOrWhiteSpace(message) ? "the commit failed" : message, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Error("todo.commit-result", $"session={sessionId} item={id}", exception);
        }
    }
}
