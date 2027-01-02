using System.Numerics;
using CushtyUI;
using CushtyUI.Platform;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private static int ChangesDocSignedLineIndex(int lineIndex, ReviewCommentSide side) =>
        side == ReviewCommentSide.Base ? -lineIndex - 1 : lineIndex;

    private static void ClearChangesDocTextSelection(ChangesDocumentState state, bool clearReviewSelection)
    {
        state.TextSelectionActive = false;
        state.TextSelectionFileIndex = -1;
        state.TextSelectionSide = ReviewCommentSide.Worktree;
        state.TextSelectionAnchorLineIndex = -1;
        state.TextSelectionAnchorChar = 0;
        state.TextSelectionStartLineIndex = -1;
        state.TextSelectionStartChar = 0;
        state.TextSelectionEndLineIndex = -1;
        state.TextSelectionEndChar = 0;
        if (clearReviewSelection)
        {
            state.ReviewSelectionStart = 0;
            state.ReviewSelectionEnd = 0;
            state.ReviewSelectionAnchorLine = 0;
        }
    }

    private static void SetChangesDocTextSelection(
        ChangesDocumentState state,
        int lineA,
        int charA,
        int lineB,
        int charB)
    {
        if (state.TextSelectionFileIndex < 0 || state.TextSelectionFileIndex >= state.Files.Count)
        {
            return;
        }

        var lines = state.Files[state.TextSelectionFileIndex].Document.Lines;
        if ((uint)lineA >= (uint)lines.Count || (uint)lineB >= (uint)lines.Count)
        {
            return;
        }

        charA = Math.Clamp(charA, 0, lines[lineA].RawCode.Length);
        charB = Math.Clamp(charB, 0, lines[lineB].RawCode.Length);
        if (lineA > lineB || (lineA == lineB && charA > charB))
        {
            (lineA, lineB) = (lineB, lineA);
            (charA, charB) = (charB, charA);
        }

        state.TextSelectionStartLineIndex = lineA;
        state.TextSelectionStartChar = charA;
        state.TextSelectionEndLineIndex = lineB;
        state.TextSelectionEndChar = charB;
        state.TextSelectionActive = lineA != lineB || charA != charB;
        SyncChangesDocReviewSelectionFromText(state);
    }

    private static void SyncChangesDocReviewSelectionFromText(ChangesDocumentState state)
    {
        if (!state.TextSelectionActive
            || state.TextSelectionFileIndex < 0
            || state.TextSelectionFileIndex >= state.Files.Count)
        {
            state.ReviewSelectionStart = 0;
            state.ReviewSelectionEnd = 0;
            state.ReviewSelectionAnchorLine = 0;
            return;
        }

        var file = state.Files[state.TextSelectionFileIndex];
        var lines = file.Document.Lines;
        var first = Math.Clamp(state.TextSelectionStartLineIndex, 0, Math.Max(0, lines.Count - 1));
        var last = Math.Clamp(state.TextSelectionEndLineIndex, first, Math.Max(0, lines.Count - 1));
        var side = state.IsSplit ? state.TextSelectionSide : ReviewCommentSide.Worktree;
        if (!state.IsSplit)
        {
            side = ReviewCommentSide.Base;
            for (var i = first; i <= last; i++)
            {
                if (lines[i].Kind != ForgeDiffLineKind.HunkHeader && lines[i].NewLineNo > 0)
                {
                    side = ReviewCommentSide.Worktree;
                    break;
                }
            }
        }

        var minLine = 0;
        var maxLine = 0;
        for (var i = first; i <= last; i++)
        {
            var line = lines[i];
            if (line.Kind == ForgeDiffLineKind.HunkHeader)
            {
                continue;
            }

            var lineNo = side == ReviewCommentSide.Base ? line.OldLineNo : line.NewLineNo;
            if (lineNo <= 0)
            {
                continue;
            }

            if (minLine == 0 || lineNo < minLine)
            {
                minLine = lineNo;
            }

            if (lineNo > maxLine)
            {
                maxLine = lineNo;
            }
        }

        state.ReviewSelectionSide = side;
        state.ReviewSelectionStart = minLine;
        state.ReviewSelectionEnd = maxLine;
        state.ReviewSelectionAnchorLine = minLine;
    }

    [Command]
    private void ChangesDocLineDrag(int fileIndex, int signedLineIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        state.SelectedFileIndex = fileIndex;
        var drag = _changesDocLineDrag;
        var pressedSide = signedLineIndex < 0 ? ReviewCommentSide.Base : ReviewCommentSide.Worktree;
        var pressedLineIndex = pressedSide == ReviewCommentSide.Base ? -signedLineIndex - 1 : signedLineIndex;
        if (drag.Phase == DragPhase.Down)
        {
            if (state.ReviewComposer is { IsOpen: true, IsBusy: false } composer)
            {
                composer.Close();
            }

            var canExtend = drag.Modifiers.HasFlag(KeyModifiers.Shift)
                && state.TextSelectionActive
                && state.TextSelectionFileIndex == fileIndex
                && state.TextSelectionAnchorLineIndex >= 0
                && (!state.IsSplit || state.TextSelectionSide == pressedSide);
            state.TextSelectionFileIndex = fileIndex;
            state.TextSelectionSide = pressedSide;
            if (!TryHitChangesDocLine(
                    state,
                    fileIndex,
                    state.IsSplit ? pressedSide : null,
                    drag.StartWindowPoint,
                    out var hitLine,
                    out var hitChar))
            {
                if (pressedLineIndex < 0 || pressedLineIndex >= state.Files[fileIndex].Document.Lines.Count)
                {
                    return;
                }

                hitLine = pressedLineIndex;
                hitChar = 0;
            }

            var raw = state.Files[fileIndex].Document.Lines[hitLine].RawCode;
            if (drag.Clicks >= 3)
            {
                state.TextSelectionAnchorLineIndex = hitLine;
                state.TextSelectionAnchorChar = 0;
                SetChangesDocTextSelection(state, hitLine, 0, hitLine, raw.Length);
            }
            else if (drag.Clicks == 2)
            {
                var (start, end) = ChangesDocWordAt(raw, hitChar);
                state.TextSelectionAnchorLineIndex = hitLine;
                state.TextSelectionAnchorChar = start;
                SetChangesDocTextSelection(state, hitLine, start, hitLine, end);
            }
            else if (canExtend)
            {
                SetChangesDocTextSelection(
                    state,
                    state.TextSelectionAnchorLineIndex,
                    state.TextSelectionAnchorChar,
                    hitLine,
                    hitChar);
            }
            else
            {
                ClearChangesDocTextSelection(state, clearReviewSelection: true);
                state.TextSelectionFileIndex = fileIndex;
                state.TextSelectionSide = pressedSide;
                state.TextSelectionAnchorLineIndex = hitLine;
                state.TextSelectionAnchorChar = hitChar;
                state.TextSelectionStartLineIndex = hitLine;
                state.TextSelectionStartChar = hitChar;
                state.TextSelectionEndLineIndex = hitLine;
                state.TextSelectionEndChar = hitChar;
            }

            return;
        }

        if (state.TextSelectionFileIndex != fileIndex || state.TextSelectionAnchorLineIndex < 0)
        {
            return;
        }

        if (TryHitChangesDocLine(
                state,
                fileIndex,
                state.IsSplit ? state.TextSelectionSide : null,
                drag.WindowPoint,
                out var lineIndex,
                out var charIndex)
            && drag.Clicks <= 1)
        {
            SetChangesDocTextSelection(
                state,
                state.TextSelectionAnchorLineIndex,
                state.TextSelectionAnchorChar,
                lineIndex,
                charIndex);
        }

        if (drag.Phase == DragPhase.Up)
        {
            if (drag.Clicks <= 1 && !state.TextSelectionActive)
            {
                ClearChangesDocTextSelection(state, clearReviewSelection: true);
            }
        }
    }

    [Command]
    private void ChangesDocOpenLineReviewComment(int fileIndex, int signedLine)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count || signedLine == 0)
        {
            return;
        }

        if (state.ReviewComposer is { IsOpen: true, IsBusy: true })
        {
            return;
        }

        var side = signedLine < 0 ? ReviewCommentSide.Base : ReviewCommentSide.Worktree;
        var lineNo = Math.Abs(signedLine);
        ClearChangesDocTextSelection(state, clearReviewSelection: true);
        SelectChangesDocLine(state, fileIndex, lineNo, side);
        OpenNewReviewComposerFor(state.ReviewComposer, state.Files[fileIndex].Path, side, lineNo, lineNo);
    }

    [Command]
    private void OpenChangesDocContextMenu()
    {
        DismissAllContextMenus();
        _changesDocContextMenuOpen = true;
    }

    [Command]
    private void DismissChangesDocContextMenu() => _changesDocContextMenuOpen = false;

    [Command]
    private void CopyChangesDocMenuSelection()
    {
        _changesDocContextMenuOpen = false;
        ChangesDocCopyTextSelection();
    }

    [Command]
    private void SelectAllChangesDocMenu()
    {
        _changesDocContextMenuOpen = false;
        SelectAllChangesDocText();
    }

    [Command]
    private void ChangesDocCopyTextSelection()
    {
        var state = ActiveChangesDocumentState();
        if (state is null
            || !state.TextSelectionActive
            || state.TextSelectionFileIndex < 0
            || state.TextSelectionFileIndex >= state.Files.Count)
        {
            return;
        }

        var length = BuildChangesDocTextSelection(
            state.Files[state.TextSelectionFileIndex],
            state,
            ref _changesDocSelectionBuffer);
        if (length > 0)
        {
            SetClipboard(_changesDocSelectionBuffer.AsSpan(0, length));
        }
    }

    [Command]
    private void ClearChangesDocTextSelection()
    {
        if (ActiveChangesDocumentState() is { } state)
        {
            ClearChangesDocTextSelection(state, clearReviewSelection: true);
        }
    }

    [Command]
    private void SelectAllChangesDocText()
    {
        var state = ActiveChangesDocumentState();
        if (state is null || state.SelectedFileIndex < 0 || state.SelectedFileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[state.SelectedFileIndex];
        var lines = file.Document.Lines;
        var side = state.IsSplit
            ? state.TextSelectionFileIndex == state.SelectedFileIndex ? state.TextSelectionSide : ReviewCommentSide.Worktree
            : ReviewCommentSide.Worktree;
        var first = -1;
        var last = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Kind == ForgeDiffLineKind.HunkHeader)
            {
                continue;
            }

            if (state.IsSplit)
            {
                var lineNo = side == ReviewCommentSide.Base ? line.OldLineNo : line.NewLineNo;
                if (lineNo <= 0)
                {
                    continue;
                }
            }

            if (first < 0)
            {
                first = i;
            }

            last = i;
        }

        if (first < 0 || last < first)
        {
            return;
        }

        ClearChangesDocTextSelection(state, clearReviewSelection: true);
        state.TextSelectionFileIndex = state.SelectedFileIndex;
        state.TextSelectionSide = side;
        state.TextSelectionAnchorLineIndex = first;
        state.TextSelectionAnchorChar = 0;
        SetChangesDocTextSelection(state, first, 0, last, lines[last].RawCode.Length);
    }

    private bool TryHitChangesDocLine(
        ChangesDocumentState state,
        int fileIndex,
        ReviewCommentSide? restrictSide,
        Vector2 windowPoint,
        out int lineIndex,
        out int charIndex)
    {
        lineIndex = -1;
        charIndex = 0;
        var file = state.Files[fileIndex];
        var firstRow = Math.Max(0, _changesDocVisibleFirstRow);
        var lastRow = Math.Min(state.RowList.Count - 1, _changesDocVisibleEndRow);
        if (firstRow > lastRow)
        {
            return false;
        }

        var bestRow = -1;
        var bestSide = ReviewCommentSide.Worktree;
        var bestLineIndex = -1;
        var bestBounds = default(RectF);
        var bestDistance = float.PositiveInfinity;
        for (var rowIndex = firstRow; rowIndex <= lastRow; rowIndex++)
        {
            var row = state.RowList[rowIndex];
            if (row.FileIndex != fileIndex)
            {
                continue;
            }

            if (row.Kind == ChangesDocRowKind.Line)
            {
                if (row.LineIndex < 0 || row.LineIndex >= file.Document.Lines.Count)
                {
                    continue;
                }

                var bounds = BoundsOf((rowIndex * 8) + 15);
                if (bounds.Width <= 0f || bounds.Height <= 0f)
                {
                    continue;
                }

                var distance = ChangesDocVerticalDistance(windowPoint.Y, bounds);
                if (distance < bestDistance)
                {
                    bestRow = rowIndex;
                    bestSide = file.Document.Lines[row.LineIndex].Kind == ForgeDiffLineKind.Removed
                        ? ReviewCommentSide.Base
                        : ReviewCommentSide.Worktree;
                    bestLineIndex = row.LineIndex;
                    bestBounds = bounds;
                    bestDistance = distance;
                }
            }
            else if (row.Kind == ChangesDocRowKind.SplitLine && restrictSide is { } side)
            {
                var candidateLine = side == ReviewCommentSide.Base ? row.LineIndex : row.LineIndexRight;
                if (candidateLine < 0 || candidateLine >= file.Document.Lines.Count)
                {
                    continue;
                }

                var bounds = BoundsOf((rowIndex * 8) + (side == ReviewCommentSide.Base ? 11 : 12));
                if (bounds.Width <= 0f || bounds.Height <= 0f)
                {
                    continue;
                }

                var distance = ChangesDocVerticalDistance(windowPoint.Y, bounds);
                if (distance < bestDistance)
                {
                    bestRow = rowIndex;
                    bestSide = side;
                    bestLineIndex = candidateLine;
                    bestBounds = bounds;
                    bestDistance = distance;
                }
            }
        }

        if (bestRow < 0)
        {
            return false;
        }

        lineIndex = bestLineIndex;
        var raw = file.Document.Lines[bestLineIndex].RawCode;
        if (windowPoint.Y < bestBounds.Y - 0.5f)
        {
            charIndex = 0;
            return true;
        }

        if (windowPoint.Y > bestBounds.Bottom + 0.5f)
        {
            charIndex = raw.Length;
            return true;
        }

        var codeId = state.IsSplit
            ? (bestRow * 8) + (bestSide == ReviewCommentSide.Base ? 13 : 14)
            : 31000 + bestRow;
        var codeBounds = BoundsOf(codeId);
        var cellWidth = ForgeCodeDiffView.CodeCellWidth(ForgeMetrics.FontSizeCode);
        float localX;
        if (codeBounds.Width > 0f)
        {
            localX = windowPoint.X - codeBounds.X;
        }
        else
        {
            var codeStart = bestBounds.X + (state.IsSplit ? 6f + 34f + 6f : 6f + 36f + 6f + 36f + 6f + 12f + 6f);
            localX = windowPoint.X - codeStart;
        }

        charIndex = ChangesDocCharIndexAtX(raw, localX, cellWidth);
        return true;
    }

    private static float ChangesDocVerticalDistance(float y, RectF bounds)
    {
        if (y < bounds.Y)
        {
            return bounds.Y - y;
        }

        return y > bounds.Bottom ? y - bounds.Bottom : 0f;
    }

    private static int ChangesDocCharIndexAtX(string text, float localX, float cellWidth)
    {
        if (text.Length == 0 || localX <= 0f)
        {
            return 0;
        }

        var cell = cellWidth > 1f ? cellWidth : 8f;
        var target = (int)MathF.Floor((localX / cell) + 0.5f);
        if (target <= 0)
        {
            return 0;
        }

        var column = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var width = text[i] == '\t' ? 4 - (column % 4) : 1;
            if (column + width > target)
            {
                return i;
            }

            column += width;
        }

        return text.Length;
    }

    private static (int Start, int End) ChangesDocWordAt(string text, int index)
    {
        if (text.Length == 0)
        {
            return (0, 0);
        }

        index = Math.Clamp(index, 0, text.Length);
        if (index == text.Length)
        {
            index = text.Length - 1;
        }

        static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';
        if (!IsWord(text[index]))
        {
            return (index, Math.Min(text.Length, index + 1));
        }

        var start = index;
        while (start > 0 && IsWord(text[start - 1]))
        {
            start--;
        }

        var end = index + 1;
        while (end < text.Length && IsWord(text[end]))
        {
            end++;
        }

        return (start, end);
    }

    private static int BuildChangesDocTextSelection(
        ChangesDocFile file,
        ChangesDocumentState state,
        ref char[] buffer)
    {
        var lines = file.Document.Lines;
        if (!state.TextSelectionActive || lines.Count == 0)
        {
            return 0;
        }

        var first = Math.Clamp(state.TextSelectionStartLineIndex, 0, lines.Count - 1);
        var last = Math.Clamp(state.TextSelectionEndLineIndex, first, lines.Count - 1);
        var length = 0;
        var any = false;
        for (var i = first; i <= last; i++)
        {
            var line = lines[i];
            if (line.Kind == ForgeDiffLineKind.HunkHeader)
            {
                continue;
            }

            if (state.IsSplit)
            {
                var lineNo = state.TextSelectionSide == ReviewCommentSide.Base ? line.OldLineNo : line.NewLineNo;
                if (lineNo <= 0)
                {
                    continue;
                }
            }

            var text = line.RawCode;
            var from = i == first ? Math.Clamp(state.TextSelectionStartChar, 0, text.Length) : 0;
            var to = i == last ? Math.Clamp(state.TextSelectionEndChar, 0, text.Length) : text.Length;
            if (to < from)
            {
                to = from;
            }

            if (any)
            {
                AppendChangesDocSelectionChar(ref buffer, ref length, '\n');
            }

            for (var c = from; c < to; c++)
            {
                AppendChangesDocSelectionChar(ref buffer, ref length, text[c]);
            }

            any = true;
        }

        return length;
    }

    private static void AppendChangesDocSelectionChar(ref char[] buffer, ref int length, char value)
    {
        if (length == buffer.Length)
        {
            Array.Resize(ref buffer, buffer.Length * 2);
        }

        buffer[length++] = value;
    }

    private static bool TryGetChangesDocSelectionHighlight(
        ChangesDocumentState state,
        int fileIndex,
        int lineIndex,
        ReviewCommentSide side,
        int rawLength,
        out int startChar,
        out int endChar)
    {
        startChar = 0;
        endChar = 0;
        if (!state.TextSelectionActive
            || state.TextSelectionFileIndex != fileIndex
            || lineIndex < state.TextSelectionStartLineIndex
            || lineIndex > state.TextSelectionEndLineIndex
            || (state.IsSplit && state.TextSelectionSide != side))
        {
            return false;
        }

        startChar = lineIndex == state.TextSelectionStartLineIndex ? state.TextSelectionStartChar : 0;
        endChar = lineIndex == state.TextSelectionEndLineIndex ? state.TextSelectionEndChar : rawLength;
        startChar = Math.Clamp(startChar, 0, rawLength);
        endChar = Math.Clamp(endChar, 0, rawLength);
        return endChar > startChar;
    }

    private static void RenderChangesDocLineSelectionBox(
        Ui<Command> ui,
        ForgePalette p,
        ChangesDocumentState state,
        int fileIndex,
        int rowIndex,
        int lineIndex,
        ReviewCommentSide side,
        ForgeDiffLine line,
        float codeStartX,
        int slot)
    {
        if (!TryGetChangesDocSelectionHighlight(
                state,
                fileIndex,
                lineIndex,
                side,
                line.RawCode.Length,
                out var startChar,
                out var endChar))
        {
            return;
        }

        var raw = line.RawCode;
        var cellWidth = ForgeCodeDiffView.CodeCellWidth(ForgeMetrics.FontSizeCode);
        var startColumn = ForgeCodeDiffView.DisplayColumns(raw.AsSpan(), startChar);
        var endColumn = ForgeCodeDiffView.DisplayColumns(raw.AsSpan(), endChar);
        var left = codeStartX + (startColumn * cellWidth);
        var width = MathF.Max(cellWidth, (endColumn - startColumn) * cellWidth);
        var height = ForgeCodeDiffView.CodeLineHeight(ForgeMetrics.FontSizeCode);
        ui.Box(id: 0x7000_0000L + ((long)rowIndex * 16) + slot)
            .Absolute(left, 0f)
            .Width(width)
            .Height(height)
            .Radius(2f)
            .Fill(p.SelectionBackground)
            .HitTest(false)
            .Decorative();
    }

    private void RenderChangesDocLineHoverAdd(
        Ui<Command> ui,
        ForgePalette p,
        ChangesDocumentState state,
        int fileIndex,
        int rowIndex,
        int lineNumber,
        ReviewCommentSide side,
        float left,
        float top,
        int slot)
    {
        if (state.ReviewComposer.IsOpen || state.TextSelectionActive || lineNumber <= 0)
        {
            return;
        }

        var label = Loc.Instance[side == ReviewCommentSide.Base ? "review.editor.addBase" : "review.editor.add"];
        var signedLine = side == ReviewCommentSide.Base ? -lineNumber : lineNumber;
        using (ui.Row(
                id: 0x8200_0000L + ((long)rowIndex * 8) + slot,
                role: Role.Button,
                label: label)
            .Pin(Align.Start, Align.Start, left, top)
            .Size(24f)
            .Radius(4f)
            .Fill(p.CardBg)
            .Border(1f, p.BorderStrong)
            .HoverFill(p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .ShowOnHover()
            .ItemsCenter()
            .JustifyCenter()
            .OnClick(ChangesDocOpenLineReviewCommentCommand(fileIndex, signedLine))
            .Tooltip(label))
        {
            ui.Icon(ForgeIcons.CommentAdd).Size(12f).TextColor(p.TextPrimary).Decorative();
        }
    }

    private void RenderChangesDocSelectionAddIcon(Ui<Command> ui, ForgePalette p, ChangesDocumentState state)
    {
        if (!state.TextSelectionActive
            || state.ReviewComposer.IsOpen
            || state.ReviewSelectionStart <= 0
            || state.ReviewSelectionEnd < state.ReviewSelectionStart)
        {
            return;
        }

        var root = BoundsOf(ChangesDocRootId);
        var list = BoundsOf(ChangesDocListId);
        if (root.Width <= 0f || root.Height <= 0f || list.Width <= 0f || list.Height <= 0f)
        {
            return;
        }

        if (!TryGetChangesDocSelectionEndPoint(state, out var endPoint))
        {
            return;
        }

        var size = ForgeMetrics.IconButtonBoxLarge;
        var minLeft = list.X - root.X;
        var maxLeft = MathF.Max(minLeft, minLeft + list.Width - size);
        var minTop = list.Y - root.Y;
        var maxTop = MathF.Max(minTop, minTop + list.Height - size);
        var left = Math.Clamp(endPoint.X - root.X + 6f, minLeft, maxLeft);
        var top = Math.Clamp(endPoint.Y - root.Y + 4f, minTop, maxTop);
        var isBase = state.ReviewSelectionSide == ReviewCommentSide.Base;
        var label = Loc.Instance[isBase ? "review.editor.addBase" : "review.editor.add"];
        ui.RenderForgeReviewAddIcon(
            p,
            isBase ? "review-add-base" : "review-add",
            label,
            left,
            top,
            ChangesDocToggleReviewCommentBoxCommand);
    }

    private bool TryGetChangesDocSelectionEndPoint(ChangesDocumentState state, out Vector2 point)
    {
        point = default;
        if (state.TextSelectionFileIndex < 0
            || state.TextSelectionFileIndex >= state.Files.Count)
        {
            return false;
        }

        var anchorIsStart = state.TextSelectionStartLineIndex == state.TextSelectionAnchorLineIndex
            && state.TextSelectionStartChar == state.TextSelectionAnchorChar;
        var focusLine = anchorIsStart ? state.TextSelectionEndLineIndex : state.TextSelectionStartLineIndex;
        var focusChar = anchorIsStart ? state.TextSelectionEndChar : state.TextSelectionStartChar;
        var file = state.Files[state.TextSelectionFileIndex];
        if ((uint)focusLine >= (uint)file.Document.Lines.Count)
        {
            return false;
        }

        var firstRow = Math.Max(0, _changesDocVisibleFirstRow);
        var lastRow = Math.Min(state.RowList.Count - 1, _changesDocVisibleEndRow);
        if (firstRow > lastRow)
        {
            return false;
        }

        var side = state.IsSplit ? state.TextSelectionSide : ReviewCommentSide.Worktree;
        var rowIndex = -1;
        for (var i = firstRow; i <= lastRow; i++)
        {
            var row = state.RowList[i];
            if (row.FileIndex != state.TextSelectionFileIndex || row.Kind == ChangesDocRowKind.FileHeader)
            {
                continue;
            }

            if (state.IsSplit)
            {
                if (row.Kind == ChangesDocRowKind.SplitLine
                    && (side == ReviewCommentSide.Base ? row.LineIndex : row.LineIndexRight) == focusLine)
                {
                    rowIndex = i;
                    break;
                }
            }
            else if (row.Kind == ChangesDocRowKind.Line && row.LineIndex == focusLine)
            {
                rowIndex = i;
                break;
            }
        }

        if (rowIndex < 0)
        {
            return false;
        }

        var rowBounds = BoundsOf(state.IsSplit
            ? (rowIndex * 8) + (side == ReviewCommentSide.Base ? 11 : 12)
            : (rowIndex * 8) + 15);
        if (rowBounds.Width <= 0f || rowBounds.Height <= 0f)
        {
            return false;
        }

        var codeBounds = BoundsOf(state.IsSplit
            ? (rowIndex * 8) + (side == ReviewCommentSide.Base ? 13 : 14)
            : 31000 + rowIndex);
        var raw = file.Document.Lines[focusLine].RawCode;
        var endChar = Math.Clamp(focusChar, 0, raw.Length);
        var cellWidth = ForgeCodeDiffView.CodeCellWidth(ForgeMetrics.FontSizeCode);
        var columns = ForgeCodeDiffView.DisplayColumns(raw.AsSpan(), endChar);
        var textX = codeBounds.Width > 0f
            ? codeBounds.X + (columns * cellWidth)
            : rowBounds.X + (state.IsSplit ? 6f + 34f + 6f : 6f + 36f + 6f + 36f + 6f + 12f + 6f) + (columns * cellWidth);
        var lineHeight = ForgeCodeDiffView.CodeLineHeight(ForgeMetrics.FontSizeCode);
        var textBottom = codeBounds.Height > 0f ? codeBounds.Y + lineHeight : rowBounds.Bottom;
        point = new Vector2(textX, textBottom);
        return true;
    }
}
