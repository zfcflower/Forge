using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Acp.Protocol;

namespace Forge.Acp.Segments;

/// <summary>The result the agent reported for one tool call: text and whether it failed.</summary>
public sealed record AcpToolResult(string Text, bool IsError);

/// <summary>The context occupancy the agent reported through <c>usage_update</c>; null fields are ones it did not name.</summary>
public sealed record AcpUsageUpdate(long? UsedTokens, long? SizeTokens);

/// <summary>
/// The segment mapper: the pure component that turns one prompt's <c>session/update</c> stream and its result into the
/// assistant segments the agent loop reads and the tool results the bridge waits for.
/// <para>
/// The rules are the contract (see <c>forge-acp</c> R3/R4): text and thinking are buffered and a segment is committed only at a
/// tool-call boundary or when the prompt truly ends, so a turn never sees a no-tool segment before the agent is done; a prompt
/// that ends with no text yields a placeholder segment instead of an empty completion; a tool call's result is handed over
/// when <c>tool_call_update</c> reports it completed or failed; every update that arrives while a <c>session/load</c> replay is
/// being read is discarded by an explicit flag (not a time window).
/// </para>
/// </summary>
public sealed class AcpSegmentMapper
{
    /// <summary>The text a prompt that ended without any reply is stored with, so the loop never throws an empty completion.</summary>
    public const string EmptyReplyPlaceholder = "(the agent finished the turn without a reply)";

    private readonly Lock gate = new();
    private readonly StringBuilder text = new();
    private readonly StringBuilder thinking = new();
    private readonly Dictionary<string, TaskCompletionSource<AcpToolResult>> waiting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcpToolResult> early = new(StringComparer.Ordinal);
    private readonly List<string> openCalls = [];

    private volatile bool discard;

    /// <summary>
    /// True while a <c>session/load</c> answer is being awaited: the agent replays the whole conversation as
    /// <c>session/update</c> notifications before it, and none of that history may enter Forge's transcript. Written by the
    /// calling thread and read on the read pump, so it is volatile (an explicit state flag, not a time window).
    /// </summary>
    public bool Discard { get => discard; set => discard = value; }

    /// <summary>Raised for each committed segment, on whichever thread produced it (the read pump or the prompt's completion).</summary>
    public Action<AcpSegment>? SegmentReady { get; set; }

    /// <summary>Raised when the agent reports a context occupancy.</summary>
    public Action<AcpUsageUpdate>? UsageUpdated { get; set; }

    /// <summary>Raised when the agent pushes a new option set.</summary>
    public Action<IReadOnlyList<AcpConfigOption>>? ConfigUpdated { get; set; }

    /// <summary>
    /// Consumes one <c>session/update</c> notification's params. Called on the reading thread; must not block.
    /// </summary>
    public void OnUpdate(JsonElement parameters)
    {
        if (Discard
            || parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("update"u8, out var update)
            || update.ValueKind != JsonValueKind.Object
            || !update.TryGetProperty("sessionUpdate"u8, out var kind)
            || kind.ValueKind != JsonValueKind.String)
        {
            return;
        }

        // Match UTF-8 discriminator bytes directly to avoid allocating a sessionUpdate string on every streaming token.
        if (kind.ValueEquals("agent_message_chunk"u8))
        {
            AppendText(update);
            return;
        }

        if (kind.ValueEquals("agent_thought_chunk"u8))
        {
            AppendThinking(update);
            return;
        }

        if (kind.ValueEquals("tool_call"u8))
        {
            OnToolCall(update);
            return;
        }

        if (kind.ValueEquals("tool_call_update"u8))
        {
            OnToolCallUpdate(update);
            return;
        }

        if (kind.ValueEquals("usage_update"u8))
        {
            UsageUpdated?.Invoke(new AcpUsageUpdate(
                (long?)AcpJson.GetUInt64(update, "used"u8),
                (long?)AcpJson.GetUInt64(update, "size"u8)));
            return;
        }

        if (kind.ValueEquals("config_option_update"u8))
        {
            if (update.TryGetProperty("configOptions"u8, out var reported))
            {
                ConfigUpdated?.Invoke(AcpSessionConfig.Parse(reported));
            }
        }
    }

