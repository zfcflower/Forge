using Forge.Abstractions;
using Forge.App.Localization;
using Forge.Editor.Lsp;
using Forge.IO;

namespace Forge.App.Services;

/// <summary>
/// Turns one source's snapshot into rows: matching, ranking and taking the configured limit. The functions are pure
/// (no window, no file system, no language server) so the ranking each source uses is independent of any UI, and each one
/// runs a single pass over its snapshot with pooled LINQ buffers - a keystroke over a 20 000-entry file list allocates the
/// ranked pairs and the result rows, nothing else.
/// </summary>
internal static class PaletteSources
{
    /// <summary>
    /// Files of the workspace, best name match first. The matcher is <see cref="ComposerSuggestions.FilterFiles"/>, the
    /// same one the composer's <c>@</c> picker uses, so a file searched from either place ranks the same way.
    /// </summary>
    public static IReadOnlyList<PaletteItem> Files(IReadOnlyList<string> files, string query, int limit)
    {
        var matches = ComposerSuggestions.FilterFiles(files, query, limit);
        if (matches.Count == 0)
        {
            return [];
        }

        var items = new PaletteItem[matches.Count];
        for (var index = 0; index < matches.Count; index++)
        {
            var path = matches[index];
            var separator = path.LastIndexOf('/');
            items[index] = new PaletteItem
            {
                Source = PaletteSource.Files,
                Kind = PaletteItemKind.File,
                Title = separator < 0 ? path : path[(separator + 1)..],
                Detail = separator < 0 ? string.Empty : path[..separator],
                Path = path,
            };
        }

        return items;
    }

    /// <summary>
    /// Matching lines of a content search, sorted by path and line so the same result always reads the same way (the
    /// engine reports lines in completion order). A line under an excluded directory is dropped, and the list stops at
    /// <paramref name="limit"/>.
    /// </summary>
    public static IReadOnlyList<PaletteItem> Content(
        GrepResult result,
        IReadOnlyList<string> excludedDirectories,
        int limit) =>
        Content(result, excludedDirectories, limit, out _);

    /// <summary>
    /// <see cref="Content(GrepResult, IReadOnlyList{string}, int)"/>, also saying whether more lines survived the exclusion
    /// than the list shows - the search asks for more than <paramref name="limit"/> when directories are excluded, so the
    /// engine's own truncation flag alone no longer says whether the list was cut.
    /// </summary>
    public static IReadOnlyList<PaletteItem> Content(
        GrepResult result,
        IReadOnlyList<string> excludedDirectories,
        int limit,
        out bool cut)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(excludedDirectories);
        cut = false;
        if (limit <= 0 || result.Lines.Count == 0)
        {
            return [];
        }

        var kept = new List<GrepLine>(Math.Min(result.Lines.Count, limit));
        foreach (var line in result.Lines)
        {
            if (!line.IsMatch || IsExcluded(line.Path, excludedDirectories))
            {
                continue;
            }

            kept.Add(line);
        }

        kept.Sort(static (left, right) =>
        {
            var byPath = string.Compare(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);
            return byPath != 0 ? byPath : left.LineNumber.CompareTo(right.LineNumber);
        });

        var count = Math.Min(kept.Count, limit);
        cut = kept.Count > limit;
        var items = new PaletteItem[count];
        for (var index = 0; index < count; index++)
        {
            var line = kept[index];
            items[index] = new PaletteItem
            {
                Source = PaletteSource.Content,
                Kind = PaletteItemKind.ContentLine,
                Title = line.Path + ':' + line.LineNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Detail = line.Text.Trim(),
                Path = line.Path,
                Line = line.LineNumber,
            };
        }

