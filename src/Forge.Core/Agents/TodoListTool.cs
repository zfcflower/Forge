using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// Reads the session's TODO plan - loose items plus named groups - optionally filtered by status, in rendered-line pages
/// bounded by the session's output budget. Read-only, so the approval policy never asks for it.
/// </summary>
public sealed class TodoListTool : ITool
{
    public const string Name = "todo_list";

    private const string SchemaJson =
        """{"type":"object","properties":{"status":{"type":"string","enum":["pending","in_progress","done"],"description":"Filter by status across groups. Omit for the whole plan."},"offset":{"type":"integer","minimum":0,"description":"0-based line offset for paging (default 0; continue with same status filter, restart from 0 after plan edits)."}},"additionalProperties":false}""";

    private const string Description =
        "Read this chat's TODO plan (loose items and grouped steps, optional status filter). Re-read before picking the next item, after user input, and before finishing.";

    private readonly ITodoStore store;
    private readonly ITodoGroupStore? groupStore;
    private readonly OutputBudget budget;

    public TodoListTool(ITodoStore store, OutputBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        groupStore = store as ITodoGroupStore;
        this.budget = budget ?? OutputBudget.Default;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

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
        string? statusText = null;
        TodoStatus? status = null;
        var offset = 0;
        try
        {
            statusText = TodoToolSupport.OptionalString(root, Name, "status");
            if (statusText is not null)
            {
                if (!TodoToolSupport.TryParseStatus(statusText, out var parsed))
                {
                    return new ToolResult(
                        ToolArgumentError.Refusal(Name, "'status' must be one of pending, in_progress or done"),
                        IsError: true);
                }

                status = parsed;
            }

            if (root.TryGetProperty("offset", out var offsetElement) && offsetElement.ValueKind != JsonValueKind.Null)
            {
                if (offsetElement.ValueKind != JsonValueKind.Number || !offsetElement.TryGetInt32(out offset))
                {
                    return new ToolResult(
                        ToolArgumentError.WrongType(Name, "offset", ToolArgumentError.KindOf(offsetElement.ValueKind)),
                        IsError: true);
                }

                if (offset < 0)
                {
                    return new ToolResult(
                        ToolArgumentError.Refusal(Name, "Use a nonnegative integer offset"),
                        IsError: true);
                }
            }
        }
        catch (ArgumentException exception)
        {
            return new ToolResult(exception.Message, IsError: true);
        }

        try
        {
            var items = await store.ListAsync(context.SessionId, ct).ConfigureAwait(false);
            var groups = groupStore is not null
                ? await groupStore.ListGroupsAsync(context.SessionId, ct).ConfigureAwait(false)
                : [];
            var plan = TodoPlanView.Build(groups, items);

            string rendered;
            if (status is { } wanted)
            {
                var filtered = new List<TodoItem>();
                foreach (var group in plan.Groups)
                {
                    var steps = plan.Steps[group.Id];
                    for (var index = 0; index < steps.Count; index++)
                    {
                        if (steps[index].Status == wanted)
                        {
                            filtered.Add(steps[index]);
                        }
                    }
                }

                for (var index = 0; index < plan.Loose.Count; index++)
                {
                    if (plan.Loose[index].Status == wanted)
                    {
                        filtered.Add(plan.Loose[index]);
                    }
                }

                rendered = filtered.Count > 0
                    ? string.Join('\n', filtered.Select(TodoToolSupport.FormatTodo))
                    : $"No {statusText} TODOs.";
            }
            else
            {
                rendered = plan.Count > 0
                    ? TodoToolSupport.WithNudges(TodoToolSupport.FormatPlan(plan), plan.ConsistencyNudge())
                    : "The plan is empty.";
            }

            var lines = rendered.Split('\n');
            if (offset >= lines.Length)
            {
                return new ToolResult("No more plan lines. Restart at offset: 0 if the plan changed.");
            }

            var pageLines = Math.Max(1, budget.MaxLines - 10);
            var inlineBytes = budget.InlineBytes > 0 ? budget.InlineBytes : OutputBudget.DefaultInlineBytes;
            var maxBytes = inlineBytes - 2048;
            var candidateCount = Math.Min(pageLines, lines.Length - offset);
            var firstLineBytes = Encoding.UTF8.GetByteCount(lines[offset]);
            string body;
            int count;
            if (firstLineBytes > maxBytes)
            {
                body = lines[offset];
                count = 1;
            }
            else
            {
                var taken = 0;
                var bytes = 0;
                while (taken < candidateCount)
                {
                    var lineBytes = Encoding.UTF8.GetByteCount(lines[offset + taken]);
                    var next = bytes + lineBytes + (taken > 0 ? 1 : 0);
                    if (next > maxBytes)
                    {
                        break;
                    }

                    bytes = next;
                    taken++;
                }

                count = Math.Max(1, taken);
                body = string.Join('\n', lines, offset, count);
            }

            var nextOffset = offset + count < lines.Length ? offset + count : (int?)null;
            var continuation = nextOffset is null
                ? string.Empty
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"More plan lines: call todo_list with offset: {nextOffset}{(statusText is not null ? $" and status: {statusText}" : string.Empty)}. Restart at offset: 0 after plan edits.");
            return new ToolResult(continuation.Length == 0 ? body : body + "\n" + continuation);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }
}
