using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Forge.App.Logging;
using Forge.App.Services;
using Forge.App.Views;
using ZLogger;

namespace Forge.App.Changes.Markdown;

/// <summary>A selectable text block whose links (web addresses and local files) open on a plain click.</summary>
internal sealed class MarkdownTextBlock : SelectableBlock
{
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    [ThreadStatic]
    private static TextDecorationCollection? cachedUnderline;

    [ThreadStatic]
    private static TextDecorationCollection? cachedStrike;

    private List<(int Start, int End, string Url)>? links;

    /// <summary>Links that come from inline code that merely looks like a path: they only count once the file exists.</summary>
    private HashSet<string>? probed;

    /// <summary>The runs of those paths, styled as links once the file is found (see <see cref="StyleLivePathsAsync"/>).</summary>
    private List<(Run Run, string Path)>? pathRuns;

    /// <summary>Inline code runs styled with cached theme resources (updated on theme switch without per-run observable leaks).</summary>
    private List<Run>? codeRuns;

    /// <summary>Link/footnote inlines styled with the link brush (updated on theme switch without per-inline observable leaks).</summary>
    private List<Inline>? linkInlines;

    private ThemeVariant? styledTheme;
    private FontFamily? monoFont;
    private IBrush? secondaryBrush;
    private IBrush? linkBrush;
    private bool hasHandCursor;
    private bool themeHooked;

    private void OnThemeVariantChanged(object? sender, EventArgs e) => RefreshStyledInlinesIfThemeChanged();

    internal IReadOnlyList<(int Start, int End, string Url)> Links => links ?? (IReadOnlyList<(int Start, int End, string Url)>)[];

    internal void SetInlines(IReadOnlyList<MdInline> source)
    {
        links?.Clear();
        probed?.Clear();
        pathRuns?.Clear();
        codeRuns?.Clear();
        linkInlines?.Clear();

        if (TryAsPlainText(source, out var plain))
        {
            Inlines?.Clear();
            Inlines = null;
            Text = plain;
            return;
        }

        Text = null;
        EnsureThemeBrushes();
        var collection = Inlines;
        if (collection is null)
        {
            collection = new InlineCollection();
            Inlines = collection;
        }
        else
        {
            collection.Clear();
        }

        var writer = new InlineWriter(this, collection);
        writer.Write(source);
        writer.Flush();
        if (pathRuns is { Count: > 0 } && this.IsAttachedToVisualTree())
        {
            _ = StyleLivePathsAsync();
        }
    }

    /// <summary>The formatting state a flattened inline run carries; wrappers only change what they name, so adjacent
    /// text with the same state becomes one Run and no Bold/Italic/Strike/Span wrapper is built.</summary>
    private readonly record struct InlineStyle(
        bool Bold = false,
        bool Italic = false,
        TextDecorationLocation? Decoration = null,
        bool Link = false);

    [ThreadStatic]
    private static System.Text.StringBuilder? inlineScratch;

    private ref struct InlineWriter(MarkdownTextBlock owner, InlineCollection target)
    {
        private readonly System.Text.StringBuilder buffer = RentInlineBuffer();
        private InlineStyle bufferStyle;
        private int position;

        private static System.Text.StringBuilder RentInlineBuffer()
        {
            var sb = inlineScratch ??= new System.Text.StringBuilder(128);
            sb.Clear();
            return sb;
        }

        public void Write(IReadOnlyList<MdInline> source) => Write(source, default);

        private void Write(IReadOnlyList<MdInline> source, InlineStyle style)
        {
            for (var i = 0; i < source.Count; i++)
            {
                var inline = source[i];
                switch (inline.Kind)
                {
                    case MdInlineKind.Text:
                        Append(inline.Text, style);
                        break;
                    case MdInlineKind.SoftBreak:
                        Append(" ", style);
                        break;
                    case MdInlineKind.Code:
                    {
                        Flush();
                        var run = owner.CreateCodeRun(inline.Text, style);
                        target.Add(run);
                        if (LinkTarget.LooksLikeFilePath(inline.Text))
                        {
                            (owner.links ??= []).Add((position, position + inline.Text.Length, inline.Text));
                            (owner.probed ??= []).Add(inline.Text);
                            (owner.pathRuns ??= []).Add((run, inline.Text));
                        }

                        position += inline.Text.Length;
                        break;
                    }

                    case MdInlineKind.LineBreak:
                        Flush();
                        target.Add(new LineBreak());
                        position++;
                        break;

                    case MdInlineKind.Bold:
                        Flush();
                        if (inline.Children is { Length: > 0 } boldChildren)
                        {
                            Write(boldChildren, style with { Bold = true });
                            Flush();
                        }

                        break;

                    case MdInlineKind.Italic:
                        Flush();
                        if (inline.Children is { Length: > 0 } italicChildren)
                        {
                            Write(italicChildren, style with { Italic = true });
                            Flush();
                        }

                        break;

                    case MdInlineKind.Strike:
                        Flush();
                        if (inline.Children is { Length: > 0 } strikeChildren)
                        {
                            Write(strikeChildren, style with { Decoration = TextDecorationLocation.Strikethrough });
                            Flush();
                        }

                        break;

                    case MdInlineKind.Math:
                        Flush();
                        target.Add(MathView.Inline(inline.Text));
                        position++;
                        break;

                    case MdInlineKind.Footnote:
                    {
                        Flush();
                        var mark = owner.CreateFootnoteRun(inline.Text, style);
                        target.Add(mark);
                        (owner.linkInlines ??= []).Add(mark);
                        position += inline.Text.Length;
                        break;
                    }

                    case MdInlineKind.Link:
                    case MdInlineKind.Image:
                    {
                        Flush();
                        var start = position;
                        if (inline.Children is { Length: > 0 } linkChildren)
                        {
                            Write(linkChildren, style with { Link = true, Decoration = TextDecorationLocation.Underline });
                            Flush();
                        }

                        if (inline.Url is { Length: > 0 } url)
                        {
                            (owner.links ??= []).Add((start, position, url));
                        }

                        break;
                    }
                }
            }
        }

        private void Append(string text, InlineStyle style)
        {
            if (text.Length == 0)
            {
                return;
            }

            if (buffer.Length > 0 && bufferStyle != style)
            {
                Flush();
            }

            bufferStyle = style;
            buffer.Append(text);
            position += text.Length;
        }

        public void Flush()
        {
            if (buffer.Length == 0)
            {
                return;
            }

            target.Add(owner.CreateRun(buffer.ToString(), bufferStyle));
            buffer.Clear();
            if (buffer.Capacity > 4096)
            {
                buffer.Capacity = 4096;
            }
        }
    }

