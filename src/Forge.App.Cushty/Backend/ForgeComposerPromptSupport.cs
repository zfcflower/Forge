using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Prompts.Templates;

namespace Forge.App.Cushty.Backend;

internal enum ForgeComposerTokenKind
{
    None,
    Slash,
    Mention,
}

internal readonly record struct ForgeComposerToken(ForgeComposerTokenKind Kind, int Start, string Query)
{
    public static ForgeComposerToken None => new(ForgeComposerTokenKind.None, -1, string.Empty);

    public int Length => Query.Length + 1;
}

internal enum ForgePickedMentionKind
{
    Session,
    File,
    Skill,
    Agent,
}

internal sealed record ForgePickedMention(
    ForgePickedMentionKind Kind,
    int Start,
    int End,
    string Token,
    string Id,
    string Name,
    int LineStart = 0,
    int LineEnd = 0,
    string? Path = null,
    ContentBlock? Materialized = null)
{
    public PromptMention ToPromptMention() => new(Start, End, Token);
}

internal readonly record struct ForgeComposerAcceptResult(string Text, int SelectionStart, int SelectionEnd);

/// <summary>
/// Pure composer suggestion and mention helpers ported from <c>Forge.App.Services.ComposerSuggestions</c> and
/// <c>Forge.App.ViewModels.ComposerMentions</c>.
/// </summary>
internal static class ForgeComposerMentionsAndTokens
{
    public const string DirectoryMime = "application/x-directory";
    public const long MaxMentionFileBytes = 20L * 1024 * 1024;
    public const int MaxFileResults = 50;

    public static ForgeComposerToken FindToken(string? text, int caret)
    {
        if (string.IsNullOrEmpty(text) || caret <= 0 || caret > text.Length)
        {
            return ForgeComposerToken.None;
        }

        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            start--;
        }

        if (start == caret)
        {
            return ForgeComposerToken.None;
        }

        var trigger = text[start];
        if (trigger is not ('/' or '@'))
        {
            return ForgeComposerToken.None;
        }

        var query = text.AsSpan(start + 1, caret - start - 1);
        if (query.Contains(trigger))
        {
            return ForgeComposerToken.None;
        }

