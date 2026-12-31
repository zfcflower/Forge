using System.Text.Json;
using Forge.Abstractions;
using Forge.Logging;

namespace Forge.Core.Agents;

/// <summary>Lays out or reconciles the session's grouped plan, preserving progress on steps matched by title.</summary>
public sealed class TodoWriteTool : ITool
{
    public const string Name = "todo_write";

    private const string SchemaJson =
        """{"type":"object","properties":{"groups":{"type":"array","description":"Task groups to reconcile (ignores loose items).","items":{"type":"object","properties":{"title":{"type":"string","description":"Short outcome title."},"todos":{"type":"array","description":"Ordered steps.","items":{"type":"object","properties":{"title":{"type":"string","description":"Imperative title."},"status":{"type":"string","enum":["pending","in_progress","done"],"description":"Initial status (default pending; ignored if existing)."},"note":{"type":"string","description":"Short detail."}},"required":["title"],"additionalProperties":false}}},"required":["title","todos"],"additionalProperties":false}}},"required":["groups"],"additionalProperties":false}""";

    private const string Description =
        "Reconcile grouped plan tasks losslessly by group+step title (preserves status/summary/id; never resets in_progress/done; keeps loose/done items; drops omitted uncompleted). Use `todo_update` or `todo_add` (via `run_code` when active) for single edits.";

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;
    private readonly IStepCommitter? committer;

    public TodoWriteTool(ITodoStore store, IStepCommitter? committer = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        groupStore = store as ITodoGroupStore;
        this.committer = committer;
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
            IReadOnlyList<TodoItem> beforeItems = committer is null
                ? []
                : await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
            await store.ReplaceAllAsync(context.SessionId, groups, ct).ConfigureAwait(false);
            var items = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
            if (committer is not null)
            {
                var active = items.FirstOrDefault(static item => item.Status == TodoStatus.InProgress);
                if (active is not null)
                {
                    await TryStepStartedAsync(committer, active, ct).ConfigureAwait(false);
                }

                foreach (var previous in beforeItems)
                {
                    if (previous.Status == TodoStatus.InProgress
                        && !string.Equals(previous.Id, active?.Id, StringComparison.Ordinal))
                    {
                        await TryStepRemovedAsync(committer, previous, ct).ConfigureAwait(false);
                    }
                }
            }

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
