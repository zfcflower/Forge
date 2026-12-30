using System.Text;
using CushtyUI;
using CushtyUI.Platform;

namespace Forge.UI.Cushty;

/// <summary>
/// Allocation-efficient TeX/LaTeX math preprocessor and native CushtyUI display-formula renderer.
/// Inline <c>$...$</c> formulas are converted to crisp Unicode mathematical typography at mutation/parse time;
/// display <c>$$...$$</c> and fenced <c>math</c>/<c>latex</c>/<c>tex</c> blocks are rendered natively with
/// stacked fraction bars and zero per-frame heap allocations.
/// </summary>
public static partial class ForgeMath
{
    private static readonly (string Command, string Glyph)[] SymbolMap =
    [
        ("\\Leftrightarrow", "⇔"),
        ("\\leftrightarrow", "↔"),
        ("\\Rightarrow", "⇒"),
        ("\\rightarrow", "→"),
        ("\\Leftarrow", "⇐"),
        ("\\leftarrow", "←"),
        ("\\mapsto", "↦"),
        ("\\to", "→"),
        ("\\infty", "∞"),
        ("\\approx", "≈"),
        ("\\equiv", "≡"),
        ("\\propto", "∝"),
        ("\\neq", "≠"),
        ("\\ne", "≠"),
        ("\\leq", "≤"),
        ("\\le", "≤"),
        ("\\geq", "≥"),
        ("\\ge", "≥"),
        ("\\ll", "≪"),
        ("\\gg", "≫"),
        ("\\pm", "±"),
        ("\\mp", "∓"),
        ("\\times", "×"),
        ("\\div", "÷"),
        ("\\cdot", "·"),
        ("\\circ", "∘"),
        ("\\oplus", "⊕"),
        ("\\otimes", "⊗"),
        ("\\sum", "∑"),
        ("\\prod", "∏"),
        ("\\int", "∫"),
        ("\\oint", "∮"),
        ("\\partial", "∂"),
        ("\\nabla", "∇"),
        ("\\forall", "∀"),
        ("\\exists", "∃"),
        ("\\emptyset", "∅"),
        ("\\varnothing", "∅"),
        ("\\notin", "∉"),
        ("\\in", "∈"),
        ("\\subseteq", "⊆"),
        ("\\supseteq", "⊇"),
        ("\\subset", "⊂"),
        ("\\supset", "⊃"),
        ("\\cup", "∪"),
        ("\\cap", "∩"),
        ("\\land", "∧"),
        ("\\lor", "∨"),
        ("\\neg", "¬"),
        ("\\implies", "⇒"),
        ("\\iff", "⇔"),
        ("\\ldots", "…"),
        ("\\cdots", "⋯"),
        ("\\dots", "…"),
        ("\\degree", "°"),
        ("\\angle", "∠"),
        ("\\perp", "⊥"),
        ("\\parallel", "∥"),
        ("\\top", "⊤"),
        ("\\bot", "⊥"),
        ("\\lVert", "‖"),
        ("\\rVert", "‖"),
        ("\\Vert", "‖"),
        ("\\vert", "|"),
        ("\\nparallel", "∦"),
        ("\\nmid", "∤"),
        ("\\vdash", "⊢"),
        ("\\dashv", "⊣"),
        ("\\models", "⊨"),
        ("\\vDash", "⊨"),
        ("\\nvdash", "⊬"),
        ("\\nvDash", "⊭"),
        ("\\trianglelefteq", "⊴"),
        ("\\trianglerighteq", "⊵"),
        ("\\triangleleft", "◁"),
        ("\\triangleright", "▷"),
        ("\\bigtriangleup", "△"),
        ("\\bigtriangledown", "▽"),
        ("\\odot", "⊙"),
        ("\\ominus", "⊖"),
        ("\\oslash", "⊘"),
        ("\\sqcup", "⊔"),
        ("\\sqcap", "⊓"),
        ("\\uplus", "⊎"),
        ("\\wr", "≀"),
        ("\\amalg", "⨿"),
        ("\\diamond", "⋄"),
        ("\\bigcirc", "◯"),
        ("\\prec", "≺"),
        ("\\succ", "≻"),
        ("\\preceq", "⪯"),
        ("\\succeq", "⪰"),
        ("\\asymp", "≍"),
        ("\\doteq", "≐"),
        ("\\lesssim", "≲"),
        ("\\gtrsim", "≳"),
        ("\\nless", "≮"),
        ("\\ngtr", "≯"),
        ("\\nleq", "≰"),
        ("\\ngeq", "≱"),
        ("\\nsubset", "⊄"),
        ("\\nsupset", "⊅"),
        ("\\nsubseteq", "⊈"),
        ("\\nsupseteq", "⊉"),
        ("\\colon", ":"),
        ("\\beth", "ℶ"),
        ("\\gimel", "ℷ"),
        ("\\daleth", "ℸ"),
        ("\\hslash", "ℏ"),
        ("\\imath", "ı"),
        ("\\jmath", "ȷ"),
        ("\\square", "□"),
        ("\\blacksquare", "■"),
        ("\\lozenge", "◊"),
        ("\\clubsuit", "♣"),
        ("\\diamondsuit", "♢"),
        ("\\heartsuit", "♡"),
        ("\\spadesuit", "♠"),
        ("\\flat", "♭"),
        ("\\natural", "♮"),
        ("\\sharp", "♯"),
        ("\\checkmark", "✓"),
        ("\\complement", "∁"),
        ("\\wp", "℘"),
        ("\\bowtie", "⋈"),
        ("\\Join", "⋈"),
        ("\\smile", "⌣"),
        ("\\frown", "⌢"),
        ("\\ulcorner", "⌜"),
        ("\\urcorner", "⌝"),
        ("\\llcorner", "⌞"),
        ("\\lrcorner", "⌟"),
        ("\\nleftarrow", "↚"),
        ("\\nrightarrow", "↛"),
        ("\\twoheadrightarrow", "↠"),
        ("\\hookrightarrow", "↪"),
        ("\\hookleftarrow", "↩"),
        ("\\rightsquigarrow", "⇝"),
        ("\\leadsto", "⇝"),
        ("\\longleftarrow", "⟵"),
        ("\\longrightarrow", "⟶"),
        ("\\longleftrightarrow", "⟷"),
        ("\\Longrightarrow", "⟹"),
        ("\\Longleftarrow", "⟸"),
        ("\\Longleftrightarrow", "⟺"),
        ("\\updownarrow", "↕"),
        ("\\Updownarrow", "⇕"),
        ("\\Uparrow", "⇑"),
        ("\\Downarrow", "⇓"),
        ("\\nearrow", "↗"),
        ("\\searrow", "↘"),
        ("\\swarrow", "↙"),
        ("\\nwarrow", "↖"),
        ("\\alpha", "α"),
        ("\\beta", "β"),
        ("\\gamma", "γ"),
        ("\\delta", "δ"),
        ("\\varepsilon", "ε"),
        ("\\epsilon", "ε"),
        ("\\zeta", "ζ"),
        ("\\eta", "η"),
        ("\\theta", "θ"),
        ("\\iota", "ι"),
        ("\\kappa", "κ"),
        ("\\lambda", "λ"),
        ("\\mu", "μ"),
        ("\\nu", "ν"),
        ("\\xi", "ξ"),
        ("\\pi", "π"),
        ("\\rho", "ρ"),
        ("\\sigma", "σ"),
        ("\\tau", "τ"),
        ("\\upsilon", "υ"),
        ("\\varphi", "φ"),
        ("\\phi", "φ"),
        ("\\chi", "χ"),
        ("\\psi", "ψ"),
        ("\\omega", "ω"),
        ("\\Gamma", "Γ"),
        ("\\Delta", "Δ"),
        ("\\Theta", "Θ"),
        ("\\Lambda", "Λ"),
        ("\\Xi", "Ξ"),
        ("\\Pi", "Π"),
        ("\\Sigma", "Σ"),
        ("\\Phi", "Φ"),
        ("\\Psi", "Ψ"),
        ("\\Omega", "Ω"),
        ("\\mathbb{R}", "ℝ"),
        ("\\mathbb{N}", "ℕ"),
        ("\\mathbb{Z}", "ℤ"),
        ("\\mathbb{Q}", "ℚ"),
        ("\\mathbb{C}", "ℂ"),
        ("\\arcsin", "arcsin"),
        ("\\arccos", "arccos"),
        ("\\arctan", "arctan"),
        ("\\sinh", "sinh"),
        ("\\cosh", "cosh"),
        ("\\tanh", "tanh"),
        ("\\sin", "sin"),
        ("\\cos", "cos"),
        ("\\tan", "tan"),
        ("\\cot", "cot"),
        ("\\sec", "sec"),
        ("\\csc", "csc"),
        ("\\log", "log"),
        ("\\ln", "ln"),
        ("\\exp", "exp"),
        ("\\lim", "lim"),
        ("\\max", "max"),
        ("\\min", "min"),
        ("\\sup", "sup"),
        ("\\inf", "inf"),
        ("\\arg", "arg\u2009"),
        ("\\det", "det"),
        ("\\dim", "dim"),
        ("\\gcd", "gcd"),
        ("\\mod", "mod"),
        ("\\hom", "hom"),
        ("\\ker", "ker"),
        ("\\Pr", "Pr"),
        ("\\sgn", "sgn"),
        ("\\tr", "tr"),
        ("\\diag", "diag"),
        ("\\rank", "rank"),
        ("\\span", "span"),
        ("\\var", "var"),
        ("\\cov", "cov"),
        ("\\corr", "corr"),
        ("\\median", "median"),
        ("\\lg", "lg"),
        ("\\simeq", "≃"),
        ("\\cong", "≅"),
        ("\\sim", "∼"),
        ("\\triangleq", "≜"),
        ("\\coloneqq", "≔"),
        ("\\langle", "⟨"),
        ("\\rangle", "⟩"),
        ("\\lfloor", "⌊"),
        ("\\rfloor", "⌋"),
        ("\\lceil", "⌈"),
        ("\\rceil", "⌉"),
        ("\\setminus", "∖"),
        ("\\mid", "∣"),
        ("\\star", "⋆"),
        ("\\bullet", "•"),
        ("\\dagger", "†"),
        ("\\left(", "("),
        ("\\right)", ")"),
        ("\\left[", "["),
        ("\\right]", "]"),
        ("\\left\\{", "{"),
        ("\\right\\}", "}"),
        ("\\left|", "|"),
        ("\\right|", "|"),
        ("\\left.", ""),
        ("\\right.", ""),
        ("\\,", " "),
        ("\\:", " "),
        ("\\;", " "),
        ("\\!", ""),
        ("\\ ", " "),
        ("\\|", "‖"),
        ("\\quad", "  "),
        ("\\qquad", "    "),
    ];

