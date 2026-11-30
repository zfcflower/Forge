using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Forge.Localization.Generator;

/// <summary>
/// One additional file's text with its line starts: diagnostics point at a whole line, and every entry of a file shares
/// the one index instead of rescanning the text.
/// </summary>
internal sealed class SourceLines
{
    private readonly string text;
    private int[]? lineStarts;

    internal SourceLines(string path, string text)
    {
        Path = path;
        this.text = text;
    }

    internal string Path { get; }

    /// <summary>The whole 1-based <paramref name="line"/> of this file, as a diagnostic location.</summary>
    internal Location At(int line)
    {
        // Built on the first diagnostic only: a clean build never needs a location.
        var starts = lineStarts ??= LineStarts(text);
        var index = Math.Max(0, Math.Min(line, starts.Length) - 1);
        var start = starts[index];
        var end = index + 1 < starts.Length ? starts[index + 1] : text.Length;
        while (end > start && (text[end - 1] == '\n' || text[end - 1] == '\r')) end--;
        var length = Math.Max(0, end - start);
        return Location.Create(
            Path,
            new TextSpan(start, length),
            new LinePositionSpan(new LinePosition(index, 0), new LinePosition(index, length)));
    }

    private static int[] LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') starts.Add(i + 1);
        return starts.ToArray();
    }
}

/// <summary>
/// One <c>&lt;data&gt;</c> of a language file: a key, its text, the feature it belongs to (null for the reserved
/// <c>language.*</c>/<c>format.*</c> metadata), and the line the element sits on.
/// </summary>
internal sealed class ResxEntry
{
    internal ResxEntry(SourceLines file, string key, string value, string? feature, int line)
    {
        File = file;
        Key = key;
        Value = value;
        Feature = feature;
        Line = line;
    }

    internal SourceLines File { get; }
    internal string Key { get; }
    internal string Value { get; }
    internal string? Feature { get; }
    internal int Line { get; }

    internal Location Location => File.At(Line);
}

/// <summary>A <c>Localization/&lt;tag&gt;.resx</c>: the language it is, its entries in file order, and what failed to parse.</summary>
internal sealed class ResxFile
{
    internal ResxFile(SourceLines lines, string tag)
    {
        Lines = lines;
        Tag = tag;
    }

    internal SourceLines Lines { get; }
    internal string Tag { get; }
    internal List<ResxEntry> Entries { get; } = [];
    internal List<Diagnostic> ParseDiagnostics { get; } = [];
}

/// <summary>One <c>{Binding [key], Source={x:Static loc:Loc.Instance}}</c> in an .axaml attribute value.</summary>
internal sealed class XamlLocBinding
{
    internal XamlLocBinding(string key, bool unclosed, int line)
    {
        Key = key;
        Unclosed = unclosed;
        Line = line;
    }

    /// <summary>The key between the brackets; the tail after the bracket when the path is not closed.</summary>
    internal string Key { get; }

    internal bool Unclosed { get; }

    /// <summary>The line the attribute holding this binding starts on.</summary>
    internal int Line { get; }
}

/// <summary>An .axaml scanned for Loc bindings; every other kind of <c>[key]</c> is ignored.</summary>
internal sealed class XamlFile
{
    internal XamlFile(SourceLines lines) => Lines = lines;

    internal SourceLines Lines { get; }

    internal List<XamlLocBinding> Bindings { get; } = [];
}

/// <summary>
/// Reads the additional files: a language file is <c>&lt;...&gt;/Localization/&lt;tag&gt;.resx</c> (the base name is the
/// tag), read as XML with line info; an .axaml is scanned for its Loc bindings.
/// </summary>
internal static class SourceFileParser
{
    private const string Binding = "{Binding";
    private const string Source = "Source";
    private const string Static = "x:Static";
    private const string LocInstance = "loc:Loc.Instance";

    internal static bool IsResx(AdditionalText file) => file.Path.EndsWith(".resx", StringComparison.OrdinalIgnoreCase);

