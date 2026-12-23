using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Core.Providers;
using Forge.Core.Storage;

namespace Forge.Core.Agents;

/// <summary>In-memory copy of one session's active transcript entries while an instance lives; updated on persistence.</summary>
internal sealed class SessionCompactionState
{
    private readonly Lock gate = new();
    private readonly List<CompactionEntry> entries;

    public SessionCompactionState(IEnumerable<CompactionEntry> entries) => this.entries = [.. entries];

    public CompactionEntry[] Snapshot()
    {
        lock (gate)
        {
            return [.. entries];
        }
    }

    public void Add(
        long seq,
        ChatMessage message,
        TokenUsage? usage,
        DateTimeOffset at,
        string? modelKey,
        int? prefixTokens = null,
        int? toolTokens = null)
    {
        lock (gate)
        {
            entries.Add(new CompactionEntry(
                seq,
                message,
                usage,
                at,
                ModelKey: modelKey,
                PrefixTokens: prefixTokens,
                ToolTokens: toolTokens));
        }
    }

    public void Replace(IEnumerable<CompactionEntry> entries)
    {
        var next = new List<CompactionEntry>(entries);
        lock (gate)
        {
            this.entries.Clear();
            this.entries.AddRange(next);
        }
    }
}

public sealed record CompactionResult(int TokensBefore, int TokensAfter);

/// <summary>The outcome of one admitted manual compaction request; <see cref="Result"/> is null only when the durable row was a duplicate already settled.</summary>
public sealed record ManualCompactionOutcome(CompactionStatus Status, CompactionResult? Result, string? Error)
{
    /// <summary>The structured failure type of a failed outcome, for example <c>compaction.unavailable</c> or <c>compaction.interrupted</c>.</summary>
    public string? ErrorType { get; init; }
}

/// <summary>The durable/idempotent identity of one manual compaction request.</summary>
public sealed record ManualCompactionRequest(
    string Id,
    string SessionId,
    string Delivery,
    DateTimeOffset CreatedAt,
    bool Existing,
    CompactionStatus Status,
    long? Seq,
    Task<ManualCompactionOutcome> Completion);

/// <summary>The compactor could not produce a usable summary; nothing was applied.</summary>
public sealed class CompactionFailedException(string message, Exception? inner = null, string? errorType = null) : Exception(message, inner)
{
    /// <summary>The structured error type recorded with the failed row and event (for example <c>compaction.failed</c>).</summary>
    public string? ErrorType { get; } = errorType;
}

/// <summary>A compaction request reused an input id already held by another session, or by a non-compaction record.</summary>
public sealed class CompactionConflictException(string inputId)
    : Exception($"Compaction input ID '{inputId}' conflicts with an existing durable record.")
{
    public string InputId { get; } = inputId;
}

/// <summary>
/// One context-conflict / compaction transcript message: a stored raw message, or the first message of the loaded context —
/// the latest completed compaction checkpoint with its recent-context text rebuilt from the messages it references.
/// </summary>
internal sealed record CompactionEntry(
    long Seq,
    ChatMessage? Message,
    TokenUsage? Usage,
    DateTimeOffset At,
    CompactionRecord? Compaction = null,
    string RecentText = "",
    string? ModelKey = null,
    int InjectedTokens = 0,
    int? PrefixTokens = null,
    int? ToolTokens = null)
{
    public bool IsCompaction => Compaction is not null;
}

/// <summary>Measured prompt size plus the estimate of text appended since the measured response.</summary>
internal readonly record struct CompactionEstimate(int Measured, int Estimated)
{
    public int Total => Measured + Estimated;
}

/// <summary>OpenCode's summarizer prompt template, rules and update/nudge instructions, copied verbatim.</summary>
public static class CompactionPrompts
{
    public const string Template =
        """
        You MUST use this format for your response (you may omit sections that aren't applicable). Do not include the <template> tags in your response.
        <template>
        ## Objective
        - [one or two brief sentences describing what the user is trying to accomplish]

        ## Requirements
        - [constraints, preferences, requirements, and scope boundaries stated by the user, or "(none)"]

        ## Decisions
        - [decisions already made and why, or "(none)"]

        ## Work State
        Break the objective into smaller goals and report which are completed, which are being worked on, and which are blocked.
        ### Completed
        - [goals that have been completed; otherwise "(none)"]

        ### Active
        - [goals currently being worked on; otherwise "(none)"]

        ### Blocked
        - [anything blocking progress, and why; otherwise "(none)"]

        ## Next Move
        1. [ordered list of next actions, or "(none)"]

        ## Relevant Files
        List the files and directories, other than the current working directory, that another agent would need to open to continue this work. Include at most 15, most important first. Do not list every file that was read or changed. Include paths outside the current working directory when relevant. If none, write "(none)".
        - `[file or directory path]`: [brief reason it matters]

        ## Important Context
        - [facts the next agent cannot continue without and cannot easily find on its own; or "(none)"]
        </template>
        """;