    /// <summary>
    /// Pre-processes Markdown text once at parse/mutation time:
    /// - Converts display <c>$$...$$</c> outside fenced code blocks into fenced <c>```math</c> blocks.
    /// - Converts inline <c>$...$</c> (matching legacy <c>MarkdownBlockParser.TryMath</c> currency-safe rules)
    ///   into crisp Unicode mathematical typography.
    /// </summary>
    public static bool ContainsMathDelimiters(string text) =>
        !string.IsNullOrEmpty(text) &&
        (text.Contains('$', StringComparison.Ordinal) ||
         text.Contains("\\(", StringComparison.Ordinal) ||
         text.Contains("\\[", StringComparison.Ordinal));

    public static string PreprocessMarkdownForMath(string markdown)
    {
        if (string.IsNullOrEmpty(markdown) ||
            (!markdown.Contains('$') &&
             !markdown.Contains("\\(", StringComparison.Ordinal) &&
             !markdown.Contains("\\[", StringComparison.Ordinal)))
        {
            return markdown;
        }

        var sb = new StringBuilder(markdown.Length + 32);
        var len = markdown.Length;
        var i = 0;
        var inFence = false;
        var fenceChar = '\0';
        var fenceLen = 0;
        var atLineStart = true;

        while (i < len)
        {
            if (atLineStart)
            {
                var j = i;
                while (j < len && markdown[j] == ' ' && j - i < 3)
                {
                    j++;
                }

                if (j < len && (markdown[j] == '`' || markdown[j] == '~'))
                {
                    var fch = markdown[j];
                    var runEnd = j;
                    while (runEnd < len && markdown[runEnd] == fch)
                    {
                        runEnd++;
                    }

                    var runLen = runEnd - j;
                    if (runLen >= 3)
                    {
                        if (!inFence)
                        {
                            inFence = true;
                            fenceChar = fch;
                            fenceLen = runLen;
                        }
                        else if (fch == fenceChar && runLen >= fenceLen)
                        {
                            inFence = false;
                            fenceChar = '\0';
                            fenceLen = 0;
                        }

                        var nl = markdown.IndexOf('\n', runEnd);
                        if (nl < 0)
                        {
                            sb.Append(markdown, i, len - i);
                            break;
                        }

                        sb.Append(markdown, i, nl - i + 1);
                        i = nl + 1;
                        atLineStart = true;
                        continue;
                    }
                }
            }

            if (inFence)
            {
                var ch = markdown[i++];
                sb.Append(ch);
                atLineStart = ch == '\n';
                continue;
            }

            // Skip inline code spans `...` / ``...``
            if (markdown[i] == '`')
            {
                var tickEnd = i;
                while (tickEnd < len && markdown[tickEnd] == '`')
                {
                    tickEnd++;
                }

                var tickCount = tickEnd - i;
                var closeTick = FindClosingBacktickRun(markdown, tickEnd, tickCount);
                if (closeTick > i)
                {
                    sb.Append(markdown, i, closeTick + tickCount - i);
                    i = closeTick + tickCount;
                    atLineStart = false;
                    continue;
                }
            }

            // Escaped \\ or \$
            if (markdown[i] == '\\' && i + 1 < len && (markdown[i + 1] == '\\' || markdown[i + 1] == '$'))
            {
                sb.Append(markdown, i, 2);
                i += 2;
                atLineStart = false;
                continue;
            }

            // Display math \[...\]
            if (markdown[i] == '\\' && i + 1 < len && markdown[i + 1] == '[')
            {
                var close = FindBracketMathClose(markdown, i + 2);
                if (close > i + 2)
                {
                    var expr = markdown.Substring(i + 2, close - (i + 2)).Trim();
                    if (expr.Length > 0)
                    {
                        if (sb.Length > 0 && sb[^1] != '\n')
                        {
                            sb.Append('\n');
                        }

                        sb.Append("```math\n").Append(expr).Append("\n```\n");
                        i = close + 2;
                        atLineStart = true;
                        continue;
                    }
                }
            }

            // Inline math \(...\)
            if (markdown[i] == '\\' && i + 1 < len && markdown[i + 1] == '(')
            {
                var close = FindParenMathClose(markdown, i + 2);
                if (close > i + 2)
                {
                    var inner = markdown.AsSpan(i + 2, close - (i + 2)).Trim();
                    if (!inner.IsEmpty)
                    {
                        AppendFormattedTeX(inner, sb);
                        i = close + 2;
                        atLineStart = false;
                        continue;
                    }
                }
            }

            // Display math $$...$$
            if (markdown[i] == '$' && i + 1 < len && markdown[i + 1] == '$')
            {
                var close = markdown.IndexOf("$$", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    var expr = markdown.Substring(i + 2, close - (i + 2)).Trim();
                    if (expr.Length > 0)
                    {
                        if (sb.Length > 0 && sb[^1] != '\n')
                        {
                            sb.Append('\n');
                        }

                        sb.Append("```math\n").Append(expr).Append("\n```\n");
                        i = close + 2;
                        atLineStart = true;
                        continue;
                    }
                }
            }

            // Inline math $...$ (legacy rules: non-blank right after opening $, no newline, closing $ not touching letter/digit)
            if (markdown[i] == '$' && i + 1 < len && !char.IsWhiteSpace(markdown[i + 1]) && markdown[i + 1] != '$')
            {
                var close = FindInlineMathClose(markdown, i + 1);
                if (close > i + 1)
                {
                    var inner = markdown.AsSpan(i + 1, close - (i + 1));
                    AppendFormattedTeX(inner, sb);
                    i = close + 1;
                    atLineStart = false;
                    continue;
                }
            }

            var c = markdown[i++];
            sb.Append(c);
            atLineStart = c == '\n';
        }

        return sb.ToString();
    }