    internal static bool IsXaml(AdditionalText file) => file.Path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase);

    /// <summary>A language file, or null when the resx is not one of ours (another directory, a tag that is not a tag).</summary>
    internal static ResxFile? ParseResx(AdditionalText file, CancellationToken cancellation)
    {
        var tag = LanguageTagOf(file.Path.Replace('\\', '/'));
        if (tag is null) return null;
        var text = file.GetText(cancellation)?.ToString();
        if (text is null) return null;

        var resx = new ResxFile(new SourceLines(file.Path, text), tag);
        XDocument document;
        try
        {
            document = XDocument.Load(new StringReader(text), LoadOptions.SetLineInfo);
        }
        catch (XmlException exception)
        {
            resx.ParseDiagnostics.Add(Diagnostic.Create(
                Floc.BadFormatString,
                resx.Lines.At(Math.Max(1, exception.LineNumber)),
                "the file", tag, "not well-formed XML: " + exception.Message));
            return resx;
        }

        if (document.Root is not { } root) return resx;
        foreach (var element in root.Elements())
        {
            if (element.Name.LocalName != "data") continue;

            // A resx may also carry file and binary resources; those are not localization texts.
            if (element.Attribute("type") is not null || element.Attribute("mimetype") is not null) continue;

            var name = (string?)element.Attribute("name");
            var line = ((IXmlLineInfo)element).LineNumber;
            if (name is null)
            {
                resx.ParseDiagnostics.Add(Diagnostic.Create(
                    Floc.IllegalKey, resx.Lines.At(line), "(no name)", "the <data> element has no name attribute"));
                continue;
            }

            var feature = (string?)element.Attribute("feature");

            // The language's own metadata (language.*, format.*) is the only thing that carries no feature.
            if (feature is null && !IsMetadataKey(name))
            {
                resx.ParseDiagnostics.Add(Diagnostic.Create(
                    Floc.IllegalKey, resx.Lines.At(line), name, "the <data> element has no 'feature' attribute"));
                continue;
            }

            // The feature names the generated class (diff → DiffStrings), so it has to be an identifier.
            if (feature is not null && !IsFeatureName(feature))
            {
                resx.ParseDiagnostics.Add(Diagnostic.Create(
                    Floc.IllegalKey, resx.Lines.At(line), name, $"the feature '{feature}' does not match [a-z][A-Za-z0-9]*"));
                continue;
            }

            var value = element.Elements().FirstOrDefault(static child => child.Name.LocalName == "value")?.Value ?? "";
            resx.Entries.Add(new ResxEntry(resx.Lines, name, value, feature, line));
        }

        return resx;
    }

    /// <summary>True for the reserved <c>language.*</c> and <c>format.*</c> keys, which describe the language itself.</summary>
    internal static bool IsMetadataKey(string key) =>
        key.StartsWith("language.", StringComparison.Ordinal) || key.StartsWith("format.", StringComparison.Ordinal);

    private static bool IsFeatureName(string feature)
    {
        if (feature.Length == 0 || feature[0] < 'a' || feature[0] > 'z') return false;
        foreach (var c in feature)
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))) return false;
        return true;
    }

    internal static XamlFile? ParseXaml(AdditionalText file, CancellationToken cancellation)
    {
        var text = file.GetText(cancellation)?.ToString();
        if (text is null) return null;

        var xaml = new XamlFile(new SourceLines(file.Path, text));

        // Most views bind no Loc text at all; those need no XML parse.
        if (text.IndexOf(LocInstance, StringComparison.Ordinal) < 0) return xaml;

        XDocument document;
        try
        {
            document = XDocument.Load(new StringReader(text), LoadOptions.SetLineInfo);
        }
        catch (XmlException)
        {
            // The XAML compiler reports the broken markup itself; the generator has nothing to add.
            return xaml;
        }

        foreach (var element in document.Root?.DescendantsAndSelf() ?? [])
            foreach (var attribute in element.Attributes())
                ScanBindings(attribute.Value, ((IXmlLineInfo)attribute).LineNumber, xaml.Bindings);

        return xaml;
    }

    /// <summary>The language tag a <c>Localization/&lt;tag&gt;.resx</c> names, or null when the file is not one of ours.</summary>
    private static string? LanguageTagOf(string path)
    {
        var segments = path.Split('/');
        if (segments.Length < 2) return null;
        if (!string.Equals(segments[segments.Length - 2], "Localization", StringComparison.OrdinalIgnoreCase)) return null;

        var name = segments[segments.Length - 1];
        var dot = name.LastIndexOf('.');
        if (dot <= 0) return null;

        var tag = name.Substring(0, dot);
        foreach (var c in tag)
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                return null;

        return tag;
    }

    private static void ScanBindings(string value, int line, List<XamlLocBinding> bindings)
    {
        var pos = 0;
        while (pos < value.Length)
        {
            var start = value.IndexOf(Binding, pos, StringComparison.Ordinal);
            if (start < 0) return;
            var end = BindingEnd(value, start);
            if (HasLocSource(value, start, end))
            {
                var j = SkipWhitespace(value, start + Binding.Length);
                if (j < end && value[j] == '[')
                {
                    var close = value.IndexOf(']', j + 1);
                    bindings.Add(close < 0 || close >= end
                        ? new XamlLocBinding(value.Substring(j + 1, end - j - 1), true, line)
                        : new XamlLocBinding(value.Substring(j + 1, close - j - 1), false, line));
                }
            }

            pos = Math.Max(end, start + 1);
        }
    }

    private static int BindingEnd(string value, int start)
    {
        var depth = 0;
        for (var i = start; i < value.Length; i++)
        {
            if (value[i] == '{')
                depth++;
            else if (value[i] == '}' && --depth == 0)
                return i + 1;
        }

        return value.Length;
    }

    /// <summary>Whether the binding between <paramref name="start"/> and <paramref name="end"/> carries the Loc source.</summary>
    private static bool HasLocSource(string value, int start, int end)
    {
        var pos = start;
        while (true)
        {
            var at = value.IndexOf(Source, pos, end - pos < Source.Length ? 0 : end - pos - Source.Length + 1, StringComparison.Ordinal);
            if (at < 0) return false;
            pos = at + Source.Length;
            var q = SkipWhitespace(value, pos);
            if (q >= end || value[q] != '=') continue;
            q = SkipWhitespace(value, q + 1);
            if (q >= end || value[q] != '{') continue;
            q = SkipWhitespace(value, q + 1);
            if (!StartsWithAt(value, Static, q, end)) continue;
            q = SkipWhitespace(value, q + Static.Length);
            if (!StartsWithAt(value, LocInstance, q, end)) continue;
            q = SkipWhitespace(value, q + LocInstance.Length);
            if (q < end && value[q] == '}') return true;
        }
    }

    private static bool StartsWithAt(string value, string word, int pos, int end) =>
        pos + word.Length <= end && string.CompareOrdinal(value, pos, word, 0, word.Length) == 0;

    private static int SkipWhitespace(string value, int pos)
    {
        while (pos < value.Length && char.IsWhiteSpace(value[pos])) pos++;
        return pos;
    }
}
