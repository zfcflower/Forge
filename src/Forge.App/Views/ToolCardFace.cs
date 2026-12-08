using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>What a tool card's status slot shows.</summary>
internal enum ToolCardMark
{
    None,
    Running,
    Waiting,
    Failed,
    Succeeded,
}

/// <summary>
/// The face of one tool card (<see cref="ToolRowViewModel"/>): the kind icon, the tool's name and its status mark on one line,
/// the body line under them. One control draws all of it. A card is the transcript's most repeated row content (a busy turn
/// carries dozens), and the composed face it replaces - a stack, a grid, two text blocks with runs, four templated icons each a
/// border, viewbox, canvas and path, and a spinner - cost ~35 visuals and their bindings per card (see "工具卡片组" in the
/// app SPEC for the measurement). The button around it keeps the click, focus, hover and automation.
/// <para>
/// Only the turning glyph of a running call stays a control (<see cref="WaitingGlyph"/> owns the animation); it is created the
/// first time the card's call runs, so a card loaded from history never has one.
/// </para>
/// <para>
/// The row is read while the face is attached and is followed through its own change notifications, so a pooled face holds no
/// subscription on a row it no longer shows; the brushes, font and icons come from the resources at draw time and are dropped
/// when the theme or the resources change, like <see cref="TimelineGutter"/>.
/// </para>
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1001:Types that own disposable fields should be disposable",
    Justification = "Avalonia never disposes a Control: it calls Detach, not Dispose. The cached TextLayouts are replaced on every refresh and die with the control, like every other cached brush and layout the renderer holds.")]
internal sealed class ToolCardFace : Control
{
    private const double IconSize = 13;
    private const double IconGrid = 24;
    private const double NameGapBefore = 5;
    private const double NameGapAfter = 6;
    private const double LineGap = 3;

    private ToolRowViewModel? row;
    private bool attached;
    private WaitingGlyph? glyph;
    private TextLayout? name;
    private double nameRoom = double.NaN;
    private TextLayout? body;
    private double bodyWidth = double.NaN;
    private Geometry? kindIcon;
    private Rect markRect;

