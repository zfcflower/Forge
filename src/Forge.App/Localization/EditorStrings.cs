#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class EditorStrings
{
    /// <summary>“The file exceeds {0} lines; folding is disabled.”</summary>
    public static LocText FoldTooLargeText(int lines) => EditorFoldTooLargeText(TextFormat.Number(lines));

    /// <summary>“The link could not be opened: {0}”.</summary>
    public static LocText LinkFailedText(string reason) => EditorLinkFailedText(LocText.Literal(reason));

}