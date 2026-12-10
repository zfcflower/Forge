using System.Globalization;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// The harness's own receipt of one finished turn, callable but never offered (a dispatch-only tool, see
/// <c>ToolRegistry</c>). Every finished turn's exchange already ends with such a receipt, so a model that copies the call out
/// of its own history reaches this instead of an "unknown tool" answer: it gets the real numbers of that turn - the same JSON
/// the exchange carries - and can go on to <c>read_session</c> with them.
/// </summary>
public sealed class EvidenceReceiptTool : ITool
{
    public const string Name = ManagedContext.ReceiptToolName;

    private const string SchemaJson =
        """{"type":"object","properties":{"turn":{"type":"integer","description":"The turn whose receipt to read; omit for the newest finished turn."}},"additionalProperties":false}""";

    private readonly ITurnLedgerStore store;

    public EvidenceReceiptTool(ITurnLedgerStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
    }

    /// <summary>Never sent: the tool is dispatch-only, so its text costs the prompt nothing.</summary>
    public ToolDefinition Definition { get; } = new(
        Name,
        "The harness's receipt of one finished turn: its turn number, seq range and the files it read and changed.",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrEmpty(context.SessionId))
        {
            return new ToolResult("This agent has no session to read a receipt from.", IsError: true);
        }

        long? turn;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            turn = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("turn", out var value) && value.ValueKind == JsonValueKind.Number
                ? value.GetInt64()
                : null;
        }
        catch (JsonException exception)
        {
            return new ToolResult($"evidence_receipt arguments are invalid: {exception.Message}", IsError: true);
        }

        if (turn is { } wanted)
        {
            var one = await store.GetAsync(context.SessionId, wanted, ct).ConfigureAwait(false);
            return one is null
                ? new ToolResult($"No finished turn #{wanted.ToString(CultureInfo.InvariantCulture)} in this session.", IsError: true)
                : new ToolResult(ManagedContext.RenderReceipt(one));
        }

        // Only the turn in flight can be unsettled, so the newest two rows hold the newest finished one.
        var rows = (await store.ListPageAsync(context.SessionId, long.MaxValue, 2, ct).ConfigureAwait(false)).Rows;
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            if (rows[index].Status != TurnLedgerStatus.Pending)
            {
                return new ToolResult(ManagedContext.RenderReceipt(rows[index]));
            }
        }

        return new ToolResult("No finished turn yet.", IsError: true);
    }
}
