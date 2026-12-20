using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Forge.Workspace;
using TextMateSharp.Grammars;
using TextMateSharp.Internal.Grammars;
using TextMateSharp.Registry;
using TextMateSharp.Themes;
using FontStyle = Avalonia.Media.FontStyle;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Changes;

/// <summary>
/// Syntax colours for a multi-file diff document. The editor's own TextMate installation takes one grammar for the whole
/// document, so this transformer tokenizes each code row with the grammar of its file. Tokenization runs on the file's own
/// text (one stream per hunk and side, so a fold in the document never breaks a multi-line construct), lazily and only for
/// lines that are drawn.
/// </summary>
internal sealed class DiffSyntaxColorizer : DocumentColorizingTransformer
{
    /// <summary>Streams longer than this stay uncoloured, like the file editor's highlight limit.</summary>
    internal const int MaxStreamLines = 20_000;

    /// <summary>Furthest the tokenizer catches up from the last tokenized line before restarting from a clean state.</summary>
    internal const int MaxCatchUp = 4_000;

    private static ThemeName activeTheme;
    private static ThemeContext? activeContext;
    private static readonly object ContextLock = new();
    private readonly Dictionary<(int File, int Hunk, bool Old), Stream> streams = [];
    private readonly Dictionary<int, string?> scopes = [];
    private readonly Dictionary<(IBrush Brush, FontStyle Style), Action<VisualLineElement>> partActions = [];
    private readonly List<(int File, int Hunk, bool Old)> dropStreams = [];
    private IReadOnlyList<FileDiff> diffs = [];
    private DiffRowMap map = DiffRowMap.Empty;
    private DiffGutterSide side;
    private ThemeName theme = ThemeName.LightPlus;
    private ThemeContext? context;

    public void Configure(DiffRowMap rows, IReadOnlyList<FileDiff> files, DiffGutterSide gutterSide, bool dark)
    {
        var nextTheme = dark ? ThemeName.DarkPlus : ThemeName.LightPlus;
        if (theme != nextTheme)
        {
            partActions.Clear();
        }

        map = rows;
        diffs = files;
        side = gutterSide;
        theme = nextTheme;
        context = null;
        streams.Clear();
        scopes.Clear();
    }

