using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Storage;

namespace Forge.Core.Agents;

/// <summary>
/// The one name each half of a session's own past is reached by. A session has two units - a stored message (identified by
/// seq) and a finished turn (identified by its turn number) - and the two readers and the two searches are the same question
/// asked of either. One tool per verb with a <c>scope</c> says that in one place instead of shipping four definitions whose
/// descriptions have to keep explaining the other one: <c>read_session</c>/<c>search_session</c>, scope <c>messages</c> (the
/// default) or <c>turns</c>.
/// </summary>
internal static class SessionScope
{
    public const string Messages = "messages";

    public const string Turns = "turns";

    /// <summary>
    /// The scope one call asks for. Absent or blank means <see cref="Messages"/> - the unit every pointer the harness writes
    /// into the context uses, so a call copied out of a note needs no second argument.
    /// </summary>
    public static bool TryRead(JsonElement root, string tool, out string scope, out ToolResult? error)
    {
        scope = Messages;
        error = null;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("scope", out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            error = new ToolResult($"{tool} takes `scope` as a string: \"{Messages}\" or \"{Turns}\".", IsError: true);
            return false;
        }

        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (string.Equals(text.Trim(), Messages, StringComparison.OrdinalIgnoreCase))
        {
            scope = Messages;
            return true;
        }

        if (string.Equals(text.Trim(), Turns, StringComparison.OrdinalIgnoreCase))
        {
            scope = Turns;
            return true;
        }

        error = new ToolResult($"{tool} takes `scope` \"{Messages}\" or \"{Turns}\", not '{text}'.", IsError: true);
        return false;
    }

    /// <summary>
    /// The answer for a call whose lower bound belongs to the other scope: the commonest way to get a merged tool wrong is
    /// passing the number the previous tool took, so the refusal names the scope that number does belong to.
    /// </summary>
    public static string WrongScope(string tool, string wrongArgument, string scope, string argument, string wanted) =>
        $"{tool} with scope '{scope}' takes '{argument}'; '{wrongArgument}' is the {wanted} scope's lower bound - pass "
        + $"`scope: \"{wanted}\"` for that one.";

    /// <summary>True when the JSON carries a numeric property of this name.</summary>
    public static bool Has(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number;
}

/// <summary>
/// Reads this session's own past back by range, in whichever unit the call names: <c>scope: "messages"</c> (the default) is
/// the raw stored messages a receipt's <c>seq</c> range, a moved-out result's note or a folded block's <c>originals:</c> line
/// points at; <c>scope: "turns"</c> is one finished turn as the request carries it - task, reply and receipt - which is what a
/// <c>[--- compacted: … ---]</c> block's <c>retrieve:</c> line names.
/// <para>
/// Both scopes page: as many whole entries as the session's budget holds, ending with a pointer to the next one, so a page is
/// never cut mid-entry and never itself spilled. One entry larger than the budget comes back whole - the loop spills it and
/// <c>read_artifact</c> continues it by line - because a cut turn is a past that never happened and a refusal is no past at
/// all.
/// </para>
/// </summary>
public sealed class ReadSessionTool : ITool
{
    public const string Name = "read_session";

    private const int MaxTurns = 50;

    internal const int MaxOutputChars = 200_000;

    /// <summary>
    /// Room one page keeps for its own continuation pointer: an entry joins the page only when it, the page so far and this
    /// reserve fit the budget, so the pointer that tells the model how to go on can never be what pushes the answer over the
    /// spill threshold.
    /// </summary>
    private const int PointerReserve = 200;

    private const string SchemaJson = """
        {"type":"object","properties":{"scope":{"type":"string","enum":["messages","turns"],"description":"messages (the default) addresses stored messages by seq; turns addresses one finished turn as the request carries it - its task, the reply it produced and its receipt."},
        "fromSeq":{"type":"integer","description":"scope messages: first sequence number: the start of a receipt's \"seq\" range (\"9-14\"), the fromSeq a note or pointer prints, a folded block's `originals:` line, or a `search_session` hit."},
        "toSeq":{"type":"integer","description":"scope messages: last sequence number to read; defaults to the newest message."},
        "fromTurn":{"type":"integer","description":"scope turns: first turn to read - a receipt's \"turn\" value, or the first number of a compacted block's `turns a-b`."},
        "toTurn":{"type":"integer","description":"scope turns: last turn to read; omit to read up to the newest finished turn. At most 50 turns per call."}},"additionalProperties":false}
        """;

