using System.Buffers;
using System.Collections.Concurrent;
using Forge.Editor.Text;

namespace Forge.Editor.Lsp;

public readonly record struct LspPosition(int Line, int Character)
{
    public override string ToString() => $"{Line}:{Character}";
}

public readonly record struct LspRange(LspPosition Start, LspPosition End)
{
    public override string ToString() => $"{Start}-{End}";
}

public readonly record struct LspLocation(string Uri, LspRange Range);

public static class LspUri
{
    public static string FromPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new Uri(System.IO.Path.GetFullPath(path)).AbsoluteUri;
    }

    /// <summary>
    /// The local path of a <c>file:</c> URI. Servers spell a Windows drive differently (<c>file:///C:/x</c>, and tsserver's
    /// <c>file:///c%3A/x</c> with a lower-case letter and an escaped colon, which the framework reads as the path
    /// <c>/c:/x</c>), and a path that came out wrong made every diagnostic and edit from such a server look like another file's.
    /// </summary>
    public static string? ToPath(string? uri)
    {
        if (uri is null || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
        {
            return null;
        }

        var path = parsed.LocalPath;
        if (OperatingSystem.IsWindows() && path.Length >= 3 && path[0] is '/' or '\\' && char.IsAsciiLetter(path[1]) && path[2] == ':')
        {
            return System.IO.Path.GetFullPath(path[1..]);
        }

        return path;
    }

    public static bool SameFile(string uri, string path) =>
        string.Equals(ToPath(uri), System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
}

public enum DiagnosticSeverity
{
    Error = 1,
    Warning = 2,
    Information = 3,
    Hint = 4,
}

public sealed record LspDiagnosticRelatedInformation(LspLocation Location, string Message);

public sealed record LspDiagnostic(
    LspRange Range,
    DiagnosticSeverity Severity,
    string? Code,
    string? Source,
    string Message,
    IReadOnlyList<LspDiagnosticRelatedInformation>? RelatedInformation = null,
    IReadOnlyList<string>? Tags = null)
{
    /// <summary>Maps the range to document offsets in the given snapshot.</summary>
    public (int Start, int End) ToOffsets(TextSnapshot snapshot, PositionEncoding encoding) =>
        (snapshot.OffsetOfCharacter(Range.Start.Line, Range.Start.Character, encoding),
         snapshot.OffsetOfCharacter(Range.End.Line, Range.End.Character, encoding));
}

/// <summary>Immutable diagnostics of one document at one publish sequence.</summary>
public sealed record DiagnosticSnapshot(string Uri, int? Version, IReadOnlyList<LspDiagnostic> Diagnostics, long Sequence)
{
    public int ErrorCount => Count(DiagnosticSeverity.Error);

    public int WarningCount => Count(DiagnosticSeverity.Warning);

    private int Count(DiagnosticSeverity severity)
    {
        var count = 0;
        foreach (var diagnostic in Diagnostics)
        {
            if (diagnostic.Severity == severity)
            {
                count++;
            }
        }

        return count;
    }
}

public sealed class DiagnosticsChangedEventArgs(DiagnosticSnapshot snapshot, bool removed = false) : EventArgs
{
    public DiagnosticSnapshot Snapshot { get; } = snapshot;

    public bool Removed { get; } = removed;
}

/// <summary>
/// Last diagnostics per document, published as immutable snapshots so the UI can read without locking the server.
/// </summary>
public sealed class DiagnosticsStore
{
    private readonly ConcurrentDictionary<string, DiagnosticSnapshot> _byUri = new(StringComparer.OrdinalIgnoreCase);
    private long _sequence;

    public event EventHandler<DiagnosticsChangedEventArgs>? Changed;

    public DiagnosticSnapshot? Get(string uri) => _byUri.TryGetValue(uri, out var snapshot) ? snapshot : null;

    /// <summary>The set for a file, whichever way the server spelled its URI.</summary>
    public DiagnosticSnapshot? GetForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return Get(LspUri.FromPath(path)) ?? _byUri.Values.FirstOrDefault(snapshot => LspUri.SameFile(snapshot.Uri, path));
    }

    public IReadOnlyList<DiagnosticSnapshot> Snapshot() => [.. _byUri.Values];

    public int DocumentCount => _byUri.Count;

    public void Update(string uri, int? version, IReadOnlyList<LspDiagnostic> diagnostics)
    {
        var snapshot = new DiagnosticSnapshot(uri, version, diagnostics, Interlocked.Increment(ref _sequence));
        _byUri[uri] = snapshot;
        Changed?.Invoke(this, new DiagnosticsChangedEventArgs(snapshot));
    }

    public void Remove(string uri)
    {
        if (_byUri.TryRemove(uri, out _))
        {
            Changed?.Invoke(this, new DiagnosticsChangedEventArgs(new DiagnosticSnapshot(uri, null, [], Interlocked.Increment(ref _sequence)), removed: true));
        }
    }

    public void Clear()
    {
        foreach (var uri in _byUri.Keys)
        {
            Remove(uri);
        }
    }
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1720:Identifiers should not contain type names",
    Justification = "SymbolKind mirrors the LSP specification's own enumeration, whose values 15 and 19 the spec itself names String and Object; the names are the protocol, not Forge's choice.")]
public enum SymbolKind
{
    Unknown = 0,
    File = 1,
    Module = 2,
    Namespace = 3,
    Package = 4,
    Class = 5,
    Method = 6,
    Property = 7,
    Field = 8,
    Constructor = 9,
    Enum = 10,
    Interface = 11,
    Function = 12,
    Variable = 13,
    Constant = 14,
    String = 15,
    Number = 16,
    Boolean = 17,
    Array = 18,
    Object = 19,
    Key = 20,
    Null = 21,
    EnumMember = 22,
    Struct = 23,
    Event = 24,
    Operator = 25,
    TypeParameter = 26,
}

