using System.Globalization;
using CushtyUI;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.App.Cushty.Models;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.UI.Cushty;

public enum ForgeDiffLineKind
{
    Context = 0,
    Added = 1,
    Removed = 2,
    HunkHeader = 3,
}

public sealed class ForgeDiffHunk
{
    public required int Index { get; init; }
    public required string Header { get; init; }
    public required int StartLineIndex { get; init; }
    public required int LineCount { get; init; }
}

public sealed class ForgeDiffLine
{
    private StyledText? _styledCode;
    private ForgeCodeLanguage _styledLang;

    public required ForgeDiffLineKind Kind { get; init; }
    public required int HunkIndex { get; init; }
    public required int OldLineNo { get; init; }
    public required int NewLineNo { get; init; }
    public required string OldNoText { get; init; }
    public required string NewNoText { get; init; }
    public required string RawCode { get; init; }

    public StyledText GetStyledCode(ForgeCodeLanguage language)
    {
        if (_styledCode is { } cached && _styledLang == language)
        {
            return cached;
        }

        var created = Kind == ForgeDiffLineKind.HunkHeader || RawCode.Length == 0
            ? new StyledText(RawCode, ReadOnlySpan<StyledRun>.Empty)
            : ForgeDiffDocument.GetOrHighlightLine(this, language);
        _styledCode = created;
        _styledLang = language;
        return created;
    }

    internal void ClearStyledCode() => _styledCode = null;
}

public sealed class ForgeDiffDocument
{
    private const int CachedLineNumberLimit = 4096;
    private const int StyledLineCacheLimit = 512;
    private static readonly string[] CachedLineNumbers = CreateCachedLineNumbers();
    private static readonly Lock StyledLineCacheLock = new();
    private static readonly List<ForgeDiffLine> StyledLineLru = new(StyledLineCacheLimit + 1);

    private static string[] CreateCachedLineNumbers()
    {
        var arr = new string[CachedLineNumberLimit + 1];
        arr[0] = string.Empty;
        for (var i = 1; i <= CachedLineNumberLimit; i++)
        {
            arr[i] = i.ToString(CultureInfo.InvariantCulture);
        }

        return arr;
    }

    private static string FormatLineNo(int lineNo) =>
        lineNo <= 0
            ? string.Empty
            : lineNo <= CachedLineNumberLimit
                ? CachedLineNumbers[lineNo]
                : lineNo.ToString(CultureInfo.InvariantCulture);

    internal static StyledText GetOrHighlightLine(ForgeDiffLine line, ForgeCodeLanguage language)
    {
        var styled = ForgeSyntaxHighlighter.CreateStyledText(line.RawCode, language);
        lock (StyledLineCacheLock)
        {
            StyledLineLru.Add(line);
            while (StyledLineLru.Count > StyledLineCacheLimit)
            {
                var oldest = StyledLineLru[0];
                StyledLineLru.RemoveAt(0);
                if (!ReferenceEquals(oldest, line))
                {
                    oldest.ClearStyledCode();
                }
            }
        }

        return styled;
    }

    internal static void ClearHighlightCache()
    {
        lock (StyledLineCacheLock)
        {
            for (var i = 0; i < StyledLineLru.Count; i++)
            {
                StyledLineLru[i].ClearStyledCode();
            }

            StyledLineLru.Clear();
        }
    }

    public required string FilePath { get; init; }
    public required ForgeCodeLanguage Language { get; init; }
    public required List<ForgeDiffHunk> Hunks { get; init; }
    public required List<ForgeDiffLine> Lines { get; init; }
    public required int AddedCount { get; init; }
    public required int RemovedCount { get; init; }
    public required string AddedSummary { get; init; }
    public required string RemovedSummary { get; init; }
    public required bool IsEmpty { get; init; }

