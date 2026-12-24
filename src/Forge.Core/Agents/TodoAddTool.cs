using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Adds one item to the session's TODO plan - into a group, after an existing step, or loose.</summary>
public sealed class TodoAddTool : ITool
{
    public const string Name = "todo_add";

    private const string SchemaJson =
        """{"type":"object","properties":{"title":{"type":"string","description":"Imperative outcome title."},"group":{"type":"string","description":"Task group title (created if new). Omit `group` and `after` for a loose item."},"after":{"type":"string","description":"Id of a grouped step to insert right after (overrides `group`)."},"note":{"type":"string","description":"Short secondary detail."}},"required":["title"],"additionalProperties":false}""";

    private const string Description =
        "Add one item to the TODO plan without touching other items. Pass `group` to append to a task, `after` to insert after a grouped step, or omit both for a loose item (promote loose items before executing). Prefer over `todo_write` for single additions.";

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;

    public TodoAddTool(ITodoStore store)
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

        var root = document.RootElement;
        string title;
        string? group;
        string? after;
        string? note;
        try
        {
            title = TodoToolSupport.RequireNonEmptyString(root, Name, "title");
            group = TodoToolSupport.OptionalText(root, Name, "group");
            after = TodoToolSupport.OptionalText(root, Name, "after");
            note = TodoToolSupport.OptionalString(root, Name, "note");
        }
        catch (ArgumentException exception)
        {
            return new ToolResult(exception.Message, IsError: true);
        }

        try
        {
            if (after is not null)
            {
                var items = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
                var anchor = items.FirstOrDefault(item => string.Equals(item.Id, after, StringComparison.Ordinal));
                if (anchor is null)
                {
                    return new ToolResult($"No step with id \"{after}\" to insert after.", IsError: true);
                }

                if (anchor.GroupId is null)
                {
                    return new ToolResult(
                        $"\"{after}\" is a loose item — anchor to a step inside a task, or pass `group` to append there (loose items are promoted into a group, not grown with siblings).",
                        IsError: true);
                }
            }

            string? groupId = null;
            if (after is null && group is not null)
            {
                if (groupStore is null)
                {
                    return new ToolResult($"{Name} failed: This todo store does not keep groups.", IsError: true);
                }

                var target = await groupStore.FindOrCreateGroupAsync(context.SessionId, group, ct).ConfigureAwait(false);
                groupId = target.Id;
            }

            var item = await store
                .AddAsync(new TodoAddRequest(context.SessionId, title, note, after, groupId, TodoOrigin.Agent), ct)
                .ConfigureAwait(false);
            var allItems = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
            var text = TodoToolSupport.WithNudges(
                $"Added: {TodoToolSupport.FormatTodo(item)}",
                TodoToolSupport.ConsistencyNudge(allItems));
            return new ToolResult(text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }
}