    public ToolCardFace()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => ResourcesStale();
        ResourcesChanged += (_, _) => ResourcesStale();
    }

    /// <summary>The status mark the last render drew: what a reader sees in the slot, not what the row says it should be.</summary>
    internal ToolCardMark PaintedMark { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        Hook();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Unhook();
        TextStale();
        attached = false;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (attached)
        {
            Unhook();
            Hook();
        }
    }

    private void Hook()
    {
        row = DataContext as ToolRowViewModel;
        if (row is not null)
        {
            row.PropertyChanged += OnRowChanged;
        }

        TextStale();
        kindIcon = null;
        MarkChanged();
    }

    private void Unhook()
    {
        if (row is not null)
        {
            row.PropertyChanged -= OnRowChanged;
            row = null;
        }
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ToolRowViewModel.CardBody) or nameof(ToolRowViewModel.ScriptFailedStat) or nameof(ToolRowViewModel.HasScriptStats):
                // A new line of the same height leaves the bounds alone, so only an explicit invalidation repaints it.
                body?.Dispose();
                body = null;
                InvalidateMeasure();
                InvalidateVisual();
                break;
            case nameof(ToolRowViewModel.IsRunning) or nameof(ToolRowViewModel.IsAwaitingApproval) or nameof(ToolRowViewModel.IsError)
                or nameof(ToolRowViewModel.IsSucceeded):
                MarkChanged();
                break;
        }
    }

    private ToolCardMark Mark() => row switch
    {
        null => ToolCardMark.None,
        { IsRunning: true } => ToolCardMark.Running,
        { IsAwaitingApproval: true } => ToolCardMark.Waiting,
        { IsError: true } => ToolCardMark.Failed,
        { IsSucceeded: true } => ToolCardMark.Succeeded,
        _ => ToolCardMark.None,
    };

    /// <summary>The slot may open or close (the name column moves) and the turning glyph shows only while the call runs.</summary>
    private void MarkChanged()
    {
        var running = Mark() == ToolCardMark.Running;
        if (running && glyph is null)
        {
            glyph = new WaitingGlyph { Width = IconSize, Height = IconSize };
            glyph.Bind(TemplatedControl.ForegroundProperty, glyph.GetResourceObservable("BrandActionBrush"));
            glyph.Bind(PathIcon.DataProperty, glyph.GetResourceObservable("IconRefresh"));
            LogicalChildren.Add(glyph);
            VisualChildren.Add(glyph);
        }

        if (glyph is not null)
        {
            glyph.IsVisible = running;
        }

        InvalidateMeasure();
        InvalidateVisual();
    }

    private void TextStale()
    {
        name?.Dispose();
        name = null;
        body?.Dispose();
        body = null;
    }

    private void ResourcesStale()
    {
        TextStale();
        kindIcon = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private T? Resource<T>(string key) where T : class =>
        this.TryFindResource(key, ActualThemeVariant, out var value) ? value as T : null;

    private double Points(string key, double fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is double size ? size : fallback;

    private Typeface Mono(FontWeight weight) => new(Resource<FontFamily>("FontMono") ?? FontFamily.Default, FontStyle.Normal, weight);

    /// <summary>The name on one line, cut with an ellipsis where it would run into the status slot.</summary>
    private TextLayout NameLine(ToolRowViewModel row, double room)
    {
        if (name is not null && nameRoom.Equals(room))
        {
            return name;
        }

        name?.Dispose();
        nameRoom = room;
        return name = new TextLayout(
            row.Name,
            Mono(FontWeight.SemiBold),
            Points("FontSizeSm", 12),
            Resource<IBrush>("TextPrimaryBrush"),
            textTrimming: TextTrimming.CharacterEllipsis,
            maxWidth: room);
    }

    private double NameRoom(double width, ToolCardMark mark) =>
        Math.Max(0, width - IconSize - NameGapBefore - NameGapAfter - MarkWidth(mark));

    /// <summary>
    /// One line of what went in; a finished script's counts instead, the calls that did not succeed first and coloured, allowed a
    /// second line and an ellipsis.
    /// </summary>
    private TextLayout Body(ToolRowViewModel row, double width)
    {
        var stats = row.HasScriptStats;
        if (body is not null && (!stats || bodyWidth.Equals(width)))
        {
            return body;
        }

        var failed = row.ScriptFailedStat;
        var typeface = Mono(FontWeight.Normal);
        var size = Points("FontSizeXs", 11);
        var overrides = failed.Length > 0 && Resource<IBrush>("StatusErrorBrush") is { } error
            ? new[] { new ValueSpan<TextRunProperties>(0, failed.Length, new GenericTextRunProperties(typeface, size, foregroundBrush: error)) }
            : null;
        body?.Dispose();
        bodyWidth = width;
        return body = new TextLayout(
            failed + row.CardBody,
            typeface,
            size,
            Resource<IBrush>("TextMutedBrush"),
            textWrapping: stats ? TextWrapping.Wrap : TextWrapping.NoWrap,
            textTrimming: stats ? TextTrimming.CharacterEllipsis : TextTrimming.None,
            maxWidth: stats ? width : double.PositiveInfinity,
            maxLines: stats ? 2 : 0,
            textStyleOverrides: overrides);
    }

    private static double MarkWidth(ToolCardMark mark) => mark == ToolCardMark.None ? 0 : IconSize;

    /// <summary>A text line's height rounded up to whole device pixels, as a text block's own layout rounding does.</summary>
    private double Rounded(double height)
    {
        var scale = LayoutHelper.GetLayoutScale(this);
        return Math.Ceiling(height * scale) / scale;
    }

    private double HeaderHeight(TextLayout name) => Math.Max(IconSize, Rounded(name.Height));

    protected override Size MeasureOverride(Size availableSize)
    {
        glyph?.Measure(new Size(IconSize, IconSize));
        if (row is null)
        {
            return default;
        }

        var mark = Mark();
        var header = NameLine(row, NameRoom(availableSize.Width, mark));
        var line = Body(row, availableSize.Width);
        var width = Math.Max(IconSize + NameGapBefore + header.WidthIncludingTrailingWhitespace + NameGapAfter + MarkWidth(mark), line.WidthIncludingTrailingWhitespace);
        return new Size(Math.Min(width, availableSize.Width), HeaderHeight(header) + LineGap + Rounded(line.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var top = row is null ? 0 : (HeaderHeight(NameLine(row, NameRoom(finalSize.Width, Mark()))) - IconSize) / 2;
        markRect = new Rect(finalSize.Width - IconSize, top, IconSize, IconSize);
        glyph?.Arrange(markRect);
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        var mark = Mark();
        PaintedMark = mark;
        if (row is null)
        {
            return;
        }

        var width = Bounds.Width;
        var nameLayout = NameLine(row, NameRoom(width, mark));
        var header = HeaderHeight(nameLayout);
        kindIcon ??= Resource<Geometry>(TimelineNodeMap.IconKey(row.Kind, false));
        DrawIcon(context, kindIcon, Resource<IBrush>("TextMutedBrush"), new Point(0, (header - IconSize) / 2));
        nameLayout.Draw(context, new Point(IconSize + NameGapBefore, (header - nameLayout.Height) / 2));

        var (icon, brush) = mark switch
        {
            ToolCardMark.Succeeded => ("IconCheck", "StatusSuccessBrush"),
            ToolCardMark.Failed => ("IconClose", "StatusErrorBrush"),
            ToolCardMark.Waiting => ("IconClock", "TextMutedBrush"),
            _ => (null, null),
        };
        if (icon is not null)
        {
            DrawIcon(context, Resource<Geometry>(icon), Resource<IBrush>(brush!), markRect.TopLeft);
        }

        Body(row, width).Draw(context, new Point(0, header + LineGap));
    }

    /// <summary>The icon's 24x24 grid scaled into the 13px box, as the icon template's viewbox does.</summary>
    private static void DrawIcon(DrawingContext context, Geometry? geometry, IBrush? brush, Point at)
    {
        if (geometry is null || brush is null)
        {
            return;
        }

        using (context.PushTransform(Matrix.CreateScale(IconSize / IconGrid, IconSize / IconGrid) * Matrix.CreateTranslation(at.X, at.Y)))
        {
            context.DrawGeometry(brush, null, geometry);
        }
    }
}