    internal static string TurnsCall(long fromTurn, long? toTurn = null) =>
        string.Concat(
            Name,
            " ",
            toTurn is { } upper
                ? Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Turns),
                    Continuation.Json("fromTurn", fromTurn),
                    Continuation.Json("toTurn", upper))
                : Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Turns),
                    Continuation.Json("fromTurn", fromTurn)));

    internal static string MessagesCall(long fromSeq, long? toSeq = null) =>
        string.Concat(
            Name,
            " ",
            toSeq is { } upper
                ? Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Messages),
                    Continuation.Json("fromSeq", fromSeq),
                    Continuation.Json("toSeq", upper))
                : Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Messages),
                    Continuation.Json("fromSeq", fromSeq)));

    private readonly ISessionStore? store;

    private readonly ITurnLedgerStore? ledger;

    private readonly int budgetChars;

    /// <param name="store">Where the raw messages live; null leaves scope <c>messages</c> unavailable on this host.</param>
    /// <param name="ledger">Where the finished turns and their seq ranges live; null leaves scope <c>turns</c> unavailable.</param>
    /// <param name="budgetChars">The session's inline answer budget: one page never exceeds it.</param>
    public ReadSessionTool(ISessionStore? store, ITurnLedgerStore? ledger, int budgetChars)
    {
        if (store is null && ledger is null)
        {
            throw new ArgumentException("read_session needs at least one store to read.", nameof(store));
        }

        this.store = store;
        this.ledger = ledger;
        // The hard cap is a page's size too: a threshold the user raised past it must not lift the cap as well.
        this.budgetChars = Math.Min(budgetChars, MaxOutputChars);
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read this session's own past back by range. `scope: \"messages\"` (the default) reads stored messages by seq: the turns " +
        "a [--- compacted: … ---] block replaced, a result a note says was moved out of the context, an earlier stretch of a turn. " +
        "`scope: \"turns\"` reads one finished turn as the request carries it - its task, the reply it produced and its receipt, " +
        "whose seq range then feeds scope messages. Sequence numbers come from a receipt's \"seq\", a note or pointer that " +
        "prints the call, or `search_session`; turn numbers from a receipt's \"turn\" or a [--- compacted: … ---] block. One entry larger " +
        "than the page budget comes back whole; when artifact spilling is on, the loop spills it and read_artifact continues it " +
        "by line. What is still in the conversation needs no replay.",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(call.ArgumentsJson);
        }
        catch (JsonException exception)
        {
            return new ToolResult($"{Name} arguments are invalid: {exception.Message}", IsError: true);
        }

        using (document)
        {
            var root = document.RootElement;
            if (!SessionScope.TryRead(root, Name, out var scope, out var scopeError))
            {
                return scopeError!;
            }

            if (string.IsNullOrEmpty(context.SessionId))
            {
                return new ToolResult("This agent has no session to read.", IsError: true);
            }

            return string.Equals(scope, SessionScope.Turns, StringComparison.Ordinal)
                ? await ReadTurnsAsync(root, context.SessionId, ct).ConfigureAwait(false)
                : await ReadMessagesAsync(root, context.SessionId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Scope <c>messages</c>: the raw stored messages of a seq range, with the turn each one belongs to.</summary>
    private async ValueTask<ToolResult> ReadMessagesAsync(JsonElement root, string sessionId, CancellationToken ct)
    {
        if (store is not { } messages)
        {
            return new ToolResult(
                $"{Name} with scope '{SessionScope.Messages}' needs this host's session store, and this host has none.",
                IsError: true);
        }

        if (!SessionScope.Has(root, "fromSeq"))
        {
            return new ToolResult(
                SessionScope.Has(root, "fromTurn") && !SessionScope.Has(root, "fromSeq")
                    ? SessionScope.WrongScope(Name, "fromTurn", SessionScope.Messages, "fromSeq", SessionScope.Turns)
                    : $"{Name} with scope '{SessionScope.Messages}' requires a 'fromSeq' number.",
                IsError: true);
        }

        if (!root.TryGetProperty("fromSeq", out var fromElement) || !fromElement.TryGetInt64(out var fromSeq))
        {
            return new ToolResult($"{Name} arguments are invalid: 'fromSeq' is not a whole number.", IsError: true);
        }

        long? toSeq = root.TryGetProperty("toSeq", out var toElement) && toElement.ValueKind == JsonValueKind.Number
            ? toElement.GetInt64()
            : null;

        if (fromSeq < 0)
        {
            return new ToolResult($"{Name} requires a non-negative 'fromSeq'.", IsError: true);
        }

        // An inverted range is a typo, not an empty stretch of history: answering "no messages" hides the mistake behind the
        // same words a legitimately empty range uses.
        if (toSeq is { } end && end < fromSeq)
        {
            return new ToolResult($"{Name} needs a 'toSeq' at or after 'fromSeq'.", IsError: true);
        }

        // The turn each sequence number belongs to, read once per call rather than per message: on its own a seq is easy to
        // mistake for a turn number, and the receipt the entry carries names the turn. A host without a ledger, or a seq in no
        // turn's range, prints the message without it.
        IReadOnlyList<TurnRange> ranges = [];
        if (ledger is { } turns)
        {
            // The same window the read below asks for: the ledger is handed an ordered range, never an inverted one.
            ranges = await turns.ListRangesAsync(sessionId, fromSeq, Math.Max(fromSeq, toSeq ?? long.MaxValue), ct).ConfigureAwait(false);
        }

        var builder = new StringBuilder(4096);
        var count = 0;
        var cursor = 0;
        long? next = null;
        await foreach (var stored in messages.ReadAsync(sessionId, fromSeq, toSeq, ct).ConfigureAwait(false))
        {
            var turn = TurnOf(ranges, ref cursor, stored.Seq);
            var line = string.Concat(
                "#", stored.Seq.ToString(CultureInfo.InvariantCulture), " ",
                turn is { } number ? string.Concat("turn ", number.ToString(CultureInfo.InvariantCulture), " ") : string.Empty,
                MessageJson.RoleName(stored.Message.Role), ": ",
                MessageJson.ExtractVisibleText(stored.Message), "\n\n");
            // Page on message boundaries: the first message is written whatever its size - one oversized message is still
            // readable, and the loop spills it to an artifact - while a second one is not added to it. The answer therefore
            // ends with a pointer, never with silently dropped text.
            if (count > 0
                && (builder.Length + line.Length + PointerReserve > budgetChars))
            {
                next = stored.Seq;
                break;
            }

            builder.Append(line);
            count++;
        }

        if (next is { } continuation)
        {
            // An argument the model can copy as it stands, and the same bound it asked for: a pointer that dropped an explicit
            // toSeq would read past it to the newest message, turning a bounded read into a wider one.
            // One shape for every continuable tool: `next: <tool> {json}`, printed so it can be sent as it stands - and it is a
            // fact of its own, because a copy of it must not carry an ellipsis glued to the payload (forge-io R19).
            builder.Append('\n').Append(HarnessMarkers.Fact(Continuation.Next(Name, toSeq is { } last
                ? Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Messages),
                    Continuation.Json("fromSeq", continuation),
                    Continuation.Json("toSeq", last))
                : Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Messages),
                    Continuation.Json("fromSeq", continuation)))));
        }

        return count == 0
            ? new ToolResult($"No stored messages between #{fromSeq} and #{(toSeq?.ToString(CultureInfo.InvariantCulture) ?? "end")}.")
            : new ToolResult(builder.ToString());
    }

    /// <summary>Scope <c>turns</c>: whole turn entries, paged on turn boundaries.</summary>
    private async ValueTask<ToolResult> ReadTurnsAsync(JsonElement root, string sessionId, CancellationToken ct)
    {
        if (ledger is not { } turns)
        {
            return new ToolResult(
                $"{Name} with scope '{SessionScope.Turns}' needs this host's turn ledger, and this host has none.",
                IsError: true);
        }

        if (!SessionScope.Has(root, "fromTurn"))
        {
            return new ToolResult(
                SessionScope.Has(root, "fromSeq") && !SessionScope.Has(root, "fromTurn")
                    ? SessionScope.WrongScope(Name, "fromSeq", SessionScope.Turns, "fromTurn", SessionScope.Messages)
                    : $"{Name} with scope '{SessionScope.Turns}' requires a 'fromTurn' number.",
                IsError: true);
        }

        if (!root.TryGetProperty("fromTurn", out var fromElement) || !fromElement.TryGetInt64(out var fromTurn))
        {
            return new ToolResult($"{Name} arguments are invalid: 'fromTurn' is not a whole number.", IsError: true);
        }

        long? toTurn = root.TryGetProperty("toTurn", out var toElement) && toElement.ValueKind == JsonValueKind.Number
            ? toElement.GetInt64()
            : null;

        if (fromTurn <= 0 || (toTurn is { } end && end < fromTurn))
        {
            return new ToolResult($"{Name} needs a positive 'fromTurn' and a 'toTurn' at or after it.", IsError: true);
        }

        // One past the cap, so "more turns in this range" is known without reading the rest.
        var rows = await turns.ListRangeAsync(sessionId, fromTurn, toTurn, MaxTurns + 1, ct).ConfigureAwait(false);
        var builder = new StringBuilder(4096);
        var count = 0;
        long? next = null;
        foreach (var row in rows)
        {
            // The same entry the request carries, which is what makes this the way back to a turn the fold replaced: one
            // renderer, so a turn read here and a turn read in the request can never disagree.
            var entry = ManagedContext.RenderEntry(row);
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
            // The scope is named, not defaulted: a pointer that dropped it would read the turn number as a seq.
            builder.Append('\n').Append(HarnessMarkers.Fact(Continuation.Next(Name, toTurn is { } upper
                ? Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Turns),
                    Continuation.Json("fromTurn", continuation),
                    Continuation.Json("toTurn", upper))
                : Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Turns),
                    Continuation.Json("fromTurn", continuation)))));
        }

        return count == 0
            ? new ToolResult(
                $"No finished turn in #{fromTurn.ToString(CultureInfo.InvariantCulture)}"
                + (toTurn is { } last ? $"-#{last.ToString(CultureInfo.InvariantCulture)}" : " onwards")
                + " has an entry.")
            : new ToolResult(builder.ToString());
    }

    /// <summary>
    /// The turn that holds <paramref name="seq"/>, from the one range list the call loaded. Ranges and sequence numbers both
    /// ascend, so one forward cursor maps every message of the page in a single pass; null when the seq lies in no turn.
    /// </summary>
    private static long? TurnOf(IReadOnlyList<TurnRange> ranges, ref int cursor, long seq)
    {
        while (cursor < ranges.Count && ranges[cursor].ToSeq < seq)
        {
            cursor++;
        }

        return cursor < ranges.Count && ranges[cursor].FromSeq <= seq ? ranges[cursor].TurnSequence : null;
    }
}

