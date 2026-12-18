using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Storage;

namespace Forge.Core.Agents;

/// <summary>The one scope the session retrieval tools read: stored messages, addressed by seq.</summary>
internal static class SessionScope
{
    public const string Messages = "messages";

    /// <summary>
    /// Accepts an absent, blank or <c>messages</c> scope; any other scope names a unit these tools do not read.
    /// </summary>
    public static bool TryRead(JsonElement root, string tool, out ToolResult? error)
    {
        error = null;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("scope", out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            error = new ToolResult($"{tool} takes `scope` as a string: \"{Messages}\".", IsError: true);
            return false;
        }

        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text)
            || string.Equals(text.Trim(), Messages, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        error = new ToolResult($"{tool} takes `scope` \"{Messages}\", not '{text}'.", IsError: true);
        return false;
    }
}

/// <summary>
/// Reads this session's stored messages back by seq range: the raw messages a receipt's <c>seq</c> range, a moved-out
/// result's note or a <c>search_session</c> hit points at. Pages on message boundaries, ending with a pointer to the next
/// one, so a page is never cut mid-message and never itself spilled. One message larger than the budget comes back whole -
/// the loop spills it and <c>read_artifact</c> continues it by line - because a cut message is a past that never happened.
/// </summary>
public sealed class ReadSessionTool : ITool
{
    public const string Name = "read_session";

    internal const int MaxOutputChars = 200_000;

    /// <summary>
    /// Room one page keeps for its own continuation pointer: a message joins the page only when it, the page so far and this
    /// reserve fit the budget, so the pointer that tells the model how to go on can never be what pushes the answer over the
    /// spill threshold.
    /// </summary>
    private const int PointerReserve = 200;

    private const string SchemaJson = """
        {"type":"object","properties":{"scope":{"type":"string","enum":["messages"],"description":"messages (by seq)."},
        "fromSeq":{"type":"integer","description":"starting seq."},
        "toSeq":{"type":"integer","description":"ending seq (default: newest)."}},"additionalProperties":false}
        """;

    private readonly ISessionStore store;

    private readonly int budgetChars;

    /// <param name="store">Where the stored messages live.</param>
    /// <param name="budgetChars">The session's inline answer budget: one page never exceeds it.</param>
    public ReadSessionTool(ISessionStore store, int budgetChars)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        // The hard cap is a page's size too: a threshold the user raised past it must not lift the cap as well.
        this.budgetChars = Math.Min(budgetChars, MaxOutputChars);
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read this session's stored messages by seq range (skip if still in conversation).\n" +
        "`scope: \"messages\"` (default): raw messages by seq (`fromSeq`/`toSeq`) from receipt `seq`, moved-out result notes, or `search_session`.\n" +
        "Entries larger than page budget return whole (spilled to `read_artifact` when spilling is on).",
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
            if (!SessionScope.TryRead(root, Name, out var scopeError))
            {
                return scopeError!;
            }

            if (string.IsNullOrEmpty(context.SessionId))
            {
                return new ToolResult("This agent has no session to read.", IsError: true);
            }

            return await ReadMessagesAsync(root, context.SessionId, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask<ToolResult> ReadMessagesAsync(JsonElement root, string sessionId, CancellationToken ct)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("fromSeq", out var fromElement))
        {
            return new ToolResult($"{Name} requires a 'fromSeq' number.", IsError: true);
        }

        if (!fromElement.TryGetInt64(out var fromSeq))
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

        var builder = new StringBuilder(4096);
        var count = 0;
        long? next = null;
        await foreach (var stored in store.ReadAsync(sessionId, fromSeq, toSeq, ct).ConfigureAwait(false))
        {
            var line = string.Concat(
                "#", stored.Seq.ToString(CultureInfo.InvariantCulture), " ",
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
            // fact of its own, because a copy of it must not carry an ellipsis glued to the payload.
            builder.Append('\n').Append(HarnessMarkers.Fact(Continuation.Next(Name, toSeq is { } last
                ? Continuation.Arguments(
                    Continuation.Json("scope", "messages"),
                    Continuation.Json("fromSeq", continuation),
                    Continuation.Json("toSeq", last))
                : Continuation.Arguments(
                    Continuation.Json("scope", "messages"),
                    Continuation.Json("fromSeq", continuation)))));
        }

        return count == 0
            ? new ToolResult($"No stored messages between #{fromSeq} and #{(toSeq?.ToString(CultureInfo.InvariantCulture) ?? "end")}.")
            : new ToolResult(builder.ToString());
    }
}

/// <summary>
/// Full-text search over this session's stored messages and tool output; the reader above replays hits by seq.
/// </summary>
public sealed class SearchSessionTool : ITool
{
    public const string Name = "search_session";

    private const int DefaultLimit = 10;

    private const int MaxLimit = 50;

    private const string SchemaJson = """
        {"type":"object","properties":{"query":{"type":"string","description":"Text to search."},"scope":{"type":"string","enum":["messages"],"description":"messages."},"limit":{"type":"integer","description":"Max hits (default 10, max 50).","minimum":1}},"required":["query"],"additionalProperties":false}
        """;

    private readonly ISessionStore store;

    public SearchSessionTool(ISessionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Full-text search this session's stored messages/tool output (returns seq). Replay hits with `read_session`.",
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
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("query", out var queryElement)
                || queryElement.ValueKind != JsonValueKind.String)
            {
                return new ToolResult($"{Name} requires a 'query' string.", IsError: true);
            }

            query = queryElement.GetString()!;
            if (!SessionScope.TryRead(root, Name, out var scopeError))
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

        return await SearchMessagesAsync(context.SessionId, query, limit, ct).ConfigureAwait(false);
    }

    private async ValueTask<ToolResult> SearchMessagesAsync(string sessionId, string query, ToolNumber limit, CancellationToken ct)
    {
        var hits = await store.SearchAsync(sessionId, query, limit.Value, ct).ConfigureAwait(false);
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
}
