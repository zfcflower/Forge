using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Lays out or reconciles the session's grouped plan, preserving progress on steps matched by title.</summary>
public sealed class TodoWriteTool : ITool
{
    public const string Name = "todo_write";

    private const string SchemaJson =
        """{"type":"object","properties":{"groups":{"type":"array","description":"Task groups to reconcile (never touches loose items).","items":{"type":"object","properties":{"title":{"type":"string","description":"Short outcome title."},"todos":{"type":"array","description":"Ordered steps.","items":{"type":"object","properties":{"title":{"type":"string","description":"Imperative outcome title."},"status":{"type":"string","enum":["pending","in_progress","done"],"description":"Initial status (default pending; ignored for existing steps)."},"note":{"type":"string","description":"Short secondary detail."}},"required":["title"],"additionalProperties":false}}},"required":["title","todos"],"additionalProperties":false}}},"required":["groups"],"additionalProperties":false}""";

    private const string Description =
        "Reconcile grouped plan tasks losslessly: matches existing steps by group+step title (preserving status/summary/id; never resets in_progress/done), creates unmatched steps, drops omitted uncompleted steps, and preserves loose and done items. Use `todo_update`, or `todo_add` (via `run_code` when active), for single edits.";

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;
    private volatile bool stepReviews;

    public TodoWriteTool(ITodoStore store, bool stepReviews = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        groupStore = store as ITodoGroupStore;
        this.stepReviews = stepReviews;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.Write;

    /// <summary>
    /// With agent-triggered step reviews on, a new step cannot start as <c>done</c>: steps are completed through
    /// <c>todo_update</c>, which commits them and lets their step review approve the work.
    /// </summary>
    public void SetStepReviews(bool enabled) => stepReviews = enabled;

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

        var groups = new List<TodoWriteGroup>();
        try
        {
            var groupsElement = TodoToolSupport.RequireArray(document.RootElement, Name, "groups");
            var groupIndex = 0;
            foreach (var groupElement in groupsElement.EnumerateArray())
            {
                groupIndex++;
                if (groupElement.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException(
                        ToolArgumentError.Refusal(Name, $"group {groupIndex} must be an object"));
                }

                var groupTitle = RequiredTitle(groupElement, $"group {groupIndex}");
                if (!groupElement.TryGetProperty("todos", out var todosElement) || todosElement.ValueKind == JsonValueKind.Null)
                {
                    throw new ArgumentException(
                        ToolArgumentError.Refusal(Name, $"group {groupIndex} requires a 'todos' array"));
                }

                if (todosElement.ValueKind != JsonValueKind.Array)
                {
                    throw new ArgumentException(
                        ToolArgumentError.Refusal(Name, $"group {groupIndex} 'todos' must be an array"));
                }

                var todos = new List<TodoWriteItem>();
                var itemIndex = 0;
                foreach (var itemElement in todosElement.EnumerateArray())
                {
                    itemIndex++;
                    if (itemElement.ValueKind != JsonValueKind.Object)
                    {
                        throw new ArgumentException(
                            ToolArgumentError.Refusal(Name, $"group {groupIndex} item {itemIndex} must be an object"));
                    }

                    var title = RequiredTitle(itemElement, $"group {groupIndex} item {itemIndex}");
                    var status = TodoToolSupport.OptionalStatus(itemElement, Name, "status");
                    if (stepReviews && status == TodoStatus.Done)
                    {
                        throw new ArgumentException(ToolArgumentError.Refusal(
                            Name,
                            "todo_write cannot create a step with status \"done\" while step reviews are on: add it pending or in_progress and finish it with todo_update status done, which commits the step and needs its step review to approve."));
                    }

                    var note = TodoToolSupport.OptionalString(itemElement, Name, "note");
                    todos.Add(new TodoWriteItem(title, status, note));
                }

                groups.Add(new TodoWriteGroup(groupTitle, todos));
            }
        }
        catch (ArgumentException exception)
        {
            return new ToolResult(exception.Message, IsError: true);
        }

        try
        {
            await store.ReplaceAllAsync(context.SessionId, groups, ct).ConfigureAwait(false);
            var items = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
            var storedGroups = groupStore is not null
                ? await groupStore.ListGroupsAsync(context.SessionId, ct).ConfigureAwait(false)
                : [];
            var plan = TodoPlanView.Build(storedGroups, items);
            if (plan.Count == 0)
            {
                return new ToolResult("Cleared the plan.");
            }

            var text = TodoToolSupport.WithNudges(
                $"Wrote the plan ({plan.Count} item(s) total):\n{TodoToolSupport.FormatPlan(plan)}",
                plan.ConsistencyNudge());
            return new ToolResult(text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }

    private static string RequiredTitle(JsonElement element, string location)
    {
        if (!element.TryGetProperty("title", out var titleElement) || titleElement.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException(ToolArgumentError.Refusal(Name, $"{location} requires a non-empty 'title'"));
        }

        var title = titleElement.GetString()!;
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException(ToolArgumentError.Refusal(Name, $"{location} requires a non-empty 'title'"));
        }

        return title;
    }
}
