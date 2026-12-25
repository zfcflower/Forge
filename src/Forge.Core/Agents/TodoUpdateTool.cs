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

    private const string SchemaJson =
        """{"type":"object","properties":{"id":{"type":"string","description":"Item id."},"status":{"type":"string","enum":["pending","in_progress","done"],"description":"pending | in_progress | done (setting in_progress resets any other in_progress item to pending)."},"title":{"type":"string","description":"New imperative outcome title."},"note":{"type":"string","description":"New note (empty clears)."},"summary":{"type":"string","description":"Completion summary when status=done (Markdown; what/why not visible in diff; empty clears)."},"verification":{"type":"string","description":"Checks run when status=done as `check → result` (bullet list if multiple, or \"not verified\"; never claim unrun checks; empty clears)."},"commitSubject":{"type":"string","description":"Imperative commit subject in repo style when status=done (check recent commits with `git_log`; no todo/plan markers or ids; empty clears; defaults to title)."}},"required":["id"],"additionalProperties":false}""";

    private const string Description =
        "Update one TODO item by id (status, title, note, or done-time summary/verification/commitSubject). Marking `done` keeps the item as history and commits the step's changes on repo sessions.";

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
            var outcome = await store.UpdateAsync(id, title, status, note, step, ct).ConfigureAwait(false);
            if (outcome is null)
            {
                return new ToolResult($"No TODO with id \"{id}\".", IsError: true);
            }

            // A step that leaves done loses an existing approval (code is changing again), while preserving a
            // RequestChanges record, Rounds count, and ReviewedShas watermark so the agent's next review diffs only the
            // unreviewed fix commits.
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
                await CommitStepAsync(context.SessionId, committer, outcome.Item, ct).ConfigureAwait(false);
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

    private async ValueTask CommitStepAsync(
        string sessionId,
        IStepCommitter stepCommitter,
        TodoItem item,
        CancellationToken ct)
    {
        try
        {
            await stepCommitter.CommitStepAsync(item, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await TryRecordFailureAsync(sessionId, item.Id, exception.Message, ct).ConfigureAwait(false);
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