    /// <summary>
    /// The prompt request has answered. Whatever the agent said since the last boundary becomes the turn's final segment
    /// (never carrying a tool call), and any call the agent never reported a result for fails rather than leaving the loop waiting.
    /// </summary>
    public void OnPromptEnded()
    {
        AcpSegment final;
        lock (gate)
        {
            final = new AcpSegment(FlushLocked(forceText: true), IsFinal: true);
            if (openCalls.Count > 0)
            {
                foreach (var id in openCalls.ToArray())
                {
                    ResolveLocked(id, new AcpToolResult("The agent ended the turn before this tool call reported a result.", IsError: true));
                }
            }
        }

        SegmentReady?.Invoke(final);
    }

    /// <summary>
    /// The turn or the connection ended without a prompt answer: every call still open fails with <paramref name="reason"/>,
    /// so a bridge wait never parks forever.
    /// </summary>
    public void FailPending(string reason)
    {
        lock (gate)
        {
            if (openCalls.Count > 0)
            {
                foreach (var id in openCalls.ToArray())
                {
                    ResolveLocked(id, new AcpToolResult(reason, IsError: true));
                }
            }

            if (waiting.Count == 0 && openCalls.Count == 0 && early.Count > 0)
            {
                early.Clear();
            }
        }
    }

    /// <summary>Waits for the result the agent reports for one call; a result that already arrived is returned at once.</summary>
    public Task<AcpToolResult> WhenResultAsync(string callId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        TaskCompletionSource<AcpToolResult> source;
        lock (gate)
        {
            if (early.Remove(callId, out var ready))
            {
                return Task.FromResult(ready);
            }

            if (!waiting.TryGetValue(callId, out source!))
            {
                source = new TaskCompletionSource<AcpToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting[callId] = source;
            }
        }

        return cancellationToken.CanBeCanceled ? source.Task.WaitAsync(cancellationToken) : source.Task;
    }

    private void AppendText(JsonElement update)
    {
        if (!TryGetTextChunk(update, out var chunk))
        {
            return;
        }

        lock (gate)
        {
            text.Append(chunk);
        }
    }

    private void AppendThinking(JsonElement update)
    {
        if (!TryGetTextChunk(update, out var chunk))
        {
            return;
        }

        lock (gate)
        {
            thinking.Append(chunk);
        }
    }

    private static bool TryGetTextChunk(JsonElement update, out string chunk)
    {
        if (update.TryGetProperty("content"u8, out var content)
            && content.ValueKind == JsonValueKind.Object
            && content.TryGetProperty("type"u8, out var typeElement)
            && typeElement.ValueKind == JsonValueKind.String
            && typeElement.ValueEquals("text"u8)
            && content.TryGetProperty("text"u8, out var textElement)
            && textElement.ValueKind == JsonValueKind.String
            && textElement.GetString() is { Length: > 0 } value)
        {
            chunk = value;
            return true;
        }

        chunk = string.Empty;
        return false;
    }

    private void OnToolCall(JsonElement update)
    {
        var callId = AcpJson.GetString(update, "toolCallId"u8);
        if (string.IsNullOrWhiteSpace(callId))
        {
            return;
        }

        var name = AcpJson.GetString(update, "title"u8) ?? AcpJson.GetString(update, "name"u8) ?? "tool";
        var args = AcpJson.GetRawStructured(update, "rawInput"u8) ?? AcpJson.GetRawStructured(update, "args"u8) ?? "{}";
        AcpSegment segment;
        lock (gate)
        {
            var blocks = FlushLocked(forceText: false);
            blocks.Add(new ToolCallBlock(callId, name, args) { Source = ToolCallSource.ProviderOwned });
            openCalls.Add(callId);
            segment = new AcpSegment(blocks);
        }

        SegmentReady?.Invoke(segment);
    }

