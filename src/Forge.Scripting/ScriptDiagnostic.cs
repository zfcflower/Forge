using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Forge.Scripting;

public enum ScriptDiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>One compiler diagnostic. <see cref="Line"/> and <see cref="Column"/> are 1-based; both are 0 when
/// the diagnostic has no source location (for example an unresolvable assembly reference).</summary>
public sealed record ScriptDiagnostic(
    ScriptDiagnosticSeverity Severity,
    string Code,
    string Message,
    int Line,
    int Column,
    string? Path = null)
{
    /// <summary>The source line <see cref="Line"/> points at, when the compiler that produced this diagnostic had
    /// the script text. Carried so the formatted text can show what the compiler saw; never part of the message.</summary>
    public string? SourceLine { get; init; }

    public override string ToString() => Line > 0
        ? string.Create(CultureInfo.InvariantCulture, $"line {Line}, column {Column}: {Code}: {Message}")
        : $"{Code}: {Message}";
}

/// <summary>Codes the compiler emits itself, on top of the Roslyn <c>CSxxxx</c> codes.</summary>
public static class ScriptDiagnosticCodes
{
    public const string MissingReference = "FORGE0001";
    public const string UnknownUsing = "FORGE0002";
    public const string InvalidAssemblyName = "FORGE0003";

    public const string SourceHashMismatch = "FORGE0004";
}

/// <summary>Formats diagnostics as bounded text: at most <c>maxCount</c> entries and <c>maxChars</c> characters,
/// with a trailing note when entries or characters were dropped. An entry whose <see cref="ScriptDiagnostic.SourceLine"/>
/// is known also shows that line and a <c>^</c> under the reported column, so a reader can tell what the parser saw
/// without counting columns into the escaping of a nested literal.</summary>
public static class DiagnosticText
{
    /// <summary>Widest source line shown; past this the excerpt is cut with a trailing ellipsis.</summary>
    private const int MaxExcerptChars = 200;

    /// <summary>Shifts the excerpt and its caret equally, so the caret stays under the reported column.</summary>
    private const string ExcerptIndent = "      ";

    public static string Format(
        string headline,
        IReadOnlyList<ScriptDiagnostic> diagnostics,
        int maxCount,
        int maxChars,
        int? totalCount = null)
    {
        ArgumentNullException.ThrowIfNull(headline);
        ArgumentNullException.ThrowIfNull(diagnostics);

        var text = new StringBuilder(256 + (diagnostics.Count * 96));
        text.Append(headline);

        var total = totalCount ?? diagnostics.Count;
        var limit = maxCount <= 0 ? 0 : Math.Min(maxCount, diagnostics.Count);
        for (var i = 0; i < limit; i++)
        {
            var diagnostic = diagnostics[i];
            text.Append('\n').Append("  ").Append(diagnostic);
            if (diagnostic.SourceLine is { } sourceLine)
            {
                AppendExcerpt(text, sourceLine, diagnostic.Column);
            }
        }

        if (total > limit)
        {
            text.Append('\n')
                .Append("  ... ")
                .Append((total - limit).ToString(CultureInfo.InvariantCulture))
                .Append(" more");
        }

        return TextBounds.Truncate(text.ToString(), maxChars, "diagnostics");
    }

    /// <summary>The text of the line <paramref name="location"/> points at, read from the tree that produced it (the
    /// unmapped position), so the excerpt is what the compiler actually parsed. Null when the location is not in source.</summary>
    internal static string? LineAt(Location location)
    {
        if (!location.IsInSource || location.SourceTree is not { } tree)
        {
            return null;
        }

        var lines = tree.GetText().Lines;
        var line = location.GetLineSpan().StartLinePosition.Line;
        return line >= 0 && line < lines.Count ? lines[line].ToString() : null;
    }

    /// <summary>A tab would put the caret one column off for every character before it, so tabs are one space here and
    /// the caret counts the same characters as the line above it.</summary>
    internal static void AppendExcerpt(StringBuilder text, string sourceLine, int column)
    {
        var excerpt = sourceLine.TrimEnd().Replace('\t', ' ');
        var caret = Math.Max(column - 1, 0);
        if (excerpt.Length > MaxExcerptChars)
        {
            excerpt = string.Concat(excerpt.AsSpan(0, MaxExcerptChars - 1), "…");
            caret = Math.Min(caret, MaxExcerptChars - 1);
        }

        text.Append('\n').Append(ExcerptIndent).Append(excerpt);
        text.Append('\n').Append(ExcerptIndent).Append(' ', Math.Min(caret, excerpt.Length)).Append('^');
    }
}