    private static int FindInlineMathClose(string s, int start)
    {
        for (var k = start; k < s.Length; k++)
        {
            var ch = s[k];
            if (ch == '\n' || ch == '\r')
            {
                return -1;
            }

            if (ch == '\\' && k + 1 < s.Length)
            {
                k++;
                continue;
            }

            if (ch == '$')
            {
                if (k == start || char.IsWhiteSpace(s[k - 1]))
                {
                    return -1;
                }

                if (k + 1 < s.Length && char.IsLetterOrDigit(s[k + 1]))
                {
                    return -1;
                }

                // Avoid false positives on prose currency ranges like "$5 或 $10" or "$10 to $20":
                // if the span starts with a digit and contains whitespace/non-ASCII without any TeX/math operator, treat as currency.
                if (char.IsDigit(s[start]))
                {
                    var hasMathSignal = false;
                    var hasProseSignal = false;
                    for (var m = start; m < k; m++)
                    {
                        var mc = s[m];
                        if (mc is '\\' or '^' or '_' or '=' or '+' or '-' or '*' or '/' or '<' or '>' or '(' or ')')
                        {
                            hasMathSignal = true;
                            break;
                        }

                        if (char.IsWhiteSpace(mc) || mc > 127)
                        {
                            hasProseSignal = true;
                        }
                    }

                    if (hasProseSignal && !hasMathSignal)
                    {
                        return -1;
                    }
                }

                return k;
            }
        }

        return -1;
    }

    private static int FindClosingBacktickRun(string s, int start, int count)
    {
        var k = start;
        while (k < s.Length)
        {
            if (s[k] == '`')
            {
                var runEnd = k;
                while (runEnd < s.Length && s[runEnd] == '`')
                {
                    runEnd++;
                }

                if (runEnd - k == count)
                {
                    return k;
                }

                k = runEnd;
                continue;
            }

            k++;
        }

        return -1;
    }

