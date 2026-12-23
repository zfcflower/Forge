using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Sets (or clears, with an empty string) the plan-level cumulative completion summary.</summary>
public sealed class TodoPlanSummaryTool : ITool
{
    public const string Name = "todo_plan_summary";

    private const string SchemaJson =
        """{"type":"object","properties":{"summary":{"type":"string","description":"Cumulative PR-body summary across all tasks: `## Summary`, `## Changes`, `## Testing` (bullets as `check → result`). Extend any existing summary; empty clears."}},"required":["summary"],"additionalProperties":false}""";

    private const string Description =
        "Set the plan's cumulative PR-body completion summary (`## Summary` / `## Changes` / `## Testing`). Call after the last step flips `done`; extend any prior summary instead of overwriting it.";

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