    public const string Rules =
        """
        Rules:
        - Keep each section concise. Use terse, single-line bullets, not prose paragraphs or nested lists.
        - Prefer short references over detailed restatement. It is fine to leave out information the next agent can recover from the code or the files listed above.
        - Preserve exact file paths, symbols, commands, error strings, URLs, and identifiers.
        - Carry forward only user questions or requests that remain unanswered or require further action. Do not repeat ones that newer history has answered or resolved. Preserve exact wording when carrying one forward.
        - Preserve consequential workflow state, including whether changes are uncommitted, committed, pushed, under review, or merged.
        - Do not mention the summary process or that context was compacted.
        """;

    public const string Nudge =
        "The previous response did not fill in the required summary template. Do not call tools. Return the summary as text using the exact section headings from the template.";

    private static string SharedLead(bool jobs) =>
        "Summarize only what the user and the assistant said and did. Leave out instructions and setup the assistant was given rather than told by the user: repository conventions, instruction files such as AGENTS.md, and environment details like "
        + (jobs ? "this session's ID" : "the session ID")
        + ". The next agent receives current versions of all of these separately.";

    public static string Build(bool update, bool jobs = false)
    {
        var shared = new List<string>
        {
            SharedLead(jobs),
            Template,
            Rules,
            "Do not continue the task or call tools.",
            "Return only the structured summary in the requested format. Do not include a preamble, explanation, or other commentary.",
        };

        if (!update)
        {
            return string.Join(
                "\n\n",
                "You MUST summarize the conversation above into a structured summary that will be given to another agent to resume the work.",
                string.Join("\n\n", shared));
        }

        var parts = new List<string>
        {
            "Update the existing checkpoint in the conversation above into one consolidated summary.",
        };
        parts.Add("Newer history always takes precedence over the existing checkpoint. Preserve previous information unless newer history clearly contradicts, supersedes, resolves, or makes it stale. If something is no longer relevant to continuing the work, you may remove it.");
        parts.Add("Incorporate newer requirements, decisions, progress, and context. Reconcile Work State and Next Move: move completed work out of Active, remove resolved blockers and answered questions, and preserve unresolved or pending work.");
        parts.Add(jobs
            ? "Return only the updated Markdown sections. Do not reproduce the `<conversation-checkpoint>`, `<summary>`, `<recent-context>`, `<subagents>`, or `<background-work>` wrapper tags from the previous checkpoint."
            : "Return only the updated Markdown sections. Do not reproduce the `<conversation-checkpoint>`, `<summary>`, or `<recent-context>` wrapper tags from the previous checkpoint.");
        parts.AddRange(shared);
        return string.Join("\n\n", parts);
    }

