using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Forge.App.Services;

/// <summary>
/// Rewrites a Mermaider SVG into the plain SVG Svg.Skia parses, in one pass over its text.
/// <para>The colour half: Svg.Skia (4.9.1) understands the custom properties Mermaider emits (<c>var(--surface)</c>, nested
/// fallbacks, a <c>&lt;style&gt;</c> block) but not CSS Color 5's <c>color-mix()</c>: it paints such a fill black. Mermaider
/// derives most node fills and strokes with exactly that function, so the diamond of a flowchart would come out a black box
/// with the label on top of it. Every <c>color-mix()</c> is replaced with the colour it mixes, computed from the palette
/// written into the SVG root and the style block's own declarations (the database shape's fills mix the internal
/// <c>--_line</c>, which exists only there; a cycle of declarations is cut off by the nesting limit); an operand that is not
/// one of the forms Mermaider emits fails the render instead of producing a wrong picture.</para>
/// <para>The CSS half: each paint attribute's <c>var()</c> is replaced with its value (a colour, or a <c>px</c> font size),
/// and the <c>&lt;style&gt;</c> block is dropped once nothing needs it any more. The <c>font-family</c> rules Mermaider
/// writes become a <c>font-family</c> attribute on each <c>&lt;text&gt;</c> (the palette's interface family, or its code
/// family for <c>class="mono"</c>): the five-name fallback list Mermaider emits is probed one family at a time by Svg.Skia
/// for every label, which is where most of a diagram's parse time went.</para>
/// </summary>
internal static class MermaidSvgColors
{
    private const string Marker = "color-mix(";

    private const string VarMarker = "var(";

    /// <summary>
    /// The nesting ceiling for one operand: every <c>var()</c> step into a style-block declaration or its fallback costs a
    /// level, so a cycle of declarations is cut off with a failure instead of recursing forever. Root mixes sit at level 0;
    /// the deepest chain Mermaider emits is four.
    /// </summary>
    private const int MaxFallbackDepth = 12;

    /// <summary>
    /// Rewrites <paramref name="svg"/> into concrete values before Svg.Skia parses it. Returns false with a
    /// human-readable <paramref name="problem"/> when something cannot be resolved, so the caller can show the source and
    /// the error rather than a black diagram.
    /// </summary>
    internal static bool TryResolve(
        string svg,
        MermaidPalette palette,
        out string resolved,
        [NotNullWhen(false)] out string? problem)
    {
        ArgumentNullException.ThrowIfNull(svg);
        if (svg.IndexOf(Marker, StringComparison.Ordinal) < 0 &&
            svg.IndexOf(VarMarker, StringComparison.Ordinal) < 0 &&
            svg.IndexOf("<style", StringComparison.OrdinalIgnoreCase) < 0)
        {
            resolved = svg;
            problem = null;
            return true;
        }

        // The palette first, then the style block's own custom-property declarations (--_text and friends), kept as raw
        // text: a mix or a var() that references one resolves its value through the same evaluators. A palette entry wins
        // over a declaration of the same name - the cascade the renderer itself honours when it writes both.
        var variables = palette.Variables();
        var styles = new List<(int Start, int End)>();
        if (!TryReadStyles(svg, variables, styles, out problem))
        {
            resolved = svg;
            return false;
        }

        var builder = new StringBuilder(svg.Length + 64);
        var position = 0;
        var styleIndex = 0;
        while (position < svg.Length)
        {
            var open = svg.IndexOf('<', position);
            if (open < 0)
            {
                builder.Append(svg, position, svg.Length - position);
                break;
            }

            if (styleIndex < styles.Count && open == styles[styleIndex].Start)
            {
                // The style block has been read into the variables; nothing in it is left for the parsed SVG to use.
                builder.Append(svg, position, open - position);
                position = styles[styleIndex].End;
                styleIndex++;
                continue;
            }

            builder.Append(svg, position, open - position);
            var close = FindTagEnd(svg, open);
            if (close < 0)
            {
                builder.Append(svg, open, svg.Length - open);
                break;
            }

            // Only a tag's paint attribute values are rewritten; a label that happens to spell "color-mix(" or "var(" is
            // text and must reach the picture unchanged.
            if (!TryRewriteTag(svg, open, close, variables, palette, builder, out problem))
            {
                resolved = svg;
                return false;
            }

            position = close + 1;
        }

        resolved = builder.ToString();
        problem = null;
        return true;
    }

