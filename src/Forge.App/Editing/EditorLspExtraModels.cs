using Forge.Editor.Lsp;
using Forge.Editor.Text;

namespace Forge.App.Editing;

/// <summary>
/// The signature under the caret: <see cref="Label"/> with the active parameter at [<see cref="ActiveStart"/>, <see cref="ActiveEnd"/>)
/// (equal when the server named none), the signature's documentation, and which of several overloads this is.
/// </summary>
internal sealed record EditorSignatureHelp(
    int Version,
    string Label,
    int ActiveStart,
    int ActiveEnd,
    string? Documentation,
    int Index,
    int Count);

/// <summary>Where else in the document the symbol under the caret occurs, mapped against <see cref="Version"/>.</summary>
internal sealed record EditorLspHighlights(int Version, IReadOnlyList<(int Start, int End)> Ranges);

/// <summary>One workspace symbol, ready to list and to open.</summary>
internal sealed record EditorLspSymbol(string Name, string Detail, SymbolKind Kind, EditorLspDefinitionTarget Target);
