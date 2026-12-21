using System.Text;
using Forge.Abstractions;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>Which kind of structured mention a picked <c>@</c> token carries.</summary>
internal enum PickedMentionKind
{
    Session,
    File,
    Skill,
    Agent,
}

/// <summary>
/// One picked <c>@</c> token in the composer draft. The range is exact and lives in the draft text; editing the token
/// drops it rather than searching the text for a substring later.
/// </summary>
internal sealed record PickedMention(
    PickedMentionKind Kind,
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

/// <summary>
/// The pure mention-token helpers shared by the composer and the inbox: exact-range reconciliation against draft edits,
/// command-expansion range remapping, file <c>#start-end</c> syntax, and conversion between picked mentions and stored
/// mention blocks.
/// </summary>
internal static class ComposerMentions
{
    public const string DirectoryMime = "application/x-directory";

    /// <summary>The OpenCode attachment ceiling for one mentioned file, directory listing or media item (20 MiB).</summary>
    public const long MaxMentionFileBytes = 20L * 1024 * 1024;

    private const int MaxSkillFiles = 10;

    public static bool IsMentionBlock(ContentBlock block) =>
        block is FileMentionBlock or AgentMentionBlock or SkillMentionBlock or SessionMentionBlock;

    public static IReadOnlyList<ContentBlock> ExtractBlocks(IEnumerable<ContentBlock> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        List<ContentBlock>? blocks = null;
        foreach (var block in content)
        {
            if (IsMentionBlock(block))
            {
                (blocks ??= []).Add(block);
            }
        }

        return blocks ?? [];
    }

    /// <summary>
    /// Splits a file mention query (<c>src/app.cs#20-45</c>) into the path and 1-based inclusive line range. A malformed
    /// suffix stays part of the path so it simply matches nothing.
    /// </summary>
    public static (string Path, int LineStart, int LineEnd) ParseFileQuery(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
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
        if (!AllDigitsOrEmpty(rest))
        {
            return (query, 0, 0);
        }

        if (rest.IsEmpty)
        {
            // `#7-` runs to the end of the file, matching OpenCode's range parser.
            return (query[..hash], start, 0);
        }

        return int.TryParse(rest, out var end) && end >= start
            ? (query[..hash], start, end)
            : (query[..hash], start, 0);

        static bool AllDigitsOrEmpty(ReadOnlySpan<char> value)
        {
            foreach (var c in value)
            {
                if (!char.IsAsciiDigit(c))
                {
                    return false;
                }
            }

            return true;
        }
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

        return lineEnd > lineStart
            ? path + "#" + lineStart + "-" + lineEnd
            : path + "#" + lineStart;
    }

    /// <summary>
    /// Maps each picked mention through a draft edit: edits before a token shift its range and edits after leave it alone;
    /// an edit intersecting the token drops it. Each kept token is verified at its exact new range.
    /// </summary>
    public static void Reconcile(List<PickedMention> picked, string oldText, string newText)
    {
        ArgumentNullException.ThrowIfNull(picked);
        ArgumentNullException.ThrowIfNull(oldText);
        ArgumentNullException.ThrowIfNull(newText);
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
            }
            else if (prefix < mention.End)
            {
                picked.RemoveAt(index);
                continue;
            }

            if (!IsValid(mention, newText))
            {
                picked.RemoveAt(index);
                continue;
            }

            picked[index] = mention;
        }
    }

    /// <summary>
    /// Maps picked mentions through a text transformation that preserves the exact token strings (a command template
    /// expansion or an inbox replay): the occurrence index of each token identifies it in the new text.
    /// </summary>
    public static IReadOnlyList<PickedMention> RemapToText(
        IReadOnlyList<PickedMention> mentions,
        string oldText,
        string newText)
    {
        ArgumentNullException.ThrowIfNull(mentions);
        ArgumentNullException.ThrowIfNull(oldText);
        ArgumentNullException.ThrowIfNull(newText);
        if (mentions.Count == 0 || string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return mentions;
        }

        List<PickedMention>? remapped = null;
        foreach (var mention in mentions)
        {
            var occurrence = OccurrencesBefore(oldText, mention.Token, mention.Start);
            var at = FindOccurrence(newText, mention.Token, occurrence);
            if (at < 0)
            {
                continue;
            }

            var mapped = mention with { Start = at, End = at + mention.Token.Length };
            if (!IsValid(mapped, newText))
            {
                continue;
            }

            (remapped ??= []).Add(mapped);
        }

        return remapped ?? [];
    }

    /// <summary>Remaps structured mention block ranges through a text transformation that preserves their tokens.</summary>
    public static IReadOnlyList<ContentBlock> RemapBlocks(
        IReadOnlyList<ContentBlock> blocks,
        string oldText,
        string newText)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        if (blocks.Count == 0 || string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return blocks;
        }

        List<ContentBlock>? remapped = null;
        foreach (var block in blocks)
        {
            var mapped = RemapBlock(block, oldText, newText);
            if (mapped is null)
            {
                continue;
            }

            (remapped ??= []).Add(mapped);
        }

        return remapped ?? [];
    }

    private static ContentBlock? RemapBlock(ContentBlock block, string oldText, string newText)
    {
        switch (block)
        {
            case FileMentionBlock file:
            {
                var mention = RemapMention(file.Mention, oldText, newText);
                return mention is null ? null : file with { Mention = mention };
            }
            case AgentMentionBlock agent:
            {
                var mention = RemapMention(agent.Mention, oldText, newText);
                return mention is null ? null : agent with { Mention = mention };
            }
            case SkillMentionBlock skill:
            {
                var mention = RemapMention(skill.Mention, oldText, newText);
                return mention is null ? null : skill with { Mention = mention };
            }
            case SessionMentionBlock session:
            {
                List<SessionMentionRef>? refs = null;
                foreach (var reference in session.Mentions)
                {
                    var mention = RemapMention(reference.Mention, oldText, newText);
                    if (mention is not null)
                    {
                        (refs ??= []).Add(reference with { Mention = mention });
                    }
                }

                return refs is { Count: > 0 } ? new SessionMentionBlock(refs) : null;
            }
            default:
                return block;
        }
    }

    private static PromptMention? RemapMention(PromptMention? mention, string oldText, string newText)
    {
        if (mention is null)
        {
            return null;
        }

        var occurrence = OccurrencesBefore(oldText, mention.Text, mention.Start);
        var at = FindOccurrence(newText, mention.Text, occurrence);
        return at < 0 ? null : new PromptMention(at, at + mention.Text.Length, mention.Text);
    }

    /// <summary>Builds picked mentions from stored mention blocks, validating every token against <paramref name="text"/>.</summary>
    public static IReadOnlyList<PickedMention> RestoreFromBlocks(
        IReadOnlyList<ContentBlock>? blocks,
        string text,
        int offset)
    {
        if (blocks is not { Count: > 0 })
        {
            return [];
        }

        List<PickedMention>? restored = null;
        foreach (var block in blocks)
        {
            switch (block)
            {
                case FileMentionBlock file when file.Mention is { } mention:
                {
                    var value = mention.Text.StartsWith('@') ? mention.Text[1..] : mention.Text;
                    var (path, lineStart, lineEnd) = ParseFileQuery(value);
                    Add(new PickedMention(
                        PickedMentionKind.File,
                        mention.Start + offset,
                        mention.End + offset,
                        mention.Text,
                        path,
                        file.Name,
                        lineStart,
                        lineEnd,
                        file.SourcePath ?? path,
                        file));
                    break;
                }
                case AgentMentionBlock agent when agent.Mention is { } mention:
                    Add(new PickedMention(
                        PickedMentionKind.Agent,
                        mention.Start + offset,
                        mention.End + offset,
                        mention.Text,
                        agent.Name,
                        agent.Name,
                        Materialized: agent));
                    break;
                case SkillMentionBlock skill when skill.Mention is { } mention:
                    Add(new PickedMention(
                        PickedMentionKind.Skill,
                        mention.Start + offset,
                        mention.End + offset,
                        mention.Text,
                        skill.Id,
                        skill.Name,
                        Materialized: skill));
                    break;
                case SessionMentionBlock session:
                    foreach (var reference in session.Mentions)
                    {
                        if (reference.Mention is { } mention)
                        {
                            Add(new PickedMention(
                                PickedMentionKind.Session,
                                mention.Start + offset,
                                mention.End + offset,
                                reference.Token,
                                reference.SessionId,
                                reference.Name));
                        }
                    }

                    break;
            }
        }

        if (restored is not null)
        {
            restored.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        }

        return restored ?? [];

        void Add(PickedMention mention)
        {
            if (IsValid(mention, text))
            {
                (restored ??= []).Add(mention);
            }
        }
    }

    /// <summary>Whether the token still stands alone and exact at its tracked range.</summary>
    public static bool IsValid(PickedMention mention, string text)
    {
        if (mention.Start < 0 || mention.End > text.Length || mention.End - mention.Start != mention.Token.Length)
        {
            return false;
        }

        if (!text.AsSpan(mention.Start, mention.Token.Length).SequenceEqual(mention.Token.AsSpan()))
        {
            return false;
        }

        return IsBoundaryBefore(mention.Start == 0 ? (char?)null : text[mention.Start - 1])
            && IsBoundaryAfter(mention.End == text.Length ? (char?)null : text[mention.End]);
    }

    public static string SliceLines(string text, int lineStart, int lineEnd)
    {
        ArgumentNullException.ThrowIfNull(text);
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

        var selected = new string[last - first + 1];
        for (var index = first; index <= last; index++)
        {
            selected[index - first] = lines[index].TrimEnd('\r');
        }

        return string.Join('\n', selected);
    }

    /// <summary>
    /// The OpenCode-shaped skill text for one <c>@skill</c> mention: body, base directory, and up to ten sorted relative
    /// file paths sampled from the skill folder.
    /// </summary>
    public static string BuildSkillText(string name, string body, string skillFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillFilePath);
        var fullPath = Path.GetFullPath(skillFilePath);
        var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        var files = new List<string>();
        // OpenCode samples supporting files only for directory-form skills (a SKILL.md manifest); a flat Markdown skill has none.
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
                AppLogs.Session.ZLogWarning($"skill files for '{name}' could not be listed: {exception.Message}");
            }
        }

        files.Sort(StringComparer.Ordinal);
        var builder = new StringBuilder(body.Length + 512);
        builder.Append("<skill_content name=\"").Append(EscapeAttribute(name)).Append("\">\n");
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

    private static string EscapeAttribute(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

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
}
