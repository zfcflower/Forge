using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Utilities;
using AvaloniaEdit;
using Forge.App.Changes.Markdown;
using Forge.App.Editing;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Views;

/// <summary>
/// The editor hover card's body: diagnostics and the server's answer, laid out once into cached <see cref="TextLayout"/>s and
/// drawn in a single <see cref="Render"/> pass. It replaces the Markdown control tree the card used to host, so a hover
/// costs a parse and one text shaping pass instead of building, measuring and pooling dozens of controls.
/// </summary>
internal sealed class EditorHoverBody : Control
{
    private const double BodyMaxHeight = 260;
    private const double BlockSpacing = 8;
    private const double ListContentIndent = 28;
    private const double ListMarkerWidth = 22;
    private const double CodePaddingX = 10;
    private const double CodePaddingY = 8;
    private const double CodeRadius = 4;
    private const double CodeHeaderGap = 4;
    private const double CopyWidth = 24;
    private const double CopyHeight = 18;
    private const double CopyGap = 6;
    private const double ScrollStep = 48;
    private const double ScrollPrefetch = 96;
    private const double ScrollBarWidth = 3;
    private const double MinContentWidth = 40;

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    [ThreadStatic] private static TextDecorationCollection? underline;
    [ThreadStatic] private static TextDecorationCollection? strikethrough;
    [ThreadStatic] private static TextDecorationCollection? underlineAndStrikethrough;

    private readonly TextEditor editor;
    private EditorLspHoverContent? content;
    private Palette? palette;
    private HoverLayout? layout;
    private double layoutWidth = double.NaN;
    private ThemeVariant? layoutTheme;
    private double scrollOffset;
    private int hoveredCopy = -1;