    private Run CreateRun(string text, InlineStyle style)
    {
        var run = new Run(text);
        ApplyInlineStyle(run, style);
        if (style.Link)
        {
            if (linkBrush is not null) run.Foreground = linkBrush;
            (linkInlines ??= []).Add(run);
        }

        return run;
    }

    private Run CreateCodeRun(string text, InlineStyle style)
    {
        // No fill. A run's Background is painted after the selection highlight
        // (`SelectableTextBlock.RenderTextLayout` fills the selection rectangles, then the layout draws its runs),
        // so a filled span punched an opaque grey hole in the band wherever it was selected. Monospace plus one
        // step down in ink carries "this is code" instead, and it cannot fight any selection layer
        // (forge-app-sessions「转录与渲染」).
        var run = new Run(text);
        ApplyInlineStyle(run, style);
        if (monoFont is not null) run.FontFamily = monoFont;
        if (secondaryBrush is not null) run.Foreground = secondaryBrush;
        else if (style.Link && linkBrush is not null)
        {
            run.Foreground = linkBrush;
        }

        (codeRuns ??= []).Add(run);
        return run;
    }

    private Run CreateFootnoteRun(string text, InlineStyle style)
    {
        var run = new Run(text)
        {
            BaselineAlignment = BaselineAlignment.Superscript,
            FontSize = Math.Max(8, FontSize * 0.75),
        };
        ApplyInlineStyle(run, style);
        if (linkBrush is not null) run.Foreground = linkBrush;
        return run;
    }

    private static void ApplyInlineStyle(Run run, InlineStyle style)
    {
        if (style.Bold) run.FontWeight = FontWeight.Bold;
        if (style.Italic) run.FontStyle = FontStyle.Italic;
        if (style.Decoration is { } decoration) run.TextDecorations = Decorations(decoration);
    }

    internal void ResetForReuse()
    {
        links?.Clear();
        probed?.Clear();
        pathRuns?.Clear();
        codeRuns?.Clear();
        linkInlines?.Clear();
        ClearSelection();
        if (hasHandCursor)
        {
            hasHandCursor = false;
            ClearValue(CursorProperty);
        }

        ClearValue(MarginProperty);
        Inlines?.Clear();
        Inlines = null;
        Text = null;
        Classes.Clear();
    }

    private static bool TryAsPlainText(IReadOnlyList<MdInline> source, out string text)
    {
        if (source.Count == 0)
        {
            text = string.Empty;
            return true;
        }

        if (source.Count == 1)
        {
            if (source[0].Kind == MdInlineKind.Text)
            {
                text = source[0].Text;
                return true;
            }

            if (source[0].Kind == MdInlineKind.SoftBreak)
            {
                text = " ";
                return true;
            }

            text = string.Empty;
            return false;
        }

        var length = 0;
        for (var i = 0; i < source.Count; i++)
        {
            var inline = source[i];
            if (inline.Kind == MdInlineKind.Text)
            {
                length += inline.Text.Length;
            }
            else if (inline.Kind == MdInlineKind.SoftBreak)
            {
                length++;
            }
            else
            {
                text = string.Empty;
                return false;
            }
        }

        text = string.Create(length, source, static (span, items) =>
        {
            var offset = 0;
            for (var i = 0; i < items.Count; i++)
            {
                var inline = items[i];
                if (inline.Kind == MdInlineKind.Text)
                {
                    inline.Text.CopyTo(span[offset..]);
                    offset += inline.Text.Length;
                }
                else
                {
                    span[offset++] = ' ';
                }
            }
        });
        return true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RefreshStyledInlinesIfThemeChanged();
        if (pathRuns is { Count: > 0 })
        {
            _ = StyleLivePathsAsync();
        }
    }

