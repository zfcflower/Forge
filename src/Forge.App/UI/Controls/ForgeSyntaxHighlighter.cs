using System.Collections.Frozen;
using System.Globalization;
using CushtyUI;
using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

public enum ForgeCodeLanguage
{
    PlainText = 0,
    CSharp,
    TypeScript,
    Json,
    Xml,
    Python,
    Markdown,
    Shell,
    Css,
}

public enum ForgeSyntaxKind
{
    Default = 0,
    Keyword = 1,
    StringLiteral = 2,
    Comment = 3,
    Number = 4,
    Type = 5,
    Function = 6,
    Variable = 7,
    Preprocessor = 8,
}

/// <summary>
/// Zero-regex, NativeAOT-safe syntax tokenizer built strictly around CushtyUI's official optimized
/// highlighting APIs (<see cref="StyledText"/> + <see cref="StyledRun"/> for read-only code/diff paragraphs,
/// and <see cref="Element{TMessage}.TextColors"/> for interactive <see cref="TextEditor"/> code views).
/// </summary>
public static class ForgeSyntaxHighlighter
{
    private static readonly ColorF[] LightEditorColors = BuildEditorColors(ForgePalette.Light);
    private static readonly ColorF[] DarkEditorColors = BuildEditorColors(ForgePalette.Dark);
    private static readonly SpanLook[] LightParagraphLooks = BuildParagraphLooks(ForgePalette.Light);
    private static readonly SpanLook[] DarkParagraphLooks = BuildParagraphLooks(ForgePalette.Dark);

    private static readonly FrozenSet<string> CSharpKeywords = new[]
    {
        "abstract", "as", "async", "await", "base", "bool", "break", "byte", "case", "catch", "char",
        "checked", "class", "const", "continue", "decimal", "default", "delegate", "do", "double",
        "else", "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "init", "int", "interface", "internal", "is",
        "lock", "long", "namespace", "new", "not", "null", "object", "operator", "or", "out",
        "override", "params", "partial", "private", "protected", "public", "readonly", "record",
        "ref", "required", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static",
        "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong",
        "unchecked", "unsafe", "ushort", "using", "var", "virtual", "void", "volatile", "when",
        "where", "while", "with", "yield",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> JsTsKeywords = new[]
    {
        "as", "async", "await", "break", "case", "catch", "class", "const", "continue", "debugger",
        "default", "delete", "do", "else", "enum", "export", "extends", "false", "finally", "for",
        "from", "function", "get", "if", "implements", "import", "in", "instanceof", "interface",
        "let", "new", "null", "of", "package", "private", "protected", "public", "readonly", "return",
        "set", "static", "super", "switch", "this", "throw", "true", "try", "type", "typeof",
        "undefined", "var", "void", "while", "with", "yield",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> PythonKeywords = new[]
    {
        "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del", "elif",
        "else", "except", "False", "finally", "for", "from", "global", "if", "import", "in", "is",
        "lambda", "None", "nonlocal", "not", "or", "pass", "raise", "return", "True", "try", "while",
        "with", "yield",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> ShellKeywords = new[]
    {
        "if", "then", "else", "elif", "fi", "for", "in", "do", "done", "while", "case", "esac",
        "function", "return", "export", "local", "param", "foreach", "switch", "try", "catch",
        "finally", "throw", "true", "false", "null", "echo", "cd", "git", "dotnet", "npm",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static ReadOnlySpan<ColorF> GetEditorColors(ForgePalette p) =>
        p.IsDark ? DarkEditorColors : LightEditorColors;

    public static ReadOnlySpan<SpanLook> GetParagraphLooks(ForgePalette p) =>
        p.IsDark ? DarkParagraphLooks : LightParagraphLooks;

    public static ForgeCodeLanguage DetectLanguage(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return ForgeCodeLanguage.PlainText;
        }

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".cs" or ".csx" => ForgeCodeLanguage.CSharp,
            ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".cjs" => ForgeCodeLanguage.TypeScript,
            ".json" or ".jsonc" => ForgeCodeLanguage.Json,
            ".xml" or ".axaml" or ".xaml" or ".csproj" or ".props" or ".targets" or ".html" or ".htm" or ".svg" => ForgeCodeLanguage.Xml,
            ".py" => ForgeCodeLanguage.Python,
            ".md" or ".markdown" => ForgeCodeLanguage.Markdown,
            ".sh" or ".bash" or ".zsh" or ".ps1" or ".psm1" or ".cmd" or ".bat" => ForgeCodeLanguage.Shell,
            ".css" or ".scss" or ".less" => ForgeCodeLanguage.Css,
            _ => ForgeCodeLanguage.PlainText,
        };
    }

    public static string GetLanguageLabel(ForgeCodeLanguage lang) => lang switch
    {
        ForgeCodeLanguage.CSharp => "C#",
        ForgeCodeLanguage.TypeScript => "TS/JS",
        ForgeCodeLanguage.Json => "JSON",
        ForgeCodeLanguage.Xml => "XML/XAML",
        ForgeCodeLanguage.Python => "Python",
        ForgeCodeLanguage.Markdown => "Markdown",
        ForgeCodeLanguage.Shell => "Shell",
        ForgeCodeLanguage.Css => "CSS",
        _ => Loc.Instance["editor.plainText"],
    };

    public static StyledText CreateStyledText(string text, ForgeCodeLanguage lang)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new StyledText(string.Empty, ReadOnlySpan<StyledRun>.Empty);
        }

        var runs = Tokenize(text, lang);
        return new StyledText(text, runs);
    }

