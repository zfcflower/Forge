using System.Collections.Frozen;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// The evidence pins of one turn, collected by the harness while the turn runs (forge-core "Turn Ledger"): the paths the
/// turn's tools read, the paths they changed, and the spec ids it read or asked for. The two file sets stay apart because a
/// later turn re-checks what changed, not what was merely opened. The model never sees or writes any of
/// it - the seq range lives on the completion record instead - which is also why no line numbers appear here: a seq
/// points at a stored message forever, a line number drifts with the next edit.
/// <para>Nothing here reads a file: the paths come out of the calls' own arguments, and a spec id comes either from
/// <c>spec_get</c>'s <c>id</c> argument (or, for a lookup by path, its JSON result) or out of the <c>read</c> result text
/// already in memory - the collection is pure in-memory work on the loop thread, so it opens nothing, blocks nothing and cancels nothing.</para>
/// </summary>
internal sealed class TurnLedgerEvidence
{
    /// <summary>How many file paths one row stores; the paths beyond it are simply not pinned.</summary>
    public const int MaxFiles = 50;

    /// <summary>
    /// The file tools that change a file and the argument naming it. <c>copy</c> and <c>move</c> name their target (a <c>move</c>'s source counts too).
    /// <c>read</c> is not listed here: it names its file through <c>path</c> or the <c>paths</c> array, both read below, and
    /// it belongs in the read set rather than this one.
    /// </summary>
    private static readonly FrozenDictionary<string, string> PathArguments =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["edit"] = "path",
            ["write"] = "path",
            ["delete"] = "path",
            ["copy"] = "to",
            ["move"] = "to",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly SortedSet<string> readFiles = new(StringComparer.Ordinal);
    private readonly SortedSet<string> changedFiles = new(StringComparer.Ordinal);
    private readonly SortedSet<string> specs = new(StringComparer.Ordinal);
    private int failedCalls;

    public IReadOnlyList<string> ReadFiles => readFiles.Count == 0 ? [] : [.. readFiles.Where(path => !changedFiles.Contains(path))];

    /// <summary>The paths the turn changed: a path both read and written is reported here only - the change is the fact worth
    /// keeping, and one path in both lists would read as two different files.</summary>
    public IReadOnlyList<string> ChangedFiles => changedFiles.Count == 0 ? [] : [.. changedFiles];

    public IReadOnlyList<string> Specs => specs.Count == 0 ? [] : [.. specs];

    /// <summary>Tool calls (including <c>run_code</c> inner calls) that returned an error or a failed <c>shell</c> exit.</summary>
    public int FailedCalls => failedCalls;

    /// <summary>
    /// Reads one batch of the turn's tool calls together with the results that batch produced, aligned by call index: the
    /// paths come out of the calls' arguments (a <c>read</c> names one file through <c>path</c> or several through the
    /// <c>paths</c> array), and a spec id comes out of a single-file <c>read</c> result whose text begins with a frontmatter
    /// block carrying <c>id</c>. A multi-file <c>read</c> result is not frontmatter-scanned: its text interleaves several
    /// files' headers, so nothing in it can be attributed to one spec.
    /// </summary>
    public void Collect(ToolCallBlock[] calls, ContentBlock[] results)
    {
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(results);
        for (var index = 0; index < calls.Length; index++)
        {
            var call = calls[index];
            if (call.Source == ToolCallSource.ProviderOwned)
            {
                // An ACP agent's call is evidence by its source, not by a Forge tool name: its failures count, and the files it
                // changed arrive through the working-tree snapshot (AddChangedFiles), never through arguments Forge cannot read.
                if (index < results.Length && results[index] is ToolResultBlock owned && owned.IsError)
                {
                    failedCalls++;
                }

                continue;
            }

            if (index < results.Length
                && results[index] is ToolResultBlock toolResult
                && (toolResult.IsError
                    || (string.Equals(call.Name, "shell", StringComparison.Ordinal)
                        && TurnResultElision.IsFailedShellOutput(toolResult.Text))))
            {
                failedCalls++;
            }

            if (string.Equals(call.Name, "spec_get", StringComparison.Ordinal))
            {
                // A lookup by path names no id; the spec it answered with is the top-level id of its JSON result.
                var asked = StringArguments(call.ArgumentsJson, "id");
                AddSpecs(asked.Count > 0 || index >= results.Length || results[index] is not ToolResultBlock { IsError: false } answer
                    ? asked
                    : StringArguments(answer.Content, "id"));
                continue;
            }

            if (string.Equals(call.Name, "read", StringComparison.Ordinal))
            {
                var single = StringArguments(call.ArgumentsJson, "path");
                AddFiles(readFiles, single);

                // The result's own text is the file's text: a complete frontmatter block at its head carries the spec id.
                // An error result says why the file could not be read, so it is never scanned either.
                if (single.Count == 1
                    && index < results.Length
                    && results[index] is ToolResultBlock { IsError: false } result)
                {
                    AddSpecs(SpecIdOfReadResult(result.Content));
                }

                continue;
            }

            if (!PathArguments.ContainsKey(call.Name))
            {
                continue;
            }

            AddFiles(changedFiles, WrittenPaths(call.Name, call.ArgumentsJson));
        }
    }

