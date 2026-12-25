using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The corner connector a parent session's child sessions hang on, painted over the row it belongs to: the parent session
/// row draws the short stem leaving its expand chevron downwards, and each child session row draws the vertical run under
/// that chevron plus the elbow turning into its own row, ended by an arrowhead before the row's icon. It measures to
/// nothing and is laid out over the row, so no column moves: the stem sits on the chevron cell's centre
/// (<see cref="IndentMarks.RowInset"/> + half of <see cref="IndentMarks.ChevronSlot"/> inside the row's content), and the
/// arrow tip stops <see cref="ArrowGap"/> before the child's icon.
/// </summary>
internal sealed class SessionConnectorControl : Control
{
    public static readonly StyledProperty<int> DepthProperty =
        AvaloniaProperty.Register<SessionConnectorControl, int>(nameof(Depth));

    public static readonly StyledProperty<TreeConnector> ConnectorProperty =
        AvaloniaProperty.Register<SessionConnectorControl, TreeConnector>(nameof(Connector));

    /// <summary>Where the stem sits inside a row's content: the middle of the 10 px chevron column after its 6 px gutter.</summary>
    private const double StemInset = IndentMarks.RowInset + (IndentMarks.ChevronSlot / 2d);

    /// <summary>The arrow tip stops this far before the child row's icon.</summary>
    private const double ArrowGap = 4;

    /// <summary>The elbow's corner radius, and the arrowhead's reach backwards from its tip.</summary>
    private const double CornerRadius = 3;
    private const double HeadLength = 4.5;
    private const double HeadHalf = 3.4;

    /// <summary>The expand chevron's glyph is 12 px tall and centred on the row, so its bottom is this far below the mid-line.</summary>
    private const double ChevronHalfHeight = 6;

    /// <summary>The gap between the chevron glyph and the stem that leaves it.</summary>
    private const double StemGap = 2;

    /// <summary>The guide ink is the muted text colour held back, so a connector reads as a guide and never as a row mark.</summary>
    private const double InkOpacity = 0.55;

    private ThemeVariant? inkTheme;
    private IPen? ink;

    static SessionConnectorControl()
    {
        AffectsMeasure<SessionConnectorControl>(DepthProperty);
        AffectsRender<SessionConnectorControl>(DepthProperty, ConnectorProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<SessionConnectorControl>(false);
    }

    /// <summary>The row's indent level; the connector is anchored to the chevron cell of the level above it.</summary>
    public int Depth
    {
        get => GetValue(DepthProperty);
        set => SetValue(DepthProperty, value);
    }

    /// <summary>Which piece of the connector this row draws.</summary>
    public TreeConnector Connector
    {
        get => GetValue(ConnectorProperty);
        set => SetValue(ConnectorProperty, value);
    }

    /// <summary>Drawn across the row rather than inside it, so the row's columns keep their places.</summary>
    protected override Size MeasureOverride(Size availableSize) => default;

    public override void Render(DrawingContext context)
    {
        var connector = Connector;
        var height = Bounds.Height;
        if (connector == TreeConnector.None || height <= 0 || ResolveInk() is not { } pen)
        {
            return;
        }

        var indent = Depth * IndentMarks.Step;
        var elbow = Math.Floor(height / 2) + 0.5;
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            if (connector == TreeConnector.ParentStem)
            {
                // From a 2 px gap under the chevron glyph to the row's bottom edge, where the first child session carries on.
                var stem = indent + StemInset + 0.5;
                path.BeginFigure(new Point(stem, height / 2 + ChevronHalfHeight + StemGap), isFilled: false);
                path.LineTo(new Point(stem, height));
            }
            else
            {
                var last = connector == TreeConnector.ChildLast;
                var stem = indent - IndentMarks.Step + StemInset + 0.5;
                var tip = indent + IndentMarks.IconIndent - ArrowGap;

                path.BeginFigure(new Point(stem, 0), isFilled: false);
                path.LineTo(new Point(stem, last ? elbow - CornerRadius : height));
                path.EndFigure(false);

                path.BeginFigure(new Point(stem, elbow - CornerRadius), isFilled: false);
                path.QuadraticBezierTo(new Point(stem, elbow), new Point(stem + CornerRadius, elbow));
                path.LineTo(new Point(tip - HeadLength, elbow));
                path.EndFigure(false);

                path.BeginFigure(new Point(tip - HeadLength, elbow - HeadHalf), isFilled: false);
                path.LineTo(new Point(tip, elbow));
                path.LineTo(new Point(tip - HeadLength, elbow + HeadHalf));
                path.EndFigure(false);
            }
        }

        using (context.PushOpacity(InkOpacity))
        {
            context.DrawGeometry(null, pen, geometry);
        }
    }

    /// <summary>The muted text brush as a 1 px round-jointed pen, cached per theme like the tree's indent guides.</summary>
    private IPen? ResolveInk()
    {
        var theme = ActualThemeVariant;
        if (!Equals(inkTheme, theme))
        {
            inkTheme = theme;
            ink = this.TryFindResource("TextMutedBrush", theme, out var found) && found is IBrush brush
                ? new Pen(brush, 1) { LineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }
                : null;
        }

        return ink;
    }
}