    /// <summary>
    /// Finds every <c>&lt;style&gt;</c> block, validates the two rules Mermaider writes, reads its custom properties into
    /// <paramref name="variables"/> and returns the spans the rewrite drops. Anything else in the block fails: a rule this
    /// pass drops without understanding would change how the diagram paints.
    /// </summary>
    private static bool TryReadStyles(
        string svg,
        Dictionary<string, string> variables,
        List<(int Start, int End)> spans,
        [NotNullWhen(false)] out string? problem)
    {
        var search = 0;
        while (true)
        {
            var open = svg.IndexOf("<style", search, StringComparison.OrdinalIgnoreCase);
            if (open < 0)
            {
                problem = null;
                return true;
            }

            var after = open + 6;
            search = after;
            if (after >= svg.Length || !(char.IsWhiteSpace(svg[after]) || svg[after] == '>'))
            {
                continue;
            }

            var openEnd = svg.IndexOf('>', after);
            if (openEnd < 0)
            {
                problem = "unterminated style element";
                return false;
            }

            if (svg.AsSpan(after, openEnd - after).Trim().Length != 0)
            {
                problem = "unsupported style element attributes";
                return false;
            }

            var bodyEnd = svg.IndexOf("</style", openEnd, StringComparison.OrdinalIgnoreCase);
            if (bodyEnd < 0)
            {
                problem = "unterminated style element";
                return false;
            }

            var tagEnd = svg.IndexOf('>', bodyEnd);
            if (tagEnd < 0)
            {
                problem = "unterminated style element";
                return false;
            }

            if (!TryParseStyle(svg.AsSpan(openEnd + 1, bodyEnd - openEnd - 1), variables, out problem))
            {
                return false;
            }

            spans.Add((open, tagEnd + 1));
            search = tagEnd + 1;
        }
    }

    /// <summary>
    /// Validates the three rules Mermaider's style block carries: <c>svg</c> declares only custom properties,
    /// <c>text</c> and <c>.mono</c> declare only <c>font-family</c> (their values are replaced by the palette's families).
    /// </summary>
    private static bool TryParseStyle(
        ReadOnlySpan<char> body,
        Dictionary<string, string> variables,
        [NotNullWhen(false)] out string? problem)
    {
        var cursor = 0;
        while (true)
        {
            while (cursor < body.Length && char.IsWhiteSpace(body[cursor]))
            {
                cursor++;
            }

            if (cursor >= body.Length)
            {
                problem = null;
                return true;
            }

            var selectorStart = cursor;
            while (cursor < body.Length && body[cursor] != '{')
            {
                cursor++;
            }

            if (cursor >= body.Length)
            {
                problem = "unterminated style rule";
                return false;
            }

            var selector = body[selectorStart..cursor].Trim();
            var blockStart = cursor + 1;
            var blockEnd = body[blockStart..].IndexOf('}');
            if (blockEnd < 0)
            {
                problem = "unterminated style rule";
                return false;
            }

            var block = body.Slice(blockStart, blockEnd);
            cursor = blockStart + blockEnd + 1;

            if (selector.SequenceEqual("svg".AsSpan()))
            {
                if (!TryReadCustomProperties(block, variables, out problem))
                {
                    return false;
                }
            }
            else if (selector.SequenceEqual("text".AsSpan()) || selector.SequenceEqual(".mono".AsSpan()))
            {
                if (!ValidateFontRule(block, out problem))
                {
                    return false;
                }
            }
            else
            {
                problem = $"unsupported style rule '{selector.ToString()}'";
                return false;
            }
        }
    }