/// <summary>
/// Full-text search over the same two units: <c>scope: "messages"</c> searches the stored messages and tool output the reader
/// above replays by seq; <c>scope: "turns"</c> searches finished turns' task and answer - the managed context's own index - and
/// answers with both the turn number and the seq range, because printing only the turn is how a model ends up passing a turn
/// number as <c>fromSeq</c>.
/// </summary>
public sealed class SearchSessionTool : ITool
{
    public const string Name = "search_session";

    private const int DefaultLimit = 10;

    private const int MaxLimit = 50;

    private const string SchemaJson = """
        {"type":"object","properties":{"query":{"type":"string","description":"Text to find: with scope turns, over finished turns' task and answer; with scope messages, over the stored messages and tool output."},
        "scope":{"type":"string","enum":["messages","turns"],"description":"messages (the default) searches the stored messages; turns searches finished turns' task and answer."},
        "limit":{"type":"integer","description":"Maximum hits to return; default 10, at most 50 (a larger value is capped, and the answer says so).","minimum":1}},"required":["query"],"additionalProperties":false}
        """;

    internal static string TurnsCall(long fromTurn, long? toTurn = null) =>
        string.Concat(
            Name,
            " ",
            toTurn is { } upper
                ? Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Turns),
                    Continuation.Json("fromTurn", fromTurn),
                    Continuation.Json("toTurn", upper))
                : Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Turns),
                    Continuation.Json("fromTurn", fromTurn)));

    internal static string MessagesCall(long fromSeq, long? toSeq = null) =>
        string.Concat(
            Name,
            " ",
            toSeq is { } upper
                ? Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Messages),
                    Continuation.Json("fromSeq", fromSeq),
                    Continuation.Json("toSeq", upper))
                : Continuation.Arguments(
                    Continuation.Json("scope", SessionScope.Messages),
                    Continuation.Json("fromSeq", fromSeq)));

    private readonly ISessionStore? store;

    private readonly ITurnLedgerStore? ledger;

    public SearchSessionTool(ISessionStore? store, ITurnLedgerStore? ledger)
    {
        if (store is null && ledger is null)
        {
            throw new ArgumentException("search_session needs at least one store to search.", nameof(store));
        }

        this.store = store;
        this.ledger = ledger;
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Search this session's own past by full text. `scope: \"messages\"` (the default) searches the stored messages and tool " +
        "output; `scope: \"turns\"` searches finished turns' task and answer. A hit gives what the readers take: a message hit its " +
        "seq, a turn hit its turn number and the turn's seq range - read either back with read_session.",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        string query;
        string scope;
        ToolNumber limit;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("query", out var queryElement)
                || queryElement.ValueKind != JsonValueKind.String)
            {
                return new ToolResult($"{Name} requires a 'query' string.", IsError: true);
            }

            query = queryElement.GetString()!;
            if (!SessionScope.TryRead(root, Name, out scope, out var scopeError))
            {
                return scopeError!;
            }

            // Above the ceiling the request is clamped and reported; below 1 it is a malformed call, not a small one.
            var requested = root.TryGetProperty("limit", out var limitElement) && limitElement.ValueKind == JsonValueKind.Number
                ? limitElement.GetInt64()
                : DefaultLimit;
            if (requested < 1)
            {
                throw new InvalidOperationException($"'limit' is {requested}; it must be at least 1.");
            }

            limit = ToolNumber.Capped("limit", (int)Math.Min(requested, int.MaxValue), MaxLimit);

            if (string.IsNullOrWhiteSpace(query))
            {
                return new ToolResult($"{Name} requires a non-empty 'query'.", IsError: true);
            }

            if (string.IsNullOrEmpty(context.SessionId))
            {
                return new ToolResult("This agent has no session to search.", IsError: true);
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Arguments only: the search itself runs below, outside this catch, so a storage failure is not reported as a
            // malformed call.
            return new ToolResult($"{Name} arguments are invalid: {exception.Message}", IsError: true);
        }

        return string.Equals(scope, SessionScope.Turns, StringComparison.Ordinal)
            ? await SearchTurnsAsync(context.SessionId, query, limit, ct).ConfigureAwait(false)
            : await SearchMessagesAsync(context.SessionId, query, limit, ct).ConfigureAwait(false);
    }

    private async ValueTask<ToolResult> SearchMessagesAsync(string sessionId, string query, ToolNumber limit, CancellationToken ct)
    {
        if (store is not { } messages)
        {
            return new ToolResult(
                $"{Name} with scope '{SessionScope.Messages}' needs this host's session store, and this host has none.",
                IsError: true);
        }

        var hits = await messages.SearchAsync(sessionId, query, limit.Value, ct).ConfigureAwait(false);
        if (hits.Count == 0)
        {
            return new ToolResult($"No stored message matches '{query}'.");
        }

        var builder = new StringBuilder(hits.Count * 160);
        foreach (var hit in hits)
        {
            builder.Append('#').Append(hit.Seq.ToString(CultureInfo.InvariantCulture))
                .Append(" (").Append(hit.Score.ToString("0.00", CultureInfo.InvariantCulture)).Append("): ")
                .Append(hit.Snippet).Append('\n');
        }

        if (limit.Note is { } capNote)
        {
            builder.Append(HarnessMarkers.Fact(capNote)).Append('\n');
        }

        return new ToolResult(builder.ToString());
    }

    private async ValueTask<ToolResult> SearchTurnsAsync(string sessionId, string query, ToolNumber limit, CancellationToken ct)
    {
        if (ledger is not { } turns)
        {
            return new ToolResult(
                $"{Name} with scope '{SessionScope.Turns}' needs this host's turn ledger, and this host has none.",
                IsError: true);
        }

        var hits = await turns.SearchAsync(sessionId, query, limit.Value, ct).ConfigureAwait(false);
        if (hits.Count == 0)
        {
            return new ToolResult($"No finished turn matches '{query}'.");
        }

        var builder = new StringBuilder(hits.Count * 160);
        foreach (var hit in hits)
        {
            // Both numbers on one line: the turn is what read_session's turns scope takes, the seq range what its messages
            // scope takes.
            builder.Append("turn ").Append(hit.TurnSequence.ToString(CultureInfo.InvariantCulture))
                .Append(" · seq ").Append(hit.FromSeq.ToString(CultureInfo.InvariantCulture))
                .Append('-').Append(hit.ToSeq.ToString(CultureInfo.InvariantCulture))
                .Append(" · ").Append(hit.Score.ToString("0.00", CultureInfo.InvariantCulture)).Append(": ")
                .Append(hit.Snippet).Append('\n');
        }

        if (limit.Note is { } capNote)
        {
            builder.Append(HarnessMarkers.Fact(capNote)).Append('\n');
        }

        return new ToolResult(builder.ToString());
    }
}