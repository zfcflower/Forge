using System.Globalization;
using System.Text;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.App.Models;
using Forge.App.UI.Theme;
using Forge.Editor.Lsp;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Controls;

public enum ForgeCodeEditorMenuMode
{
    Closed = 0,
    Toolbar = 1,
    Context = 2,
}

public static partial class ForgeCodeDiffView
{
    private const int CodeDrawnWhole = 48;
    private const string CodeMarkdownPreviewId = "code_editor_markdown_preview";
    internal const float CodeActionMarginWidth = ForgeMetrics.IconButtonBoxSmall;
    internal const float FoldMarginWidth = ForgeMetrics.IconButtonBoxSmall;
    internal const float LineNumberGap = 8f;
    internal const float CodeEditorPadLeft = 8f;
    internal const float CodeEditorPadRight = 10f;
    internal const float CodeEditorPadTop = 8f;
    internal const float CodeEditorPadBottom = 12f;
    private const float LineHeightFactor = 18f / 13f;
    private const string SpaceMarker = "\u00b7";
    private const string TabMarker = "\u2192";
    private const string ControlMarker = "\u25a1";
    private const string EndOfLineMarker = "\u00b6";
    private static readonly Dictionary<int, VectorPath> SquigglePaths = new();
    private static readonly Lock SquigglePathsLock = new();

    private static VectorPath SquigglePath(int width)
    {
        lock (SquigglePathsLock)
        {
            if (SquigglePaths.TryGetValue(width, out var cached))
            {
                return cached;
            }

            if (SquigglePaths.Count >= 256)
            {
                SquigglePaths.Clear();
            }

            var builder = new StringBuilder(width * 4);
            builder.Append("M0 1.5");
            for (var x = 2; x <= width; x += 2)
            {
                builder.Append('L').Append(x).Append(' ').Append((x / 2) % 2 == 0 ? "1.5" : "0.5");
            }

            var path = VectorPath.Parse(builder.ToString(), new RectF(0, 0, width, 2f))
                .WithStroke(1f, LineCap.Round, LineJoin.Round);
            SquigglePaths[width] = path;
            return path;
        }
    }

    internal static float CodeLineHeight(float size) => MathF.Max(1f, MathF.Round(size * LineHeightFactor));
    internal static float CodeCellWidth(float size) => ForgeFonts.CodeCellWidth(size);
    internal static long CodeRowKey(int block) => 0x1000_0000L + ((long)block * 8L);
    internal static long CodeRowWrapKey(int block) => 0x0800_0000L + ((long)block * 8L);

    internal readonly record struct ForgeCodeGutter(
        float LineHeight,
        float CellWidth,
        float NumberWidth,
        float FoldWidth,
        float BulbWidth,
        float TextLeft);

    internal static ForgeCodeGutter MeasureCodeGutter(int blockCount, float size, bool showLineNumbers, bool foldingEnabled)
    {
        var lineHeight = CodeLineHeight(size);
        var cellWidth = CodeCellWidth(size);
        var maxDigits = Math.Max(2, DigitCount(blockCount));
        var numberWidth = showLineNumbers ? (maxDigits * cellWidth) + LineNumberGap : 0f;
        var foldWidth = foldingEnabled ? FoldMarginWidth : 0f;
        return new ForgeCodeGutter(
            lineHeight,
            cellWidth,
            numberWidth,
            foldWidth,
            CodeActionMarginWidth,
            numberWidth + foldWidth + CodeActionMarginWidth);
    }

    private static int DigitCount(int value)
    {
        var digits = 1;
        while (value >= 10)
        {
            value /= 10;
            digits++;
        }

        return digits;
    }

    internal static int DisplayColumns(ReadOnlySpan<char> text, int end)
    {
        var columns = 0;
        for (var i = 0; i < end; i++)
        {
            if (text[i] == '\r')
            {
                continue;
            }

            columns = text[i] == '\t' ? ((columns / 4) + 1) * 4 : columns + 1;
        }

        return columns;
    }

    private static ColorF LookColor(ReadOnlySpan<ColorF> colors, int look) =>
        (uint)look < (uint)colors.Length ? colors[look] : colors[0];

    private static void RenderCodeBlockSpans<TMessage>(
        Ui<TMessage> ui,
        ForgeCodeEditorMetrics.LineMeasure line,
        ReadOnlySpan<ColorF> colors,
        ColorF linkColor,
        int highlightA,
        int highlightB,
        ColorF highlightFill,
        ref int spanId) where TMessage : struct
    {
        var text = line.Layout.Text;
        for (var i = 0; i < line.SegmentCount; i++)
        {
            var segment = line.Segments[i];
            var segmentEnd = segment.Start + segment.Length;
            if (segment.Length <= 0)
            {
                continue;
            }

            var isLink = (segment.Flags & ForgeCodeEditorMetrics.SegmentLink) != 0;
            var look = (segment.Flags & ForgeCodeEditorMetrics.SegmentPreedit) != 0 ? 0 : segment.Look;
            var cursor = segment.Start;
            while (cursor < segmentEnd)
            {
                var next = segmentEnd;
                if (highlightA >= cursor && highlightA < next)
                {
                    next = highlightA;
                }

                if (highlightB >= cursor && highlightB < next)
                {
                    next = highlightB;
                }

                if (next > cursor)
                {
                    EmitCodeSpan(
                        ui,
                        text,
                        cursor,
                        next - cursor,
                        look,
                        colors,
                        linkColor,
                        isLink,
                        cursor == segment.Start ? segment.PadStart : 0f,
                        next == segmentEnd ? segment.PadEnd : 0f,
                        highlighted: false,
                        highlightFill,
                        ref spanId);
                    cursor = next;
                    continue;
                }

                EmitCodeSpan(
                    ui,
                    text,
                    cursor,
                    1,
                    look,
                    colors,
                    linkColor,
                    isLink,
                    cursor == segment.Start ? segment.PadStart : 0f,
                    cursor + 1 == segmentEnd ? segment.PadEnd : 0f,
                    highlighted: true,
                    highlightFill,
                    ref spanId);
                cursor++;
            }
        }
    }

    private static void EmitCodeSpan<TMessage>(
        Ui<TMessage> ui,
        ReadOnlySpan<char> text,
        int start,
        int length,
        int look,
        ReadOnlySpan<ColorF> colors,
        ColorF linkColor,
        bool isLink,
        float padStart,
        float padEnd,
        bool highlighted,
        ColorF highlightFill,
        ref int spanId) where TMessage : struct
    {
        var span = ui.Span(text.Slice(start, length)).Id(++spanId).TextColor(LookColor(colors, look));
        if (isLink)
        {
            span.TextColor(linkColor).Underline();
        }

        if (highlighted)
        {
            span.Fill(highlightFill).Radius(2f);
        }

        if (padStart > 0f)
        {
            span.PadStart(padStart);
        }

        if (padEnd > 0f)
        {
            span.PadEnd(padEnd);
        }
    }