    private static bool TryReadCustomProperties(
        ReadOnlySpan<char> block,
        Dictionary<string, string> variables,
        [NotNullWhen(false)] out string? problem)
    {
        foreach (var declaration in Declarations(block))
        {
            if (!declaration.StartsWith("--", StringComparison.Ordinal))
            {
                problem = $"unsupported style declaration '{declaration}'";
                return false;
            }

            var colon = declaration.IndexOf(':');
            if (colon < 3)
            {
                problem = $"malformed custom property '{declaration}'";
                return false;
            }

            var name = declaration[..colon].Trim();
            var value = declaration[(colon + 1)..].Trim();
            if (value.Length == 0)
            {
                problem = $"empty custom property '{name.ToString()}'";
                return false;
            }

            variables.TryAdd(name.ToString(), value.ToString());
        }

        problem = null;
        return true;
    }

    private static bool ValidateFontRule(ReadOnlySpan<char> block, [NotNullWhen(false)] out string? problem)
    {
        foreach (var declaration in Declarations(block))
        {
            var colon = declaration.IndexOf(':');
            var property = (colon < 0 ? declaration : declaration[..colon]).Trim();
            if (!property.Equals("font-family", StringComparison.OrdinalIgnoreCase))
            {
                problem = $"unsupported style declaration '{declaration}'";
                return false;
            }
        }

        problem = null;
        return true;
    }

