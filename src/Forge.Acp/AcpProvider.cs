using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Acp.Segments;

namespace Forge.Acp;

/// <summary>
/// Internal seam backed by <see cref="AcpSessionHandle"/> so streaming, approval, tool-bridge, and cancellation logic stay
/// identical for root conversations and sub-agent sessions on a shared <see cref="AcpHost"/>.
/// </summary>
internal interface IAcpTurnHost
{
    bool HasActivePrompt { get; }

    AcpPromptUsage LastPromptUsage { get; }

    string LastPromptStopReason { get; }

    IDisposable BindApproval(ApprovalJudge approve);

    ValueTask<ToolResult> ExecuteAsync(ToolCall call, CancellationToken ct);

    Task<long> StartPromptAsync(
        ModelSettings model,
        IReadOnlyList<ContentBlock> promptBlocks,
        CancellationToken cancellationToken,
        string? openingPrefix = null);

    Task<AcpChannelEvent> NextEventAsync(CancellationToken cancellationToken);

    Task CancelAsync(long? generation);

    void EndPrompt(long? generation);
}

/// <summary>
/// The <see cref="IChatProvider"/> of one ACP provider in one Forge session: a thin shape over an
/// <see cref="AcpSessionHandle"/> (either a root session or a sub-agent session sharing the provider's
/// <see cref="AcpHost"/>) that turns committed segments into <see cref="ChatStreamEvent"/>s and hands the
/// agent's tool calls to the bridge.
/// <para>
/// Every call to <see cref="StreamAsync"/> advances one assistant message: the first call of a turn sends the turn's
/// <c>session/prompt</c>, each following call continues the same prompt after the agent's tool calls were executed, and the
/// prompt's own end commits the one segment allowed to carry no tool call (see <see cref="AcpSegmentMapper"/>). The model's
/// per-request counters are the prompt's result, not a per-request measurement.
/// </para>
/// </summary>
public sealed class AcpProvider : IChatProvider, IExternalToolBridge, IMediaMaterializingChatProvider
{
    private readonly IAcpTurnHost channel;
    private long activeGeneration;

    public AcpProvider(string id, AcpSessionHandle handle)
        : this(id, (IAcpTurnHost)handle)
    {
    }

    internal AcpProvider(string id, IAcpTurnHost channel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(channel);
        Id = id;
        this.channel = channel;
    }

    public string Id { get; }

    /// <inheritdoc />
    public IDisposable BindApproval(ApprovalJudge approve) => channel.BindApproval(approve);

    /// <inheritdoc />
    public ValueTask<ToolResult> ExecuteAsync(ToolCall call, CancellationToken ct) => channel.ExecuteAsync(call, ct);

    /// <inheritdoc />
    public async ValueTask EndTurnAsync(bool cancelled)
    {
        var generation = Interlocked.Exchange(ref activeGeneration, 0);
        if (generation == 0)
        {
            return;
        }

        try
        {
            if (cancelled || channel.HasActivePrompt)
            {
                await channel.CancelAsync(generation).ConfigureAwait(false);
            }
        }
        finally
        {
            channel.EndPrompt(generation);
        }
    }