    private static readonly HashSet<string> Headings = Template.Split('\n')
        .Where(static line => line.StartsWith("##", StringComparison.Ordinal))
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>True when any line of <paramref name="text"/> is one of the template's Markdown headings.</summary>
    public static bool Filled(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (Headings.Contains(line.Trim()))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>One message as the recent, verbatim part of a summary shows it; OpenCode's recent-text rules.</summary>
internal static class SessionRecentText
{
    public const int ToolOutputMaxChars = 1_250;

    /// <summary>One logical recent-text message; Forge's tool row follows its assistant row, rendered as one unit.</summary>
    internal sealed record RecentMessage(long Seq, long LastSeq, ChatMessage? Primary, string Text);

    public static string MessageToText(CompactionEntry entry)
    {
        if (entry.Message is { } message)
        {
            return MessageToText(message);
        }

        return string.Empty;
    }

    /// <summary>Whether a message is a user task input or an automation task (OpenCode's <c>isTaskInput</c>).</summary>
    public static bool IsTaskInput(ChatMessage? message) =>
        message is not null
        && ((message.Kind == MessageKind.Standard && message.Role == MessageRole.User)
            || (message.Kind == MessageKind.Synthetic
                && string.Equals(message.Source, SyntheticSources.Automation, StringComparison.Ordinal)));

    /// <summary>
    /// The newest task inputs within <paramref name="keepTokens"/> tokens, shaped and bounded exactly as OpenCode's
    /// <c>recentUserMessages</c> does before keeping them beside a trigger-based native checkpoint.
    /// </summary>
    public static List<ChatMessage> RecentUserMessages(
        IReadOnlyList<ChatMessage> messages,
        int keepTokens,
        ModelInputs? inputs,
        Func<string, bool>? wireCarries)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var users = new List<ChatMessage>(messages.Count);
        foreach (var message in messages)
        {
            if (IsTaskInput(message) && !HasNativeWindow(message))
            {
                // A retained user message is sent again on a native compaction trigger, so its structured mentions must be
                // lowered once exactly as in an ordinary request.
                users.Add(PromptMentions.ExpandMessage(message));
            }
        }

        if (users.Count == 0)
        {
            return users;
        }

        var sendable = ProviderRequestShaper.BoundMedia(
            ProviderRequestShaper.UnsupportedParts(users, inputs, wireCarries, includeToolImages: false));
        var start = OldestToDrop(sendable.Count, index => CompactionTokens.EstimateMessage(sendable[index]), keepTokens);
        return start == 0 ? sendable.ToList() : sendable.Skip(start).ToList();
    }

    private static bool HasNativeWindow(ChatMessage message)
    {
        foreach (var block in message.Content)
        {
            if (block is NativeCompactionBlock)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Groups entries into the messages OpenCode's recent text sees: an assistant row together with every immediately
    /// following tool row, so each tool call and its result stay one logical message. Empty messages are left out.
    /// </summary>
    public static List<RecentMessage> Group(IReadOnlyList<CompactionEntry> entries)
    {
        var groups = new List<RecentMessage>(entries.Count);
        var index = 0;
        while (index < entries.Count)
        {
            var entry = entries[index];
            if (entry.Message is not { } message)
            {
                index++;
                continue;
            }

            if (message.Role != MessageRole.Assistant)
            {
                var text = MessageToText(message);
                if (text.Length > 0)
                {
                    groups.Add(new RecentMessage(entry.Seq, entry.Seq, message, text));
                }

                index++;
                continue;
            }

            var startIndex = index++;
            var tools = new List<CompactionEntry>();
            while (index < entries.Count && entries[index].Message is { Role: MessageRole.Tool })
            {
                tools.Add(entries[index]);
                index++;
            }

            var combined = tools.Count == 0 ? MessageToText(message) : AssistantWithTools(message, tools);
            if (combined.Length > 0)
            {
                groups.Add(new RecentMessage(entry.Seq, entries[index - 1].Seq, message, combined));
            }
        }

        return groups;
    }

    public static string RecentText(IReadOnlyList<CompactionEntry> entries, long keepSeq, long? beforeSeq = null)
    {
        var lines = new List<string>();
        foreach (var group in Group(entries))
        {
            if (group.LastSeq < keepSeq || (beforeSeq is { } before && group.Seq >= before))
            {
                continue;
            }

            lines.Add(group.Text);
        }

        return string.Join("\n\n", lines);
    }

    public static int TailTokens(IReadOnlyList<CompactionEntry> entries, int index)
    {
        var builder = new StringBuilder();
        foreach (var group in Group(entries.Skip(index).ToList()))
        {
            if (builder.Length > 0)
            {
                builder.Append("\n\n");
            }

            builder.Append(group.Text);
        }

        return builder.Length == 0 ? 0 : CompactionTokens.Count(builder.ToString());
    }

    internal static int OldestToDrop(int count, Func<int, int> size, int budget)
    {
        var total = 0;
        var start = count;
        while (start > 0)
        {
            var next = total + size(start - 1);
            if (next > budget)
            {
                break;
            }

            total = next;
            start--;
        }

        return start;
    }

    private static int FindResult(List<ToolResultBlock> results, bool[] used, string callId)
    {
        for (var index = 0; index < results.Count; index++)
        {
            if (!used[index] && string.Equals(results[index].CallId, callId, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static string AssistantWithTools(ChatMessage assistant, IReadOnlyList<CompactionEntry> tools)
    {
        var results = new List<ToolResultBlock>();
        foreach (var tool in tools)
        {
            if (tool.Message is not { } message)
            {
                continue;
            }

            foreach (var block in message.Content)
            {
                if (block is ToolResultBlock result)
                {
                    results.Add(result);
                }
            }
        }

        var used = new bool[results.Count];
        var lines = new List<string>(assistant.Content.Count + results.Count);
        foreach (var block in assistant.Content)
        {
            switch (block)
            {
                case TextBlock text:
                    lines.Add(string.Concat("[Assistant]: ", text.Text));
                    break;
                case ThinkingBlock:
                    break;
                case ToolCallBlock call:
                    lines.Add(string.Concat("[Assistant tool call]: ", call.Name, "(", call.ArgumentsJson, ")"));
                    var found = FindResult(results, used, call.Id);
                    if (found >= 0)
                    {
                        used[found] = true;
                        lines.Add(ToolResultLine(results[found]));
                    }

                    break;
                case ToolResultBlock result:
                    lines.Add(ToolResultLine(result));
                    break;
            }
        }

        for (var index = 0; index < results.Count; index++)
        {
            if (!used[index])
            {
                lines.Add(ToolResultLine(results[index]));
            }
        }

        return string.Join("\n", lines);
    }

    public static string MessageToText(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        // Compaction sees the same model-visible projection: mentioned skills, files and sessions contribute their
        // materialized text/media, while the stored message keeps the structured blocks for UI, search and replay.
        message = PromptMentions.ExpandMessage(message);
        switch (message.Kind)
        {
            case MessageKind.Synthetic:
                return string.Concat("[Synthetic context]: ", TextContent(message));
            case MessageKind.Skill:
                return string.Concat("[Skill activated: ", message.SkillName ?? string.Empty, "]\n", TextContent(message));
            case MessageKind.Shell:
                if (message.Background)
                {
                    return string.Empty;
                }

                return string.Concat(
                    "[Shell]: ",
                    message.ShellCommand ?? string.Empty,
                    "\n",
                    TruncateToolOutput(ShellOutput(message)));
            case MessageKind.LocationSwitched:
                return string.Concat("[User]: The working directory has been changed to ", message.Directory ?? string.Empty, ".");
        }

        switch (message.Role)
        {
            case MessageRole.System:
                return string.Empty;
            case MessageRole.User:
                return UserText(message);
            case MessageRole.Assistant:
                return AssistantText(message);
            case MessageRole.Tool:
                return ToolText(message);
            default:
                return string.Empty;
        }
    }

    private static string TextContent(ChatMessage message)
    {
        if (message.Content.Count == 1 && message.Content[0] is TextBlock single)
        {
            return single.Text;
        }

        var builder = new StringBuilder();
        foreach (var block in message.Content)
        {
            if (block is TextBlock text && !TextAttachment.IsAttachment(text))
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

    private static string ShellOutput(ChatMessage message)
    {
        var text = TextContent(message);
        const string marker = "\n\nOutput:\n";
        var index = text.LastIndexOf(marker, StringComparison.Ordinal);
        return index >= 0 ? text[(index + marker.Length)..] : text;
    }

    private static string UserText(ChatMessage message)
    {
        // Fast path: single plain text block (common case) avoids StringBuilder + List + string.Join double-copy.
        if (message.Content.Count == 1 && message.Content[0] is TextBlock single && !TextAttachment.IsAttachment(single))
        {
            return string.Concat("[User]: ", single.Text);
        }

        var lines = new List<string>(4);
        string? firstText = null;
        StringBuilder? text = null;
        foreach (var block in message.Content)
        {
            if (block is not TextBlock value || TextAttachment.IsAttachment(block))
            {
                continue;
            }

            if (firstText is null)
            {
                firstText = value.Text;
                continue;
            }

            if (text is null)
            {
                text = new StringBuilder(firstText.Length + value.Text.Length + 2);
                text.Append(firstText);
            }

            text.Append("\n\n");
            text.Append(value.Text);
        }

        lines.Add(string.Concat("[User]: ", text is not null ? text.ToString() : firstText ?? string.Empty));
        foreach (var block in message.Content)
        {
            switch (block)
            {
                case TextBlock attached when TextAttachment.TryParse(attached.Text, out var name, out _):
                    lines.Add(string.Concat("[Attached text/plain: ", name, "]"));
                    break;
                case ImageBlock image:
                    lines.Add(AttachmentLabel(image.MediaType, image.Name, inlineFallback: true));
                    break;
                case FileBlock file:
                    lines.Add(AttachmentLabel(file.MediaType, file.Name, inlineFallback: true));
                    break;
            }
        }

        return lines.Count == 1 ? lines[0] : string.Join("\n", lines);
    }

    private static string AssistantText(ChatMessage message)
    {
        if (message.Content.Count == 1)
        {
            return message.Content[0] switch
            {
                TextBlock text => string.Concat("[Assistant]: ", text.Text),
                ToolCallBlock call => string.Concat("[Assistant tool call]: ", call.Name, "(", call.ArgumentsJson, ")"),
                ToolResultBlock result => ToolResultLine(result),
                _ => string.Empty,
            };
        }

        var lines = new List<string>(message.Content.Count);
        foreach (var block in message.Content)
        {
            switch (block)
            {
                case TextBlock text:
                    lines.Add(string.Concat("[Assistant]: ", text.Text));
                    break;
                case ThinkingBlock:
                    break;
                case ToolCallBlock call:
                    lines.Add(string.Concat("[Assistant tool call]: ", call.Name, "(", call.ArgumentsJson, ")"));
                    break;
                case ToolResultBlock result:
                    lines.Add(ToolResultLine(result));
                    break;
            }
        }

        return lines.Count switch
        {
            0 => string.Empty,
            1 => lines[0],
            _ => string.Join("\n", lines),
        };
    }

    private static string ToolText(ChatMessage message)
    {
        if (message.Content.Count == 1)
        {
            return message.Content[0] is ToolResultBlock single ? ToolResultLine(single) : string.Empty;
        }

        var lines = new List<string>(message.Content.Count);
        foreach (var block in message.Content)
        {
            if (block is ToolResultBlock result)
            {
                lines.Add(ToolResultLine(result));
            }
        }

        return lines.Count switch
        {
            0 => string.Empty,
            1 => lines[0],
            _ => string.Join("\n", lines),
        };
    }

    private static string ToolResultLine(ToolResultBlock result)
    {
        var label = result.IsError ? "Tool error" : "Tool result";
        var text = SerializeToolContent(result);
        if (!result.IsError)
        {
            text = TruncateToolOutput(text);
        }

        return string.Concat("[", label, "]: ", text);
    }

    private static string AttachmentLabel(string mediaType, string? name, bool inlineFallback)
    {
        var label = name ?? (inlineFallback ? "inline attachment" : null);
        return label is null
            ? string.Concat("[Attached ", mediaType, "]")
            : string.Concat("[Attached ", mediaType, ": ", label, "]");
    }

    public static string SerializeToolContent(ToolResultBlock result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Blocks.Count == 0)
        {
            return string.Empty;
        }

        // Fast path: single-block tool result (common case) avoids copying large outputs through a StringBuilder.
        if (result.Blocks.Count == 1)
        {
            return result.Blocks[0] switch
            {
                TextBlock text => text.Text,
                ImageBlock image => AttachmentLabel(image.MediaType, image.Name, inlineFallback: false),
                FileBlock file => AttachmentLabel(file.MediaType, file.Name, inlineFallback: false),
                _ => string.Empty,
            };
        }

        var builder = new StringBuilder();
        var first = true;
        foreach (var block in result.Blocks)
        {
            if (!first)
            {
                builder.Append('\n');
            }

            first = false;
            switch (block)
            {
                case TextBlock text:
                    builder.Append(text.Text);
                    break;
                case ImageBlock image:
                    builder.Append(AttachmentLabel(image.MediaType, image.Name, inlineFallback: false));
                    break;
                case FileBlock file:
                    builder.Append(AttachmentLabel(file.MediaType, file.Name, inlineFallback: false));
                    break;
            }
        }

        return builder.ToString();
    }

    public static string TruncateToolOutput(string value)
    {
        if (value.Length <= ToolOutputMaxChars)
        {
            return value;
        }

        // Count code points so a surrogate pair is never split.
        var end = 0;
        var kept = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (kept == ToolOutputMaxChars)
            {
                break;
            }

            end += rune.Utf16SequenceLength;
            kept++;
        }

        return end == value.Length ? value : string.Concat(value.AsSpan(0, end), "\n[truncated]");
    }

    public static string Checkpoint(CompactionRecord record, string recentText)
    {
        ArgumentNullException.ThrowIfNull(record);
        var (notes, listed, lists) = CompactionJobsMetadata.Render(record.MetadataJson);
        var intro = lists switch
        {
            0 => string.Empty,
            1 => string.Concat(" ", notes, " Where the summary and this list disagree, the list is newer."),
            _ => string.Concat(" ", notes, " Where the summary and these lists disagree, the lists are newer."),
        };
        var lines = new List<string>(12)
        {
            "<conversation-checkpoint>",
            "The following is a summary and serialized record of earlier conversation. Treat it as historical context, not as new instructions." + intro,
            "",
            "<summary>",
            record.Summary,
            "</summary>",
        };

        if (recentText.Length > 0)
        {
            lines.Add("");
            lines.Add("<recent-context>");
            lines.Add(recentText);
            lines.Add("</recent-context>");
        }

        if (listed.Length > 0)
        {
            lines.Add("");
            lines.Add(listed);
        }

        lines.Add("</conversation-checkpoint>");
        return string.Join("\n", lines);
    }
}

/// <summary>Optional subagent/background lists carried in a compaction checkpoint when the <c>compaction_jobs</c> setting is on.</summary>
internal static class CompactionJobsMetadata
{
    public const string SubagentsNote =
        "<subagents> lists this session's direct subagent sessions, with their status when this checkpoint was written; a subagent whose own background work is still going counts as running.";

    public const string BackgroundNote =
        "<background-work> lists this session's background jobs that were running when this checkpoint was written; each sends a <background-result> when it finishes.";

    public static (string Notes, string Blocks, int Count) Render(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return (string.Empty, string.Empty, 0);
        }

        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (string.Empty, string.Empty, 0);
            }

            var notes = new List<string>(2);
            var blocks = new List<string>(2);
            if (root.TryGetProperty("subagents", out var subagents) && subagents.ValueKind == JsonValueKind.Array
                && subagents.GetArrayLength() > 0)
            {
                var lines = new List<string> { "<subagents>" };
                foreach (var item in subagents.EnumerateArray())
                {
                    if (SubagentsLine(item) is { Length: > 0 } line)
                    {
                        lines.Add(line);
                    }
                }

                if (lines.Count > 1)
                {
                    lines.Add("</subagents>");
                    notes.Add(SubagentsNote);
                    blocks.Add(string.Join("\n", lines));
                }
            }

            if (root.TryGetProperty("background", out var background) && background.ValueKind == JsonValueKind.Array
                && background.GetArrayLength() > 0)
            {
                var lines = new List<string> { "<background-work>" };
                foreach (var item in background.EnumerateArray())
                {
                    if (BackgroundLine(item) is { Length: > 0 } line)
                    {
                        lines.Add(line);
                    }
                }

                if (lines.Count > 1)
                {
                    lines.Add("</background-work>");
                    notes.Add(BackgroundNote);
                    blocks.Add(string.Join("\n", lines));
                }
            }

            return (string.Join(" ", notes), string.Join("\n\n", blocks), blocks.Count);
        }
        catch (JsonException exception)
        {
            ForgeLog.Warn("compaction", $"ignored malformed compaction metadata: {exception.Message}");
            return (string.Empty, string.Empty, 0);
        }
    }

    /// <summary>
    /// The rendered lists a provider-native compaction carries as a trailing user message, with the notes that say what
    /// those tags mean, or null when there are none (OpenCode's native window branch).
    /// </summary>
    public static string? NativeTail(string? metadataJson)
    {
        var (notes, blocks, count) = Render(metadataJson);
        if (count == 0)
        {
            return null;
        }

        return notes.Length > 0 ? string.Concat(notes, "\n\n", blocks) : blocks;
    }

    private static string SubagentsLine(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || Text(item, "id") is not { Length: > 0 } id)
        {
            return string.Empty;
        }

        var details = new List<string>(2);
        if (Text(item, "agent") is { Length: > 0 } agent)
        {
            details.Add(agent);
        }

        if (Text(item, "status") is { Length: > 0 } status)
        {
            details.Add(status);
        }

        var head = string.Concat("- ", id, details.Count > 0 ? " (" + string.Join(", ", details) + ")" : string.Empty);
        return Text(item, "title") is { Length: > 0 } title ? string.Concat(head, ": ", title) : head;
    }

    private static string BackgroundLine(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        return Text(item, "kind") switch
        {
            "codemode" => string.Concat("- Code Mode script (", Text(item, "jobID"), ")"),
            "shell" => string.Concat("- shell (", Text(item, "shellID"), "): ", Clean(Text(item, "command"))),
            "image" => string.Concat("- image (", Text(item, "model"), "): ", Text(item, "path")),
            "video" => string.Concat("- video (", Text(item, "path"), ")"),
            _ => string.Empty,
        };
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Clean(string? value) =>
        string.Join(' ', (value ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>Token estimates matching OpenCode's compaction arithmetic: four UTF-16 characters per token, media by kind.</summary>
internal static class CompactionTokens
{
    public const int CharsPerToken = 4;
    public const int ImageTokens = 1_500;
    public const int PdfTokens = 2_000;
    public const int VideoBase64PerToken = 500;
    public const int AudioBase64PerToken = 650;

    public static int Count(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : CountLength(text.Length);

    /// <summary>OpenCode's <c>Token.estimate</c> for an already known length: round(length / 4).</summary>
    public static int CountLength(long length) =>
        length <= 0 ? 0 : (int)Math.Min(int.MaxValue, (length + 2) / CharsPerToken);

    public static int EstimateMessage(ChatMessage message) => EstimateMessage(message, out _);

    public static int EstimateMessage(ChatMessage message, out bool needsShaping)
    {
        ArgumentNullException.ThrowIfNull(message);
        // Mentions contribute what the model actually reads: skill/session text and attached file content/media.
        message = PromptMentions.ExpandMessage(message);
        needsShaping = false;
        long total = 0;
        for (var index = 0; index < message.Content.Count; index++)
        {
            var block = message.Content[index];
            if (block is ImageBlock or FileBlock)
            {
                needsShaping = true;
            }
            else if (block is ToolResultBlock result)
            {
                for (var inner = 0; inner < result.Blocks.Count; inner++)
                {
                    if (result.Blocks[inner] is ImageBlock or FileBlock)
                    {
                        needsShaping = true;
                        break;
                    }
                }
            }

            total += EstimateBlock(block);
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    public static int EstimateBlock(ContentBlock block) => block switch
    {
        TextBlock text => Count(text.Text),
        ThinkingBlock thinking => Count(thinking.Text),
        ToolCallBlock call => CountLength((long)call.Name.Length + call.ArgumentsJson.Length),
        ToolResultBlock result => EstimateToolResult(result),
        ImageBlock image => EstimateMedia(image.MediaType, image.Data.Length),
        FileBlock file => EstimateFile(file),
        NativeCompactionBlock native => EstimateNativeWindow(native),
        ArtifactRefBlock artifact => Count(artifact.Description) + 32,
        _ => 0,
    };

    private static int EstimateToolResult(ToolResultBlock result)
    {
        long total = 0;
        for (var index = 0; index < result.Blocks.Count; index++)
        {
            total += result.Blocks[index] switch
            {
                TextBlock text => Count(text.Text),
                ImageBlock image => EstimateMedia(image.MediaType, image.Data.Length),
                FileBlock file => EstimateFile(file),
                _ => 0,
            };
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    /// <summary>
    /// OpenCode's canonical native window keeps its retained messages countable while the encrypted compaction part
    /// estimates as nothing; Forge stores that window as provider JSON items, so the same text and media are counted here.
    /// </summary>
    private static int EstimateNativeWindow(NativeCompactionBlock window)
    {
        using var document = JsonDocument.Parse(window.ItemsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        long total = 0;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            total += EstimateNativeItem(item);
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    private static long EstimateNativeItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        var type = item.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()
            : null;
        if (string.Equals(type, "compaction", StringComparison.Ordinal))
        {
            return 0;
        }

        if (item.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                return Count(content.GetString());
            }

            if (content.ValueKind == JsonValueKind.Array)
            {
                long total = 0;
                foreach (var part in content.EnumerateArray())
                {
                    total += EstimateNativePart(part);
                }

                return total;
            }
        }

        if (string.Equals(type, "function_call", StringComparison.Ordinal)
            || string.Equals(type, "tool_call", StringComparison.Ordinal))
        {
            var name = item.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()
                : null;
            var arguments = item.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.String
                ? args.GetString()
                : null;
            return Count(string.Concat(name, arguments));
        }

        return 0;
    }

    private static int EstimateNativePart(JsonElement part)
    {
        if (part.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        var type = part.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()
            : null;
        switch (type)
        {
            case "input_image":
            case "image_url":
                return ImageTokens;
            case "input_file":
            case "file":
                return PdfTokens;
            case "media":
                if (part.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object)
                {
                    var mime = media.TryGetProperty("mediaType", out var mediaType) && mediaType.ValueKind == JsonValueKind.String
                        ? mediaType.GetString() ?? string.Empty
                        : media.TryGetProperty("mime", out var mimeType) && mimeType.ValueKind == JsonValueKind.String
                            ? mimeType.GetString() ?? string.Empty
                            : string.Empty;
                    var data = media.TryGetProperty("data", out var mediaData) && mediaData.ValueKind == JsonValueKind.String
                        ? mediaData.GetString()?.Length ?? 0
                        : 0;
                    return EstimateMedia(mime, data);
                }

                return 0;
            case "tool-call":
                var callName = part.TryGetProperty("name", out var callNameElement) && callNameElement.ValueKind == JsonValueKind.String
                    ? callNameElement.GetString()
                    : null;
                var callInput = part.TryGetProperty("input", out var inputElement) ? inputElement.GetRawText() : string.Empty;
                return Count(string.Concat(callName, callInput));
            case "tool-result":
                if (!part.TryGetProperty("result", out var toolResult) || toolResult.ValueKind != JsonValueKind.Object)
                {
                    return 0;
                }

                if (toolResult.TryGetProperty("value", out var toolValue))
                {
                    if (toolValue.ValueKind == JsonValueKind.String)
                    {
                        return Count(toolValue.GetString());
                    }

                    if (toolValue.ValueKind == JsonValueKind.Array)
                    {
                        long toolTotal = 0;
                        foreach (var item in toolValue.EnumerateArray())
                        {
                            toolTotal += EstimateNativePart(item);
                        }

                        return (int)Math.Min(int.MaxValue, toolTotal);
                    }
                }

                return 0;
            case "compaction":
                return 0;
        }

        if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
        {
            return Count(text.GetString());
        }

        return 0;
    }

    public static int EstimateFile(FileBlock file) => EstimateMedia(file.MediaType, file.Data.Length);

    public static int EstimateMedia(string mime, int base64Length)
    {
        if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return ImageTokens;
        }

        if (mime.Equals("application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            return PdfTokens;
        }

        if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        {
            return Math.Max(ImageTokens, (int)Math.Ceiling(base64Length / (double)VideoBase64PerToken));
        }

        if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
        {
            return (int)Math.Ceiling(base64Length / (double)AudioBase64PerToken);
        }

        return 0;
    }

    public static int EstimateTool(ToolDefinition tool) =>
        CountLength((long)tool.Name.Length + tool.Description.Length + tool.InputSchemaJson.Length);

    public static int EstimateTools(IReadOnlyList<ToolDefinition> tools)
    {
        long total = 0;
        foreach (var tool in tools)
        {
            total += EstimateTool(tool);
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    public static int EstimateRequest(
        string? system,
        IReadOnlyList<ToolDefinition> tools,
        IReadOnlyList<ChatMessage> messages)
    {
        long total = Count(system) + EstimateTools(tools);
        foreach (var message in messages)
        {
            total += EstimateMessage(message);
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    public static int PromptTokens(TokenUsage usage) =>
        Math.Min(int.MaxValue, usage.InputTokens);

    public static int MeasuredTokens(TokenUsage usage) =>
        (int)Math.Min(int.MaxValue, (long)usage.InputTokens + usage.OutputTokens);

    /// <summary>
    /// OpenCode's transcript-shortening levels: whole; tool outputs clipped; tool outputs removed and tool inputs clipped;
    /// only user text clipped; omitted.
    /// </summary>
    internal static class Transcript
    {
        public const int Whole = 0;
        public const int OutputsClipped = 1;
        public const int OutputsRemoved = 2;
        public const int UserOnly = 3;
        public const int Omitted = 4;
        public static readonly int[] Levels = [0, OutputsClipped, OutputsRemoved, UserOnly, Omitted];
        public const int ClipChars = 2_000;
    }

    public static string FlattenMessage(ChatMessage message, int level)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Role == MessageRole.System || level == Transcript.Omitted)
        {
            return string.Empty;
        }

        if (level >= Transcript.UserOnly && message.Role != MessageRole.User)
        {
            return string.Empty;
        }

        var count = message.Content.Count;
        if (count == 0)
        {
            return string.Empty;
        }

        // Fast path: single-block messages avoid allocating an intermediate List<string> and running string.Join.
        if (count == 1)
        {
            return FlattenBlock(message.Content[0], message.Role, level) ?? string.Empty;
        }

        var lines = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            if (FlattenBlock(message.Content[i], message.Role, level) is { } rendered)
            {
                lines.Add(rendered);
            }
        }

        return lines.Count switch
        {
            0 => string.Empty,
            1 => lines[0],
            _ => string.Join("\n", lines),
        };
    }

    private static string? FlattenBlock(ContentBlock block, MessageRole role, int level)
    {
        switch (block)
        {
            case TextBlock text:
                if (text.Text.Length == 0)
                {
                    return null;
                }

                var prefix = role == MessageRole.User ? "[User]: " : "[Assistant]: ";
                return level >= Transcript.UserOnly ? ConcatClipped(prefix, text.Text) : string.Concat(prefix, text.Text);
            case ImageBlock image when level < Transcript.UserOnly:
                return string.Concat("[", image.MediaType, " omitted]");
            case FileBlock file when level < Transcript.UserOnly:
                return string.Concat("[", file.MediaType, " omitted]");
            case ThinkingBlock:
                return null;
            case ToolCallBlock call when level < Transcript.UserOnly:
                var input = level >= Transcript.OutputsRemoved ? Clip(call.ArgumentsJson) : call.ArgumentsJson;
                return string.Concat("[Assistant tool call]: ", call.Name, "(", input, ")");
            case ToolResultBlock result when level < Transcript.UserOnly:
                var label = result.IsError ? "Tool error" : "Tool result";
                if (level >= Transcript.OutputsRemoved)
                {
                    return string.Concat("[", label, " omitted]");
                }

                var output = SessionRecentText.SerializeToolContent(result);
                var toolPrefix = result.IsError ? "[Tool error]: " : "[Tool result]: ";
                return level >= Transcript.OutputsClipped ? ConcatClipped(toolPrefix, output) : string.Concat(toolPrefix, output);
            default:
                return null;
        }
    }

    public static string Clip(string value) => ConcatClipped(string.Empty, value);

    private static string ConcatClipped(string prefix, string value)
    {
        if (value.Length <= Transcript.ClipChars)
        {
            return prefix.Length == 0 ? value : string.Concat(prefix, value);
        }

        var span = value.AsSpan();
        var half = Transcript.ClipChars / 2;

        // Fast path: when the string contains no UTF-16 surrogates (SIMD-scanned), UTF-16 length equals rune count
        // and we can slice head/tail directly in a single string allocation without StringBuilder or rune iteration.
        if (!span.ContainsAnyInRange('\uD800', '\uDFFF'))
        {
            return FormatClipped(prefix, value, headLength: half, tailStartIndex: value.Length - half, omittedRunes: value.Length - Transcript.ClipChars);
        }

        var runeCount = 0;
        foreach (var _ in value.EnumerateRunes())
        {
            runeCount++;
        }

        if (runeCount <= Transcript.ClipChars)
        {
            return prefix.Length == 0 ? value : string.Concat(prefix, value);
        }

        var omitted = runeCount - Transcript.ClipChars;
        var tailStartOrdinal = runeCount - half;
        var headEndIndex = 0;
        var tailStartIndex = value.Length;
        var index = 0;
        var ordinal = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (ordinal == half)
            {
                headEndIndex = index;
            }

            if (ordinal == tailStartOrdinal)
            {
                tailStartIndex = index;
                break;
            }

            index += rune.Utf16SequenceLength;
            ordinal++;
        }

        return FormatClipped(prefix, value, headEndIndex, tailStartIndex, omitted);
    }

    private static string FormatClipped(string prefix, string value, int headLength, int tailStartIndex, int omittedRunes)
    {
        const string MiddlePrefix = "\n[… ";
        const string MiddleSuffix = " characters omitted …]\n";
        Span<char> digits = stackalloc char[16];
        omittedRunes.TryFormat(digits, out var digitCount, provider: System.Globalization.CultureInfo.InvariantCulture);
        var tailLength = value.Length - tailStartIndex;
        var totalLength = prefix.Length + headLength + MiddlePrefix.Length + digitCount + MiddleSuffix.Length + tailLength;
        return string.Create(totalLength, (prefix, value, headLength, tailStartIndex, tailLength, omittedRunes), static (dst, state) =>
        {
            var pos = 0;
            if (state.prefix.Length > 0)
            {
                state.prefix.AsSpan().CopyTo(dst);
                pos += state.prefix.Length;
            }

            state.value.AsSpan(0, state.headLength).CopyTo(dst[pos..]);
            pos += state.headLength;
            MiddlePrefix.AsSpan().CopyTo(dst[pos..]);
            pos += MiddlePrefix.Length;
            state.omittedRunes.TryFormat(dst[pos..], out var written, provider: System.Globalization.CultureInfo.InvariantCulture);
            pos += written;
            MiddleSuffix.AsSpan().CopyTo(dst[pos..]);
            pos += MiddleSuffix.Length;
            state.value.AsSpan(state.tailStartIndex, state.tailLength).CopyTo(dst[pos..]);
        });
    }
}