    private void EnsureThemeBrushes()
    {
        if (!themeHooked)
        {
            themeHooked = true;
            ActualThemeVariantChanged += OnThemeVariantChanged;
        }

        var theme = ActualThemeVariant;
        if (styledTheme == theme && monoFont is not null && secondaryBrush is not null && linkBrush is not null)
        {
            return;
        }

        styledTheme = theme;
        monoFont = ResolveResource<FontFamily>(theme, "FontMono");
        secondaryBrush = ResolveResource<IBrush>(theme, "TextSecondaryBrush");
        linkBrush = ResolveResource<IBrush>(theme, "BrandActionBrush");
    }

    private void RefreshStyledInlinesIfThemeChanged()
    {
        if (codeRuns is not { Count: > 0 } && linkInlines is not { Count: > 0 })
        {
            return;
        }

        var prev = styledTheme;
        EnsureThemeBrushes();
        if (prev == styledTheme)
        {
            return;
        }

        if (codeRuns is not null)
        {
            for (var i = 0; i < codeRuns.Count; i++)
            {
                var run = codeRuns[i];
                if (monoFont is not null) run.FontFamily = monoFont;
                if (secondaryBrush is not null) run.Foreground = secondaryBrush;
            }
        }

        if (linkInlines is not null && linkBrush is not null)
        {
            for (var i = 0; i < linkInlines.Count; i++)
            {
                linkInlines[i].Foreground = linkBrush;
            }
        }
    }

    private T? ResolveResource<T>(ThemeVariant theme, string key) where T : class
    {
        if (this.TryFindResource(key, theme, out var found) && found is T typed)
        {
            return typed;
        }

        if (Application.Current is { } app && app.TryFindResource(key, theme, out found) && found is T appTyped)
        {
            return appTyped;
        }

        return null;
    }

    /// <summary>
    /// An inline code path that opens on a click reads as a link: the link colour and an underline, the same as a Markdown link.
    /// Only a path whose file exists gets it - existence needs the session's workspace, so this runs once the block is in the
    /// tree, and a block rebuilt in the meantime keeps its own runs.
    /// </summary>
    private async Task StyleLivePathsAsync()
    {
        if (pathRuns is not { Count: > 0 })
        {
            return;
        }

        var inlines = Inlines;
        foreach (var (run, path) in pathRuns.ToArray())
        {
            if (await LinkLauncher.ExistsAsync(this, path).ConfigureAwait(true) && ReferenceEquals(Inlines, inlines))
            {
                StyleAsLink(run);
            }
        }
    }

    private void StyleAsLink(Inline inline)
    {
        EnsureThemeBrushes();
        inline.TextDecorations = Decorations(Avalonia.Media.TextDecorationLocation.Underline);
        if (linkBrush is not null)
        {
            inline.Foreground = linkBrush;
        }

        (linkInlines ??= []).Add(inline);
    }

    private string? LinkAt(Point point)
    {
        if (links is not { Count: > 0 } || TextLayout is null)
        {
            return null;
        }

        var local = new Point(point.X - Padding.Left, point.Y - Padding.Top);
        var hit = TextLayout.HitTestPoint(local);
        if (!hit.IsInside)
        {
            return null;
        }

        var index = hit.TextPosition;
        foreach (var (start, end, url) in links)
        {
            if (index >= start && index < end)
            {
                return url;
            }
        }

        return null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (links is not { Count: > 0 })
        {
            if (hasHandCursor)
            {
                hasHandCursor = false;
                ClearValue(CursorProperty);
            }

            return;
        }

        // Cleared, not set to null: a local null beats the theme's I-beam and the text stops looking selectable.
        if (LinkAt(e.GetPosition(this)) is { } url && IsLive(url))
        {
            if (!hasHandCursor)
            {
                hasHandCursor = true;
                Cursor = HandCursor;
            }
        }
        else if (hasHandCursor)
        {
            hasHandCursor = false;
            ClearValue(CursorProperty);
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton != MouseButton.Left || SelectionStart != SelectionEnd)
        {
            return;
        }

        if (LinkAt(e.GetPosition(this)) is { } url && IsLive(url))
        {
            _ = LaunchAsync(url);
        }
    }

    private bool IsLive(string url) =>
        probed is not null && probed.Contains(url) ? LinkLauncher.ExistsCached(this, url) : MarkdownRenderer.IsOpenable(url);

    private Task LaunchAsync(string url) => LinkLauncher.OpenAsync(this, url);

    // Avalonia's TextDecorations.Underline/Strikethrough are cached AvaloniaObjects bound to the first thread that read them;
    // a per-thread cached collection keeps previews safe on any UI thread with zero repeat allocations.
    private static TextDecorationCollection Decorations(TextDecorationLocation location) => location switch
    {
        TextDecorationLocation.Underline => cachedUnderline ??= [new TextDecoration { Location = TextDecorationLocation.Underline }],
        TextDecorationLocation.Strikethrough => cachedStrike ??= [new TextDecoration { Location = TextDecorationLocation.Strikethrough }],
        _ => [new TextDecoration { Location = location }],
    };
}