    private void OnToolCallUpdate(JsonElement update)
    {
        if (!update.TryGetProperty("status"u8, out var statusElement) || statusElement.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var completed = statusElement.ValueEquals("completed"u8);
        var failed = !completed && statusElement.ValueEquals("failed"u8);
        if (!completed && !failed)
        {
            return;
        }

        var callId = AcpJson.GetString(update, "toolCallId"u8);
        if (string.IsNullOrWhiteSpace(callId))
        {
            return;
        }

        var result = new AcpToolResult(ReadToolOutput(update, failed), failed);
        lock (gate)
        {
            ResolveLocked(callId, result);
        }
    }

    private static string ReadToolOutput(JsonElement update, bool failed)
    {
        var builder = new StringBuilder();
        if (AcpJson.TryGetArray(update, "content"u8, out var content))
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // ACP wraps a content block in {"type":"content","content":{...}}; a bare text block is accepted too.
                var inner = AcpJson.TryGetObject(block, "content"u8, out var wrapped) ? wrapped : block;
                if (!inner.TryGetProperty("type"u8, out var kindElement) || kindElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                if ((kindElement.ValueEquals("text"u8) || kindElement.ValueEquals("content"u8) || kindElement.ValueEquals("resource"u8))
                    && AcpJson.GetString(inner, "text"u8) is { Length: > 0 } text)
                {
                    Append(builder, text);
                }
            }
        }

        if (builder.Length == 0)
        {
            var raw = AcpJson.GetRawStructured(update, "rawOutput"u8) ?? AcpJson.GetRawStructured(update, "output"u8);
            if (raw is not null)
            {
                builder.Append(raw);
            }
        }

        if (builder.Length == 0)
        {
            builder.Append(failed ? "The tool call failed." : "The tool call finished without output.");
        }

        return builder.ToString();
    }

    private static void Append(StringBuilder builder, string text)
    {
        if (builder.Length > 0)
        {
            builder.Append('\n');
        }

        builder.Append(text);
    }

    /// <summary>
    /// Takes what has accumulated into content blocks, in the order a message shows them: thinking, text, then the caller's
    /// extra block. With <paramref name="forceText"/> (the prompt ended) a message with no text gets the placeholder, so the
    /// loop's empty-completion rule never fires on a finished turn.
    /// </summary>
    private const int MaxRetainedBuilderCapacity = 64 * 1024;

    private List<ContentBlock> FlushLocked(bool forceText)
    {
        var blocks = new List<ContentBlock>(3);
        if (thinking.Length > 0)
        {
            blocks.Add(new ThinkingBlock(thinking.ToString()));
            thinking.Clear();
            if (thinking.Capacity > MaxRetainedBuilderCapacity)
            {
                thinking.Capacity = 0;
            }
        }

        var body = text.ToString();
        text.Clear();
        if (text.Capacity > MaxRetainedBuilderCapacity)
        {
            text.Capacity = 0;
        }

        if (body.Trim().Length > 0)
        {
            blocks.Add(new TextBlock(body));
        }
        else if (forceText)
        {
            blocks.Add(new TextBlock(EmptyReplyPlaceholder));
        }

        return blocks;
    }

    private void ResolveLocked(string callId, AcpToolResult result)
    {
        openCalls.Remove(callId);
        if (waiting.Remove(callId, out var source))
        {
            source.TrySetResult(result);
            return;
        }

        early[callId] = result;
    }

    /// <summary>A usage line's numbers as the input bar shows them.</summary>
    public static string FormatUsage(AcpUsageUpdate update) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{update.UsedTokens?.ToString(CultureInfo.InvariantCulture) ?? "?"} / {update.SizeTokens?.ToString(CultureInfo.InvariantCulture) ?? "?"}");
}

/// <summary>
/// One assistant message the mapper committed: thinking, text and the provider-owned tool calls it carried.
/// <see cref="IsFinal"/> marks the segment committed by the prompt's own end - the only one allowed to carry no tool call, and
/// the one that ends the agent loop's turn.
/// </summary>
public sealed record AcpSegment(IReadOnlyList<ContentBlock> Content, bool IsFinal = false);
