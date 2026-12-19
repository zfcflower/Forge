using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Forge.App.Workbench.Controls;

/// <summary>
/// The app's one icon surface, and the grid contract it draws by: every icon geometry lives on a 24×24 grid, and the whole
/// grid is scaled uniformly into the icon's box and centred (what a <c>Viewbox</c> does to a 24×24 canvas) instead of the
/// glyph's ink bounds being stretched onto it — Fluent's glyphs only fill part of their grid, so stretching the ink would make
/// a 14 px button icon a size heavier than designed. It also draws the one turn the chrome asks of a glyph
/// (<see cref="Rotated"/>).
/// </summary>
/// <remarks>
/// The icons stay data, defined in one place (<c>Resources/Icons.axaml</c>), filled with <c>Foreground</c>
/// over <c>Background</c>; the control knows no stroke. It paints them itself rather than through a
/// template: a template is a Border, a Viewbox, a Canvas and a Path per glyph, every one of them styled, and the app keeps
/// hundreds of glyphs alive. It exists as its own type so the grid contract applies by type: the stock <c>PathIcon</c> theme
/// is left alone for the built-in controls that use it.
/// </remarks>
internal partial class FluentIcon : PathIcon
{
    /// <summary>The side of the square every icon geometry is drawn on.</summary>
    private const double Grid = 24;

    static FluentIcon()
    {
        AffectsRender<FluentIcon>(DataProperty, ForegroundProperty, BackgroundProperty, RotatedProperty);
    }

    /// <summary>
    /// The chevron contract: <c>chevron_right</c> points right while its row is closed and down once the row is open.
    /// </summary>
    /// <remarks>
    /// The turn is drawn here and not by a <c>tree-chevron</c> style: a style-set <see cref="Visual.RenderTransform"/> never
    /// reaches a <see cref="PathIcon"/> — the glyph's own transform wins, so the style's value is silently dropped, and a
    /// <c>RotateTransform.Angle</c> setter is dropped with it. Treating the turn as part of the icon's own contract is what
    /// keeps one chevron behaving like the next.
    /// </remarks>
    /// <summary>Whether the glyph is drawn a quarter turn clockwise.</summary>
    [GeneratedStyledProperty]
    public partial bool Rotated { get; set; }

    /// <summary>The grid scaled uniformly into the space on offer; with no bound on either side it is the grid itself.</summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        var scale = Math.Min(availableSize.Width / Grid, availableSize.Height / Grid);
        return double.IsPositiveInfinity(scale) ? new Size(Grid, Grid) : new Size(Grid * scale, Grid * scale);
    }

    protected override Size ArrangeOverride(Size finalSize) => finalSize;

    public override void Render(DrawingContext context)
    {
        var box = new Rect(Bounds.Size);
        if (Background is { } background)
        {
            context.FillRectangle(background, box);
        }

        if (Data is not { } data || Foreground is not { } foreground)
        {
            return;
        }

        var scale = Math.Min(box.Width, box.Height) / Grid;
        Matrix place;
        if (Rotated)
        {
            // 90 deg clockwise around the control's centre without allocating a RotateTransform object.
            place = new Matrix(
                0,
                scale,
                -scale,
                0,
                (box.Width + Grid * scale) / 2,
                (box.Height - Grid * scale) / 2);
        }
        else
        {
            place = Matrix.CreateScale(scale, scale)
                    * Matrix.CreateTranslation((box.Width - Grid * scale) / 2, (box.Height - Grid * scale) / 2);
        }

        using (context.PushTransform(place))
        {
            context.DrawGeometry(foreground, null, data);
        }
    }
}
