using System.Text;
using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Logging;

namespace Forge.Core.Agents;

/// <summary>
/// Updates one checklist item by id (status, title, note or step fields). Marking a step done commits it when the host has a
/// step committer; leaving done clears the step's done-time fields and its approving review verdict.
/// </summary>
public sealed class TodoUpdateTool : ITool
{
    public const string Name = "todo_update";

    private const int ShortCommitLength = 7;

    private const string SchemaJson =
        """{"type":"object","properties":{"id":{"type":"string","description":"Id of the item to update."},"status":{"type":"string","enum":["pending","in_progress","done"],"description":"New lifecycle status: pending | in_progress | done. Setting in_progress auto-returns any other in_progress item to pending (one step in work at a time)."},"title":{"type":"string","description":"New title. Keep the step contract: imperative and about the change/outcome, short and scannable — not the process (\"make a plan\", \"look into X\") and not agent bookkeeping (that goes in note)."},"note":{"type":"string","description":"New note (empty string clears it)."},"summary":{"type":"string","description":"Completion summary, set together with status=done when the step changed code. Rendered as Markdown on the plan page — write it structured: a short lead sentence plus a bullet list when it has parts (what changed, why — decisions not visible in the diff — and any scope drift), NOT one run-on paragraph. Do NOT restate the title — add what the title can't show. Verification goes in the separate verification field, not here. Empty string clears it."},"verification":{"type":"string","description":"Verification, set together with status=done: each check in the normalized shape `check → result` — the EXACT check you ran and its outcome (\"bun test src/todos → 34 pass\", \"typecheck → green\"). Rendered as Markdown on the plan page: when you ran several checks write them as a Markdown bullet list (one `- check → result` per line), not one run-on line; a single check stays one line. Write exactly \"not verified\" when you ran nothing. No prose, no summary restatement. Never claim a check you did not run. Empty string clears it."},"commitSubject":{"type":"string","description":"Commit subject for this step's code changes, set together with status=done when the step changed code — the host commits the step's delta under it verbatim. One line, imperative, describing the CHANGE (not the plan step), and written in THIS repository's existing commit style: read `git log --oneline -20` and match what you see (a Conventional-Commits repo gets `type(scope): subject`, a prose-subject repo gets prose). It lands on the user's branch and must be pushable as-is: no todo/plan markers, no ids, no tool attribution. Empty string clears it; omitted, the host falls back to the step title."}},"required":["id"],"additionalProperties":false}""";

    private const string Description =
        "Update one item by id (status, title, or note) — the tool for progressing your plan: flip an item to in_progress when you start it and done when you finish. Marking done is how items complete — they STAY in the list as history (don't remove them). This is the safe way to edit the list: it touches only the one item.";

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;
    private readonly IPlanStore? planStore;
    private readonly IStepCommitter? committer;
    private readonly StepReviewLedger? ledger;

    public TodoUpdateTool(ITodoStore store, IStepCommitter? committer = null, StepReviewLedger? ledger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        groupStore = store as ITodoGroupStore;
        planStore = store as IPlanStore;
        this.committer = committer;
        this.ledger = ledger;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.Write;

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
            id = TodoToolSupport.RequireString(root, "id");
            status = TodoToolSupport.OptionalStatus(root, "status");
            title = TodoToolSupport.OptionalText(root, "title");
            note = TodoToolSupport.OptionalString(root, "note");
            summary = TodoToolSupport.OptionalString(root, "summary");
            verification = TodoToolSupport.OptionalString(root, "verification");
            commitSubject = TodoToolSupport.OptionalString(root, "commitSubject");
        }
        catch (ArgumentException exception)
        {
            return new ToolResult($"{Name} {exception.Message}", IsError: true);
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
            var outcome = await store.UpdateAsync(id, title, status, note, step, ct).ConfigureAwait(false);
            if (outcome is null)
            {
                return new ToolResult($"No TODO with id \"{id}\".", IsError: true);
            }

            // A step that leaves done loses an existing approval (code is changing again), while preserving a
            // RequestChanges record, Rounds count, and ReviewedShas watermark so fixing + re-marking done triggers
            // delta auto re-review.
            if (ledger is not null && before.Status == TodoStatus.Done && status is not null && status != TodoStatus.Done)
            {
                var existingVerdict = ledger.Find(context.SessionId, outcome.Item.Id);
                if (existingVerdict is null || existingVerdict.Verdict == ReviewVerdict.Approve)
                {
                    ledger.Forget(context.SessionId, outcome.Item.Id);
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

            if (committer is not null && finishes && outcome.Item.Status == TodoStatus.Done)
            {
                await AppendStepCommitAsync(builder, context.SessionId, committer, outcome.Item, ct).ConfigureAwait(false);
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
            if (status == TodoStatus.Done)
            {
                var existingSummary = planStore is not null
                    ? (await planStore.GetPlanSummaryAsync(context.SessionId, ct).ConfigureAwait(false))?.Text
                    : null;
                planComplete = PlanCompleteNudge(plan, existingSummary);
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

    private static string? PlanCompleteNudge(TodoPlanView plan, string? existingSummary)
    {
        if (plan.Count == 0)
        {
            return null;
        }

        for (var index = 0; index < plan.FlatItems.Count; index++)
        {
            if (plan.FlatItems[index].Status != TodoStatus.Done)
            {
                return null;
            }
        }

        var existing = existingSummary?.Trim();
        if (!string.IsNullOrEmpty(existing))
        {
            return $"plan complete — a summary from an earlier completion is still here; EXTEND it with todo_plan_summary so it keeps covering EVERYTHING done across the whole plan (carry the earlier points forward, add the new work) — do not rewrite it down to only the latest step. Current summary to build on:\n{existing}";
        }

        return "plan complete — write a cumulative overall summary with todo_plan_summary covering EVERYTHING done across all tasks, not just the last step, in PR-body shape (## Summary / ## Changes / ## Testing).";
    }

    private async ValueTask AppendStepCommitAsync(
        StringBuilder builder,
        string sessionId,
        IStepCommitter stepCommitter,
        TodoItem item,
        CancellationToken ct)
    {
        StepCommitResult result;
        try
        {
            result = await stepCommitter.CommitStepAsync(item, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            result = new StepCommitResult(StepCommitOutcome.Failed, null, exception.Message);
            await TryRecordFailureAsync(sessionId, item.Id, exception.Message, ct).ConfigureAwait(false);
        }

        builder.Append("\nStep commit: ");
        switch (result.Outcome)
        {
            case StepCommitOutcome.Committed:
                builder.Append("committed");
                if (!string.IsNullOrEmpty(result.CommitId))
                {
                    builder.Append(' ').Append(result.CommitId.AsSpan(0, Math.Min(ShortCommitLength, result.CommitId.Length)));
                }
                else if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    builder.Append(" (").Append(result.Message).Append(')');
                }

                break;
            case StepCommitOutcome.NoChanges:
                builder.Append("no changes");
                break;
            case StepCommitOutcome.Skipped:
                builder.Append("skipped");
                if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    builder.Append(" (").Append(result.Message).Append(')');
                }

                break;
            default:
                builder.Append("FAILED: ")
                    .Append(string.IsNullOrWhiteSpace(result.Message) ? "the commit failed without a message" : result.Message)
                    .Append(" — the item stays done; fix the cause and call todo_update with status done again or let the user retry");
                break;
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
