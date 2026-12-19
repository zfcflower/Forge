using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Providers;

namespace Forge.Core.Agents;

/// <summary>
/// Projects stored session entries into the messages one model sees, OpenCode's <c>toLLMMessages</c> boundary: history
/// loading, request building, compaction and prompt estimation all read the same projection. Model-scoped provider
/// metadata (thinking and tool-call signatures) is kept only for the provider and model that produced it.
/// </summary>
internal static class SessionProjection
{
    private const char AnchorSeparator = '\u001f';
    private const string NativeWindowFormat = ProviderFactory.OpenAiResponsesKind;

    /// <summary>Whether a stored message belongs to the active model context; background shell rows never do.</summary>
    internal static bool InContext(ChatMessage message) =>
        message.Kind != MessageKind.Shell || !message.Background;

    /// <summary>
    /// Projects one stored entry into the model-visible context: a compaction checkpoint (the provider-native window
    /// plus its rendered job lists, or the text checkpoint) or the raw message.
    /// </summary>
    internal static (ChatMessage? Head, ChatMessage? Tail) Project(CompactionEntry entry, ModelSettings model)
    {
        if (entry.IsCompaction)
        {
            var record = entry.Compaction!;
            if (record.NativeJson is { Length: > 0 } nativeJson)
            {
                if (!Replayable(record, model))
                {
                    return (null, null);
                }

                var tail = CompactionJobsMetadata.NativeTail(record.MetadataJson) is { Length: > 0 } lists
                    ? ChatMessage.User(lists)
                    : null;
                return (NativeWindowMessage(nativeJson), tail);
            }

            return (CheckpointMessage(record, entry.RecentText), null);
        }

        return entry.Message is { } message && InContext(message)
            ? (ModelScoped(message, entry.ModelKey, model), null)
            : (null, null);
    }

    /// <summary>
    /// A provider-native window replays only on the provider/model that produced it and only while its JSON is a valid
    /// item array. History loading uses the same rule to pick the latest replayable checkpoint.
    /// </summary>
    internal static bool Replayable(CompactionRecord record, ModelSettings model)
    {
        if (record.NativeJson is not { Length: > 0 } native)
        {
            return true;
        }

        if (!string.Equals(record.ProviderId ?? string.Empty, model.ProviderId ?? string.Empty, StringComparison.Ordinal)
            || !string.Equals(record.Model, model.Model, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(native);
            return document.RootElement.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The model-visible messages of <paramref name="entries"/> from <paramref name="start"/> onward, in order.</summary>
    internal static List<ChatMessage> ToMessages(
        IReadOnlyList<CompactionEntry> entries,
        ModelSettings model,
        int start = 0)
    {
        var from = Math.Max(0, start);
        var messages = new List<ChatMessage>(Math.Max(0, entries.Count - from));
        for (var index = from; index < entries.Count; index++)
        {
            var (head, tail) = Project(entries[index], model);
            if (head is not null)
            {
                messages.Add(head);
            }

            if (tail is not null)
            {
                messages.Add(tail);
            }
        }

        return messages;
    }

    /// <summary>The model-visible messages of a loaded instance history, in order.</summary>
    internal static List<ChatMessage> ToMessages(IReadOnlyList<AgentMessage> messages, ModelSettings model)
    {
        var result = new List<ChatMessage>(messages.Count);
        foreach (var entry in messages)
        {
            if (!InContext(entry.Message))
            {
                continue;
            }

            result.Add(ModelScoped(entry.Message, entry.ModelKey, model));
        }

        return result;
    }

    /// <summary>Projects stored entries into the instance's loaded history, keeping each entry's sequence.</summary>
    internal static List<AgentMessage> ToHistory(IReadOnlyList<CompactionEntry> entries, ModelSettings model)
    {
        var result = new List<AgentMessage>(entries.Count);
        foreach (var entry in entries)
        {
            var (head, tail) = Project(entry, model);
            if (head is not null)
            {
                result.Add(new AgentMessage(head, entry.Seq, entry.ModelKey));
            }

            if (tail is not null)
            {
                result.Add(new AgentMessage(tail, entry.Seq, entry.ModelKey));
            }
        }

        return result;
    }

    internal static ChatMessage CheckpointMessage(CompactionRecord record, string recentText) =>
        ChatMessage.User(SessionRecentText.Checkpoint(record, recentText));

    internal static ChatMessage NativeWindowMessage(string nativeJson) =>
        new(MessageRole.User, [new NativeCompactionBlock(NativeWindowFormat, nativeJson)]);

    /// <summary>
    /// Keeps provider metadata that belongs to the model that produced a message and drops it after a model switch, the
    /// way OpenCode replays only same-model signatures and encrypted reasoning. Legacy rows without a model key replay as-is.
    /// </summary>
    private static ChatMessage ModelScoped(ChatMessage message, string? storedKey, ModelSettings model)
    {
        if (message.Role != MessageRole.Assistant
            || storedKey is null
            || MatchesModel(storedKey, model))
        {
            return message;
        }

        List<ContentBlock>? content = null;
        for (var index = 0; index < message.Content.Count; index++)
        {
            switch (message.Content[index])
            {
                case ThinkingBlock { Signature: not null } thinking:
                    content ??= [.. message.Content];
                    content[index] = thinking with { Signature = null };
                    break;
                case ToolCallBlock { Signature: not null } call:
                    content ??= [.. message.Content];
                    content[index] = call with { Signature = null };
                    break;
            }
        }

        return content is null ? message : message with { Content = content };
    }

    private static bool MatchesModel(string storedKey, ModelSettings model)
    {
        var separator = storedKey.IndexOf(AnchorSeparator);
        if (separator < 0)
        {
            return false;
        }

        var provider = storedKey[..separator];
        var rest = storedKey[(separator + 1)..];
        var modelEnd = rest.IndexOf(AnchorSeparator);
        var id = modelEnd < 0 ? rest : rest[..modelEnd];
        return string.Equals(provider, model.ProviderId ?? string.Empty, StringComparison.Ordinal)
               && string.Equals(id, model.Model, StringComparison.Ordinal);
    }
}
