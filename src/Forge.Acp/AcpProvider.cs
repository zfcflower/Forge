using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Acp.Segments;

namespace Forge.Acp;

/// <summary>
/// The <see cref="IChatProvider"/> of one ACP provider in one Forge session: a thin shape over the session's
/// <see cref="AcpChannel"/> that turns the channel's committed segments into <see cref="ChatStreamEvent"/>s and hands the
/// agent's tool calls to the channel's bridge.
/// <para>
/// Every call to <see cref="StreamAsync"/> advances one assistant message: the first call of a turn sends the turn's
/// <c>session/prompt</c>, each following call continues the same prompt after the agent's tool calls were executed, and the
/// prompt's own end commits the one segment allowed to carry no tool call (see <see cref="AcpSegmentMapper"/>). The model's
/// per-request counters are the prompt's result, not a per-request measurement.
/// </para>
/// </summary>
public sealed class AcpProvider : IChatProvider, IExternalToolBridge
{
    private readonly AcpChannel channel;

    public AcpProvider(string id, AcpChannel channel)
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

        MessageCompleted completed;
        bool promptEnded;
        try
        {
            (completed, promptEnded) = await NextMessageAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A stopped turn asks the agent to end the prompt, and kills its process tree when the grace runs out.
            await channel.CancelAsync().ConfigureAwait(false);
            channel.EndPrompt();
            throw;
        }
        catch
        {
            // A refused prompt or a closed delivery channel ends the turn: the serial gate must be released or the next
            // turn parks in WaitAsync forever.
            channel.EndPrompt();
            throw;
        }

        // The deltas are the same blocks the completed message carries: the transcript streams text and thinking as they come
        // (the mapper already buffered them into one segment), and the loop stores the message from MessageCompleted.
        var delivered = false;
        try
        {
            foreach (var block in completed.Message.Content)
            {
                switch (block)
                {
                    case ThinkingBlock thinking when thinking.Text.Length > 0:
                        yield return new ThinkingDelta(thinking.Text);
                        break;
                    case TextBlock text when text.Text.Length > 0:
                        yield return new TextDelta(text.Text);
                        break;
                }
            }

            delivered = true;
            yield return completed;
        }
        finally
        {
            // An abandoned enumerator (the consumer stopped before the message was delivered) ends the prompt like a failure:
            // the gate is released and a cancelled turn still sends session/cancel to the agent.
            if (!promptEnded && !delivered)
            {
                if (ct.IsCancellationRequested)
                {
                    await channel.CancelAsync().ConfigureAwait(false);
                }

                channel.EndPrompt();
            }
        }
    }

    private async Task<(MessageCompleted Completed, bool PromptEnded)> NextMessageAsync(ChatRequest request, CancellationToken ct)
    {
        if (!channel.HasActivePrompt)
        {
            await channel.StartPromptAsync(request.Model, LastUserText(request.Messages), ct).ConfigureAwait(false);
        }

        var segment = await channel.NextSegmentAsync(ct).ConfigureAwait(false);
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
        if (segment.IsFinal)
        {
            channel.EndPrompt();
        }

        return (new MessageCompleted(message, usage, stop), segment.IsFinal);
    }

    private static StopReason MapStop(string? stopReason) => stopReason switch
    {
        "max_tokens" or "max_tokens_reached" or "max_output_tokens" => StopReason.MaxTokens,
        "refusal" => StopReason.ContentFilter,
        "end_turn" or "max_turn_requests" or null or "" => StopReason.EndTurn,
        _ => StopReason.EndTurn,
    };

    /// <summary>The text of the turn's opening user message - the prompt the agent receives.</summary>
    private static string LastUserText(IReadOnlyList<ChatMessage> messages)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (message.Role != MessageRole.User)
            {
                continue;
            }

            var text = new StringBuilder();
            foreach (var block in message.Content)
            {
                if (block is TextBlock value)
                {
                    text.Append(value.Text);
                }
            }

            return text.ToString();
        }

        return string.Empty;
    }
}
