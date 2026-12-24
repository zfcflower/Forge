using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Storage;

namespace Forge.Core.Agents;

/// <summary>
/// OpenCode's <c>opencode.session.search</c>: full-text search over session titles, user/assistant text and completed
/// compaction summaries, or a newest-first session list when no query is given.
/// </summary>
public sealed class SessionSearchTool : ITool
{
    public const string Name = "session_search";

    private const string SchemaJson = """
        {"type":"object","properties":{
          "query":{"type":"string","description":"Distinctive keywords, names, numbers or phrases. Omit to list sessions."},
          "scope":{"type":"string","enum":["project","all"],"description":"Which sessions to cover: \"project\" (default) for this project, \"all\" for every project."},
          "sessionID":{"type":"string","description":"Search only inside this session, in any project."},
          "directory":{"type":"string","description":"Only sessions in this directory or below it."},
          "subagents":{"type":"boolean","description":"When listing, include subagent sessions (default false). Searches include them by default."},
          "limit":{"type":"integer","description":"Max sessions. Default 5 when searching (max 20), 20 when listing (max 100)."},
          "offset":{"type":"integer","minimum":0,"description":"When listing, skip this many sessions."}
        },"additionalProperties":false}
        """;

    private readonly ISessionStore sessions;
    private readonly ISessionSearchStore search;

