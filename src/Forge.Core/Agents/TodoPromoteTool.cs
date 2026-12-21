using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Promotes one loose item into a group of its own in a single atomic step (same id, same title unless overridden).</summary>
public sealed class TodoPromoteTool : ITool
{
    public const string Name = "todo_promote";

    private const string SchemaJson =
        """{"type":"object","properties":{"id":{"type":"string","description":"Id of the loose item to promote (must be a loose-lane item — a grouped step is already in a group, so promotion doesn't apply)."},"title":{"type":"string","description":"Optional override for the new group's title. When omitted, the loose item's own title becomes the group title verbatim — preserve the user's wording unless you have a clear reason to rephrase."}},"required":["id"],"additionalProperties":false}""";

    private const string Description =
        "Promote one loose item into a group of its own in a single atomic step. The item disappears from the loose lane and a group inherits its id (and its title, unless you pass `title`). No duplicate window and no `todo_remove` dance — this IS the promotion. Use it the moment you take a loose item into work (typically a user-authored ask): one `todo_promote`, then `todo_add` the first step and flip it `in_progress`. The empty group is a valid \"task taken, plan forming\" state — don't backfill it with a synthetic placeholder.";

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;

    public TodoPromoteTool(ITodoStore store)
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
        string id;
        string? title;
        try
        {
            id = TodoToolSupport.RequireString(root, "id");
            title = TodoToolSupport.OptionalString(root, "title");
        }
        catch (ArgumentException exception)
        {
            return new ToolResult($"{Name} {exception.Message}", IsError: true);
        }

        try
        {
            if (groupStore is null)
            {
                return new ToolResult($"{Name} failed: This todo store does not keep groups.", IsError: true);
            }

            var result = await groupStore.PromoteAsync(id, title, ct).ConfigureAwait(false);
            if (result.Failure is { } failure)
            {
                return new ToolResult(FailureMessage(failure, id, title), IsError: true);
            }

            var group = result.Group!;
            var items = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
            var groups = await groupStore.ListGroupsAsync(context.SessionId, ct).ConfigureAwait(false);
            var plan = TodoPlanView.Build(groups, items);
            var text = TodoToolSupport.WithNudges(
                $"Promoted {id} → group \"{group.Title}\" ({group.Id}). Add its first step with todo_add group:\"{group.Title}\" and flip it in_progress.",
                plan.ConsistencyNudge());
            return new ToolResult(text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }

    private static string FailureMessage(TodoPromoteFailure failure, string id, string? title) => failure switch
    {
        TodoPromoteFailure.UnknownId =>
            $"No TODO with id \"{id}\". Check the id with todo_list; a stale id from an older plan read never matches.",
        TodoPromoteFailure.GroupedStep =>
            $"\"{id}\" is already a step inside a group. Promotion only applies to loose items (todo_promote adds a group of its own; a grouped step is already in one).",
        TodoPromoteFailure.EmptyTitle =>
            $"Resolved group title is empty{(!string.IsNullOrEmpty(title) ? $" (override \"{title}\" normalized to nothing)" : string.Empty)}. Pass a non-empty `title:` so the group has an addressable name for later todo_add group: calls.",
        TodoPromoteFailure.TitleCollision =>
            $"A group titled {(!string.IsNullOrEmpty(title) ? $"\"{title}\"" : "the loose item's title")} already exists. Pass a disambiguating `title:` on todo_promote (a silent merge would make the loose ask disappear without adding any step).",
        _ => $"No TODO with id \"{id}\".",
    };
}