    /// <summary>
    /// The paths one file-tool call writes: <c>edit</c>/<c>write</c>/<c>delete</c> name one path (several for a delete
    /// array), <c>copy</c> and <c>move</c> name their target and a move names the path it leaves too. Any other tool names
    /// none here - a command's files come from the working-tree difference around it, a script's from its inner calls.
    /// </summary>
    internal static List<string> WrittenPaths(string toolName, string argumentsJson)
    {
        var paths = new List<string>();
        if (!PathArguments.TryGetValue(toolName, out var argument))
        {
            return paths;
        }

        paths.AddRange(StringArguments(argumentsJson, argument));
        if (string.Equals(toolName, "move", StringComparison.Ordinal))
        {
            paths.AddRange(StringArguments(argumentsJson, "from"));
        }

        return paths;
    }

    /// <summary>
    /// Pins files a command changed on disk (the working-tree difference around a <c>shell</c> call or a script that ran one),
    /// written the way the file tools' paths are: workspace-relative, one separator, no leading <c>./</c>.
    /// </summary>
    public void AddChangedFiles(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        AddFiles(changedFiles, NormalizeChangedPaths(paths));
    }

    /// <summary>The paths a command changed, written the way the file tools' paths are: trimmed, '/' separators, no leading './'.</summary>
    internal static List<string> NormalizeChangedPaths(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var normalized = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            if (path.Trim() is { Length: > 0 } trimmed)
            {
                var slashed = trimmed.Replace('\\', '/');
                normalized.Add(slashed.StartsWith("./", StringComparison.Ordinal) ? slashed[2..] : slashed);
            }
        }

