using System.Text;
using Forge.Abstractions;
using Forge.Core.Tools;
using Forge.Logging;

namespace Forge.Core.Agents;

/// <summary>
/// Updates one checklist item by id (status, title, note or step fields). Marking a step done completes it in the plan and
/// reconciles the step's work window through the host's <see cref="IStepCommitter"/>; the step's review is a post-done
/// state on the side, never a precondition of completing it. Leaving done clears the step's done-time fields so the next
/// done is a new revision.
/// </summary>
public sealed class TodoUpdateTool : ITool
{
    public const string Name = "todo_update";

    private const string SchemaJson =
        """{"type":"object","properties":{"id":{"type":"string","description":"Item id."},"status":{"type":"string","enum":["pending","in_progress","done"],"description":"Setting in_progress resets any other in_progress item to pending."},"title":{"type":"string","description":"New imperative title."},"note":{"type":"string","description":"New note (empty clears)."},"summary":{"type":"string","description":"Done summary (Markdown; what/why not visible in diff; empty clears)."},"verification":{"type":"string","description":"status=done checks as `check → result` (bullet list if multiple, or \"not verified\"; never claim unrun checks; empty clears)."},"commitSubject":{"type":"string","description":"status=done imperative commit subject in repo style (check `git_log`; no todo/plan markers or ids; empty clears; defaults to title)."}},"required":["id"],"additionalProperties":false}""";

    private const string Description =
        "Update one TODO item by id (status, title, note, or done-time summary/verification/commitSubject). Marking `done` completes the item and commits the step's own delta on repo sessions; a step that changed files is then reviewable.";

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;
    private readonly IPlanStore? planStore;
    private readonly IStepCommitter? committer;
    private readonly StepReviewLedger? ledger;
    private readonly Func<ToolContext, TodoItem, CancellationToken, ValueTask>? stepDone;
    private readonly Func<bool>? stepReviewsEnabled;

    public TodoUpdateTool(
        ITodoStore store,
        IStepCommitter? committer = null,
        StepReviewLedger? ledger = null,
        Func<ToolContext, TodoItem, CancellationToken, ValueTask>? stepDone = null,
        Func<bool>? stepReviewsEnabled = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        groupStore = store as ITodoGroupStore;
        planStore = store as IPlanStore;
        this.committer = committer;
        this.ledger = ledger;
        this.stepDone = stepDone;
        this.stepReviewsEnabled = stepReviewsEnabled;
    }

    public ToolDefinition Definition => new(Name, Description, SchemaJson);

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