    public SessionSearchTool(ISessionStore sessions, ISessionSearchStore search)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(search);
        this.sessions = sessions;
        this.search = search;
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Find the user's past sessions, in this project unless scope is \"all\". With query: full-text search over session "
        + "titles, user and assistant messages, and compaction summaries. Matches any query word, ranked so messages with more "
        + "and rarer words come first; supports \"exact phrase\", prefix*, AND, OR, NOT. Returns the best-matching sessions "
        + "with up to 3 snippets and messageIDs each. Without query: lists sessions, most recently updated first. Filter "
        + "either way by directory. Follow up with session_read({ sessionID, messageID }).",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        string? query = null;
        string? scope = null;
        string? sessionId = null;
        string? directory = null;
        bool? subagents = null;
        int? limit = null;
        int? offset = null;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Error(ToolArgumentError.NotAnObject(Name, ToolArgumentError.KindOf(root.ValueKind)));
            }

            query = OptionalString(root, "query");
            scope = OptionalString(root, "scope");
            sessionId = OptionalString(root, "sessionID");
            directory = OptionalString(root, "directory");
            subagents = OptionalBool(root, "subagents");
            limit = OptionalInt(root, "limit");
            offset = OptionalInt(root, "offset");

            if (scope is not null && scope is not ("project" or "all"))
            {
                return Error(ToolArgumentError.Refusal(Name, "takes scope \"project\" or \"all\""));
            }
        }
        catch (JsonException exception)
        {
            return Error(ToolArgumentError.NotJson(Name, exception.Message));
        }
        catch (ArgumentException exception)
        {
            return Error(exception.Message);
        }

        string? projectId = null;
        if (string.IsNullOrWhiteSpace(sessionId) && !string.Equals(scope, "all", StringComparison.Ordinal))
        {
            if (string.IsNullOrEmpty(context.SessionId))
            {
                return Error($"{Name}: this agent has no session to scope the project search.");
            }

            var caller = await sessions.GetSessionAsync(context.SessionId, ct).ConfigureAwait(false);
            if (caller is null)
            {
                return Error($"{Name}: the calling session could not be found to scope the project search.");
            }

            projectId = caller.ProjectId ?? string.Empty;
        }

        SessionSearchResult result;
        try
        {
            result = await search.SearchSessionsAsync(
                    new SessionSearchQuery(
                        string.IsNullOrWhiteSpace(query) ? null : query,
                        string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
                        projectId,
                        string.IsNullOrWhiteSpace(directory) ? null : directory,
                        subagents,
                        limit,
                        offset),
                    ct)
                .ConfigureAwait(false);
        }
        catch (SessionSearchUnavailableException exception)
        {
            return Error(exception.Message);
        }

        using var buffer = new MemoryStream();
        using (var writer = SessionSearchJson.Writer(buffer))
        {
            writer.WriteStartObject();
            if (result.Results is { } results)
            {
                writer.WriteStartArray("results");
                foreach (var resultSession in results)
                {
                    writer.WriteStartObject();
                    WriteSummaryFields(writer, resultSession.Session);
                    writer.WriteStartArray("matches");
                    foreach (var match in resultSession.Matches)
                    {
                        writer.WriteStartObject();
                        if (match.MessageId is not null)
                        {
                            writer.WriteString("messageID", match.MessageId);
                        }

                        writer.WriteString("type", match.Type);
                        writer.WriteString("time", FormatTime(match.At));
                        writer.WriteString("snippet", match.Text);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }
            else
            {
                writer.WriteStartArray("sessions");
                foreach (var session in result.Sessions ?? [])
                {
                    writer.WriteStartObject();
                    WriteSummaryFields(writer, session);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                if (result.Next is { } next)
                {
                    writer.WriteNumber("next", next);
                }
                else
                {
                    writer.WriteNull("next");
                }
            }

            writer.WriteEndObject();
        }

        return new ToolResult(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    internal static void WriteSummaryFields(Utf8JsonWriter writer, SessionInfo session)
    {
        var updated = session.LastActiveAt == default ? session.CreatedAt : session.LastActiveAt;
        writer.WriteString("sessionID", session.Id);
        writer.WriteString("title", string.IsNullOrWhiteSpace(session.Title) ? "(untitled)" : session.Title);
        writer.WriteString("directory", session.WorkspacePath);
        writer.WriteString("created", FormatTime(session.CreatedAt));
        writer.WriteString("updated", FormatTime(updated));
        if (session.ParentSessionId is not null)
        {
            writer.WriteString("parentID", session.ParentSessionId);
        }
    }

    internal static string FormatTime(DateTimeOffset time) =>
        time.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static string? OptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException(
                ToolArgumentError.WrongType(Name, name, ToolArgumentError.KindOf(element.ValueKind)));
        }

        return element.GetString();
    }

    private static bool? OptionalBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ArgumentException(
                ToolArgumentError.WrongType(Name, name, ToolArgumentError.KindOf(element.ValueKind)));
        }

        return element.GetBoolean();
    }

    private static int? OptionalInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var number)
            || number is < int.MinValue or > int.MaxValue)
        {
            throw new ArgumentException(
                ToolArgumentError.WrongType(Name, name, ToolArgumentError.KindOf(element.ValueKind)));
        }

        return (int)number;
    }

    private static ToolResult Error(string message) => new(message, IsError: true);
}

/// <summary>
/// OpenCode's <c>opencode.session.read</c>: paged transcript reading around a messageID, including pre-compaction messages
/// and compaction rows. <c>sessionID</c> may be omitted to read the calling session.
/// </summary>
public sealed class SessionReadTool : ITool
{
    public const string Name = "session_read";

    private const string SchemaJson = """
        {"type":"object","properties":{
          "sessionID":{"type":"string","description":"Session to read (default: this session)."},
          "messageID":{"type":"string","description":"Anchor message, from session search or a cursor. Omit to start from the newest or oldest message."},
          "direction":{"type":"string","enum":["around","before","after"],"description":"Which messages to read relative to the anchor (default \"around\"). Without messageID, \"around\" and \"before\" read the newest messages and \"after\" the oldest."},
          "limit":{"type":"integer","description":"Number of messages (default 7, max 50)."},
          "full":{"type":"boolean","description":"Show each tool call's full input, output and error, and include system messages. Default false."}
        },"additionalProperties":false}
        """;

    private readonly ISessionSearchStore search;

