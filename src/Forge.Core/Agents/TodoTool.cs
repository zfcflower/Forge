using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Core.Tools;

namespace Forge.Core.Agents;

/// <summary>
/// The session's checklist and plan summary. Reading them is a read-only call; adding, promoting, updating, removing and
/// writing the plan summary change state, so the approval policy sees the side effect of the call instead of the tool's
/// worst case. When a step committer is configured, marking an item done also commits that step; the commit is a local,
/// undoable write to the session's own worktree and so rides along with the <c>todo</c> call instead of asking again.
/// When a <see cref="StepGate"/> is configured, marking an item done is first checked by it: a step that changed code needs
/// an approving review verdict and a real verification, while a step that changed nothing is let through. A refused step
/// keeps its state and is not committed.
/// </summary>
public sealed class TodoTool : ITool, IToolSideEffectResolver
{
    public const string Name = "todo";

    private const int ShortCommitLength = 7;
    private const int ListFieldLimit = 120;
    private const int ListErrorLimit = 200;

    private const string SchemaJson =
        """{"type":"object","properties":{"operation":{"type":"string","enum":["list","write","add","update","remove","promote","plan_summary_get"],"description":"Action to perform. Use `write` for identity-preserving batch reconcile of a plan group."},"id":{"type":"string","description":"Item id from `list` (required for remove/promote; optional for update when only rewriting planSummary)."},"title":{"type":"string","description":"Item title (add/update) or group title override (promote)."},"status":{"type":"string","enum":["pending","in_progress","done"],"description":"New status (update/write)."},"note":{"type":"string","description":"Short note (add/update; update \"\" clears)."},"group":{"type":"string","description":"Plan group title for `add`/`write` (creates if missing; omit on `add` for loose queue; defaults to \"Plan\" on `write`)."},"items":{"type":"array","description":"Batch step list for `write` (identity-preserving reconcile; never touches loose items or deletes done steps).","items":{"type":"object","properties":{"id":{"type":"string"},"title":{"type":"string"},"status":{"type":"string","enum":["pending","in_progress","done"]},"note":{"type":"string"},"commitSubject":{"type":"string"},"summary":{"type":"string"},"verification":{"type":"string"},"artifacts":{"type":"array","items":{"type":"object","properties":{"kind":{"type":"string","enum":["file","spec","change","commit"]},"value":{"type":"string"}},"required":["kind","value"]}}},"required":["title"]}},"artifacts":{"type":"array","description":"Artifacts to attach (`file`, `spec`, `change`, `commit`) on `update`.","items":{"type":"object","properties":{"kind":{"type":"string","enum":["file","spec","change","commit"]},"value":{"type":"string"}},"required":["kind","value"]}},"commitSubject":{"type":"string","description":"Single-line commit subject in repo style (default: title; update only, \"\" clears)."},"summary":{"type":"string","description":"What the step changed (update only, \"\" clears)."},"verification":{"type":"string","description":"Tests/checks run (update only, \"\" clears)."},"planSummary":{"type":"string","description":"Optional PR plan summary (`## Summary`/`## Changes`/`## Testing`)."},"afterId":{"type":"string","description":"Insert after this item id in the same group/queue (default: append)."}},"required":["operation"],"additionalProperties":false}""";

    private const string Description =
        "Manage this session's checklist (plan groups + loose queue) and plan summary.\n"
        + "- Prefer `write` to create or reconcile a plan group in one call (preserves existing ids, never touches loose items, never deletes `done` steps).\n"
        + "- At most one `in_progress` step (starting another reverts the prior to `pending`). Marking a step `done` commits its changes (with `--no-verify`) or records a `change` artifact fallback; `done` steps cannot be removed.\n"
        + "- Plan approval gate (if enabled): `list` opens with `plan approval is required`; write `planSummary` + steps and tell the user it awaits approval in the plan panel; do not start/reopen grouped steps until approved.";

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;
    private readonly IPlanStore? planStore;
    private readonly IStepCommitter? committer;
    private readonly StepGate? gate;
    private readonly Func<bool>? planApprovalRequired;

    // The gate is a reminder, not a wall: a step of the plan whose start was refused once by the plan-approval gate goes
    // through on the next attempt. Kept per (session, step) in memory on purpose - it is not part of the checklist, and a
    // host rebuilt from storage simply reminds that step once more.
    private readonly HashSet<(string SessionId, string StepId)> reminded = [];
    private readonly Lock remindedLock = new();