    public static List<StyledRun> Tokenize(string text, ForgeCodeLanguage lang)
    {
        var runs = new List<StyledRun>(Math.Min(512, (text.Length / 8) + 8));
        if (string.IsNullOrEmpty(text) || lang == ForgeCodeLanguage.PlainText)
        {
            return runs;
        }

        switch (lang)
        {
            case ForgeCodeLanguage.Json:
                TokenizeJson(text, runs);
                break;
            case ForgeCodeLanguage.Xml:
                TokenizeXml(text, runs);
                break;
            case ForgeCodeLanguage.Markdown:
                TokenizeMarkdown(text, runs);
                break;
            case ForgeCodeLanguage.Python:
                TokenizeCode(text, PythonKeywords, hashComments: true, slashComments: false, allowPreprocessor: false, runs);
                break;
            case ForgeCodeLanguage.Shell:
                TokenizeCode(text, ShellKeywords, hashComments: true, slashComments: false, allowPreprocessor: false, runs);
                break;
            case ForgeCodeLanguage.TypeScript:
                TokenizeCode(text, JsTsKeywords, hashComments: false, slashComments: true, allowPreprocessor: false, runs);
                break;
            case ForgeCodeLanguage.Css:
                TokenizeCss(text, runs);
                break;
            default:
                TokenizeCode(text, CSharpKeywords, hashComments: false, slashComments: true, allowPreprocessor: true, runs);
                break;
        }

        return runs;
    }