    private static int FindBracketMathClose(string s, int start)
    {
        for (var k = start; k + 1 < s.Length; k++)
        {
            if (s[k] == '\\')
            {
                if (s[k + 1] == ']')
                {
                    return k;
                }

                k++;
            }
        }

        return -1;
    }

    private static int FindParenMathClose(string s, int start)
    {
        for (var k = start; k + 1 < s.Length; k++)
        {
            var ch = s[k];
            if (ch == '\n' || ch == '\r')
            {
                return -1;
            }

            if (ch == '\\')
            {
                if (s[k + 1] == ')')
                {
                    return k;
                }

                k++;
            }
        }

        return -1;
    }

    /// <summary>
    /// Renders a fenced <c>math</c>, <c>latex</c>, or <c>tex</c> block natively in CushtyUI with
    /// centered display math styling and stacked fraction support.
    /// </summary>
    public static bool TryRenderMathBlock<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        string? language,
        ReadOnlySpan<char> tex,
        long baseId)
        where TMessage : struct
    {
        if (!string.Equals(language, "math", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(language, "latex", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(language, "tex", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var trimmed = tex.Trim();
        if (trimmed.IsEmpty)
        {
            return false;
        }

        using (ui.Column(id: baseId)
            .FillWidth()
            .Pad(new Edges(12f, 10f, 12f, 10f))
            .Gap(6f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(p.SurfaceSubtle)
            .Border(1f, p.DividerSubtle)
            .ItemsCenter())
        {
            var nextId = baseId + 10L;
            var parsed = GetOrParseDisplayMath(trimmed);
            if (parsed is not null)
            {
                RenderDisplayMath(ui, p, parsed, ref nextId, ForgeMetrics.FontSizeMd);
            }
            else
            {
                Span<char> sharedBuf = stackalloc char[512];
                RenderMathContent(ui, p, trimmed, ref nextId, sharedBuf, ForgeMetrics.FontSizeMd);
            }
        }

        return true;
    }

    private static void RenderMathContent<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ReadOnlySpan<char> tex,
        ref long nextId,
        Span<char> buf,
        float fontSize)
        where TMessage : struct
    {
        var rem = tex;
        while (!rem.IsEmpty)
        {
            var beginIdx = rem.IndexOf("\\begin{", StringComparison.Ordinal);
            if (beginIdx < 0)
            {
                RenderDisplayMathLines(ui, p, rem, ref nextId, buf, fontSize);
                break;
            }

            var prefix = rem[..beginIdx];
            var prefixIsInline = prefix.IndexOf('\n') < 0 && prefix.IndexOf("\\\\", StringComparison.Ordinal) < 0;
            if (!prefixIsInline)
            {
                RenderDisplayMathLines(ui, p, prefix, ref nextId, buf, fontSize);
                prefix = default;
            }

            var nameStart = beginIdx + 7;
            var nameLength = nameStart < rem.Length ? rem[nameStart..].IndexOf('}') : -1;
            if (nameLength <= 0)
            {
                RenderDisplayMathLines(ui, p, rem[beginIdx..], ref nextId, buf, fontSize);
                break;
            }

            var envName = rem.Slice(nameStart, nameLength);
            var contentStart = nameStart + nameLength + 1;
            if (envName.SequenceEqual("array") && contentStart < rem.Length && rem[contentStart] == '{')
            {
                var specEnd = FindMatchingBrace(rem, contentStart + 1);
                if (specEnd > contentStart)
                {
                    contentStart = specEnd + 1;
                }
            }

            var search = contentStart;
            var contentEnd = -1;
            var afterEnd = rem.Length;
            while (search < rem.Length)
            {
                var endRel = rem[search..].IndexOf("\\end{", StringComparison.Ordinal);
                if (endRel < 0)
                {
                    break;
                }

                var endIdx = search + endRel;
                var endNameStart = endIdx + 5;
                var endNameLength = endNameStart < rem.Length ? rem[endNameStart..].IndexOf('}') : -1;
                if (endNameLength > 0 &&
                    rem.Slice(endNameStart, endNameLength).SequenceEqual(envName))
                {
                    contentEnd = endIdx;
                    afterEnd = endNameStart + endNameLength + 1;
                    break;
                }

                search = endNameStart + Math.Max(0, endNameLength) + 1;
            }

            if (contentEnd < 0)
            {
                RenderDisplayMathLines(ui, p, rem, ref nextId, buf, fontSize);
                break;
            }

            RenderMathEnvironment(ui, p, envName, rem[contentStart..contentEnd], prefix, ref nextId, buf, fontSize);
            rem = rem[afterEnd..];
        }
    }

    private static void RenderDisplayMathLines<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ReadOnlySpan<char> tex,
        ref long nextId,
        Span<char> buf,
        float fontSize)
        where TMessage : struct
    {
        var rem = tex;
        while (!rem.IsEmpty)
        {
            var sepIdx = rem.IndexOf("\\\\", StringComparison.Ordinal);
            var nlIdx = rem.IndexOf('\n');
            ReadOnlySpan<char> line;
            if (sepIdx >= 0 && (nlIdx < 0 || sepIdx < nlIdx))
            {
                line = rem[..sepIdx].Trim();
                rem = rem[(sepIdx + 2)..];
            }
            else if (nlIdx >= 0)
            {
                line = rem[..nlIdx].Trim();
                rem = rem[(nlIdx + 1)..];
            }
            else
            {
                line = rem.Trim();
                rem = default;
            }

            if (line.IsEmpty || IsEnvironmentDelimiterLine(line))
            {
                continue;
            }

            RenderDisplayMathLine(ui, p, line, ref nextId, buf, fontSize, depth: 0);
        }
    }

    private static void RenderMathEnvironment<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ReadOnlySpan<char> envName,
        ReadOnlySpan<char> body,
        ReadOnlySpan<char> prefix,
        ref long nextId,
        Span<char> buf,
        float fontSize)
        where TMessage : struct
    {
        string open;
        string close;
        if (envName.SequenceEqual("cases"))
        {
            open = "{";
            close = string.Empty;
        }
        else if (envName.SequenceEqual("pmatrix"))
        {
            open = "(";
            close = ")";
        }
        else if (envName.SequenceEqual("bmatrix"))
        {
            open = "[";
            close = "]";
        }
        else if (envName.SequenceEqual("Bmatrix"))
        {
            open = "{";
            close = "}";
        }
        else if (envName.SequenceEqual("vmatrix"))
        {
            open = "|";
            close = "|";
        }
        else if (envName.SequenceEqual("Vmatrix"))
        {
            open = "‖";
            close = "‖";
        }
        else
        {
            open = string.Empty;
            close = string.Empty;
        }

        var rowCount = CountMathRows(body);
        var delimiterSize = fontSize * MathF.Min(3.2f, 1.2f * rowCount);
        using (ui.Row(id: nextId++).Gap(8f).ItemsCenter().Justify(Justify.Center).Wrap())
        {
            var prefixText = prefix.Trim();
            if (!prefixText.IsEmpty)
            {
                var prefixLength = FormatTeXToBuffer(prefixText, buf, 0);
                if (prefixLength > 0)
                {
                    ui.Text(buf[..prefixLength], id: nextId++)
                        .Font(ForgeFonts.Code)
                        .FontSize(fontSize)
                        .TextColor(p.TextPrimary);
                }
            }

            if (open.Length > 0)
            {
                ui.Text(open, id: nextId++)
                    .Font(ForgeFonts.Code)
                    .FontSize(delimiterSize)
                    .TextColor(p.TextPrimary);
            }

            using (ui.Column(id: nextId++).Gap(4f).ItemsStart())
            {
                var remaining = body;
                while (!remaining.IsEmpty)
                {
                    var nl = remaining.IndexOf('\n');
                    var sep = remaining.IndexOf("\\\\", StringComparison.Ordinal);
                    ReadOnlySpan<char> rowText;
                    if (sep >= 0 && (nl < 0 || sep < nl))
                    {
                        rowText = remaining[..sep].Trim();
                        remaining = remaining[(sep + 2)..];
                    }
                    else if (nl >= 0)
                    {
                        rowText = remaining[..nl].Trim();
                        remaining = remaining[(nl + 1)..];
                    }
                    else
                    {
                        rowText = remaining.Trim();
                        remaining = default;
                    }

                    if (rowText.IsEmpty)
                    {
                        continue;
                    }

                    using (ui.Row(id: nextId++).Gap(14f).ItemsCenter())
                    {
                        var cellStart = 0;
                        while (cellStart <= rowText.Length)
                        {
                            var amp = rowText[cellStart..].IndexOf('&');
                            var cellEnd = amp < 0 ? rowText.Length : cellStart + amp;
                            var cell = rowText[cellStart..cellEnd].Trim();
                            if (!cell.IsEmpty)
                            {
                                RenderDisplayMathLine(ui, p, cell, ref nextId, buf, fontSize, depth: 0);
                            }

                            if (amp < 0)
                            {
                                break;
                            }

                            cellStart = cellEnd + 1;
                        }
                    }
                }
            }

            if (close.Length > 0)
            {
                ui.Text(close, id: nextId++)
                    .Font(ForgeFonts.Code)
                    .FontSize(delimiterSize)
                    .TextColor(p.TextPrimary);
            }
        }
    }

    private static int CountMathRows(ReadOnlySpan<char> body)
    {
        var count = 0;
        var remaining = body;
        while (!remaining.IsEmpty)
        {
            var nl = remaining.IndexOf('\n');
            var sep = remaining.IndexOf("\\\\", StringComparison.Ordinal);
            ReadOnlySpan<char> rowText;
            if (sep >= 0 && (nl < 0 || sep < nl))
            {
                rowText = remaining[..sep].Trim();
                remaining = remaining[(sep + 2)..];
            }
            else if (nl >= 0)
            {
                rowText = remaining[..nl].Trim();
                remaining = remaining[(nl + 1)..];
            }
            else
            {
                rowText = remaining.Trim();
                remaining = default;
            }

            if (!rowText.IsEmpty)
            {
                count++;
            }
        }

        return Math.Max(1, count);
    }

    private const int MaxRecursionDepth = 8;
    private const int MaxFracDepth = 3;

    private static void RenderDisplayMathLine<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ReadOnlySpan<char> line,
        ref long nextId,
        Span<char> buf,
        float fontSize,
        int depth)
        where TMessage : struct
    {
        using (ui.Row(id: nextId++).Gap(depth == 0 ? 6f : 3f).ItemsCenter().Justify(Justify.Center).Wrap())
        {
            var pos = 0;
            while (pos < line.Length)
            {
                var fracLen = 0;
                var fracIdx = depth < MaxFracDepth
                    ? FindNextFrac(line[pos..], out fracLen)
                    : -1;
                if (fracIdx < 0)
                {
                    var len = FormatTeXToBuffer(line[pos..], buf, 0);
                    if (len > 0)
                    {
                        ui.Text(buf[..len], id: nextId++)
                            .Font(ForgeFonts.Code)
                            .FontSize(fontSize)
                            .TextColor(p.TextPrimary);
                    }

                    break;
                }

                if (fracIdx > 0)
                {
                    var len = FormatTeXToBuffer(line.Slice(pos, fracIdx), buf, 0);
                    if (len > 0)
                    {
                        ui.Text(buf[..len], id: nextId++)
                            .Font(ForgeFonts.Code)
                            .FontSize(fontSize)
                            .TextColor(p.TextPrimary);
                    }
                }

                var numStart = pos + fracIdx + fracLen;
                var numEnd = FindMatchingBrace(line, numStart);
                if (numEnd > numStart && numEnd + 1 < line.Length && line[numEnd + 1] == '{')
                {
                    var denStart = numEnd + 2;
                    var denEnd = FindMatchingBrace(line, denStart);
                    if (denEnd > denStart)
                    {
                        var numSpan = line.Slice(numStart, numEnd - numStart);
                        var denSpan = line.Slice(denStart, denEnd - denStart);
                        var subFontSize = MathF.Max(ForgeMetrics.FontSizeXs, fontSize - 1.5f);
                        using (ui.Column(id: nextId++).Gap(2f).ItemsCenter().PadX(2f))
                        {
                            if (depth + 1 < MaxFracDepth && FindNextFrac(numSpan, out _) >= 0)
                            {
                                RenderDisplayMathLine(ui, p, numSpan, ref nextId, buf, subFontSize, depth + 1);
                            }
                            else
                            {
                                var nLen = FormatTeXToBuffer(numSpan, buf, 0);
                                ui.Text(buf[..nLen], id: nextId++).Font(ForgeFonts.Code).FontSize(subFontSize).TextColor(p.TextPrimary);
                            }

                            ui.Box().FillWidth().MinWidth(24f).Height(1f).Fill(p.TextSecondary);

                            if (depth + 1 < MaxFracDepth && FindNextFrac(denSpan, out _) >= 0)
                            {
                                RenderDisplayMathLine(ui, p, denSpan, ref nextId, buf, subFontSize, depth + 1);
                            }
                            else
                            {
                                var dLen = FormatTeXToBuffer(denSpan, buf, 0);
                                ui.Text(buf[..dLen], id: nextId++).Font(ForgeFonts.Code).FontSize(subFontSize).TextColor(p.TextPrimary);
                            }
                        }

                        pos = denEnd + 1;
                        continue;
                    }
                }

                // Malformed \frac: emit literally and advance
                var fallbackLen = FormatTeXToBuffer(line.Slice(pos + fracIdx, fracLen), buf, 0);
                ui.Text(buf[..fallbackLen], id: nextId++)
                    .Font(ForgeFonts.Code)
                    .FontSize(fontSize)
                    .TextColor(p.TextPrimary);
                pos = pos + fracIdx + fracLen;
            }
        }
    }

    private static int FindMatchingBrace(ReadOnlySpan<char> span, int contentStart)
    {
        var depth = 1;
        for (var i = contentStart; i < span.Length; i++)
        {
            if (span[i] == '{') depth++;
            else if (span[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static int FormatTeXToBuffer(ReadOnlySpan<char> tex, Span<char> dest, int depth = 0)
    {
        if (dest.Length == 0)
        {
            return 0;
        }

        var outPos = 0;
        var i = 0;
        var maxPos = Math.Max(0, dest.Length - 2);
        while (i < tex.Length && outPos < maxPos)
        {
            if (tex[i] == '&')
            {
                if (outPos > 0 && dest[outPos - 1] != ' ')
                {
                    dest[outPos++] = ' ';
                }

                i++;
                continue;
            }

            if (tex[i] == '\\')
            {
                // \sqrt[n]{...} and \sqrt{...}
                if (depth < MaxRecursionDepth && tex[i..].StartsWith("\\sqrt[", StringComparison.Ordinal))
                {
                    var closeBracket = tex[(i + 6)..].IndexOf(']');
                    if (closeBracket > 0 && i + 6 + closeBracket + 1 < tex.Length && tex[i + 6 + closeBracket + 1] == '{')
                    {
                        var rootIndex = tex.Slice(i + 6, closeBracket);
                        var bodyStart = i + 6 + closeBracket + 2;
                        var bodyEnd = FindMatchingBrace(tex, bodyStart);
                        if (bodyEnd > bodyStart && outPos + 3 <= maxPos)
                        {
                            if (!TryWriteScript(rootIndex, superscript: true, dest[..maxPos], ref outPos))
                            {
                                outPos += FormatTeXToBuffer(rootIndex, dest[outPos..maxPos], depth + 1);
                            }

                            if (outPos + 2 <= maxPos)
                            {
                                dest[outPos++] = '√';
                                dest[outPos++] = '(';
                                outPos += FormatTeXToBuffer(tex.Slice(bodyStart, bodyEnd - bodyStart), dest[outPos..maxPos], depth + 1);
                                if (outPos < dest.Length)
                                {
                                    dest[outPos++] = ')';
                                }
                            }

                            i = bodyEnd + 1;
                            continue;
                        }
                    }
                }
                else if (depth < MaxRecursionDepth && tex[i..].StartsWith("\\sqrt{", StringComparison.Ordinal))
                {
                    var end = FindMatchingBrace(tex, i + 6);
                    if (end > i + 6 && outPos + 2 <= maxPos)
                    {
                        dest[outPos++] = '√';
                        dest[outPos++] = '(';
                        outPos += FormatTeXToBuffer(tex.Slice(i + 6, end - (i + 6)), dest[outPos..maxPos], depth + 1);
                        if (outPos < dest.Length)
                        {
                            dest[outPos++] = ')';
                        }

                        i = end + 1;
                        continue;
                    }
                }

                if (tex[i..].StartsWith("\\begin{", StringComparison.Ordinal) ||
                    tex[i..].StartsWith("\\end{", StringComparison.Ordinal))
                {
                    var brace = tex[i..].IndexOf('{');
                    if (brace >= 0)
                    {
                        var end = FindMatchingBrace(tex, i + brace + 1);
                        if (end > i + brace)
                        {
                            i = end + 1;
                            continue;
                        }
                    }
                }

                if (tex[i] == '\\' && i + 1 < tex.Length && tex[i + 1] == '\\')
                {
                    if (outPos < maxPos)
                    {
                        dest[outPos++] = ';';
                        dest[outPos++] = ' ';
                    }

                    i += 2;
                    continue;
                }

                if (depth < MaxRecursionDepth && TryMatchAccentWrapper(tex, i, out var accentStart, out var accentEnd, out var accentMark))
                {
                    outPos += FormatTeXToBuffer(tex.Slice(accentStart, accentEnd - accentStart), dest[outPos..maxPos], depth + 1);
                    if (outPos < maxPos)
                    {
                        dest[outPos++] = accentMark;
                    }

                    i = accentEnd + 1;
                    continue;
                }

                if (depth < MaxRecursionDepth && TryStripCommandWrapper(tex, i, "\\mathbb{", out var blackboardStart, out var blackboardEnd))
                {
                    for (var b = blackboardStart; b < blackboardEnd && outPos < maxPos; b++)
                    {
                        dest[outPos++] = MapBlackboard(tex[b]);
                    }

                    i = blackboardEnd + 1;
                    continue;
                }

                // Style command wrappers
                if (depth < MaxRecursionDepth &&
                    (TryStripCommandWrapper(tex, i, "\\text{", out var wStart, out var wEnd) ||
                     TryStripCommandWrapper(tex, i, "\\mathrm{", out wStart, out wEnd) ||
                     TryStripCommandWrapper(tex, i, "\\mathbf{", out wStart, out wEnd) ||
                     TryStripCommandWrapper(tex, i, "\\mathit{", out wStart, out wEnd) ||
                     TryStripCommandWrapper(tex, i, "\\mathcal{", out wStart, out wEnd) ||
                     TryStripCommandWrapper(tex, i, "\\textbf{", out wStart, out wEnd) ||
                     TryStripCommandWrapper(tex, i, "\\boldsymbol{", out wStart, out wEnd) ||
                     TryStripCommandWrapper(tex, i, "\\operatorname{", out wStart, out wEnd)))
                {
                    outPos += FormatTeXToBuffer(tex.Slice(wStart, wEnd - wStart), dest[outPos..maxPos], depth + 1);
                    i = wEnd + 1;
                    continue;
                }

                var matched = false;
                for (var m = 0; m < SymbolMap.Length; m++)
                {
                    var cmd = SymbolMap[m].Command;
                    if (tex[i..].StartsWith(cmd, StringComparison.Ordinal))
                    {
                        var after = i + cmd.Length;
                        if (after >= tex.Length || !char.IsLetter(cmd[^1]) || !char.IsLetter(tex[after]))
                        {
                            var glyph = SymbolMap[m].Glyph;
                            if (outPos + glyph.Length <= dest.Length)
                            {
                                glyph.AsSpan().CopyTo(dest[outPos..]);
                                outPos += glyph.Length;
                            }

                            i = after;
                            matched = true;
                            break;
                        }
                    }
                }

                if (matched)
                {
                    continue;
                }
            }

            if ((tex[i] == '^' || tex[i] == '_') && i + 1 < tex.Length)
            {
                var isSup = tex[i] == '^';
                if (tex[i + 1] == '{')
                {
                    var end = FindMatchingBrace(tex, i + 2);
                    if (end > i + 2)
                    {
                        var inner = tex.Slice(i + 2, end - (i + 2));
                        if (TryWriteScript(inner, isSup, dest[..maxPos], ref outPos))
                        {
                            i = end + 1;
                            continue;
                        }

                        if (depth < MaxRecursionDepth && outPos < maxPos)
                        {
                            dest[outPos++] = tex[i];
                            if (outPos < maxPos)
                            {
                                dest[outPos++] = '(';
                            }

                            outPos += FormatTeXToBuffer(inner, dest[outPos..maxPos], depth + 1);
                            if (outPos < maxPos)
                            {
                                dest[outPos++] = ')';
                            }

                            i = end + 1;
                            continue;
                        }
                    }
                }
                else
                {
                    var single = tex.Slice(i + 1, 1);
                    if (TryWriteScript(single, isSup, dest[..maxPos], ref outPos))
                    {
                        i += 2;
                        continue;
                    }
                }
            }

            dest[outPos++] = tex[i++];
        }

        if (i < tex.Length && outPos < dest.Length)
        {
            dest[outPos++] = '…';
        }

        return outPos;
    }

    private static void AppendFormattedTeX(ReadOnlySpan<char> tex, StringBuilder sb)
    {
        // Expand inline \frac{a}{b} / \dfrac{a}{b} / \tfrac{a}{b} -> (a)/(b), then format symbols/scripts
        Span<char> buf = stackalloc char[512];
        var pos = 0;
        while (pos < tex.Length)
        {
            var fracIdx = FindNextFrac(tex[pos..], out var fracLen);
            if (fracIdx < 0)
            {
                var len = FormatTeXToBuffer(tex[pos..], buf);
                sb.Append(buf[..len]);
                break;
            }

            if (fracIdx > 0)
            {
                var len = FormatTeXToBuffer(tex.Slice(pos, fracIdx), buf);
                sb.Append(buf[..len]);
            }

            var numStart = pos + fracIdx + fracLen;
            var numEnd = FindMatchingBrace(tex, numStart);
            if (numEnd > numStart && numEnd + 1 < tex.Length && tex[numEnd + 1] == '{')
            {
                var denStart = numEnd + 2;
                var denEnd = FindMatchingBrace(tex, denStart);
                if (denEnd > denStart)
                {
                    var nLen = FormatTeXToBuffer(tex.Slice(numStart, numEnd - numStart), buf);
                    sb.Append('(').Append(buf[..nLen]).Append(")/(");
                    var dLen = FormatTeXToBuffer(tex.Slice(denStart, denEnd - denStart), buf);
                    sb.Append(buf[..dLen]).Append(')');
                    pos = denEnd + 1;
                    continue;
                }
            }

            sb.Append(tex.Slice(pos + fracIdx, fracLen));
            pos = numStart;
        }
    }

    private static int FindNextFrac(ReadOnlySpan<char> span, out int fracLen)
    {
        var best = -1;
        fracLen = 0;
        CheckFracToken(span, "\\frac{", ref best, ref fracLen);
        CheckFracToken(span, "\\dfrac{", ref best, ref fracLen);
        CheckFracToken(span, "\\tfrac{", ref best, ref fracLen);
        return best;
    }

    private static void CheckFracToken(ReadOnlySpan<char> span, string token, ref int best, ref int bestLen)
    {
        var idx = span.IndexOf(token, StringComparison.Ordinal);
        if (idx >= 0 && (best < 0 || idx < best))
        {
            best = idx;
            bestLen = token.Length;
        }
    }

    private static bool IsEnvironmentDelimiterLine(ReadOnlySpan<char> line) =>
        line.StartsWith("\\begin{", StringComparison.Ordinal) ||
        line.StartsWith("\\end{", StringComparison.Ordinal);

    private static bool TryMatchAccentWrapper(
        ReadOnlySpan<char> tex,
        int pos,
        out int contentStart,
        out int contentEnd,
        out char mark)
    {
        ReadOnlySpan<char> tail = tex[pos..];
        if (tail.StartsWith("\\widehat{", StringComparison.Ordinal))
        {
            mark = '\u0302';
            contentStart = pos + 9;
        }
        else if (tail.StartsWith("\\overline{", StringComparison.Ordinal))
        {
            mark = '\u0305';
            contentStart = pos + 10;
        }
        else if (tail.StartsWith("\\underline{", StringComparison.Ordinal))
        {
            mark = '\u0332';
            contentStart = pos + 11;
        }
        else if (tail.StartsWith("\\tilde{", StringComparison.Ordinal))
        {
            mark = '\u0303';
            contentStart = pos + 7;
        }
        else if (tail.StartsWith("\\ddot{", StringComparison.Ordinal))
        {
            mark = '\u0308';
            contentStart = pos + 6;
        }
        else if (tail.StartsWith("\\hat{", StringComparison.Ordinal))
        {
            mark = '\u0302';
            contentStart = pos + 5;
        }
        else if (tail.StartsWith("\\bar{", StringComparison.Ordinal))
        {
            mark = '\u0304';
            contentStart = pos + 5;
        }
        else if (tail.StartsWith("\\vec{", StringComparison.Ordinal))
        {
            mark = '\u20d7';
            contentStart = pos + 5;
        }
        else if (tail.StartsWith("\\dot{", StringComparison.Ordinal))
        {
            mark = '\u0307';
            contentStart = pos + 5;
        }
        else
        {
            contentStart = 0;
            contentEnd = 0;
            mark = '\0';
            return false;
        }

        contentEnd = FindMatchingBrace(tex, contentStart);
        return contentEnd >= contentStart;
    }

    private static char MapBlackboard(char c) => c switch
    {
        'R' => 'ℝ',
        'N' => 'ℕ',
        'Z' => 'ℤ',
        'Q' => 'ℚ',
        'C' => 'ℂ',
        'P' => 'ℙ',
        'H' => 'ℍ',
        _ => c,
    };

    private static bool TryStripCommandWrapper(ReadOnlySpan<char> tex, int pos, string prefix, out int contentStart, out int contentEnd)
    {
        if (tex[pos..].StartsWith(prefix, StringComparison.Ordinal))
        {
            contentStart = pos + prefix.Length;
            contentEnd = FindMatchingBrace(tex, contentStart);
            if (contentEnd >= contentStart)
            {
                return true;
            }
        }

        contentStart = 0;
        contentEnd = 0;
        return false;
    }

    private static bool TryWriteScript(ReadOnlySpan<char> content, bool superscript, Span<char> dest, ref int outPos)
    {
        if (content.IsEmpty || outPos + content.Length >= dest.Length)
        {
            return false;
        }

        var startPos = outPos;
        for (var i = 0; i < content.Length; i++)
        {
            var mapped = superscript ? MapSuperscript(content[i]) : MapSubscript(content[i]);
            if (mapped == '\0')
            {
                outPos = startPos;
                return false;
            }

            dest[outPos++] = mapped;
        }

        return true;
    }

    private static char MapSuperscript(char c) => c switch
    {
        '0' => '⁰', '1' => '¹', '2' => '²', '3' => '³', '4' => '⁴',
        '5' => '⁵', '6' => '⁶', '7' => '⁷', '8' => '⁸', '9' => '⁹',
        '+' => '⁺', '-' => '⁻', '=' => '⁼', '(' => '⁽', ')' => '⁾',
        'a' => 'ᵃ', 'b' => 'ᵇ', 'c' => 'ᶜ', 'd' => 'ᵈ', 'e' => 'ᵉ',
        'f' => 'ᶠ', 'g' => 'ᵍ', 'h' => 'ʰ', 'i' => 'ⁱ', 'j' => 'ʲ',
        'k' => 'ᵏ', 'l' => 'ˡ', 'm' => 'ᵐ', 'n' => 'ⁿ', 'o' => 'ᵒ',
        'p' => 'ᵖ', 'r' => 'ʳ', 's' => 'ˢ', 't' => 'ᵗ', 'u' => 'ᵘ',
        'v' => 'ᵛ', 'w' => 'ʷ', 'x' => 'ˣ', 'y' => 'ʸ', 'z' => 'ᶻ',
        'A' => 'ᴬ', 'B' => 'ᴮ', 'D' => 'ᴰ', 'E' => 'ᴱ', 'G' => 'ᴳ',
        'H' => 'ᴴ', 'I' => 'ᴵ', 'J' => 'ᴶ', 'K' => 'ᴷ', 'L' => 'ᴸ',
        'M' => 'ᴹ', 'N' => 'ᴺ', 'O' => 'ᴼ', 'P' => 'ᴾ', 'R' => 'ᴿ',
        'T' => 'ᵀ', 'U' => 'ᵁ', 'V' => 'ⱽ', 'W' => 'ᵂ',
        'β' => 'ᵝ', 'γ' => 'ᵞ', 'φ' => 'ᵠ', 'χ' => 'ᵡ',
        '′' => '′',
        _ => '\0',
    };

    private static char MapSubscript(char c) => c switch
    {
        '0' => '₀', '1' => '₁', '2' => '₂', '3' => '₃', '4' => '₄',
        '5' => '₅', '6' => '₆', '7' => '₇', '8' => '₈', '9' => '₉',
        '+' => '₊', '-' => '₋', '=' => '₌', '(' => '₍', ')' => '₎',
        'a' => 'ₐ', 'e' => 'ₑ', 'h' => 'ₕ', 'i' => 'ᵢ', 'j' => 'ⱼ',
        'k' => 'ₖ', 'l' => 'ₗ', 'm' => 'ₘ', 'n' => 'ₙ', 'o' => 'ₒ',
        'p' => 'ₚ', 'r' => 'ᵣ', 's' => 'ₛ', 't' => 'ₜ', 'u' => 'ᵤ',
        'v' => 'ᵥ', 'x' => 'ₓ', 'β' => 'ᵦ', 'γ' => 'ᵧ', 'ρ' => 'ᵨ',
        'φ' => 'ᵩ', 'χ' => 'ᵪ',
        _ => '\0',
    };
}