    /// <param name="store">The session's checklist.</param>
    /// <param name="committer">Commits a step when it is marked done; null leaves step commits to the host application.</param>
    /// <param name="gate">Checks that a step changing code was reviewed and verified before it can be done; null = no gate.</param>
    /// <param name="planApprovalRequired">
    /// Asked before every update that starts or finishes a step: true makes that update need the user's approval of the plan
    /// (<see cref="PlanApproval"/>), and makes <c>list</c> open with the line saying where the plan stands. Null or false =
    /// no approval gate, behaving as before it existed.
    /// </param>
    public TodoTool(
        ITodoStore store,
        IStepCommitter? committer = null,
        StepGate? gate = null,
        Func<bool>? planApprovalRequired = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        groupStore = store as ITodoGroupStore;
        planStore = store as IPlanStore;
        this.committer = committer;
        this.gate = gate;
        this.planApprovalRequired = planApprovalRequired;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.Write;

    public ToolSideEffect Resolve(ToolCall call) => IsReadOnly(call) ? ToolSideEffect.ReadOnly : ToolSideEffect.Write;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.SessionId))
        {
            return new ToolResult($"{Name} needs a session.", IsError: true);
        }

        string operation;
        string? id;
        string? title;
        string? status;
        string? note;
        string? afterId;
        string? group;
        string? commitSubject;
        string? summary;
        string? verification;
        string? text;
        IReadOnlyList<TodoArtifact>? artifacts;
        IReadOnlyList<TodoWriteItem>? writeItems;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ToolResult($"{Name} arguments must be a JSON object.", IsError: true);
            }

            if (!root.TryGetProperty("operation", out var operationElement) || operationElement.ValueKind != JsonValueKind.String)
            {
                return new ToolResult($"{Name} requires an 'operation' string.", IsError: true);
            }

            operation = operationElement.GetString()!.Trim().ToLowerInvariant();
            id = JsonArguments.OptionalString(root, "id");
            title = JsonArguments.OptionalText(root, "title");
            status = JsonArguments.OptionalString(root, "status");
            note = JsonArguments.OptionalString(root, "note");
            afterId = JsonArguments.OptionalText(root, "afterId");
            group = JsonArguments.OptionalString(root, "group");
            commitSubject = JsonArguments.OptionalString(root, "commitSubject");
            summary = JsonArguments.OptionalString(root, "summary");
            verification = JsonArguments.OptionalString(root, "verification");
            text = JsonArguments.OptionalString(root, "planSummary");
            artifacts = ParseArtifacts(root);
            writeItems = ParseWriteItems(root);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return new ToolResult($"{Name} arguments are invalid: {exception.Message}", IsError: true);
        }

        try
        {
            return operation switch
            {
                "list" => await ListAsync(context.SessionId, context.AgentDepth, ct).ConfigureAwait(false),
                "write" => await WriteAsync(context.SessionId, group, writeItems, text, ct).ConfigureAwait(false),
                "add" => await AddAsync(context.SessionId, title, note, afterId, group, text, ct).ConfigureAwait(false),
                "update" => await UpdateAsync(
                        context.SessionId,
                        id,
                        title,
                        status,
                        note,
                        commitSubject,
                        summary,
                        verification,
                        artifacts,
                        text,
                        context.WorkingDirectory,
                        context.AgentDepth,
                        ct)
                    .ConfigureAwait(false),
                "remove" => await RemoveAsync(context.SessionId, id, ct).ConfigureAwait(false),
                "promote" => await PromoteAsync(context.SessionId, id, title, ct).ConfigureAwait(false),
                "plan_summary_get" => await PlanSummaryGetAsync(context.SessionId, ct).ConfigureAwait(false),
                _ => new ToolResult($"{Name} operation must be one of list, write, add, update, remove, promote, plan_summary_get.", IsError: true),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }

    private static bool IsReadOnly(ToolCall call)
    {
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);

            // Valid JSON that is not an object (an array, a scalar, null) cannot be a read; InvokeAsync rejects it, and the
            // approval policy sees the conservative side effect instead of the resolver throwing out of the agent loop.
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("operation", out var element)
                || element.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var operation = element.GetString();
            return string.Equals(operation, "list", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(operation, "plan_summary_get", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            // Arguments that cannot be read are not a read: the conservative side effect is the write one, even though
            // InvokeAsync will refuse the call before it touches anything.
            return false;
        }
    }

    private async ValueTask<ToolResult> ListAsync(string sessionId, int agentDepth, CancellationToken ct)
    {
        var groups = groupStore is not null
            ? await groupStore.ListGroupsAsync(sessionId, ct).ConfigureAwait(false)
            : [];
        var items = await store.ListAsync(sessionId, ct).ConfigureAwait(false);

        var builder = new StringBuilder((items.Count + groups.Count) * 64);

        // The header is written before the empty case returns: a session with no step yet is exactly the one that has to
        // learn it needs approval before it starts laying the plan out.
        if (await ApprovalHeaderAsync(sessionId, agentDepth, items, ct).ConfigureAwait(false) is { } approval)
        {
            builder.Append(approval).Append('\n');
        }

        if (items.Count == 0 && groups.Count == 0)
        {
            return new ToolResult(builder.Append("The checklist is empty.").ToString());
        }

        // The store returns the items of every layer mixed together (the order is dense inside a layer only), so split
        // them by group first and order each layer by its own Order afterwards.
        var byGroup = new Dictionary<string, List<TodoItem>>(StringComparer.Ordinal);
        var loose = new List<TodoItem>();
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (string.IsNullOrEmpty(item.GroupId))
            {
                loose.Add(item);
                continue;
            }

            if (!byGroup.TryGetValue(item.GroupId, out var steps))
            {
                steps = [];
                byGroup[item.GroupId] = steps;
            }

            steps.Add(item);
        }

        builder.Append(groups.Count)
            .Append(groups.Count == 1 ? " group, " : " groups, ")
            .Append(items.Count)
            .Append(items.Count == 1 ? " item:\n" : " items:\n");

        // Groups in the store's own order, their steps in the group's order, the loose queue last (and only when it has
        // something: it is the queue the agent may promote from).
        for (var index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            byGroup.Remove(group.Id, out var steps);
            var done = 0;
            if (steps is not null)
            {
                steps.Sort(static (left, right) => left.Order.CompareTo(right.Order));
                for (var step = 0; step < steps.Count; step++)
                {
                    if (steps[step].Status == TodoStatus.Done)
                    {
                        done++;
                    }
                }
            }

            builder.Append("Group ").Append(group.Id).Append(" \"").Append(group.Title).Append("\" ")
                .Append(done).Append('/').Append(steps is null ? 0 : steps.Count).Append('\n');
            for (var step = 0; steps is not null && step < steps.Count; step++)
            {
                AppendStep(builder, step + 1, steps[step]);
            }
        }

        // An item whose group is missing from ListGroupsAsync (a store read mid-write, or a double without groups) still
        // has to show up somewhere: it falls into the loose section.
        foreach (var orphaned in byGroup.Values)
        {
            loose.AddRange(orphaned);
        }

        if (loose.Count > 0)
        {
            loose.Sort(static (left, right) => left.Order.CompareTo(right.Order));
            builder.Append("Loose (the queue you may promote):\n");
            for (var index = 0; index < loose.Count; index++)
            {
                AppendStep(builder, index + 1, loose[index]);
            }
        }

        return new ToolResult(builder.ToString().TrimEnd('\n'));
    }

    private async ValueTask<ToolResult> WriteAsync(
        string sessionId,
        string? group,
        IReadOnlyList<TodoWriteItem>? writeItems,
        string? text,
        CancellationToken ct)
    {
        if (writeItems is null)
        {
            return new ToolResult($"{Name} write requires an 'items' array.", IsError: true);
        }

        var groupTitle = string.IsNullOrWhiteSpace(group) ? "Plan" : group.Trim();
        var summaryNote = string.Empty;
        if (!string.IsNullOrWhiteSpace(text))
        {
            var saved = await RequirePlanStore().SetPlanSummaryAsync(sessionId, text, ct).ConfigureAwait(false);
            summaryNote = $"\nPlan summary saved ({saved.Text.Length} characters).";
        }

        var result = await store.ReconcileAsync(sessionId, groupTitle, writeItems, ct).ConfigureAwait(false);
        if (gate is not null && result.ReopenedIds is { Count: > 0 } reopenedIds)
        {
            for (var index = 0; index < reopenedIds.Count; index++)
            {
                var reopenedId = reopenedIds[index];
                var existingVerdict = gate.Ledger.Find(sessionId, reopenedId);
                if (existingVerdict is null || existingVerdict.Verdict == ReviewVerdict.Approve)
                {
                    gate.Ledger.Forget(sessionId, reopenedId);
                }
            }
        }
        var builder = new StringBuilder(160);
        builder.Append("Reconciled group \"").Append(result.Group.Title).Append("\": ")
            .Append(result.Items.Count).Append(result.Items.Count == 1 ? " step" : " steps")
            .Append(" (added ").Append(result.Added)
            .Append(", updated ").Append(result.Updated)
            .Append(", removed ").Append(result.Removed);
        if (result.PreservedDone > 0)
        {
            builder.Append(", preserved ").Append(result.PreservedDone).Append(" done");
        }

        builder.Append(')').Append(summaryNote);
        if (result.Items.Count > 0 && result.Items.All(static item => item.Status == TodoStatus.Done))
        {
            builder.Append("\nAll steps in this group are done; run final verification and request review if not yet reviewed.");
        }

        return new ToolResult(builder.ToString());
    }

    private async ValueTask<ToolResult> AddAsync(string sessionId, string? title, string? note, string? afterId, string? group, string? text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return new ToolResult($"{Name} add requires a non-empty 'title'.", IsError: true);
        }

        var intoGroup = !string.IsNullOrWhiteSpace(group);

        // The item's layer: a group found or created by title, or the session's loose queue when no group is given.
        TodoGroup? target = intoGroup
            ? await RequireGroupStore().FindOrCreateGroupAsync(sessionId, group!, ct).ConfigureAwait(false)
            : null;

        var summaryNote = string.Empty;
        if (!string.IsNullOrWhiteSpace(text))
        {
            var summary = await RequirePlanStore().SetPlanSummaryAsync(sessionId, text, ct).ConfigureAwait(false);
            summaryNote = $"\nPlan summary saved ({summary.Text.Length} characters).";
        }
        else if (intoGroup
            && planApprovalRequired?.Invoke() == true
            && (planStore is null || await planStore.GetPlanSummaryAsync(sessionId, ct).ConfigureAwait(false) is null))
        {
            summaryNote = "\nNote: plan approval is enabled and no planSummary is set yet; write one via update(planSummary) before starting steps.";
        }

        var item = await store.AddAsync(new TodoAddRequest(sessionId, title, note, afterId, target?.Id, TodoOrigin.Agent), ct)
            .ConfigureAwait(false);
        return target is null
            ? new ToolResult($"Added #{item.Id}: {item.Title}{summaryNote}")
            : new ToolResult($"Added #{item.Id} to group \"{target.Title}\": {item.Title}{summaryNote}");
    }

    private async ValueTask<ToolResult> PromoteAsync(string sessionId, string? id, string? title, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return new ToolResult($"{Name} promote requires the 'id' of a loose item.", IsError: true);
        }

        // PromoteAsync takes no session, so the item is looked up here before anything is written.
        var before = await FindAsync(sessionId, id, ct).ConfigureAwait(false);
        if (before is null)
        {
            return NotInSession(id);
        }

        if (before.GroupId is not null)
        {
            return new ToolResult($"#{id} already is a step of a group; only a loose item of the queue can become a group.", IsError: true);
        }

        var group = await RequireGroupStore().PromoteAsync(id, title, ct).ConfigureAwait(false);
        if (group is null)
        {
            return new ToolResult($"No loose checklist item '#{id}' exists.", IsError: true);
        }

        return new ToolResult($"Promoted #{id} into group \"{group.Title}\"; add its steps with write/add and group \"{group.Title}\".");
    }

    private async ValueTask<ToolResult> UpdateAsync(
        string sessionId,
        string? id,
        string? title,
        string? status,
        string? note,
        string? commitSubject,
        string? summary,
        string? verification,
        IReadOnlyList<TodoArtifact>? artifacts,
        string? text,
        string workingDirectory,
        int agentDepth,
        CancellationToken ct)
    {
        // An update without an id only rewrites the plan summary: that is how the closing Summary/Changes/Testing text is
        // written, at the end of the session and with no step behind it.
        if (string.IsNullOrWhiteSpace(id))
        {
            if (title is not null || status is not null || note is not null || commitSubject is not null
                || summary is not null || verification is not null || artifacts is not null)
            {
                return new ToolResult(
                    $"{Name} update without 'id' only rewrites the plan summary; give the 'id' of an item to change it.",
                    IsError: true);
            }

            return string.IsNullOrWhiteSpace(text)
                ? new ToolResult($"{Name} update requires the 'id' of an item, or a non-empty 'planSummary' for the plan summary.", IsError: true)
                : await PlanSummarySetAsync(sessionId, text, ct).ConfigureAwait(false);
        }

        if (title is null && status is null && note is null && commitSubject is null && summary is null && verification is null
            && artifacts is null && string.IsNullOrWhiteSpace(text))
        {
            return new ToolResult(
                $"{Name} update requires 'title', 'status', 'note', 'commitSubject', 'summary', 'verification', 'artifacts' or 'planSummary'.",
                IsError: true);
        }

        TodoStatus? parsed = null;
        if (status is not null)
        {
            if (!TryParseStatus(status, out var value))
            {
                return new ToolResult($"{Name} status must be pending, in_progress or done.", IsError: true);
            }

            parsed = value;
        }

        // The same read tells whether the item belongs to this session and whether this call finishes it. It runs before
        // the summary is written: an update naming an item of another session must leave nothing behind.
        var before = await FindAsync(sessionId, id, ct).ConfigureAwait(false);
        if (before is null)
        {
            return NotInSession(id);
        }

        // The approval gate runs first (evaluating against any summary text this call would write, without persisting yet):
        // an unapproved plan refuses before any write, review, or git evidence is looked at.
        if (await CheckPlanApprovalAsync(sessionId, before, parsed, title, text, agentDepth, ct).ConfigureAwait(false) is { } unapproved)
        {
            return unapproved;
        }

        var finishes = parsed == TodoStatus.Done
                       && (before.Status != TodoStatus.Done || before.CommitError is not null);

        // The gate runs before any write: a refusal leaves both the plan summary and the item exactly as they were, with no
        // status change and no commit. The verification it judges is the one the step will hold, so an update that sets none
        // is judged on the stored one.
        if (gate is not null && finishes)
        {
            var decision = await gate.CheckAsync(before, verification ?? before.Verification, workingDirectory, ct).ConfigureAwait(false);
            if (!decision.Allowed)
            {
                return new ToolResult(GateRefusal(decision), IsError: true);
            }
        }

        // Both gates passed: persist the plan summary update (if supplied) before writing the item.
        if (!string.IsNullOrWhiteSpace(text))
        {
            await RequirePlanStore().SetPlanSummaryAsync(sessionId, text, ct).ConfigureAwait(false);
        }

        // A step that starts gets the fingerprint of the worktree it starts from, once: the gate later tells "nothing changed"
        // and "code committed outside this step" apart with it. A reopened step keeps the baseline it already has.
        string? baseline = null;
        if (gate is not null && parsed == TodoStatus.InProgress && before.Status != TodoStatus.InProgress && before.BaselineTree is null)
        {
            baseline = await gate.CaptureBaselineAsync(sessionId, workingDirectory, ct).ConfigureAwait(false);
        }

        var step = commitSubject is null && summary is null && verification is null && baseline is null && artifacts is null
            ? null
            : new TodoStepFields(commitSubject, summary, verification, baseline, artifacts);
        var item = await store.UpdateAsync(id, title, parsed, note, step, ct).ConfigureAwait(false);
        if (item is null)
        {
            return new ToolResult($"No checklist item '#{id}' exists.", IsError: true);
        }

        // A step that leaves done loses an existing approval (code is changing again), while preserving a RequestChanges
        // record, Rounds count, and ReviewedShas watermark so fixing + re-marking done triggers delta auto re-review.
        if (gate is not null && before.Status == TodoStatus.Done && parsed is not null && parsed != TodoStatus.Done)
        {
            var existingVerdict = gate.Ledger.Find(sessionId, item.Id);
            if (existingVerdict is null || existingVerdict.Verdict == ReviewVerdict.Approve)
            {
                gate.Ledger.Forget(sessionId, item.Id);
            }
        }

        var builder = new StringBuilder(96);
        builder.Append("Updated #").Append(item.Id).Append(": ");
        AppendItemLine(builder, item);

        // A step commits when it becomes done; an already-done step with a failed commit is retried by saying done again.
        if (committer is not null && finishes && item.Status == TodoStatus.Done)
        {
            await AppendStepCommitAsync(builder, sessionId, committer, item, ct).ConfigureAwait(false);
        }

        // In-band nudge when all steps in the item's group are now done (ThinkRail alignment).
        if (finishes && item.Status == TodoStatus.Done && !string.IsNullOrEmpty(item.GroupId))
        {
            var allItems = await store.ListAsync(sessionId, ct).ConfigureAwait(false);
            var groupSteps = allItems.Where(entry => string.Equals(entry.GroupId, item.GroupId, StringComparison.Ordinal)).ToList();
            if (groupSteps.Count > 0 && groupSteps.All(static entry => entry.Status == TodoStatus.Done))
            {
                builder.Append("\nAll steps in this group are done; run final verification and request review if not yet reviewed.");
            }
        }

        return new ToolResult(builder.ToString());
    }

    /// <summary>
    /// The approval line the checklist carries while the host requires approval, or null when it carries none: the
    /// preference is off, or this is a session the gate does not judge (a user-driven child, whose updates are never
    /// refused). The state is judged over the very <paramref name="items"/> the checklist is about to print, so the header
    /// and that list cannot disagree, and it is the state the refusal would give, so the two cannot tell different stories.
    /// </summary>
    private async ValueTask<string?> ApprovalHeaderAsync(
        string sessionId,
        int agentDepth,
        IReadOnlyList<TodoItem> items,
        CancellationToken ct)
    {
        if (agentDepth > 0 || planApprovalRequired is not { } required || !required())
        {
            return null;
        }

        var summary = planStore is not null ? await planStore.GetPlanSummaryAsync(sessionId, ct).ConfigureAwait(false) : null;
        return PlanApproval.Status(PlanApproval.Evaluate(summary, items));
    }

    /// <summary>
    /// The plan approval gate. It is a reminder, not a wall: a step of a group whose start it refused once goes through when
    /// it is attempted again, so a model that ignored the reminder cannot be locked out of its own plan. Judged when the
    /// update starts work - from pending or paused to in_progress or done, or a done step reopened; a step already in
    /// progress may be finished, and a done step may say done again (the commit retry). The plan is judged as the update
    /// would leave it, so a title changed in the same call cannot start a step under the approval of its old title. Loose
    /// items are not part of the plan and are never judged. A session driven as a user's own child (<c>AgentDepth</c> above
    /// 0) is not gated: the user is the one driving it. Returns the refusal, or null when the update may go on.
    /// </summary>
    private async ValueTask<ToolResult?> CheckPlanApprovalAsync(
        string sessionId,
        TodoItem before,
        TodoStatus? target,
        string? newTitle,
        string? newSummaryText,
        int agentDepth,
        CancellationToken ct)
    {
        if (agentDepth > 0 || planApprovalRequired is not { } required || !required()
            || target is not (TodoStatus.InProgress or TodoStatus.Done) || before.Status == target
            || before.GroupId is null
            || before.Status == TodoStatus.InProgress)
        {
            return null;
        }

        var summary = planStore is not null ? await planStore.GetPlanSummaryAsync(sessionId, ct).ConfigureAwait(false) : null;
        if (!string.IsNullOrWhiteSpace(newSummaryText))
        {
            // Match SqliteTodoStore.SetPlanSummaryAsync verbatim (no Trim): the simulated hash must equal the exact text that
            // will be persisted so trailing whitespace cannot silently invalidate or mismatch an existing approval.
            summary = summary is null
                ? new PlanSummary(sessionId, newSummaryText, DateTimeOffset.UtcNow)
                : summary with { Text = newSummaryText };
        }

        var items = await store.ListAsync(sessionId, ct).ConfigureAwait(false);
        var state = PlanApproval.Evaluate(
            summary,
            newTitle is null
                ? items
                : [.. items.Select(item => string.Equals(item.Id, before.Id, StringComparison.Ordinal) ? item with { Title = newTitle } : item)]);
        if (state == PlanApprovalState.Approved)
        {
            return null;
        }

        // The first attempt is refused and remembered; the second goes through. Remembering is keyed by the step, so a plan
        // revised in between does not re-interrupt a step that was already told once.
        lock (remindedLock)
        {
            if (!reminded.Add((sessionId, before.Id)))
            {
                return null;
            }
        }

        return new ToolResult(PlanApproval.Refusal(state), IsError: true);
    }

    /// <summary>
    /// The gate's refusal as the tool's error text: the reason, then what the model has to do instead. Both are already
    /// model-facing English, so they are joined and never reworded here.
    /// </summary>
    private static string GateRefusal(StepGateDecision decision)
    {
        var builder = new StringBuilder(256);
        builder.Append(decision.Reason ?? "The step gate refused to mark this step done.");
        if (!string.IsNullOrWhiteSpace(decision.NextStep))
        {
            builder.Append('\n').Append(decision.NextStep);
        }

        return builder.ToString();
    }

    private async ValueTask AppendStepCommitAsync(StringBuilder builder, string sessionId, IStepCommitter stepCommitter, TodoItem item, CancellationToken ct)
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
                    .Append(" — the item stays done; fix the cause and call update with status done again or let the user retry");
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
            // The tool result already carries the failure; this write only opens the retry path, and a failure of that
            // write is exactly the kind of invisible second failure the diagnostics channel exists for. The session id
            // rides in the message because Report writes the area alone, and a bare "todo.commit-result" line names
            // neither the conversation nor the item.
            ForgeLog.Error("todo.commit-result", $"session={sessionId} item={id}", exception);
        }
    }

    private async ValueTask<ToolResult> RemoveAsync(string sessionId, string? id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return new ToolResult($"{Name} remove requires the 'id' of an item.", IsError: true);
        }

        var existing = await FindAsync(sessionId, id, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return NotInSession(id);
        }

        if (existing.Status == TodoStatus.Done)
        {
            return new ToolResult(
                $"Cannot remove done step '#{id}': completed steps are kept as the session's record (reopen or add a follow-up step instead).",
                IsError: true);
        }

        if (gate is not null && gate.Ledger.TryGetReviewPending(sessionId, existing.Id, out _))
        {
            return new ToolResult(
                $"Cannot remove step '#{id}' while a review is currently running for it.",
                IsError: true);
        }

        return await store.RemoveAsync(id, ct).ConfigureAwait(false)
            ? new ToolResult($"Removed #{id}.")
            : new ToolResult($"No checklist item '#{id}' exists.", IsError: true);
    }

    private async ValueTask<ToolResult> PlanSummaryGetAsync(string sessionId, CancellationToken ct)
    {
        var summary = planStore is not null ? await planStore.GetPlanSummaryAsync(sessionId, ct).ConfigureAwait(false) : null;
        return summary is null
            ? new ToolResult("No plan summary has been written for this session yet.")
            : new ToolResult(summary.Text);
    }

    private async ValueTask<ToolResult> PlanSummarySetAsync(string sessionId, string? text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new ToolResult($"{Name} requires a non-empty 'planSummary' for the plan summary.", IsError: true);
        }

        var summary = await RequirePlanStore().SetPlanSummaryAsync(sessionId, text, ct).ConfigureAwait(false);
        return new ToolResult($"Plan summary saved ({summary.Text.Length} characters).");
    }

    private ITodoGroupStore RequireGroupStore() =>
        groupStore ?? throw new NotSupportedException("This todo store does not keep groups.");

    private IPlanStore RequirePlanStore() =>
        planStore ?? throw new NotSupportedException("This todo store does not keep plan summaries.");

    private async ValueTask<TodoItem?> FindAsync(string sessionId, string id, CancellationToken ct)
    {
        var items = await store.ListAsync(sessionId, ct).ConfigureAwait(false);
        for (var index = 0; index < items.Count; index++)
        {
            if (string.Equals(items[index].Id, id, StringComparison.Ordinal))
            {
                return items[index];
            }
        }

        return null;
    }

    private static ToolResult NotInSession(string id) =>
        new($"No todo item '{id}' in this session.", IsError: true);

    /// <summary>One list line: <c>  2. t_bbb title · in_progress · commit abcdef0</c>, its note and step fields below.</summary>
    private static void AppendStep(StringBuilder builder, int position, TodoItem item)
    {
        builder.Append("  ").Append(position).Append(". ").Append(item.Id).Append(' ').Append(item.Title)
            .Append(" · ").Append(StatusName(item.Status));
        var commits = item.AllCommitIds();
        if (commits.Count > 0)
        {
            builder.Append(commits.Count == 1 ? " · commit " : " · commits ");
            for (var c = 0; c < commits.Count; c++)
            {
                if (c > 0)
                {
                    builder.Append(", ");
                }

                var sha = commits[c];
                builder.Append(sha.AsSpan(0, Math.Min(ShortCommitLength, sha.Length)));
            }
        }
        else if (!string.IsNullOrWhiteSpace(item.CommitError))
        {
            builder.Append(" · commit failed: ");
            AppendCompact(builder, item.CommitError, ListErrorLimit);
        }

        AppendField(builder, "note", item.Note);
        AppendField(builder, "commitSubject", item.CommitSubject);
        AppendField(builder, "summary", item.Summary);
        AppendField(builder, "verification", item.Verification);
        if (item.Artifacts is { Count: > 0 })
        {
            var nonCommit = item.Artifacts.Where(static a => a.Kind != TodoArtifactKind.Commit).ToList();
            if (nonCommit.Count > 0)
            {
                AppendField(
                    builder,
                    "artifacts",
                    string.Join(", ", nonCommit.Select(static a => $"{a.Kind.ToString().ToLowerInvariant()}:{a.Value}")));
            }
        }

        builder.Append('\n');
    }

    /// <summary>The one-line echo of an update: <c>title · status — note</c>, with neither step fields nor commit details.</summary>
    private static void AppendItemLine(StringBuilder builder, TodoItem item)
    {
        builder.Append(item.Title).Append(" · ").Append(StatusName(item.Status));
        if (!string.IsNullOrWhiteSpace(item.Note))
        {
            builder.Append(" — ").Append(item.Note);
        }
    }

    private static string StatusName(TodoStatus status) => status switch
    {
        TodoStatus.Done => "done",
        TodoStatus.InProgress => "in_progress",
        _ => "pending",
    };

    private static void AppendField(StringBuilder builder, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        builder.Append("\n     ").Append(label).Append(": ");
        AppendCompact(builder, value, ListFieldLimit);
    }

    /// <summary>Appends <paramref name="text"/> on one line (whitespace runs collapse to a space), cut at <paramref name="limit"/> characters.</summary>
    private static void AppendCompact(StringBuilder builder, string text, int limit)
    {
        var written = 0;
        var gap = false;
        for (var index = 0; index < text.Length; index++)
        {
            var current = text[index];
            if (char.IsWhiteSpace(current))
            {
                gap = written > 0;
                continue;
            }

            if (written + (gap ? 2 : 1) > limit)
            {
                if (char.IsHighSurrogate(builder[builder.Length - 1]))
                {
                    builder.Length--;
                }

                builder.Append('…');
                return;
            }

            if (gap)
            {
                builder.Append(' ');
                written++;
                gap = false;
            }

            builder.Append(current);
            written++;
        }
    }

    private static IReadOnlyList<TodoArtifact>? ParseArtifacts(JsonElement parent)
    {
        if (!parent.TryGetProperty("artifacts", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("'artifacts' must be an array of { kind, value } objects.");
        }

        var list = new List<TodoArtifact>();
        foreach (var entry in element.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Each artifact must be an object with 'kind' and 'value'.");
            }

            var kindRaw = JsonArguments.OptionalString(entry, "kind")?.Trim().ToLowerInvariant();
            var value = JsonArguments.OptionalString(entry, "value")?.Trim();
            if (string.IsNullOrWhiteSpace(kindRaw) || string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("Each artifact requires non-empty 'kind' and 'value'.");
            }

            var kind = kindRaw switch
            {
                "file" => TodoArtifactKind.File,
                "spec" => TodoArtifactKind.Spec,
                "change" => TodoArtifactKind.Change,
                "commit" => TodoArtifactKind.Commit,
                _ => throw new ArgumentException($"Artifact kind '{kindRaw}' must be one of file, spec, change, commit."),
            };
            list.Add(new TodoArtifact(kind, value));
        }

        return list;
    }

    private static IReadOnlyList<TodoWriteItem>? ParseWriteItems(JsonElement parent)
    {
        if (!parent.TryGetProperty("items", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("'items' must be an array.");
        }

        var list = new List<TodoWriteItem>();
        foreach (var entry in element.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Each item in 'items' must be a JSON object.");
            }

            var title = JsonArguments.OptionalText(entry, "title");
            if (string.IsNullOrWhiteSpace(title))
            {
                throw new ArgumentException("Each item in 'items' requires a non-empty 'title'.");
            }

            TodoStatus? parsedStatus = null;
            var statusRaw = JsonArguments.OptionalString(entry, "status");
            if (statusRaw is not null)
            {
                if (!TryParseStatus(statusRaw, out var value))
                {
                    throw new ArgumentException($"Item status '{statusRaw}' must be pending, in_progress or done.");
                }

                parsedStatus = value;
            }

            list.Add(new TodoWriteItem(
                JsonArguments.OptionalString(entry, "id"),
                title,
                parsedStatus,
                JsonArguments.OptionalString(entry, "note"),
                JsonArguments.OptionalString(entry, "commitSubject"),
                JsonArguments.OptionalString(entry, "summary"),
                JsonArguments.OptionalString(entry, "verification"),
                ParseArtifacts(entry)));
        }

        return list;
    }

    private static bool TryParseStatus(string value, out TodoStatus status)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "pending":
            case "todo":
            case "open":
                status = TodoStatus.Pending;
                return true;
            case "in_progress":
            case "in-progress":
            case "inprogress":
            case "doing":
            case "running":
                status = TodoStatus.InProgress;
                return true;
            case "done":
            case "completed":
            case "closed":
                status = TodoStatus.Done;
                return true;
            default:
                status = TodoStatus.Pending;
                return false;
        }
    }
}
