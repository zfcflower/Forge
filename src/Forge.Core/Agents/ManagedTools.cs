using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// Reads a range of the session's managed context back: the same per-turn entries the request carries, fetched on demand
/// instead of being kept in every prompt. This is the counterpart of a folded block's <c>retrieve:</c> line - the model
/// names the turn range and gets those turns' entries, not a summary of them. A call reads as many whole entries as the
/// budget holds and ends with a pointer to the next turn, so a page is never cut mid-turn and never itself spilled.
/// </summary>
public sealed class ReadContextTool : ITool
{
    public const string Name = "read_context";

    private const int MaxTurns = 50;

    internal const int MaxOutputChars = 200_000;

    /// <summary>
    /// Room one page keeps for its own continuation pointer: an entry is added only when it, the page so far and this
    /// reserve fit the budget, so the pointer that names the next turn can never be what pushes the answer over. A page
    /// over the spill threshold would come back as a receipt and cost exactly the second read this paging removes.
    /// </summary>
    private const int PointerReserve = 200;

    private const string SchemaJson =
        """{"type":"object","properties":{"from_turn":{"type":"integer","description":"First turn to read: a receipt's \"turn\" value, or the first number of a compacted block's `turns a–b`."},"to_turn":{"type":"integer","description":"Last turn to read; omit to read up to the newest finished turn. At most 50 turns per call."}},"required":["from_turn"],"additionalProperties":false}""";

    private readonly ITurnLedgerStore store;

    private readonly int budgetChars;

    public ReadContextTool(ITurnLedgerStore store, int budgetChars)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        // The hard cap is a page's size too: a threshold the user raised past it must not lift the cap as well.
        this.budgetChars = Math.Min(budgetChars, MaxOutputChars);
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read a turn of this session back in the three parts the request carries for a finished turn: the task, the reply " +
        "it produced, and the turn's receipt. The receipt gives that turn's seq range, so read_history reads the raw " +
        "messages back in one call; a result moved out of the context carries its artifact id there, for read_artifact. " +
        "One entry larger than the page budget comes back whole; when artifact spilling is on, the loop spills it and read_artifact " +
        "continues it by line. The turn number is the `turn` of the receipt that closes an answer, or the range a " +
        "[compacted: …] block names.",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        long fromTurn;
        long? toTurn;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("from_turn", out var from) || from.ValueKind != JsonValueKind.Number)
            {
                return new ToolResult("read_context requires a 'from_turn' number.", IsError: true);
            }

            fromTurn = from.GetInt64();
            toTurn = root.TryGetProperty("to_turn", out var to) && to.ValueKind == JsonValueKind.Number ? to.GetInt64() : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new ToolResult($"read_context arguments are invalid: {exception.Message}", IsError: true);
        }

        if (fromTurn <= 0 || (toTurn is { } end && end < fromTurn))
        {
            return new ToolResult("read_context needs a positive 'from_turn' and a 'to_turn' at or after it.", IsError: true);
        }

        if (string.IsNullOrEmpty(context.SessionId))
        {
            return new ToolResult("This agent has no session to read.", IsError: true);
        }

        // One past the cap, so "more turns in this range" is known without reading the rest.
        var rows = await store.ListRangeAsync(context.SessionId, fromTurn, toTurn, MaxTurns + 1, ct).ConfigureAwait(false);
        var builder = new StringBuilder(4096);
        var count = 0;
        long? next = null;
        foreach (var row in rows)
        {
            // The same entry the request carries, which is what makes this the way back to a turn the fold replaced: one
            // renderer, so a turn read here and a turn read in the request can never disagree.
            var entry = ManagedContext.RenderEntry(row);
            // Page on turn boundaries, never inside one. The first entry is written whatever its size: one turn too large
            // for the budget is still readable - the loop spills it to an artifact and the model reads it back from there -
            // while a cut one would be a past that never happened, and a refusal would be no past at all.
            if (count > 0
                && (count == MaxTurns || builder.Length + entry.Length + PointerReserve > budgetChars))
            {
                next = row.TurnSequence;
                break;
            }

            builder.Append(entry).Append("\n\n");
            count++;
        }

        if (next is { } continuation)
        {
            // An argument the model can copy as it stands, and the same bound it asked for: a pointer that dropped an explicit
            // to_turn would read past it to the newest turn, turning a bounded read into a wider one.
            // One shape for every continuable tool: `next: <tool> {json}`, printed so it can be sent as it stands.
            builder.Append("\n… ").Append(Continuation.Next(Name, toTurn is { } upper
                ? Continuation.Arguments(Continuation.Json("from_turn", continuation), Continuation.Json("to_turn", upper))
                : Continuation.Arguments(Continuation.Json("from_turn", continuation))));
        }

        return count == 0
            ? new ToolResult(
                $"No finished turn in #{fromTurn.ToString(CultureInfo.InvariantCulture)}"
                + (toTurn is { } last ? $"-#{last.ToString(CultureInfo.InvariantCulture)}" : " onwards")
                + " has an entry.")
            : new ToolResult(builder.ToString());
    }
}

