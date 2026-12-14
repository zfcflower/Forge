using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// Single-element indent spacer and ancestor guide-line renderer for tree rows, replacing per-level
/// <c>ItemsControl</c> templates with one lightweight leaf control (zero child controls).
/// </summary>
internal sealed class IndentGuideControl : Control
{
    public static readonly StyledProperty<int> DepthProperty =
        AvaloniaProperty.Register<IndentGuideControl, int>(nameof(Depth), defaultValue: -1);

    public static readonly StyledProperty<int> GuideMaskProperty =
        AvaloniaProperty.Register<IndentGuideControl, int>(nameof(GuideMask), defaultValue: 0);

    private const double LineInset = 11;

    private ThemeVariant? brushTheme;
    private IBrush? borderBrush;

    static IndentGuideControl()
    {
        AffectsMeasure<IndentGuideControl>(DepthProperty, GuideMaskProperty);
        AffectsRender<IndentGuideControl>(DepthProperty, GuideMaskProperty);
    }

    /// <summary>Fixed indent depth without guide lines when >= 0 (used by the project tree).</summary>
    public int Depth
    {
        get => GetValue(DepthProperty);
        set => SetValue(DepthProperty, value);
    }

    /// <summary>Bitmask of expanded ancestor depths (used when <see cref="Depth"/> is negative).</summary>
    public int GuideMask
    {
        get => GetValue(GuideMaskProperty);
        set => SetValue(GuideMaskProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var depth = Depth;
        var count = depth >= 0
            ? Math.Clamp(depth, 0, 31)
            : BitOperations.PopCount((uint)GuideMask);
        return new Size(count * IndentMarks.Step, 0);
    }

    public override void Render(DrawingContext context)
    {
        if (Depth >= 0)
        {
            return;
        }

        var mask = GuideMask;
        if (mask == 0)
        {
            return;
        }

        var brush = ResolveBorderBrush();
        if (brush is null)
        {
            return;
        }

        var count = BitOperations.PopCount((uint)mask);
        var height = Bounds.Height;
        if (height <= 0)
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            context.FillRectangle(brush, new Rect(i * IndentMarks.Step + LineInset, 0, 1, height));
        }
    }

    private IBrush? ResolveBorderBrush()
    {
        var theme = ActualThemeVariant;
        if (!Equals(brushTheme, theme))
        {
            brushTheme = theme;
            borderBrush = this.TryFindResource("BorderBrush", theme, out var found) && found is IBrush b ? b : null;
        }

        return borderBrush;
    }
}
