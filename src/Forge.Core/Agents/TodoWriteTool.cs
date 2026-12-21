using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Lays out or reconciles the session's grouped plan, preserving progress on steps matched by title.</summary>
public sealed class TodoWriteTool : ITool
{
    public const string Name = "todo_write";

    private const string SchemaJson =
        """{"type":"object","properties":{"groups":{"type":"array","description":"The plan as tasks: one group per user ask (title = the outcome), each carrying its ordered steps. Use a 1–2-step group only when the user explicitly asked for a plan; otherwise plans start at three substantive steps. Loose items are the shared raw-input queue — todo_write never touches them.","items":{"type":"object","properties":{"title":{"type":"string","description":"The task's short name — an outcome (\"Fix login redirect\"), not a process."},"todos":{"type":"array","description":"The task's ordered steps.","items":{"type":"object","properties":{"title":{"type":"string","description":"The step's one-line title: imperative and about the change/outcome, short and scannable — not the process (\"make a plan\", \"read the files\") and not agent bookkeeping (that goes in note)."},"status":{"type":"string","enum":["pending","in_progress","done"],"description":"Initial status (defaults to pending)."},"note":{"type":"string","description":"A short secondary line."}},"required":["title"],"additionalProperties":false}}},"required":["title","todos"],"additionalProperties":false}}},"required":["groups"],"additionalProperties":false}""";

    private const string Description =
        "Lay out or reconcile the plan as these groups — one group per task (a user ask; title = the outcome), each with its ordered steps. This RECONCILES, it does not destructively replace: written steps are matched to existing ones by group title + step title and keep their status/summary/id, so re-running it is safe and lossless (a re-listed in-progress or done step is NOT reset — status advances only via todo_update, and a status you pass here for an existing step is ignored). Unmatched written steps are created; your steps you omit are dropped; loose items and completed (done) items are always preserved. Keep step titles stable across a re-plan — a reworded title reads as a new step. For a single change prefer todo_add/todo_update (cheaper than restating the whole plan).";

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;

    public TodoWriteTool(ITodoStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        groupStore = store as ITodoGroupStore;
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

        var groups = new List<TodoWriteGroup>();
        try
        {
            var groupsElement = TodoToolSupport.RequireArray(document.RootElement, "groups");
            var groupIndex = 0;
            foreach (var groupElement in groupsElement.EnumerateArray())
            {
                groupIndex++;
                if (groupElement.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException($"group {groupIndex} must be an object.");
                }

                var groupTitle = RequiredTitle(groupElement, $"group {groupIndex}");
                if (!groupElement.TryGetProperty("todos", out var todosElement) || todosElement.ValueKind == JsonValueKind.Null)
                {
                    throw new ArgumentException($"group {groupIndex} requires a 'todos' array.");
                }

                if (todosElement.ValueKind != JsonValueKind.Array)
                {
                    throw new ArgumentException($"group {groupIndex} 'todos' must be an array.");
                }

                var todos = new List<TodoWriteItem>();
                var itemIndex = 0;
                foreach (var itemElement in todosElement.EnumerateArray())
                {
                    itemIndex++;
                    if (itemElement.ValueKind != JsonValueKind.Object)
                    {
                        throw new ArgumentException($"group {groupIndex} item {itemIndex} must be an object.");
                    }

                    var title = RequiredTitle(itemElement, $"group {groupIndex} item {itemIndex}");
                    var status = TodoToolSupport.OptionalStatus(itemElement, "status");
                    var note = TodoToolSupport.OptionalString(itemElement, "note");
                    todos.Add(new TodoWriteItem(title, status, note));
                }

                groups.Add(new TodoWriteGroup(groupTitle, todos));
            }
        }
        catch (ArgumentException exception)
        {
            return new ToolResult($"{Name} {exception.Message}", IsError: true);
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
            throw new ArgumentException($"{location} requires a non-empty 'title'.");
        }

        var title = titleElement.GetString()!;
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException($"{location} requires a non-empty 'title'.");
        }

        return title;
    }
}