/// <summary>Builds Avalonia controls from parsed Markdown blocks. Colors and sizes come from the md-* styles of the hosting view.</summary>
internal static class MarkdownRenderer
{
    /// <summary>Web links and local file paths are opened (see <see cref="LinkLauncher"/>); everything else is shown but inert.</summary>
    internal static bool IsOpenable(string url) => LinkLauncher.LooksOpenable(url);

    public static Control RenderBlocks(IReadOnlyList<MdBlock> blocks, double spacing = 8, bool wrapCode = false)
    {
        var stack = new StackPanel { Spacing = spacing };
        foreach (var block in blocks)
        {
            stack.Children.Add(Render(block, wrapCode));
        }

        return stack;
    }

    public static Control Render(MdBlock block, bool wrapCode = false) => block.Kind switch
    {
        MdBlockKind.Heading => Text(block.Inlines, "md-h" + block.Level.ToString(CultureInfo.InvariantCulture)),
        MdBlockKind.Paragraph => RenderParagraph(block.Inlines),
        MdBlockKind.List => RenderList(block),
        MdBlockKind.Quote => RenderQuote(block, wrapCode),
        MdBlockKind.Code or MdBlockKind.Html => RenderCode(block, wrapCode),
        MdBlockKind.Table => RenderTable(block),
        MdBlockKind.Rule => new Border { Classes = { "md-rule" } },
        _ => new Control(),
    };