    private static void RenderCodeLineInlays<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeCodeEditorMetrics metrics,
        ForgeCodeEditorMetrics.LineMeasure line,
        int block,
        int lineStart,
        ReadOnlySpan<ForgeInlayHint> hints,
        float leftX,
        float size,
        float effectiveSize,
        float lineHeightMultiple,
        PointerState? inlayPointerState,
        Func<long, TMessage> onInlayPointerMove,
        Func<long, TMessage> onInlayClick) where TMessage : struct
    {
        var cellWidth = metrics.FallbackCellWidth;
        var addedWidth = 0f;
        var lineLength = line.DisplayLength - line.PreeditLength;
        for (var i = 0; i < hints.Length; i++)
        {
            var hint = hints[i];
            if (hint.Offset < lineStart || hint.Offset > lineStart + lineLength)
            {
                continue;
            }

            if (!metrics.TryGetHintPlacement(line, hint, lineStart, effectiveSize, out var localX, out var localY, out _))
            {
                var local = Math.Clamp(hint.Offset - lineStart, 0, lineLength);
                localX = (DisplayColumns(line.Layout.Text, local) * cellWidth) + addedWidth;
                localY = 0f;
                addedWidth += hint.DisplayText.Length * cellWidth;
            }

            var x = leftX + localX;
            var color = hint.Kind == InlayHintKind.Type ? p.TextSecondary : p.TextMuted;
            var hintBaseId = 0x2000_0000L + ((long)block << 12) + ((long)i << 6);
            if (hint.Parts is { Count: > 0 } parts)
            {
                var prefix = hint.PaddingLeft ? metrics.MeasureText(" ", effectiveSize) : 0f;
                for (var partIndex = 0; partIndex < parts.Count; partIndex++)
                {
                    var part = parts[partIndex];
                    if (part.Text.Length == 0)
                    {
                        continue;
                    }

                    var partX = x + prefix;
                    var key = ForgeInlayHintIndex.PackKey(block, hint.Offset, partIndex + 1);
                    var item = ui.Text(part.Text, id: hintBaseId + 100 + partIndex)
                        .Font(ForgeFonts.Code)
                        .FontSize(size)
                        .LineHeight(lineHeightMultiple)
                        .TextColor(color)
                        .Absolute(partX, localY)
                        .KeepsFocus()
                        .Cursor(part.Target is not null ? PointerCursor.Pointer : PointerCursor.Default)
                        .ClickPart(ForgeCodeEditorParts.Inlay(hint.Offset, partIndex + 1))
                        .OnClick(onInlayClick(key));
                    if (inlayPointerState is not null)
                    {
                        item.OnPointerMove(inlayPointerState, onInlayPointerMove(key));
                    }

                    prefix += metrics.MeasureText(part.Text, effectiveSize);
                }
            }
            else
            {
                var key = ForgeInlayHintIndex.PackKey(block, hint.Offset, 0);
                var item = ui.Text(hint.DisplayText, id: hintBaseId + 100)
                    .Font(ForgeFonts.Code)
                    .FontSize(size)
                    .LineHeight(lineHeightMultiple)
                    .TextColor(color)
                    .Absolute(x, localY)
                    .KeepsFocus()
                    .Cursor(PointerCursor.Pointer)
                    .ClickPart(ForgeCodeEditorParts.Inlay(hint.Offset, 0))
                    .OnClick(onInlayClick(key));
                if (inlayPointerState is not null)
                {
                    item.OnPointerMove(inlayPointerState, onInlayPointerMove(key));
                }
            }
        }
    }

    private static void BindCodeKey<TMessage>(
        Element<TMessage> root,
        ForgeKeymap keymap,
        string actionId,
        TMessage command) where TMessage : struct
    {
        if (keymap.TryGet(actionId, out var key, out var modifiers))
        {
            root.OnKey(key, modifiers, command);
        }
    }

    private static void RenderCodeEditorSurface<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        string filePath,
        ForgeCodeDocument editor,
        IReadOnlyList<StyledRun> syntaxRuns,
        bool wordWrap,
        bool isReadOnly,
        bool showLineNumbers,
        bool foldingEnabled,
        bool inlayHintsEnabled,
        ForgeInlayHintIndex? inlayHints,
        IReadOnlyList<TextMark>? diagnosticMarks,
        bool showReviewTools,
        IReadOnlyList<ReviewComment>? reviewComments,
        IReadOnlySet<long>? lostReviewComments,
        ForgeReviewComposerState reviewComposer,
        bool lspCompletionOpen,
        bool hasCodeActions,
        PointerState? linePointerState,
        PointerState? inlayPointerState,
        ForgeCodeEditorControl<TMessage>? editorControl,
        ForgeCodeEditorMetrics metrics,
        float editorViewportWidth,
        float editorViewportHeight,
        ForgeCodeEditorDisplayOptions display,
        ForgeKeymap keymap,
        in ForgeCodeEditorCallbacks<TMessage> cb) where TMessage : struct
    {
        var size = ForgeMetrics.FontSizeCode;
        var gutter = MeasureCodeGutter(editor.BlockCount, size, showLineNumbers, foldingEnabled);
        var lineHeight = gutter.LineHeight;
        var lineHeightMultiple = lineHeight / size;
        var cellWidth = gutter.CellWidth;
        var effectiveSize = size * ui.TextScale;
        var contentWidth = editorViewportWidth > 0f
            ? MathF.Max(1f, editorViewportWidth - CodeEditorPadLeft - CodeEditorPadRight - gutter.TextLeft)
            : metrics.LastContentWidth > 0f ? metrics.LastContentWidth : 640f;
        var lineHeightActual = lineHeight * ui.TextScale;
        var bottomPadding = CodeEditorPadBottom;
        if (display.ScrollBelowDocument && editorViewportHeight > 0f)
        {
            bottomPadding += MathF.Max(0f, editorViewportHeight - lineHeightActual);
        }

        metrics.FallbackCellWidth = cellWidth;
        metrics.BeginFrame();
        Span<ColorF> syntaxColors = stackalloc ColorF[10];
        var baseColors = ForgeSyntaxHighlighter.GetEditorColors(p);
        baseColors.CopyTo(syntaxColors);
        syntaxColors[9] = p.StatusError;

        editor.Suggesting = lspCompletionOpen;
        RenderedTextInputs.Document<TMessage>(CodeEditorFieldId, editor, editable: !isReadOnly, onChange: cb.OnTextChanged);
        var root = ui.Box(id: CodeEditorFieldId, role: Role.TextField, label: filePath)
            .Direction(Axis.Column)
            .Grow()
            .MinWidth(0f)
            .MinHeight(0f)
            .FillWidth()
            .Fill(p.CardBg)
            .Border(0f, ColorF.Transparent)
            .FocusRing(false)
            .Pad(new Edges(CodeEditorPadLeft, CodeEditorPadTop, CodeEditorPadRight, bottomPadding))
            .Font(ForgeFonts.Code)
            .FontSize(size)
            .TextColor(p.TextPrimary)
            .Scroll(wordWrap ? ScrollMode.Vertical : ScrollMode.Both)
            .Scrollbars(ForgeMetrics.ScrollBarSize, false)
            .OnScroll(cb.OnCodeEditorScrolled)
            .OnResize(cb.OnEditorResized)
            .Edits(editor, cb.OnTextChanged)
            .OnLink(cb.OnLinkFollowed)
            .OnFocusChange(cb.OnEditorFocusChanged)
            .OnContextMenu(cb.OnOpenContextMenu);

        if (editorControl is not null)
        {
            root.Control(editorControl, cb.OnTextChanged);
        }

        if (!isReadOnly)
        {
            BindCodeKey(root, keymap, "view.saveDocument", cb.OnSave);
            BindCodeKey(root, keymap, "editor.rename", cb.OnLspRename);
            BindCodeKey(root, keymap, "view.lspCompletion", cb.OnLspCompletion);
            BindCodeKey(root, keymap, "editor.codeAction", cb.OnLspCodeActions);
            BindCodeKey(root, keymap, "editor.format", cb.OnLspFormat);
        }

        BindCodeKey(root, keymap, "editor.definition", cb.OnLspDefinition);
        BindCodeKey(root, keymap, "editor.implementation", cb.OnLspImplementation);
        BindCodeKey(root, keymap, "view.lspReferences", cb.OnLspReferences);
        root.OnKey(Keys.F1, cb.OnLspHover);
        root.OnKey(Keys.O, KeyModifiers.Ctrl | KeyModifiers.Shift, cb.OnLspSymbols);
        root.OnKey(Keys.M, KeyModifiers.Ctrl | KeyModifiers.Shift, cb.OnLspDiagnostics);
        BindCodeKey(root, keymap, "editor.signatureHelp", cb.OnLspSignatureHelp);
        BindCodeKey(root, keymap, "view.lspWorkspaceSymbol", cb.OnLspWorkspaceSymbol);
        BindCodeKey(root, keymap, "editor.toggleFold", cb.OnToggleFold);
        BindCodeKey(root, keymap, "editor.foldAll", cb.OnFoldAll);
        BindCodeKey(root, keymap, "editor.unfoldAll", cb.OnUnfoldAll);
        BindCodeKey(root, keymap, "editor.toggleInlayHints", cb.OnToggleInlayHints);
        BindCodeKey(root, keymap, "editor.find", cb.OnFind);
        BindCodeKey(root, keymap, "editor.replace", cb.OnReplace);
        root.OnKey(Keys.Escape, cb.OnEditorEscape);

        var text = editor.Text;
        var blockCount = editor.BlockCount;
        var textLeft = gutter.TextLeft;
        var hasInlay = inlayHintsEnabled && inlayHints is { IsEmpty: false };
        var caretLine = editor.Length == 0 ? 0 : editor.BlockOf(editor.Caret);
        var bracketOpenOffset = -1;
        var bracketCloseOffset = -1;
        var hasBrackets = editor.Preedit.IsEmpty && editor.TryGetEnclosingBrackets(out bracketOpenOffset, out bracketCloseOffset);
        var reviewCommentList = showReviewTools ? reviewComments : null;
        var reviewCommentCount = reviewCommentList?.Count ?? 0;
        var reviewCommentCursor = 0;
        var maxReviewLine = Math.Max(1, blockCount);
        var showHoverAdd = showReviewTools && showLineNumbers && !reviewComposer.IsOpen && !reviewComposer.IsBusy && !editor.HasSelection;
        var reviewAddLabel = showReviewTools ? Loc.Instance["review.editor.add"] : string.Empty;
        var reviewCardActions = cb.ReviewCardActions;
        var reviewHoverIconLeft = ((MathF.Max(0f, gutter.NumberWidth - LineNumberGap)) - 24f) * 0.5f;
        var reviewHoverIconTop = (lineHeight - 24f) * 0.5f;

        using (Container<TMessage> open = ui.Open(root))
        {
            VirtualWindow rows = new(0, blockCount);
            var virtualized = blockCount > CodeDrawnWhole;
            if (virtualized)
            {
                rows = open.RowsNearView(editor.BlockKeys);
            }

            if (reviewCommentList is not null)
            {
                while (reviewCommentCursor < reviewCommentCount
                    && ReviewCommentTargetLine(reviewCommentList[reviewCommentCursor], maxReviewLine) < rows.First + 1)
                {
                    reviewCommentCursor++;
                }
            }

            var markScan = 0;
            var markCount = diagnosticMarks?.Count ?? 0;
            if (markCount > 0 && rows.First > 0)
            {
                var firstLineStart = editor.BlockStart(rows.First);
                int lo = 0, hi = markCount;
                while (lo < hi)
                {
                    var mid = lo + ((hi - lo) >> 1);
                    if (diagnosticMarks![mid].Start < firstLineStart)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                markScan = lo;
                while (markScan > 0)
                {
                    var previous = diagnosticMarks![markScan - 1];
                    if (previous.Start + previous.Length <= firstLineStart)
                    {
                        break;
                    }

                    markScan--;
                }
            }

            for (var block = rows.First; block < rows.End; block++)
            {
                var reviewFirst = reviewCommentCursor;
                if (reviewCommentList is not null && reviewCommentCursor < reviewCommentCount)
                {
                    var reviewLine = block + 1;
                    while (reviewCommentCursor < reviewCommentCount
                        && ReviewCommentTargetLine(reviewCommentList[reviewCommentCursor], maxReviewLine) <= reviewLine)
                    {
                        reviewCommentCursor++;
                    }
                }

                var reviewLast = reviewCommentCursor;
                if (editor.IsLineHidden(block))
                {
                    if (virtualized)
                    {
                        using (ui.Open(ui.Box(id: CodeRowKey(block)).Height(0f)))
                        {
                        }
                    }

                    continue;
                }

                var rowKey = CodeRowKey(block);
                var pinnedCells = 1 + (foldingEnabled ? 1 : 0) + (showLineNumbers ? 1 : 0);
                using (Container<TMessage>? reviewWrapper = showReviewTools
                    ? ui.Open(ui.Column(id: CodeRowWrapKey(block)).FillWidth())
                    : null)
                {
                    var row = ui.Row(id: rowKey).FillWidth().AlignItems(Align.Start).MinWidth(0f).PinCells(wordWrap ? 0 : pinnedCells);
                    if (showReviewTools)
                    {
                        row.HoverFill(ColorF.Transparent);
                    }

                    using (row)
                    {
                        if (linePointerState is not null)
                        {
                            row.OnPointerMove(linePointerState, cb.OnEditorLinePointerMove(block));
                        }

                        if (showLineNumbers)
                        {
                            ui.Text(CultureInfo.InvariantCulture, $"{block + 1}", id: rowKey + 2)
                                .Width(gutter.NumberWidth)
                                .PadEnd(LineNumberGap)
                                .KeepSize()
                                .Font(ForgeFonts.Code)
                                .FontSize(size)
                                .LineHeight(lineHeightMultiple)
                                .TextAlign(TextAlign.End)
                                .TextColor(p.TextMuted);
                        }

                        if (foldingEnabled)
                        {
                            var foldIndex = editor.FoldIndexStartingAt(block);
                            using (ui.Row().Width(FoldMarginWidth).Height(lineHeight).KeepSize())
                            {
                                if (foldIndex >= 0)
                                {
                                    var collapsed = editor.IsFoldCollapsedAt(foldIndex);
                                    var foldLabel = Loc.Instance["editor.menu.toggleFold"];
                                    using (ui.Row(id: rowKey + 1, role: Role.Button, label: foldLabel)
                                        .Absolute(0f, (lineHeight - ForgeMetrics.IconButtonBoxSmall) * 0.5f)
                                        .Size(ForgeMetrics.IconButtonBoxSmall)
                                        .Radius(ForgeMetrics.RadiusSm)
                                        .HoverFill(p.IconButtonHover)
                                        .KeepSize()
                                        .ItemsCenter()
                                        .JustifyCenter()
                                        .Cursor(PointerCursor.Pointer)
                                        .KeepsFocus()
                                        .ClickPart(ForgeCodeEditorParts.Fold(block))
                                        .OnClick(cb.OnToggleFoldAtLine(block))
                                        .Tooltip(foldLabel))
                                    {
                                        ui.Icon(collapsed ? ForgeIcons.ChevronRight : ForgeIcons.ChevronDown)
                                            .Size(ForgeMetrics.IconButtonGlyphSmall)
                                            .TextColor(p.TextMuted)
                                            .Decorative();
                                    }
                                }
                                else
                                {
                                    ui.Box(id: rowKey + 1).Width(FoldMarginWidth).Height(lineHeight).KeepSize();
                                }
                            }
                        }

                        using (ui.Row().Width(CodeActionMarginWidth).Height(lineHeight).KeepSize())
                        {
                            if (hasCodeActions && block == caretLine)
                            {
                                var bulbLabel = Loc.Instance["keymap.action.editor.codeAction"];
                                using (ui.Row(id: rowKey + 4, role: Role.Button, label: bulbLabel)
                                    .Absolute(0f, (lineHeight - ForgeMetrics.IconButtonBoxSmall) * 0.5f)
                                    .Size(ForgeMetrics.IconButtonBoxSmall)
                                    .Radius(ForgeMetrics.RadiusSm)
                                    .HoverFill(p.IconButtonHover)
                                    .KeepSize()
                                    .ItemsCenter()
                                    .JustifyCenter()
                                    .Cursor(PointerCursor.Pointer)
                                    .KeepsFocus()
                                    .ClickPart(ForgeCodeEditorParts.Bulb)
                                    .OnClick(cb.OnLspCodeActions)
                                    .Tooltip(bulbLabel))
                                {
                                    ui.Icon(ForgeIcons.LightbulbFilled).Size(ForgeMetrics.IconButtonGlyphSmall).TextColor(p.BrandAction).Decorative();
                                }
                            }
                            else
                            {
                                ui.Box(id: rowKey + 4).Width(CodeActionMarginWidth).Height(lineHeight).KeepSize();
                            }
                        }

                        var hints = hasInlay ? inlayHints!.GetLine(block) : ReadOnlySpan<ForgeInlayHint>.Empty;
                        var line = metrics.UpdateLine(
                            editor,
                            syntaxRuns,
                            hasInlay ? inlayHints : null,
                            block,
                            contentWidth,
                            effectiveSize,
                            lineHeightMultiple,
                            wordWrap,
                            display.Hyperlinks);
                        Container<TMessage> para = ui.Paragraph(id: rowKey + 3)
                            .Grow()
                            .MinWidth(0f)
                            .Wrap(wordWrap)
                            .Font(ForgeFonts.Code)
                            .FontSize(size)
                            .TextColor(p.TextPrimary)
                            .LineHeight(lineHeightMultiple)
                            .TabSize(4)
                            .TextDirection(TextDirection.LeftToRight)
                            .ShowsBlock(block);
                        if (display.HighlightCurrentLine && block == caretLine)
                        {
                            para = para.Fill(p.SurfaceHover);
                        }

                        var spanId = 0;
                        var bracketA = -1;
                        var bracketB = -1;
                        if (hasBrackets)
                        {
                            var blockStart = editor.BlockStart(block);
                            var blockEnd = editor.BlockEnd(block);
                            if (bracketOpenOffset >= blockStart && bracketOpenOffset < blockEnd)
                            {
                                bracketA = bracketOpenOffset - blockStart;
                            }

                            if (bracketCloseOffset >= blockStart && bracketCloseOffset < blockEnd)
                            {
                                bracketB = bracketCloseOffset - blockStart;
                            }
                        }

                        using (para)
                        {
                            RenderCodeBlockSpans(
                                ui,
                                line,
                                syntaxColors,
                                p.BrandAction,
                                bracketA,
                                bracketB,
                                p.BrandTintStrong,
                                ref spanId);
                        }

                        if (hasInlay && hints.Length > 0)
                        {
                            RenderCodeLineInlays(
                                ui,
                                p,
                                metrics,
                                line,
                                block,
                                editor.BlockStart(block),
                                hints,
                                textLeft,
                                size,
                                effectiveSize,
                                lineHeightMultiple,
                                inlayPointerState,
                                cb.OnInlayHintPointerMove,
                                cb.OnInlayHintClick);
                        }

                        if (markCount > 0)
                        {
                            var blockStart = editor.BlockStart(block);
                            var blockEnd = editor.BlockEnd(block);
                            while (markScan < markCount &&
                                diagnosticMarks![markScan].Start + diagnosticMarks[markScan].Length <= blockStart)
                            {
                                markScan++;
                            }

                            var squiggleIndex = 0;
                            var hasDot = false;
                            var dotOffset = 0;
                            var dotColor = p.TextMuted;
                            for (var m = markScan; m < markCount; m++)
                            {
                                var mark = diagnosticMarks![m];
                                if (mark.Length > 0 && mark.Start >= blockEnd)
                                {
                                    break;
                                }

                                var segStart = Math.Max(mark.Start, blockStart);
                                var segEnd = Math.Min(mark.Start + mark.Length, blockEnd);
                                if (segEnd <= segStart)
                                {
                                    continue;
                                }

                                var color = mark.Kind switch
                                {
                                    NoticeKind.Error => p.StatusError,
                                    NoticeKind.Warning => p.StatusWarning,
                                    NoticeKind.Info => p.StatusInfo,
                                    _ => p.TextMuted,
                                };
                                if (!hasDot)
                                {
                                    hasDot = true;
                                    dotOffset = mark.Start;
                                    dotColor = color;
                                }

                                if (line.HasLayout)
                                {
                                    var rangeCount = metrics.CollectRangeSegments(line, segStart - blockStart, segEnd - blockStart, out var ranges);
                                    for (var r = 0; r < rangeCount; r++)
                                    {
                                        var range = ranges[r];
                                        var x = textLeft + range.Left;
                                        var width = MathF.Max(4f, range.Right - range.Left);
                                        var squiggleWidth = (int)(MathF.Ceiling(width / 4f) * 4f);
                                        ui.Icon(SquigglePath(squiggleWidth), id: 0x3000_0000L + ((long)block << 12) + squiggleIndex++)
                                            .Decorative()
                                            .Absolute(x, range.Top + range.Height - 2.5f)
                                            .Width(squiggleWidth)
                                            .Height(2f)
                                            .TextColor(color);
                                    }
                                }
                                else
                                {
                                    var lineText = text.Slice(blockStart, blockEnd - blockStart);
                                    var startCol = DisplayColumns(lineText, segStart - blockStart);
                                    var endCol = DisplayColumns(lineText, segEnd - blockStart);
                                    var x = textLeft + (startCol * cellWidth);
                                    var width = MathF.Max(4f, (endCol - startCol) * cellWidth);
                                    var squiggleWidth = (int)(MathF.Ceiling(width / 4f) * 4f);
                                    ui.Icon(SquigglePath(squiggleWidth), id: 0x3000_0000L + ((long)block << 12) + squiggleIndex++)
                                        .Decorative()
                                        .Absolute(x, lineHeight - 2.5f)
                                        .Width(squiggleWidth)
                                        .Height(2f)
                                        .TextColor(color);
                                }
                            }

                            if (hasDot)
                            {
                                float dotX;
                                float dotY;
                                if (line.HasLayout && ForgeCodeEditorMetrics.TryGetOffsetPoint(
                                        line,
                                        blockEnd - blockStart,
                                        out var endX,
                                        out var endLineTop,
                                        out var endLineHeight))
                                {
                                    dotX = textLeft + endX + 0.5f;
                                    dotY = endLineTop + ((endLineHeight - 12f) * 0.5f);
                                }
                                else
                                {
                                    var lineText = text.Slice(blockStart, blockEnd - blockStart);
                                    var lineColumns = DisplayColumns(lineText, lineText.Length);
                                    dotX = textLeft + (lineColumns * cellWidth) + 0.5f;
                                    dotY = (lineHeight - 12f) * 0.5f;
                                }

                                var dotLabel = Loc.Instance["keymap.action.editor.codeAction"];
                                using (ui.Row(id: 0x4000_0000L + block, role: Role.Button, label: dotLabel)
                                    .Absolute(dotX, dotY)
                                    .Size(12f)
                                    .ItemsCenter()
                                    .JustifyCenter()
                                    .Cursor(PointerCursor.Pointer)
                                    .KeepsFocus()
                                    .ClickPart(ForgeCodeEditorParts.Diagnostic(dotOffset))
                                    .OnClick(cb.OnDiagnosticClick(dotOffset))
                                    .Tooltip(dotLabel))
                                {
                                    ui.Box().Size(5f).Radius(2.5f).Fill(dotColor).Decorative();
                                }
                            }
                        }

                        if (display.ShowSpaces || display.ShowTabs || display.ShowControlCharacters || display.ShowEndOfLine)
                        {
                            var markerCount = metrics.CollectMarkers(
                                line,
                                display.ShowSpaces,
                                display.ShowTabs,
                                display.ShowControlCharacters,
                                display.ShowEndOfLine,
                                out var markers);
                            for (var mi = 0; mi < markerCount; mi++)
                            {
                                var marker = markers[mi];
                                var markerText = marker.Glyph switch
                                {
                                    '\u00b7' => SpaceMarker,
                                    '\u2192' => TabMarker,
                                    '\u25a1' => ControlMarker,
                                    _ => EndOfLineMarker,
                                };
                                ui.Text(markerText, id: 0x5000_0000L + ((long)block << 16) + mi)
                                    .Font(ForgeFonts.Code)
                                    .FontSize(size)
                                    .LineHeight(lineHeightMultiple)
                                    .TextColor(p.TextMuted)
                                    .Absolute(textLeft + marker.X, marker.Y)
                                    .HitTest(false)
                                    .Decorative();
                            }
                        }

                        if (display.ColumnRulers is { Length: > 0 } columnRulers)
                        {
                            var rulerHeight = line.HasLayout && line.Layout.LineCount > 0
                                ? line.Layout.Lines[line.Layout.LineCount - 1].Top + line.Layout.Lines[line.Layout.LineCount - 1].Height
                                : lineHeight;
                            var rulerBaseId = 0x6000_0000L + ((long)block << 8);
                            for (var ri = 0; ri < columnRulers.Length; ri++)
                            {
                                var rulerX = textLeft + (columnRulers[ri] * cellWidth);
                                ui.Line(rulerX, 0f, rulerX, rulerHeight, color: p.BorderStrong, width: 1f, id: rulerBaseId + ri);
                            }
                        }

                        if (showReviewTools && showHoverAdd)
                        {
                            ui.RenderForgeReviewAddIcon(
                                p,
                                0x7000_0000L + block,
                                reviewAddLabel,
                                reviewHoverIconLeft,
                                reviewHoverIconTop,
                                cb.OnOpenReviewCommentAtLine(block + 1),
                                showOnHover: true,
                                clickPart: ForgeCodeEditorParts.ReviewAdd(block + 1));
                        }
                    }

                    if (showReviewTools)
                    {
                        if (reviewCommentList is not null)
                        {
                            var activeId = reviewComposer.ActiveCommentId;
                            for (var i = reviewFirst; i < reviewLast; i++)
                            {
                                var comment = reviewCommentList[i];
                                if (comment.Side != ReviewCommentSide.Worktree)
                                {
                                    continue;
                                }

                                RenderCodeReviewCard(
                                    ui,
                                    comment,
                                    activeId,
                                    lostReviewComments is not null && lostReviewComments.Contains(comment.Id),
                                    editorControl?.ReviewCardControl(comment.Id),
                                    in reviewCardActions);
                            }
                        }

                    }
                }
            }
        }
    }

    public static void RenderForgeCodeEditor<TMessage>(
        this Ui<TMessage> ui,
        string tabId,
        string filePath,
        ForgeCodeLanguage language,
        ForgeCodeDocument editor,
        IReadOnlyList<StyledRun> syntaxRuns,
        TextEditor findEditor,
        IReadOnlyList<TextMatch> findMatches,
        bool findTruncated,
        int currentMatchIndex,
        bool wordWrap,
        bool isReadOnly,
        bool isDirty,
        bool isMarkdownFile,
        bool isMarkdownPreview,
        MarkdownDocument? markdownDoc,
        bool showLineNumbers,
        bool foldingEnabled,
        bool inlayHintsEnabled,
        ForgeInlayHintIndex? inlayHints,
        IReadOnlyList<TextMark>? diagnosticMarks,
        ForgeEditorLspState lspState,
        bool showReviewTools,
        int draftCount,
        IReadOnlyList<ReviewComment>? reviewComments,
        IReadOnlySet<long>? lostReviewComments,
        ForgeReviewComposerState reviewComposer,
        PointerState? linePointerState,
        PointerState? inlayPointerState,
        ForgeCodeEditorMenuMode contextMenuMode,
        int openContextSubmenu,
        PointerState[] contextSubmenuPointers,
        bool lspCompletionOpen,
        bool hasCodeActions,
        ForgeCodeEditorControl<TMessage>? editorControl,
        ForgeCodeEditorMetrics metrics,
        TextEditor replaceEditor,
        bool replaceOpen,
        bool findOpen,
        float editorViewportWidth,
        float editorViewportHeight,
        ForgeCodeEditorDisplayOptions display,
        ForgeKeymap keymap,
        in ForgeCodeEditorCallbacks<TMessage> cb) where TMessage : struct
    {
        var p = ui.Palette();
        var editorColumn = ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg).OnKey(Keys.Escape, cb.OnEditorEscape);
        BindCodeKey(editorColumn, keymap, "editor.find", cb.OnFind);
        BindCodeKey(editorColumn, keymap, "editor.replace", cb.OnReplace);
        using (editorColumn)
        {
            using (ui.Row()
                .FillWidth()
                .Height(32f)
                .Pad(new Edges(10f, 0f, 8f, 0f))
                .Gap(ForgeMetrics.IconButtonGapLarge)
                .Fill(p.PanelBand)
                .BorderBottom(1f, p.Border)
                .ItemsCenter())
            {
                ui.Text(filePath)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f)
                    .Tooltip(filePath);

                if (isMarkdownFile)
                {
                    var markdownLabel = isMarkdownPreview ? Loc.Instance["editor.markdown.source"] : Loc.Instance["changes.diff.preview"];
                    ui.ForgeIconButton(
                        ForgeIcons.CodeBlock,
                        markdownLabel,
                        cb.OnToggleMarkdownPreview,
                        size: ForgeIconButtonSize.Large,
                        isActive: !isMarkdownPreview,
                        tooltip: isMarkdownPreview ? Loc.Instance["editor.markdown.toSourceTooltip"] : Loc.Instance["editor.markdown.toPreviewTooltip"]);
                }

                ui.ForgeIconButton(
                    ForgeIcons.Wrap,
                    Loc.Instance["files.wrap"],
                    cb.OnToggleWrap,
                    size: ForgeIconButtonSize.Large,
                    isActive: wordWrap,
                    tooltip: Loc.Instance["editor.wrap.tooltip"]);
                ui.ForgeIconButton(
                    isReadOnly ? ForgeIcons.ShieldCheck : ForgeIcons.Edit,
                    isReadOnly ? Loc.Instance["extensions.sideEffect.readOnly"] : Loc.Instance["editor.mode.editing"],
                    cb.OnToggleReadOnly,
                    size: ForgeIconButtonSize.Large,
                    isActive: !isReadOnly,
                    tooltip: isReadOnly ? Loc.Instance["editor.mode.toEditable"] : Loc.Instance["editor.mode.toReadOnly"]);
                ui.ForgeIconButton(
                    ForgeIcons.Save,
                    Loc.Instance["files.save"],
                    cb.OnSave,
                    size: ForgeIconButtonSize.Large,
                    isAccent: isDirty,
                    disabled: isReadOnly,
                    tooltip: Loc.Instance["editor.save.tooltip"]);
                if (showReviewTools)
                {
                    ui.ForgeIconButton(
                        ForgeIcons.CommentAdd,
                        Loc.Instance["editor.review.comment"],
                        cb.OnToggleReviewCommentBox,
                        size: ForgeIconButtonSize.Large,
                        isActive: reviewComposer.IsOpen,
                        tooltip: Loc.Instance["editor.review.commentFileTooltip"]);
                    if (draftCount > 0)
                    {
                        var sendAllLabel = ForgeReviewText.SendFileLabel(draftCount);
                        ui.ForgeIconButton(
                            ForgeIcons.Send,
                            sendAllLabel,
                            cb.OnReviewSendFile,
                            size: ForgeIconButtonSize.Large,
                            isAccent: true,
                            tooltip: sendAllLabel,
                            id: ForgeReviewUi.SendFileButtonId);
                    }
                }

                ui.ForgeIconButton(ForgeIcons.Copy, Loc.Instance["editor.copyAll"], cb.OnCopyAll, size: ForgeIconButtonSize.Large, tooltip: Loc.Instance["editor.copyAll"]);
                ui.ForgeIconButton(ForgeIcons.DesktopToolbox, Loc.Instance["project.openVscode"], cb.OnOpenExternal, size: ForgeIconButtonSize.Large, tooltip: Loc.Instance["editor.openExternalTooltip"]);
                using (ui.Row().ItemsCenter().KeepSize())
                {
                    ui.ForgeIconButton(ForgeIcons.Ellipsis, Loc.Instance["editor.menu.label"], cb.OnToggleContextMenu, size: ForgeIconButtonSize.Large, tooltip: Loc.Instance["editor.menu.moreTooltip"]);

                    if (contextMenuMode == ForgeCodeEditorMenuMode.Toolbar)
                    {
                        using (ui.ForgeFlyout(cb.OnDismissContextMenu, placement: PopupPlacement.BelowEnd, minWidth: 236f, maxWidth: 400f, id: "code_editor_toolbar_menu", role: Role.Menu))
                        {
                            RenderCodeEditorMenuItems(
                                ui,
                                wordWrap,
                                isReadOnly,
                                isDirty,
                                isMarkdownFile,
                                isMarkdownPreview,
                                showLineNumbers,
                                foldingEnabled,
                                inlayHintsEnabled,
                                display,
                                openContextSubmenu,
                                contextSubmenuPointers,
                                keymap,
                                showReviewTools,
                                editor.HasSelection,
                                in cb);
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(lspState.BannerLine))
            {
                using (ui.Row(id: "file-lsp-banner")
                    .FillWidth()
                    .Pad(new Edges(12f, 6f, 12f, 6f))
                    .Gap(8f)
                    .Fill(p.SurfaceHover)
                    .ItemsCenter())
                {
                    ui.Text(lspState.BannerLine)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextPrimary)
                        .Wrap()
                        .Grow()
                        .MinWidth(0f);
                    ui.ForgeButton(
                        Loc.Instance["files.lsp.banner.dismiss"],
                        cb.OnLspDismissBanner,
                        tier: ForgeButtonTier.Flat,
                        size: ForgeButtonSize.Compact);
                }
            }

            if (!string.IsNullOrEmpty(lspState.ServerLine) || !string.IsNullOrEmpty(lspState.NoticeLine))
            {
                var lspNotice = !string.IsNullOrEmpty(lspState.NoticeLine) ? lspState.NoticeLine : lspState.ServerLine;
                ui.Text(lspNotice!)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Wrap()
                    .Pad(new Edges(12f, 4f, 12f, 4f))
                    .FillWidth();
            }

            if (isMarkdownFile && isMarkdownPreview && markdownDoc is not null)
            {
                using (ui.Column(id: CodeMarkdownPreviewId)
                    .Grow()
                    .MinWidth(0f)
                    .MinHeight(0f)
                    .Fill(p.CardBg)
                    .Pad(new Edges(20f, 14f, 20f, 20f))
                    .ScrollY()
                    .Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true)
                    .Selectable(true)
                    .OnContextMenuCommand(ForgeTextContextMenu.SelectableCommand(CodeMarkdownPreviewId)))
                {
                    var richStyle = ForgeTranscript.GetRichTextStyle(p);
                    var previewScope = -1000 - (Math.Abs(StringComparer.Ordinal.GetHashCode(tabId)) % 10000);
                    ForgeTranscript.RenderMarkdownDocument(ui, p, markdownDoc, richStyle, default, rowIndex: previewScope);
                }
            }
            else
            {
                var bodyId = showReviewTools ? "code_editor_body" : "code_editor_body_center";
                using (ui.Column(id: bodyId).Grow().MinWidth(0f).MinHeight(0f))
                {
                    RenderCodeEditorSurface(
                        ui,
                        p,
                        filePath,
                        editor,
                        syntaxRuns,
                        wordWrap,
                        isReadOnly,
                        showLineNumbers,
                        foldingEnabled,
                        inlayHintsEnabled,
                        inlayHints,
                        diagnosticMarks,
                        showReviewTools,
                        reviewComments,
                        lostReviewComments,
                        reviewComposer,
                        lspCompletionOpen,
                        hasCodeActions,
                        linePointerState,
                        inlayPointerState,
                        editorControl,
                        metrics,
                        editorViewportWidth,
                        editorViewportHeight,
                        display,
                        keymap,
                        in cb);

                    if ((findOpen || replaceOpen) && !isMarkdownPreview)
                    {
                        RenderCodeEditorFindPanel(
                            ui,
                            p,
                            findEditor,
                            findMatches,
                            findTruncated,
                            currentMatchIndex,
                            replaceEditor,
                            replaceOpen,
                            isReadOnly,
                            editorViewportWidth,
                            cb);
                    }
                }
            }

            using (ui.Row(id: "editor_status_line", role: Role.Button, label: Loc.Instance["inspector.editorProblems.open"])
                .FillWidth()
                .Height(24f)
                .Pad(new Edges(10f, 0f, 10f, 0f))
                .Gap(10f)
                .Fill(p.PanelBand)
                .BorderTop(1f, p.Border)
                .HoverFill(p.SurfaceHover)
                .Cursor(PointerCursor.Pointer)
                .ItemsCenter()
                .KeepsFocus()
                .OnClick(cb.OnLspDiagnostics)
                .Tooltip(Loc.Instance["inspector.editorProblems.open"]))
            {
                using (ui.Row().Gap(8f).ItemsCenter())
                {
                    RenderCodeEditorStatusCount(ui, p, lspState.Errors, "editor_status_errors_row", "editor_status_errors", p.StatusError, Loc.Instance["problems.filter.errors"], cb.OnLspDiagnosticsFilter(1));
                    RenderCodeEditorStatusCount(ui, p, lspState.Warnings, "editor_status_warnings_row", "editor_status_warnings", p.StatusWarning, Loc.Instance["problems.filter.warnings"], cb.OnLspDiagnosticsFilter(2));
                    RenderCodeEditorStatusCount(ui, p, lspState.Information, "editor_status_information_row", "editor_status_information", p.StatusInfo, Loc.Instance["problems.filter.information"], cb.OnLspDiagnosticsFilter(3));
                    RenderCodeEditorStatusCount(ui, p, lspState.Hints, "editor_status_hints_row", "editor_status_hints", p.TextMuted, Loc.Instance["problems.filter.hints"], cb.OnLspDiagnosticsFilter(4));
                }

                ui.Spacer();
                ui.Text(ForgeSyntaxHighlighter.GetLanguageLabel(language)).Font(ForgeFonts.Code).FontSize(10f).TextColor(p.TextSecondary);
                ui.Text(wordWrap ? Loc.Instance["changes.review.wrap"] : Loc.Instance["editor.status.singleLine"]).FontSize(10f).TextColor(p.TextMuted);
                ui.Text(isReadOnly ? Loc.Instance["extensions.sideEffect.readOnly"] : Loc.Instance["editor.status.editable"]).FontSize(10f).TextColor(isReadOnly ? p.TextMuted : p.StatusSuccess);
            }

            if (contextMenuMode == ForgeCodeEditorMenuMode.Context)
            {
                using (ui.ForgeContextMenu(cb.OnDismissContextMenu, minWidth: 236f, maxWidth: 400f, id: "code_editor_context_menu"))
                {
                    RenderCodeEditorMenuItems(
                        ui,
                        wordWrap,
                        isReadOnly,
                        isDirty,
                        isMarkdownFile,
                        isMarkdownPreview,
                        showLineNumbers,
                        foldingEnabled,
                        inlayHintsEnabled,
                        display,
                        openContextSubmenu,
                        contextSubmenuPointers,
                        keymap,
                        showReviewTools,
                        editor.HasSelection,
                        in cb);
                }
            }
        }
    }

    private static void RenderCodeEditorFindPanel<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        TextEditor findEditor,
        IReadOnlyList<TextMatch> findMatches,
        bool findTruncated,
        int currentMatchIndex,
        TextEditor replaceEditor,
        bool replaceOpen,
        bool isReadOnly,
        float editorViewportWidth,
        in ForgeCodeEditorCallbacks<TMessage> cb) where TMessage : struct
    {
        var canReplace = !isReadOnly && findMatches.Count > 0;
        var panelWidth = editorViewportWidth > 0f
            ? MathF.Min(320f, MathF.Max(200f, editorViewportWidth - 16f))
            : 320f;
        using (ui.Column(id: "code_editor_find_panel")
            .Pin(Align.End, Align.Start, -8f, 8f)
            .Width(panelWidth)
            .Pad(new Edges(8f, 8f, 8f, 8f))
            .Gap(6f)
            .Fill(p.CardBg)
            .Border(1f, p.BorderStrong)
            .Radius(ForgeMetrics.RadiusOverlay)
            .Shadow(p.ShadowPopover)
            .OnKey(Keys.Escape, cb.OnEditorEscape))
        {
            using (ui.Row().FillWidth().Height(24f).Gap(ForgeMetrics.IconButtonGapSmall).ItemsCenter())
            {
                using (ui.Row()
                    .Grow()
                    .MinWidth(0f)
                    .Height(24f)
                    .PadX(6f)
                    .Gap(4f)
                    .Radius(ForgeMetrics.RadiusControl)
                    .Fill(p.SurfaceInput)
                    .Border(1f, p.Border)
                    .ItemsCenter())
                {
                    ui.Icon(ForgeIcons.Search).Size(11f).TextColor(p.TextMuted).Decorative();
                    RenderedTextInputs.Editor<TMessage>("code_editor_find", findEditor, onChange: cb.OnFindChanged);
                    ui.TextField(findEditor, Loc.Instance["editor.find.inFile"], id: "code_editor_find", label: Loc.Instance["editor.find.inFile"])
                        .OnChange(cb.OnFindChanged)
                        .OnKey(Keys.Enter, cb.OnNextMatch)
                        .OnKey(Keys.Enter, KeyModifiers.Shift, cb.OnPrevMatch)
                        .OnKey(Keys.Escape, cb.OnEditorEscape)
                        .Grow()
                        .MinWidth(0f)
                        .Height(20f)
                        .Pad(0f)
                        .Fill(ColorF.Transparent)
                        .Border(0f, ColorF.Transparent)
                        .FontSize(10f)
                        .OnContextMenuCommand(ForgeTextContextMenu.EditableCommand(
                            findEditor,
                            "code_editor_find",
                            editable: true,
                            onChange: ForgeTextContextMenu.AsCommand<TMessage>(cb.OnFindChanged)));
                }

                if (findMatches.Count > 0)
                {
                    Span<char> matchBuf = stackalloc char[24];
                    var mLen = FormatRatio(currentMatchIndex + 1, findMatches.Count, matchBuf, findTruncated);
                    if (mLen > 0)
                    {
                        var matchLabel = ui.Text(matchBuf[..mLen])
                            .Font(ForgeFonts.Code)
                            .FontSize(10f)
                            .TextColor(p.TextMuted)
                            .KeepSize();
                        if (findTruncated)
                        {
                            matchLabel.Tooltip(Loc.Instance["editor.find.truncated"]);
                        }
                    }

                    ui.ForgeIconButton(ForgeIcons.ChevronUp, Loc.Instance["editor.find.prev"], cb.OnPrevMatch, size: ForgeIconButtonSize.Small, keepsFocus: true);
                    ui.ForgeIconButton(ForgeIcons.ChevronDown, Loc.Instance["editor.find.next"], cb.OnNextMatch, size: ForgeIconButtonSize.Small, keepsFocus: true);
                }
                else if (findEditor.Text.Length > 0)
                {
                    ui.Text(Loc.Instance["terminal.search.noMatches"])
                        .Font(ForgeFonts.Code)
                        .FontSize(10f)
                        .TextColor(p.TextMuted)
                        .KeepSize();
                }

                ui.ForgeIconButton(
                    ForgeIcons.Close,
                    Loc.Instance["editor.find.close"],
                    cb.OnCloseReplace,
                    size: ForgeIconButtonSize.Small,
                    tooltip: Loc.Instance["editor.find.close"],
                    id: "code_editor_replace_close",
                    keepsFocus: true);
            }

            if (replaceOpen)
            {
                using (ui.Row().FillWidth().Height(24f).Gap(ForgeMetrics.IconButtonGapSmall).ItemsCenter())
                {
                    using (ui.Row()
                        .Grow()
                        .MinWidth(0f)
                        .Height(24f)
                        .PadX(6f)
                        .Gap(4f)
                        .Radius(ForgeMetrics.RadiusControl)
                        .Fill(p.SurfaceInput)
                        .Border(1f, p.Border)
                        .Disabled(isReadOnly)
                        .ItemsCenter())
                    {
                        ui.Icon(ForgeIcons.Replace).Size(11f).TextColor(p.TextMuted).Decorative();
                        RenderedTextInputs.Editor<TMessage>("code_editor_replace", replaceEditor, editable: !isReadOnly, onChange: cb.OnReplaceChanged);
                        ui.TextField(replaceEditor, Loc.Instance["editor.find.replace"], id: "code_editor_replace", label: Loc.Instance["editor.find.replace"])
                            .OnChange(cb.OnReplaceChanged)
                            .OnKey(Keys.Enter, cb.OnReplaceCurrent)
                            .OnKey(Keys.Escape, cb.OnEditorEscape)
                            .Grow()
                            .MinWidth(0f)
                            .Height(20f)
                            .Pad(0f)
                            .Fill(ColorF.Transparent)
                            .Border(0f, ColorF.Transparent)
                            .FontSize(10f)
                            .OnContextMenuCommand(ForgeTextContextMenu.EditableCommand(
                                replaceEditor,
                                "code_editor_replace",
                                editable: !isReadOnly,
                                onChange: ForgeTextContextMenu.AsCommand<TMessage>(cb.OnReplaceChanged)));
                    }

                    ui.ForgeIconButton(
                        ForgeIcons.Replace,
                        Loc.Instance["editor.find.replace"],
                        cb.OnReplaceCurrent,
                        size: ForgeIconButtonSize.Small,
                        disabled: !canReplace,
                        tooltip: Loc.Instance["editor.find.replace"],
                        id: "code_editor_replace_current",
                        keepsFocus: true);
                    ui.ForgeIconButton(
                        ForgeIcons.ReplaceAll,
                        Loc.Instance["editor.find.replaceAll"],
                        cb.OnReplaceAll,
                        size: ForgeIconButtonSize.Small,
                        disabled: !canReplace,
                        tooltip: Loc.Instance["editor.find.replaceAll"],
                        id: "code_editor_replace_all",
                        keepsFocus: true);
                }
            }
        }
    }

    private static void RenderCodeEditorStatusCount<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        int count,
        ElementId rowId,
        ElementId id,
        ColorF dotColor,
        string tooltip,
        TMessage onClick) where TMessage : struct
    {
        using (ui.Row(id: rowId, role: Role.Button, label: tooltip)
            .Height(20f)
            .PadX(3f)
            .Gap(4f)
            .Radius(ForgeMetrics.RadiusSm)
            .HoverFill(p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .ItemsCenter()
            .KeepsFocus()
            .OnClick(onClick)
            .Tooltip(tooltip))
        {
            ui.Box().Size(7f).Radius(3.5f).Fill(dotColor);
            ui.Text(CultureInfo.InvariantCulture, $"{count}", id: id)
                .FontSize(10f)
                .TextColor(p.TextSecondary);
        }
    }

    private static void RenderCodeEditorMenuItems<TMessage>(
        Ui<TMessage> ui,
        bool wordWrap,
        bool isReadOnly,
        bool isDirty,
        bool isMarkdownFile,
        bool isMarkdownPreview,
        bool showLineNumbers,
        bool foldingEnabled,
        bool inlayHintsEnabled,
        ForgeCodeEditorDisplayOptions display,
        int openContextSubmenu,
        PointerState[] contextSubmenuPointers,
        ForgeKeymap keymap,
        bool showReviewTools,
        bool hasSelection,
        in ForgeCodeEditorCallbacks<TMessage> cb) where TMessage : struct
    {
        // Frequently used editing actions first.
        ui.ForgeMenuRow(Loc.Instance["editor.menu.undo"], cb.OnUndo, shortcut: keymap.Format("editor.undo"), disabled: isReadOnly);
        ui.ForgeMenuRow(Loc.Instance["editor.menu.redo"], cb.OnRedo, shortcut: keymap.Format("editor.redo"), disabled: isReadOnly);
        ui.ForgeMenuDivider();
        ui.ForgeMenuRow(Loc.Instance["editor.menu.cut"], cb.OnCut, shortcut: keymap.Format("editor.cut"), disabled: isReadOnly || !hasSelection);
        ui.ForgeMenuRow(Loc.Instance["editor.menu.copy"], cb.OnCopy, shortcut: keymap.Format("editor.copy"));
        ui.ForgeMenuRow(Loc.Instance["editor.menu.paste"], cb.OnPaste, shortcut: keymap.Format("editor.paste"), disabled: isReadOnly);
        ui.ForgeMenuRow(Loc.Instance["editor.menu.selectAll"], cb.OnSelectAll, shortcut: keymap.Format("editor.selectAll"));
        ui.ForgeMenuDivider();
        ui.ForgeMenuRow(Loc.Instance["editor.menu.find"], cb.OnFind, icon: ForgeIcons.Search, shortcut: keymap.Format("editor.find"));
        ui.ForgeMenuRow(Loc.Instance["editor.menu.replace"], cb.OnReplace, icon: ForgeIcons.Replace, shortcut: keymap.Format("editor.replace"), disabled: isReadOnly);
        ui.ForgeMenuDivider();
        ui.ForgeMenuRow(Loc.Instance["keymap.action.view.saveDocument"], cb.OnSave, icon: ForgeIcons.Save, shortcut: keymap.Format("view.saveDocument"), disabled: isReadOnly || !isDirty);
        ui.ForgeMenuDivider();

        using (ui.ForgeMenuSubmenuRow(Loc.Instance["editor.menu.code"], openContextSubmenu == 1, cb.OnContextSubmenu(1), icon: ForgeIcons.Sparkle, id: "editor-menu-code", hoverState: contextSubmenuPointers[1], hoverMessage: cb.OnContextSubmenuHover(1)))
        {
            if (openContextSubmenu == 1)
            {
                using (ui.ForgeFlyout(cb.OnDismissContextSubmenu, placement: PopupPlacement.End, minWidth: 220f, maxWidth: 360f, id: "editor_submenu_code", role: Role.Menu))
                {
                    ui.ForgeMenuRow(Loc.Instance["keymap.action.editor.definition"], cb.OnLspDefinition, icon: ForgeIcons.Pin, shortcut: keymap.Format("editor.definition"));
                    ui.ForgeMenuRow(Loc.Instance["keymap.action.editor.implementation"], cb.OnLspImplementation, icon: ForgeIcons.Code, shortcut: keymap.Format("editor.implementation"));
                    ui.ForgeMenuRow(Loc.Instance["keymap.action.view.lspReferences"], cb.OnLspReferences, icon: ForgeIcons.Search, shortcut: keymap.Format("view.lspReferences"));
                    ui.ForgeMenuRow(Loc.Instance["keymap.action.editor.rename"], cb.OnLspRename, icon: ForgeIcons.Edit, shortcut: keymap.Format("editor.rename"), disabled: isReadOnly);
                    ui.ForgeMenuDivider();
                    ui.ForgeMenuRow(Loc.Instance["keymap.action.editor.codeAction"], cb.OnLspCodeActions, icon: ForgeIcons.Lightbulb, shortcut: keymap.Format("editor.codeAction"), disabled: isReadOnly);
                    ui.ForgeMenuRow(Loc.Instance["keymap.action.editor.signatureHelp"], cb.OnLspSignatureHelp, icon: ForgeIcons.Document, shortcut: keymap.Format("editor.signatureHelp"));
                    ui.ForgeMenuRow(Loc.Instance["keymap.action.view.lspCompletion"], cb.OnLspCompletion, icon: ForgeIcons.Code, shortcut: keymap.Format("view.lspCompletion"), disabled: isReadOnly);
                    ui.ForgeMenuRow(Loc.Instance["keymap.action.view.lspWorkspaceSymbol"], cb.OnLspWorkspaceSymbol, icon: ForgeIcons.SearchRegular, shortcut: keymap.Format("view.lspWorkspaceSymbol"));
                    ui.ForgeMenuDivider();
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.format"], cb.OnLspFormat, icon: ForgeIcons.Text, shortcut: keymap.Format("editor.format"), disabled: isReadOnly);
                }
            }
        }

        using (ui.ForgeMenuSubmenuRow(Loc.Instance["editor.menu.folding"], openContextSubmenu == 2, cb.OnContextSubmenu(2), icon: ForgeIcons.ChevronDown, id: "editor-menu-folding", hoverState: contextSubmenuPointers[2], hoverMessage: cb.OnContextSubmenuHover(2)))
        {
            if (openContextSubmenu == 2)
            {
                using (ui.ForgeFlyout(cb.OnDismissContextSubmenu, placement: PopupPlacement.End, minWidth: 220f, maxWidth: 360f, id: "editor_submenu_folding", role: Role.Menu))
                {
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.toggleFold"], cb.OnToggleFold, icon: ForgeIcons.ChevronDown, shortcut: keymap.Format("editor.toggleFold"), disabled: !foldingEnabled);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.foldAll"], cb.OnFoldAll, icon: ForgeIcons.ChevronDown, shortcut: keymap.Format("editor.foldAll"), disabled: !foldingEnabled);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.unfoldAll"], cb.OnUnfoldAll, icon: ForgeIcons.ChevronRight, shortcut: keymap.Format("editor.unfoldAll"), disabled: !foldingEnabled);
                }
            }
        }

        using (ui.ForgeMenuSubmenuRow(Loc.Instance["editor.menu.commands"], openContextSubmenu == 3, cb.OnContextSubmenu(3), icon: ForgeIcons.Edit, id: "editor-menu-transform", hoverState: contextSubmenuPointers[3], hoverMessage: cb.OnContextSubmenuHover(3)))
        {
            if (openContextSubmenu == 3)
            {
                using (ui.ForgeFlyout(cb.OnDismissContextSubmenu, placement: PopupPlacement.End, minWidth: 220f, maxWidth: 360f, id: "editor_submenu_transform", role: Role.Menu))
                {
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.upper"], cb.OnTransformUpper, disabled: isReadOnly || !hasSelection);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.lower"], cb.OnTransformLower, disabled: isReadOnly || !hasSelection);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.titleCase"], cb.OnTransformTitle, disabled: isReadOnly || !hasSelection);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.invertCase"], cb.OnTransformInvertCase, disabled: isReadOnly || !hasSelection);
                    ui.ForgeMenuDivider();
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.tabsToSpaces"], cb.OnLeadingTabsToSpaces, disabled: isReadOnly);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.spacesToTabs"], cb.OnLeadingSpacesToTabs, disabled: isReadOnly);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.indent"], cb.OnIndentSelection, disabled: isReadOnly);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.deleteLine"], cb.OnDeleteLine, disabled: isReadOnly);
                }
            }
        }

        using (ui.ForgeMenuSubmenuRow(Loc.Instance["editor.menu.display"], openContextSubmenu == 0, cb.OnContextSubmenu(0), icon: ForgeIcons.Code, id: "editor-menu-display", hoverState: contextSubmenuPointers[0], hoverMessage: cb.OnContextSubmenuHover(0)))
        {
            if (openContextSubmenu == 0)
            {
                using (ui.ForgeFlyout(cb.OnDismissContextSubmenu, placement: PopupPlacement.End, minWidth: 220f, maxWidth: 360f, id: "editor_submenu_display", role: Role.Menu))
                {
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.lineNumbers"], cb.OnToggleLineNumbers, icon: ForgeIcons.Code, isSelected: showLineNumbers);
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.wordWrap"], cb.OnToggleWrap, icon: ForgeIcons.Document, isSelected: wordWrap);
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.spaces"], cb.OnToggleEditorDisplay(0), icon: ForgeIcons.Document, isSelected: display.ShowSpaces);
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.tabs"], cb.OnToggleEditorDisplay(1), icon: ForgeIcons.Document, isSelected: display.ShowTabs);
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.endOfLine"], cb.OnToggleEditorDisplay(2), icon: ForgeIcons.Document, isSelected: display.ShowEndOfLine);
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.controlCharacters"], cb.OnToggleEditorDisplay(3), icon: ForgeIcons.Document, isSelected: display.ShowControlCharacters);
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.currentLine"], cb.OnToggleEditorDisplay(4), icon: ForgeIcons.Document, isSelected: display.HighlightCurrentLine);
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.scrollBelow"], cb.OnToggleEditorDisplay(5), icon: ForgeIcons.Document, isSelected: display.ScrollBelowDocument);
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.hyperlinks"], cb.OnToggleEditorDisplay(6), icon: ForgeIcons.Document, isSelected: display.Hyperlinks);
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.folding"], cb.OnToggleAutoFolding, icon: ForgeIcons.ChevronDown, isSelected: foldingEnabled);
                    ui.ForgeMenuRow(Loc.Instance["editor.settings.inlayHints"], cb.OnToggleInlayHints, icon: ForgeIcons.Info, shortcut: keymap.Format("editor.toggleInlayHints"), isSelected: inlayHintsEnabled);
                    ui.ForgeMenuRow(isReadOnly ? Loc.Instance["editor.menu.toEditable"] : Loc.Instance["editor.menu.toReadOnly"], cb.OnToggleReadOnly, icon: ForgeIcons.ShieldCheck, isSelected: isReadOnly);
                    if (isMarkdownFile)
                    {
                        ui.ForgeMenuRow(isMarkdownPreview ? Loc.Instance["editor.menu.viewMarkdownSource"] : Loc.Instance["editor.menu.openMarkdownPreview"], cb.OnToggleMarkdownPreview, icon: ForgeIcons.Document);
                    }
                }
            }
        }

        if (showReviewTools)
        {
            ui.ForgeMenuDivider();
            ui.ForgeMenuRow(Loc.Instance["editor.menu.addReviewComment"], cb.OnToggleReviewCommentBox, icon: ForgeIcons.CommentAdd);
        }

        ui.ForgeMenuDivider();
        ui.ForgeMenuRow(Loc.Instance["editor.copyAll"], cb.OnCopyAll, icon: ForgeIcons.Copy);
        ui.ForgeMenuRow(Loc.Instance["files.copyRelativePath"], cb.OnCopyRelativePath, icon: ForgeIcons.Copy);
        ui.ForgeMenuDivider();
        ui.ForgeMenuRow(Loc.Instance["editor.menu.revealExplorer"], cb.OnRevealInExplorer, icon: ForgeIcons.Folder);
        ui.ForgeMenuRow(Loc.Instance["project.openVscode"], cb.OnOpenExternal, icon: ForgeIcons.DesktopToolbox);
    }

    private static int ReviewCommentTargetLine(ReviewComment comment, int maxLine) =>
        Math.Clamp(Math.Max(1, comment.NewLineStart), 1, maxLine);

    private static void RenderCodeReviewCard<TMessage>(
        Ui<TMessage> ui,
        ReviewComment comment,
        long activeId,
        bool isLost,
        ForgeReviewInlineControl<TMessage>? inlineControl,
        in ForgeReviewCardActions<TMessage> actions) where TMessage : struct
    {
        using (ui.Column(id: (comment.Id * 16) + 30000).FillWidth().Pad(new Edges(18f, 2f, 8f, 4f)))
        {
            ui.RenderForgeReviewCard(comment, activeId, in actions, lost: isLost, inlineControl: inlineControl);
        }
    }

}
