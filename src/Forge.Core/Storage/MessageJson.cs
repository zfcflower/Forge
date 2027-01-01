using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Storage;

/// <summary>
/// Hand-written JSON projection of <see cref="ChatMessage"/> used for the message log and the SQLite
/// <c>content_json</c> column. Field order is fixed, so equal messages always serialize to identical bytes.
/// </summary>
public static class MessageJson
{
    private const string TypeKey = "type";
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        SkipValidation = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            WriteMessage(writer, message);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Serializes to UTF-8 bytes directly, for SQLite text binding without a UTF-16 detour.</summary>
    public static byte[] SerializeUtf8(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            WriteMessage(writer, message);
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static void WriteMessage(Utf8JsonWriter writer, ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStartObject();
        writer.WriteString("role", RoleName(message.Role));
        if (message.Kind != MessageKind.Standard)
        {
            writer.WriteString("kind", KindName(message.Kind));
        }

        if (message.Description is { Length: > 0 } description)
        {
            writer.WriteString("description", description);
        }

        if (message.Source is { Length: > 0 } source)
        {
            writer.WriteString("source", source);
        }

        if (message.SkillName is { Length: > 0 } skill)
        {
            writer.WriteString("skill", skill);
        }

        if (message.ShellCommand is { Length: > 0 } command)
        {
            writer.WriteString("shell_command", command);
        }

        if (message.Background)
        {
            writer.WriteBoolean("background", true);
        }

        if (message.Directory is { Length: > 0 } directory)
        {
            writer.WriteString("directory", directory);
        }

        writer.WriteStartArray("content");
        foreach (var block in message.Content)
        {
            WriteBlock(writer, block);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    public static ChatMessage Deserialize(string json)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);
        using var document = JsonDocument.Parse(json);
        return Deserialize(document.RootElement);
    }

    public static ChatMessage Deserialize(ReadOnlyMemory<byte> utf8Json)
    {
        if (utf8Json.IsEmpty)
        {
            throw new ArgumentException("Value cannot be empty.", nameof(utf8Json));
        }

        using var document = JsonDocument.Parse(utf8Json);
        return Deserialize(document.RootElement);
    }

    private static ChatMessage Deserialize(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("A serialized message must be a JSON object.");

        var role = ReadRole(root);
        var content = new List<ContentBlock>(4);
        if (root.TryGetProperty("content"u8, out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                content.Add(ReadBlock(block));
            }
        }

        return new ChatMessage(role, content)
        {
            Kind = ReadKind(OptionalString(root, "kind"u8)),
            Description = OptionalString(root, "description"u8),
            Source = OptionalString(root, "source"u8),
            SkillName = OptionalString(root, "skill"u8),
            ShellCommand = OptionalString(root, "shell_command"u8),
            Background = OptionalBool(root, "background"u8),
            Directory = OptionalString(root, "directory"u8),
        };
    }

    private static string KindName(MessageKind kind) => kind switch
    {
        MessageKind.Standard => "standard",
        MessageKind.Synthetic => "synthetic",
        MessageKind.Skill => "skill",
        MessageKind.Shell => "shell",
        MessageKind.LocationSwitched => "location-switched",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown message kind."),
    };

    private static MessageKind ReadKind(string? name) => name is null ? MessageKind.Standard : name switch
    {
        "standard" => MessageKind.Standard,
        "synthetic" => MessageKind.Synthetic,
        "skill" => MessageKind.Skill,
        "shell" => MessageKind.Shell,
        "location-switched" => MessageKind.LocationSwitched,
        _ => throw new JsonException($"Unknown message kind '{name}'."),
    };

    public static string? SerializeUsage(TokenUsage? usage)
    {
        if (usage is not { } value)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>(96);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("input", value.InputTokens);
            writer.WriteNumber("output", value.OutputTokens);
            writer.WriteNumber("cache_read", value.CacheReadTokens);
            writer.WriteNumber("cache_write", value.CacheWriteTokens);
            // Only written when there is something to write: every adapter but Anthropic's reports the fifth field as
            // zero, so their rows keep the exact bytes of the four-field format — a non-Anthropic session's persisted
            // messages cost nothing extra here.
            if (value.CacheWrite1hTokens > 0)
            {
                writer.WriteNumber("cache_write_1h", value.CacheWrite1hTokens);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static TokenUsage? ParseUsage(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        // A corrupted usage cell must not break replay: one bad row would otherwise throw out of ReadAsync and the
        // whole session would refuse to open. Usage is decoration; an unreadable value reads as absent.
        try
        {
            using var document = JsonDocument.Parse(json);
            return ReadUsage(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static TokenUsage? ParseUsage(ReadOnlyMemory<byte> utf8Json)
    {
        if (utf8Json.IsEmpty)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(utf8Json);
            return ReadUsage(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static TokenUsage ReadUsage(JsonElement root) => new(
        OptionalInt(root, "input"u8),
        OptionalInt(root, "output"u8),
        OptionalInt(root, "cache_read"u8),
        OptionalInt(root, "cache_write"u8),
        OptionalInt(root, "cache_write_1h"u8));

    /// <summary>User-visible message text excluding internal <see cref="ThinkingBlock"/> reasoning: used by handover summaries.</summary>
    public static string ExtractVisibleText(ChatMessage message) =>
        ExtractText(message, includeThinking: false);

    /// <summary>Everything a model would see for this message; used for token accounting.</summary>
    public static string ExtractFullText(ChatMessage message) =>
        ExtractText(message, includeThinking: true);

    private static string ExtractText(ChatMessage message, bool includeThinking)
    {
        ArgumentNullException.ThrowIfNull(message);
        var builder = new StringBuilder(256);
        // The full view is what the model reads, so mention blocks contribute their expanded projection; the visible view
        // ignores them (the transcript shows the typed text and mention chips instead).
        var content = includeThinking ? PromptMentions.ExpandForModel(message.Content) : message.Content;
        foreach (var block in content)
        {
            switch (block)
            {
                case TextBlock text:
                    Append(builder, text.Text);
                    break;
                case ThinkingBlock thinking when includeThinking:
                    Append(builder, thinking.Text);
                    break;
                case ToolCallBlock call:
                    Append(builder, call.Name);
                    Append(builder, call.ArgumentsJson);
                    break;
                case ToolResultBlock result:
                    Append(builder, result.Content);
                    break;
                case ArtifactRefBlock artifact:
                    Append(builder, artifact.Description);
                    break;
                case ImageBlock image:
                    Append(builder, ContentPlaceholders.ImagePlaceholder(image));
                    break;
                case FileBlock file:
                    Append(builder, ContentPlaceholders.FilePlaceholder(file));
                    break;
            }
        }

        return builder.ToString();
    }

    public static string RoleName(MessageRole role) => role switch
    {
        MessageRole.System => "system",
        MessageRole.User => "user",
        MessageRole.Assistant => "assistant",
        MessageRole.Tool => "tool",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown message role."),
    };

    public static MessageRole ParseRole(string name) => name switch
    {
        "system" => MessageRole.System,
        "user" => MessageRole.User,
        "assistant" => MessageRole.Assistant,
        "tool" => MessageRole.Tool,
        _ => throw new JsonException($"Unknown message role '{name}'."),
    };

    private static void Append(StringBuilder builder, string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (builder.Length > 0)
        {
            builder.Append('\n');
        }

        builder.Append(text);
    }

    private static void WriteBlock(Utf8JsonWriter writer, ContentBlock block)
    {
        writer.WriteStartObject();
        switch (block)
        {
            case TextBlock text:
                writer.WriteString(TypeKey, "text");
                writer.WriteString("text", text.Text);
                break;
            case ThinkingBlock thinking:
                writer.WriteString(TypeKey, "thinking");
                writer.WriteString("text", thinking.Text);
                if (thinking.Signature is not null)
                {
                    writer.WriteString("signature", thinking.Signature);
                }

                break;
            case ToolCallBlock call:
                writer.WriteString(TypeKey, "tool_call");
                writer.WriteString("id", call.Id);
                writer.WriteString("name", call.Name);
                writer.WriteString("arguments", call.ArgumentsJson);
                if (!string.IsNullOrEmpty(call.Signature))
                {
                    writer.WriteString("signature", call.Signature);
                }

                if (!string.IsNullOrEmpty(call.ToolKind))
                {
                    writer.WriteString("kind", call.ToolKind);
                }

                break;
            case ToolResultBlock result:
                writer.WriteString(TypeKey, "tool_result");
                writer.WriteString("call_id", result.CallId);
                // "content" is always the flattened text: a reader that predates images, and the search index, read only that.
                // "blocks" is written only when the result is more than one plain text block.
                writer.WriteString("content", result.Content);
                if (result.Blocks is not [TextBlock])
                {
                    writer.WriteStartArray("blocks");
                    foreach (var inner in result.Blocks)
                    {
                        WriteBlock(writer, inner);
                    }

                    writer.WriteEndArray();
                }

                if (result.IsError)
                {
                    writer.WriteBoolean("is_error", true);
                }

                break;
            case ArtifactRefBlock artifact:
                writer.WriteString(TypeKey, "artifact");
                writer.WriteString("artifact_id", artifact.ArtifactId);
                writer.WriteString("description", artifact.Description);
                writer.WriteNumber("size_bytes", artifact.SizeBytes);
                break;
            case ImageBlock image:
                writer.WriteString(TypeKey, "image");
                writer.WriteString("media_type", image.MediaType);
                WriteMediaPayload(writer, image.Data, image.Media);
                if (!string.IsNullOrEmpty(image.Name))
                {
                    writer.WriteString("name", image.Name);
                }

                break;
            case FileBlock file:
                writer.WriteString(TypeKey, "file");
                writer.WriteString("media_type", file.MediaType);
                WriteMediaPayload(writer, file.Data, file.Media);
                if (file.Name is not null)
                {
                    writer.WriteString("name", file.Name);
                }

                break;
            case FileMentionBlock fileMention:
                writer.WriteString(TypeKey, "file_mention");
                writer.WriteString("name", fileMention.Name);
                writer.WriteString("mime", fileMention.Mime);
                WriteMediaPayload(writer, fileMention.DataBase64, fileMention.Media);
                if (fileMention.SourcePath is not null)
                {
                    writer.WriteString("source_path", fileMention.SourcePath);
                }

                if (fileMention.Description is not null)
                {
                    writer.WriteString("description", fileMention.Description);
                }

                WriteMention(writer, fileMention.Mention);
                break;
            case AgentMentionBlock agentMention:
                writer.WriteString(TypeKey, "agent_mention");
                writer.WriteString("name", agentMention.Name);
                WriteMention(writer, agentMention.Mention);
                break;
            case SkillMentionBlock skillMention:
                writer.WriteString(TypeKey, "skill_mention");
                writer.WriteString("id", skillMention.Id);
                writer.WriteString("name", skillMention.Name);
                writer.WriteString("text", skillMention.Text);
                WriteMention(writer, skillMention.Mention);
                break;
            case SessionMentionBlock sessionMention:
                writer.WriteString(TypeKey, "session_mention");
                writer.WriteStartArray("mentions");
                foreach (var mention in sessionMention.Mentions)
                {
                    writer.WriteStartObject();
                    writer.WriteString("session_id", mention.SessionId);
                    writer.WriteString("name", mention.Name);
                    writer.WriteString("token", mention.Token);
                    WriteMention(writer, mention.Mention);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                break;
            case NativeCompactionBlock:
                throw new JsonException("A native compaction window is history state and is not persisted as a message block.");
            default:
                throw new JsonException($"Unsupported content block '{block?.GetType().Name ?? "null"}'.");
        }

        writer.WriteEndObject();
    }

    private static MessageRole ReadRole(JsonElement root)
    {
        if (!root.TryGetProperty("role"u8, out var value) || value.ValueKind != JsonValueKind.String)
            throw new JsonException("Property 'role' is missing or not a string.");

        if (value.ValueEquals("assistant"u8)) return MessageRole.Assistant;
        if (value.ValueEquals("user"u8)) return MessageRole.User;
        if (value.ValueEquals("tool"u8)) return MessageRole.Tool;
        if (value.ValueEquals("system"u8)) return MessageRole.System;
        throw new JsonException($"Unknown message role '{value.GetString()}'.");
    }

    private static ContentBlock ReadBlock(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object)
            throw new JsonException("A content block must be a JSON object.");

        if (!block.TryGetProperty("type"u8, out var type) || type.ValueKind != JsonValueKind.String)
            throw new JsonException("Property 'type' is missing or not a string.");

        if (type.ValueEquals("text"u8))
            return new TextBlock(RequiredString(block, "text"u8));
        if (type.ValueEquals("thinking"u8))
            return new ThinkingBlock(RequiredString(block, "text"u8), OptionalString(block, "signature"u8));
        if (type.ValueEquals("tool_call"u8))
            return new ToolCallBlock(
                RequiredString(block, "id"u8),
                RequiredString(block, "name"u8),
                RequiredString(block, "arguments"u8),
                OptionalNonEmpty(block, "signature"u8))
            {
                ToolKind = OptionalNonEmpty(block, "kind"u8),
            };
        if (type.ValueEquals("tool_result"u8))
            return ReadToolResult(block);
        if (type.ValueEquals("artifact"u8))
            return new ArtifactRefBlock(
                RequiredString(block, "artifact_id"u8),
                RequiredString(block, "description"u8),
                OptionalLong(block, "size_bytes"u8));
        if (type.ValueEquals("image"u8))
        {
            var (data, media) = ReadMediaPayload(block);
            return new ImageBlock(RequiredString(block, "media_type"u8), data)
            {
                Name = OptionalString(block, "name"u8),
                Media = media,
            };
        }
        if (type.ValueEquals("file"u8))
        {
            var (data, media) = ReadMediaPayload(block);
            return new FileBlock(
                RequiredString(block, "media_type"u8),
                data,
                OptionalString(block, "name"u8))
            {
                Media = media,
            };
        }
        if (type.ValueEquals("file_mention"u8))
        {
            var (data, media) = ReadMediaPayload(block);
            return new FileMentionBlock(
                RequiredString(block, "name"u8),
                RequiredString(block, "mime"u8),
                data,
                OptionalString(block, "source_path"u8))
            {
                Description = OptionalString(block, "description"u8),
                Mention = ReadMention(block),
                Media = media,
            };
        }
        if (type.ValueEquals("agent_mention"u8))
            return new AgentMentionBlock(RequiredString(block, "name"u8))
            {
                Mention = ReadMention(block),
            };
        if (type.ValueEquals("skill_mention"u8))
            return new SkillMentionBlock(
                RequiredString(block, "id"u8),
                RequiredString(block, "name"u8),
                RequiredString(block, "text"u8))
            {
                Mention = ReadMention(block),
            };
        if (type.ValueEquals("session_mention"u8))
            return ReadSessionMention(block);

        throw new JsonException($"Unknown content block type '{type.GetString()}'.");
    }

    private static SessionMentionBlock ReadSessionMention(JsonElement block)
    {
        if (!block.TryGetProperty("mentions"u8, out var mentions) || mentions.ValueKind != JsonValueKind.Array)
            throw new JsonException("Property 'mentions' is missing or not an array.");

        var refs = new List<SessionMentionRef>(mentions.GetArrayLength());
        foreach (var item in mentions.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new JsonException("A session mention must be a JSON object.");

            refs.Add(new SessionMentionRef(
                RequiredString(item, "session_id"u8),
                RequiredString(item, "name"u8),
                RequiredString(item, "token"u8),
                ReadMention(item)));
        }

        return new SessionMentionBlock(refs);
    }

    private static void WriteMediaPayload(Utf8JsonWriter writer, string data, MediaRef? media)
    {
        if (media is null)
        {
            writer.WriteString("data", data);
            return;
        }

        writer.WriteString("media_id", media.Id);
        writer.WriteNumber("media_size", media.SizeBytes);
    }

    private static (string Data, MediaRef? Media) ReadMediaPayload(JsonElement block)
    {
        var id = OptionalNonEmpty(block, "media_id"u8);
        if (id is not null)
        {
            return (string.Empty, new MediaRef(id, OptionalLong(block, "media_size"u8)));
        }

        return (RequiredString(block, "data"u8), null);
    }

    private static void WriteMention(Utf8JsonWriter writer, PromptMention? mention)
    {
        if (mention is null)
        {
            return;
        }

        writer.WriteStartObject("mention");
        writer.WriteNumber("start", mention.Start);
        writer.WriteNumber("end", mention.End);
        writer.WriteString("text", mention.Text);
        writer.WriteEndObject();
    }

    private static PromptMention? ReadMention(JsonElement element)
    {
        if (!element.TryGetProperty("mention"u8, out var mention))
        {
            return null;
        }

        if (mention.ValueKind != JsonValueKind.Object)
            throw new JsonException("Property 'mention' is not an object.");

        return new PromptMention(
            RequiredInt(mention, "start"u8),
            RequiredInt(mention, "end"u8),
            RequiredString(mention, "text"u8));
    }

    private static ToolResultBlock ReadToolResult(JsonElement block)
    {
        var callId = RequiredString(block, "call_id"u8);
        var isError = OptionalBool(block, "is_error"u8);
        if (!block.TryGetProperty("blocks"u8, out var blocks))
        {
            return new ToolResultBlock(callId, RequiredString(block, "content"u8), isError);
        }

        if (blocks.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Property 'blocks' is not an array.");
        }

        var content = new List<ContentBlock>(blocks.GetArrayLength());
        foreach (var inner in blocks.EnumerateArray())
        {
            var read = ReadBlock(inner);
            if (read is not (TextBlock or ImageBlock or FileBlock))
            {
                throw new JsonException("A tool result holds text, image and file blocks only.");
            }

            content.Add(read);
        }

        return new ToolResultBlock(callId, content, isError);
    }

    private static string RequiredString(JsonElement element, ReadOnlySpan<byte> name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw new JsonException($"Property '{Encoding.UTF8.GetString(name)}' is missing or not a string.");

        return value.GetString() ?? throw new JsonException($"Property '{Encoding.UTF8.GetString(name)}' is null.");
    }

    private static string? OptionalString(JsonElement element, ReadOnlySpan<byte> name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>An absent key and an empty string both mean "no signature": replay reads either as none.</summary>
    private static string? OptionalNonEmpty(JsonElement element, ReadOnlySpan<byte> name) =>
        OptionalString(element, name) is { Length: > 0 } value ? value : null;

    private static bool OptionalBool(JsonElement element, ReadOnlySpan<byte> name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static long OptionalLong(JsonElement element, ReadOnlySpan<byte> name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : 0;

    private static int OptionalInt(JsonElement element, ReadOnlySpan<byte> name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : 0;

    private static int RequiredInt(JsonElement element, ReadOnlySpan<byte> name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
            throw new JsonException($"Property '{Encoding.UTF8.GetString(name)}' is missing or not a number.");

        return number;
    }
}
