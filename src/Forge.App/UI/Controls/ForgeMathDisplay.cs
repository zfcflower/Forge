using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

public static partial class ForgeMath
{
    private static readonly VectorPath LeftBraceGlyph = VectorPath.Parse(
        "M14 4C8 4 8 12 8 24V38C8 46 5 50 1 50C5 50 8 54 8 62V76C8 88 8 96 14 96",
        new RectF(0, 0, 16, 100),
        FillRule.NonZero).WithStroke(2.2f, LineCap.Round, LineJoin.Round);

    private static readonly VectorPath RightBraceGlyph = VectorPath.Parse(
        "M2 4C8 4 8 12 8 24V38C8 46 11 50 15 50C11 50 8 54 8 62V76C8 88 8 96 2 96",
        new RectF(0, 0, 16, 100),
        FillRule.NonZero).WithStroke(2.2f, LineCap.Round, LineJoin.Round);

    private const int MaxMathCacheEntries = 64;
    private static readonly Lock MathCacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, MathNode? Value)>> MathCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, MathNode? Value)> MathCacheLru = new();

    internal static void ClearCache()
    {
        lock (MathCacheLock)
        {
            MathCache.Clear();
            MathCacheLru.Clear();
        }
    }

    private abstract class MathNode;

    private sealed class MathRowNode(List<MathNode> items) : MathNode
    {
        public List<MathNode> Items { get; } = items;
    }

    private sealed class MathTextNode(string text, bool bigGlyph = false, bool limitOperator = false) : MathNode
    {
        public string Text { get; } = text;

        public bool BigGlyph { get; } = bigGlyph;

        public bool LimitOperator { get; } = limitOperator;
    }

    private sealed class MathSpaceNode(float ems) : MathNode
    {
        public float Ems { get; } = ems;
    }

    private sealed class MathScriptNode(MathNode baseNode, MathNode? sup, MathNode? sub, bool limits) : MathNode
    {
        public MathNode Base { get; } = baseNode;

        public MathNode? Sup { get; } = sup;

        public MathNode? Sub { get; } = sub;

        public bool Limits { get; } = limits;
    }

    private sealed class MathFractionNode(MathNode numerator, MathNode denominator) : MathNode
    {
        public MathNode Numerator { get; } = numerator;

        public MathNode Denominator { get; } = denominator;
    }

    private sealed class MathRootNode(MathNode body, MathNode? index) : MathNode
    {
        public MathNode Body { get; } = body;

        public MathNode? Index { get; } = index;
    }

    private sealed class MathFencedNode(string open, MathNode body, string close) : MathNode
    {
        public string Open { get; } = open;

        public MathNode Body { get; } = body;

        public string Close { get; } = close;
    }

    private sealed class MathMatrixNode(List<List<MathNode>> rows, string open, string close, bool cases) : MathNode
    {
        public List<List<MathNode>> Rows { get; } = rows;

        public string Open { get; } = open;

        public string Close { get; } = close;

        public bool Cases { get; } = cases;
    }

    private static MathNode? GetOrParseDisplayMath(ReadOnlySpan<char> tex)
    {
        lock (MathCacheLock)
        {
            var lookup = MathCache.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(tex, out var cachedNode))
            {
                if (cachedNode.Previous is not null)
                {
                    MathCacheLru.Remove(cachedNode);
                    MathCacheLru.AddFirst(cachedNode);
                }

                return cachedNode.Value.Value;
            }
        }

        var key = tex.ToString();
        var parsed = TryParseMathNode(key);
        lock (MathCacheLock)
        {
            if (MathCache.TryGetValue(key, out var existingNode))
            {
                if (existingNode.Previous is not null)
                {
                    MathCacheLru.Remove(existingNode);
                    MathCacheLru.AddFirst(existingNode);
                }

                return existingNode.Value.Value;
            }

            if (MathCache.Count >= MaxMathCacheEntries && MathCacheLru.Last is { } oldest)
            {
                MathCache.Remove(oldest.Value.Key);
                MathCacheLru.RemoveLast();
            }

            var node = MathCacheLru.AddFirst((key, parsed));
            MathCache[key] = node;
        }

        return parsed;
    }

    private static MathNode? TryParseMathNode(string source)
    {
        if (source.Length > 4000)
        {
            return null;
        }

        try
        {
            return new MathReader(source).ParseDocument();
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private sealed class MathReader(string source)
    {
        private int position;
        private int depth;

        internal MathNode ParseDocument()
        {
            var rows = new List<List<MathNode>>();
            while (true)
            {
                rows.Add(ParseRowItems('\0'));
                SkipSpaces();
                if (position >= source.Length)
                {
                    break;
                }

                if (Peek("\\\\"))
                {
                    position += 2;
                    continue;
                }

                throw new FormatException("trailing input");
            }

            if (rows.Count == 1)
            {
                return ToNode(rows[0]);
            }

            return new MathMatrixNode(rows, string.Empty, string.Empty, cases: false);
        }

        private static MathNode ToNode(List<MathNode> items) =>
            items.Count == 1 ? items[0] : new MathRowNode(items);

        private List<MathNode> ParseRowItems(char closer)
        {
            if (++depth > 40)
            {
                throw new FormatException("nesting");
            }

            try
            {
                var items = new List<MathNode>();
                while (true)
                {
                    SkipSpaces();
                    if (position >= source.Length)
                    {
                        break;
                    }

                    var c = source[position];
                    if (closer != '\0' && c == closer)
                    {
                        break;
                    }

                    if (c == '}' || c == '&')
                    {
                        break;
                    }

                    if (c == '\\')
                    {
                        if (Peek("\\\\") || PeekCommand("right") || PeekCommand("end"))
                        {
                            break;
                        }
                    }

                    items.Add(ParseScripts(ParseAtom()));
                }

                return items;
            }
            finally
            {
                depth--;
            }
        }

        private bool Peek(string text) =>
            position + text.Length <= source.Length &&
            string.CompareOrdinal(source, position, text, 0, text.Length) == 0;

        private bool PeekCommand(string name)
        {
            if (position >= source.Length || source[position] != '\\')
            {
                return false;
            }

            var afterBackslash = position + 1;
            if (afterBackslash + name.Length > source.Length ||
                string.CompareOrdinal(source, afterBackslash, name, 0, name.Length) != 0)
            {
                return false;
            }

            var after = afterBackslash + name.Length;
            return after >= source.Length || !char.IsLetter(source[after]);
        }

        private void SkipSpaces()
        {
            while (position < source.Length && char.IsWhiteSpace(source[position]))
            {
                position++;
            }
        }

        private void Expect(char expected)
        {
            if (position >= source.Length || source[position] != expected)
            {
                throw new FormatException("expected " + expected);
            }

            position++;
        }

        private string ReadRawGroup()
        {
            SkipSpaces();
            Expect('{');
            var start = position;
            var level = 1;
            while (position < source.Length)
            {
                var c = source[position++];
                if (c == '{')
                {
                    level++;
                }
                else if (c == '}' && --level == 0)
                {
                    return source.AsSpan(start, position - 1 - start).ToString();
                }
            }

            throw new FormatException("group");
        }

        private MathNode ParseScripts(MathNode baseNode)
        {
            MathNode? sup = null;
            MathNode? sub = null;
            while (true)
            {
                SkipSpaces();
                if (position >= source.Length)
                {
                    break;
                }

                var c = source[position];
                if (c == '\'')
                {
                    position++;
                    sup = AppendText(sup, "′");
                    continue;
                }

                if (c == '^' && sup is null)
                {
                    position++;
                    sup = ParseArgument();
                    continue;
                }

                if (c == '_' && sub is null)
                {
                    position++;
                    sub = ParseArgument();
                    continue;
                }

                break;
            }

            if (sup is null && sub is null)
            {
                return baseNode;
            }

            var limits = baseNode is MathTextNode { LimitOperator: true };
            return new MathScriptNode(baseNode, sup, sub, limits);
        }

        private static MathNode AppendText(MathNode? existing, string text)
        {
            if (existing is null)
            {
                return new MathTextNode(text);
            }

            if (existing is MathTextNode node)
            {
                return new MathTextNode(node.Text + text, node.BigGlyph, node.LimitOperator);
            }

            return new MathRowNode([existing, new MathTextNode(text)]);
        }

        private MathNode ParseArgument()
        {
            SkipSpaces();
            if (position >= source.Length)
            {
                throw new FormatException("argument");
            }

            if (source[position] == '{')
            {
                position++;
                var items = ParseRowItems('\0');
                Expect('}');
                return ToNode(items);
            }

            return ParseAtom();
        }

        private MathNode ParseAtom()
        {
            if (position >= source.Length)
            {
                throw new FormatException("atom");
            }

            var c = source[position];
            if (c == '{')
            {
                position++;
                var items = ParseRowItems('\0');
                Expect('}');
                return ToNode(items);
            }

            if (c == '\\')
            {
                return ParseCommand();
            }

            if (c is '^' or '_' or '}' or '&')
            {
                throw new FormatException("misplaced " + c);
            }

            if (c == '~')
            {
                position++;
                return new MathSpaceNode(0.3f);
            }

            if (char.IsDigit(c))
            {
                var start = position;
                while (position < source.Length &&
                       (char.IsDigit(source[position]) ||
                        (source[position] == '.' && position + 1 < source.Length && char.IsDigit(source[position + 1]))))
                {
                    position++;
                }

                return new MathTextNode(source[start..position]);
            }

            position++;
            if (char.IsLetter(c))
            {
                return new MathTextNode(c.ToString());
            }

            return c switch
            {
                '-' => OperatorNode("−"),
                '+' or '=' or '<' or '>' => OperatorNode(c.ToString()),
                '*' => new MathTextNode("∗"),
                ',' or ';' or ':' => new MathTextNode(c.ToString()),
                _ => new MathTextNode(c.ToString()),
            };
        }

        private static MathNode OperatorNode(string symbol) =>
            new MathRowNode([new MathSpaceNode(0.16f), new MathTextNode(symbol), new MathSpaceNode(0.16f)]);

        private MathNode ParseCommand()
        {
            position++;
            if (position >= source.Length)
            {
                throw new FormatException("command");
            }

            if (!char.IsLetter(source[position]))
            {
                var symbol = source[position++];
                return symbol switch
                {
                    ',' => new MathSpaceNode(0.17f),
                    ':' or ';' => new MathSpaceNode(0.22f),
                    '!' => new MathSpaceNode(-0.1f),
                    ' ' => new MathSpaceNode(0.3f),
                    '|' => new MathTextNode("‖"),
                    '{' or '}' or '%' or '$' or '#' or '&' or '_' => new MathTextNode(symbol.ToString()),
                    _ => throw new FormatException("symbol " + symbol),
                };
            }

            var start = position;
            while (position < source.Length && char.IsLetter(source[position]))
            {
                position++;
            }

            var name = source[start..position];
            switch (name)
            {
                case "frac" or "dfrac" or "tfrac":
                    return new MathFractionNode(ParseArgument(), ParseArgument());
                case "sqrt":
                {
                    SkipSpaces();
                    MathNode? index = null;
                    if (position < source.Length && source[position] == '[')
                    {
                        position++;
                        index = ToNode(ParseRowItems(']'));
                        Expect(']');
                    }

                    return new MathRootNode(ParseArgument(), index);
                }

                case "text" or "mathrm" or "textrm" or "mbox" or "operatorname" or "mathit" or "textit"
                    or "mathbf" or "boldsymbol" or "bm" or "textbf" or "mathcal" or "mathscr"
                    or "mathfrak" or "mathsf" or "mathtt":
                    return new MathTextNode(ReadRawGroup());
                case "mathbb":
                {
                    var raw = ReadRawGroup();
                    Span<char> mapped = stackalloc char[raw.Length];
                    for (var i = 0; i < raw.Length; i++)
                    {
                        mapped[i] = MapBlackboard(raw[i]);
                    }

                    return new MathTextNode(new string(mapped));
                }

                case "overline" or "bar" or "vec" or "hat" or "tilde" or "dot" or "ddot" or "widehat" or "underline":
                {
                    var mark = name switch
                    {
                        "overline" or "bar" => '\u0304',
                        "vec" => '\u20d7',
                        "hat" or "widehat" => '\u0302',
                        "tilde" => '\u0303',
                        "dot" => '\u0307',
                        "ddot" => '\u0308',
                        "underline" => '\u0332',
                        _ => '\0',
                    };
                    return AppendAccent(ParseArgument(), mark);
                }

                case "quad":
                    return new MathSpaceNode(1f);
                case "qquad":
                    return new MathSpaceNode(2f);
                case "displaystyle" or "textstyle" or "scriptstyle" or "limits" or "nolimits"
                    or "big" or "Big" or "bigg" or "Bigg":
                    return new MathSpaceNode(0f);
                case "left":
                {
                    var open = ReadDelimiter();
                    var body = ToNode(ParseRowItems('\0'));
                    if (!PeekCommand("right"))
                    {
                        throw new FormatException("right");
                    }

                    position += 6;
                    var close = ReadDelimiter();
                    return new MathFencedNode(open, body, close);
                }

                case "begin":
                    return ParseEnvironment();
            }

            if (TryGetBigOperator(name, out var bigGlyph, out var limitOperator))
            {
                return new MathTextNode(bigGlyph, bigGlyph: true, limitOperator);
            }

            var glyph = LookupSymbolGlyph(name);
            if (glyph is null)
            {
                throw new FormatException("command " + name);
            }

            if (IsLimitFunction(name))
            {
                return new MathTextNode(glyph, limitOperator: true);
            }

            if (IsFunctionName(name) && !glyph.EndsWith('\u2009'))
            {
                glyph += "\u2009";
            }

            return new MathTextNode(glyph);
        }

        private MathNode ParseEnvironment()
        {
            var envName = ReadRawGroup();
            if (envName == "array")
            {
                SkipSpaces();
                if (position < source.Length && source[position] == '{')
                {
                    ReadRawGroup();
                }
            }

            string open;
            string close;
            bool cases;
            switch (envName)
            {
                case "cases":
                    open = "{";
                    close = string.Empty;
                    cases = true;
                    break;
                case "pmatrix":
                    open = "(";
                    close = ")";
                    cases = false;
                    break;
                case "bmatrix":
                    open = "[";
                    close = "]";
                    cases = false;
                    break;
                case "Bmatrix":
                    open = "{";
                    close = "}";
                    cases = false;
                    break;
                case "vmatrix":
                    open = "|";
                    close = "|";
                    cases = false;
                    break;
                case "Vmatrix":
                    open = "‖";
                    close = "‖";
                    cases = false;
                    break;
                case "matrix" or "array" or "aligned" or "align" or "align*" or "gathered" or "split":
                    open = string.Empty;
                    close = string.Empty;
                    cases = false;
                    break;
                default:
                    throw new FormatException("environment " + envName);
            }

            var rows = new List<List<MathNode>>();
            var current = new List<MathNode>();
            while (true)
            {
                current.Add(ToNode(ParseRowItems('\0')));
                SkipSpaces();
                if (position >= source.Length)
                {
                    throw new FormatException("end");
                }

                if (source[position] == '&')
                {
                    position++;
                    continue;
                }

                if (Peek("\\\\"))
                {
                    position += 2;
                    rows.Add(current);
                    current = [];
                    continue;
                }

                if (PeekCommand("end"))
                {
                    position += 4;
                    var endName = ReadRawGroup();
                    if (endName != envName)
                    {
                        throw new FormatException("end name");
                    }

                    rows.Add(current);
                    break;
                }

                throw new FormatException("environment");
            }

            return new MathMatrixNode(rows, open, close, cases);
        }

        private string ReadDelimiter()
        {
            SkipSpaces();
            if (position >= source.Length)
            {
                throw new FormatException("delimiter");
            }

            var c = source[position++];
            if (c != '\\')
            {
                return c == '.' ? string.Empty : c.ToString();
            }

            if (position < source.Length && !char.IsLetter(source[position]))
            {
                var symbol = source[position++];
                return symbol switch
                {
                    '{' or '}' => symbol.ToString(),
                    '|' => "‖",
                    _ => symbol.ToString(),
                };
            }

            var start = position;
            while (position < source.Length && char.IsLetter(source[position]))
            {
                position++;
            }

            var glyph = LookupSymbolGlyph(source.AsSpan(start, position - start));
            return glyph ?? throw new FormatException("delimiter");
        }

        private static MathNode AppendAccent(MathNode node, char mark)
        {
            if (node is MathTextNode text)
            {
                return new MathTextNode(text.Text + mark, text.BigGlyph, text.LimitOperator);
            }

            if (node is MathRowNode row && row.Items.Count > 0)
            {
                var items = new List<MathNode>(row.Items);
                items[^1] = AppendAccent(items[^1], mark);
                return new MathRowNode(items);
            }

            return node;
        }
    }

    private static string? LookupSymbolGlyph(ReadOnlySpan<char> name)
    {
        for (var i = 0; i < SymbolMap.Length; i++)
        {
            var command = SymbolMap[i].Command;
            if (command.Length == name.Length + 1 &&
                command[0] == '\\' &&
                command.AsSpan(1).SequenceEqual(name))
            {
                return SymbolMap[i].Glyph;
            }
        }

        return null;
    }

    private static bool TryGetBigOperator(string name, out string glyph, out bool limitOperator)
    {
        switch (name)
        {
            case "sum":
                glyph = "∑";
                limitOperator = true;
                return true;
            case "prod":
                glyph = "∏";
                limitOperator = true;
                return true;
            case "coprod":
                glyph = "∐";
                limitOperator = true;
                return true;
            case "int":
                glyph = "∫";
                limitOperator = false;
                return true;
            case "iint":
                glyph = "∬";
                limitOperator = false;
                return true;
            case "iiint":
                glyph = "∭";
                limitOperator = false;
                return true;
            case "oint":
                glyph = "∮";
                limitOperator = false;
                return true;
            case "bigcup":
                glyph = "⋃";
                limitOperator = true;
                return true;
            case "bigcap":
                glyph = "⋂";
                limitOperator = true;
                return true;
            case "bigoplus":
                glyph = "⨁";
                limitOperator = true;
                return true;
            case "bigotimes":
                glyph = "⨂";
                limitOperator = true;
                return true;
            case "bigvee":
                glyph = "⋁";
                limitOperator = true;
                return true;
            case "bigwedge":
                glyph = "⋀";
                limitOperator = true;
                return true;
            default:
                glyph = string.Empty;
                limitOperator = false;
                return false;
        }
    }

    private static bool IsLimitFunction(string name) =>
        name is "lim" or "limsup" or "liminf" or "max" or "min" or "sup" or "inf";

    private static bool IsFunctionName(string name) =>
        name is "sin" or "cos" or "tan" or "cot" or "sec" or "csc" or "arcsin" or "arccos" or "arctan"
            or "sinh" or "cosh" or "tanh" or "log" or "ln" or "lg" or "exp" or "lim" or "limsup" or "liminf"
            or "max" or "min" or "sup" or "inf" or "det" or "dim" or "gcd" or "deg" or "arg" or "ker" or "Pr"
            or "mod" or "sgn" or "hom" or "tr" or "diag" or "rank" or "span" or "var" or "cov" or "corr"
            or "median";

    private static void RenderDisplayMath<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        MathNode node,
        ref long nextId,
        float fontSize)
        where TMessage : struct
    {
        using (ui.Row(id: nextId++).Gap(3f).ItemsCenter().Justify(Justify.Center).Wrap())
        {
            RenderMathInline(ui, p, node, ref nextId, fontSize, displayStyle: true);
        }
    }

    private static void RenderMathGroup<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        MathNode node,
        ref long nextId,
        float fontSize,
        bool displayStyle)
        where TMessage : struct
    {
        using (ui.Row(id: nextId++).Gap(1f).ItemsCenter())
        {
            RenderMathInline(ui, p, node, ref nextId, fontSize, displayStyle);
        }
    }

    private static void RenderMathInline<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        MathNode node,
        ref long nextId,
        float fontSize,
        bool displayStyle)
        where TMessage : struct
    {
        switch (node)
        {
            case MathRowNode row:
                for (var i = 0; i < row.Items.Count; i++)
                {
                    RenderMathInline(ui, p, row.Items[i], ref nextId, fontSize, displayStyle);
                }

                break;

            case MathTextNode text:
            {
                var size = text.BigGlyph
                    ? fontSize * (displayStyle ? 1.5f : 1.12f)
                    : fontSize;
                ui.Text(text.Text, id: nextId++)
                    .Font(ForgeFonts.Code)
                    .FontSize(size)
                    .TextColor(p.TextPrimary);
                break;
            }

            case MathSpaceNode space:
                if (MathF.Abs(space.Ems) > 0.001f)
                {
                    ui.Box(id: nextId++)
                        .Width(MathF.Max(1f, MathF.Abs(space.Ems) * fontSize))
                        .Height(1f);
                }

                break;

            case MathScriptNode script:
                RenderMathScripts(ui, p, script, ref nextId, fontSize, displayStyle);
                break;

            case MathFractionNode fraction:
                RenderMathFraction(ui, p, fraction, ref nextId, fontSize, displayStyle);
                break;

            case MathRootNode root:
                RenderMathRoot(ui, p, root, ref nextId, fontSize, displayStyle);
                break;

            case MathFencedNode fenced:
            {
                var delimiterSize = ContainsTallNode(fenced.Body) ? fontSize * 1.5f : fontSize;
                using (ui.Row(id: nextId++).Gap(1f).ItemsCenter())
                {
                    if (fenced.Open.Length > 0)
                    {
                        ui.Text(fenced.Open, id: nextId++)
                            .Font(ForgeFonts.Code)
                            .FontSize(delimiterSize)
                            .TextColor(p.TextPrimary);
                    }

                    RenderMathInline(ui, p, fenced.Body, ref nextId, fontSize, displayStyle);
                    if (fenced.Close.Length > 0)
                    {
                        ui.Text(fenced.Close, id: nextId++)
                            .Font(ForgeFonts.Code)
                            .FontSize(delimiterSize)
                            .TextColor(p.TextPrimary);
                    }
                }

                break;
            }

            case MathMatrixNode matrix:
                RenderMathMatrix(ui, p, matrix, ref nextId, fontSize);
                break;
        }
    }

    private static bool ContainsTallNode(MathNode node)
    {
        switch (node)
        {
            case MathFractionNode:
            case MathRootNode:
            case MathMatrixNode:
                return true;
            case MathScriptNode script:
                return script.Limits || ContainsTallNode(script.Base);
            case MathFencedNode fenced:
                return ContainsTallNode(fenced.Body);
            case MathRowNode row:
                for (var i = 0; i < row.Items.Count; i++)
                {
                    if (ContainsTallNode(row.Items[i]))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static void RenderMathScripts<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        MathScriptNode script,
        ref long nextId,
        float fontSize,
        bool displayStyle)
        where TMessage : struct
    {
        var small = MathF.Max(9f, fontSize * 0.68f);
        if (script.Limits && displayStyle)
        {
            using (ui.Column(id: nextId++).Gap(0f).ItemsCenter())
            {
                if (script.Sup is not null)
                {
                    RenderMathGroup(ui, p, script.Sup, ref nextId, small, displayStyle: false);
                }

                RenderMathGroup(ui, p, script.Base, ref nextId, fontSize, displayStyle: true);
                if (script.Sub is not null)
                {
                    RenderMathGroup(ui, p, script.Sub, ref nextId, small, displayStyle: false);
                }
            }

            return;
        }

        var itemsJustify = script.Sup is not null && script.Sub is not null
            ? RowJustify.Center
            : script.Sup is not null
                ? RowJustify.Start
                : RowJustify.End;
        var row = ui.Row(id: nextId++).Gap(1f);
        if (itemsJustify == RowJustify.Center)
        {
            row.ItemsCenter();
        }
        else if (itemsJustify == RowJustify.Start)
        {
            row.ItemsStart();
        }
        else
        {
            row.ItemsEnd();
        }

        using (row)
        {
            RenderMathInline(ui, p, script.Base, ref nextId, fontSize, displayStyle);
            if (script.Sup is not null || script.Sub is not null)
            {
                using (ui.Column(id: nextId++).Gap(0f).ItemsStart())
                {
                    if (script.Sup is not null)
                    {
                        RenderMathGroup(ui, p, script.Sup, ref nextId, small, displayStyle: false);
                    }

                    if (script.Sub is not null)
                    {
                        RenderMathGroup(ui, p, script.Sub, ref nextId, small, displayStyle: false);
                    }
                }
            }
        }
    }

    private enum RowJustify : byte
    {
        Start,
        Center,
        End,
    }

    private static void RenderMathFraction<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        MathFractionNode fraction,
        ref long nextId,
        float fontSize,
        bool displayStyle)
        where TMessage : struct
    {
        var childSize = MathF.Max(9f, fontSize * (displayStyle ? 0.92f : 0.82f));
        using (ui.Column(id: nextId++).Gap(2f).ItemsCenter().PadX(2f))
        {
            RenderMathGroup(ui, p, fraction.Numerator, ref nextId, childSize, displayStyle: false);
            ui.Box(id: nextId++)
                .FillWidth()
                .MinWidth(24f)
                .Height(1f)
                .Fill(p.TextPrimary);
            RenderMathGroup(ui, p, fraction.Denominator, ref nextId, childSize, displayStyle: false);
        }
    }

    private static void RenderMathRoot<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        MathRootNode root,
        ref long nextId,
        float fontSize,
        bool displayStyle)
        where TMessage : struct
    {
        var small = MathF.Max(9f, fontSize * 0.62f);
        using (ui.Row(id: nextId++).Gap(2f).ItemsEnd())
        {
            if (root.Index is not null)
            {
                using (ui.Column(id: nextId++).ItemsStart().Gap(0f))
                {
                    RenderMathGroup(ui, p, root.Index, ref nextId, small, displayStyle: false);
                    ui.Box(id: nextId++).Height(fontSize * 0.5f).Width(1f);
                }
            }

            ui.Text("√", id: nextId++)
                .Font(ForgeFonts.Code)
                .FontSize(fontSize * 1.15f)
                .TextColor(p.TextPrimary);
            using (ui.Column(id: nextId++).Gap(1f).ItemsStart())
            {
                ui.Box(id: nextId++)
                    .FillWidth()
                    .Height(1f)
                    .Fill(p.TextPrimary);
                RenderMathGroup(ui, p, root.Body, ref nextId, fontSize, displayStyle);
            }
        }
    }

    private static void RenderMathMatrix<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        MathMatrixNode matrix,
        ref long nextId,
        float fontSize)
        where TMessage : struct
    {
        var rowCount = Math.Max(1, matrix.Rows.Count);
        var delimiterSize = fontSize * MathF.Min(3.2f, 1.15f * rowCount);
        var braceHeight = MathF.Max(fontSize * 1.4f, rowCount * fontSize * 1.45f);
        var braceWidth = braceHeight * (16f / 100f);
        var cellSize = matrix.Cases ? fontSize : MathF.Max(9f, fontSize * 0.95f);
        using (ui.Row(id: nextId++).Gap(6f).ItemsCenter().Justify(Justify.Center))
        {
            if (matrix.Open.Length > 0)
            {
                if (matrix.Open == "{")
                {
                    ui.Icon(LeftBraceGlyph, id: nextId++)
                        .Size(braceWidth, braceHeight)
                        .TextColor(p.TextPrimary)
                        .Decorative();
                }
                else
                {
                    ui.Text(matrix.Open, id: nextId++)
                        .Font(ForgeFonts.UiRegular)
                        .FontSize(delimiterSize)
                        .TextColor(p.TextPrimary);
                }
            }

            using (ui.Column(id: nextId++).Gap(4f).ItemsStart())
            {
                for (var r = 0; r < matrix.Rows.Count; r++)
                {
                    var cells = matrix.Rows[r];
                    using (ui.Row(id: nextId++).Gap(14f).ItemsCenter())
                    {
                        for (var c = 0; c < cells.Count; c++)
                        {
                            RenderMathGroup(ui, p, cells[c], ref nextId, cellSize, displayStyle: false);
                        }
                    }
                }
            }

            if (matrix.Close.Length > 0)
            {
                if (matrix.Close == "}")
                {
                    ui.Icon(RightBraceGlyph, id: nextId++)
                        .Size(braceWidth, braceHeight)
                        .TextColor(p.TextPrimary)
                        .Decorative();
                }
                else
                {
                    ui.Text(matrix.Close, id: nextId++)
                        .Font(ForgeFonts.UiRegular)
                        .FontSize(delimiterSize)
                        .TextColor(p.TextPrimary);
                }
            }
        }
    }
}
