using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Adds one item to the session's TODO plan - into a group, after an existing step, or loose.</summary>
public sealed class TodoAddTool : ITool
{
    public const string Name = "todo_add";

    private const string SchemaJson =
        """{"type":"object","properties":{"title":{"type":"string","description":"The step's one-line title: imperative and about the change/outcome, short and scannable — not the process (\"make a plan\", \"read the files\") and not agent bookkeeping (that goes in note)."},"group":{"type":"string","description":"Title of the group (task) to append into — created if it doesn't exist yet. Omit `group` and `after` to drop a raw item into the loose queue (a shared scratchpad with the user) — do that for unprocessed notes, not for work you are about to execute: a loose item you take into work gets promoted into a proper group first (see the skill)."},"after":{"type":"string","description":"Id of an existing step to insert right after — the surgical mid-plan insert. Must be a step inside a task, never one of the user's own loose items. When given, `group` is ignored (the new item joins that step's group)."},"note":{"type":"string","description":"A short secondary line (origin hint or detail)."}},"required":["title"],"additionalProperties":false}""";

    private const string Description =
        "Add one item to this chat's TODO plan without touching the rest. Pass `group` (the task it belongs to — created if new) to append it as that task's next step, `after` (the id of an existing step **inside a task**) to insert it right after that step, or omit both to drop a raw item into the loose queue — the shared pre-work scratchpad you and the user both write to. Loose is for unprocessed notes/kernels only; when you actually take a loose item into work you promote it into a group first (see the skill). An `after` pointing at a loose item is rejected. Prefer this over todo_write for a single addition, which never disturbs existing (esp. done) items.";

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
            title = TodoToolSupport.RequireNonEmptyString(root, "title");
            group = TodoToolSupport.OptionalText(root, "group");
            after = TodoToolSupport.OptionalText(root, "after");
            note = TodoToolSupport.OptionalString(root, "note");
        }
        catch (ArgumentException exception)
        {
            return new ToolResult($"{Name} {exception.Message}", IsError: true);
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