    public EditorHoverBody(TextEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        this.editor = editor;
        ClipToBounds = true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        editor.ActualThemeVariantChanged += OnEditorThemeChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        editor.ActualThemeVariantChanged -= OnEditorThemeChanged;
        ClearLayout();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnEditorThemeChanged(object? sender, EventArgs e)
    {
        ClearLayout();
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>Replaces the body's content and drops its cached layout.</summary>
    public void SetContent(EditorLspHoverContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        this.content = content;
        scrollOffset = 0;
        hoveredCopy = -1;
        ClearLayout();
        InvalidateMeasure();
        InvalidateVisual();
    }

    internal IReadOnlyList<HoverCodeSummary> CodeBlocks => layout?.Codes ?? [];

    internal IReadOnlyList<string> Texts => layout?.Texts ?? [];

    internal Rect? CopyBounds(int codeIndex)
    {
        if (layout is null || codeIndex < 0 || codeIndex >= layout.CopyItems.Count)
        {
            return null;
        }

        var item = layout.CopyItems[codeIndex];
        return new Rect(Bounds.Width - item.RightInset - item.W, item.Y - scrollOffset, item.W, item.H);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (content is null)
        {
            return default;
        }

        var width = double.IsFinite(availableSize.Width) ? Math.Max(MinContentWidth, availableSize.Width) : 520;
        EnsureLayout(width);
        if (layout is null)
        {
            return default;
        }

        return new Size(Math.Min(width, layout.Width), Math.Min(layout.Height, BodyMaxHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (layout is not null)
        {
            EnsureBuilt(layout, scrollOffset + finalSize.Height);
            var height = layout?.Height ?? 0;
            scrollOffset = Math.Clamp(scrollOffset, 0, Math.Max(0, height - finalSize.Height));
        }

        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        if (layout is null)
        {
            return;
        }

        var bounds = new Rect(Bounds.Size);
        var palette = this.palette;
        if (palette is null)
        {
            return;
        }

        EnsureBuilt(layout, scrollOffset + bounds.Height);
        scrollOffset = Math.Clamp(scrollOffset, 0, MaxScroll);
        var offset = scrollOffset;
        using (context.PushClip(bounds))
        {
            // The whole body is hit-testable: the compositor hit-tests what was drawn, so without a full-size surface a wheel
            // over the gaps between blocks would fall through to the card.
            context.FillRectangle(palette.CardBackground, bounds);
            foreach (var item in layout.Items)
            {
                var y = item.Y - offset;
                if (y + item.H < 0 || y > bounds.Height)
                {
                    continue;
                }

                switch (item.Kind)
                {
                    case HoverItemKind.Text:
                        item.Layout!.Draw(context, new Point(item.X, y));
                        break;

                    case HoverItemKind.Box:
                    {
                        var width = item.Stretch ? Math.Max(item.W, bounds.Width - item.X) : item.W;
                        context.DrawRectangle(item.Fill, item.Pen, new Rect(item.X, y, width, item.H), item.Radius, item.Radius);
                        break;
                    }

                    case HoverItemKind.Copy:
                    {
                        var x = bounds.Width - item.RightInset - item.W;
                        var rect = new Rect(x, y, item.W, item.H);
                        context.DrawRectangle(hoveredCopy == item.CodeIndex ? palette.BrandTint : null, palette.BrandPen, rect, 4, 4);
                        if (palette.CopyGlyph is { } glyph)
                        {
                            const double glyphSide = 12;
                            const double grid = 24;
                            var scale = glyphSide / grid;
                            var place = Matrix.CreateScale(scale, scale)
                                * Matrix.CreateTranslation(x + ((item.W - glyphSide) / 2), y + ((item.H - glyphSide) / 2));
                            using (context.PushTransform(place))
                            {
                                context.DrawGeometry(palette.BrandAction, null, glyph);
                            }
                        }

                        break;
                    }
                }
            }

            if (layout.Height > bounds.Height && bounds.Height > 0)
            {
                var total = Math.Max(layout.Height, layout.EstimatedTotalHeight);
                var thumbHeight = Math.Max(24, bounds.Height * bounds.Height / total);
                var maxScroll = layout.Height - bounds.Height;
                var thumbY = maxScroll <= 0 ? 0 : (bounds.Height - thumbHeight) * (offset / maxScroll);
                context.DrawRectangle(palette.ScrollThumb, null, new Rect(bounds.Width - ScrollBarWidth - 2, thumbY, ScrollBarWidth, thumbHeight), 1.5, 1.5);
            }
        }
    }

    private double MaxScroll => layout is null ? 0 : Math.Max(0, layout.Height - Bounds.Height);

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        var copy = CopyIndexAt(point);
        var link = copy < 0 ? LinkAt(point) : null;
        var interactive = copy >= 0 || (link is not null && MarkdownRenderer.IsOpenable(link));
        if (interactive)
        {
            Cursor = HandCursor;
        }
        else
        {
            ClearValue(CursorProperty);
        }

        if (copy != hoveredCopy)
        {
            hoveredCopy = copy;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        ClearValue(CursorProperty);
        if (hoveredCopy >= 0)
        {
            hoveredCopy = -1;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var point = e.GetPosition(this);
        if (CopyIndexAt(point) is var index and >= 0 && layout is not null)
        {
            e.Handled = true;
            var text = layout.CopyItems[index].CopyText;
            if (!string.IsNullOrEmpty(text) && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                _ = CopyAsync(clipboard, text);
            }

            return;
        }

        if (LinkAt(point) is { } url && MarkdownRenderer.IsOpenable(url))
        {
            e.Handled = true;
            _ = LinkLauncher.OpenAsync(this, url);
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (layout is null)
        {
            return;
        }

        var desired = Math.Max(0, scrollOffset - (e.Delta.Y * ScrollStep));
        EnsureBuilt(layout, desired + Bounds.Height + ScrollPrefetch);
        var max = MaxScroll;
        if (max <= 0)
        {
            return;
        }

        scrollOffset = Math.Clamp(desired, 0, max);
        InvalidateVisual();
        e.Handled = true;
    }

    private static async Task CopyAsync(IClipboard clipboard, string text)
    {
        try
        {
            await clipboard.SetTextAsync(text).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"copy failed: {exception.Message}");
        }
    }

    private int CopyIndexAt(Point point)
    {
        if (layout is null)
        {
            return -1;
        }

        var contentY = point.Y + scrollOffset;
        for (var index = 0; index < layout.CopyItems.Count; index++)
        {
            var item = layout.CopyItems[index];
            var x = Bounds.Width - item.RightInset - item.W;
            if (point.X >= x && point.X <= x + item.W && contentY >= item.Y && contentY <= item.Y + item.H)
            {
                return index;
            }
        }

        return -1;
    }

    private string? LinkAt(Point point)
    {
        if (layout is null)
        {
            return null;
        }

        var contentY = point.Y + scrollOffset;
        foreach (var item in layout.Items)
        {
            if (item is not { Kind: HoverItemKind.Text, Links: { Count: > 0 } links })
            {
                continue;
            }

            var localY = contentY - item.Y;
            if (point.X < item.X || point.X > item.X + item.W || localY < 0 || localY > item.H)
            {
                continue;
            }

            var hit = item.Layout!.HitTestPoint(new Point(point.X - item.X, localY));
            if (!hit.IsInside)
            {
                continue;
            }

            foreach (var link in links)
            {
                if (hit.TextPosition >= link.Start && hit.TextPosition < link.Start + link.Length)
                {
                    return link.Url;
                }
            }
        }

        return null;
    }

    private void ClearLayout()
    {
        layout?.Release();
        layout = null;
        layoutWidth = double.NaN;
        layoutTheme = null;
    }

    private void EnsureLayout(double width)
    {
        var theme = editor.ActualThemeVariant;
        if (layout is not null && layoutWidth == width && layoutTheme == theme)
        {
            return;
        }

        ClearLayout();
        layoutWidth = width;
        layoutTheme = theme;
        palette = ResolvePalette(theme);
        if (content is null)
        {
            return;
        }

        var builder = new Builder(palette, width);
        try
        {
            Build(builder, content);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Markdown.ZLogWarning($"could not render hover markdown: {exception.Message}");
            builder = BuildFallback(builder, content);
        }

        layout = new HoverLayout { Builder = builder };
        EnsureBuilt(layout, scrollOffset + BodyMaxHeight);
        scrollOffset = Math.Clamp(scrollOffset, 0, MaxScroll);
    }

    private void Build(Builder builder, EditorLspHoverContent value)
    {
        var y = 0.0;
        BuildDiagnostics(builder, value.Diagnostics, ref y);
        if (value.Markup.Length == 0)
        {
            builder.NextY = y;
            return;
        }

        if (!value.IsMarkdown)
        {
            BuildPlainAnswer(builder, value, ref y);
            builder.NextY = y;
            return;
        }

        if (value.Diagnostics.Count > 0)
        {
            y += BlockSpacing;
        }

        var blocks = MarkdownBlockParser.Parse(SplitLines(value.Markup), final: true);
        builder.NextY = y;
        var first = true;
        foreach (var block in blocks)
        {
            if (block.Kind == MdBlockKind.List && block.Items.Count > 0)
            {
                var number = block.Items[0].Number ?? 1;
                for (var item = 0; item < block.Items.Count; item++)
                {
                    builder.Units.Add(new BuildUnit
                    {
                        Gap = first ? 0 : item == 0 ? BlockSpacing : 2,
                        ListItem = block.Items[item],
                        MarkerNumber = number + item,
                        Ordered = block.Ordered,
                    });
                    first = false;
                }
            }
            else
            {
                builder.Units.Add(new BuildUnit { Gap = first ? 0 : BlockSpacing, Block = block });
                first = false;
            }
        }
    }

    private void BuildDiagnostics(Builder builder, IReadOnlyList<string> diagnostics, ref double y)
    {
        var palette = builder.Palette;
        for (var index = 0; index < diagnostics.Count; index++)
        {
            if (index > 0)
            {
                y += 2;
            }

            var layout = CreateText(diagnostics[index], palette.UiNormal, palette.FontSm, palette.Error, builder.Width, TextWrapping.Wrap);
            if (layout is null)
            {
                continue;
            }

            builder.AddText(diagnostics[index], layout, 0, y, null);
            y += layout.Height;
        }
    }

    private void BuildPlainAnswer(Builder builder, EditorLspHoverContent value, ref double y)
    {
        var palette = builder.Palette;
        if (value.Diagnostics.Count > 0)
        {
            y += BlockSpacing;
        }

        var plain = CreateText(value.Markup, palette.UiNormal, palette.FontBase, palette.Primary, builder.Width, TextWrapping.Wrap);
        if (plain is null)
        {
            return;
        }

        builder.AddText(value.Markup, plain, 0, y, null);
        y += plain.Height;
    }

    /// <summary>Shows the raw diagnostics and answer as plain text when laying out the Markdown body fails.</summary>
    private Builder BuildFallback(Builder failed, EditorLspHoverContent value)
    {
        var palette = failed.Palette;
        var width = failed.Width;
        failed.Release();
        var builder = new Builder(palette, width);
        var y = 0.0;
        BuildDiagnostics(builder, value.Diagnostics, ref y);
        if (value.Markup.Length > 0)
        {
            BuildPlainAnswer(builder, value, ref y);
        }

        builder.NextY = y;
        return builder;
    }

    private void EnsureBuilt(HoverLayout owner, double targetHeight)
    {
        var builder = owner.Builder;
        try
        {
            while (!builder.AllBuilt && builder.NextY < targetHeight)
            {
                var unit = builder.Units[builder.NextUnit];
                builder.NextY += unit.Gap;
                if (unit.ListItem is { } item)
                {
                    builder.NextY = BuildListItem(builder, unit, item, builder.NextY);
                }
                else if (unit.Block is { } block)
                {
                    builder.NextY = BuildBlock(builder, block, 0, builder.Width, inQuote: false, builder.NextY);
                }

                builder.NextUnit++;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Markdown.ZLogWarning($"could not render hover markdown: {exception.Message}");
            var width = builder.Width;
            layout = new HoverLayout
            {
                Builder = content is { } value ? BuildFallback(builder, value) : new Builder(builder.Palette, width),
            };
        }
    }

    private double BuildListItem(Builder builder, BuildUnit unit, MdListItem item, double y)
    {
        var palette = builder.Palette;
        var markerText = item.Checked is { } done
            ? done ? "☑" : "☐"
            : unit.Ordered ? unit.MarkerNumber.ToString(CultureInfo.InvariantCulture) + "." : "•";
        var markerBrush = item.Checked == true ? palette.BrandAction : palette.Secondary;
        var marker = CreateText(markerText, palette.UiNormal, palette.FontBase, markerBrush, ListMarkerWidth, TextWrapping.NoWrap);
        var start = y;
        y = BuildBlocks(builder, item.Blocks, ListContentIndent, Math.Max(MinContentWidth, builder.Width - ListContentIndent), 2, inQuote: false, y);
        if (marker is not null)
        {
            builder.Texts.Add(markerText);
            builder.Items.Add(new HoverItem
            {
                Kind = HoverItemKind.Text,
                X = Math.Max(0, ListMarkerWidth - marker.Width),
                Y = start,
                W = marker.Width,
                H = marker.Height,
                Layout = marker,
            });
            y = Math.Max(y, start + marker.Height);
        }

        return y;
    }

    private double BuildBlocks(Builder builder, IReadOnlyList<MdBlock> blocks, double x, double width, double spacing, bool inQuote, double y)
    {
        for (var index = 0; index < blocks.Count; index++)
        {
            if (index > 0)
            {
                y += spacing;
            }

            y = BuildBlock(builder, blocks[index], x, width, inQuote, y);
        }

        return y;
    }

    private double BuildBlock(Builder builder, MdBlock block, double x, double width, bool inQuote, double y)
    {
        var palette = builder.Palette;
        switch (block.Kind)
        {
            case MdBlockKind.Paragraph:
                return AddInlines(builder, block.Inlines, x, width, y, FontWeight.Normal, palette.FontBase, inQuote ? palette.Secondary : palette.Primary, TextAlignment.Left);

            case MdBlockKind.Heading:
            {
                var (size, weight, brush) = block.Level switch
                {
                    1 => (palette.FontXl, FontWeight.Bold, palette.Primary),
                    2 => (palette.FontLg, FontWeight.Bold, palette.Primary),
                    3 => (palette.FontMd, FontWeight.SemiBold, palette.Primary),
                    4 or 5 => (palette.FontBase, FontWeight.SemiBold, palette.Primary),
                    _ => (palette.FontBase, FontWeight.SemiBold, palette.Muted),
                };
                if (inQuote && block.Level != 6)
                {
                    brush = palette.Secondary;
                }

                return AddInlines(builder, block.Inlines, x, width, y, weight, size, brush, TextAlignment.Left);
            }

            case MdBlockKind.Code:
                return BuildCodeBlock(builder, block.Text, block.Info, x, width, y);

            case MdBlockKind.Html:
                return BuildCodeBlock(builder, block.Text, "html", x, width, y);

            case MdBlockKind.List:
                return BuildList(builder, block, x, width, inQuote, y);

            case MdBlockKind.Quote:
            {
                var start = y;
                var innerX = x + 13;
                var innerWidth = Math.Max(MinContentWidth, width - 13);
                y = BuildBlocks(builder, block.Children, innerX, innerWidth, 6, inQuote: true, y);
                if (y > start)
                {
                    builder.Items.Add(new HoverItem { Kind = HoverItemKind.Box, X = x, Y = start, W = 3, H = y - start, Fill = palette.BorderStrong });
                }

                return y;
            }

            case MdBlockKind.Rule:
                y += 6;
                builder.Items.Add(new HoverItem { Kind = HoverItemKind.Box, X = x, Y = y, W = width, H = 1, Fill = palette.Border });
                return y + 1 + 6;

            case MdBlockKind.Table:
                return BuildTable(builder, block, x, width, y);

            default:
                return AddInlines(builder, block.Inlines, x, width, y, FontWeight.Normal, palette.FontBase, palette.Primary, TextAlignment.Left);
        }
    }

    private double AddInlines(
        Builder builder,
        IReadOnlyList<MdInline> inlines,
        double x,
        double width,
        double y,
        FontWeight weight,
        double size,
        IBrush brush,
        TextAlignment alignment)
    {
        var state = new RunState { Weight = weight, Size = size, Brush = brush };
        var runs = new InlineBuilder(builder.Palette, state);
        CollectInlines(builder.Palette, runs, inlines, state);
        var text = runs.Text.ToString();
        if (text.Length == 0)
        {
            return y;
        }

        var layout = CreateText(
            text,
            new Typeface(builder.Palette.UiFont, state.Style, state.Weight),
            state.Size,
            state.Brush ?? builder.Palette.Primary,
            width,
            TextWrapping.Wrap,
            runs.BuildOverrides(),
            alignment);
        if (layout is null)
        {
            return y;
        }

        builder.AddText(text, layout, x, y, runs.Links is { Count: > 0 } links ? links : null);
        return y + layout.Height;
    }

    private static void CollectInlines(Palette palette, InlineBuilder runs, IReadOnlyList<MdInline> source, RunState state)
    {
        foreach (var inline in source)
        {
            switch (inline.Kind)
            {
                case MdInlineKind.Text:
                    runs.Append(inline.Text, state);
                    break;

                case MdInlineKind.Code:
                    runs.Append(inline.Text, state with { Mono = true, Brush = palette.Secondary });
                    break;

                case MdInlineKind.Bold:
                    CollectInlines(palette, runs, inline.Children ?? [], state with { Weight = FontWeight.Bold });
                    break;

                case MdInlineKind.Italic:
                    CollectInlines(palette, runs, inline.Children ?? [], state with { Style = FontStyle.Italic });
                    break;

                case MdInlineKind.Strike:
                    CollectInlines(palette, runs, inline.Children ?? [], state with { Strike = true });
                    break;

                case MdInlineKind.Link:
                {
                    var start = runs.Text.Length;
                    CollectInlines(palette, runs, inline.Children ?? [], state with { Underline = true, Brush = palette.Link });
                    if (inline.Url is { Length: > 0 } url && runs.Text.Length > start)
                    {
                        runs.AddLink(new HoverLink(start, runs.Text.Length - start, url));
                    }

                    break;
                }

                case MdInlineKind.Image:
                {
                    var start = runs.Text.Length;
                    if (inline.Children is { Length: > 0 })
                    {
                        CollectInlines(palette, runs, inline.Children, state with { Underline = true, Brush = palette.Link });
                    }
                    else if (inline.Url is { Length: > 0 } alt)
                    {
                        runs.Append(alt, state with { Underline = true, Brush = palette.Link });
                    }

                    if (inline.Url is { Length: > 0 } src && runs.Text.Length > start)
                    {
                        runs.AddLink(new HoverLink(start, runs.Text.Length - start, src));
                    }

                    break;
                }

                case MdInlineKind.SoftBreak:
                    runs.Append(" ", state);
                    break;

                case MdInlineKind.LineBreak:
                    runs.Append("\n", state);
                    break;

                case MdInlineKind.Math:
                    runs.Append(inline.Text, state with { Mono = true, Brush = palette.Secondary });
                    break;

                case MdInlineKind.Footnote:
                    runs.Append(inline.Text, state with
                    {
                        Size = Math.Max(8, state.Size * 0.75),
                        Baseline = BaselineAlignment.Superscript,
                        Brush = palette.Link,
                    });
                    break;

                default:
                    runs.Append(inline.Text, state);
                    break;
            }
        }
    }

    private double BuildList(Builder builder, MdBlock block, double x, double width, bool inQuote, double y)
    {
        var palette = builder.Palette;
        var first = block.Items.Count > 0 ? block.Items[0].Number ?? 1 : 1;
        var contentX = x + ListContentIndent;
        var contentWidth = Math.Max(MinContentWidth, width - ListContentIndent);
        for (var index = 0; index < block.Items.Count; index++)
        {
            if (index > 0)
            {
                y += 2;
            }

            var item = block.Items[index];
            var markerText = item.Checked is { } done
                ? done ? "☑" : "☐"
                : block.Ordered ? (first + index).ToString(CultureInfo.InvariantCulture) + "." : "•";
            var markerBrush = item.Checked == true ? palette.BrandAction : palette.Secondary;
            var marker = CreateText(markerText, palette.UiNormal, palette.FontBase, markerBrush, ListMarkerWidth, TextWrapping.NoWrap);
            var start = y;
            y = BuildBlocks(builder, item.Blocks, contentX, contentWidth, 2, inQuote, y);
            if (marker is not null)
            {
                builder.Texts.Add(markerText);
                builder.Items.Add(new HoverItem
                {
                    Kind = HoverItemKind.Text,
                    X = Math.Max(x, x + ListMarkerWidth - marker.Width),
                    Y = start,
                    W = marker.Width,
                    H = marker.Height,
                    Layout = marker,
                });
                y = Math.Max(y, start + marker.Height);
            }
        }

        return y;
    }

    private double BuildTable(Builder builder, MdBlock block, double x, double width, double y)
    {
        var columns = block.Aligns.Length;
        if (columns <= 0)
        {
            return y;
        }

        var palette = builder.Palette;
        var columnWidth = Math.Max(40, width / columns);
        var totalWidth = columnWidth * columns;
        y = BuildTableRow(builder, block.Header, block.Aligns, x, columnWidth, y, header: true, alt: false);
        for (var row = 0; row < block.Rows.Count; row++)
        {
            y = BuildTableRow(builder, block.Rows[row], block.Aligns, x, columnWidth, y, header: false, alt: row % 2 == 1);
        }

        builder.MaxRight = Math.Max(builder.MaxRight, x + totalWidth);
        return y;
    }

    private double BuildTableRow(
        Builder builder,
        IReadOnlyList<IReadOnlyList<MdInline>> cells,
        MdAlign[] aligns,
        double x,
        double columnWidth,
        double y,
        bool header,
        bool alt)
    {
        var palette = builder.Palette;
        var columns = aligns.Length;
        var layouts = new TextLayout?[columns];
        var texts = new string[columns];
        var cellHeight = 0.0;
        for (var column = 0; column < columns && column < cells.Count; column++)
        {
            var alignment = aligns[column] switch
            {
                MdAlign.Center => TextAlignment.Center,
                MdAlign.Right => TextAlignment.Right,
                _ => TextAlignment.Left,
            };
            var runs = new InlineBuilder(palette, new RunState { Weight = header ? FontWeight.SemiBold : FontWeight.Normal, Size = palette.FontBase, Brush = palette.Primary });
            CollectInlines(palette, runs, cells[column], new RunState { Weight = header ? FontWeight.SemiBold : FontWeight.Normal, Size = palette.FontBase, Brush = palette.Primary });
            var text = runs.Text.ToString();
            if (text.Length == 0)
            {
                continue;
            }

            var layout = CreateText(
                text,
                new Typeface(palette.UiFont, FontStyle.Normal, header ? FontWeight.SemiBold : FontWeight.Normal),
                palette.FontBase,
                palette.Primary,
                Math.Max(20, columnWidth - 16),
                TextWrapping.Wrap,
                runs.BuildOverrides(),
                alignment);
            layouts[column] = layout;
            texts[column] = text;
            if (layout is not null)
            {
                cellHeight = Math.Max(cellHeight, layout.Height);
            }
        }

        var rowHeight = Math.Max(1, cellHeight) + 8;
        for (var column = 0; column < columns; column++)
        {
            var cellX = x + (column * columnWidth);
            builder.Items.Add(new HoverItem
            {
                Kind = HoverItemKind.Box,
                X = cellX,
                Y = y,
                W = columnWidth,
                H = rowHeight,
                Fill = header ? palette.SurfaceSelected : alt ? palette.SurfaceSubtle : null,
                Pen = palette.BorderPen,
            });
            if (layouts[column] is { } layout)
            {
                builder.AddText(texts[column], layout, cellX + 8, y + 4, null);
            }
        }

        return y + rowHeight;
    }

    private double BuildCodeBlock(Builder builder, string code, string info, double x, double width, double y)
    {
        var palette = builder.Palette;
        var innerX = x + 1 + CodePaddingX;
        var innerWidth = Math.Max(MinContentWidth, width - (2 * (1 + CodePaddingX)));
        var label = info.Length > 0
            ? CreateText(info, palette.UiNormal, palette.FontXs, palette.Muted, Math.Max(20, innerWidth - CopyWidth - CopyGap), TextWrapping.Wrap)
            : null;
        var headerHeight = Math.Max(CopyHeight, label?.Height ?? 0);
        var headerTop = y + 1 + CodePaddingY;
        var codeTop = headerTop + headerHeight + CodeHeaderGap;
        var codeLayout = BuildCodeText(palette, code, info, innerWidth, out var codeText);
        var codeHeight = codeLayout?.Height ?? 0;
        var blockHeight = 1 + CodePaddingY + headerHeight + CodeHeaderGap + codeHeight + CodePaddingY + 1;
        var naturalInner = Math.Max(label?.Width ?? 0, codeLayout?.Width ?? 0);
        var outerDesired = Math.Min(width, naturalInner + (2 * (1 + CodePaddingX)));
        builder.MaxRight = Math.Max(builder.MaxRight, x + outerDesired);
        builder.Items.Add(new HoverItem
        {
            Kind = HoverItemKind.Box,
            X = x,
            Y = y,
            W = outerDesired,
            H = blockHeight,
            Fill = palette.SurfaceSubtle,
            Pen = palette.BorderPen,
            Radius = CodeRadius,
            Stretch = true,
        });
        if (label is not null)
        {
            builder.AddText(info, label, innerX, headerTop + ((headerHeight - label.Height) / 2), null);
        }

        var copyIndex = builder.Copies.Count;
        var copy = new HoverItem
        {
            Kind = HoverItemKind.Copy,
            Y = headerTop + ((headerHeight - CopyHeight) / 2),
            W = CopyWidth,
            H = CopyHeight,
            RightInset = 1 + CodePaddingX,
            CopyText = code,
            CodeIndex = copyIndex,
        };
        builder.Items.Add(copy);
        builder.Copies.Add(copy);
        if (codeLayout is not null)
        {
            builder.AddText(codeText, codeLayout, innerX, codeTop, null);
        }

        builder.Codes.Add(new HoverCodeSummary(info, code, codeLayout?.TextLines.Count ?? 0));
        return y + blockHeight;
    }

    private static TextLayout? BuildCodeText(Palette palette, string code, string info, double maxWidth, out string text)
    {
        text = string.Empty;
        if (code.Length == 0)
        {
            return null;
        }

        var dark = EditorSettings.Current.IsDarkTheme(palette.Theme == ThemeVariant.Dark);
        var tokens = CodeHighlighter.Tokenize(code, info, dark, out var tokenRows);
        var rows = tokens is not null ? tokenRows : code.Split('\n');
        var builder = new StringBuilder(code.Length);
        List<ValueSpan<TextRunProperties>>? overrides = null;
        var offset = 0;
        for (var index = 0; index < rows.Length; index++)
        {
            if (index > 0)
            {
                builder.Append('\n');
                offset++;
            }

            var row = rows[index].TrimEnd('\r');
            var lineTokens = tokens is not null && index < tokens.Length ? tokens[index] : null;
            if (lineTokens is null)
            {
                builder.Append(row);
                offset += row.Length;
                continue;
            }

            var at = 0;
            foreach (var token in lineTokens)
            {
                var start = Math.Min(token.Start, row.Length);
                var end = Math.Min(token.End, row.Length);
                if (start > at)
                {
                    builder.Append(row, at, start - at);
                    offset += start - at;
                    at = start;
                }

                if (end > start)
                {
                    builder.Append(row, start, end - start);
                    var brush = token.Brush ?? palette.Primary;
                    if (!ReferenceEquals(brush, palette.Primary) || token.Style != FontStyle.Normal)
                    {
                        var typeface = token.Style == FontStyle.Italic ? palette.MonoItalic : palette.MonoNormal;
                        var props = palette.PropertiesFor(new RunStyle(typeface, palette.FontCode, brush, null, BaselineAlignment.Baseline));
                        (overrides ??= []).Add(new ValueSpan<TextRunProperties>(offset, end - start, props));
                    }

                    offset += end - start;
                    at = end;
                }
            }

            if (at < row.Length)
            {
                builder.Append(row, at, row.Length - at);
                offset += row.Length - at;
            }
        }

        if (builder.Length == 0)
        {
            return null;
        }

        text = builder.ToString();
        return CreateText(text, palette.MonoNormal, palette.FontCode, palette.Primary, maxWidth, TextWrapping.Wrap, overrides);
    }

    private static TextLayout? CreateText(
        string text,
        Typeface typeface,
        double fontSize,
        IBrush? foreground,
        double maxWidth,
        TextWrapping wrapping,
        IReadOnlyList<ValueSpan<TextRunProperties>>? overrides = null,
        TextAlignment alignment = TextAlignment.Left)
    {
        if (text.Length == 0)
        {
            return null;
        }

        return new TextLayout(
            text: text,
            typeface: typeface,
            fontSize: fontSize,
            foreground: foreground,
            textAlignment: alignment,
            textWrapping: wrapping,
            maxWidth: Math.Max(1, maxWidth),
            textStyleOverrides: overrides);
    }

    private Palette ResolvePalette(ThemeVariant theme)
    {
        if (palette is { } existing && existing.Theme == theme)
        {
            return existing;
        }

        var ui = Resource<FontFamily>(theme, "FontUi") ?? FontFamily.Default;
        var mono = Resource<FontFamily>(theme, "FontMono") ?? new FontFamily("Consolas");
        var brandAction = Brush(theme, "BrandActionBrush") ?? Brushes.SteelBlue;
        var primary = Brush(theme, "TextPrimaryBrush") ?? Brushes.Black;
        var border = Brush(theme, "BorderBrush") ?? Brushes.Gray;
        var brandTint = Brush(theme, "BrandTintBrush") ?? Brushes.LightBlue;
        var resolved = new Palette
        {
            Theme = theme,
            UiFont = ui,
            MonoFont = mono,
            FontXs = FontSize(theme, "FontSizeXs", 11),
            FontSm = FontSize(theme, "FontSizeSm", 12),
            FontBase = FontSize(theme, "FontSizeBase", 13),
            FontMd = FontSize(theme, "FontSizeMd", 14),
            FontLg = FontSize(theme, "FontSizeLg", 18),
            FontXl = FontSize(theme, "FontSizeXl", 22),
            FontCode = FontSize(theme, "FontSizeCode", 13),
            Primary = primary,
            CardBackground = Brush(theme, "CardBackgroundBrush") ?? Brushes.White,
            Secondary = Brush(theme, "TextSecondaryBrush") ?? Brushes.DimGray,
            Muted = Brush(theme, "TextMutedBrush") ?? Brushes.Gray,
            Error = Brush(theme, "StatusErrorBrush") ?? Brushes.DarkRed,
            Link = brandAction,
            BrandAction = brandAction,
            BrandTint = brandTint,
            Border = border,
            BorderStrong = Brush(theme, "BorderStrongBrush") ?? Brushes.Gray,
            SurfaceSubtle = Brush(theme, "SurfaceSubtleBrush") ?? Brushes.WhiteSmoke,
            SurfaceSelected = Brush(theme, "SurfaceSelectedBrush") ?? Brushes.AliceBlue,
            ScrollThumb = new ImmutableSolidColorBrush((Brush(theme, "TextMutedBrush") as ISolidColorBrush)?.Color ?? Colors.Gray, 0.45),
            CopyGlyph = Resource<Geometry>(theme, "IconCopy"),
        };
        resolved.UiNormal = new Typeface(ui, FontStyle.Normal, FontWeight.Normal);
        resolved.MonoNormal = new Typeface(mono, FontStyle.Normal, FontWeight.Normal);
        resolved.MonoItalic = new Typeface(mono, FontStyle.Italic, FontWeight.Normal);
        resolved.BorderPen = new Pen(border, 1);
        resolved.BrandPen = new Pen(brandAction, 1);
        return resolved;
    }

    private IBrush? Brush(ThemeVariant theme, string key) => Resource<IBrush>(theme, key);

    private double FontSize(ThemeVariant theme, string key, double fallback)
    {
        if (this.TryFindResource(key, theme, out var value) && value is double own && own > 0)
        {
            return own;
        }

        if (editor.TryFindResource(key, theme, out value) && value is double editorOwn && editorOwn > 0)
        {
            return editorOwn;
        }

        if (Application.Current is { } application && application.TryFindResource(key, theme, out value) && value is double appOwn && appOwn > 0)
        {
            return appOwn;
        }

        return fallback;
    }

    private T? Resource<T>(ThemeVariant theme, string key) where T : class
    {
        if (this.TryFindResource(key, theme, out var value) && value is T own)
        {
            return own;
        }

        if (editor.TryFindResource(key, theme, out value) && value is T editorOwn)
        {
            return editorOwn;
        }

        if (Application.Current is { } application && application.TryFindResource(key, theme, out value) && value is T appOwn)
        {
            return appOwn;
        }

        return null;
    }

    private static string[] SplitLines(string text)
    {
        if (!text.Contains('\r'))
        {
            return text.Split('\n');
        }

        var lines = new List<string>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (c is '\n' or '\r')
            {
                lines.Add(text[start..index]);
                if (c == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                {
                    index++;
                }

                start = index + 1;
            }
        }

        lines.Add(text[start..]);
        return [.. lines];
    }

    private static TextDecorationCollection? Decorations(bool underlineOn, bool strikeOn) =>
        (underlineOn, strikeOn) switch
        {
            (true, true) => underlineAndStrikethrough ??= [new TextDecoration { Location = TextDecorationLocation.Underline }, new TextDecoration { Location = TextDecorationLocation.Strikethrough }],
            (true, false) => underline ??= [new TextDecoration { Location = TextDecorationLocation.Underline }],
            (false, true) => strikethrough ??= [new TextDecoration { Location = TextDecorationLocation.Strikethrough }],
            _ => null,
        };

    internal sealed record HoverCodeSummary(string Info, string Code, int LineCount);

    private sealed record HoverLink(int Start, int Length, string Url);

    private enum HoverItemKind
    {
        Text,
        Box,
        Copy,
    }

    private sealed class HoverItem
    {
        public HoverItemKind Kind;
        public double X;
        public double Y;
        public double W;
        public double H;
        public double Radius;
        public double RightInset;
        public bool Stretch;
        public TextLayout? Layout;
        public List<HoverLink>? Links;
        public IBrush? Fill;
        public IPen? Pen;
        public string? CopyText;
        public int CodeIndex;
    }

    private sealed class HoverLayout
    {
        public required Builder Builder { get; init; }

        public List<HoverItem> Items => Builder.Items;

        public List<HoverItem> CopyItems => Builder.Copies;

        public List<HoverCodeSummary> Codes => Builder.Codes;

        public List<string> Texts => Builder.Texts;

        public double Width => Builder.AllBuilt ? Math.Min(Builder.Width, Math.Max(0, Builder.MaxRight)) : Builder.Width;

        public double Height => Builder.NextY;

        public double EstimatedTotalHeight => Builder.AllBuilt ? Builder.NextY : Builder.NextY + ((Builder.Units.Count - Builder.NextUnit) * 80.0);

        public void Release() => Builder.Release();
    }

    private sealed class BuildUnit
    {
        public double Gap;
        public MdBlock? Block;
        public MdListItem? ListItem;
        public int MarkerNumber;
        public bool Ordered;
    }

    private sealed class Builder
    {
        public Builder(Palette palette, double width)
        {
            Palette = palette;
            Width = width;
        }

        public Palette Palette { get; }

        public double Width { get; }

        public List<HoverItem> Items { get; } = [];

        public List<HoverItem> Copies { get; } = [];

        public List<HoverCodeSummary> Codes { get; } = [];

        public List<string> Texts { get; } = [];

        public List<BuildUnit> Units { get; } = [];

        public int NextUnit { get; set; }

        public double NextY { get; set; }

        public bool AllBuilt => NextUnit >= Units.Count;

        public double MaxRight { get; set; }

        public void AddText(string text, TextLayout layout, double x, double y, List<HoverLink>? links)
        {
            Texts.Add(text);
            Items.Add(new HoverItem { Kind = HoverItemKind.Text, X = x, Y = y, W = layout.Width, H = layout.Height, Layout = layout, Links = links });
            MaxRight = Math.Max(MaxRight, x + layout.Width);
        }

        public void Release()
        {
            foreach (var item in Items)
            {
                item.Layout?.Dispose();
            }
        }
    }

    private readonly record struct RunState
    {
        public FontWeight Weight { get; init; }
        public FontStyle Style { get; init; }
        public bool Mono { get; init; }
        public bool Underline { get; init; }
        public bool Strike { get; init; }
        public double Size { get; init; }
        public BaselineAlignment Baseline { get; init; }
        public IBrush? Brush { get; init; }
    }

    private readonly record struct RunStyle(Typeface Typeface, double Size, IBrush? Brush, TextDecorationCollection? Decorations, BaselineAlignment Baseline);

    private struct RunSpan
    {
        public required int Start { get; init; }
        public int Length { get; set; }
        public RunStyle Style { get; init; }
    }

    private sealed class InlineBuilder
    {
        private readonly Palette palette;
        private readonly RunStyle defaultStyle;
        private List<RunSpan>? spans;
        private List<HoverLink>? links;

        public InlineBuilder(Palette palette, RunState defaultState)
        {
            this.palette = palette;
            defaultStyle = Effective(defaultState);
        }

        public StringBuilder Text { get; } = new();

        public List<HoverLink>? Links => links;

        public void AddLink(HoverLink link) => (links ??= []).Add(link);

        public void Append(string text, RunState state)
        {
            if (text.Length == 0)
            {
                return;
            }

            var start = Text.Length;
            Text.Append(text);
            var style = Effective(state);
            if (style.Equals(defaultStyle))
            {
                return;
            }

            spans ??= [];
            if (spans.Count > 0)
            {
                var last = spans[^1];
                if (last.Start + last.Length == start && last.Style.Equals(style))
                {
                    last.Length += text.Length;
                    spans[^1] = last;
                    return;
                }
            }

            spans.Add(new RunSpan { Start = start, Length = text.Length, Style = style });
        }

        public List<ValueSpan<TextRunProperties>>? BuildOverrides()
        {
            if (spans is null || spans.Count == 0)
            {
                return null;
            }

            var overrides = new List<ValueSpan<TextRunProperties>>(spans.Count);
            for (var i = 0; i < spans.Count; i++)
            {
                var span = spans[i];
                overrides.Add(new ValueSpan<TextRunProperties>(span.Start, span.Length, palette.PropertiesFor(span.Style)));
            }

            return overrides;
        }

        private RunStyle Effective(RunState state) => new(
            new Typeface(state.Mono ? palette.MonoFont : palette.UiFont, state.Style, state.Weight),
            state.Size,
            state.Brush ?? palette.Primary,
            Decorations(state.Underline, state.Strike),
            state.Baseline);
    }

    private sealed class Palette
    {
        public required ThemeVariant Theme { get; init; }
        public required FontFamily UiFont { get; init; }
        public required FontFamily MonoFont { get; init; }
        public required double FontXs { get; init; }
        public required double FontSm { get; init; }
        public required double FontBase { get; init; }
        public required double FontMd { get; init; }
        public required double FontLg { get; init; }
        public required double FontXl { get; init; }
        public required double FontCode { get; init; }
        public required IBrush Primary { get; init; }
        public required IBrush CardBackground { get; init; }
        public required IBrush Secondary { get; init; }
        public required IBrush Muted { get; init; }
        public required IBrush Error { get; init; }
        public required IBrush Link { get; init; }
        public required IBrush BrandAction { get; init; }
        public required IBrush BrandTint { get; init; }
        public required IBrush Border { get; init; }
        public required IBrush BorderStrong { get; init; }
        public required IBrush SurfaceSubtle { get; init; }
        public required IBrush SurfaceSelected { get; init; }
        public required IBrush ScrollThumb { get; init; }
        public required Geometry? CopyGlyph { get; init; }
        public Typeface UiNormal { get; set; }
        public Typeface MonoNormal { get; set; }
        public Typeface MonoItalic { get; set; }
        public IPen BorderPen { get; set; } = null!;
        public IPen BrandPen { get; set; } = null!;
        private Dictionary<RunStyle, GenericTextRunProperties>? runPropertiesCache;

        public GenericTextRunProperties PropertiesFor(RunStyle style)
        {
            runPropertiesCache ??= [];
            if (!runPropertiesCache.TryGetValue(style, out var properties))
            {
                properties = new GenericTextRunProperties(style.Typeface, style.Size, style.Decorations, style.Brush, null, style.Baseline);
                runPropertiesCache[style] = properties;
            }

            return properties;
        }
    }
}
