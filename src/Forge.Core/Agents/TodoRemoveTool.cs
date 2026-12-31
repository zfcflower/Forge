using Forge.Abstractions;
using Forge.Core.Tools;

namespace Forge.Core.Agents;

/// <summary>Deletes one item from the session's TODO plan and clears its review ledger record.</summary>
public sealed class TodoRemoveTool : ITool
{
    public const string Name = "todo_remove";

    private const string SchemaJson =
        """{"type":"object","properties":{"id":{"type":"string","description":"Id of the item to remove."}},"required":["id"],"additionalProperties":false}""";

    private const string Description =
        "Delete an item by id (only when asked; done/under-review items refused; finish via `todo_update` (`done`)).\n"
        + "Promote loose items with `todo_promote`.";

    private readonly ITodoStore store;
    private readonly StepReviewLedger? ledger;
    private readonly IStepCommitter? committer;

    public TodoRemoveTool(ITodoStore store, StepReviewLedger? ledger = null, IStepCommitter? committer = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        this.ledger = ledger;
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

        string id;
        try
        {
            id = TodoToolSupport.RequireString(document.RootElement, Name, "id");
        }
        catch (ArgumentException exception)
        {
            return new ToolResult(exception.Message, IsError: true);
        }

        try
        {
            var items = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
            var item = items.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (item is null)
            {
                return new ToolResult($"No TODO with id \"{id}\".", IsError: true);
            }

            if (item.Status == TodoStatus.Done)
            {
                return new ToolResult(
                    $"TODO \"{id}\" is already done — completed steps are the plan's history and can't be removed.",
                    IsError: true);
            }

            if (ledger is not null && ledger.TryGetReviewPending(context.SessionId, id, out _))
            {
                return new ToolResult(
                    $"TODO \"{id}\" is currently under review — wait for the review to finish before removing it.",
                    IsError: true);
            }

            if (!await store.RemoveAsync(id, ct).ConfigureAwait(false))
            {
                return new ToolResult($"No TODO with id \"{id}\".", IsError: true);
            }

            if (committer is not null)
            {
                try
                {
                    await committer.StepRemovedAsync(item, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    Forge.Logging.ForgeLog.Warn("step-window", $"could not drop the work window of step '{id}': {exception.Message}");
                }
            }

            ledger?.Forget(context.SessionId, id);
            return new ToolResult($"Removed {id}.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }
}