    public SessionReadTool(ISessionSearchStore search)
    {
        ArgumentNullException.ThrowIfNull(search);
        this.search = search;
    }

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read messages from one session, including history from before compaction. With messageID (from session search) "
        + "returns messages around it; direction \"before\" or \"after\" reads only one side. Without messageID, reads the "
        + "newest messages, or the oldest with direction \"after\". Tool calls are one-line summaries in calls unless full is "
        + "true. To keep reading, pass older as messageID with direction \"before\", or newer with direction \"after\"; pages "
        + "never repeat.",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        string? sessionId = null;
        string? messageId = null;
        string? direction = null;
        int? limit = null;
        bool? full = null;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Error(ToolArgumentError.NotAnObject(Name, ToolArgumentError.KindOf(root.ValueKind)));
            }

            sessionId = OptionalString(root, "sessionID");
            messageId = OptionalString(root, "messageID");
            direction = OptionalString(root, "direction");
            limit = OptionalInt(root, "limit");
            full = OptionalBool(root, "full");

            if (direction is not null && direction is not ("around" or "before" or "after"))
            {
                return Error(ToolArgumentError.Refusal(Name, "takes direction \"around\", \"before\" or \"after\""));
            }
        }
        catch (JsonException exception)
        {
            return Error(ToolArgumentError.NotJson(Name, exception.Message));
        }
        catch (ArgumentException exception)
        {
            return Error(exception.Message);
        }

        var target = string.IsNullOrWhiteSpace(sessionId) ? context.SessionId : sessionId;
        if (string.IsNullOrEmpty(target))
        {
            return Error($"{Name}: this agent has no session to read.");
        }

        SessionReadResult? result;
        try
        {
            result = await search.ReadSessionPageAsync(
                    new SessionReadQuery(
                        target,
                        string.IsNullOrWhiteSpace(messageId) ? null : messageId,
                        direction ?? "around",
                        limit ?? 7,
                        full == true),
                    ct)
                .ConfigureAwait(false);
        }
        catch (SessionMessageNotFoundException exception)
        {
            return Error(exception.Message);
        }

        if (result is null)
        {
            return Error($"Session not found: {target}");
        }

        var outputs = new Dictionary<string, ToolResultBlock>(StringComparer.Ordinal);
        foreach (var row in result.Messages)
        {
            if (row.Message is not { Role: MessageRole.Tool } toolMessage)
            {
                continue;
            }

            foreach (var block in toolMessage.Content)
            {
                if (block is ToolResultBlock toolResult && toolResult.CallId.Length > 0)
                {
                    outputs[toolResult.CallId] = toolResult;
                }
            }
        }

        using var buffer = new MemoryStream();
        using (var writer = SessionSearchJson.Writer(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("session");
            writer.WriteStartObject();
            SessionSearchTool.WriteSummaryFields(writer, result.Session);
            writer.WriteEndObject();
            if (result.Older is not null)
            {
                writer.WriteString("older", result.Older);
            }

            if (result.Newer is not null)
            {
                writer.WriteString("newer", result.Newer);
            }

            writer.WriteStartArray("messages");
            foreach (var row in result.Messages)
            {
                writer.WriteStartObject();
                writer.WriteString("messageID", row.MessageId);
                writer.WriteString("type", row.Type);
                writer.WriteString("time", SessionSearchTool.FormatTime(row.At));
                if (row.Compaction is { } compaction)
                {
                    var text = compaction.Status switch
                    {
                        CompactionStatus.Completed => compaction.Summary,
                        CompactionStatus.Failed => compaction.Error ?? string.Empty,
                        _ => "(compaction running)",
                    };
                    if (text.Length > 0)
                    {
                        writer.WriteString("text", text);
                    }
                }
                else if (row.Message is { } message)
                {
                    WriteMessage(writer, message, full == true, outputs);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return new ToolResult(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    private static void WriteMessage(
        Utf8JsonWriter writer,
        ChatMessage message,
        bool full,
        IReadOnlyDictionary<string, ToolResultBlock> outputs)
    {
        if (message.Role == MessageRole.Tool)
        {
            var parts = new List<string>();
            foreach (var block in message.Content)
            {
                if (block is not ToolResultBlock result)
                {
                    continue;
                }

                var content = result.Content;
                if (!full)
                {
                    content = Cap(content, 120);
                }

                parts.Add(content);
            }

            if (parts.Count > 0)
            {
                writer.WriteString("text", string.Join("\n", parts));
            }

            return;
        }

        if (message.Role == MessageRole.System)
        {
            var text = TextOf(message);
            if (text.Length > 0)
            {
                writer.WriteString("text", text);
            }

            return;
        }

        if (message.Kind == MessageKind.Shell)
        {
            // OpenCode's shell read shows the command alone unless full asks for the stored output too.
            var content = TextOf(message);
            const string marker = "\n\nOutput:\n";
            var start = content.LastIndexOf(marker, StringComparison.Ordinal);
            var output = start >= 0 ? content[(start + marker.Length)..] : string.Empty;
            var command = message.ShellCommand ?? string.Empty;
            var text = full && output.Length > 0
                ? string.Concat("$ ", command, "\n", output)
                : string.Concat("$ ", command);
            if (text.Length > 0)
            {
                writer.WriteString("text", text);
            }

            return;
        }

        if (message.Role == MessageRole.User)
        {
            var text = TextOf(message, skipAttachments: true);
            if (text.Length > 0)
            {
                writer.WriteString("text", text);
            }

            return;
        }

        var assistantText = TextOf(message);
        if (assistantText.Length > 0)
        {
            writer.WriteString("text", assistantText);
        }

        var hasCalls = false;
        foreach (var block in message.Content)
        {
            if (block is ToolCallBlock)
            {
                hasCalls = true;
                break;
            }
        }

        if (!hasCalls)
        {
            return;
        }

        writer.WriteStartArray("calls");
        foreach (var block in message.Content)
        {
            if (block is not ToolCallBlock call)
            {
                continue;
            }

            if (!full)
            {
                writer.WriteStringValue(call.Name + "(" + Cap(call.ArgumentsJson, 120) + ")");
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("name", call.Name);
            writer.WriteString("status", outputs.TryGetValue(call.Id, out var result) && result.IsError ? "error" : "completed");
            writer.WriteString("input", call.ArgumentsJson);
            if (outputs.TryGetValue(call.Id, out var toolResult))
            {
                writer.WriteString(toolResult.IsError ? "error" : "output", toolResult.Content);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static string TextOf(ChatMessage message, bool skipAttachments = false)
    {
        var builder = new StringBuilder();
        foreach (var block in message.Content)
        {
            if (block is TextBlock text && !(skipAttachments && TextAttachment.IsAttachment(block)))
            {
                if (builder.Length > 0)
                {
                    builder.Append("\n\n");
                }

                builder.Append(text.Text);
            }
        }

        return builder.ToString();
    }

    private static string Cap(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, max), "… [", (text.Length - max).ToString(System.Globalization.CultureInfo.InvariantCulture), " more chars]");
    }

    private static string? OptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException(
                ToolArgumentError.WrongType(Name, name, ToolArgumentError.KindOf(element.ValueKind)));
        }

        return element.GetString();
    }

    private static bool? OptionalBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ArgumentException(
                ToolArgumentError.WrongType(Name, name, ToolArgumentError.KindOf(element.ValueKind)));
        }

        return element.GetBoolean();
    }

    private static int? OptionalInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var number)
            || number is < int.MinValue or > int.MaxValue)
        {
            throw new ArgumentException(
                ToolArgumentError.WrongType(Name, name, ToolArgumentError.KindOf(element.ValueKind)));
        }

        return (int)number;
    }

    private static ToolResult Error(string message) => new(message, IsError: true);
}

internal static class SessionSearchJson
{
    public static Utf8JsonWriter Writer(Stream stream) =>
        new(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = false });
}
