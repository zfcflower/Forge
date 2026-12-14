using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Forge.App.Views;

/// <summary>
/// The framework menu's own glyphs, at the app's icon size. Fluent writes both sizes into the <see cref="MenuItem"/> template —
/// the submenu chevron as an 8×16 <see cref="Avalonia.Controls.Shapes.Path"/>, the tick column as a 16 box — and a template value outranks every style,
/// so the chevron is sized on the template child itself once the item has one. The tick is reachable from the sheet
/// (<c>Resources/MenuStyles.axaml</c>, <c>#PART_ToggleIconPresenter</c>) and needs no code.
/// </summary>
internal static class MenuGlyphs
{
    /// <summary>
    /// 8: a glyph that marks a row (a chevron, a tick) sits one step below the app's 12 px icon tier, because it is punctuation
    /// inside the row rather than a control of its own.
    /// </summary>
    private const double Size = 8;

    /// <summary>
    /// Sizes an item's chevron. Only an item with a submenu draws one, and its template parts exist only once it has been
    /// applied — attaching to the visual tree happens before that — so the one write hangs off <see cref="MenuItem.TemplateApplied"/>.
    /// </summary>
    public static void FitSubmenuChevron(MenuItem item) =>
        item.TemplateApplied += (_, _) =>
        {
            foreach (var shape in item.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>())
            {
                if (shape.Name == "PART_ChevronPath")
                {
                    // Stretch is Uniform, so 8 here is the chevron's height; the arrow sits beside the label instead of
                    // standing twice as tall as it.
                    shape.Width = Size;
                    shape.Height = Size;
                }
            }
        };
}