        return items;
    }

    /// <summary>
    /// Root sessions, best title match first: the title ranks as the primary text, the project and branch as the
    /// secondary one, so a query that only names the project still finds the sessions of that project. Sub-agent sessions
    /// are left out - the palette opens root sessions, which is what the tree does too - and an archived one is badged.
    /// </summary>
    public static IReadOnlyList<PaletteItem> Sessions(
        IReadOnlyList<PaletteSessionSnapshot> sessions,
        string query,
        int limit)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (limit <= 0 || sessions.Count == 0)
        {
            return [];
        }

        var heap = new ComposerSuggestions.TopK<(PaletteSessionSnapshot Session, int Rank)>(limit, CompareSession);
        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (session.IsSubAgent)
            {
                continue;
            }

            var rank = PaletteQuery.ScorePair(session.Title, session.MatchText, query);
            if (rank >= 0)
            {
                heap.Offer((session, rank));
            }
        }

        if (heap.Count == 0)
        {
            return [];
        }

        var ranked = heap.ToSortedArray();
        var items = new PaletteItem[ranked.Length];
        for (var index = 0; index < ranked.Length; index++)
        {
            var session = ranked[index].Session;
            items[index] = new PaletteItem
            {
                Source = PaletteSource.Sessions,
                Kind = PaletteItemKind.Session,
                Title = session.Title,
                Detail = session.DetailText,
                Badge = session.IsArchived ? PaletteStrings.PaletteBadgeArchived : string.Empty,
                SessionId = session.Id,
            };
        }

        return items;
    }

    /// <summary>
    /// Full-text history hits (#32): one row per matched session, its title and the first matched snippet; activating the
    /// row opens the session. Archived sessions keep the archived badge, matching the Sessions source.
    /// </summary>
    public static IReadOnlyList<PaletteItem> History(SessionSearchResult result, int limit)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (limit <= 0 || result.Results is not { Count: > 0 } hits)
        {
            return [];
        }

        var count = Math.Min(hits.Count, limit);
        var items = new PaletteItem[count];
        for (var index = 0; index < count; index++)
        {
            var hit = hits[index];
            var detail = hit.Matches.Count > 0 ? hit.Matches[0].Text.ReplaceLineEndings(" ").Trim() : string.Empty;
            items[index] = new PaletteItem
            {
                Source = PaletteSource.History,
                Kind = PaletteItemKind.Session,
                Title = hit.Session.Title,
                Detail = detail,
                Badge = hit.Session.Status == SessionStatus.Archived ? PaletteStrings.PaletteBadgeArchived : string.Empty,
                SessionId = hit.Session.Id,
            };
        }

        return items;
    }

    private static int CompareSession((PaletteSessionSnapshot Session, int Rank) a, (PaletteSessionSnapshot Session, int Rank) b)
    {
        var cmp = a.Rank.CompareTo(b.Rank);
        return cmp != 0 ? cmp : b.Session.LastActiveAt.CompareTo(a.Session.LastActiveAt);
    }

    /// <summary>Commands, best title match first, with the category as the secondary text.</summary>
    public static IReadOnlyList<PaletteItem> Commands(IReadOnlyList<PaletteCommand> commands, string query, int limit)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (limit <= 0 || commands.Count == 0)
        {
            return [];
        }

        var heap = new ComposerSuggestions.TopK<(PaletteCommand Command, int Rank)>(limit, CompareCommand);
        for (var i = 0; i < commands.Count; i++)
        {
            var command = commands[i];
            var rank = PaletteQuery.ScorePair(command.Title, command.Category, query);
            if (rank >= 0)
            {
                heap.Offer((command, rank));
            }
        }

        if (heap.Count == 0)
        {
            return [];
        }

        var ranked = heap.ToSortedArray();
        var items = new PaletteItem[ranked.Length];
        for (var index = 0; index < ranked.Length; index++)
        {
            var command = ranked[index].Command;
            items[index] = new PaletteItem
            {
                Source = PaletteSource.Commands,
                Kind = PaletteItemKind.Command,
                Title = command.Title,
                Detail = command.Category,
                Badge = command.Gesture,
                CommandId = command.Id,
                Gesture = command.Gesture,
            };
        }

        return items;
    }

    private static int CompareCommand((PaletteCommand Command, int Rank) a, (PaletteCommand Command, int Rank) b)
    {
        var cmp = a.Rank.CompareTo(b.Rank);
        return cmp != 0 ? cmp : string.Compare(a.Command.Title, b.Command.Title, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Symbols of the active document, best name match first; the container is the secondary text.</summary>
    public static IReadOnlyList<PaletteItem> Symbols(PaletteSymbolSnapshot snapshot, string query, int limit)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var symbols = snapshot.Symbols;
        if (limit <= 0 || symbols.Count == 0)
        {
            return [];
        }

        var heap = new ComposerSuggestions.TopK<(PaletteSymbol Symbol, int Rank)>(limit, CompareSymbol);
        for (var i = 0; i < symbols.Count; i++)
        {
            var symbol = symbols[i];
            var rank = PaletteQuery.ScorePair(symbol.Name, symbol.Container, query);
            if (rank >= 0)
            {
                heap.Offer((symbol, rank));
            }
        }

        if (heap.Count == 0)
        {
            return [];
        }

        var ranked = heap.ToSortedArray();
        var items = new PaletteItem[ranked.Length];
        for (var index = 0; index < ranked.Length; index++)
        {
            var symbol = ranked[index].Symbol;
            items[index] = new PaletteItem
            {
                Source = PaletteSource.Symbols,
                Kind = PaletteItemKind.Symbol,
                Title = symbol.Name,
                Detail = symbol.Container,
                Badge = SymbolKindBadge(symbol.Kind),
                Path = snapshot.Document,
                Line = symbol.Line + 1,
                Column = symbol.Column + 1,
            };
        }

        return items;
    }

    private static int CompareSymbol((PaletteSymbol Symbol, int Rank) a, (PaletteSymbol Symbol, int Rank) b)
    {
        var cmp = a.Rank.CompareTo(b.Rank);
        return cmp != 0 ? cmp : a.Symbol.Line.CompareTo(b.Symbol.Line);
    }

    /// <summary>
    /// True when one of the path's directory segments is in <paramref name="excludedDirectories"/>. The scan is
    /// allocation-free (a segment is compared in place), and it deliberately matches a name at any depth: an exclusion is
    /// a directory name, not a path, so <c>node_modules</c> means every one of them.
    /// </summary>
    public static bool IsExcluded(string? path, IReadOnlyList<string> excludedDirectories)
    {
        if (string.IsNullOrEmpty(path) || excludedDirectories.Count == 0)
        {
            return false;
        }

        for (var start = 0; start <= path.Length; start++)
        {
            var end = path.IndexOf('/', start);
            if (end < 0)
            {
                end = path.Length;
            }

            if (end > start)
            {
                var segment = path.AsSpan(start, end - start);
                foreach (var excluded in excludedDirectories)
                {
                    if (segment.Equals(excluded, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            if (end == path.Length)
            {
                return false;
            }

            start = end;
        }

        return false;
    }

    /// <summary>The badge word of a symbol kind, at the granularity the list needs.</summary>
    public static string SymbolKindBadge(SymbolKind kind) => kind switch
    {
        SymbolKind.Class or SymbolKind.Interface or SymbolKind.Enum or SymbolKind.Struct or SymbolKind.TypeParameter or
            SymbolKind.Namespace or SymbolKind.Module or SymbolKind.Package or SymbolKind.File => PaletteStrings.PaletteSymbolType,
        SymbolKind.Method or SymbolKind.Function or SymbolKind.Constructor or SymbolKind.Operator or SymbolKind.Event =>
            PaletteStrings.PaletteSymbolFunction,
        SymbolKind.Property or SymbolKind.Field or SymbolKind.EnumMember or SymbolKind.Constant =>
            PaletteStrings.PaletteSymbolMember,
        SymbolKind.Variable or SymbolKind.Key => PaletteStrings.PaletteSymbolVariable,
        _ => PaletteStrings.PaletteSymbolUnknown,
    };
}