    public static List<TextMatch> FindMatches(string text, string query, out bool truncated)
    {
        var matches = new List<TextMatch>();
        truncated = false;
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query))
        {
            return matches;
        }

        var idx = 0;
        while (idx < text.Length)
        {
            var found = text.IndexOf(query, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                break;
            }

            matches.Add(new TextMatch(found, query.Length));
            idx = found + Math.Max(1, query.Length);
            if (matches.Count >= 500)
            {
                truncated = idx < text.Length && text.IndexOf(query, idx, StringComparison.OrdinalIgnoreCase) >= 0;
                break;
            }
        }

        return matches;
    }

    private static void TokenizeCode(
        string text,
        FrozenSet<string> keywords,
        bool hashComments,
        bool slashComments,
        bool allowPreprocessor,
        List<StyledRun> runs)
    {
        var i = 0;
        var len = text.Length;
        var atLineStart = true;

        while (i < len)
        {
            var ch = text[i];

            if (ch == '\n' || ch == '\r')
            {
                atLineStart = true;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            // Preprocessor directive (#if, #region, etc.)
            if (allowPreprocessor && atLineStart && ch == '#')
            {
                var start = i;
                while (i < len && text[i] != '\n' && text[i] != '\r')
                {
                    i++;
                }

                AddRun(runs, start, i - start, ForgeSyntaxKind.Preprocessor);
                atLineStart = false;
                continue;
            }

            atLineStart = false;

            // Comments
            if (hashComments && ch == '#')
            {
                var start = i;
                while (i < len && text[i] != '\n' && text[i] != '\r')
                {
                    i++;
                }

                AddRun(runs, start, i - start, ForgeSyntaxKind.Comment);
                continue;
            }

            if (slashComments && ch == '/' && i + 1 < len)
            {
                if (text[i + 1] == '/')
                {
                    var start = i;
                    while (i < len && text[i] != '\n' && text[i] != '\r')
                    {
                        i++;
                    }

                    AddRun(runs, start, i - start, ForgeSyntaxKind.Comment);
                    continue;
                }

                if (text[i + 1] == '*')
                {
                    var start = i;
                    i += 2;
                    while (i + 1 < len && !(text[i] == '*' && text[i + 1] == '/'))
                    {
                        i++;
                    }

                    i = Math.Min(len, i + 2);
                    AddRun(runs, start, i - start, ForgeSyntaxKind.Comment);
                    continue;
                }
            }

            // Strings / chars
            if (ch is '"' or '\'' or '`')
            {
                var quote = ch;
                var start = i;
                i++;
                while (i < len)
                {
                    if (text[i] == '\\' && i + 1 < len)
                    {
                        i += 2;
                        continue;
                    }

                    if (text[i] == quote)
                    {
                        i++;
                        break;
                    }

                    if (quote != '`' && (text[i] == '\n' || text[i] == '\r'))
                    {
                        break;
                    }

                    i++;
                }

                AddRun(runs, start, i - start, ForgeSyntaxKind.StringLiteral);
                continue;
            }

            // Numbers
            if (char.IsDigit(ch))
            {
                var start = i;
                i++;
                while (i < len && (char.IsLetterOrDigit(text[i]) || text[i] is '.' or '_'))
                {
                    i++;
                }

                AddRun(runs, start, i - start, ForgeSyntaxKind.Number);
                continue;
            }

            // Identifiers / Keywords / Types / Functions
            if (char.IsLetter(ch) || ch == '_' || ch == '@')
            {
                var start = i;
                i++;
                while (i < len && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }

                var wordLen = i - start;
                var wordSpan = text.AsSpan(start, wordLen);
                if (keywords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(wordSpan))
                {
                    AddRun(runs, start, wordLen, ForgeSyntaxKind.Keyword);
                }
                else
                {
                    // Peek next non-space char to detect function calls
                    var peek = i;
                    while (peek < len && text[peek] == ' ')
                    {
                        peek++;
                    }

                    if (peek < len && text[peek] == '(')
                    {
                        AddRun(runs, start, wordLen, ForgeSyntaxKind.Function);
                    }
                    else if (wordSpan.Length > 1 && char.IsUpper(wordSpan[0]))
                    {
                        AddRun(runs, start, wordLen, ForgeSyntaxKind.Type);
                    }
                }

                continue;
            }

            i++;
        }
    }

    private static void TokenizeJson(string text, List<StyledRun> runs)
    {
        var i = 0;
        var len = text.Length;
        while (i < len)
        {
            var ch = text[i];
            if (ch == '"')
            {
                var start = i;
                i++;
                while (i < len)
                {
                    if (text[i] == '\\' && i + 1 < len)
                    {
                        i += 2;
                        continue;
                    }

                    if (text[i] == '"')
                    {
                        i++;
                        break;
                    }

                    i++;
                }

                var peek = i;
                while (peek < len && char.IsWhiteSpace(text[peek]))
                {
                    peek++;
                }

                var kind = peek < len && text[peek] == ':' ? ForgeSyntaxKind.Variable : ForgeSyntaxKind.StringLiteral;
                AddRun(runs, start, i - start, kind);
                continue;
            }

            if (char.IsDigit(ch) || (ch == '-' && i + 1 < len && char.IsDigit(text[i + 1])))
            {
                var start = i;
                i++;
                while (i < len && (char.IsDigit(text[i]) || text[i] is '.' or 'e' or 'E' or '+' or '-'))
                {
                    i++;
                }

                AddRun(runs, start, i - start, ForgeSyntaxKind.Number);
                continue;
            }

            if (char.IsLetter(ch))
            {
                var start = i;
                while (i < len && char.IsLetter(text[i]))
                {
                    i++;
                }

                var wordSpan = text.AsSpan(start, i - start);
                if (wordSpan is "true" or "false" or "null")
                {
                    AddRun(runs, start, i - start, ForgeSyntaxKind.Keyword);
                }

                continue;
            }

            i++;
        }
    }

    private static void TokenizeXml(string text, List<StyledRun> runs)
    {
        var i = 0;
        var len = text.Length;
        while (i < len)
        {
            if (text[i] == '<')
            {
                if (i + 3 < len && text[i + 1] == '!' && text[i + 2] == '-' && text[i + 3] == '-')
                {
                    var start = i;
                    var end = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end >= 0 ? end + 3 : len;
                    AddRun(runs, start, i - start, ForgeSyntaxKind.Comment);
                    continue;
                }

                i++;
                if (i < len && (text[i] == '/' || text[i] == '?'))
                {
                    i++;
                }

                var tagStart = i;
                while (i < len && (char.IsLetterOrDigit(text[i]) || text[i] is ':' or '-' or '_' or '.'))
                {
                    i++;
                }

                if (i > tagStart)
                {
                    AddRun(runs, tagStart, i - tagStart, ForgeSyntaxKind.Keyword);
                }

                while (i < len && text[i] != '>')
                {
                    if (char.IsWhiteSpace(text[i]))
                    {
                        i++;
                        continue;
                    }

                    if (text[i] is '"' or '\'')
                    {
                        var quote = text[i];
                        var sStart = i;
                        i++;
                        while (i < len && text[i] != quote)
                        {
                            i++;
                        }

                        if (i < len)
                        {
                            i++;
                        }

                        AddRun(runs, sStart, i - sStart, ForgeSyntaxKind.StringLiteral);
                        continue;
                    }

                    if (char.IsLetter(text[i]) || text[i] == '_')
                    {
                        var attrStart = i;
                        while (i < len && (char.IsLetterOrDigit(text[i]) || text[i] is ':' or '-' or '_' or '.'))
                        {
                            i++;
                        }

                        AddRun(runs, attrStart, i - attrStart, ForgeSyntaxKind.Variable);
                        continue;
                    }

                    i++;
                }
            }

            i++;
        }
    }

    private static void TokenizeMarkdown(string text, List<StyledRun> runs)
    {
        var i = 0;
        var len = text.Length;
        while (i < len)
        {
            var lineStart = i;
            var lineEnd = text.IndexOf('\n', i);
            if (lineEnd < 0)
            {
                lineEnd = len;
            }

            if (lineStart < lineEnd && text[lineStart] == '#')
            {
                AddRun(runs, lineStart, lineEnd - lineStart, ForgeSyntaxKind.Keyword);
            }
            else if (lineStart < lineEnd && text[lineStart] == '>')
            {
                AddRun(runs, lineStart, lineEnd - lineStart, ForgeSyntaxKind.Comment);
            }
            else if (lineStart + 2 < lineEnd && text[lineStart] == '`' && text[lineStart + 1] == '`' && text[lineStart + 2] == '`')
            {
                AddRun(runs, lineStart, lineEnd - lineStart, ForgeSyntaxKind.Preprocessor);
            }
            else
            {
                var p = lineStart;
                while (p < lineEnd)
                {
                    if (text[p] == '`')
                    {
                        var endTick = text.IndexOf('`', p + 1, lineEnd - p - 1);
                        if (endTick > p)
                        {
                            AddRun(runs, p, endTick - p + 1, ForgeSyntaxKind.StringLiteral);
                            p = endTick + 1;
                            continue;
                        }
                    }

                    p++;
                }
            }

            i = lineEnd + 1;
        }
    }

    private static void TokenizeCss(string text, List<StyledRun> runs)
    {
        var i = 0;
        var len = text.Length;
        while (i < len)
        {
            var ch = text[i];
            if (ch == '/' && i + 1 < len && text[i + 1] == '*')
            {
                var start = i;
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end >= 0 ? end + 2 : len;
                AddRun(runs, start, i - start, ForgeSyntaxKind.Comment);
                continue;
            }

            if (ch is '"' or '\'')
            {
                var quote = ch;
                var start = i;
                i++;
                while (i < len && text[i] != quote)
                {
                    i++;
                }

                if (i < len)
                {
                    i++;
                }

                AddRun(runs, start, i - start, ForgeSyntaxKind.StringLiteral);
                continue;
            }

            if (ch == '#' && i + 1 < len && Uri.IsHexDigit(text[i + 1]))
            {
                var start = i;
                i++;
                while (i < len && Uri.IsHexDigit(text[i]))
                {
                    i++;
                }

                AddRun(runs, start, i - start, ForgeSyntaxKind.Number);
                continue;
            }

            if (char.IsDigit(ch))
            {
                var start = i;
                while (i < len && (char.IsLetterOrDigit(text[i]) || text[i] is '.' or '%'))
                {
                    i++;
                }

                AddRun(runs, start, i - start, ForgeSyntaxKind.Number);
                continue;
            }

            if (ch is '.' or '@' || char.IsLetter(ch))
            {
                var start = i;
                i++;
                while (i < len && (char.IsLetterOrDigit(text[i]) || text[i] is '-' or '_'))
                {
                    i++;
                }

                var kind = ch == '@' ? ForgeSyntaxKind.Preprocessor
                    : ch == '.' ? ForgeSyntaxKind.Type
                    : ForgeSyntaxKind.Variable;
                AddRun(runs, start, i - start, kind);
                continue;
            }

            i++;
        }
    }

    private static void AddRun(List<StyledRun> runs, int start, int length, ForgeSyntaxKind kind)
    {
        if (length > 0)
        {
            runs.Add(new StyledRun(start, length, (int)kind));
        }
    }

    private static ColorF[] BuildEditorColors(ForgePalette p) =>
    [
        p.TextPrimary,        // 0: Default
        p.SyntaxKeyword,      // 1: Keyword
        p.SyntaxString,       // 2: String
        p.SyntaxComment,      // 3: Comment
        p.SyntaxNumber,       // 4: Number
        p.SyntaxType,         // 5: Type
        p.SyntaxFunction,     // 6: Function
        p.SyntaxVariable,     // 7: Variable
        p.SyntaxPreprocessor, // 8: Preprocessor
    ];

    private static SpanLook[] BuildParagraphLooks(ForgePalette p) =>
    [
        new(p.TextPrimary),                     // 0: Default
        new(p.SyntaxKeyword, Bold: true),       // 1: Keyword
        new(p.SyntaxString),                    // 2: String
        new(p.SyntaxComment, Italic: true),     // 3: Comment
        new(p.SyntaxNumber),                    // 4: Number
        new(p.SyntaxType),                      // 5: Type
        new(p.SyntaxFunction),                  // 6: Function
        new(p.SyntaxVariable),                  // 7: Variable
        new(p.SyntaxPreprocessor),              // 8: Preprocessor
    ];
}
