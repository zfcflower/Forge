using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Forge.Localization.Generator;

/// <summary>
/// One additional file parsed into the small immutable model the pipeline collects: the XML is read once here and never
/// again downstream.
/// </summary>
internal abstract class ParsedFile
{
    private readonly int[] lineStarts;
    private readonly string text;

    protected ParsedFile(string path, string text)
    {
        this.text = text;
        Path = path;
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') starts.Add(i + 1);
        lineStarts = starts.ToArray();
    }

    internal string Path { get; }

    /// <summary>The whole 1-based <paramref name="line"/> of this file, as a diagnostic location.</summary>
    internal Location At(int line)
    {
        var index = Math.Max(0, Math.Min(line, lineStarts.Length) - 1);
        var start = lineStarts[index];
        var end = index + 1 < lineStarts.Length ? lineStarts[index + 1] : text.Length;
        while (end > start && (text[end - 1] == '\n' || text[end - 1] == '\r')) end--;
        var length = Math.Max(0, end - start);
        return Location.Create(
            Path,
            new TextSpan(start, length),
            new LinePositionSpan(new LinePosition(index, 0), new LinePosition(index, length)));
    }
}

/// <summary>One <c>&lt;data&gt;</c> of a resx: a key, its text, and the line the element sits on.</summary>
internal sealed class ResxEntry
{
    internal ResxEntry(ResxFile file, string key, string value, int line)
    {
        File = file;
        Key = key;
        Value = value;
        Line = line;
    }

    internal ResxFile File { get; }
    internal string Key { get; }
    internal string Value { get; }
    internal int Line { get; }
}

/// <summary>A .resx under <c>Text/&lt;tag&gt;</c>: either one feature's texts or the tag's <c>_language.resx</c>.</summary>
internal sealed class ResxFile : ParsedFile
{
    internal ResxFile(string path, string text, string tag, string? feature)
        : base(path, text)
    {
        Tag = tag;
        Feature = feature;
    }

    internal string Tag { get; }

    /// <summary>The feature's name; null when this file is the tag's _language.resx.</summary>
    internal string? Feature { get; }

    internal List<ResxEntry> Entries { get; } = [];

    internal List<Diagnostic> ParseDiagnostics { get; } = [];

    internal bool IsMetadata => Feature is null;
}

/// <summary>A .resx that names a <c>Text</c> segment but does not sit in the fixed layout: a diagnostic, nothing else.</summary>
internal sealed class UnplacedFile : ParsedFile
{
    internal UnplacedFile(string path, string text)
        : base(path, text)
    {
    }

    internal List<Diagnostic> ParseDiagnostics { get; } = [];
}

/// <summary>One <c>{Binding [key], Source={x:Static loc:Loc.Instance}}</c> in an .axaml attribute value.</summary>
internal sealed class XamlLocBinding
{
    internal XamlLocBinding(string? key, bool unclosed, int line, string raw)
    {
        Key = key;
        Unclosed = unclosed;
        Line = line;
        Raw = raw;
    }

    /// <summary>The key between the brackets; null when the path is not closed.</summary>
    internal string? Key { get; }

    internal bool Unclosed { get; }

    /// <summary>The line the attribute holding this binding starts on.</summary>
    internal int Line { get; }

    /// <summary>The key text as written (the tail after the bracket when the path is not closed).</summary>
    internal string Raw { get; }
}

/// <summary>An .axaml scanned for Loc bindings; every other kind of <c>[key]</c> is ignored.</summary>
internal sealed class XamlFile : ParsedFile
{
    internal XamlFile(string path, string text)
        : base(path, text)
    {
    }

    internal List<XamlLocBinding> Bindings { get; } = [];
}

/// <summary>
/// Reads the additional files: path classification against the fixed <c>Localization/Text/&lt;tag&gt;/&lt;feature&gt;.resx</c>
/// layout, XML over a <see cref="StringReader"/> with line info, and the XAML binding scan.
/// </summary>
internal static class SourceFileParser
{
    private const string Binding = "{Binding";
    private const string Source = "Source";
    private const string Static = "x:Static";
    private const string LocInstance = "loc:Loc.Instance";