/// <summary>
/// The harness's own receipt of one finished turn, callable but never offered (a dispatch-only tool, see
/// <c>ToolRegistry</c>). Every finished turn's exchange already ends with such a receipt, so a model that copies the call out
/// of its own history reaches this instead of an "unknown tool" answer: it gets the real numbers of that turn - the same JSON
/// the exchange carries - and can go on to <c>read_context</c> or <c>read_history</c> with them.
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

/// <summary>
/// Full-text search over the session's finished turns - the managed context's own index, so a hit names a turn whose entry
/// can be read back with <see cref="ReadContextTool"/> and whose raw messages with <c>read_history</c>.
/// </summary>
public sealed class SearchContextTool : ITool
{
    public const string Name = "search_context";

    private const int DefaultLimit = 10;

    private const int MaxLimit = 50;

    private const string SchemaJson =
        """{"type":"object","properties":{"query":{"type":"string","description":"Full-text query over the finished turns' task and answer."},"limit":{"type":"integer","description":"Maximum hits to return; default 10, at most 50."}},"required":["query"],"additionalProperties":false}""";

    private readonly ITurnLedgerStore store;

    public SearchContextTool(ITurnLedgerStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Search earlier turns' task and answer: each hit names a turn, its seq range and the matching text. Read the " +
        "entry with read_context, the raw messages with read_history.",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        string query;
        ToolNumber limit;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("query", out var queryElement) || queryElement.ValueKind != JsonValueKind.String)
            {
                return new ToolResult("search_context requires a 'query' string.", IsError: true);
            }

            query = queryElement.GetString()!;
            // Above the ceiling the request is clamped and reported; below 1 it is a malformed call, not a small one.
            var requestedLimit = root.TryGetProperty("limit", out var limitElement) && limitElement.ValueKind == JsonValueKind.Number
                ? limitElement.GetInt64()
                : DefaultLimit;
            if (requestedLimit < 1)
            {
                throw new InvalidOperationException($"'limit' is {requestedLimit}; it must be at least 1.");
            }

            limit = ToolNumber.Capped("limit", (int)Math.Min(requestedLimit, int.MaxValue), MaxLimit);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new ToolResult($"search_context arguments are invalid: {exception.Message}", IsError: true);
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return new ToolResult("search_context requires a non-empty 'query'.", IsError: true);
        }

        if (string.IsNullOrEmpty(context.SessionId))
        {
            return new ToolResult("This agent has no session to search.", IsError: true);
        }

        var hits = await store.SearchAsync(context.SessionId, query, limit.Value, ct).ConfigureAwait(false);
        if (hits.Count == 0)
        {
            return new ToolResult($"No finished turn matches '{query}'.");
        }

        var builder = new StringBuilder(hits.Count * 160);
        foreach (var hit in hits)
        {
            // Both numbers on one line: the turn is what read_context takes, the seq range is what read_history takes, and
            // printing only the turn is how a model ends up passing a turn number as from_seq.
            builder.Append("turn ").Append(hit.TurnSequence.ToString(CultureInfo.InvariantCulture))
                .Append(" · seq ").Append(hit.FromSeq.ToString(CultureInfo.InvariantCulture))
                .Append('-').Append(hit.ToSeq.ToString(CultureInfo.InvariantCulture))
                .Append(" · ").Append(hit.Score.ToString("0.00", CultureInfo.InvariantCulture)).Append(": ")
                .Append(hit.Snippet).Append('\n');
        }

        if (limit.Note is { } capNote)
        {
            builder.Append(capNote).Append('\n');
        }

        return new ToolResult(builder.ToString());
    }
}
