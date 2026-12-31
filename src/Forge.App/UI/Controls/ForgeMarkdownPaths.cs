using CushtyUI.Text;
using Forge.Logging;

namespace Forge.App.UI.Controls;

/// <summary>
/// Resolves file addresses written in transcript Markdown (inline code or link targets) against the session workspace,
/// and marks existing inline-code paths as links so they draw in the theme link colour and open on click.
/// </summary>
internal static class ForgeMarkdownPaths
{
    private const int ExistsCacheLimit = 256;
    private const long ExistsCacheTtlMs = 5_000;
    private static readonly Lock ExistsCacheLock = new();
    private static readonly Dictionary<string, (bool Exists, long Tick)> ExistsCache = new(StringComparer.OrdinalIgnoreCase);

    internal static void ClearCache()
    {
        lock (ExistsCacheLock)
        {
            ExistsCache.Clear();
        }
    }

    private static bool CachedFileExists(string fullPath)
    {
        var now = Environment.TickCount64;
        lock (ExistsCacheLock)
        {
            if (ExistsCache.TryGetValue(fullPath, out var entry) && now - entry.Tick < ExistsCacheTtlMs)
            {
                return entry.Exists;
            }
        }

        var exists = File.Exists(fullPath);
        lock (ExistsCacheLock)
        {
            if (ExistsCache.Count >= ExistsCacheLimit)
            {
                ExistsCache.Clear();
            }

            ExistsCache[fullPath] = (exists, now);
        }

        return exists;
    }

    internal static void Linkify(MarkdownDocument doc, string? workspaceRoot, MarkdownDocument? previous = null)
    {
        if (!doc.Source.Contains('`', StringComparison.Ordinal))
        {
            return;
        }

        var prevParts = previous?.Parts;
        for (var i = 0; i < doc.Parts.Count; i++)
        {
            var part = doc.Parts[i];
            if (prevParts is not null && i < prevParts.Count && ReferenceEquals(part, prevParts[i]))
            {
                continue;
            }

            if (part.Kind == MarkdownPartKind.Rich && part.Rich is { } rich)
            {
                LinkifyRichText(rich, workspaceRoot);
            }
            else if (part.Kind == MarkdownPartKind.Table && part.Table is { } table)
            {
                for (var c = 0; c < table.Header.Count; c++)
                {
                    LinkifyRichText(table.Header[c], workspaceRoot);
                }

                for (var r = 0; r < table.Rows.Count; r++)
                {
                    var row = table.Rows[r];
                    for (var c = 0; c < row.Length; c++)
                    {
                        LinkifyRichText(row[c], workspaceRoot);
                    }
                }
            }
        }
    }

    private static void LinkifyRichText(RichTextState state, string? workspaceRoot)
    {
        var length = state.Length;
        if (length == 0)
        {
            return;
        }

        var anchor = state.Anchor;
        var caret = state.Caret;
        var changed = false;
        for (var blockIndex = 0; blockIndex < state.BlockCount; blockIndex++)
        {
            if (state.Block(blockIndex).Kind == RichBlockKind.Code)
            {
                continue;
            }

            var blockStart = state.BlockStart(blockIndex);
            var blockEnd = Math.Min(state.BlockEnd(blockIndex), length);
            var i = blockStart;
            while (i < blockEnd)
            {
                var marks = state.MarksAt(i);
                if ((marks & RichMark.Code) == 0 || (marks & RichMark.Link) != 0)
                {
                    i++;
                    continue;
                }

                var runStart = i;
                while (i < blockEnd)
                {
                    var runMarks = state.MarksAt(i);
                    if ((runMarks & RichMark.Code) == 0 || (runMarks & RichMark.Link) != 0)
                    {
                        break;
                    }

                    i++;
                }

                var runEnd = i;
                var text = state.Text[runStart..runEnd].ToString();
                if (!LooksLikeFilePath(text) ||
                    !TryResolveLocalPath(text, workspaceRoot, out var fullPath) ||
                    !CachedFileExists(fullPath))
                {
                    continue;
                }

                state.Select(runStart, runEnd);
                state.SetLink(text);
                changed = true;
            }
        }

        if (changed)
        {
            state.Select(anchor, caret);
        }
    }

    /// <summary>
    /// Whether a code span reads like a file path (<c>src/App.cs</c>, <c>README.md:12</c>). Only a syntactic hint;
    /// callers confirm the resolved file exists before marking it as a link.
    /// </summary>
    internal static bool LooksLikeFilePath(ReadOnlySpan<char> text)
    {
        if (text.Length is < 3 or > 260)
        {
            return false;
        }

        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character) || "()<>*?\"=|;,`$".Contains(character, StringComparison.Ordinal))
            {
                return false;
            }
        }

        var path = StripSuffix(text);
        var dot = path.LastIndexOf('.');
        if (dot <= 0 || dot == path.Length - 1 || path.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        var extension = path[(dot + 1)..];
        return extension.Length <= 8 && IsAlphanumeric(extension);
    }

    private static bool IsAlphanumeric(ReadOnlySpan<char> text)
    {
        foreach (var character in text)
        {
            if (!char.IsAsciiLetterOrDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryResolveLocalPath(string address, string? workspaceRoot, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        var trimmed = address.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '#')
        {
            return false;
        }

        string raw;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme.Length > 1)
        {
            if (uri.Scheme != "file")
            {
                return false;
            }

            raw = uri.LocalPath;
        }
        else
        {
            raw = trimmed;
        }

        try
        {
            raw = Uri.UnescapeDataString(raw);
        }
        catch (UriFormatException ex)
        {
            ForgeLog.Warn("transcript.link", $"ignoring malformed escape in link '{address}': {ex.Message}");
        }

        raw = StripSuffix(raw.Trim());
        if (raw.Length == 0)
        {
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(raw))
            {
                if (string.IsNullOrEmpty(workspaceRoot))
                {
                    return false;
                }

                raw = Path.Combine(workspaceRoot, raw);
            }

            fullPath = Path.GetFullPath(raw);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    /// <summary>Drops <c>#L12</c>, <c>#L12-L20</c> and a trailing <c>:12</c> / <c>:12:3</c> that is not a drive.</summary>
    internal static string StripSuffix(string path)
    {
        var stripped = StripSuffix(path.AsSpan());
        return stripped.Length == path.Length ? path : stripped.ToString();
    }

    private static ReadOnlySpan<char> StripSuffix(ReadOnlySpan<char> path)
    {
        var cut = path.IndexOf('#');
        if (cut >= 0)
        {
            path = path[..cut];
        }

        for (var round = 0; round < 2; round++)
        {
            var colon = path.LastIndexOf(':');
            if (colon > 1 && colon < path.Length - 1 && path[(colon + 1)..].IndexOfAnyExceptInRange('0', '9') < 0)
            {
                path = path[..colon];
            }
        }

        return path;
    }
}