    public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var message in request.Messages)
        {
            foreach (var block in message.Content)
            {
                if (block is NativeCompactionBlock window)
                {
                    throw new Forge.Abstractions.ProviderException(
                        $"acp: cannot replay native compaction window format '{window.Format}'; use the model/provider that produced it or compact again.",
                        retryable: false);
                }
            }
        }

        var promptEnded = false;
        var delivered = false;
        var streamedText = false;
        var streamedThinking = false;
        try
        {
            if (Volatile.Read(ref activeGeneration) == 0)
            {
                var openingPrefix = string.IsNullOrWhiteSpace(request.SystemPrompt) ? null : request.SystemPrompt;
                var started = await StartPromptAsync(request, openingPrefix, ct).ConfigureAwait(false);
                Volatile.Write(ref activeGeneration, started);
            }

            while (true)
            {
                var next = await channel.NextEventAsync(ct).ConfigureAwait(false);
                if (next.Kind == AcpChannelEventKind.ThinkingDelta)
                {
                    if (next.DeltaText is { Length: > 0 } thinkingChunk)
                    {
                        streamedThinking = true;
                        yield return new ThinkingDelta(thinkingChunk);
                    }

                    continue;
                }

                if (next.Kind == AcpChannelEventKind.TextDelta)
                {
                    if (next.DeltaText is { Length: > 0 } textChunk)
                    {
                        if (!string.IsNullOrWhiteSpace(textChunk))
                        {
                            streamedText = true;
                        }

                        yield return new TextDelta(textChunk);
                    }

                    continue;
                }

                var segment = next.Segment!;
                var completed = CompleteSegment(segment, out promptEnded);
                foreach (var block in completed.Message.Content)
                {
                    switch (block)
                    {
                        case ThinkingBlock thinking when !streamedThinking && thinking.Text.Length > 0:
                            yield return new ThinkingDelta(thinking.Text);
                            break;
                        case TextBlock text when !streamedText && text.Text.Length > 0:
                            yield return new TextDelta(text.Text);
                            break;
                    }
                }

                delivered = true;
                yield return completed;
                break;
            }
        }
        finally
        {
            // An abandoned or failed stream ends the prompt once, only if this provider actually started one and has not
            // already delivered a segment (in which case EndTurnAsync handles any failure/cancellation during tool execution).
            if (!promptEnded && !delivered)
            {
                var generation = Interlocked.Exchange(ref activeGeneration, 0);
                if (generation != 0)
                {
                    try
                    {
                        // The stream is being abandoned without a delivered answer, whether the caller cancelled or the
                        // delivery queue failed: cancel the prompt still running inside the agent before releasing the
                        // session's prompt slot and generation.
                        await channel.CancelAsync(generation).ConfigureAwait(false);
                    }
                    finally
                    {
                        channel.EndPrompt(generation);
                    }
                }
            }
        }
    }

    private async Task<long> StartPromptAsync(ChatRequest request, string? openingPrefix, CancellationToken ct)
    {
        var blocks = PromptBlocks(request.Messages);
        if (request.MediaStore is { } mediaStore)
        {
            blocks = MediaPayloads.Materialize(mediaStore, blocks, ct);
        }

        return await channel.StartPromptAsync(request.Model, blocks, ct, openingPrefix).ConfigureAwait(false);
    }

    private MessageCompleted CompleteSegment(AcpSegment segment, out bool promptEnded)
    {
        var calls = 0;
        foreach (var block in segment.Content)
        {
            if (block is ToolCallBlock)
            {
                calls++;
            }
        }

        var stop = calls > 0 ? StopReason.ToolUse : MapStop(channel.LastPromptStopReason);
        var usage = segment.IsFinal ? channel.LastPromptUsage.ToTokenUsage() : TokenUsage.Empty;
        var message = new ChatMessage(MessageRole.Assistant, segment.Content);
        promptEnded = segment.IsFinal;
        if (segment.IsFinal)
        {
            var generation = Interlocked.Exchange(ref activeGeneration, 0);
            if (generation != 0)
            {
                channel.EndPrompt(generation);
            }
        }

        return new MessageCompleted(message, usage, stop);
    }

    private static StopReason MapStop(string? stopReason) => stopReason switch
    {
        "max_tokens" or "max_tokens_reached" or "max_output_tokens" => StopReason.MaxTokens,
        "refusal" => StopReason.ContentFilter,
        "end_turn" or "max_turn_requests" or null or "" => StopReason.EndTurn,
        _ => StopReason.EndTurn,
    };

    /// <summary>
    /// The content blocks of the turn's trailing user message(s) — preserving text, images and file attachments in order.
    /// Adjacent text blocks are joined with newlines so plain text turns still cross the wire as a single text block.
    /// </summary>
    internal static IReadOnlyList<ContentBlock> PromptBlocks(IReadOnlyList<ChatMessage> messages)
    {
        var last = messages.Count - 1;
        while (last >= 0 && messages[last].Role != MessageRole.User)
        {
            last--;
        }

        if (last < 0)
        {
            return [new TextBlock(string.Empty)];
        }

        var first = last;
        while (first > 0 && messages[first - 1].Role == MessageRole.User)
        {
            first--;
        }

        var result = new List<ContentBlock>(4);
        StringBuilder? text = null;
        for (var messageIndex = first; messageIndex <= last; messageIndex++)
        {
            foreach (var block in messages[messageIndex].Content)
            {
                switch (block)
                {
                    case TextBlock { Text.Length: > 0 } part:
                        text ??= new StringBuilder();
                        if (text.Length > 0)
                        {
                            text.Append('\n');
                        }

                        text.Append(part.Text);
                        break;
                    case ImageBlock image:
                        FlushText(result, ref text);
                        result.Add(image);
                        break;
                    case FileBlock file:
                        FlushText(result, ref text);
                        result.Add(file);
                        break;
                }
            }
        }

        FlushText(result, ref text);
        if (result.Count == 0)
        {
            result.Add(new TextBlock(string.Empty));
        }

        return result;
    }

    private static void FlushText(List<ContentBlock> result, ref StringBuilder? text)
    {
        if (text is { Length: > 0 })
        {
            result.Add(new TextBlock(text.ToString()));
            text.Clear();
        }
    }
}

/// <summary>The discriminated delivery emitted by <see cref="AcpSessionHandle.NextEventAsync"/> during an active prompt.</summary>
internal enum AcpChannelEventKind
{
    TextDelta,
    ThinkingDelta,
    Segment,
}

/// <summary>One live event from an in-flight ACP prompt: a text/thinking delta or a committed segment.</summary>
internal readonly record struct AcpChannelEvent(AcpChannelEventKind Kind, string? DeltaText = null, AcpSegment? Segment = null);
