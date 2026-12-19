using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Forge.App.Views;

/// <summary>
/// A hand-drawn wavy rule: the round-end divider the turn's numbers sit on. Avalonia's <c>TextDecoration</c> can only draw
/// straight strokes (solid or dashed), so the wave is one cached <see cref="StreamGeometry"/> of the visible width.
/// </summary>
internal sealed partial class WavyUnderline : Control
{
    /// <summary>One period, in DIP: the wave crests every 6 px.</summary>
    private const double WaveLength = 6;

    private const double Amplitude = 1.1;

    private StreamGeometry? cachedGeometry;
    private double cachedWidth = -1;
    private double cachedHeight = -1;
    private IBrush? cachedBrush;
    private IPen? cachedPen;

    static WavyUnderline() => AffectsRender<WavyUnderline>(StrokeProperty);

    [GeneratedStyledProperty]
    public partial IBrush? Stroke { get; set; }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 1 || Stroke is not { } brush)
        {
            return;
        }

        if (cachedGeometry is null || Math.Abs(cachedWidth - width) > 0.25 || Math.Abs(cachedHeight - height) > 0.25)
        {
            var mid = (height - 1) / 2;
            var geometry = new StreamGeometry();
            using (var path = geometry.Open())
            {
                // Approximate each 6 px period with two quadratic Bezier half-waves (4x fewer verbs than 0.75 px LineTo steps).
                const double half = WaveLength / 2;
                const double quarter = WaveLength / 4;
                const double controlAmp = Amplitude * 1.57;
                path.BeginFigure(new Point(0, mid), isFilled: false);
                var x = 0d;
                var sign = 1d;
                while (x < width)
                {
                    var endX = Math.Min(x + half, width);
                    var frac = (endX - x) / half;
                    var ctrlX = x + quarter * frac;
                    path.QuadraticBezierTo(new Point(ctrlX, mid + sign * controlAmp * frac), new Point(endX, mid));
                    x = endX;
                    sign = -sign;
                }
            }

            cachedGeometry = geometry;
            cachedWidth = width;
            cachedHeight = height;
        }

        if (!ReferenceEquals(cachedBrush, brush) || cachedPen is null)
        {
            cachedBrush = brush;
            cachedPen = brush switch
            {
                IImmutableBrush immutable => new ImmutablePen(immutable, 1),
                ISolidColorBrush solid => new ImmutablePen(new ImmutableSolidColorBrush(solid.Color, solid.Opacity), 1),
                _ => new Pen(brush, 1),
            };
        }

        context.DrawGeometry(null, cachedPen, cachedGeometry);
    }
}