    /// <summary>The declarations of one rule block, split at top-level semicolons (a value's parentheses are kept whole).</summary>
    private static List<string> Declarations(ReadOnlySpan<char> block)
    {
        var declarations = new List<string>();
        var depth = 0;
        var from = 0;
        for (var i = 0; i < block.Length; i++)
        {
            var c = block[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (c == ';' && depth == 0)
            {
                Append(declarations, block[from..i]);
                from = i + 1;
            }
        }

        Append(declarations, block[from..]);
        return declarations;

        static void Append(List<string> into, ReadOnlySpan<char> declaration)
        {
            var trimmed = declaration.Trim();
            if (!trimmed.IsEmpty)
            {
                into.Add(trimmed.ToString());
            }
        }
    }

    /// <summary>The index of a tag's closing <c>&gt;</c>, skipping quoted attribute values (a label may hold one).</summary>
    private static int FindTagEnd(string svg, int open)
    {
        var quote = '\0';
        for (var i = open + 1; i < svg.Length; i++)
        {
            var c = svg[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '>')
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Copies one tag into <paramref name="output"/>: paint attributes are rewritten to concrete values, the root
    /// <c>&lt;svg&gt;</c> drops its custom-property <c>style</c> attribute, and a <c>&lt;text&gt;</c> gets the palette's
    /// <c>font-family</c> unless it already carries one.
    /// </summary>
    private static bool TryRewriteTag(
        string svg,
        int open,
        int close,
        IReadOnlyDictionary<string, string> variables,
        MermaidPalette palette,
        StringBuilder output,
        [NotNullWhen(false)] out string? problem)
    {
        if (open + 1 < close && svg[open + 1] is '/' or '!' or '?')
        {
            // A closing tag, a comment or the XML prolog: nothing to resolve inside it.
            output.Append(svg, open, close - open + 1);
            problem = null;
            return true;
        }

        var selfClosing = close > open + 1 && svg[close - 1] == '/';
        var end = selfClosing ? close - 1 : close;
        var cursor = open + 1;
        var nameStart = cursor;
        while (cursor < end && IsNameChar(svg[cursor]))
        {
            cursor++;
        }

        var name = svg.AsSpan(nameStart, cursor - nameStart);
        if (name.IsEmpty)
        {
            problem = "malformed tag";
            return false;
        }

        var isSvgRoot = name.SequenceEqual("svg".AsSpan());
        var isText = name.SequenceEqual("text".AsSpan());
        output.Append('<').Append(name);

        var isMono = false;
        var hasFontFamily = false;
        while (true)
        {
            var whitespaceStart = cursor;
            while (cursor < end && char.IsWhiteSpace(svg[cursor]))
            {
                cursor++;
            }

            if (cursor >= end)
            {
                break;
            }

            if (cursor == whitespaceStart)
            {
                problem = "malformed attribute list";
                return false;
            }

            var attributeStart = cursor;
            while (cursor < end && svg[cursor] is not ('=' or '/' or '"' or '\'') && !char.IsWhiteSpace(svg[cursor]))
            {
                cursor++;
            }

            var attributeName = svg.AsSpan(attributeStart, cursor - attributeStart);
            if (attributeName.IsEmpty || cursor >= end || svg[cursor] != '=')
            {
                problem = "malformed attribute";
                return false;
            }

            cursor++;
            if (cursor >= end || svg[cursor] is not ('"' or '\''))
            {
                problem = "unquoted attribute value";
                return false;
            }

            var quote = svg[cursor++];
            var valueStart = cursor;
            while (cursor < end && svg[cursor] != quote)
            {
                cursor++;
            }

            if (cursor >= end)
            {
                problem = "unterminated attribute value";
                return false;
            }

            var value = svg.AsSpan(valueStart, cursor - valueStart);
            cursor++;

            if (isSvgRoot && attributeName.SequenceEqual("style".AsSpan()) && IsCustomPropertyList(value))
            {
                // The variables inlined above; nothing left for Svg.Skia's CSS pass to resolve.
                continue;
            }

            output.Append(svg, whitespaceStart, attributeStart - whitespaceStart).Append(attributeName).Append('=').Append(quote);
            if (!TryRewriteValue(attributeName, value, variables, output, out problem))
            {
                return false;
            }

            output.Append(quote);
            if (attributeName.SequenceEqual("class".AsSpan()) && ContainsToken(value, "mono"))
            {
                isMono = true;
            }

            if (attributeName.SequenceEqual("font-family".AsSpan()))
            {
                hasFontFamily = true;
            }
        }

        if (isText && !hasFontFamily)
        {
            output.Append(" font-family=\"").Append(EscapeAttribute(isMono ? palette.MonoFont : palette.Font)).Append('"');
        }

        output.Append(selfClosing ? " />" : ">");
        problem = null;
        return true;
    }

    /// <summary>Rewrites one paint attribute: a colour for <c>fill</c>/<c>stroke</c>, a length for <c>font-size</c>.</summary>
    private static bool TryRewriteValue(
        ReadOnlySpan<char> attributeName,
        ReadOnlySpan<char> value,
        IReadOnlyDictionary<string, string> variables,
        StringBuilder output,
        [NotNullWhen(false)] out string? problem)
    {
        problem = null;
        if (value.IndexOf(Marker, StringComparison.Ordinal) < 0 && value.IndexOf(VarMarker, StringComparison.Ordinal) < 0)
        {
            output.Append(value);
            return true;
        }

        if (attributeName.SequenceEqual("fill".AsSpan()) || attributeName.SequenceEqual("stroke".AsSpan()))
        {
            if (!TryResolveColor(value.Trim(), variables, 0, out var color, out problem))
            {
                return false;
            }

            output.Append(FormatHex(color));
            return true;
        }

        if (attributeName.SequenceEqual("font-size".AsSpan()))
        {
            if (!TryResolveLength(value.Trim(), variables, 0, out var length, out problem))
            {
                return false;
            }

            output.Append(length);
            return true;
        }

        if (attributeName.StartsWith("data-", StringComparison.Ordinal) || attributeName.StartsWith("aria-", StringComparison.Ordinal))
        {
            // Metadata, not paint: a label that spells "var(" or "color-mix(" is text and passes through unchanged.
            output.Append(value);
            return true;
        }

        problem = $"unsupported attribute '{attributeName.ToString()}' with a CSS variable";
        return false;
    }

    /// <summary>
    /// A length value: a literal (<c>12px</c>, <c>1em</c>, <c>50%</c>) or a <c>var()</c> that reaches one through the style
    /// block's declarations, with the same nesting ceiling as a colour.
    /// </summary>
    private static bool TryResolveLength(
        ReadOnlySpan<char> text,
        IReadOnlyDictionary<string, string> variables,
        int depth,
        out string length,
        [NotNullWhen(false)] out string? problem)
    {
        length = string.Empty;
        if (text.StartsWith(VarMarker, StringComparison.Ordinal) && text[^1] == ')')
        {
            if (depth >= MaxFallbackDepth)
            {
                problem = "var() references nest too deep";
                return false;
            }

            var inner = text[4..^1];
            var comma = IndexOfTopLevel(inner, ',');
            var name = (comma < 0 ? inner : inner[..comma]).Trim();
            if (variables.TryGetValue(name.ToString(), out var raw))
            {
                return TryResolveLength(raw, variables, depth + 1, out length, out problem);
            }

            if (comma < 0)
            {
                problem = $"unknown variable {name.ToString()}";
                return false;
            }

            return TryResolveLength(inner[(comma + 1)..].Trim(), variables, depth + 1, out length, out problem);
        }

        if (!IsLength(text))
        {
            problem = "not a length";
            return false;
        }

        length = text.ToString();
        problem = null;
        return true;
    }

    private static bool IsLength(ReadOnlySpan<char> text)
    {
        var digits = 0;
        while (digits < text.Length && char.IsAsciiDigit(text[digits]))
        {
            digits++;
        }

        var cursor = digits;
        if (cursor < text.Length && text[cursor] == '.')
        {
            cursor++;
            while (cursor < text.Length && char.IsAsciiDigit(text[cursor]))
            {
                cursor++;
            }
        }

        if (digits == 0 || cursor == text.Length)
        {
            return false;
        }

        for (var i = cursor; i < text.Length; i++)
        {
            if (!char.IsAsciiLetter(text[i]) && text[i] != '%')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True when every declaration is a custom property (<c>--name: value</c>) and there is at least one.</summary>
    private static bool IsCustomPropertyList(ReadOnlySpan<char> style)
    {
        var count = 0;
        var depth = 0;
        var from = 0;
        for (var i = 0; i <= style.Length; i++)
        {
            if (i < style.Length)
            {
                var c = style[i];
                if (c == '(')
                {
                    depth++;
                    continue;
                }

                if (c == ')')
                {
                    depth--;
                    continue;
                }

                if (c != ';' || depth != 0)
                {
                    continue;
                }
            }

            var declaration = style[from..Math.Min(i, style.Length)].Trim();
            if (!declaration.IsEmpty)
            {
                if (!declaration.StartsWith("--", StringComparison.Ordinal) || declaration.IndexOf(':') < 3)
                {
                    return false;
                }

                count++;
            }

            from = i + 1;
        }

        return count > 0;
    }

    private static bool ContainsToken(ReadOnlySpan<char> value, string token)
    {
        foreach (var range in value.Split(' '))
        {
            if (value[range].SequenceEqual(token.AsSpan()))
            {
                return true;
            }
        }

        return false;
    }

    private static string EscapeAttribute(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal);

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or ':' or '.';

    /// <summary>Evaluates the inside of a <c>color-mix(</c> … <c>)</c>; the two-colour sRGB form is the only one Mermaider emits.</summary>
    internal static bool TryEvaluate(
        ReadOnlySpan<char> expression,
        IReadOnlyDictionary<string, string> variables,
        int depth,
        out string hex,
        [NotNullWhen(false)] out string? problem)
    {
        hex = string.Empty;
        var parts = SplitTopLevel(expression, ',');
        if (parts.Count != 3 || !TrimmedEquals(parts[0], "in srgb"))
        {
            problem = "only color-mix(in srgb, A, B) is supported";
            return false;
        }

        if (!TryResolveOperand(parts[1], variables, depth, out var first, out var firstWeight, out problem) ||
            !TryResolveOperand(parts[2], variables, depth, out var second, out var secondWeight, out problem))
        {
            return false;
        }

        // CSS color-mix: an omitted percentage is 100% minus the other, both omitted are 50/50, and a sum below 100%
        // keeps the ratio but multiplies the result's alpha by that sum.
        double weight1;
        double weight2;
        if (firstWeight is null && secondWeight is null)
        {
            weight1 = 50;
            weight2 = 50;
        }
        else if (firstWeight is { } onlyFirst)
        {
            weight1 = onlyFirst;
            weight2 = secondWeight ?? 100 - onlyFirst;
        }
        else
        {
            weight2 = secondWeight!.Value;
            weight1 = 100 - weight2;
        }

        var total = weight1 + weight2;
        if (!(total > 0))
        {
            problem = "no weight";
            return false;
        }

        var alphaScale = total < 100 ? total / 100 : 1;
        hex = Mix(first, weight1 / total, second, weight2 / total, alphaScale);
        problem = null;
        return true;
    }

    /// <summary>One operand: a colour (hex, <c>var()</c> or a nested mix), optionally followed by a percentage (null when omitted).</summary>
    private static bool TryResolveOperand(
        ReadOnlySpan<char> part,
        IReadOnlyDictionary<string, string> variables,
        int depth,
        out Rgba color,
        out double? weight,
        [NotNullWhen(false)] out string? problem)
    {
        color = default;
        weight = null;

        // A percentage is the last whitespace-separated token, and every space inside var(--a, b) is nested, so only a
        // depth-zero space can separate it.
        var text = part.Trim();
        var percentAt = LastTopLevelSpace(text);
        if (percentAt > 0)
        {
            var tail = text[(percentAt + 1)..].Trim();
            if (tail.EndsWith('%'))
            {
                if (!double.TryParse(tail[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var percentage) ||
                    percentage < 0 || percentage > 100)
                {
                    problem = "bad percentage";
                    return false;
                }

                weight = percentage;
                text = text[..percentAt].Trim();
            }
        }

        return TryResolveColor(text, variables, depth, out color, out problem);
    }

    /// <summary>
    /// A colour operand: <c>#rgb</c>, <c>#rrggbb</c>, <c>#rrggbbaa</c>, a nested <c>color-mix()</c>, or a CSS variable
    /// with an optional fallback. A variable resolves against the palette first and then the style block's own
    /// declarations - either way the value is resolved recursively one level deeper, so a cycle of declarations runs
    /// into the depth limit instead of the stack.
    /// </summary>
    private static bool TryResolveColor(
        ReadOnlySpan<char> text,
        IReadOnlyDictionary<string, string> variables,
        int depth,
        out Rgba color,
        [NotNullWhen(false)] out string? problem)
    {
        color = default;
        if (text.StartsWith("#", StringComparison.Ordinal))
        {
            return TryParseHex(text, out color, out problem);
        }

        // A declaration's value may be a mix outright (--_line-soft and friends). The depth check here is what cuts a
        // cycle of declarations that mix each other.
        if (text.StartsWith(Marker, StringComparison.Ordinal) && text[^1] == ')')
        {
            if (depth >= MaxFallbackDepth)
            {
                problem = "colour operands nest too deep";
                return false;
            }

            if (!TryEvaluate(text[Marker.Length..^1], variables, depth + 1, out var nested, out problem))
            {
                return false;
            }

            return TryParseHex(nested, out color, out problem);
        }

        if (!text.StartsWith(VarMarker, StringComparison.Ordinal) || text[^1] != ')')
        {
            problem = "operand is neither a hex colour nor var()";
            return false;
        }

        if (depth >= MaxFallbackDepth)
        {
            problem = "var() references nest too deep";
            return false;
        }

        var inner = text[4..^1];
        var comma = IndexOfTopLevel(inner, ',');
        var name = (comma < 0 ? inner : inner[..comma]).Trim();
        if (variables.TryGetValue(name.ToString(), out var value))
        {
            // A palette entry holds a hex string; a style-block declaration holds its raw value. Both go through the
            // same recursive resolve, so neither needs a special case.
            return TryResolveColor(value, variables, depth + 1, out color, out problem);
        }

        if (comma < 0)
        {
            problem = $"unknown variable {name.ToString()}";
            return false;
        }

        return TryResolveColor(inner[(comma + 1)..].Trim(), variables, depth + 1, out color, out problem);
    }

    private static bool TryParseHex(ReadOnlySpan<char> text, out Rgba color, [NotNullWhen(false)] out string? problem)
    {
        color = default;
        if (!text.StartsWith("#", StringComparison.Ordinal))
        {
            problem = "not a hex colour";
            return false;
        }

        var digits = text[1..];
        if (digits.Length is not (3 or 6 or 8) || !uint.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
        {
            problem = "bad hex colour";
            return false;
        }

        if (digits.Length == 3)
        {
            color = new Rgba(Digit(digits[0]) * 17, Digit(digits[1]) * 17, Digit(digits[2]) * 17, 255);
            problem = null;
            return true;
        }

        if (!byte.TryParse(digits[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(digits[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(digits[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            problem = "bad hex colour";
            return false;
        }

        var a = (byte)255;
        if (digits.Length == 8 && !byte.TryParse(digits[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a))
        {
            problem = "bad hex colour";
            return false;
        }

        color = new Rgba(r, g, b, a);
        problem = null;
        return true;

        static int Digit(char c) => c is >= '0' and <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;
    }

    /// <summary>
    /// The CSS colour a fully transparent mix produces. Not a palette entry — it is the absence of colour, and it has to be
    /// spelled as a value here because Svg.Skia has no notion of <c>none</c> for a fill.
    /// </summary>
    private const string TransparentMix = "#00000000";

    /// <summary>CSS <c>color-mix</c> in sRGB: premultiplied by alpha, so a translucent input darkens the result, not the weights.</summary>
    private static string Mix(Rgba first, double firstWeight, Rgba second, double secondWeight, double alphaScale)
    {
        var alpha1 = first.A / 255d;
        var alpha2 = second.A / 255d;

        // The channels are divided by the mixed alpha before the sum < 100% scaling: scaling the alpha is what the CSS
        // normalization adds on top of the mix, not part of the weight the premultiplied channels are divided by.
        var mixedAlpha = alpha1 * firstWeight + alpha2 * secondWeight;
        var alpha = mixedAlpha * alphaScale;
        if (mixedAlpha <= 0 || alpha <= 0)
        {
            return TransparentMix;
        }

        var r = (first.R * alpha1 * firstWeight + second.R * alpha2 * secondWeight) / mixedAlpha;
        var g = (first.G * alpha1 * firstWeight + second.G * alpha2 * secondWeight) / mixedAlpha;
        var b = (first.B * alpha1 * firstWeight + second.B * alpha2 * secondWeight) / mixedAlpha;
        var a = (int)Math.Round(alpha * 255, MidpointRounding.AwayFromZero);
        return FormatHex(new Rgba(Byte(r), Byte(g), Byte(b), a >= 255 ? 255 : a));

        static int Byte(double value) => Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 0, 255);
    }

    private static string FormatHex(Rgba color) => color.A >= 255
        ? string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}")
        : string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}{color.A:X2}");

    private static List<string> SplitTopLevel(ReadOnlySpan<char> text, char separator)
    {
        var parts = new List<string>(3);
        var depth = 0;
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (c == separator && depth == 0)
            {
                parts.Add(text[from..i].ToString());
                from = i + 1;
            }
        }

        parts.Add(text[from..].ToString());
        return parts;
    }

    private static int IndexOfTopLevel(ReadOnlySpan<char> text, char target)
    {
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (c == target && depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static int LastTopLevelSpace(ReadOnlySpan<char> text)
    {
        var depth = 0;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            var c = text[i];
            if (c == ')')
            {
                depth++;
            }
            else if (c == '(')
            {
                depth--;
            }
            else if (char.IsWhiteSpace(c) && depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TrimmedEquals(ReadOnlySpan<char> text, string expected) =>
        text.Trim().Equals(expected, StringComparison.OrdinalIgnoreCase);

    private readonly record struct Rgba(int R, int G, int B, int A);
}