        return normalized;
    }

    /// <summary>How many other user messages and Q&amp;A summaries one turn keeps a preview of, and how long each preview is.</summary>
    public const int MaxMessages = 20;

    private const int PreviewChars = 80;
    private const int AskUserPreviewChars = 500;

    /// <summary>
    /// The user messages a turn held besides the one that opened it (deliveries, interjections, steering) plus compact
    /// summaries of non-skipped/non-dismissed <c>ask_user</c> answers in chronological <c>seq</c> order. Each is cut to a
    /// one-line preview — the whole message stays in the store, and a cut preview is data in a receipt, not prose the model
    /// wrote. Read off the instance's memory, so it costs no query.
    /// </summary>
    public static IReadOnlyList<TurnMessage> UserMessages(IReadOnlyList<AgentMessage> held, long fromSeq, long openingSeq)
    {
        ArgumentNullException.ThrowIfNull(held);
        List<TurnMessage>? found = null;
        for (var index = 0; index < held.Count; index++)
        {
            var entry = held[index];
            if (entry.Seq <= 0 || entry.Seq < fromSeq)
            {
                continue;
            }

            if (entry.Message.Role == MessageRole.User)
            {
                if (entry.Seq == openingSeq)
                {
                    continue;
                }

                if (Preview(entry.Message) is { Length: > 0 } preview)
                {
                    (found ??= []).Add(new TurnMessage(entry.Seq, preview));
                    if (found.Count == MaxMessages)
                    {
                        break;
                    }
                }

                continue;
            }

            if (entry.Message.Role == MessageRole.Tool
                && index > 0
                && held[index - 1].Message.Role == MessageRole.Assistant
                && HasAskUserCall(held[index - 1].Message))
            {
                var calls = held[index - 1].Message;
                foreach (var block in entry.Message.Content)
                {
                    if (block is not ToolResultBlock { IsError: false } result
                        || !TryFindAskUserCall(calls, result.CallId, out var askCall))
                    {
                        continue;
                    }

                    if (SummarizeAskUser(AskUserPayloadText(result), askCall!.ArgumentsJson) is { Length: > 0 } summary)
                    {
                        (found ??= []).Add(new TurnMessage(entry.Seq, summary));
                        if (found.Count == MaxMessages)
                        {
                            return found;
                        }
                    }
                }
            }
        }

        return found ?? [];
    }

    private static bool HasAskUserCall(ChatMessage assistantMessage)
    {
        foreach (var block in assistantMessage.Content)
        {
            if (block is ToolCallBlock call && string.Equals(call.Name, AskUserTool.Name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string AskUserPayloadText(ToolResultBlock result)
    {
        string? first = null;
        System.Text.StringBuilder? joined = null;
        foreach (var block in result.Blocks)
        {
            if (block is not TextBlock { Text: var raw }
                || raw.AsSpan().TrimStart().StartsWith(HarnessMarkers.ReminderStart, StringComparison.Ordinal))
            {
                continue;
            }

            if (first is null)
            {
                first = raw;
            }
            else
            {
                joined ??= new System.Text.StringBuilder(first.Length + raw.Length + 1).Append(first);
                joined.Append('\n').Append(raw);
            }
        }

        return joined?.ToString() ?? first ?? string.Empty;
    }

    private static bool TryFindAskUserCall(ChatMessage assistantMessage, string callId, out ToolCallBlock? askCall)
    {
        foreach (var block in assistantMessage.Content)
        {
            if (block is ToolCallBlock call
                && string.Equals(call.Id, callId, StringComparison.Ordinal)
                && string.Equals(call.Name, AskUserTool.Name, StringComparison.Ordinal))
            {
                askCall = call;
                return true;
            }
        }

        askCall = null;
        return false;
    }

    /// <summary>
    /// Formats an <c>ask_user</c> tool result into a single-line preview capped at <see cref="AskUserPreviewChars"/>,
    /// pairing each matched question prompt and chosen option descriptions from <paramref name="argumentsJson"/> when available.
    /// </summary>
    private static string? SummarizeAskUser(string raw, string? argumentsJson)
    {
        var trimmed = raw.AsSpan().Trim();
        if (trimmed.Length == 0
            || trimmed.SequenceEqual("cancelled")
            || trimmed.SequenceEqual(AskUserTool.DeclinedText))
        {
            return null;
        }

        var marker = AskUserTool.DiscussionInstruction.AsSpan().TrimStart();
        var markerAt = trimmed.IndexOf(marker, StringComparison.Ordinal);
        if (markerAt >= 0)
        {
            trimmed = trimmed[..markerAt].TrimEnd();
            if (trimmed.Length == 0)
            {
                return null;
            }
        }

        var questionsByHeader = ParseAskUserQuestions(argumentsJson);
        var text = new System.Text.StringBuilder(Math.Min(AskUserPreviewChars + 1, 10 + trimmed.Length));
        text.Append("ask_user:");
        var firstSegment = true;
        var pos = 0;
        while (pos < trimmed.Length)
        {
            var nl = trimmed[pos..].IndexOf('\n');
            var line = (nl < 0 ? trimmed[pos..] : trimmed[pos..(pos + nl)]).Trim();
            pos = nl < 0 ? trimmed.Length : pos + nl + 1;
            if (line.Length == 0)
            {
                continue;
            }

            if (!AppendToken(text, firstSegment ? " " : "; ", AskUserPreviewChars))
            {
                return CapWithEllipsis(text);
            }

            firstSegment = false;
            if (!AppendAskUserLine(text, line, questionsByHeader, AskUserPreviewChars))
            {
                return CapWithEllipsis(text);
            }
        }

        return firstSegment ? null : text.ToString();
    }

    private static Dictionary<string, UserQuestion>? ParseAskUserQuestions(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson) || AskUserTool.Parse(argumentsJson, out var questions) is not null)
        {
            return null;
        }

        var byHeader = new Dictionary<string, UserQuestion>(questions.Count, StringComparer.Ordinal);
        foreach (var question in questions)
        {
            byHeader.TryAdd(question.Header, question);
        }

        return byHeader;
    }

    private static bool AppendAskUserLine(
        System.Text.StringBuilder text,
        ReadOnlySpan<char> line,
        Dictionary<string, UserQuestion>? questionsByHeader,
        int maxChars)
    {
        var pendingSpace = false;
        if (questionsByHeader is null || line.StartsWith("note ", StringComparison.Ordinal))
        {
            return AppendNormalized(text, line, maxChars, ref pendingSpace);
        }

        UserQuestion? question = null;
        var colon = -1;
        foreach (var candidate in questionsByHeader)
        {
            var header = candidate.Key;
            if (line.Length >= header.Length + 2
                && line.StartsWith(header.AsSpan(), StringComparison.Ordinal)
                && line.Slice(header.Length, 2).SequenceEqual(": ")
                && header.Length > colon)
            {
                question = candidate.Value;
                colon = header.Length;
            }
        }

        if (question is null)
        {
            colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0 || !questionsByHeader.TryGetValue(line[..colon].ToString(), out question))
            {
                return AppendNormalized(text, line, maxChars, ref pendingSpace);
            }
        }

        if (!AppendNormalized(text, question.Header.AsSpan(), maxChars, ref pendingSpace))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(question.Prompt)
            && !string.Equals(question.Prompt, question.Header, StringComparison.Ordinal))
        {
            if (!AppendToken(text, " (", maxChars))
            {
                return false;
            }

            pendingSpace = false;
            if (!AppendNormalized(text, question.Prompt.AsSpan(), maxChars, ref pendingSpace)
                || !AppendToken(text, ")", maxChars))
            {
                return false;
            }
        }

        if (!AppendToken(text, ": ", maxChars))
        {
            return false;
        }

        var answer = line[(colon + 2)..];
        return AppendEnrichedAnswer(text, answer, question.Options, maxChars);
    }

    private static bool AppendEnrichedAnswer(
        System.Text.StringBuilder text,
        ReadOnlySpan<char> answer,
        IReadOnlyList<UserQuestionOption> options,
        int maxChars)
    {
        var pendingSpace = false;
        if (answer.SequenceEqual("(skipped)")
            || answer.SequenceEqual("(no answer)")
            || answer.StartsWith("(discussion requested", StringComparison.Ordinal)
            || answer.StartsWith("other: ", StringComparison.Ordinal))
        {
            return AppendNormalized(text, answer, maxChars, ref pendingSpace);
        }

        var otherAt = answer.IndexOf("; other: ", StringComparison.Ordinal);
        var selected = otherAt >= 0 ? answer[..otherAt] : answer;
        var otherTail = otherAt >= 0 ? answer[otherAt..] : ReadOnlySpan<char>.Empty;

        if (TryFindOptionDescription(selected, options, out var wholeDescription))
        {
            if (!AppendOptionWithDescription(text, selected, wholeDescription, maxChars))
            {
                return false;
            }
        }
        else
        {
            var remaining = selected;
            var firstPick = true;
            while (!remaining.IsEmpty)
            {
                ReadOnlySpan<char> pick = default;
                string? pickDescription = null;
                var matchedLen = -1;
                foreach (var option in options)
                {
                    if (option.Label.Length > matchedLen
                        && remaining.StartsWith(option.Label.AsSpan(), StringComparison.Ordinal)
                        && (remaining.Length == option.Label.Length
                            || (remaining.Length >= option.Label.Length + 2
                                && remaining.Slice(option.Label.Length, 2).SequenceEqual(", "))))
                    {
                        matchedLen = option.Label.Length;
                        pick = remaining[..matchedLen];
                        pickDescription = option.Description;
                    }
                }

                if (matchedLen >= 0)
                {
                    remaining = remaining.Length == matchedLen
                        ? ReadOnlySpan<char>.Empty
                        : remaining[(matchedLen + 2)..];
                }
                else
                {
                    var sep = remaining.IndexOf(", ", StringComparison.Ordinal);
                    pick = sep < 0 ? remaining : remaining[..sep];
                    remaining = sep < 0 ? ReadOnlySpan<char>.Empty : remaining[(sep + 2)..];
                    TryFindOptionDescription(pick, options, out pickDescription);
                }

                if (!firstPick && !AppendToken(text, ", ", maxChars))
                {
                    return false;
                }

                firstPick = false;
                if (!AppendOptionWithDescription(text, pick, pickDescription, maxChars))
                {
                    return false;
                }
            }
        }

        if (!otherTail.IsEmpty)
        {
            pendingSpace = false;
            return AppendNormalized(text, otherTail, maxChars, ref pendingSpace);
        }

        return true;
    }

    private static bool AppendOptionWithDescription(
        System.Text.StringBuilder text,
        ReadOnlySpan<char> label,
        string? description,
        int maxChars)
    {
        var pendingSpace = false;
        if (!AppendNormalized(text, label, maxChars, ref pendingSpace))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            if (!AppendToken(text, " (", maxChars))
            {
                return false;
            }

            pendingSpace = false;
            if (!AppendNormalized(text, description.AsSpan(), maxChars, ref pendingSpace)
                || !AppendToken(text, ")", maxChars))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryFindOptionDescription(
        ReadOnlySpan<char> label,
        IReadOnlyList<UserQuestionOption> options,
        out string? description)
    {
        foreach (var option in options)
        {
            if (label.Equals(option.Label.AsSpan(), StringComparison.Ordinal))
            {
                description = option.Description;
                return true;
            }
        }

        description = null;
        return false;
    }

    /// <summary>
    /// The first <see cref="PreviewChars"/> characters of a message's text on one line, never splitting a surrogate pair.
    /// Session-reply receipts and other <c>&lt;system-reminder&gt;</c> wrappers are condensed so the 80-character preview shows
    /// the sender/status and actual reply text instead of spending the budget on boilerplate tags and <c>read_session</c> pointers.
    /// </summary>
    private static string Preview(ChatMessage message)
    {
        var text = new System.Text.StringBuilder(PreviewChars + 1);
        var pendingSpace = false;
        var handledFirst = false;

        foreach (var block in message.Content)
        {
            if (block is not TextBlock { Text: var raw })
            {
                continue;
            }

            if (!handledFirst)
            {
                handledFirst = true;
                var span = raw.AsSpan().TrimStart();
                if (span.StartsWith(SessionReplies.Marker, StringComparison.Ordinal))
                {
                    if (!AppendReceiptPreview(text, span, ref pendingSpace))
                    {
                        return CapWithEllipsis(text);
                    }

                    pendingSpace = text.Length > 0;
                    continue;
                }

                if (span.StartsWith(HarnessMarkers.ReminderStart, StringComparison.Ordinal)
                    && span.IndexOf(HarnessMarkers.ReminderEnd, StringComparison.Ordinal) is >= 0 and var endAt)
                {
                    var afterEnd = span[(endAt + HarnessMarkers.ReminderEnd.Length)..].TrimStart();
                    if (!afterEnd.IsEmpty)
                    {
                        if (!AppendNormalized(text, afterEnd, PreviewChars, ref pendingSpace))
                        {
                            return CapWithEllipsis(text);
                        }

                        pendingSpace = text.Length > 0;
                        continue;
                    }

                    var inner = span[HarnessMarkers.ReminderStart.Length..endAt];
                    if (!AppendNormalized(text, inner, PreviewChars, ref pendingSpace))
                    {
                        return CapWithEllipsis(text);
                    }

                    pendingSpace = text.Length > 0;
                    continue;
                }
            }

            if (!AppendNormalized(text, raw.AsSpan(), PreviewChars, ref pendingSpace))
            {
                return CapWithEllipsis(text);
            }

            pendingSpace = text.Length > 0;
        }

        return text.ToString();
    }

    private static bool AppendReceiptPreview(System.Text.StringBuilder text, ReadOnlySpan<char> span, ref bool pendingSpace)
    {
        var endAt = span.IndexOf(HarnessMarkers.ReminderEnd, StringComparison.Ordinal);
        if (endAt < 0)
        {
            return AppendNormalized(text, span[SessionReplies.Marker.Length..], PreviewChars, ref pendingSpace);
        }

        var header = span[SessionReplies.Marker.Length..endAt].Trim();
        if (header.StartsWith('·'))
        {
            header = header[1..].TrimStart();
        }

        var tailAt = EarliestIndex(
            header.IndexOf(SessionReplies.TaskMark, StringComparison.Ordinal),
            header.IndexOf(SessionReplies.AboutMark, StringComparison.Ordinal),
            header.IndexOf(SessionReplies.ReusableMark, StringComparison.Ordinal));
        if (tailAt >= 0)
        {
            header = header[..tailAt].TrimEnd();
        }

        if (!header.IsEmpty && !AppendNormalized(text, header, PreviewChars, ref pendingSpace))
        {
            return false;
        }

        var body = span[(endAt + HarnessMarkers.ReminderEnd.Length)..].TrimStart();
        const string ReportPrefix = "报告:";
        if (body.StartsWith(ReportPrefix, StringComparison.Ordinal))
        {
            body = body[ReportPrefix.Length..].TrimStart();
        }

        if (!body.IsEmpty)
        {
            if (text.Length > 0 && !AppendToken(text, ": ", PreviewChars))
            {
                return false;
            }

            pendingSpace = false;
            if (!AppendNormalized(text, body, PreviewChars, ref pendingSpace))
            {
                return false;
            }
        }

        return true;
    }

    private static int EarliestIndex(int first, int second, int third)
    {
        var best = first >= 0 ? first : int.MaxValue;
        if (second >= 0 && second < best)
        {
            best = second;
        }

        if (third >= 0 && third < best)
        {
            best = third;
        }

        return best == int.MaxValue ? -1 : best;
    }

    private static bool AppendNormalized(System.Text.StringBuilder text, ReadOnlySpan<char> raw, int maxChars, ref bool pendingSpace)
    {
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = text.Length > 0;
                continue;
            }

            if (text.Length >= maxChars)
            {
                return false;
            }

            if (pendingSpace)
            {
                text.Append(' ');
                pendingSpace = false;
            }

            text.Append(ch);
        }

        return true;
    }

    private static bool AppendToken(System.Text.StringBuilder text, string token, int maxChars)
    {
        foreach (var ch in token)
        {
            if (text.Length >= maxChars)
            {
                return false;
            }

            text.Append(ch);
        }

        return true;
    }

    private static string CapWithEllipsis(System.Text.StringBuilder text)
    {
        if (text.Length > 0 && char.IsHighSurrogate(text[^1]))
        {
            text.Length--;
        }

        return text.Append('…').ToString();
    }

    private static void AddFiles(SortedSet<string> into, List<string> paths)
    {
        foreach (var path in paths)
        {
            // The cap keeps the column bounded; which paths fall off is unrecorded, the same way a read list's cap does.
            if (into.Count < MaxFiles)
            {
                into.Add(path);
            }
        }
    }

    private void AddSpecs(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            specs.Add(id);
        }
    }

    /// <summary>How much of a read result is ever looked at for frontmatter: the block of any real spec file fits in this head.</summary>
    private const int MaxResultScanChars = 8192;

    /// <summary>
    /// The spec id of a single-file <c>read</c> result, when the result's own text carries a complete frontmatter block.
    /// The production <c>read</c> answer is the file's raw text: an opening <c>---</c>, the key lines, a closing <c>---</c>
    /// before any blank-separated body. A block that closes without an <c>id</c>, never closes, or is cut by the scan bound
    /// pins nothing, and a result whose first line is not the opening <c>---</c> is left without a copy of any of it. Bounded
    /// in-memory work only: the file's head is already in the result, no file is ever opened.
    /// </summary>
    private static IReadOnlyList<string> SpecIdOfReadResult(string content)
    {
        var text = content.AsSpan();
        if (text.Length > MaxResultScanChars)
        {
            text = text[..MaxResultScanChars];
        }

        var position = 0;
        if (!TryReadLine(text, ref position, out var opening) || !opening.Trim().SequenceEqual("---"))
        {
            return [];
        }

        string? id = null;
        while (TryReadLine(text, ref position, out var line))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                // A blank line before the block closed: the body has begun, and a block without its closing --- is not
                // a frontmatter block the result can pin anything by.
                return [];
            }

            if (trimmed[0] == '#')
            {
                continue;
            }

            if (trimmed.SequenceEqual("---"))
            {
                return id is { Length: > 0 } value ? [value] : [];
            }

            if (id is null)
            {
                var colon = trimmed.IndexOf(':');
                if (colon > 0
                    && trimmed[..colon].Trim().SequenceEqual("id")
                    && trimmed[(colon + 1)..].Trim() is { Length: > 0 } value)
                {
                    id = value.ToString();
                }
            }
        }

        // The block never closed inside what was scanned (or the line shapes stopped matching): nothing is pinned.
        return [];
    }

    private static bool TryReadLine(ReadOnlySpan<char> text, ref int position, out ReadOnlySpan<char> line)
    {
        if (position >= text.Length)
        {
            line = default;
            return false;
        }

        var end = text[position..].IndexOf('\n');
        if (end < 0)
        {
            line = text[position..];
            position = text.Length;
        }
        else
        {
            line = text[position..(position + end)];
            position += end + 1;
        }

        return true;
    }

    /// <summary>The files one <c>read</c> names: its <c>path</c> and the entries of its <c>paths</c> array.</summary>
    internal static List<string> ReadPaths(string argumentsJson) => StringArguments(argumentsJson, "path");

    /// <summary>One string argument of a call: a single string, or the strings of an array (delete and copy take arrays).</summary>
    private static List<string> StringArguments(string argumentsJson, string name)
    {
        var values = new List<string>();
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return values;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(name, out var value))
            {
                return values;
            }

            var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value];
            foreach (var item in items)
            {
                // Trimmed, with one separator and no leading "./": `src\a.cs` and `./src/a.cs` are one file, not two.
                if (item.ValueKind == JsonValueKind.String && item.GetString()?.Trim() is { Length: > 0 } trimmed)
                {
                    var normalized = trimmed.Replace('\\', '/');
                    values.Add(normalized.StartsWith("./", StringComparison.Ordinal) ? normalized[2..] : normalized);
                }
            }
        }
        catch (JsonException)
        {
        }

        return values;
    }
}
