using Forge.Editor.Lsp;
using Forge.Editor.Text;

namespace Forge.App.Editing;

/// <summary>
/// The call under the caret: every overload the server named, and which of them the arguments match. Each overload keeps its
/// own active parameter (equal range when the server named none) so the reader can browse the list without losing which
/// argument a signature is talking about.
/// </summary>
internal sealed record EditorSignatureHelp(int Version, IReadOnlyList<EditorSignature> Signatures, int ActiveIndex);

/// <summary>One overload: <see cref="Label"/> with the active parameter at [<see cref="ActiveStart"/>, <see cref="ActiveEnd"/>),
/// and its documentation when the server sent any.</summary>
internal sealed record EditorSignature(string Label, int ActiveStart, int ActiveEnd, string? Documentation);

/// <summary>Where else in the document the symbol under the caret occurs, mapped against <see cref="Version"/>.</summary>
internal sealed record EditorLspHighlights(int Version, IReadOnlyList<(int Start, int End)> Ranges);

/// <summary>One workspace symbol, ready to list and to open.</summary>
internal sealed record EditorLspSymbol(string Name, string Detail, SymbolKind Kind, EditorLspDefinitionTarget Target);