    /// <summary>
    /// A paragraph: a display formula alone in it is drawn as a centred block, footnote definitions (<c>[^1]: text</c>) become small
    /// numbered lines, a paragraph with pictures splits into text and picture rows, anything else is one text block.
    /// </summary>
    private static bool HasImage(IReadOnlyList<MdInline> inlines)
    {
        for (var i = 0; i < inlines.Count; i++)
        {
            if (inlines[i].Kind == MdInlineKind.Image)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasInlineMath(IReadOnlyList<MdInline> inlines)
    {
        for (var i = 0; i < inlines.Count; i++)
        {
            var inline = inlines[i];
            if (inline.Kind == MdInlineKind.Math)
            {
                return true;
            }

            if (inline.Children is { Length: > 0 } children && HasInlineMath(children))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="block"/> can live unmaterialized until it enters the viewport.</summary>
    internal static bool CanStartVirtual(MdBlock block) => block.Kind switch
    {
        MdBlockKind.Rule => true,
        MdBlockKind.Heading => !HasInlineMath(block.Inlines),
        MdBlockKind.Paragraph => !HasImage(block.Inlines) && !HasInlineMath(block.Inlines),
        MdBlockKind.Code or MdBlockKind.Html => IsPlainCode(block),
        MdBlockKind.Quote => AllVirtualizable(block.Children),
        MdBlockKind.List => AllItemsVirtualizable(block.Items),
        MdBlockKind.Table => TableCellsVirtualizable(block),
        _ => false,
    };

    private static bool AllVirtualizable(IReadOnlyList<MdBlock> blocks)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            if (!CanStartVirtual(blocks[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AllItemsVirtualizable(IReadOnlyList<MdListItem> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (!AllVirtualizable(items[i].Blocks))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TableCellsVirtualizable(MdBlock block)
    {
        var header = block.Header;
        for (var c = 0; c < header.Count; c++)
        {
            if (HasInlineMath(header[c]))
            {
                return false;
            }
        }

        var rows = block.Rows;
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            for (var c = 0; c < row.Length; c++)
            {
                if (HasInlineMath(row[c]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Zero-allocation height estimate for an unmaterialized block.</summary>
    internal static double EstimateHeight(MdBlock block, double availableWidth, double fontSize)
    {
        var width = availableWidth > 40 ? availableWidth : 720.0;
        var baseFont = fontSize > 4 ? fontSize : 14.0;
        var lineHeight = baseFont * 1.45;

        switch (block.Kind)
        {
            case MdBlockKind.Rule:
                return 13.0;

            case MdBlockKind.Heading:
            {
                var scale = block.Level switch
                {
                    1 => 1.5,
                    2 => 1.3,
                    3 => 1.15,
                    _ => 1.0,
                };
                var headingFont = baseFont * scale;
                var chars = CountInlinesLength(block.Inlines);
                var charsPerLine = Math.Max(12, (int)(width / (headingFont * 0.58)));
                var lines = Math.Max(1, (chars + charsPerLine - 1) / charsPerLine);
                return lines * headingFont * 1.35;
            }

            case MdBlockKind.Paragraph:
            {
                var chars = CountInlinesLength(block.Inlines);
                var charsPerLine = Math.Max(16, (int)(width / (baseFont * 0.56)));
                var lines = Math.Max(1, (chars + charsPerLine - 1) / charsPerLine);
                return lines * lineHeight;
            }

            case MdBlockKind.Code or MdBlockKind.Html:
            {
                var text = block.Text;
                var lines = 1;
                for (var i = 0; i < text.Length; i++)
                {
                    if (text[i] == '\n')
                    {
                        lines++;
                    }
                }

                // Header row (~20 px) + vertical border/padding (~18 px) + monospace lines.
                return 38.0 + (lines * Math.Max(16.0, baseFont * 1.3));
            }

            case MdBlockKind.Quote:
            {
                var sum = 0.0;
                var innerWidth = Math.Max(40.0, width - 13.0);
                for (var i = 0; i < block.Children.Count; i++)
                {
                    if (i > 0)
                    {
                        sum += 6.0;
                    }

                    sum += EstimateHeight(block.Children[i], innerWidth, baseFont);
                }

                return sum;
            }

            case MdBlockKind.List:
            {
                var sum = 0.0;
                var innerWidth = Math.Max(40.0, width - 28.0);
                for (var i = 0; i < block.Items.Count; i++)
                {
                    if (i > 0)
                    {
                        sum += 2.0;
                    }

                    var blocks = block.Items[i].Blocks;
                    var itemHeight = 0.0;
                    for (var b = 0; b < blocks.Count; b++)
                    {
                        if (b > 0)
                        {
                            itemHeight += 2.0;
                        }

                        itemHeight += EstimateHeight(blocks[b], innerWidth, baseFont);
                    }

                    sum += Math.Max(lineHeight, itemHeight);
                }

                return sum;
            }

            case MdBlockKind.Table:
            {
                var rowCount = 1 + block.Rows.Count;
                return rowCount * (lineHeight + 9.0);
            }

            default:
                return lineHeight;
        }
    }

    private static int CountInlinesLength(IReadOnlyList<MdInline> inlines)
    {
        var total = 0;
        for (var i = 0; i < inlines.Count; i++)
        {
            var inline = inlines[i];
            switch (inline.Kind)
            {
                case MdInlineKind.Text or MdInlineKind.Code or MdInlineKind.Footnote:
                    total += inline.Text.Length;
                    break;
                case MdInlineKind.SoftBreak or MdInlineKind.LineBreak:
                    total++;
                    break;
                case MdInlineKind.Bold or MdInlineKind.Italic or MdInlineKind.Strike or MdInlineKind.Link or MdInlineKind.Image:
                    if (inline.Children is { Length: > 0 } children)
                    {
                        total += CountInlinesLength(children);
                    }

                    break;
            }
        }

        return total;
    }

    [ThreadStatic]
    private static System.Text.StringBuilder? virtualTextScratch;

    /// <summary>Produces selectable text segments straight from the AST, matching <c>SelectableBlockWalk</c>.</summary>
    internal static void CollectVirtualSegments(MdBlock block, List<VirtualSelectableSegment> target)
    {
        switch (block.Kind)
        {
            case MdBlockKind.Paragraph:
            {
                var inlines = block.Inlines;
                if (inlines.Count > 1 && inlines[0].Kind == MdInlineKind.Footnote && inlines[1] is { Kind: MdInlineKind.Text } rest &&
                    rest.Text.StartsWith(':'))
                {
                    var sb = RentVirtualBuffer();
                    sb.Append(inlines[0].Text).Append('.').Append(rest.Text, 1, rest.Text.Length - 1);
                    for (var i = 2; i < inlines.Count; i++)
                    {
                        AppendInlineText(sb, inlines[i]);
                    }

                    target.Add(new VirtualSelectableSegment(DrainVirtualBuffer(sb), isCode: false));
                }
                else
                {
                    target.Add(new VirtualSelectableSegment(FlattenInlines(inlines), isCode: false));
                }

                break;
            }

            case MdBlockKind.Heading:
                target.Add(new VirtualSelectableSegment(FlattenInlines(block.Inlines), isCode: false));
                break;

            case MdBlockKind.Code or MdBlockKind.Html:
                target.Add(new VirtualSelectableSegment(block.Text, isCode: true));
                break;

            case MdBlockKind.Quote:
                for (var i = 0; i < block.Children.Count; i++)
                {
                    CollectVirtualSegments(block.Children[i], target);
                }

                break;

            case MdBlockKind.List:
                for (var i = 0; i < block.Items.Count; i++)
                {
                    var blocks = block.Items[i].Blocks;
                    for (var b = 0; b < blocks.Count; b++)
                    {
                        CollectVirtualSegments(blocks[b], target);
                    }
                }

                break;

            case MdBlockKind.Table:
            {
                var header = block.Header;
                for (var c = 0; c < header.Count; c++)
                {
                    target.Add(new VirtualSelectableSegment(FlattenInlines(header[c]), isCode: false));
                }

                var rows = block.Rows;
                for (var r = 0; r < rows.Count; r++)
                {
                    var row = rows[r];
                    for (var c = 0; c < row.Length; c++)
                    {
                        target.Add(new VirtualSelectableSegment(FlattenInlines(row[c]), isCode: false));
                    }
                }

                break;
            }
        }
    }

    private static System.Text.StringBuilder RentVirtualBuffer()
    {
        var sb = virtualTextScratch ??= new System.Text.StringBuilder(128);
        sb.Clear();
        return sb;
    }

    private static string DrainVirtualBuffer(System.Text.StringBuilder sb)
    {
        var text = sb.Length == 0 ? string.Empty : sb.ToString();
        sb.Clear();
        if (sb.Capacity > 4096)
        {
            sb.Capacity = 4096;
        }

        return text;
    }

    private static string FlattenInlines(IReadOnlyList<MdInline> inlines)
    {
        if (inlines.Count == 0)
        {
            return string.Empty;
        }

        if (inlines.Count == 1 && inlines[0].Kind is MdInlineKind.Text or MdInlineKind.Code or MdInlineKind.Footnote)
        {
            return inlines[0].Text;
        }

        var sb = RentVirtualBuffer();
        for (var i = 0; i < inlines.Count; i++)
        {
            AppendInlineText(sb, inlines[i]);
        }

        return DrainVirtualBuffer(sb);
    }

    private static void AppendInlineText(System.Text.StringBuilder sb, MdInline inline)
    {
        switch (inline.Kind)
        {
            case MdInlineKind.Text or MdInlineKind.Code or MdInlineKind.Footnote:
                sb.Append(inline.Text);
                break;
            case MdInlineKind.SoftBreak:
                sb.Append(' ');
                break;
            case MdInlineKind.LineBreak:
                sb.Append(Environment.NewLine);
                break;
            case MdInlineKind.Bold or MdInlineKind.Italic or MdInlineKind.Strike or MdInlineKind.Link or MdInlineKind.Image:
                if (inline.Children is { Length: > 0 } children)
                {
                    for (var i = 0; i < children.Length; i++)
                    {
                        AppendInlineText(sb, children[i]);
                    }
                }

                break;
        }
    }

    private static Control RenderParagraph(IReadOnlyList<MdInline> inlines)
    {
        if (HasImage(inlines))
        {
            return RenderWithImages(inlines);
        }

        if (inlines.Count == 1 && inlines[0] is { Kind: MdInlineKind.Math, Url: "display" } math)
        {
            return new MathView(math.Text, display: true);
        }

        if (inlines.Count > 1 && inlines[0].Kind == MdInlineKind.Footnote && inlines[1] is { Kind: MdInlineKind.Text } rest &&
            rest.Text.StartsWith(':'))
        {
            var note = new List<MdInline>(inlines.Count) { new(MdInlineKind.Bold, children: [new MdInline(MdInlineKind.Text, inlines[0].Text + ".")]) };
            note.Add(new MdInline(MdInlineKind.Text, rest.Text[1..]));
            for (var i = 2; i < inlines.Count; i++)
            {
                note.Add(inlines[i]);
            }

            var definition = Text(note, "md-p");
            definition.Classes.Add("md-footnote");
            return definition;
        }

        return Text(inlines, "md-p");
    }

    /// <summary>
    /// A paragraph that holds pictures: the text around each picture stays text, each picture becomes its own block. (Inside a
    /// heading, list item or table cell a picture is just its alt text, as a link - those rows keep their one text block.)
    /// </summary>
    private static Control RenderWithImages(IReadOnlyList<MdInline> inlines)
    {
        var stack = new StackPanel { Spacing = 6 };
        var run = new List<MdInline>();
        WrapPanel? row = null;
        for (var i = 0; i < inlines.Count; i++)
        {
            var inline = inlines[i];
            if (inline.Kind != MdInlineKind.Image)
            {
                // Blanks between two pictures keep them in one row; any real text ends the row.
                if (inline.Kind is MdInlineKind.SoftBreak or MdInlineKind.LineBreak ||
                    (inline.Kind == MdInlineKind.Text && string.IsNullOrWhiteSpace(inline.Text)))
                {
                    if (row is null)
                    {
                        run.Add(inline);
                    }

                    continue;
                }

                row = null;
                run.Add(inline);
                continue;
            }

            if (inline.Url is not { Length: > 0 } url)
            {
                continue;
            }

            if (row is null)
            {
                FlushRun(stack, run);
                row = new WrapPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
                stack.Children.Add(row);
            }

            row.Children.Add(new MarkdownImageView(url, PlainText(inline.Children)));
        }

        FlushRun(stack, run);
        return stack;
    }

    private static void FlushRun(StackPanel stack, List<MdInline> run)
    {
        for (var i = 0; i < run.Count; i++)
        {
            var inline = run[i];
            if (inline.Kind is not (MdInlineKind.SoftBreak or MdInlineKind.LineBreak) &&
                !(inline.Kind == MdInlineKind.Text && string.IsNullOrWhiteSpace(inline.Text)))
            {
                stack.Children.Add(Text(run, "md-p"));
                break;
            }
        }

        run.Clear();
    }

    private static string PlainText(MdInline[]? inlines) =>
        inlines is null or { Length: 0 } ? string.Empty : MarkdownBlockParser.PlainText(inlines);

    internal static bool TryPopulateTextBlock(MarkdownTextBlock target, MdBlock block)
    {
        if (block.Kind == MdBlockKind.Heading)
        {
            target.Classes.Add("md-text");
            target.Classes.Add("md-h" + block.Level.ToString(CultureInfo.InvariantCulture));
            target.SetInlines(block.Inlines);
            return true;
        }

        if (block.Kind == MdBlockKind.Paragraph
            && !HasImage(block.Inlines)
            && !(block.Inlines.Count == 1 && block.Inlines[0] is { Kind: MdInlineKind.Math, Url: "display" }))
        {
            if (block.Inlines.Count > 1 && block.Inlines[0].Kind == MdInlineKind.Footnote && block.Inlines[1] is { Kind: MdInlineKind.Text } rest &&
                rest.Text.StartsWith(':'))
            {
                var note = new List<MdInline>(block.Inlines.Count) { new(MdInlineKind.Bold, children: [new MdInline(MdInlineKind.Text, block.Inlines[0].Text + ".")]) };
                note.Add(new MdInline(MdInlineKind.Text, rest.Text[1..]));
                for (var i = 2; i < block.Inlines.Count; i++)
                {
                    note.Add(block.Inlines[i]);
                }

                target.Classes.Add("md-text");
                target.Classes.Add("md-p");
                target.Classes.Add("md-footnote");
                target.SetInlines(note);
                return true;
            }

            target.Classes.Add("md-text");
            target.Classes.Add("md-p");
            target.SetInlines(block.Inlines);
            return true;
        }

        return false;
    }

    private static MarkdownTextBlock Text(IReadOnlyList<MdInline> inlines, string cls)
    {
        var tb = new MarkdownTextBlock();
        tb.Classes.Add("md-text");
        tb.Classes.Add(cls);
        tb.SetInlines(inlines);
        return tb;
    }

    /// <summary>
    /// A fenced block: a Mermaid diagram when the fence says so, an ordinary code block otherwise. Whether a Mermaid type is
    /// enabled is decided by the block itself, so a disabled type keeps exactly the code-block chrome without a rebuild when the
    /// setting changes.
    /// </summary>
    private static Control RenderCode(MdBlock block, bool wrapCode = false)
    {
        var info = CodeInfo(block);
        if (block.Kind == MdBlockKind.Code && block.FenceClosed && info.AsSpan().Trim().Equals("math", StringComparison.OrdinalIgnoreCase) &&
            block.Text.Trim().Length > 0)
        {
            return new MathView(block.Text, display: true);
        }

        if (block.Kind == MdBlockKind.Code && IsMermaid(info))
        {
            return new MermaidBlockView(block.Text, info, block.FenceClosed);
        }

        // A closed svg fence is drawn as a picture tile; while it streams (or when it is not a loadable document) it is code.
        if (block.Kind == MdBlockKind.Code && block.FenceClosed && IsSvg(info) && block.Text.Contains("<svg", StringComparison.OrdinalIgnoreCase))
        {
            return new MarkdownImageView("svg", "SVG", block.Text);
        }

        var codeBlock = new MarkdownCodeBlock(block.Text, info);
        if (wrapCode)
        {
            codeBlock.WrapCode();
        }

        return codeBlock;
    }

    /// <summary>Whether a fence's info string declares SVG.</summary>
    internal static bool IsSvg(string info) =>
        info.AsSpan().Trim().Equals("svg", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a fence's info string declares Mermaid - its first word, case-insensitive ("mermaid title=…" too).</summary>
    internal static bool IsMermaid(string info)
    {
        var span = info.AsSpan().TrimStart();
        var end = span.IndexOfAny(' ', '\t');
        return (end < 0 ? span : span[..end]).Equals("mermaid", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The language label of a code block: its fence info string, or "html" for a block the parser read as raw HTML. One owner,
    /// because a streaming block is refreshed in place from the same block and would otherwise lose the label it first got.
    /// </summary>
    internal static string CodeInfo(MdBlock block) => block.Kind == MdBlockKind.Html ? "html" : block.Info;

    /// <summary>Whether a block renders as the ordinary <see cref="MarkdownCodeBlock"/> (not math, Mermaid or SVG).</summary>
    internal static bool IsPlainCode(MdBlock block) =>
        block.Kind == MdBlockKind.Html || (block.Kind == MdBlockKind.Code
            && !(block.FenceClosed && CodeInfo(block).AsSpan().Trim().Equals("math", StringComparison.OrdinalIgnoreCase))
            && !IsMermaid(CodeInfo(block))
            && !(block.FenceClosed && IsSvg(CodeInfo(block))));

    private static Control RenderQuote(MdBlock block, bool wrapCode = false)
    {
        var border = new Border { Child = RenderBlocks(block.Children, 6, wrapCode) };
        border.Classes.Add("md-quote");
        return border;
    }

    private static Control RenderList(MdBlock block)
    {
        var stack = new StackPanel { Spacing = 2 };
        stack.Classes.Add("md-list");
        AddListItems(stack, block, 0);
        return stack;
    }

    /// <summary>Appends the rows of <paramref name="block"/>'s items from <paramref name="from"/> on.</summary>
    private static void AddListItems(StackPanel stack, MdBlock block, int from)
    {
        var first = block.Items.Count > 0 ? block.Items[0].Number ?? 1 : 1;
        for (var index = from; index < block.Items.Count; index++)
        {
            var item = block.Items[index];
            var grid = new Grid { ColumnDefinitions = { new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star) } };
            var marker = new TextBlock
            {
                MinWidth = 22,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 0, 6, 0),
            };
            marker.Classes.Add("md-marker");
            if (item.Checked is { } done)
            {
                marker.Text = done ? "☑" : "☐";
                marker.Classes.Add(done ? "md-task-done" : "md-task-open");
            }
            else if (block.Ordered)
            {
                marker.Text = (first + index).ToString(CultureInfo.InvariantCulture) + ".";
            }
            else
            {
                marker.Text = "•";
            }

            var content = RenderBlocks(item.Blocks, 2);
            Grid.SetColumn(content, 1);
            grid.Children.Add(marker);
            grid.Children.Add(content);
            stack.Children.Add(grid);
        }
    }

    private static Control RenderTable(MdBlock block)
    {
        var columns = block.Aligns.Length;
        var grid = new Grid();
        for (var c = 0; c < columns; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        }

        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var c = 0; c < columns; c++)
        {
            grid.Children.Add(Cell(block.Header[c], block.Aligns[c], 0, c, header: true));
        }

        AddTableRows(grid, block, 0);
        var outer = new Border { Child = grid };
        outer.Classes.Add("md-table");
        return outer;
    }

    /// <summary>Appends the body rows of <paramref name="block"/> from <paramref name="from"/> on (grid row = body row + 1).</summary>
    private static void AddTableRows(Grid grid, MdBlock block, int from)
    {
        var columns = block.Aligns.Length;
        for (var r = from; r < block.Rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < columns; c++)
            {
                grid.Children.Add(Cell(block.Rows[r][c], block.Aligns[c], r + 1, c, header: false));
            }
        }
    }

    /// <summary>
    /// Grows a rendered list or table in place into <paramref name="next"/>, the next parse of the same streaming block: the
    /// item rows and table rows that come only from lines that had ended when <paramref name="rendered"/> was parsed
    /// (<paramref name="completeLines"/>) cannot change any more, so they are kept, and only the rest is rebuilt. Returns false
    /// when the block changed shape (another list type, other table columns) and the caller must render it afresh.
    /// </summary>
    internal static bool TryGrow(Control control, MdBlock rendered, MdBlock next, int completeLines)
    {
        if (rendered.Kind != next.Kind || rendered.StartLine != next.StartLine)
        {
            return false;
        }

        switch (next.Kind)
        {
            case MdBlockKind.List when control is StackPanel stack && stack.Classes.Contains("md-list") &&
                rendered.Ordered == next.Ordered && stack.Children.Count == rendered.Items.Count:
            {
                // An item is final once the item after it starts on an ended line: its lines are then fixed.
                var keep = 0;
                while (keep + 1 < rendered.Items.Count && keep < next.Items.Count &&
                    rendered.Items[keep + 1].StartLine <= completeLines &&
                    rendered.Items[keep].StartLine == next.Items[keep].StartLine &&
                    rendered.Items[keep].EndLine == next.Items[keep].EndLine &&
                    rendered.Items[keep].Number == next.Items[keep].Number)
                {
                    keep++;
                }

                stack.Children.RemoveRange(keep, stack.Children.Count - keep);
                AddListItems(stack, next, keep);
                return true;
            }

            case MdBlockKind.Table when control is Border { Child: Grid grid } border && border.Classes.Contains("md-table") &&
                next.Aligns.AsSpan().SequenceEqual(rendered.Aligns) && rendered.StartLine + 1 <= completeLines &&
                grid.RowDefinitions.Count == rendered.Rows.Count + 1:
            {
                // Header and delimiter have ended, so the columns are fixed; a body row is one line, final once that line ended.
                var keep = Math.Min(Math.Max(0, completeLines - (rendered.StartLine + 1)), Math.Min(rendered.Rows.Count, next.Rows.Count));
                var columns = next.Aligns.Length;
                var cells = (keep + 1) * columns;
                grid.Children.RemoveRange(cells, grid.Children.Count - cells);
                grid.RowDefinitions.RemoveRange(keep + 1, grid.RowDefinitions.Count - keep - 1);
                AddTableRows(grid, next, keep);
                return true;
            }

            default:
                return false;
        }
    }

    private static Border Cell(IReadOnlyList<MdInline> inlines, MdAlign align, int row, int column, bool header)
    {
        var text = Text(inlines, header ? "md-th" : "md-td");
        text.TextAlignment = align switch
        {
            MdAlign.Center => TextAlignment.Center,
            MdAlign.Right => TextAlignment.Right,
            _ => TextAlignment.Left,
        };
        var cell = new Border { Child = text };
        cell.Classes.Add("md-cell");
        if (header)
        {
            cell.Classes.Add("md-cell-head");
        }
        else if (row % 2 == 0)
        {
            cell.Classes.Add("md-cell-alt");
        }

        Grid.SetRow(cell, row);
        Grid.SetColumn(cell, column);
        return cell;
    }
}
