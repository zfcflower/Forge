using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Sets (or clears, with an empty string) the plan-level cumulative completion summary.</summary>
public sealed class TodoPlanSummaryTool : ITool
{
    public const string Name = "todo_plan_summary";

    private const string SchemaJson =
        """{"type":"object","properties":{"summary":{"type":"string","description":"The CUMULATIVE completion summary for the WHOLE plan — everything accomplished across every task and every completion, not a recap of the last step. If a summary from an earlier completion already exists (a plan that gained new work and finished again — the done-flip nudge shows it to you), EXTEND it: carry every earlier point forward and add the new work, never narrow it down to only the most recent step. Write it in the PR-body shape so a host can use it as a PR body as-is: three H2 sections in order — '## Summary' (what and why in prose, decisions the diff can't show, 'Closes #NNN' when issue-driven), '## Changes' (plan-scale cross-cutting notes: migrations, scope drift, new/dropped deps, renames — NOT a restatement of the step titles; the auto '## Plan' section already lists them with their own summaries), '## Testing' (end-to-end checks beyond per-step verification, each as a bullet in the shape 'check → result', or the honest 'not verified'). Include anything left undone or deferred inside the matching section — an omission reads as 'nothing left'. Empty string clears it."}},"required":["summary"],"additionalProperties":false}""";

    private const string Description =
        "Set the plan's overall completion summary — a short, CUMULATIVE handoff note covering EVERYTHING done across the whole plan (all tasks, all completions), not just the last step. Call it right after the last open item flips done (the todo_update result nudges you). When a summary from an earlier completion still exists, EXTEND it rather than rewriting from scratch. Shape it as a PR body (three H2 sections: '## Summary' / '## Changes' / '## Testing') — the host prepends this verbatim when it renders the PR body, so a well-shaped summary ships as-is. Not per-item: an item's own summary goes on todo_update's summary field.";

    private readonly ITodoStore store;
    private readonly IPlanStore? planStore;

    public TodoPlanSummaryTool(ITodoStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        planStore = store as IPlanStore;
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

        string summary;
        try
        {
            summary = TodoToolSupport.RequireString(document.RootElement, "summary");
        }
        catch (ArgumentException exception)
        {
            return new ToolResult($"{Name} {exception.Message}", IsError: true);
        }

        try
        {
            if (planStore is null)
            {
                return new ToolResult($"{Name} failed: This todo store does not keep plan summaries.", IsError: true);
            }

            var text = summary.Trim();
            if (text.Length == 0)
            {
                await planStore.ClearPlanSummaryAsync(context.SessionId, ct).ConfigureAwait(false);
                return new ToolResult("Plan summary cleared.");
            }

            await planStore.SetPlanSummaryAsync(context.SessionId, text, ct).ConfigureAwait(false);
            var items = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
            var open = 0;
            for (var index = 0; index < items.Count; index++)
            {
                if (items[index].Status != TodoStatus.Done)
                {
                    open++;
                }
            }

            if (open > 0)
            {
                return new ToolResult(TodoToolSupport.WithNudges(
                    "Plan summary saved.",
                    $"note: {open} item(s) are still open — the summary shows once everything is done."));
            }

            return new ToolResult("Plan summary saved.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }
}
