using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// <c>cancel</c>: stops background work of this session by the id from its <c>&lt;background-result&gt;</c> tag or the call
/// that started it. A cancelled job sends no <c>&lt;background-result&gt;</c>; this call's answer is the last word on it.
/// </summary>
public sealed class CancelTool : ITool
{
    public const string Name = "cancel";

    private const string Description =
        "Cancel background work by the id from its <background-result> tag or the call that started it. "
        + "A cancelled job sends no <background-result>; this call's result is the last word on it.";

    private const string SchemaJson =
        """{"type":"object","properties":{"ids":{"type":"array","items":{"type":"string"},"minItems":1,"description":"Ids of the background work to cancel."}},"required":["ids"],"additionalProperties":false}""";

    public CancelTool()
    {
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    /// <summary>
    /// Write: a cancel changes this session's background work, so the model is not told it is read-only. Not asking the
    /// user is the approval policy's own rule (<see cref="DefaultApprovalPolicy"/>).
    /// </summary>
    public ToolSideEffect SideEffect => ToolSideEffect.Write;

    public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();
        if (context.BackgroundJobs is not { } jobs)
        {
            return new ValueTask<ToolResult>(new ToolResult("Background jobs are not available in this context.", IsError: true));
        }

        List<string> ids;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ValueTask<ToolResult>(new ToolResult(
                    ToolArgumentError.NotAnObject(Name, ToolArgumentError.KindOf(root.ValueKind)),
                    IsError: true));
            }

            if (!root.TryGetProperty("ids", out var list) || list.ValueKind == JsonValueKind.Null)
            {
                return new ValueTask<ToolResult>(new ToolResult(
                    ToolArgumentError.RequiredArgument(Name, "ids"),
                    IsError: true));
            }

            if (list.ValueKind != JsonValueKind.Array)
            {
                return new ValueTask<ToolResult>(new ToolResult(
                    ToolArgumentError.WrongType(Name, "ids", ToolArgumentError.KindOf(list.ValueKind)),
                    IsError: true));
            }

            if (list.GetArrayLength() == 0)
            {
                // An empty list is a value that was refused, not an omission - ToolJson.RequiredStrings reads it the same way.
                return new ValueTask<ToolResult>(new ToolResult(
                    ToolArgumentError.Refusal(Name, "'ids' must name at least one id"),
                    IsError: true));
            }

            ids = new List<string>(list.GetArrayLength());
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    return new ValueTask<ToolResult>(new ToolResult(
                        ToolArgumentError.Refusal(Name, "'ids' entries must be non-empty strings"),
                        IsError: true));
                }

                var id = item.GetString()!.Trim();
                if (seen.Add(id))
                {
                    ids.Add(id);
                }
            }
        }
        catch (JsonException exception)
        {
            return new ValueTask<ToolResult>(new ToolResult(
                ToolArgumentError.NotJson(Name, exception.Message),
                IsError: true));
        }

        var lines = new StringBuilder();
        foreach (var id in ids)
        {
            var outcome = jobs.Cancel(id);
            if (lines.Length > 0)
            {
                lines.Append('\n');
            }

            lines.Append(outcome switch
            {
                BackgroundJobCancelOutcome.Cancelled => $"Cancelled {id}.",
                BackgroundJobCancelOutcome.Finished => $"{id} had already finished.",
                _ => $"No running background work with id {id}.",
            });
        }

        return new ValueTask<ToolResult>(new ToolResult(lines.ToString()));
    }
}
