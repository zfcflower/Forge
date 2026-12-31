using System.Globalization;
using CushtyUI;
using Forge.App.Backend;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private long _reviewCommentsVersion;
    private const string CodeReviewRootId = "code_review_root";

    private ForgeReviewCardActions<Command>? _reviewCardActions;

    /// <summary>The action set every inline review card shares: the same commands the review panel row menu runs.</summary>
    private ForgeReviewCardActions<Command> ReviewCardActions => _reviewCardActions ??= new ForgeReviewCardActions<Command>(
        OpenReviewCommentCommand,
        SendReviewCommentCommand,
        DeleteReviewCommentCommand,
        ResolveReviewCommand,
        DismissReviewCommand,
        AcceptReviewDismissalCommand,
        KeepReviewCommentCommand,
        AnswerReviewCommand);

    private IReadOnlyList<ReviewComment> CollectCodeReviewComments(CodeTabState state)
    {
        if (state.ReviewCommentsVersion == _reviewCommentsVersion
            && state.ReviewCommentsEditVersion == state.EditVersion)
        {
            return state.ResolvedReviewComments;
        }

        state.ResolvedReviewComments.Clear();
        state.LostReviewComments.Clear();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var path = NormalizeRelativePath(state.RelativePath);
        var hasComments = false;
        for (var i = 0; i < _reviewCommentsRaw.Count; i++)
        {
            var comment = _reviewCommentsRaw[i];
            if (!comment.IsReviewLevel
                && comment.Region is null
                && comment.Side == ReviewCommentSide.Worktree
                && string.Equals(NormalizeRelativePath(comment.FilePath), path, comparison))
            {
                hasComments = true;
                break;
            }
        }

        if (!hasComments)
        {
            state.ReviewCommentsVersion = _reviewCommentsVersion;
            state.ReviewCommentsEditVersion = state.EditVersion;
            return state.ResolvedReviewComments;
        }

        var text = state.Editor.Text.ToString();
        for (var i = 0; i < _reviewCommentsRaw.Count; i++)
        {
            var comment = _reviewCommentsRaw[i];
            if (comment.IsReviewLevel
                || comment.Region is not null
                || comment.Side != ReviewCommentSide.Worktree
                || !string.Equals(NormalizeRelativePath(comment.FilePath), path, comparison))
            {
                continue;
            }

            var found = ForgeReviewTextAnchors.Resolve(comment, text);
            var resolved = found.State == ForgeReviewAnchorState.Lost
                ? comment
                : comment.NewLineStart == found.Start && comment.NewLineEnd == found.End
                    ? comment
                    : comment with { NewLineStart = found.Start, NewLineEnd = found.End };
            state.ResolvedReviewComments.Add(resolved);
            if (found.State == ForgeReviewAnchorState.Lost)
            {
                state.LostReviewComments.Add(comment.Id);
            }
        }

        state.ResolvedReviewComments.Sort(static (a, b) =>
        {
            var byStart = a.NewLineStart.CompareTo(b.NewLineStart);
            if (byStart != 0)
            {
                return byStart;
            }

            return a.Id.CompareTo(b.Id);
        });
        state.ReviewCommentsVersion = _reviewCommentsVersion;
        state.ReviewCommentsEditVersion = state.EditVersion;
        return state.ResolvedReviewComments;
    }

    private ReviewComment? FindReviewCommentById(long id)
    {
        for (var i = 0; i < _reviewCommentsRaw.Count; i++)
        {
            if (_reviewCommentsRaw[i].Id == id)
            {
                return _reviewCommentsRaw[i];
            }
        }

        return null;
    }

    private void UpsertReviewCommentSnapshot(ReviewComment comment)
    {
        for (var i = 0; i < _reviewCommentsRaw.Count; i++)
        {
            if (_reviewCommentsRaw[i].Id == comment.Id)
            {
                _reviewCommentsRaw[i] = comment;
                _reviewCommentsVersion++;
                _reviewLoadError = null;
                _reviewLoading = false;
                RebuildReviewGroups();
                RefreshOpenChangesDocComments();
                return;
            }
        }

        _reviewCommentsRaw.Insert(0, comment);
        _reviewCommentsVersion++;
        _reviewLoadError = null;
        _reviewLoading = false;
        RebuildReviewGroups();
        RefreshOpenChangesDocComments();
    }

    private void UpdateReviewCommentSnapshotBody(long id, string body, int start, int end, DiffAnchor? anchor)
    {
        for (var i = 0; i < _reviewCommentsRaw.Count; i++)
        {
            if (_reviewCommentsRaw[i].Id == id)
            {
                _reviewCommentsRaw[i] = _reviewCommentsRaw[i] with
                {
                    Body = body,
                    NewLineStart = start,
                    NewLineEnd = end,
                    Anchor = anchor,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                _reviewCommentsVersion++;
                RebuildReviewGroups();
                RefreshOpenChangesDocComments();
                return;
            }
        }

        RequestReviewReload();
    }

    private void RemoveReviewCommentSnapshot(long id)
    {
        for (var i = _reviewCommentsRaw.Count - 1; i >= 0; i--)
        {
            if (_reviewCommentsRaw[i].Id == id)
            {
                _reviewCommentsRaw.RemoveAt(i);
                _reviewCommentsVersion++;
            }
        }

        RebuildReviewGroups();
        RefreshOpenChangesDocComments();
    }

    private ForgeReviewComposerState? ActiveReviewComposer()
    {
        if (_commandPreviewTabOverride is { } overrideTab)
        {
            return overrideTab.Changes?.ReviewComposer
                ?? overrideTab.Code?.ReviewComposer
                ?? overrideTab.Rich?.RegionComposer;
        }

        if (_focusedReviewComposer is { IsOpen: true } focused)
        {
            return focused;
        }

        if (_previewPaneActive && ActivePreviewTab is { } previewTab)
        {
            return previewTab.Changes?.ReviewComposer
                ?? previewTab.Code?.ReviewComposer
                ?? previewTab.Rich?.RegionComposer;
        }

        if (ActivePreviewTab?.Changes is { } visibleChanges)
        {
            return visibleChanges.ReviewComposer;
        }

        if (ActivePreviewTab?.Rich is { } visibleRich)
        {
            return visibleRich.RegionComposer;
        }

        if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count)
        {
            return null;
        }

        var tab = _tabs[_activeTabIndex];
        return tab.CodeState?.ReviewComposer;
    }

    private void OpenNewReviewComposer(
        ForgeReviewComposerState composer,
        string relativePath,
        ReviewCommentSide side,
        int startLine,
        int endLine)
    {
        if (_activeLiveSession is null)
        {
            _statusMessage = Loc.Instance["changes.noSession"];
            return;
        }

        if (_activeLiveSessionReadOnly)
        {
            _statusMessage = "历史会话为只读视图，不能添加评审意见";
            return;
        }

        if (side == ReviewCommentSide.Base && string.IsNullOrWhiteSpace(_scopeFromRef))
        {
            _statusMessage = Loc.Instance["review.editor.noBase"];
            return;
        }

        var start = Math.Max(1, startLine);
        var end = Math.Max(start, endLine);
        composer.Close();
        composer.IsOpen = true;
        composer.FilePath = relativePath;
        composer.Side = side;
        composer.StartLine = start;
        composer.EndLine = end;
        _focusedReviewComposer = composer;
        Focus(ForgeReviewUi.ComposerBodyFieldId);
    }

    private void OpenNewReviewComposerFor(
        ForgeReviewComposerState composer,
        string relativePath,
        ReviewCommentSide side,
        int startLine,
        int endLine) => OpenNewReviewComposer(composer, relativePath, side, startLine, endLine);

    private void OpenExistingDraftComposer(ForgeReviewComposerState composer, ReviewComment comment)
    {
        composer.Close();
        composer.IsOpen = true;
        composer.CommentId = comment.Id;
        composer.FilePath = comment.FilePath;
        composer.Side = comment.Side;
        composer.StartLine = comment.NewLineStart;
        composer.EndLine = comment.NewLineEnd;
        composer.IsExistingDraft = true;
        composer.ActiveCommentId = comment.Id;
        composer.StatusText = string.Empty;
        composer.StatusIsError = false;
        composer.RangeLabelOverride = comment.Region is { } region ? "区域 · " + region.Describe() : string.Empty;
        composer.Editor.SetText(comment.Body);
        _focusedReviewComposer = composer;
        Focus(ForgeReviewUi.ComposerBodyFieldId);
    }

    /// <summary>
    /// Reveals a comment in a surface: its inline card becomes the active one, and only a draft opens its composer — a
    /// stored comment is read in the card under its line, so revealing it never pops a card over the code.
    /// </summary>
    private void RevealReviewComment(ForgeReviewComposerState composer, ReviewComment comment)
    {
        composer.ActiveCommentId = comment.Id;
        if (comment.IsDraft)
        {
            OpenExistingDraftComposer(composer, comment);
        }
    }

    private void ValidateSurfaceComposers()
    {
        for (var i = 0; i < _tabs.Count + _previewTabs.Count; i++)
        {
            ForgeReviewComposerState? composer;
            if (i < _tabs.Count)
            {
                composer = _tabs[i].CodeState?.ReviewComposer;
            }
            else
            {
                var previewTab = _previewTabs[i - _tabs.Count];
                composer = previewTab.Changes?.ReviewComposer
                    ?? previewTab.Code?.ReviewComposer;
            }

            if (composer is not { IsOpen: true } || composer.IsBusy || composer.CommentId <= 0)
            {
                continue;
            }

            var comment = FindReviewCommentById(composer.CommentId);
            if (comment is null)
            {
                composer.Close();
                continue;
            }

            if (composer.IsExistingDraft && !comment.IsDraft)
            {
                composer.Close();
            }
        }
    }

    private static int EditorLineStartOffset(CodeTabState state, int lineNumber)
    {
        if (lineNumber <= 1)
        {
            return 0;
        }

        var text = state.Editor.Text;
        var line = 1;
        var i = 0;
        while (i < text.Length && line < lineNumber)
        {
            if (text[i] == '\n')
            {
                line++;
            }

            i++;
        }

        return i;
    }

    private ForgeCodeEditorMetrics.LineMeasure? MeasureCodeEditorLine(
        CodeTabState state,
        int lineIndex,
        IForgeFloatingWindowMetrics? windowMetrics)
    {
        if (lineIndex < 0 || lineIndex >= state.Editor.BlockCount)
        {
            return null;
        }

        var metrics = state.EditorMetrics;
        metrics.Shaper = Context.Shaper;
        var editor = windowMetrics is not null
            ? windowMetrics.BoundsOf(ForgeCodeDiffView.CodeEditorFieldId)
            : BoundsOf(ForgeCodeDiffView.CodeEditorFieldId);
        var gutter = ForgeCodeDiffView.MeasureCodeGutter(
            state.Editor.BlockCount,
            ForgeMetrics.FontSizeCode,
            state.ShowLineNumbers,
            _editorAutoFolding);
        metrics.FallbackCellWidth = gutter.CellWidth;
        var contentWidth = editor.Width > 0f
            ? MathF.Max(1f, editor.Width - ForgeCodeDiffView.CodeEditorPadLeft - ForgeCodeDiffView.CodeEditorPadRight - gutter.TextLeft)
            : metrics.LastContentWidth > 0f ? metrics.LastContentWidth : 640f;
        var effectiveSize = ForgeMetrics.FontSizeCode * Context.TextScale;
        var lineHeightMultiple = ForgeCodeDiffView.CodeLineHeight(ForgeMetrics.FontSizeCode) / ForgeMetrics.FontSizeCode;
        var hints = _editorShowInlayHints ? InlayHintsForCodeState(state) : null;
        var runs = state.UseDisplayRuns ? state.DisplayRuns : state.SyntaxRuns;
        return metrics.UpdateLine(
            state.Editor,
            runs,
            hints,
            lineIndex,
            contentWidth,
            effectiveSize,
            lineHeightMultiple,
            state.WordWrap,
            _editorHyperlinks);
    }

    private (float X, float Y) CodeEditorWindowPointForOffset(
        CodeTabState state,
        int offset,
        IForgeFloatingWindowMetrics? windowMetrics,
        bool lineBottom)
    {
        var editor = windowMetrics is not null
            ? windowMetrics.BoundsOf(ForgeCodeDiffView.CodeEditorFieldId)
            : BoundsOf(ForgeCodeDiffView.CodeEditorFieldId);
        var scroll = windowMetrics is not null
            ? windowMetrics.ScrollOffsetOf(ForgeCodeDiffView.CodeEditorFieldId)
            : ScrollOffsetOf(ForgeCodeDiffView.CodeEditorFieldId);
        var gutter = ForgeCodeDiffView.MeasureCodeGutter(
            state.Editor.BlockCount,
            ForgeMetrics.FontSizeCode,
            state.ShowLineNumbers,
            _editorAutoFolding);
        offset = Math.Clamp(offset, 0, state.Editor.Length);
        var lineIndex = state.Editor.BlockOf(offset);
        var lineStart = state.Editor.BlockStart(lineIndex);
        var lineEnd = state.Editor.BlockEnd(lineIndex);
        var localLength = Math.Clamp(offset - lineStart, 0, Math.Max(0, lineEnd - lineStart));
        var paragraphId = ForgeCodeDiffView.CodeRowKey(lineIndex) + 3;
        var paragraph = windowMetrics is not null
            ? windowMetrics.BoundsOf(paragraphId)
            : BoundsOf(paragraphId);
        var line = MeasureCodeEditorLine(state, lineIndex, windowMetrics);
        var measured = false;
        var localX = 0f;
        var localY = 0f;
        var measuredLineHeight = gutter.LineHeight;
        if (line is { HasLayout: true } &&
            ForgeCodeEditorMetrics.TryGetOffsetPoint(line, localLength, out localX, out localY, out measuredLineHeight))
        {
            measured = true;
        }

        var localXValue = measured ? localX : ForgeCodeDiffView.DisplayColumns(state.Editor.Text.Slice(lineStart, localLength), localLength) * gutter.CellWidth;
        var localYValue = measured ? localY : 0f;
        var lineHeight = measured ? measuredLineHeight : gutter.LineHeight;
        float y;
        if (paragraph.Height > 0f)
        {
            y = paragraph.Y + localYValue;
        }
        else
        {
            var visible = state.Editor.VisibleLinesBefore(lineIndex);
            y = editor.Y + ForgeCodeDiffView.CodeEditorPadTop + (visible * gutter.LineHeight) + localYValue - scroll.Y;
        }

        var x = editor.X + ForgeCodeDiffView.CodeEditorPadLeft + gutter.TextLeft + localXValue - scroll.X;
        y += lineBottom ? lineHeight : 0f;
        return (x, y);
    }

    [Command]
    private void CodeEditorToggleReviewCommentBox() => ToggleCodeReviewCommentBox(0);

    [Command]
    private void CodeEditorOpenReviewCommentAtLine(int line) => ToggleCodeReviewCommentBox(line);

    private void ToggleCodeReviewCommentBox(int line)
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        CloseCodeEditorMenu(state);
        var composer = state.ReviewComposer;
        if (composer.IsOpen && !composer.IsExistingDraft)
        {
            if (!composer.IsBusy)
            {
                composer.Close();
                RestoreActiveCodeEditorFocus();
            }

            return;
        }
        int startLine;
        int endLine;
        if (line > 0)
        {
            startLine = endLine = Math.Clamp(line, 1, Math.Max(1, state.Editor.BlockCount));
        }
        else
        {
            (startLine, endLine) = ResolveEditorReviewLineRange(state);
        }

        OpenNewReviewComposer(composer, state.RelativePath, ReviewCommentSide.Worktree, startLine, endLine);
    }

    private static (int StartLine, int EndLine) ResolveEditorReviewLineRange(CodeTabState state)
    {
        var text = state.Editor.Text;
        if (text.Length == 0)
        {
            return (1, 1);
        }

        var start = Math.Clamp(Math.Min(state.Editor.SelectionStart, state.Editor.SelectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(state.Editor.SelectionStart, state.Editor.SelectionEnd), 0, text.Length);
        var startLine = state.Editor.BlockOf(start) + 1;
        var endLine = end > start
            ? state.Editor.BlockOf(Math.Min(end - 1, text.Length - 1)) + 1
            : startLine;
        return (startLine, Math.Max(startLine, endLine));
    }

    [Command]
    private void OpenReviewComment(long id)
    {
        var comment = FindReviewCommentById(id);
        if (comment is null)
        {
            return;
        }

        if ((_commandPreviewTabOverride ?? (_previewPaneActive ? ActivePreviewTab : null)) is { } previewTab)
        {
            if (previewTab.Changes is { } previewChanges)
            {
                var resolved = FindResolvedChangesDocComment(previewChanges, comment) ?? comment;
                RevealReviewCommentInChangesDoc(previewChanges, resolved);
                return;
            }

            if (previewTab.Code is { } previewCode)
            {
                var resolved = FindResolvedComment(CollectCodeReviewComments(previewCode), id) ?? comment;
                RevealReviewCommentInCodeEditor(previewCode, resolved);
                return;
            }
        }

        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
        {
            var tab = _tabs[_activeTabIndex];
            if (tab.Kind == WorkbenchTabKind.CodeFile && tab.CodeState is { } codeState)
            {
                var resolved = FindResolvedComment(CollectCodeReviewComments(codeState), id) ?? comment;
                RevealReviewCommentInCodeEditor(codeState, resolved);
            }
        }
    }

    private void RevealReviewCommentInChangesDoc(ChangesDocumentState state, ReviewComment comment) =>
        RevealReviewComment(state.ReviewComposer, comment);

    private void RevealReviewCommentInCodeEditor(CodeTabState state, ReviewComment comment)
    {
        var startLine = Math.Max(1, comment.NewLineStart);
        var endLine = Math.Max(startLine, comment.NewLineEnd);
        RevealCodeLines(state, startLine, endLine);
        RevealReviewComment(state.ReviewComposer, comment);
    }

    private void RenderCodeReviewOverlays(Ui<Command> ui, ForgePalette p, CodeTabState state, IForgeFloatingWindowMetrics? windowMetrics)
    {
        var root = windowMetrics is not null
            ? windowMetrics.BoundsOf(CodeReviewRootId)
            : BoundsOf(CodeReviewRootId);
        var editor = windowMetrics is not null
            ? windowMetrics.BoundsOf(ForgeCodeDiffView.CodeEditorFieldId)
            : BoundsOf(ForgeCodeDiffView.CodeEditorFieldId);
        if (root.Width <= 0f || root.Height <= 0f || editor.Width <= 0f || editor.Height <= 0f)
        {
            return;
        }

        var editorRootX = editor.X - root.X;
        var editorRootY = editor.Y - root.Y;
        var composer = state.ReviewComposer;
        if (state.Editor.HasSelection
            && !composer.IsOpen
            && !composer.IsBusy
            && state.Editor.Length > 0)
        {
            var focusOffset = Math.Clamp(state.Editor.Caret, 0, state.Editor.Length);
            var point = CodeEditorWindowPointForOffset(state, focusOffset, windowMetrics, lineBottom: true);
            var lineHeight = ForgeCodeDiffView.CodeLineHeight(ForgeMetrics.FontSizeCode);
            if (point.Y >= editor.Y && point.Y <= editor.Bottom + lineHeight)
            {
                var size = ForgeMetrics.IconButtonBoxSmall;
                var minLeft = editorRootX;
                var maxLeft = MathF.Max(minLeft, minLeft + editor.Width - size);
                var minTop = editorRootY;
                var maxTop = MathF.Max(minTop, minTop + editor.Height - size);
                var left = Math.Clamp(point.X - root.X + 6f, minLeft, maxLeft);
                var top = Math.Clamp(point.Y - root.Y + 4f, minTop, maxTop);
                var label = Loc.Instance["review.editor.add"];
                ui.RenderForgeReviewAddIcon(
                    p,
                    "code_editor_review_add",
                    label,
                    left,
                    top,
                    CodeEditorToggleReviewCommentBoxCommand);
            }
        }

        if (!composer.IsOpen)
        {
            return;
        }

        var lineCount = Math.Max(1, state.Editor.BlockCount);
        var line = Math.Clamp(Math.Max(1, Math.Max(composer.StartLine, composer.EndLine)), 1, lineCount);
        var lineIndex = line - 1;
        var anchor = windowMetrics is not null
            ? windowMetrics.BoundsOf(ForgeCodeDiffView.CodeRowKey(lineIndex))
            : BoundsOf(ForgeCodeDiffView.CodeRowKey(lineIndex));
        var lineHeightGap = ForgeCodeDiffView.CodeLineHeight(ForgeMetrics.FontSizeCode);
        float anchorTop;
        float anchorBottom;
        if (anchor.Height > 0f)
        {
            anchorTop = anchor.Y - root.Y;
            anchorBottom = anchor.Bottom - root.Y;
        }
        else
        {
            var lineStart = EditorLineStartOffset(state, line);
            var point = CodeEditorWindowPointForOffset(state, lineStart, windowMetrics, lineBottom: true);
            anchorTop = point.Y - lineHeightGap - root.Y;
            anchorBottom = point.Y - root.Y;
        }

        const float gutter = 8f;
        const float gap = 4f;
        const float edge = 8f;
        var width = MathF.Min(Math.Clamp(editor.Width - (2f * edge) - 40f, 220f, 560f), MathF.Max(200f, editor.Width - (2f * edge)));
        if (width < 120f)
        {
            return;
        }

        var height = 142f;
        if (composer.StatusText.Length > 0)
        {
            height += 18f;
        }

        var minY = editorRootY + gap;
        var maxY = MathF.Max(minY, editorRootY + editor.Height - gap - height);
        var y = anchorBottom + gap;
        if (y > maxY)
        {
            var above = anchorTop - gap - height;
            y = above >= minY ? above : maxY;
        }

        y = Math.Clamp(y, minY, maxY);
        var x = MathF.Max(editorRootX + gutter, MathF.Min(editorRootX + 48f, editorRootX + editor.Width - gutter - width));
        var actions = new ForgeReviewActionCallbacks<Command>(
            ReviewSurfaceSaveCommand,
            ReviewSurfaceSendCommand,
            ReviewSurfaceDeleteCommand,
            ReviewSurfaceCancelCommand,
            ReviewSurfaceSendFileCommand,
            ReviewSurfaceFocusChangedCommand);
        using (ui.Column(id: "code_review_composer_overlay")
            .Absolute(x, y)
            .Width(width)
            .MaxHeight(MathF.Max(120f, editor.Height - (2f * gap))))
        {
            ui.RenderForgeReviewComposer(composer, in actions);
        }
    }

    private static ReviewComment? FindResolvedComment(IReadOnlyList<ReviewComment> comments, long id)
    {
        for (var i = 0; i < comments.Count; i++)
        {
            if (comments[i].Id == id)
            {
                return comments[i];
            }
        }

        return null;
    }

    private static ReviewComment? FindResolvedChangesDocComment(ChangesDocumentState state, ReviewComment comment)
    {
        for (var i = 0; i < state.Files.Count; i++)
        {
            var file = state.Files[i];
            if (!StringEqualsPath(file.Path, comment.FilePath))
            {
                continue;
            }

            for (var c = 0; c < file.Comments.Count; c++)
            {
                if (file.Comments[c].Id == comment.Id)
                {
                    return file.Comments[c];
                }
            }
        }

        return null;
    }

    private bool IsCommentLostInChangesState(ChangesDocumentState changesState, long id)
    {
        var comment = FindReviewCommentById(id);
        if (comment is null)
        {
            return false;
        }

        for (var i = 0; i < changesState.Files.Count; i++)
        {
            var file = changesState.Files[i];
            if (StringEqualsPath(file.Path, comment.FilePath))
            {
                return file.LostComments.Contains(id);
            }
        }

        return false;
    }

    private bool IsReviewCommentLostInActiveTab(long id)
    {
        if ((_commandPreviewTabOverride ?? (_previewPaneActive ? ActivePreviewTab : null)) is { } openPreview)
        {
            if (openPreview.Changes is { } previewChanges)
            {
                return IsCommentLostInChangesState(previewChanges, id);
            }

            if (openPreview.Code is { } previewCode)
            {
                CollectCodeReviewComments(previewCode);
                if (previewCode.LostReviewComments.Contains(id))
                {
                    return true;
                }
            }
        }

        if (ActivePreviewTab?.Changes is { } visibleChanges && IsCommentLostInChangesState(visibleChanges, id))
        {
            return true;
        }

        if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count)
        {
            return false;
        }

        var tab = _tabs[_activeTabIndex];
        if (tab.Kind == WorkbenchTabKind.CodeFile && tab.CodeState is { } codeState)
        {
            CollectCodeReviewComments(codeState);
            return codeState.LostReviewComments.Contains(id);
        }

        return false;
    }

    [Command]
    private void SendReviewComment(long id)
    {
        if (IsReviewCommentLostInActiveTab(id))
        {
            if (ActiveReviewComposer() is { IsOpen: true } openComposer)
            {
                openComposer.StatusText = ForgeReviewUi.LostTooltip;
                openComposer.StatusIsError = true;
            }

            _statusMessage = ForgeReviewUi.LostTooltip;
            return;
        }

        if (ActiveReviewComposer() is { IsOpen: true } composer && composer.CommentId == id)
        {
            composer.Close();
            RestoreActiveCodeEditorFocus();
        }

        SendReviewDrafts([id]);
    }

    [Command]
    private void DeleteReviewComment(long id)
    {
        if (ActiveReviewComposer() is { IsOpen: true } composer && composer.CommentId == id)
        {
            composer.Close();
            RestoreActiveCodeEditorFocus();
        }

        DeleteReviewDrafts([id]);
    }

    [Command]
    private void ReviewSurfaceSave() => SubmitReviewComposer(send: false);

    [Command]
    private void ReviewSurfaceSend() => SubmitReviewComposer(send: true);

    [Command]
    private void ReviewSurfaceCancel()
    {
        if (ActiveReviewComposer() is { IsBusy: false } composer)
        {
            if (FindRichStateForComposer(composer) is { } rich)
            {
                rich.PendingRegion = null;
                composer.Close(clearBody: false);
            }
            else
            {
                composer.Close();
            }

            if (ReferenceEquals(_focusedReviewComposer, composer))
            {
                _focusedReviewComposer = null;
            }

            RestoreActiveCodeEditorFocus();
        }
    }

    private void RestoreActiveCodeEditorFocus()
    {
        if (ActiveCodeState is { IsImageFile: false, IsMarkdownPreview: false } state)
        {
            var scrollY = CodeEditorScrollY(state);
            Focus(ForgeCodeDiffView.CodeEditorFieldId);
            ScrollCodeEditorFieldTo(state, scrollY);
        }
    }

    [Command]
    private void ReviewSurfaceFocusChanged()
    {
        if (ActiveReviewComposer() is not { IsOpen: true, IsBusy: false } composer
            || FocusIsIn(ForgeReviewUi.ComposerCardId)
            || FocusIsIn(ForgeReviewUi.RegionComposerCardId))
        {
            return;
        }

        composer.Close();
        if (ReferenceEquals(_focusedReviewComposer, composer))
        {
            _focusedReviewComposer = null;
        }

        Invalidate();
    }

    [Command]
    private void ReviewSurfaceDelete()
    {
        if (ActiveReviewComposer() is not { IsOpen: true, IsExistingDraft: true, IsBusy: false } composer)
        {
            return;
        }

        var id = composer.CommentId;
        if (id <= 0)
        {
            return;
        }

        if (_backend is not { } backend)
        {
            return;
        }

        composer.IsBusy = true;
        composer.StatusText = string.Empty;
        composer.StatusIsError = false;
        _ = Task.Run(async () =>
        {
            try
            {
                await backend.DeleteDraftReviewsAsync([id]).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("review", $"deleting review draft '{id}' failed: {ex.Message}");
                EnqueueUiUpdate(() =>
                {
                    composer.IsBusy = false;
                    if (composer.IsOpen)
                    {
                        composer.StatusText = ex.Message;
                        composer.StatusIsError = true;
                    }
                });
                return;
            }

            EnqueueUiUpdate(() =>
            {
                composer.IsBusy = false;
                if (composer.IsOpen && composer.CommentId == id)
                {
                    composer.Close();
                    RestoreActiveCodeEditorFocus();
                }

                RemoveReviewCommentSnapshot(id);
                _statusMessage = "已删除草稿。";
            });
        });
    }

    [Command]
    private void ReviewSurfaceSendFile()
    {
        if ((_commandPreviewTabOverride ?? (_previewPaneActive ? ActivePreviewTab : null)) is { } previewTab)
        {
            if (previewTab.Changes is { } previewChangesState)
            {
                ReviewSurfaceSendFileForChangesDoc(previewChangesState);
                return;
            }

            if (previewTab.Code is not { } previewCodeState)
            {
                return;
            }

            var previewPath = previewCodeState.RelativePath;
            SaveCodeForReviewThen(
                previewCodeState,
                () => SendReviewDraftsForFile(previewPath, ReviewCommentSide.Worktree),
                error => _statusMessage = error);
            return;
        }

        if (ActivePreviewTab?.Changes is { } visiblePreviewChanges)
        {
            ReviewSurfaceSendFileForChangesDoc(visiblePreviewChanges);
            return;
        }

        if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count)
        {
            return;
        }

        var tab = _tabs[_activeTabIndex];
        if (tab.CodeState is not { } centerCodeState)
        {
            return;
        }

        var path = centerCodeState.RelativePath;
        SaveCodeForReviewThen(
            centerCodeState,
            () => SendReviewDraftsForFile(path, ReviewCommentSide.Worktree),
            error => _statusMessage = error);
    }

    private void SaveCodeForReviewThen(CodeTabState state, Action onSaved, Action<string> onFailed)
    {
        if (!state.IsDirty || _backend is null)
        {
            onSaved();
            return;
        }

        var workspaceDir = state.WorkspaceRoot ?? _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var fullPath = state.FullPath;
        var text = state.Editor.Value;
        var savedVersion = state.EditVersion;
        _ = Task.Run(async () =>
        {
            var res = await SaveCodeTextFileAsync(workspaceDir, fullPath, text).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                if (!res.Ok)
                {
                    onFailed(Loc.Instance.Format("review.editor.saveFailed", res.Message));
                    ForgeNotificationCenter.Current.Notify(
                        ForgeNotificationLevel.Error,
                        new LocText("notifications.title.editorFailed"),
                        new LocText("review.editor.saveFailed", [res.Message]),
                        "review-editor:" + fullPath);
                    Invalidate();
                    return;
                }

                if (state.EditVersion == savedVersion)
                {
                    state.IsDirty = false;
                    RefreshPreviewTitleForCodeState(state);
                }

                RefreshLiveGitSnapshot();
                SyncCodeLspOnSave(state);
                onSaved();
                Invalidate();
            });
        });
    }

    private void SendReviewDraftsForFile(string path, ReviewCommentSide? sideFilter)
    {
        var ids = new List<long>();
        for (var i = 0; i < _reviewCommentsRaw.Count; i++)
        {
            var comment = _reviewCommentsRaw[i];
            if (comment.IsDraft
                && (!sideFilter.HasValue || comment.Side == sideFilter.Value)
                && StringEqualsPath(comment.FilePath, path))
            {
                ids.Add(comment.Id);
            }
        }

        if (ids.Count == 0)
        {
            _statusMessage = Loc.Instance["review.editor.noDrafts"];
            return;
        }

        for (var i = 0; i < ids.Count; i++)
        {
            if (IsReviewCommentLostInActiveTab(ids[i]))
            {
                _statusMessage = ForgeReviewUi.LostTooltip;
                var activeComposer = ActiveReviewComposer();
                if (activeComposer is { IsOpen: true })
                {
                    activeComposer.StatusText = ForgeReviewUi.LostTooltip;
                    activeComposer.StatusIsError = true;
                }

                return;
            }
        }

        SendReviewDrafts(ids);
    }

    private CodeTabState? FindCodeStateByPath(string path)
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (_previewTabs[i].Code is { } previewCode && StringEqualsPath(previewCode.RelativePath, path))
            {
                return previewCode;
            }
        }

        for (var i = 0; i < _tabs.Count; i++)
        {
            if (_tabs[i].CodeState is { } code && StringEqualsPath(code.RelativePath, path))
            {
                return code;
            }
        }

        return null;
    }

    private ChangesDocumentState? FindAnyChangesDocumentState() => FindChangesDocumentState();

    private bool IsComposerOnCodeSurface(ForgeReviewComposerState composer) =>
        FindCodeStateByPath(composer.FilePath)?.ReviewComposer is { } codeComposer
        && ReferenceEquals(codeComposer, composer);

    private bool TryBuildReviewAnchor(ForgeReviewComposerState composer, int start, int end, out DiffAnchor? anchor)
    {
        anchor = null;
        if (composer.Side == ReviewCommentSide.Base)
        {
            return true;
        }

        var count = Math.Max(1, end - start + 1);
        if (FindAnyChangesDocumentState() is { } changesState
            && ReferenceEquals(changesState.ReviewComposer, composer))
        {
            for (var i = 0; i < changesState.Files.Count; i++)
            {
                if (!StringEqualsPath(changesState.Files[i].Path, composer.FilePath))
                {
                    continue;
                }

                try
                {
                    anchor = DiffAnchor.Create(changesState.Files[i].Diff, start, count);
                    return true;
                }
                catch (ArgumentOutOfRangeException)
                {
                    composer.StatusText = "The comment target lines are no longer in the current file.";
                    composer.StatusIsError = true;
                    return false;
                }
            }

            composer.StatusText = "The comment target lines are no longer in the current file.";
            composer.StatusIsError = true;
            return false;
        }

        if (FindCodeStateByPath(composer.FilePath) is { } codeState
            && ReferenceEquals(codeState.ReviewComposer, composer))
        {
            var lines = ForgeReviewTextAnchors.SplitLines(codeState.Editor.Text.ToString());
            if (start < 1 || end > lines.Length || end < start)
            {
                composer.StatusText = "The comment target lines are no longer in the current file.";
                composer.StatusIsError = true;
                return false;
            }

            try
            {
                anchor = ForgeReviewTextAnchors.Create(composer.FilePath, lines[(start - 1)..end], start);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                composer.StatusText = "The comment target lines are no longer in the current file.";
                composer.StatusIsError = true;
                return false;
            }
        }

        return true;
    }

    private void SubmitRichRegionComposer(RichPreviewState rich, ForgeReviewComposerState composer, bool send)
    {
        var body = composer.Editor.Text.ToString().Trim();
        if (body.Length == 0)
        {
            composer.StatusText = Loc.Instance["files.preview.region.bodyNeeded"];
            composer.StatusIsError = true;
            return;
        }

        if (rich.PendingRegion is not { } region)
        {
            composer.StatusText = Loc.Instance["files.preview.region.nothingSelected"];
            composer.StatusIsError = true;
            return;
        }

        if (_backend is not { } backend || _activeLiveSession is not { } session || _activeLiveSessionReadOnly)
        {
            composer.StatusText = Loc.Instance["files.preview.region.noSession"];
            composer.StatusIsError = true;
            return;
        }

        if (ForgeReviewSupport.HashFile(rich.FullPath) is { Length: > 0 } hash)
        {
            region = region with { ContentHash = hash };
        }

        var workspace = session.WorkspacePath;
        var sessionId = session.Id;
        var relativePath = rich.RelativePath;
        composer.IsBusy = true;
        composer.StatusText = string.Empty;
        composer.StatusIsError = false;
        _ = Task.Run(async () =>
        {
            ReviewComment? added = null;
            string? error = null;
            try
            {
                added = await backend
                    .AddRegionReviewDraftAsync(workspace, sessionId, relativePath, region, body)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = ex.Message;
            }

            EnqueueUiUpdate(() =>
            {
                composer.IsBusy = false;
                if (error is not null || added is null)
                {
                    composer.StatusText = error ?? Loc.Instance["files.preview.region.sendFailed"];
                    composer.StatusIsError = true;
                    Invalidate();
                    return;
                }

                if (ReviewContextMatches(workspace, sessionId))
                {
                    UpsertReviewCommentSnapshot(added);
                }

                if (send)
                {
                    composer.IsExistingDraft = true;
                    composer.CommentId = added.Id;
                    _pendingSendComposer = composer;
                    composer.StatusText = Loc.Instance["notifications.permission.testRunning"];
                    composer.StatusIsError = false;
                    SendReviewDrafts([added.Id]);
                }
                else
                {
                    rich.PendingRegion = null;
                    var saved = Loc.Instance["files.preview.region.saved"];
                    composer.Close();
                    if (ReferenceEquals(_focusedReviewComposer, composer))
                    {
                        _focusedReviewComposer = null;
                    }

                    _statusMessage = saved;
                    Invalidate();
                }
            });
        });
    }

    private void SubmitReviewComposer(bool send)
    {
        var composer = ActiveReviewComposer();
        if (composer is not { IsOpen: true } || composer.IsBusy)
        {
            return;
        }

        if (FindRichStateForComposer(composer) is { } richRegion)
        {
            SubmitRichRegionComposer(richRegion, composer, send);
            return;
        }

        if (_reviewBusy)
        {
            composer.StatusText = Loc.Instance["review.editor.busy"];
            composer.StatusIsError = true;
            return;
        }

        var body = composer.Editor.Text.ToString().Trim();
        if (body.Length == 0)
        {
            composer.StatusText = Loc.Instance["review.editor.bodyEmpty"];
            composer.StatusIsError = true;
            return;
        }

        var relativePath = composer.FilePath;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            composer.StatusText = Loc.Instance["review.editor.noOwner"];
            composer.StatusIsError = true;
            return;
        }

        var existingId = composer.IsExistingDraft ? composer.CommentId : 0;
        if (existingId > 0 && IsReviewCommentLostInActiveTab(existingId))
        {
            composer.StatusText = ForgeReviewUi.LostTooltip;
            composer.StatusIsError = true;
            return;
        }

        var side = composer.Side;
        var start = composer.StartLine;
        var end = composer.EndLine;
        if (!TryBuildReviewAnchor(composer, start, end, out var anchor))
        {
            return;
        }

        if (_backend is not { } backend || _activeLiveSession is not { } session)
        {
            composer.StatusText = Loc.Instance["changes.noSession"];
            composer.StatusIsError = true;
            return;
        }

        var workspace = session.WorkspacePath;
        var sessionId = session.Id;
        var baseCommit = side == ReviewCommentSide.Base ? _scopeFromRef : null;
        var clampToWorktree = IsComposerOnCodeSurface(composer) || _scopeIsWorkingTree;
        composer.IsBusy = true;
        composer.StatusText = string.Empty;
        composer.StatusIsError = false;
        _ = Task.Run(async () =>
        {
            ReviewComment? added = null;
            long targetId = existingId;
            try
            {
                if (existingId > 0)
                {
                    var updated = await backend.UpdateReviewDraftBodyAsync(existingId, body).ConfigureAwait(false);
                    if (!updated)
                    {
                        throw new InvalidOperationException("这条草稿已不存在。");
                    }

                    var located = await backend.UpdateReviewDraftLocationAsync(existingId, start, end, anchor).ConfigureAwait(false);
                    if (!located)
                    {
                        throw new InvalidOperationException("这条草稿已不存在。");
                    }
                }
                else
                {
                    var created = await backend
                        .AddReviewDraftOnSideAsync(
                            workspace,
                            sessionId,
                            relativePath,
                            start,
                            end,
                            body,
                            side,
                            baseCommit,
                            clampToWorktree,
                            anchor)
                        .ConfigureAwait(false);
                    added = created;
                    targetId = created.Id;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("review", $"saving review draft for '{relativePath}' failed: {ex.Message}");
                EnqueueUiUpdate(() =>
                {
                    composer.IsBusy = false;
                    if (composer.IsOpen)
                    {
                        composer.StatusText = ex.Message;
                        composer.StatusIsError = true;
                    }
                });
                return;
            }

            EnqueueUiUpdate(() =>
            {
                composer.IsBusy = false;
                if (ReviewContextMatches(workspace, sessionId))
                {
                    if (added is not null)
                    {
                        UpsertReviewCommentSnapshot(added);
                    }
                    else
                    {
                        UpdateReviewCommentSnapshotBody(targetId, body, start, end, anchor);
                    }

                    _rightBottomTabIndex = 1;
                    _rightBottomMinimized = false;
                    if (send)
                    {
                        if (added is not null)
                        {
                            composer.IsExistingDraft = true;
                            composer.CommentId = targetId;
                        }

                        _pendingSendComposer = composer;
                        composer.IsBusy = false;
                        composer.StatusText = Loc.Instance["notifications.permission.testRunning"];
                        composer.StatusIsError = false;
                        if (IsComposerOnCodeSurface(composer) && FindCodeStateByPath(relativePath) is { } sendCodeState)
                        {
                            SaveCodeForReviewThen(
                                sendCodeState,
                                () => SendReviewDrafts([targetId]),
                                error =>
                                {
                                    composer.StatusText = error;
                                    composer.StatusIsError = true;
                                    Invalidate();
                                });
                        }
                        else
                        {
                            SendReviewDrafts([targetId]);
                        }
                    }
                    else
                    {
                        if (composer.IsOpen)
                        {
                            composer.Close();
                            RestoreActiveCodeEditorFocus();
                        }

                        _statusMessage = Loc.Instance["review.editor.saved"];
                    }
                }
                else
                {
                    composer.IsBusy = false;
                    if (composer.IsOpen)
                    {
                        if (send)
                        {
                            composer.StatusText = Loc.Instance["review.editor.sessionGone"];
                            composer.StatusIsError = true;
                        }
                        else
                        {
                            composer.Close();
                            RestoreActiveCodeEditorFocus();
                            _statusMessage = Loc.Instance["review.editor.saved"];
                        }
                    }
                }
            });
        });
    }
}