            StepCommitResult? commitResult = null;
            if (committer is not null)
            {
                if (outcome.Paused.Count > 0)
                {
                    for (var index = 0; index < outcome.Paused.Count; index++)
                    {
                        await TryStepRemovedAsync(committer, outcome.Paused[index], ct).ConfigureAwait(false);
                    }
                }

                if (outcome.Item.Status == TodoStatus.InProgress)
                {
                    if (before.Status == TodoStatus.Done)
                    {
                        // A stale window left by an earlier interrupted revision must not become this revision's baseline.
                        await TryStepRemovedAsync(committer, outcome.Item, ct).ConfigureAwait(false);
                    }

                    await TryStepStartedAsync(committer, outcome.Item, ct).ConfigureAwait(false);
                }
                else if ((status != TodoStatus.InProgress
                          && status != TodoStatus.Done
                          && before.Status == TodoStatus.InProgress)
                         || (status == TodoStatus.Pending && before.Status == TodoStatus.Done))
                {
                    await TryStepRemovedAsync(committer, outcome.Item, ct).ConfigureAwait(false);
                }

                if (outcome.Item.Status == TodoStatus.Done)
                {
                    // Reconcile on every update of a done step, not only the transition: a completion interrupted between
                    // storing done and committing leaves its window behind for the next done update (or another step's
                    // reconcile) to finish.
                    commitResult = await CommitStepAsync(context.SessionId, committer, outcome.Item, ct).ConfigureAwait(false);
                    var fallbackIds = new List<string>(commitResult.PathFallbackStepIds);
                    if (commitResult.ChangePathsAttached
                        && !fallbackIds.Contains(outcome.Item.Id, StringComparer.Ordinal))
                    {
                        fallbackIds.Add(outcome.Item.Id);
                    }

                    if (fallbackIds.Count > 0 && ledger is not null)
                    {
                        // A path-list delta cannot be watermarked by commit shas: drop the stale verdict/watermark while
                        // keeping the auto-fix round count so a spent cycle cannot silently reopen.
                        await ledger.EnsureLoadedAsync(context.SessionId, ct).ConfigureAwait(false);
                        for (var index = 0; index < fallbackIds.Count; index++)
                        {
                            ledger.DropVerdict(context.SessionId, fallbackIds[index]);
                        }

                        await ledger.FlushAsync().WaitAsync(ct).ConfigureAwait(false);
                    }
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
            var completed = itemsAfter.FirstOrDefault(item => string.Equals(item.Id, outcome.Item.Id, StringComparison.Ordinal))
                ?? outcome.Item;
            var commitSucceeded = commitResult is not { Outcome: StepCommitOutcome.Failed or StepCommitOutcome.Skipped }
                && string.IsNullOrWhiteSpace(completed.CommitError);
            if (outcome.Item.Status == TodoStatus.Done
                && stepDone is not null
                && commitSucceeded
                && (finishes
                    || commitResult is { Outcome: StepCommitOutcome.Committed }
                    || commitResult is { ChangePathsAttached: true }))
            {
                try
                {
                    await stepDone(context, completed, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    ForgeLog.Warn("review", $"automatic review after step '{completed.Id}' could not be requested: {exception.Message}");
                }
            }

            string? reviewNudge = null;
            if (outcome.Item.Status == TodoStatus.Done)
            {
                try
                {
                    reviewNudge = await StepReviewNudgeAsync(context, completed, commitResult, commitSucceeded, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    ForgeLog.Warn("review", $"the step review reminder for '{completed.Id}' could not be built: {exception.Message}");
                }
            }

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
                reviewNudge,
                consistency,
                planComplete);
            return new ToolResult(text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }

    private static async ValueTask TryStepStartedAsync(IStepCommitter committer, TodoItem item, CancellationToken ct)
    {
        try
        {
            await committer.StepStartedAsync(item, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("step-window", $"could not start the work window of step '{item.Id}': {exception.Message}");
        }
    }

    private static async ValueTask TryStepRemovedAsync(IStepCommitter committer, TodoItem item, CancellationToken ct)
    {
        try
        {
            await committer.StepRemovedAsync(item, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("step-window", $"could not drop the work window of step '{item.Id}': {exception.Message}");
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

    /// <summary>
    /// The one review the agent has to start itself: a step that just completed with a change set no verdict covers and that
    /// the host will not re-review on its own. Silent while agent-triggered step reviews are off, when the caller's tool
    /// set does not hold <c>spawn_agent</c>, for a step that changed no files, for a step whose auto-fix history is terminal,
    /// and whenever the host owns the step's next review (a delivered auto-fix round), so the reminder never asks for a
    /// second review of the same delta or sends the agent after a review the last report told it to stop.
    /// </summary>
    private async ValueTask<string?> StepReviewNudgeAsync(
        ToolContext context,
        TodoItem step,
        StepCommitResult? commit,
        bool commitSucceeded,
        CancellationToken ct)
    {
        if (ledger is null || stepReviewsEnabled?.Invoke() != true || context.AgentDepth != 0 || !commitSucceeded
            || context.Tools is not { } tools || !tools.TryGet(SpawnAgentTool.Name, out _))
        {
            return null;
        }

        if (commit is not ({ Outcome: StepCommitOutcome.Committed } or { ChangePathsAttached: true }))
        {
            return null;
        }

        await ledger.EnsureLoadedAsync(context.SessionId, ct).ConfigureAwait(false);
        if (ledger.TryGetReviewPending(context.SessionId, step.Id, out _)
            || ledger.Rounds(context.SessionId, step.Id) == StepReviewLedger.TerminalRounds
            || ledger.CanAutoRereview(context.SessionId, step))
        {
            return null;
        }

        var unreviewed = step.AllCommitIds().Count > 0
            ? ledger.UnreviewedShas(context.SessionId, step).Count > 0
            : ledger.Find(context.SessionId, step.Id) is null;
        if (!unreviewed)
        {
            return null;
        }

        return "review: step " + step.Id + " changed files — request its step review with spawn_agent " +
               "(kind: \"Reviewer\", task: \"review step " + step.Id + "'s change set\", review.stepId: \"" + step.Id + "\").";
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
        catch (OperationCanceledException)
        {
            await TryRecordFailureAsync(
                    sessionId,
                    item.Id,
                    "The step commit was cancelled before it finished; retry it with todo_update status done.",
                    CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await TryRecordFailureAsync(sessionId, item.Id, exception.Message, CancellationToken.None).ConfigureAwait(false);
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