    internal static IEnumerable<ParsedFile> Parse(AdditionalText file, CancellationToken cancellation)
    {
        var source = file.GetText(cancellation);
        if (source is null) return [];
        var text = source.ToString();
        cancellation.ThrowIfCancellationRequested();

        var path = file.Path.Replace('\\', '/');
        if (path.EndsWith(".resx", StringComparison.OrdinalIgnoreCase))
            return ParseResx(file.Path, path, text);
        if (path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
            return [ParseXaml(file.Path, text)];
        return [];
    }

    /// <summary>
    /// One language file into the per-feature views the compiler reads: the <c>language.*</c>/<c>format.*</c> entries become
    /// the language metadata, and every other entry joins the file of the feature its <c>feature</c> attribute names.
    /// </summary>
    private static IEnumerable<ParsedFile> ParseResx(string originalPath, string path, string text)
    {
        var tag = LanguageTagOf(path);
        if (tag is null) return [];  // some other project's resx: not ours to read

        var metadata = new ResxFile(originalPath, text, tag, feature: null);
        var byFeature = new Dictionary<string, ResxFile>(StringComparer.Ordinal);
        var order = new List<ResxFile>();
        XDocument document;
        try
        {
            document = XDocument.Load(new StringReader(text), LoadOptions.SetLineInfo);
        }
        catch (XmlException exception)
        {
            metadata.ParseDiagnostics.Add(Diagnostic.Create(
                Floc.BadFormatString,
                metadata.At(Math.Max(1, exception.LineNumber)),
                "the file", tag, "not well-formed XML: " + exception.Message));
            return [metadata];
        }

        var root = document.Root;
        if (root is null) return [metadata];
        foreach (var element in root.Elements())
        {
            if (element.Name.LocalName != "data") continue;

            // A resx may also carry file and binary resources; those are not localization texts.
            if (element.Attribute("type") is not null || element.Attribute("mimetype") is not null) continue;

            var name = (string?)element.Attribute("name");
            var line = ((IXmlLineInfo)element).LineNumber;
            if (name is null)
            {
                metadata.ParseDiagnostics.Add(Diagnostic.Create(
                    Floc.IllegalKey, metadata.At(line), "(no name)", "the <data> element has no name attribute"));
                continue;
            }

            var value = "";
            foreach (var child in element.Elements())
                if (child.Name.LocalName == "value")
                {
                    value = child.Value;
                    break;
                }

            var feature = (string?)element.Attribute("feature");
            if (feature is null)
            {
                // The language's own metadata is the only thing that carries no feature.
                if (!IsMetadataKey(name))
                {
                    metadata.ParseDiagnostics.Add(Diagnostic.Create(
                        Floc.IllegalKey, metadata.At(line), name, "the <data> element has no 'feature' attribute"));
                    continue;
                }

                metadata.Entries.Add(new ResxEntry(metadata, name, value, line));
                continue;
            }

            if (!byFeature.TryGetValue(feature, out var file))
            {
                file = new ResxFile(originalPath, text, tag, feature);
                byFeature.Add(feature, file);
                order.Add(file);
            }

            file.Entries.Add(new ResxEntry(file, name, value, line));
        }

        return [metadata, .. order];
    }

    /// <summary>The language tag a <c>Localization/&lt;tag&gt;.resx</c> names, or null when the file is not one of ours.</summary>
    private static string? LanguageTagOf(string path)
    {
        var segments = path.Split('/');
        if (segments.Length < 2) return null;

        var directory = segments[segments.Length - 2];
        if (!string.Equals(directory, "Localization", StringComparison.OrdinalIgnoreCase)) return null;

        var name = segments[segments.Length - 1];
        var dot = name.LastIndexOf('.');
        if (dot <= 0) return null;

        var tag = name.Substring(0, dot);
        foreach (var c in tag)
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                return null;

        return tag;
    }

    /// <summary>True for the reserved <c>language.*</c> and <c>format.*</c> keys, which describe the language itself.</summary>
    private static bool IsMetadataKey(string key) =>
        key.StartsWith("language.", StringComparison.Ordinal) || key.StartsWith("format.", StringComparison.Ordinal);

    private static XamlFile ParseXaml(string originalPath, string text)
    {
        var xaml = new XamlFile(originalPath, text);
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

        var root = document.Root;
        if (root is null) return xaml;
        foreach (var element in root.DescendantsAndSelf())
            foreach (var attribute in element.Attributes())
                ScanBindings(attribute.Value, ((IXmlLineInfo)attribute).LineNumber, xaml.Bindings);

        return xaml;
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
                    if (close < 0 || close >= end)
                        bindings.Add(new XamlLocBinding(null, true, line, value.Substring(j + 1, Math.Min(end, value.Length) - j - 1)));
                    else
                        bindings.Add(new XamlLocBinding(value.Substring(j + 1, close - j - 1), false, line, value.Substring(j + 1, close - j - 1)));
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
            else if (value[i] == '}')
            {
                depth--;
                if (depth == 0) return i + 1;
            }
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
            var q = SkipWhitespace(value, at + Source.Length);
            if (q >= end || value[q] != '=') { pos = at + Source.Length; continue; }
            q = SkipWhitespace(value, q + 1);
            if (q >= end || value[q] != '{') { pos = at + Source.Length; continue; }
            q = SkipWhitespace(value, q + 1);
            if (!StartsWithAt(value, Static, q, end)) { pos = at + Source.Length; continue; }
            q = SkipWhitespace(value, q + Static.Length);
            if (!StartsWithAt(value, LocInstance, q, end)) { pos = at + Source.Length; continue; }
            q = SkipWhitespace(value, q + LocInstance.Length);
            if (q < end && value[q] == '}') return true;
            pos = at + Source.Length;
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