    /// <summary>Builds a diff document directly from a parsed git <see cref="FileDiff"/>; the path is what the UI shows.</summary>
    public static ForgeDiffDocument FromFileDiff(FileDiff diff, string filePath)
    {
        ArgumentNullException.ThrowIfNull(diff);
        var lang = ForgeSyntaxHighlighter.DetectLanguage(filePath);
        var hunks = new List<ForgeDiffHunk>(diff.Hunks.Count);
        var lines = new List<ForgeDiffLine>();
        var added = 0;
        var removed = 0;
        for (var h = 0; h < diff.Hunks.Count; h++)
        {
            var hunk = diff.Hunks[h];
            var startIndex = lines.Count;
            var header = hunk.Header;
            hunks.Add(new ForgeDiffHunk
            {
                Index = h,
                Header = header,
                StartLineIndex = startIndex,
                LineCount = 1 + hunk.Lines.Count,
            });
            lines.Add(new ForgeDiffLine
            {
                Kind = ForgeDiffLineKind.HunkHeader,
                HunkIndex = h,
                OldLineNo = -1,
                NewLineNo = -1,
                OldNoText = string.Empty,
                NewNoText = string.Empty,
                RawCode = header,
            });
            for (var i = 0; i < hunk.Lines.Count; i++)
            {
                var line = hunk.Lines[i];
                var kind = line.Kind switch
                {
                    Forge.Workspace.DiffLineKind.Added => ForgeDiffLineKind.Added,
                    Forge.Workspace.DiffLineKind.Removed => ForgeDiffLineKind.Removed,
                    _ => ForgeDiffLineKind.Context,
                };
                if (kind == ForgeDiffLineKind.Added)
                {
                    added++;
                }
                else if (kind == ForgeDiffLineKind.Removed)
                {
                    removed++;
                }

                var oldNo = line.OldLineNumber > 0 ? line.OldLineNumber : -1;
                var newNo = line.NewLineNumber > 0 ? line.NewLineNumber : -1;
                lines.Add(new ForgeDiffLine
                {
                    Kind = kind,
                    HunkIndex = h,
                    OldLineNo = oldNo,
                    NewLineNo = newNo,
                    OldNoText = FormatLineNo(oldNo),
                    NewNoText = FormatLineNo(newNo),
                    RawCode = line.Text,
                });
            }
        }

        return new ForgeDiffDocument
        {
            FilePath = filePath,
            Language = lang,
            Hunks = hunks,
            Lines = lines,
            AddedCount = added,
            RemovedCount = removed,
            AddedSummary = "+" + added.ToString(CultureInfo.InvariantCulture),
            RemovedSummary = "-" + removed.ToString(CultureInfo.InvariantCulture),
            IsEmpty = lines.Count == 0,
        };
    }
}

public readonly record struct ForgeEditorLspState(
    int Errors,
    int Warnings,
    int Information,
    int Hints,
    string? ServerLine = null,
    string? NoticeLine = null,
    string? BannerLine = null)
{
    public static ForgeEditorLspState None => default;
}