        return new ForgeComposerToken(
            trigger == '/' ? ForgeComposerTokenKind.Slash : ForgeComposerTokenKind.Mention,
            start,
            query.Length == 0 ? string.Empty : query.ToString());
    }

    public static (string Text, int Caret) ApplyToken(string text, ForgeComposerToken token, string value)
    {
        if (token.Kind == ForgeComposerTokenKind.None || token.Start < 0 || token.Start + token.Length > text.Length)
        {
            return (text, text.Length);
        }

        var trigger = token.Kind == ForgeComposerTokenKind.Slash ? "/" : "@";
        var after = text[(token.Start + token.Length)..];
        if (after.Length > 0 && char.IsWhiteSpace(after[0]))
        {
            after = after[1..];
        }

        var inserted = trigger + value + " ";
        return (text[..token.Start] + inserted + after, token.Start + inserted.Length);
    }

    public static bool TryReadCommand(string? text, out string name, out string arguments)
    {
        name = string.Empty;
        arguments = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length < 2 || trimmed[0] != '/')
        {
            return false;
        }

        var end = 1;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]))
        {
            end++;
        }

        if (end == 1)
        {
            return false;
        }

        name = trimmed[1..end].ToString();
        arguments = end < trimmed.Length ? trimmed[end..].Trim().ToString() : string.Empty;
        return true;
    }

    public static (string Path, int LineStart, int LineEnd) ParseFileQuery(string query)
    {
        var hash = query.LastIndexOf('#');
        if (hash <= 0)
        {
            return (query, 0, 0);
        }

        var suffix = query.AsSpan(hash + 1);
        var digits = 0;
        while (digits < suffix.Length && char.IsAsciiDigit(suffix[digits]))
        {
            digits++;
        }

        if (digits == 0 || !int.TryParse(suffix[..digits], out var start))
        {
            return (query, 0, 0);
        }

        if (digits == suffix.Length)
        {
            return (query[..hash], start, start);
        }

        if (suffix[digits] != '-')
        {
            return (query, 0, 0);
        }

        var rest = suffix[(digits + 1)..];
        foreach (var c in rest)
        {
            if (!char.IsAsciiDigit(c))
            {
                return (query, 0, 0);
            }
        }

        if (rest.IsEmpty)
        {
            return (query[..hash], start, 0);
        }

        return int.TryParse(rest, out var end) && end >= start
            ? (query[..hash], start, end)
            : (query[..hash], start, 0);
    }

    public static string FormatFileValue(string path, int lineStart, int lineEnd)
    {
        if (lineStart <= 0)
        {
            return path;
        }

        if (lineEnd == 0)
        {
            return path + "#" + lineStart + "-";
        }

        return lineEnd > lineStart ? path + "#" + lineStart + "-" + lineEnd : path + "#" + lineStart;
    }

    public static string SliceLines(string text, int lineStart, int lineEnd)
    {
        if (lineStart <= 0)
        {
            return text;
        }

        var lines = text.Split('\n');
        var lastLine = lineEnd <= 0 ? lines.Length : lineEnd;
        var first = lineStart - 1;
        var last = Math.Min(lastLine - 1, lines.Length - 1);
        if (first > last || first >= lines.Length)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        for (var i = first; i <= last; i++)
        {
            if (i > first)
            {
                builder.Append('\n');
            }

            builder.Append(lines[i].TrimEnd('\r'));
        }

        return builder.ToString();
    }

    public static string BuildSkillText(string name, string body, string skillFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillFilePath);
        const int MaxSkillFiles = 10;
        var fullPath = Path.GetFullPath(skillFilePath);
        var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        var files = new List<string>();
        if (directory.Length > 0
            && string.Equals(Path.GetFileName(fullPath), "SKILL.md", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(directory))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                {
                    if (!string.Equals(Path.GetFileName(file), "SKILL.md", StringComparison.OrdinalIgnoreCase))
                    {
                        files.Add(Path.GetFullPath(file));
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Forge.Logging.ForgeLog.Warn("composer", $"skill files for '{name}' could not be listed: {exception.Message}", exception);
            }
        }

        files.Sort(StringComparer.Ordinal);
        var builder = new StringBuilder(body.Length + 512);
        builder.Append("<skill_content name=\"").Append(EscapeSkillAttribute(name)).Append("\">\n");
        builder.Append("# Skill: ").Append(name).Append("\n\n");
        builder.Append(body.Trim()).Append("\n\n");
        builder.Append("Base directory for this skill: ").Append(directory).Append('\n');
        builder.Append("Relative paths in this skill (e.g., scripts/, reference/) are relative to this base directory.\n");
        builder.Append("Note: file list is sampled.\n\n");
        builder.Append("<skill_files>\n");
        for (var index = 0; index < files.Count && index < MaxSkillFiles; index++)
        {
            builder.Append("<file>").Append(files[index]).Append("</file>\n");
        }

        return builder.Append("</skill_files>\n</skill_content>").ToString();
    }

    private static string EscapeSkillAttribute(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    public static bool IsValid(PickedMentionLike mention, string text) =>
        mention.Start >= 0 && mention.End <= text.Length && mention.End - mention.Start == mention.Token.Length &&
        string.Equals(text[mention.Start..mention.End], mention.Token, StringComparison.Ordinal) &&
        IsBoundaryBefore(mention.Start == 0 ? null : text[mention.Start - 1]) &&
        IsBoundaryAfter(mention.End == text.Length ? null : text[mention.End]);

    internal readonly record struct PickedMentionLike(int Start, int End, string Token);

    public static void Reconcile(List<ForgePickedMention> picked, string oldText, string newText)
    {
        if (picked.Count == 0 || string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return;
        }

        var prefix = 0;
        var limit = Math.Min(oldText.Length, newText.Length);
        while (prefix < limit && oldText[prefix] == newText[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < limit - prefix && oldText[oldText.Length - 1 - suffix] == newText[newText.Length - 1 - suffix])
        {
            suffix++;
        }

        var oldEditEnd = oldText.Length - suffix;
        var delta = newText.Length - oldText.Length;
        for (var index = picked.Count - 1; index >= 0; index--)
        {
            var mention = picked[index];
            if (oldEditEnd <= mention.Start)
            {
                mention = mention with { Start = mention.Start + delta, End = mention.End + delta };
                mention = mention with { Materialized = RemapMaterialized(mention.Materialized, mention) };
            }
            else if (prefix < mention.End)
            {
                picked.RemoveAt(index);
                continue;
            }

            if (!IsValid(new PickedMentionLike(mention.Start, mention.End, mention.Token), newText))
            {
                picked.RemoveAt(index);
                continue;
            }

            picked[index] = mention with { Materialized = RemapMaterialized(mention.Materialized, mention) };
        }
    }

    private static int OccurrencesBefore(string text, string token, int before)
    {
        var count = 0;
        var from = 0;
        var limit = Math.Min(before, text.Length);
        while (from <= text.Length - token.Length)
        {
            var found = FindBounded(text, token, from);
            if (found < 0 || found >= limit)
            {
                break;
            }

            count++;
            from = found + token.Length;
        }

        return count;
    }

    private static int FindOccurrence(string text, string token, int occurrence)
    {
        var from = 0;
        var seen = 0;
        while (from <= text.Length - token.Length)
        {
            var found = FindBounded(text, token, from);
            if (found < 0)
            {
                return -1;
            }

            if (seen == occurrence)
            {
                return found;
            }

            seen++;
            from = found + 1;
        }

        return -1;
    }

    private static int FindBounded(string text, string token, int from)
    {
        var at = from;
        while (at <= text.Length - token.Length)
        {
            var found = text.IndexOf(token, at, StringComparison.Ordinal);
            if (found < 0)
            {
                return -1;
            }

            var end = found + token.Length;
            if (IsBoundaryBefore(found == 0 ? null : text[found - 1])
                && IsBoundaryAfter(end == text.Length ? null : text[end]))
            {
                return found;
            }

            at = found + 1;
        }

        return -1;
    }

    private static bool IsBoundaryBefore(char? after) =>
        after is not { } value || char.IsWhiteSpace(value) || (char.IsPunctuation(value) && value != '@');

    private static bool IsBoundaryAfter(char? before) =>
        before is not { } value || char.IsWhiteSpace(value) || (char.IsPunctuation(value) && value != '@');

    private static ContentBlock? RemapMaterialized(ContentBlock? block, ForgePickedMention mention) => block switch
    {
        FileMentionBlock file => file with { Mention = mention.ToPromptMention() },
        SkillMentionBlock skill => skill with { Mention = mention.ToPromptMention() },
        AgentMentionBlock agent => agent with { Mention = mention.ToPromptMention() },
        _ => block,
    };

    public static IReadOnlyList<ForgePickedMention> RemapToText(IReadOnlyList<ForgePickedMention> mentions, string oldText, string newText)
    {
        if (mentions.Count == 0 || string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return mentions;
        }

        List<ForgePickedMention>? result = null;
        foreach (var mention in mentions)
        {
            var occurrence = OccurrencesBefore(oldText, mention.Token, mention.Start);
            var found = FindOccurrence(newText, mention.Token, occurrence);
            if (found < 0)
            {
                continue;
            }

            var mapped = mention with { Start = found, End = found + mention.Token.Length };
            if (!IsValid(new PickedMentionLike(mapped.Start, mapped.End, mapped.Token), newText))
            {
                continue;
            }

            (result ??= []).Add(mapped);
        }

        return result ?? [];
    }

    public static IReadOnlyList<ForgePickedMention> RestoreFromBlocks(IReadOnlyList<ContentBlock>? blocks, string text, int offset = 0)
    {
        if (blocks is not { Count: > 0 })
        {
            return [];
        }

        List<ForgePickedMention>? result = null;
        foreach (var block in blocks)
        {
            switch (block)
            {
                case FileMentionBlock file when file.Mention is { } m:
                {
                    var value = m.Text.StartsWith('@') ? m.Text[1..] : m.Text;
                    var (path, lineStart, lineEnd) = ParseFileQuery(value);
                    (result ??= []).Add(new ForgePickedMention(
                        ForgePickedMentionKind.File,
                        m.Start + offset,
                        m.End + offset,
                        m.Text,
                        path,
                        file.Name,
                        lineStart,
                        lineEnd,
                        file.SourcePath ?? path,
                        file));
                    break;
                }
                case SkillMentionBlock skill when skill.Mention is { } m:
                    (result ??= []).Add(new ForgePickedMention(
                        ForgePickedMentionKind.Skill,
                        m.Start + offset,
                        m.End + offset,
                        m.Text,
                        skill.Id,
                        skill.Name,
                        Materialized: skill));
                    break;
                case AgentMentionBlock agent when agent.Mention is { } m:
                    (result ??= []).Add(new ForgePickedMention(
                        ForgePickedMentionKind.Agent,
                        m.Start + offset,
                        m.End + offset,
                        m.Text,
                        agent.Name,
                        agent.Name,
                        Materialized: agent));
                    break;
                case SessionMentionBlock session:
                    foreach (var reference in session.Mentions)
                    {
                        if (reference.Mention is { } m)
                        {
                            (result ??= []).Add(new ForgePickedMention(
                                ForgePickedMentionKind.Session,
                                m.Start + offset,
                                m.End + offset,
                                reference.Token,
                                reference.SessionId,
                                reference.Name));
                        }
                    }

                    break;
            }
        }

        if (result is null)
        {
            return [];
        }

        for (var i = result.Count - 1; i >= 0; i--)
        {
            if (!IsValid(new PickedMentionLike(result[i].Start, result[i].End, result[i].Token), text))
            {
                result.RemoveAt(i);
            }
        }

        result.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return result;
    }
}

/// <summary>
/// Resolves built-in + user + project prompt template commands/agents exactly as the old composer did.
/// </summary>
internal static class ForgeComposerTemplates
{
    public static PromptTemplateSet Resolve(string? userDataDirectory, string? workspaceDirectory)
    {
        try
        {
            var registry = PromptTemplateRegistry.Core;
            var store = new PromptTemplateStore(registry, userDataDirectory);
            return store.Resolve(workspaceDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return PromptTemplateSet.BuiltIn();
        }
    }
}

/// <summary>Markdown list continuation, shared with the old <c>ComposerMarkdown.ContinueList</c>.</summary>
internal struct ForgeTopK<T>(int capacity, Comparison<T> compare)
{
    private T[]? items;
    private int count;

    public readonly int Count => count;

    public void Offer(T candidate)
    {
        if (capacity <= 0)
        {
            return;
        }

        if (items is null)
        {
            items = new T[Math.Min(capacity, 64)];
        }

        if (count < capacity)
        {
            if (count == items.Length)
            {
                Array.Resize(ref items, Math.Min(capacity, items.Length * 2));
            }

            items[count] = candidate;
            SiftUp(count++);
            return;
        }

        if (compare(candidate, items[0]) < 0)
        {
            items[0] = candidate;
            SiftDown(0);
        }
    }

    public readonly T[] ToSortedArray()
    {
        if (count == 0 || items is null)
        {
            return [];
        }

        var result = new T[count];
        Array.Copy(items, result, count);
        if (count > 1)
        {
            Array.Sort(result, compare);
        }

        return result;
    }

    private readonly void SiftUp(int index)
    {
        var array = items!;
        var value = array[index];
        while (index > 0)
        {
            var parent = (index - 1) >> 1;
            if (compare(value, array[parent]) <= 0)
            {
                break;
            }

            array[index] = array[parent];
            index = parent;
        }

        array[index] = value;
    }

    private readonly void SiftDown(int index)
    {
        var array = items!;
        var value = array[index];
        while (true)
        {
            var left = (index << 1) + 1;
            if (left >= count)
            {
                break;
            }

            var worst = left;
            var right = left + 1;
            if (right < count && compare(array[right], array[left]) > 0)
            {
                worst = right;
            }

            if (compare(array[worst], value) <= 0)
            {
                break;
            }

            array[index] = array[worst];
            index = worst;
        }

        array[index] = value;
    }
}

internal readonly record struct ForgeComposerListEdit(int Start, int Length, string Replacement)
{
    public int Caret => Start + Replacement.Length;
}

internal static class ForgeComposerMarkdown
{
    public static ForgeComposerListEdit? ContinueList(string? text, int selectionStart, int selectionEnd)
    {
        var value = text ?? string.Empty;
        if (selectionStart < 0 || selectionEnd < selectionStart || selectionEnd > value.Length)
        {
            return null;
        }

        var (lineStart, lineEnd, terminatorLength) = LineAt(value, selectionStart);
        if (selectionEnd > lineEnd)
        {
            return null;
        }

        var markerStart = lineStart;
        while (markerStart < lineEnd && value[markerStart] is ' ' or '\t')
        {
            markerStart++;
        }

        if (markerStart >= lineEnd)
        {
            return null;
        }

        string? nextMarker = null;
        var contentStart = -1;
        var first = value[markerStart];
        if (first is '-' or '*' or '+' && markerStart + 1 < lineEnd && value[markerStart + 1] is ' ' or '\t')
        {
            var gapEnd = markerStart + 1;
            while (gapEnd < lineEnd && value[gapEnd] is ' ' or '\t')
            {
                gapEnd++;
            }

            contentStart = gapEnd;
            nextMarker = value[markerStart..gapEnd];
        }
        else if (char.IsAsciiDigit(first))
        {
            var numberEnd = markerStart;
            while (numberEnd < lineEnd && char.IsAsciiDigit(value[numberEnd]))
            {
                numberEnd++;
            }

            if (numberEnd < lineEnd && value[numberEnd] is '.' or ')'
                && numberEnd + 1 < lineEnd && value[numberEnd + 1] is ' ' or '\t')
            {
                var gapEnd = numberEnd + 1;
                while (gapEnd < lineEnd && value[gapEnd] is ' ' or '\t')
                {
                    gapEnd++;
                }

                contentStart = gapEnd;
                var digits = value[markerStart..numberEnd];
                var next = long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    ? (number + 1).ToString(CultureInfo.InvariantCulture)
                    : digits;
                nextMarker = next + value[numberEnd..gapEnd];
            }
        }

        if (contentStart < 0 || nextMarker is null || selectionStart < contentStart)
        {
            return null;
        }

        if (value.AsSpan(contentStart, lineEnd - contentStart).IsWhiteSpace())
        {
            return new ForgeComposerListEdit(lineStart, lineEnd - lineStart, string.Empty);
        }

        var newline = PreferredNewLine(value, lineEnd, terminatorLength);
        var insertion = newline + value[lineStart..markerStart] + nextMarker;
        return new ForgeComposerListEdit(selectionStart, selectionEnd - selectionStart, insertion);
    }

    private static string PreferredNewLine(string value, int lineEnd, int terminatorLength)
    {
        if (terminatorLength > 0)
        {
            return value.Substring(lineEnd, terminatorLength);
        }

        var cr = value.IndexOf('\r');
        var lf = value.IndexOf('\n');
        if (cr < 0)
        {
            return "\n";
        }

        if (lf < 0 || cr < lf)
        {
            return cr + 1 < value.Length && value[cr + 1] == '\n' ? "\r\n" : "\r";
        }

        return "\n";
    }

    private static (int Start, int End, int TerminatorLength) LineAt(string value, int caret)
    {
        var lineStart = caret;
        while (lineStart > 0 && value[lineStart - 1] is not ('\n' or '\r'))
        {
            lineStart--;
        }

        var lineEnd = caret;
        while (lineEnd < value.Length && value[lineEnd] is not ('\n' or '\r'))
        {
            lineEnd++;
        }

        var terminatorLength = lineEnd >= value.Length
            ? 0
            : value[lineEnd] == '\r' && lineEnd + 1 < value.Length && value[lineEnd + 1] == '\n' ? 2 : 1;
        return (lineStart, lineEnd, terminatorLength);
    }
}
