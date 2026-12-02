using System.Globalization;
using Avalonia.Media;

namespace Forge.App.Prerequisites;

/// <summary>
/// Whether the system can draw a CJK character. Asked once on the UI thread after the window exists (Avalonia's font
/// manager is UI-thread state); the answer feeds a later report, so the row starts as "not checked" rather than claiming
/// boxes that are not there.
/// </summary>
internal static class CjkFontProbe
{
    /// <summary>True when a CJK glyph resolves, false when it does not, null when the manager cannot answer.</summary>
    public static bool? Check()
    {
        try
        {
            var manager = FontManager.Current;
            return manager is null
                ? null
                : manager.TryMatchCharacter(
                    // U+4E2D HAN CHARACTER, written as a code point: the product's sources carry no CJK outside the string tables.
                    0x4E2D,
                    FontStyle.Normal,
                    FontWeight.Normal,
                    FontStretch.Normal,
                    null,
                    CultureInfo.InvariantCulture,
                    out _);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }
}