    public void UpdateFile(DiffRowMap rows, IReadOnlyList<FileDiff> files, int file)
    {
        map = rows;
        diffs = files;
        scopes.Remove(file);
        dropStreams.Clear();
        foreach (var key in streams.Keys)
        {
            if (key.File == file)
            {
                dropStreams.Add(key);
            }
        }

        for (var i = 0; i < dropStreams.Count; i++)
        {
            streams.Remove(dropStreams[i]);
        }
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (!map.Contains(line.LineNumber) || line.Length == 0)
        {
            return;
        }

        var row = map.ForLine(line.LineNumber);
        if (!row.IsCode || (uint)row.File >= (uint)diffs.Count)
        {
            return;
        }

        try
        {
            var tokens = TokensOf(row);
            if (tokens is null)
            {
                return;
            }

            var length = line.Length;
            foreach (var token in tokens)
            {
                var from = Math.Min(token.Start, length);
                var to = Math.Min(token.End, length);
                if (to <= from || token.Brush is null)
                {
                    continue;
                }

                ChangeLinePart(line.Offset + from, line.Offset + to, PartActionFor(token.Brush, token.Style));
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IndexOutOfRangeException)
        {
            AppLogs.Diff.ZLogWarning($"syntax colouring failed: {exception.Message}");
        }
    }

    private Action<VisualLineElement> PartActionFor(IBrush brush, FontStyle style)
    {
        var key = (brush, style);
        if (partActions.TryGetValue(key, out var cached))
        {
            return cached;
        }

        Action<VisualLineElement> action;
        if (style == FontStyle.Normal)
        {
            action = element => element.TextRunProperties.SetForegroundBrush(brush);
        }
        else
        {
            FontFamily? cachedFamily = null;
            Typeface cachedTypeface = default;
            action = element =>
            {
                element.TextRunProperties.SetForegroundBrush(brush);
                var family = element.TextRunProperties.Typeface.FontFamily;
                if (!ReferenceEquals(family, cachedFamily))
                {
                    cachedFamily = family;
                    cachedTypeface = new Typeface(family, style);
                }

                element.TextRunProperties.SetTypeface(cachedTypeface);
            };
        }

        partActions[key] = action;
        return action;
    }

    private Token[]? TokensOf(in DiffRow row)
    {
        var oldSide = side == DiffGutterSide.Old || (side == DiffGutterSide.Inline && row.Kind == DiffRowKind.Removed);
        var key = (row.File, row.Hunk, oldSide);
        if (!streams.TryGetValue(key, out var stream))
        {
            stream = CreateStream(row.File, row.Hunk, oldSide);
            streams[key] = stream;
        }

        return stream.TokensAt(row.Line);
    }

    private Stream CreateStream(int file, int hunkIndex, bool oldSide)
    {
        var diff = diffs[file];
        if ((uint)hunkIndex >= (uint)diff.Hunks.Count || ContextFor() is not { } ctx)
        {
            return new Stream(null, null, [], oldSide);
        }

        var extension = Path.GetExtension(diff.Path);
        if (extension.Length == 0)
        {
            return new Stream(null, ctx, [], oldSide);
        }

        if (!scopes.TryGetValue(file, out var scope))
        {
            scope = ctx.Options.GetScopeByExtension(extension);
            scopes[file] = scope;
        }

        var grammar = scope is null ? null : ctx.GrammarFor(scope);
        return new Stream(grammar, ctx, diff.Hunks[hunkIndex].Lines, oldSide);
    }

    /// <summary>The shared registry/theme of <paramref name="name"/> (the chat's code blocks use the same one), or null when it cannot load.
    /// Only the active theme is retained so switching light/dark releases the previous TextMate registry.</summary>
    internal static ThemeContext? SharedContext(ThemeName name)
    {
        try
        {
            lock (ContextLock)
            {
                if (activeContext is null || activeTheme != name)
                {
                    activeContext = new ThemeContext(name);
                    activeTheme = name;
                }

                return activeContext;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or KeyNotFoundException
            or NotSupportedException or FormatException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            AppLogs.Diff.ZLogWarning($"syntax theme failed: {exception.Message}");
            return null;
        }
    }

    private ThemeContext? ContextFor()
    {
        if (context is not null)
        {
            return context;
        }

        context = SharedContext(theme);
        return context;
    }

    internal readonly record struct Token(int Start, int End, IBrush? Brush, FontStyle Style);

    /// <summary>Registry, theme and grammars of one TextMate theme; shared by every colorizer and editor.</summary>
    internal sealed class ThemeContext
    {
        [ThreadStatic]
        private static List<Token>? tokenScratch;

        private readonly object gate = new();
        private readonly Registry registry;
        private readonly Dictionary<string, IGrammar?> grammars = [];
        private BrushCache brushCache = new(new IBrush?[64], new bool[64]);

        private sealed class BrushCache(IBrush?[] table, bool[] resolved)
        {
            public readonly IBrush?[] Table = table;
            public readonly bool[] Resolved = resolved;
        }

        public ThemeContext(ThemeName name)
        {
            Options = new RegistryOptions(name);
            registry = new Registry(Options);
            registry.SetTheme(Options.LoadTheme(name));
            Theme = registry.GetTheme();
        }

        public RegistryOptions Options { get; }

        public Theme Theme { get; }

        public IGrammar? GrammarFor(string scope)
        {
            lock (gate)
            {
                if (!grammars.TryGetValue(scope, out var grammar))
                {
                    try
                    {
                        var loaded = registry.LoadGrammar(scope);
                        grammar = loaded is null ? null : new SynchronizedGrammar(loaded, gate);
                    }
                    catch (Exception exception) when (exception is IOException or InvalidOperationException or KeyNotFoundException
                        or NotSupportedException or FormatException or System.Text.Json.JsonException)
                    {
                        AppLogs.Diff.ZLogWarning($"grammar failed: {exception.Message}");
                        grammar = null;
                    }

                    grammars[scope] = grammar;
                }

                return grammar;
            }
        }

        /// <summary>
        /// Serializes tokenization against one shared <see cref="IGrammar"/>: TextMateSharp's compiled rule tables and
        /// regex caches mutate lazily during tokenization, so editor <c>TMModel</c> threads and UI colorizers must not
        /// enter the same grammar concurrently.
        /// </summary>
        private sealed class SynchronizedGrammar(IGrammar inner, object gate) : IGrammar
        {
            public bool IsCompiling
            {
                get
                {
                    lock (gate)
                    {
                        return inner.IsCompiling;
                    }
                }
            }

            public string GetName() => inner.GetName();

            public string GetScopeName() => inner.GetScopeName();

            public ICollection<string> GetFileTypes() => inner.GetFileTypes();

            public ITokenizeLineResult TokenizeLine(LineText lineText)
            {
                lock (gate)
                {
                    return inner.TokenizeLine(lineText);
                }
            }

            public ITokenizeLineResult TokenizeLine(LineText lineText, IStateStack prevState, TimeSpan timeLimit)
            {
                lock (gate)
                {
                    return inner.TokenizeLine(lineText, prevState, timeLimit);
                }
            }

            public ITokenizeLineResult2 TokenizeLine2(LineText lineText)
            {
                lock (gate)
                {
                    return inner.TokenizeLine2(lineText);
                }
            }

            public ITokenizeLineResult2 TokenizeLine2(LineText lineText, IStateStack prevState, TimeSpan timeLimit)
            {
                lock (gate)
                {
                    return inner.TokenizeLine2(lineText, prevState, timeLimit);
                }
            }
        }

        /// <summary>Tokenizes one line via <c>TokenizeLine2</c> and returns the coloured spans plus the state to carry to the next line.</summary>
        public (Token[] Tokens, IStateStack? State) Tokenize(IGrammar grammar, string text, IStateStack? state)
        {
            var clean = text.IndexOf('\r') < 0 ? text : text.Replace("\r", string.Empty);
            var result = grammar.TokenizeLine2(clean, state, TimeSpan.FromMilliseconds(20));
            var raw = result.Tokens;
            if (raw.Length < 2)
            {
                return ([], result.RuleStack);
            }

            var list = tokenScratch ??= new List<Token>(64);
            list.Clear();
            var lineLength = clean.Length;
            for (var i = 0; i < raw.Length; i += 2)
            {
                var start = raw[i];
                var end = i + 2 < raw.Length ? raw[i + 2] : lineLength;
                if (end <= start)
                {
                    continue;
                }

                var metadata = raw[i + 1];
                var foreground = EncodedTokenAttributes.GetForeground(metadata);
                var tmStyle = EncodedTokenAttributes.GetFontStyle(metadata);
                var fontStyle = (tmStyle & TextMateSharp.Themes.FontStyle.Italic) != 0 ? FontStyle.Italic : FontStyle.Normal;
                // Color slot 1 is the sentinel default foreground (#000000) in LightPlus/DarkPlus; leave it null so the editor theme foreground applies.
                var brush = foreground > 1 ? BrushOf(foreground) : null;
                if (brush is not null || fontStyle != FontStyle.Normal)
                {
                    if (list.Count > 0)
                    {
                        var last = list[^1];
                        if (last.End == start && ReferenceEquals(last.Brush, brush) && last.Style == fontStyle)
                        {
                            list[^1] = new Token(last.Start, end, brush, fontStyle);
                            continue;
                        }
                    }

                    list.Add(new Token(start, end, brush, fontStyle));
                }
            }

            var packed = list.Count == 0 ? [] : list.ToArray();
            list.Clear();
            return (packed, result.RuleStack);
        }

        public IBrush? BrushOf(int colorId)
        {
            if (colorId <= 0)
            {
                return null;
            }

            var cache = Volatile.Read(ref brushCache);
            if ((uint)colorId < (uint)cache.Resolved.Length && cache.Resolved[colorId])
            {
                return cache.Table[colorId];
            }

            lock (gate)
            {
                cache = brushCache;
                if ((uint)colorId >= (uint)cache.Resolved.Length)
                {
                    var nextSize = Math.Max(cache.Resolved.Length * 2, colorId + 1);
                    var nextTable = new IBrush?[nextSize];
                    var nextResolved = new bool[nextSize];
                    Array.Copy(cache.Table, nextTable, cache.Table.Length);
                    Array.Copy(cache.Resolved, nextResolved, cache.Resolved.Length);
                    cache = new BrushCache(nextTable, nextResolved);
                    Volatile.Write(ref brushCache, cache);
                }

                if (!cache.Resolved[colorId])
                {
                    var text = Theme.GetColor(colorId);
                    cache.Table[colorId] = !string.IsNullOrEmpty(text) && Color.TryParse(text, out var color) ? new ImmutableSolidColorBrush(color) : null;
                    Volatile.Write(ref cache.Resolved[colorId], true);
                }

                return cache.Table[colorId];
            }
        }
    }

    /// <summary>The tokens of one side of one hunk, computed in order and kept.</summary>
    private sealed class Stream
    {
        private readonly IGrammar? grammar;
        private readonly ThemeContext? theme;
        private readonly int[] positionOfLine;
        private readonly int[] lineOfPosition;
        private readonly IReadOnlyList<DiffLine> lines;
        private readonly Token[]?[] tokens;
        private IStateStack? state;
        private int done;

        public Stream(IGrammar? grammar, ThemeContext? theme, IReadOnlyList<DiffLine> lines, bool oldSide)
        {
            this.grammar = grammar;
            this.theme = theme;
            this.lines = lines;
            positionOfLine = new int[lines.Count];
            var count = 0;
            for (var i = 0; i < lines.Count; i++)
            {
                var belongs = oldSide ? lines[i].Kind != DiffLineKind.Added : lines[i].Kind != DiffLineKind.Removed;
                positionOfLine[i] = belongs ? count++ : -1;
            }

            lineOfPosition = new int[count];
            for (var i = 0; i < lines.Count; i++)
            {
                if (positionOfLine[i] >= 0)
                {
                    lineOfPosition[positionOfLine[i]] = i;
                }
            }

            tokens = grammar is null || count > MaxStreamLines ? [] : new Token[]?[count];
        }

        public Token[]? TokensAt(int lineIndex)
        {
            if (tokens.Length == 0 || (uint)lineIndex >= (uint)positionOfLine.Length)
            {
                return null;
            }

            var position = positionOfLine[lineIndex];
            if (position < 0)
            {
                return null;
            }

            if (position - done > MaxCatchUp)
            {
                done = position - 200;
                state = null;
            }

            while (done <= position)
            {
                tokens[done] = Tokenize(lines[lineOfPosition[done]].Text);
                done++;
            }

            return tokens[position];
        }

        private Token[]? Tokenize(string text)
        {
            var result = theme!.Tokenize(grammar!, text, state);
            state = result.State;
            return result.Tokens;
        }
    }
}