public readonly record struct ForgeCodeEditorCallbacks<TMessage>(
    TMessage OnTextChanged,
    TMessage OnFindChanged,
    TMessage OnPrevMatch,
    TMessage OnNextMatch,
    TMessage OnToggleWrap,
    TMessage OnToggleReadOnly,
    TMessage OnSave,
    TMessage OnToggleMarkdownPreview,
    TMessage OnCopyAll,
    TMessage OnCopyRelativePath,
    TMessage OnOpenExternal,
    TMessage OnRevealInExplorer,
    TMessage OnToggleLineNumbers,
    TMessage OnToggleReviewCommentBox,
    Func<int, TMessage> OnOpenReviewCommentAtLine,
    TMessage OnReviewSave,
    TMessage OnReviewSend,
    TMessage OnReviewDelete,
    TMessage OnReviewCancel,
    TMessage OnReviewSendFile,
    TMessage OnReviewFocusChanged,
    TMessage OnOpenContextMenu,
    TMessage OnToggleContextMenu,
    TMessage OnDismissContextMenu,
    Func<long, TMessage> OnOpenReviewComment,
    Func<long, TMessage> OnSendReviewComment,
    Func<long, TMessage> OnDeleteReviewComment,
    TMessage OnLspCompletion,
    TMessage OnLspHover,
    TMessage OnLspDefinition,
    TMessage OnLspImplementation,
    TMessage OnLspReferences,
    TMessage OnLspRename,
    TMessage OnLspCodeActions,
    TMessage OnLspFormat,
    TMessage OnLspSymbols,
    TMessage OnLspDiagnostics,
    TMessage OnLspNextCompletion,
    TMessage OnLspPrevCompletion,
    TMessage OnLspAcceptCompletion,
    TMessage OnLspSignatureHelp,
    TMessage OnLspSignatureNext,
    TMessage OnLspSignaturePrev,
    TMessage OnLspWorkspaceSymbol,
    TMessage OnLspDocumentHighlight,
    TMessage OnLspDismissBanner,
    TMessage OnLspDismissPopups,
    Func<int, TMessage> OnToggleFoldAtLine,
    TMessage OnToggleFold,
    TMessage OnFoldAll,
    TMessage OnUnfoldAll,
    TMessage OnToggleAutoFolding,
    TMessage OnToggleInlayHints,
    TMessage OnCodeEditorScrolled,
    Func<int, TMessage> OnEditorLinePointerMove,
    Func<long, TMessage> OnInlayHintPointerMove,
    Func<long, TMessage> OnInlayHintClick,
    Func<int, TMessage> OnDiagnosticClick,
    Func<int, TMessage> OnLspDiagnosticsFilter,
    Func<int, TMessage> OnContextSubmenu,
    Func<int, TMessage> OnContextSubmenuHover,
    TMessage OnDismissContextSubmenu,
    TMessage OnUndo,
    TMessage OnRedo,
    TMessage OnCut,
    TMessage OnCopy,
    TMessage OnPaste,
    TMessage OnSelectAll,
    TMessage OnTransformUpper,
    TMessage OnTransformLower,
    TMessage OnTransformTitle,
    TMessage OnTransformInvertCase,
    TMessage OnLeadingTabsToSpaces,
    TMessage OnLeadingSpacesToTabs,
    TMessage OnIndentSelection,
    TMessage OnDeleteLine,
    TMessage OnFind,
    TMessage OnReplace,
    TMessage OnReplaceChanged,
    TMessage OnReplaceCurrent,
    TMessage OnReplaceAll,
    TMessage OnCloseReplace,
    TMessage OnEditorEscape,
    Func<int, TMessage> OnToggleEditorDisplay,
    TMessage OnEditorResized,
    TMessage OnLinkFollowed,
    TMessage OnEditorFocusChanged) where TMessage : struct;

/// <summary>
/// CushtyUI-native Code Editor with toolbar integration and lazy diff document model.
/// Built strictly on CushtyUI's official optimized code APIs (<c>TextField.LineNumbers().TextColors().TextMatches()</c>
/// and pre-tokenized <c>StyledText</c> paragraphs), with zero Avalonia, AvaloniaEdit, Mermaider, or Skia dependencies.
/// </summary>
public static partial class ForgeCodeDiffView
{
    public const string CodeEditorFieldId = "code_editor_field";

    private static int FormatRatio(int current, int total, Span<char> dest, bool truncated = false)
    {
        if (!current.TryFormat(dest, out var w1, default, CultureInfo.InvariantCulture) || w1 >= dest.Length - 2)
        {
            return 0;
        }

        dest[w1] = '/';
        if (!total.TryFormat(dest[(w1 + 1)..], out var w2, default, CultureInfo.InvariantCulture))
        {
            return 0;
        }

        var end = w1 + 1 + w2;
        if (truncated)
        {
            if (end >= dest.Length)
            {
                return 0;
            }

            dest[end++] = '+';
        }

        return end;
    }

    internal static void RenderForgeReviewAddIcon<TMessage>(
        this Ui<TMessage> ui,
        ForgePalette p,
        ElementId id,
        string label,
        float left,
        float top,
        TMessage onClick,
        bool showOnHover = false,
        int clickPart = -1) where TMessage : struct
    {
        using (var icon = ui.Row(id: id, role: Role.Button, label: label)
            .Size(24f)
            .Radius(4f)
            .Fill(p.CardBg)
            .Border(1f, p.BorderStrong)
            .HoverFill(p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .KeepsFocus()
            .ItemsCenter()
            .JustifyCenter()
            .OnClick(onClick)
            .Tooltip(label)
            .Pin(Align.Start, Align.Start, left, top))
        {
            if (clickPart >= 0)
            {
                icon.ClickPart(clickPart);
            }

            if (showOnHover)
            {
                icon.ShowOnHover();
            }

            ui.Icon(ForgeIcons.CommentAdd).Size(ForgeMetrics.IconButtonGlyphSmall).TextColor(p.TextPrimary).Decorative();
        }
    }
}