public sealed record DocumentSymbol(
    string Name,
    string? Detail,
    SymbolKind Kind,
    LspRange Range,
    LspRange SelectionRange,
    IReadOnlyList<DocumentSymbol> Children)
{
    /// <summary>Depth-first walk over this symbol and its children.</summary>
    public IEnumerable<DocumentSymbol> Flatten()
    {
        yield return this;
        foreach (var child in Children)
        {
            foreach (var nested in child.Flatten())
            {
                yield return nested;
            }
        }
    }
}

public enum CompletionItemKind
{
    Text = 1,
    Method = 2,
    Function = 3,
    Constructor = 4,
    Field = 5,
    Variable = 6,
    Class = 7,
    Interface = 8,
    Module = 9,
    Property = 10,
    Unit = 11,
    Value = 12,
    Enum = 13,
    Keyword = 14,
    Snippet = 15,
    Color = 16,
    File = 17,
    Reference = 18,
    Folder = 19,
    EnumMember = 20,
    Constant = 21,
    Struct = 22,
    Event = 23,
    Operator = 24,
    TypeParameter = 25,
}

public sealed record LspTextEdit(LspRange Range, string NewText);

/// <summary>The wire <c>insertTextFormat</c>. The client advertises no snippet support, so a server should send plain text.</summary>
public enum InsertTextFormat
{
    PlainText = 1,
    Snippet = 2,
}

public sealed record CompletionItem(
    string Label,
    CompletionItemKind Kind,
    string? Detail,
    string? Documentation,
    string? InsertText,
    LspTextEdit? TextEdit,
    string? SortText,
    InsertTextFormat InsertTextFormat = InsertTextFormat.PlainText,
    IReadOnlyList<LspTextEdit>? AdditionalTextEdits = null,
    string? FilterText = null,
    System.Text.Json.JsonElement? Data = null)
{
    /// <summary>True when the server withheld the item's extra edits (auto-import) until <c>completionItem/resolve</c>.</summary>
    public bool NeedsResolve => Data is not null && AdditionalTextEdits is null;
}

/// <summary>One callable shape of a signature help answer. Parameter ranges index into <see cref="Label"/>.</summary>
public sealed record SignatureInfo(string Label, string? Documentation, IReadOnlyList<LspRange1D> Parameters, int? ActiveParameter);

/// <summary>A half-open character range inside one string (a parameter inside its signature label).</summary>
public readonly record struct LspRange1D(int Start, int End);

public sealed record SignatureHelp(IReadOnlyList<SignatureInfo> Signatures, int ActiveSignature, int ActiveParameter);

public readonly record struct DocumentHighlight(LspRange Range, int Kind);

/// <summary>One match of <c>workspace/symbol</c>; <paramref name="Range"/> is null when the server only knows the file.</summary>
public sealed record WorkspaceSymbolInfo(string Name, SymbolKind Kind, string? ContainerName, string Uri, LspRange? Range);

/// <param name="MalformedItems">Items the server sent with an invalid label, kind, format or edit; they are excluded and must be reported by the caller.</param>
public sealed record CompletionResult(IReadOnlyList<CompletionItem> Items, bool IsIncomplete, int MalformedItems = 0);

/// <summary>One <c>textDocument/hover</c> answer: the text as the server sent it, the symbol's range when it named one,
/// and the markup kind (<c>markdown</c> or <c>plaintext</c>) so the caller knows whether to parse it.</summary>
public sealed record HoverInfo(string Markup, LspRange? Range, string? Kind);

/// <summary>
/// One <c>textDocument/diagnostic</c> answer: either the document's diagnostics or "unchanged since the result id the
/// client sent".
/// </summary>
public sealed record PulledDiagnostics(bool Unchanged, IReadOnlyList<LspDiagnostic> Items, int Malformed = 0, string? ResultId = null)
{
    public static PulledDiagnostics None { get; } = new(false, [], 0, null);
}

public readonly record struct SemanticToken(int Line, int StartChar, int Length, int Type, int ModifierBits = 0, string TypeName = "")
{
    public int EndChar => StartChar + Length;

    /// <summary>Alias of <see cref="ModifierBits"/>, named after the wire field.</summary>
    public int Modifiers => ModifierBits;
}

public sealed record SemanticTokensLegend(IReadOnlyList<string> TokenTypes, IReadOnlyList<string> TokenModifiers)
{
    public static SemanticTokensLegend Empty { get; } = new([], []);

    public string TypeName(int type) => type >= 0 && type < TokenTypes.Count ? TokenTypes[type] : "unknown";

    public IReadOnlyList<string> ModifierNames(int bits)
    {
        if (bits == 0 || TokenModifiers.Count == 0)
        {
            return [];
        }

        var names = new List<string>(2);
        for (var i = 0; i < TokenModifiers.Count && i < 32; i++)
        {
            if ((bits & (1 << i)) != 0)
            {
                names.Add(TokenModifiers[i]);
            }
        }

        return names;
    }
}

public sealed record SemanticTokensResult(string? ResultId, IReadOnlyList<SemanticToken> Tokens, SemanticTokensLegend Legend)
{
    public static SemanticTokensResult Empty(SemanticTokensLegend? legend = null) => new(null, [], legend ?? SemanticTokensLegend.Empty);

    public IReadOnlyList<string> ModifierNames(SemanticToken token) => Legend.ModifierNames(token.ModifierBits);
}
