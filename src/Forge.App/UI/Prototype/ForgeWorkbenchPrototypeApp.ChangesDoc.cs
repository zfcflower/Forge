using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private enum ChangesDocRowKind : byte
    {
        FileHeader = 0,
        BlockBar = 1,
        Fold = 2,
        Line = 3,
        SplitLine = 4,
        Image = 5,
        Markdown = 6,
    }

    private readonly record struct ChangesDocRow(
        ChangesDocRowKind Kind,
        int FileIndex,
        int LineIndex = -1,
        int LineIndexRight = -1,
        int BlockIndex = -1,
        int FoldKey = -1,
        int FoldCount = 0,
        bool FoldExpandable = false,
        string? FoldLabel = null);

    private readonly record struct ChangesDocScrollAnchor(
        ChangesDocRow Row,
        float Within,
        int OldLineNo,
        int NewLineNo,
        int RightOldLineNo,
        int RightNewLineNo);

    private sealed class ChangesDocMarkdownImage(ImageSource image)
    {
        public ImageSource Image { get; } = image;
        public long LastUsed { get; set; }
    }

    private sealed class ChangesDocFile
    {
        public required string Path { get; init; }
        public string? OldPath { get; init; }
        public required string StatusCode { get; init; }
        public required bool IsUntracked { get; init; }
        public required bool IsBinary { get; init; }
        public required bool IsImage { get; init; }
        public required bool IsMarkdown { get; init; }
        public required FileDiff Diff { get; set; }
        public required IReadOnlyList<ChangeBlock> Blocks { get; set; }
        public required string Fingerprint { get; init; }
        public required int Added { get; init; }
        public required int Removed { get; init; }
        public required ForgeDiffDocument Document { get; set; }
        public bool IsCollapsed { get; set; }
        public bool IsMarkdownPreview { get; set; } = true;
        public bool HasFullContext { get; set; }
        public bool LoadingContext { get; set; }
        public bool IsReverting { get; set; }
        public HashSet<int> ExpandedFolds { get; } = [];
        public bool MarkdownLoading { get; set; }
        public bool MarkdownLoaded { get; set; }
        public ChangesMarkdownPlan? MarkdownPlan { get; set; }
        public string MarkdownImageDirectory { get; set; } = string.Empty;
        public HashSet<int> ExpandedMarkdownFolds { get; } = [];
        public bool ImageLoading { get; set; }
        public bool ImageLoaded { get; set; }
        public int ImageLoadVersion { get; set; }
        public ImageSource? ImageBefore { get; set; }
        public ImageSource? ImageAfter { get; set; }
        public Dictionary<string, ChangesDocMarkdownImage>? MarkdownImages { get; set; }
        public string ImageBeforeCaption { get; set; } = string.Empty;
        public string ImageAfterCaption { get; set; } = string.Empty;
        public List<ReviewComment> Comments { get; } = [];
        public HashSet<long> LostComments { get; } = [];
        public bool[] BlockKept { get; set; } = [];
        public bool ViewedCached { get; set; }
        public bool CanLoadContextNow => !HasFullContext && !IsBinary && !Diff.IsTruncated;
        private string? _viewedLabel;
        public string ViewedLabel => _viewedLabel ??= "完成：" + Path;
        private string? _fileName;
        public string FileName => _fileName ??= System.IO.Path.GetFileName(Path);
        private string? _directoryPath;
        public void ReleaseMediaAndPlan()
        {
            ImageLoadVersion++;
            ImageLoading = false;
            ImageBefore?.Dispose();
            ImageBefore = null;
            ImageAfter?.Dispose();
            ImageAfter = null;
            ImageLoaded = false;
            MarkdownPlan = null;
            MarkdownLoaded = false;
            ReleaseMarkdownImages();
        }

        public void ReleaseMarkdownImages()
        {
            if (MarkdownImages is { Count: > 0 } images)
            {
                foreach (var entry in images.Values)
                {
                    entry.Image.Dispose();
                }

                images.Clear();
            }
        }

        public string DirectoryPath
        {
            get
            {
                if (_directoryPath is null)
                {
                    var trimmed = Path.TrimEnd('/', '\\');
                    var slash = trimmed.LastIndexOfAny(['/', '\\']);
                    _directoryPath = slash > 0 ? trimmed[..slash] : string.Empty;
                }

                return _directoryPath;
            }
        }
    }

    private sealed class ChangesDocumentState
    {
        public required string WorkspacePath { get; set; }
        public required string SessionId { get; set; }
        public List<ChangesDocFile> Files { get; } = [];
        public ListRows Rows { get; } = new(estimate: 22f, capacity: 256);
        public List<ChangesDocRow> RowList { get; } = [];
        public int SelectedFileIndex { get; set; } = -1;
        public bool IsSplit { get; set; }
        public bool IsSingleLayout { get; set; }
        public bool WordWrap { get; set; }
        public bool IgnoreWhitespace { get; set; }
        public bool GuideExpanded { get; set; }
        public string GuideSummary { get; set; } = string.Empty;
        public List<(string Path, string Why)> GuideSteps { get; } = [];
        public bool Loading { get; set; }
        public long Generation;
        public string Message { get; set; } = string.Empty;
        public bool MessageIsError { get; set; }
        public ForgeReviewComposerState ReviewComposer { get; } = new();
        public int ReviewSelectionStart { get; set; }
        public int ReviewSelectionEnd { get; set; }
        public ReviewCommentSide ReviewSelectionSide { get; set; } = ReviewCommentSide.Worktree;
        public int ReviewSelectionAnchorLine { get; set; }
        public string? PendingRevealPath { get; set; }
        public int PendingRevealLine { get; set; }
        public ReviewCommentSide PendingRevealSide { get; set; } = ReviewCommentSide.Worktree;
        public long PendingRevealCommentId { get; set; }
        public long ScopeVersion { get; set; }
        public int ComposerAnchorRow { get; set; } = -1;
        public bool ComposerAnchorValid { get; set; }
        public float ComposerAnchorTop { get; set; }
        public float ComposerAnchorBottom { get; set; }
        public float ComposerAnchorX { get; set; }
        public float ComposerAnchorWidth { get; set; }
        public float ComposerAnchorScrollY { get; set; }
        public bool TextSelectionActive { get; set; }
        public int TextSelectionFileIndex { get; set; } = -1;
        public ReviewCommentSide TextSelectionSide { get; set; } = ReviewCommentSide.Worktree;
        public int TextSelectionAnchorLineIndex { get; set; } = -1;
        public int TextSelectionAnchorChar { get; set; }
        public int TextSelectionStartLineIndex { get; set; } = -1;
        public int TextSelectionStartChar { get; set; }
        public int TextSelectionEndLineIndex { get; set; } = -1;
        public int TextSelectionEndChar { get; set; }

        public void ReleaseCachedMediaAndPlans()
        {
            for (var i = 0; i < Files.Count; i++)
            {
                Files[i].ReleaseMediaAndPlan();
            }
        }

        public void ReleaseMarkdownImages()
        {
            for (var i = 0; i < Files.Count; i++)
            {
                Files[i].ReleaseMarkdownImages();
            }
        }

        public void ReleaseResources()
        {
            ReleaseCachedMediaAndPlans();
            Files.Clear();
            RowList.Clear();
            Rows.Reset(0);
            SelectedFileIndex = -1;
            PendingRevealPath = null;
            PendingRevealLine = 0;
            PendingRevealCommentId = 0;
            GuideSummary = string.Empty;
            GuideSteps.Clear();
            ReviewComposer.Close();
            TextSelectionActive = false;
            ComposerAnchorValid = false;
            ComposerAnchorRow = -1;
        }
    }

    private const string ChangesDocumentTabId = "changes";
    private static readonly ElementId ChangesDocRootId = "changes_doc_root";
    private static readonly ElementId ChangesDocListId = "changes_doc_rows";

    private long _changesDocRevertSequence;
    private int _changesDocRevertConfirmFileIndex = -1;
    private string _changesDocRevertConfirmPath = string.Empty;
    private long _changesDocScopeVersion;
    private readonly PointerDrag _changesDocLineDrag = new();
    private char[] _changesDocSelectionBuffer = new char[1024];
    private bool _changesDocContextMenuOpen;
    private int _changesDocVisibleFirstRow = -1;
    private int _changesDocVisibleEndRow = -1;

    private static readonly string[] ChangesDocMarkdownExtensions = [".md", ".markdown", ".mdx"];
    private static readonly string[] ChangesDocImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp"];

    private static bool IsChangesDocMarkdownPath(string path)
    {
        var extension = Path.GetExtension(path);
        for (var i = 0; i < ChangesDocMarkdownExtensions.Length; i++)
        {
            if (string.Equals(extension, ChangesDocMarkdownExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsChangesDocImagePath(string path)
    {
        var extension = Path.GetExtension(path);
        for (var i = 0; i < ChangesDocImageExtensions.Length; i++)
        {
            if (string.Equals(extension, ChangesDocImageExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool StringEqualsPath(string a, string b) =>
        string.Equals(
            NormalizeRelativePath(a),
            NormalizeRelativePath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private string FormatChangesTabTitle() =>
        Loc.Instance.Format("changes.tab.scoped", Loc.Instance["workbench.changes"], _changedScopeLabelCache);

    private ChangesDocumentState? FindChangesDocumentState()
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (_previewTabs[i].Changes is { } state)
            {
                return state;
            }
        }

        return null;
    }

    private ChangesDocumentState? ActiveChangesDocumentState() => ContextPreviewTab?.Changes;

    private bool IsChangesDocumentCurrent(ChangesDocumentState state)
    {
        return _activeLiveSession is { } session
            && string.Equals(session.Id, state.SessionId, StringComparison.Ordinal)
            && string.Equals(session.WorkspacePath, state.WorkspacePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && state.ScopeVersion == _changesDocScopeVersion;
    }

    private void OpenChangesDocumentTab(
        string? revealPath = null,
        int revealLine = 0,
        ReviewCommentSide revealSide = ReviewCommentSide.Worktree,
        long revealCommentId = 0)
    {
        var existing = _previewTabs.FindIndex(static t => t.Changes is not null);
        if (existing >= 0 && _previewTabs[existing].Changes is { } existingState)
        {
            SelectPreviewTabIndex(existing);
            if (!string.IsNullOrEmpty(revealPath))
            {
                existingState.PendingRevealPath = NormalizeRelativePath(revealPath);
                existingState.PendingRevealLine = revealLine;
                existingState.PendingRevealSide = revealSide;
                existingState.PendingRevealCommentId = revealCommentId;
            }

            if (IsChangesDocumentCurrent(existingState))
            {
                ApplyPendingChangesDocReveal(existingState);
            }
            else
            {
                StartLoadChangesDocument(existingState, preserveState: true);
            }

            return;
        }

        if (_activeLiveSession is null)
        {
            _statusMessage = Loc.Instance["changes.noSession"];
            return;
        }

        var state = new ChangesDocumentState
        {
            WorkspacePath = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty,
            SessionId = _activeLiveSession?.Id ?? string.Empty,
            ScopeVersion = _changesDocScopeVersion,
            PendingRevealPath = string.IsNullOrEmpty(revealPath) ? null : NormalizeRelativePath(revealPath),
            PendingRevealLine = revealLine,
            PendingRevealSide = revealSide,
            PendingRevealCommentId = revealCommentId,
        };

        var tab = new PreviewTabState
        {
            Id = ChangesDocumentTabId,
            Title = FormatChangesTabTitle(),
            IsChangesTab = true,
            Changes = state,
            DragKey = _nextPreviewDragKey++,
        };
        _previewTabs.Add(tab);
        SelectPreviewTabIndex(_previewTabs.Count - 1);
        StartLoadChangesDocument(state, preserveState: false);
    }

    private void ReloadChangesDocumentForScopeIfOpen()
    {
        _changesDocScopeVersion++;
        var state = FindChangesDocumentState();
        var title = FormatChangesTabTitle();
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (_previewTabs[i].Changes is not null)
            {
                _previewTabs[i].Title = title;
            }
        }

        if (state is null)
        {
            return;
        }

        StartLoadChangesDocument(state, preserveState: true);
    }

    private void StartLoadChangesDocument(ChangesDocumentState state, bool preserveState)
    {
        var generation = Interlocked.Increment(ref state.Generation);
        state.ScopeVersion = _changesDocScopeVersion;
        var selectedPath = state.SelectedFileIndex >= 0 && state.SelectedFileIndex < state.Files.Count
            ? state.Files[state.SelectedFileIndex].Path
            : state.PendingRevealPath;
        if (_activeLiveSession is { } liveSession)
        {
            if (!string.Equals(state.SessionId, liveSession.Id, StringComparison.Ordinal)
                || !string.Equals(state.WorkspacePath, liveSession.WorkspacePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                // Session switched while the fixed changes tab stayed open: clear and reload against the active session.
                state.WorkspacePath = liveSession.WorkspacePath;
                state.SessionId = liveSession.Id;
                state.ReleaseResources();
                selectedPath = null;
            }
        }

        if (_backend is not { } backend || _activeLiveSession is not { } session)
        {
            state.Loading = false;
            state.ReleaseResources();
            state.Message = Loc.Instance["changes.noSession"];
            state.MessageIsError = false;
            return;
        }

        var workspace = session.WorkspacePath;
        var sessionId = session.Id;
        var fromRef = _scopeFromRef;
        var toRef = _scopeToRef;
        var includeUntracked = _scopeIncludeUntracked;
        var ignoreWhitespace = state.IgnoreWhitespace;
        state.Loading = true;
        state.Message = string.Empty;
        state.MessageIsError = false;
        _ = Task.Run(async () =>
        {
            var snapshot = await backend
                .LoadChangesDocumentFilesAsync(workspace, fromRef, toRef, includeUntracked, ignoreWhitespace)
                .ConfigureAwait(false);
            var guide = await backend.LoadLatestReviewGuideAsync(workspace, sessionId).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                if (generation != Interlocked.Read(ref state.Generation)
                    || !IsTabStillOpen(state)
                    || _activeLiveSession?.Id != sessionId
                    || !string.Equals(_activeLiveSession.WorkspacePath, workspace, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    return;
                }

                ApplyChangesDocumentSnapshot(state, snapshot, guide, selectedPath, preserveState);
            });
        });
    }

    private bool IsTabStillOpen(ChangesDocumentState state)
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (ReferenceEquals(_previewTabs[i].Changes, state))
            {
                return true;
            }
        }

        return false;
    }

    private void ApplyChangesDocumentSnapshot(
        ChangesDocumentState state,
        ForgeChangesDocumentSnapshot snapshot,
        StoredReviewGuide? guide,
        string? selectedPath,
        bool preserveState)
    {
        ClearChangesDocTextSelection(state, clearReviewSelection: true);
        var previous = new Dictionary<string, ChangesDocFile>(StringComparer.OrdinalIgnoreCase);
        if (preserveState)
        {
            for (var i = 0; i < state.Files.Count; i++)
            {
                previous[state.Files[i].Path] = state.Files[i];
            }

            if (state.SelectedFileIndex >= 0 && state.SelectedFileIndex < state.Files.Count)
            {
                selectedPath = state.Files[state.SelectedFileIndex].Path;
            }
        }

        for (var i = 0; i < state.Files.Count; i++)
        {
            state.Files[i].ReleaseMediaAndPlan();
        }

        state.Files.Clear();
        for (var i = 0; i < snapshot.Files.Count; i++)
        {
            var file = snapshot.Files[i];
            var markdown = IsChangesDocMarkdownPath(file.Path);
            var image = IsChangesDocImagePath(file.Path);
            var document = ForgeDiffDocument.FromFileDiff(file.Diff, file.Path);
            var entry = new ChangesDocFile
            {
                Path = file.Path,
                OldPath = file.OldPath,
                StatusCode = file.StatusCode,
                IsUntracked = file.IsUntracked,
                IsBinary = file.IsBinary,
                IsImage = image,
                IsMarkdown = markdown,
                Diff = file.Diff,
                Blocks = file.Blocks,
                Fingerprint = file.Fingerprint,
                Added = file.Added,
                Removed = file.Removed,
                Document = document,
                HasFullContext = !file.IsBinary
                    && !file.Diff.IsTruncated
                    && file.Diff.Status is FileDiffStatus.Added or FileDiffStatus.Deleted,
            };
            if (previous.TryGetValue(file.Path, out var old) && string.Equals(old.Fingerprint, file.Fingerprint, StringComparison.Ordinal))
            {
                entry.IsCollapsed = old.IsCollapsed;
                entry.IsMarkdownPreview = old.IsMarkdownPreview;
                entry.HasFullContext = old.HasFullContext;
                foreach (var key in old.ExpandedFolds)
                {
                    entry.ExpandedFolds.Add(key);
                }
            }

            state.Files.Add(entry);
        }

        state.Loading = false;
        state.Message = snapshot.Error ?? string.Empty;
        state.MessageIsError = snapshot.Error is { Length: > 0 };
        state.GuideSummary = guide?.Guide.Summary ?? string.Empty;
        state.GuideSteps.Clear();
        if (guide is not null)
        {
            for (var i = 0; i < guide.Guide.ReadingOrder.Count; i++)
            {
                var step = guide.Guide.ReadingOrder[i];
                state.GuideSteps.Add((step.Path, step.Why));
            }
        }

        RefreshChangesDocMarksForState(state);
        RefreshChangesDocComments(state);
        SelectChangesDocPath(state, selectedPath);
        RebuildChangesDocRows(state);
        ApplyPendingChangesDocReveal(state);
        if (state.Files.Count > 0 && state.SelectedFileIndex < 0)
        {
            SelectChangesDocFile(state, 0, scroll: false);
        }

        ValidateSurfaceComposers();
    }

    private void RefreshChangesDocComments(ChangesDocumentState state)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (var i = 0; i < state.Files.Count; i++)
        {
            var file = state.Files[i];
            file.Comments.Clear();
            file.LostComments.Clear();
            var path = NormalizeRelativePath(file.Path);
            DiffAnchorResolver? resolver = null;
            for (var c = 0; c < _reviewCommentsRaw.Count; c++)
            {
                var comment = _reviewCommentsRaw[c];
                if (comment.IsReviewLevel || comment.Region is not null)
                {
                    continue;
                }

                if (!string.Equals(NormalizeRelativePath(comment.FilePath), path, comparison))
                {
                    continue;
                }

                var resolved = comment;
                var lost = false;
                if (comment.Side == ReviewCommentSide.Worktree)
                {
                    if (comment.Anchor is { } anchor)
                    {
                        resolver ??= new DiffAnchorResolver(file.Diff);
                        var match = resolver.Resolve(anchor);
                        if (match is { State: DiffAnchorState.Exact or DiffAnchorState.Moved, NewCount: >= 1 })
                        {
                            resolved = comment with
                            {
                                NewLineStart = match.NewStart,
                                NewLineEnd = match.NewStart + match.NewCount - 1,
                            };
                        }
                        else
                        {
                            lost = true;
                        }
                    }
                    else
                    {
                        lost = true;
                    }
                }
                else
                {
                    lost = !ChangesDocHasLine(file, comment.NewLineStart, ReviewCommentSide.Base);
                }

                file.Comments.Add(resolved);
                if (lost)
                {
                    file.LostComments.Add(comment.Id);
                }
            }

            file.Comments.Sort(static (a, b) =>
            {
                var byStart = a.NewLineStart.CompareTo(b.NewLineStart);
                if (byStart != 0)
                {
                    return byStart;
                }

                var bySide = a.Side.CompareTo(b.Side);
                return bySide != 0 ? bySide : a.Id.CompareTo(b.Id);
            });
        }
    }

    private static bool ChangesDocHasLine(ChangesDocFile file, int lineNo, ReviewCommentSide side)
    {
        if (lineNo <= 0)
        {
            return false;
        }

        for (var i = 0; i < file.Document.Lines.Count; i++)
        {
            var line = file.Document.Lines[i];
            if (side == ReviewCommentSide.Base ? line.OldLineNo == lineNo : line.NewLineNo == lineNo)
            {
                return true;
            }
        }

        return false;
    }

    private void RefreshOpenChangesDocComments()
    {
        var state = FindChangesDocumentState();
        if (state is not null)
        {
            RefreshChangesDocComments(state);
            ValidateSurfaceComposers();
        }
    }

    private static void SelectChangesDocPath(ChangesDocumentState state, string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            state.SelectedFileIndex = state.Files.Count > 0 ? 0 : -1;
            return;
        }

        for (var i = 0; i < state.Files.Count; i++)
        {
            if (StringEqualsPath(state.Files[i].Path, path))
            {
                state.SelectedFileIndex = i;
                return;
            }
        }

        state.SelectedFileIndex = state.Files.Count > 0 ? 0 : -1;
    }

    private void ApplyPendingChangesDocReveal(ChangesDocumentState state)
    {
        if (state.PendingRevealPath is { Length: > 0 } path && state.Files.Count > 0)
        {
            var found = -1;
            for (var i = 0; i < state.Files.Count; i++)
            {
                if (StringEqualsPath(state.Files[i].Path, path))
                {
                    found = i;
                    break;
                }
            }

            if (found < 0)
            {
                state.PendingRevealPath = null;
                return;
            }

            state.SelectedFileIndex = found;
            var revealLine = state.PendingRevealLine;
            var revealSide = state.PendingRevealSide;
            var revealCommentId = state.PendingRevealCommentId;
            if (revealSide == ReviewCommentSide.Base)
            {
                state.IsSplit = true;
            }

            ClearChangesDocTextSelection(state, clearReviewSelection: true);
            if (revealLine > 0)
            {
                SelectChangesDocLine(state, found, revealLine, revealSide);
            }

            if (revealCommentId > 0)
            {
                var comment = FindReviewCommentById(revealCommentId);
                if (comment is not null)
                {
                    RevealReviewCommentInChangesDoc(state, comment);
                }
            }

            RevealChangedTreeFile(state.Files[found].Path);
            RebuildChangesDocRows(state);
            if (revealLine > 0)
            {
                ScrollChangesDocToLine(state, found, revealLine, revealSide);
            }
            else
            {
                ScrollChangesDocToFile(state, found);
            }

            state.PendingRevealPath = null;
            state.PendingRevealLine = 0;
            state.PendingRevealCommentId = 0;
            state.PendingRevealSide = ReviewCommentSide.Worktree;
        }
        else if (state.PendingRevealCommentId > 0)
        {
            var comment = FindReviewCommentById(state.PendingRevealCommentId);
            if (comment is not null)
            {
                RevealReviewCommentInChangesDoc(state, comment);
            }

            state.PendingRevealCommentId = 0;
        }
        else if (state.Files.Count > 0 && (state.SelectedFileIndex < 0 || state.SelectedFileIndex >= state.Files.Count))
        {
            state.SelectedFileIndex = 0;
            ScrollChangesDocToFile(state, 0);
        }
    }

    private void ScrollChangesDocToFile(ChangesDocumentState state, int fileIndex)
    {
        for (var i = 0; i < state.RowList.Count; i++)
        {
            var row = state.RowList[i];
            if (row.Kind == ChangesDocRowKind.FileHeader && row.FileIndex == fileIndex)
            {
                ScrollToRow(ChangesDocListId, i);
                return;
            }
        }
    }

    private void ScrollChangesDocToLine(ChangesDocumentState state, int fileIndex, int lineNo, ReviewCommentSide side)
    {
        if (fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[fileIndex];
        for (var i = 0; i < state.RowList.Count; i++)
        {
            var row = state.RowList[i];
            if (row.FileIndex != fileIndex
                || row.Kind is not (ChangesDocRowKind.Line or ChangesDocRowKind.SplitLine))
            {
                continue;
            }

            if (MatchesChangesDocRowLine(file, row, lineNo, side))
            {
                ScrollToRow(ChangesDocListId, i);
                return;
            }
        }

        for (var i = 0; i < state.RowList.Count; i++)
        {
            var row = state.RowList[i];
            if (row.FileIndex == fileIndex && row.Kind == ChangesDocRowKind.BlockBar)
            {
                ScrollToRow(ChangesDocListId, i);
                return;
            }
        }

        ScrollChangesDocToFile(state, fileIndex);
    }

    private static bool MatchesChangesDocRowLine(ChangesDocFile file, ChangesDocRow row, int lineNo, ReviewCommentSide side)
    {
        if (row.Kind == ChangesDocRowKind.Line)
        {
            var line = row.LineIndex >= 0 && row.LineIndex < file.Document.Lines.Count ? file.Document.Lines[row.LineIndex] : null;
            return line is not null && (side == ReviewCommentSide.Base ? line.OldLineNo == lineNo : line.NewLineNo == lineNo);
        }

        var left = row.LineIndex >= 0 && row.LineIndex < file.Document.Lines.Count ? file.Document.Lines[row.LineIndex] : null;
        var right = row.LineIndexRight >= 0 && row.LineIndexRight < file.Document.Lines.Count ? file.Document.Lines[row.LineIndexRight] : null;
        return side == ReviewCommentSide.Base
            ? left is not null && left.OldLineNo == lineNo
            : right is not null && right.NewLineNo == lineNo;
    }

    private static void RebuildChangesDocRows(ChangesDocumentState state, ChangesDocScrollAnchor? scrollAnchor = null)
    {
        state.RowList.Clear();
        if (state.IsSingleLayout && state.Files.Count > 0 && (state.SelectedFileIndex < 0 || state.SelectedFileIndex >= state.Files.Count))
        {
            state.SelectedFileIndex = 0;
        }

        for (var f = 0; f < state.Files.Count; f++)
        {
            if (state.IsSingleLayout && f != state.SelectedFileIndex)
            {
                continue;
            }

            var file = state.Files[f];
            state.RowList.Add(new ChangesDocRow(ChangesDocRowKind.FileHeader, f));
            if (file.IsCollapsed)
            {
                continue;
            }

            if (file.IsImage)
            {
                state.RowList.Add(new ChangesDocRow(ChangesDocRowKind.Image, f));
                continue;
            }

            if (file.IsMarkdown && file.IsMarkdownPreview)
            {
                state.RowList.Add(new ChangesDocRow(ChangesDocRowKind.Markdown, f));
                continue;
            }

            var diff = file.Diff;
            var doc = file.Document;
            var blockIndex = 0;
            var prevLast = 0;
            for (var h = 0; h < diff.Hunks.Count && h < doc.Hunks.Count; h++)
            {
                var hunk = diff.Hunks[h];
                var first = hunk.NewCount == 0 ? hunk.NewStart + 1 : hunk.NewStart;
                var gap = first - prevLast - 1;
                if (gap > 0)
                {
                    state.RowList.Add(new ChangesDocRow(
                        ChangesDocRowKind.Fold,
                        f,
                        FoldKey: prevLast + 1,
                        FoldCount: gap,
                        FoldExpandable: file.CanLoadContextNow,
                        FoldLabel: Loc.Instance.Format("changes.diff.unmodified", gap)));
                }

                prevLast = hunk.NewCount == 0 ? hunk.NewStart : hunk.NewEnd;
                var docHunk = doc.Hunks[h];
                var start = docHunk.StartLineIndex + 1;
                var end = Math.Min(doc.Lines.Count, docHunk.StartLineIndex + docHunk.LineCount);
                var i = start;
                var seenChange = false;
                while (i < end)
                {
                    if (doc.Lines[i].Kind == ForgeDiffLineKind.Context)
                    {
                        var runStart = i;
                        while (i < end && doc.Lines[i].Kind == ForgeDiffLineKind.Context)
                        {
                            i++;
                        }

                        var head = seenChange ? 3 : 0;
                        var tail = i < end ? 3 : 0;
                        var hidden = (i - runStart) - head - tail;
                        var key = hidden > 0 ? doc.Lines[runStart + head].NewLineNo : -1;
                        if (key > 0)
                        {
                            for (var k = runStart; k < runStart + head; k++)
                            {
                                AddChangesDocContextRow(state, f, k);
                            }

                            var expanded = file.ExpandedFolds.Contains(key);
                            state.RowList.Add(new ChangesDocRow(
                                ChangesDocRowKind.Fold,
                                f,
                                FoldKey: key,
                                FoldCount: hidden,
                                FoldExpandable: true,
                                FoldLabel: Loc.Instance.Format("changes.diff.unmodified", hidden)));
                            if (expanded)
                            {
                                for (var k = runStart + head; k < i - tail; k++)
                                {
                                    AddChangesDocContextRow(state, f, k);
                                }
                            }

                            for (var k = i - tail; k < i; k++)
                            {
                                AddChangesDocContextRow(state, f, k);
                            }

                            continue;
                        }

                        for (var k = runStart; k < i; k++)
                        {
                            AddChangesDocContextRow(state, f, k);
                        }

                        continue;
                    }

                    seenChange = true;
                    var removed = new List<int>();
                    var added = new List<int>();
                    while (i < end && doc.Lines[i].Kind != ForgeDiffLineKind.Context)
                    {
                        if (doc.Lines[i].Kind == ForgeDiffLineKind.Removed)
                        {
                            removed.Add(i);
                        }
                        else
                        {
                            added.Add(i);
                        }

                        i++;
                    }

                    state.RowList.Add(new ChangesDocRow(ChangesDocRowKind.BlockBar, f, BlockIndex: blockIndex));
                    if (state.IsSplit)
                    {
                        var rows = Math.Max(removed.Count, added.Count);
                        for (var k = 0; k < rows; k++)
                        {
                            state.RowList.Add(new ChangesDocRow(
                                ChangesDocRowKind.SplitLine,
                                f,
                                LineIndex: k < removed.Count ? removed[k] : -1,
                                LineIndexRight: k < added.Count ? added[k] : -1,
                                BlockIndex: blockIndex));
                        }
                    }
                    else
                    {
                        for (var k = 0; k < removed.Count; k++)
                        {
                            AddChangesDocLineRow(state, f, removed[k], blockIndex);
                        }

                        for (var k = 0; k < added.Count; k++)
                        {
                            AddChangesDocLineRow(state, f, added[k], blockIndex);
                        }
                    }

                    blockIndex++;
                }
            }
        }

        state.Rows.Reset(state.RowList.Count);
        if (scrollAnchor is { } anchor)
        {
            RestoreChangesDocScrollAnchor(state, anchor);
        }
    }

    private static void ResetChangesDocRowsPreservingTop(ChangesDocumentState state)
    {
        var topRow = state.RowList.Count > 0 ? Math.Clamp(state.Rows.TopRow, 0, state.RowList.Count - 1) : 0;
        var topWithin = MathF.Max(0f, state.Rows.TopWithin);
        state.Rows.Reset(state.RowList.Count);
        if (state.RowList.Count > 0)
        {
            state.Rows.ShowAtTop(topRow, topWithin);
        }
    }

    private static ChangesDocScrollAnchor? CaptureChangesDocScrollAnchor(ChangesDocumentState state)
    {
        if (state.RowList.Count == 0 || state.Rows.Count != state.RowList.Count)
        {
            return null;
        }

        var top = Math.Clamp(state.Rows.TopRow, 0, state.RowList.Count - 1);
        var row = state.RowList[top];
        var oldNo = 0;
        var newNo = 0;
        var rightOldNo = 0;
        var rightNewNo = 0;
        if ((uint)row.FileIndex < (uint)state.Files.Count)
        {
            var lines = state.Files[row.FileIndex].Document.Lines;
            if (row.Kind == ChangesDocRowKind.Line && (uint)row.LineIndex < (uint)lines.Count)
            {
                oldNo = lines[row.LineIndex].OldLineNo;
                newNo = lines[row.LineIndex].NewLineNo;
            }
            else if (row.Kind == ChangesDocRowKind.SplitLine)
            {
                if ((uint)row.LineIndex < (uint)lines.Count)
                {
                    oldNo = lines[row.LineIndex].OldLineNo;
                    newNo = lines[row.LineIndex].NewLineNo;
                }

                if ((uint)row.LineIndexRight < (uint)lines.Count)
                {
                    rightOldNo = lines[row.LineIndexRight].OldLineNo;
                    rightNewNo = lines[row.LineIndexRight].NewLineNo;
                }
            }
        }

        return new ChangesDocScrollAnchor(
            row,
            MathF.Max(0f, state.Rows.TopWithin),
            oldNo,
            newNo,
            rightOldNo,
            rightNewNo);
    }

    private static void RestoreChangesDocScrollAnchor(ChangesDocumentState state, ChangesDocScrollAnchor anchor)
    {
        for (var i = 0; i < state.RowList.Count; i++)
        {
            var row = state.RowList[i];
            if (row.FileIndex != anchor.Row.FileIndex || row.Kind != anchor.Row.Kind)
            {
                continue;
            }

            var matches = row.Kind switch
            {
                ChangesDocRowKind.FileHeader or ChangesDocRowKind.Image or ChangesDocRowKind.Markdown => true,
                ChangesDocRowKind.BlockBar => row.BlockIndex == anchor.Row.BlockIndex,
                ChangesDocRowKind.Fold => row.FoldKey == anchor.Row.FoldKey,
                ChangesDocRowKind.Line => MatchesChangesDocAnchorLine(
                    state.Files[row.FileIndex].Document.Lines,
                    row.LineIndex,
                    anchor.OldLineNo,
                    anchor.NewLineNo),
                ChangesDocRowKind.SplitLine => MatchesChangesDocAnchorSplitLine(
                    state.Files[row.FileIndex].Document.Lines,
                    row,
                    anchor),
                _ => false,
            };
            if (matches)
            {
                state.Rows.ShowAtTop(i, anchor.Within);
                return;
            }
        }

        if (anchor.Row.Kind == ChangesDocRowKind.Fold)
        {
            for (var i = 0; i < state.RowList.Count; i++)
            {
                var row = state.RowList[i];
                if (row.FileIndex == anchor.Row.FileIndex
                    && RowMatchesNewLine(state.Files[row.FileIndex].Document.Lines, row, anchor.Row.FoldKey))
                {
                    state.Rows.ShowAtTop(i, anchor.Within);
                    return;
                }
            }
        }
        else if (anchor.Row.Kind is ChangesDocRowKind.Line or ChangesDocRowKind.SplitLine)
        {
            var newLineNo = anchor.Row.Kind == ChangesDocRowKind.SplitLine ? anchor.RightNewLineNo : anchor.NewLineNo;
            if (newLineNo > 0)
            {
                for (var i = 0; i < state.RowList.Count; i++)
                {
                    var row = state.RowList[i];
                    if (row.FileIndex == anchor.Row.FileIndex
                        && row.Kind == ChangesDocRowKind.Fold
                        && newLineNo >= row.FoldKey
                        && newLineNo < row.FoldKey + row.FoldCount)
                    {
                        state.Rows.ShowAtTop(i, anchor.Within);
                        return;
                    }
                }
            }
        }
    }

    private static bool RowMatchesNewLine(IReadOnlyList<ForgeDiffLine> lines, ChangesDocRow row, int newLineNo)
    {
        if (row.Kind == ChangesDocRowKind.Line)
        {
            return (uint)row.LineIndex < (uint)lines.Count && lines[row.LineIndex].NewLineNo == newLineNo;
        }

        if (row.Kind == ChangesDocRowKind.SplitLine)
        {
            if ((uint)row.LineIndexRight < (uint)lines.Count && lines[row.LineIndexRight].NewLineNo == newLineNo)
            {
                return true;
            }

            return row.LineIndexRight < 0
                && (uint)row.LineIndex < (uint)lines.Count
                && lines[row.LineIndex].NewLineNo == newLineNo;
        }

        return false;
    }

    private static bool MatchesChangesDocAnchorLine(
        IReadOnlyList<ForgeDiffLine> lines,
        int lineIndex,
        int oldLineNo,
        int newLineNo)
    {
        if ((uint)lineIndex >= (uint)lines.Count)
        {
            return false;
        }

        var line = lines[lineIndex];
        return line.OldLineNo == oldLineNo && line.NewLineNo == newLineNo;
    }

    private static bool MatchesChangesDocAnchorSplitLine(
        IReadOnlyList<ForgeDiffLine> lines,
        ChangesDocRow row,
        ChangesDocScrollAnchor anchor)
    {
        var leftMatches = anchor.OldLineNo == 0 && anchor.NewLineNo == 0
            ? row.LineIndex < 0
            : MatchesChangesDocAnchorLine(lines, row.LineIndex, anchor.OldLineNo, anchor.NewLineNo);
        if (!leftMatches)
        {
            return false;
        }

        return anchor.RightOldLineNo == 0 && anchor.RightNewLineNo == 0
            ? row.LineIndexRight < 0
            : MatchesChangesDocAnchorLine(lines, row.LineIndexRight, anchor.RightOldLineNo, anchor.RightNewLineNo);
    }

    private static void AddChangesDocLineRow(ChangesDocumentState state, int fileIndex, int lineIndex, int blockIndex)
    {
        state.RowList.Add(new ChangesDocRow(ChangesDocRowKind.Line, fileIndex, LineIndex: lineIndex, BlockIndex: blockIndex));
    }

    private static void AddChangesDocContextRow(ChangesDocumentState state, int fileIndex, int lineIndex)
    {
        state.RowList.Add(state.IsSplit
            ? new ChangesDocRow(ChangesDocRowKind.SplitLine, fileIndex, LineIndex: lineIndex, LineIndexRight: lineIndex)
            : new ChangesDocRow(ChangesDocRowKind.Line, fileIndex, LineIndex: lineIndex));
    }

    private void RenderChangesDocument(Ui<Command> ui, ForgePalette p, ChangesDocumentState state)
    {
        EnsureChangesDocSync(state);
        using (ui.Column(id: ChangesDocRootId).Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
        {
            RenderChangesDocTopBand(ui, p, state);
            if (state.Message.Length > 0)
            {
                ui.Text(state.Message)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(state.MessageIsError ? p.StatusError : p.TextSecondary)
                    .Wrap()
                    .Pad(new Edges(12f, 6f, 12f, 6f));
            }

            RenderChangesDocGuide(ui, p, state);

            if (state.Loading && state.Files.Count == 0)
            {
                ui.Text(Loc.Instance["review.panel.loading"])
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextMuted)
                    .Pad(new Edges(12f, 12f, 12f, 12f));
            }
            else if (state.Files.Count == 0)
            {
                if (state.Message.Length == 0)
                {
                    ui.Text(Loc.Instance["changes.noChanges"])
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .TextColor(p.TextMuted)
                        .Pad(new Edges(12f, 12f, 12f, 12f));
                }
            }
            else
            {
                using (var list = ui.Column(id: ChangesDocListId, label: Loc.Instance["changes.rows.name"])
                    .Grow()
                    .MinHeight(0f)
                    .MinWidth(0f)
                    .Gap(0f)
                    .Focusable(true)
                    .FocusRing(false)
                    .OnKey(Keys.C, KeyModifiers.Ctrl, ChangesDocCopyTextSelectionCommand)
                    .OnKey(Keys.A, KeyModifiers.Ctrl, SelectAllChangesDocTextCommand)
                    .OnKey(Keys.Escape, ClearChangesDocTextSelectionCommand)
                    .Scrollbars(ForgeMetrics.ScrollBarSize, true)
                    .Virtualize(state.Rows, ChangesDocEdgesCommand)
                    .OnContextMenu(OpenChangesDocContextMenuCommand))
                {
                    if (state.ReviewComposer.IsOpen)
                    {
                        list.OnScroll(ChangesDocScrolledCommand);
                    }

                    var window = list.RowsOnScreen;
                    var end = Math.Min(window.End, state.RowList.Count);
                    _changesDocVisibleFirstRow = window.First;
                    _changesDocVisibleEndRow = end - 1;
                    for (var rowIndex = window.First; rowIndex < end; rowIndex++)
                    {
                        RenderChangesDocRow(ui, p, state, rowIndex, state.RowList[rowIndex]);
                    }
                }
            }

            RenderChangesDocFooter(ui, p, state);
            RenderChangesDocSelectionAddIcon(ui, p, state);
            RenderChangesDocComposerOverlay(ui, state);
            RenderChangesDocContextMenu(ui, state);
        }
    }

    private void RenderChangesDocContextMenu(Ui<Command> ui, ChangesDocumentState state)
    {
        if (!_changesDocContextMenuOpen)
        {
            return;
        }

        using (ui.ForgeContextMenu(DismissChangesDocContextMenuCommand, minWidth: 168f, maxWidth: 240f, id: "changes_doc_context_menu"))
        {
            ui.ForgeMenuRow(
                Loc.Instance["chat.selection.copy"],
                CopyChangesDocMenuSelectionCommand,
                icon: ForgeIcons.Copy,
                shortcut: "Ctrl+C",
                disabled: !state.TextSelectionActive);
            ui.ForgeMenuRow(
                Loc.Instance["chat.selection.selectAll"],
                SelectAllChangesDocMenuCommand,
                icon: ForgeIcons.Text,
                shortcut: "Ctrl+A",
                disabled: state.Files.Count == 0);
        }
    }

    private void EnsureChangesDocSync(ChangesDocumentState state)
    {
        if (!IsChangesDocumentCurrent(state) && !state.Loading)
        {
            StartLoadChangesDocument(state, preserveState: true);
        }
    }

    private void ReloadChangesDocGuide()
    {
        var state = FindChangesDocumentState();
        if (state is null || _backend is not { } backend || _activeLiveSession is not { } session)
        {
            return;
        }

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(state.SessionId, session.Id, StringComparison.Ordinal)
            || !string.Equals(state.WorkspacePath, session.WorkspacePath, pathComparison))
        {
            return;
        }

        var sessionId = session.Id;
        var workspace = session.WorkspacePath;
        _ = Task.Run(async () =>
        {
            var guide = await backend.LoadLatestReviewGuideAsync(workspace, sessionId).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                if (!IsTabStillOpen(state) || !ReviewContextMatches(workspace, sessionId))
                {
                    return;
                }

                state.GuideSummary = guide?.Guide.Summary ?? string.Empty;
                state.GuideSteps.Clear();
                if (guide is not null)
                {
                    for (var i = 0; i < guide.Guide.ReadingOrder.Count; i++)
                    {
                        var step = guide.Guide.ReadingOrder[i];
                        state.GuideSteps.Add((step.Path, step.Why));
                    }
                }
            });
        });
    }

    private void RenderChangesDocTopBand(Ui<Command> ui, ForgePalette p, ChangesDocumentState state)
    {
        var totalAdded = 0;
        var totalRemoved = 0;
        var completed = 0;
        for (var i = 0; i < state.Files.Count; i++)
        {
            totalAdded += state.Files[i].Added;
            totalRemoved += state.Files[i].Removed;
            if (IsChangesDocViewed(state.Files[i]))
            {
                completed++;
            }
        }

        using (ui.Row(id: "changes_doc_top_band")
            .FillWidth()
            .Height(ForgeMetrics.BandHeight)
            .Pad(new Edges(8f, 0f, 8f, 0f))
            .Gap(6f)
            .Fill(p.PanelBand)
            .BorderBottom(1f, p.Border)
            .ItemsCenter())
        {
            ui.Text(_changedScopeLabelCache)
                .FontSize(ForgeMetrics.FontSizeSm)
                .UiBold()
                .TextColor(p.TextPrimary)
                .Shrink()
                .MinWidth(0f)
                .Ellipsis();
            if (_changedScopeMode == ChangedScopeMode.AllChanges)
            {
                ui.Text(_compareBranchLabelCache)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextMuted)
                    .Shrink()
                    .MinWidth(0f)
                    .Ellipsis();
            }

            ui.Text($" {state.Files.Count} 个文件")
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted)
                .Shrink()
                .Ellipsis();
            ui.Text($"+{totalAdded}")
                .Font(ForgeFonts.Code)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.StatusSuccess);
            ui.Text($"−{totalRemoved}")
                .Font(ForgeFonts.Code)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.StatusError);
            ui.Text($"完成 {completed}/{state.Files.Count}")
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted)
                .Shrink()
                .Ellipsis();

            ui.Spacer();

            using (ui.Row().Gap(ForgeMetrics.IconButtonGapSmall).ItemsCenter())
            {
                ui.ForgeIconButton(
                    ForgeIcons.ChevronUp,
                    Loc.Instance["changes.previousFile"],
                    ChangesDocPrevFileCommand,
                    size: ForgeIconButtonSize.Small,
                    disabled: state.Files.Count == 0,
                    tooltip: Loc.Instance["changes.previousFile"],
                    id: "changes_doc_prev_file");
                ui.ForgeIconButton(
                    ForgeIcons.ChevronDown,
                    Loc.Instance["changes.nextFile"],
                    ChangesDocNextFileCommand,
                    size: ForgeIconButtonSize.Small,
                    disabled: state.Files.Count == 0,
                    tooltip: Loc.Instance["changes.nextFile"],
                    id: "changes_doc_next_file");
                ui.ForgeIconButton(
                    ForgeIcons.Wrap,
                    Loc.Instance["changes.review.wrap"],
                    ChangesDocToggleWrapCommand,
                    size: ForgeIconButtonSize.Small,
                    isActive: state.WordWrap,
                    tooltip: Loc.Instance["changes.review.wrap"],
                    id: "changes_doc_wrap");
            }
            ui.ForgeButton(
                Loc.Instance["changes.review.whitespace"],
                ChangesDocToggleWhitespaceCommand,
                tier: state.IgnoreWhitespace ? ForgeButtonTier.Tinted : ForgeButtonTier.Flat,
                size: ForgeButtonSize.Compact,
                tooltip: Loc.Instance["changes.review.whitespace"],
                id: "changes_doc_whitespace");
            using (ui.Row().Height(28f).Pad(2f).Gap(ForgeMetrics.IconButtonGapSmall).Radius(ForgeMetrics.RadiusButton + 1f).Fill(p.SurfaceSubtle).Border(1f, p.Border).ItemsCenter())
            {
                RenderChangesDocSegmentedIcon(
                    ui,
                    p,
                    ForgeIcons.ArrowMaximizeVertical,
                    Loc.Instance["changes.review.stacked"],
                    !state.IsSingleLayout,
                    ChangesDocSetStackedCommand,
                    "changes_doc_layout_stacked");
                RenderChangesDocSegmentedIcon(
                    ui,
                    p,
                    ForgeIcons.ArrowMinimizeVertical,
                    Loc.Instance["changes.review.single"],
                    state.IsSingleLayout,
                    ChangesDocSetSingleCommand,
                    "changes_doc_layout_single");
            }
            using (ui.Row().Height(28f).Pad(2f).Gap(ForgeMetrics.IconButtonGapSmall).Radius(ForgeMetrics.RadiusButton + 1f).Fill(p.SurfaceSubtle).Border(1f, p.Border).ItemsCenter())
            {
                RenderChangesDocSegmentedIcon(
                    ui,
                    p,
                    ForgeIcons.DiffSplit,
                    Loc.Instance["changes.review.split"],
                    state.IsSplit,
                    ChangesDocSetSplitCommand,
                    "changes_doc_mode_split");
                RenderChangesDocSegmentedIcon(
                    ui,
                    p,
                    ForgeIcons.DiffInline,
                    Loc.Instance["changes.review.inline"],
                    !state.IsSplit,
                    ChangesDocSetInlineCommand,
                    "changes_doc_mode_inline");
            }
        }
    }

    private static void RenderChangesDocSegmentedIcon(
        Ui<Command> ui,
        ForgePalette p,
        VectorPath icon,
        string label,
        bool selected,
        Command onClick,
        ElementId id)
    {
        var fg = selected ? p.TextPrimary : p.TextSecondary;
        var button = ui.Row(id: id, role: Role.Button, label: label)
            .Width(28f)
            .Height(24f)
            .Radius(ForgeMetrics.RadiusSm)
            .ItemsCenter()
            .Justify(Justify.Center)
            .Focusable(true)
            .FocusRing(true)
            .Cursor(PointerCursor.Pointer)
            .OnClick(onClick)
            .Tooltip(label);
        if (selected)
        {
            button.Fill(p.CardBg)
                .Border(1f, p.BorderStrong)
                .Shadow(p.ShadowSm);
        }
        else
        {
            button.Fill(ColorF.Transparent)
                .HoverFill(p.SurfaceHover)
                .HoverTextColor(p.TextPrimary)
                .PressedFill(p.IconButtonPressed);
        }

        using (button)
        {
            var iconView = ui.Icon(icon).Size(ForgeMetrics.IconButtonGlyphMedium).TextColor(fg);
            if (!selected)
            {
                iconView.HoverTextColor(p.TextPrimary);
            }

            iconView.Decorative();
        }
    }

    private void RenderChangesDocGuide(Ui<Command> ui, ForgePalette p, ChangesDocumentState state)
    {
        if (state.GuideSummary.Length == 0 && state.GuideSteps.Count == 0)
        {
            return;
        }

        using (ui.Column(id: "changes_doc_guide")
            .FillWidth()
            .Pad(new Edges(0f, 2f, 0f, 2f))
            .Fill(p.PanelBand)
            .BorderTop(1f, p.Border)
            .BorderBottom(1f, p.Border))
        {
            using (ui.Row(id: "changes_doc_guide_toggle", role: Role.Button, label: Loc.Instance["changes.guide.title"])
                .Height(24f)
                .Pad(new Edges(8f, 0f, 8f, 0f))
                .Gap(5f)
                .Cursor(PointerCursor.Pointer)
                .ItemsCenter()
                .OnClick(ChangesDocToggleGuideCommand))
            {
                ui.Icon(state.GuideExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                    .Size(11f)
                    .TextColor(p.TextSecondary)
                    .Decorative();
                ui.Text(Loc.Instance["changes.guide.title"])
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .UiBold()
                    .TextColor(p.TextPrimary);
                if (state.GuideExpanded && state.GuideSummary.Length > 0)
                {
                    ui.Text(state.GuideSummary)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Ellipsis()
                        .MaxWidth(520f);
                }
            }

            if (state.GuideExpanded && state.GuideSteps.Count > 0)
            {
                for (var i = 0; i < state.GuideSteps.Count; i++)
                {
                    var step = state.GuideSteps[i];
                    using (ui.Column(id: 1400 + i).FillWidth().Pad(new Edges(24f, 1f, 8f, 2f)).Gap(1f))
                    {
                        using (ui.Row(id: 1500 + i, role: Role.Button, label: step.Path)
                            .Cursor(PointerCursor.Pointer)
                            .OnClick(ChangesDocOpenGuideStepCommand(i))
                            .Tooltip(step.Path))
                        {
                            ui.Text($"{i + 1}. {step.Path}")
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.BrandAction)
                                .Ellipsis();
                        }

                        ui.Text(step.Why)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextMuted)
                            .Wrap();
                    }
                }
            }
        }
    }

    private void RenderChangesDocFooter(Ui<Command> ui, ForgePalette p, ChangesDocumentState state)
    {
        if (state.Files.Count == 0)
        {
            return;
        }

        var completed = 0;
        for (var i = 0; i < state.Files.Count; i++)
        {
            if (IsChangesDocViewed(state.Files[i]))
            {
                completed++;
            }
        }

        var fraction = state.Files.Count == 0 ? 0f : (float)completed / state.Files.Count;
        using (ui.Row(id: "changes_doc_footer")
            .FillWidth()
            .Height(28f)
            .Pad(new Edges(8f, 0f, 8f, 0f))
            .Gap(6f)
            .Fill(p.PanelBand)
            .BorderTop(1f, p.Border)
            .ItemsCenter())
        {
            ui.Progress(fraction)
                .Width(200f)
                .Height(4f)
                .Radius(2f)
                .Label(Loc.Instance["changes.review.progress.name"]);
            ui.Spacer();
            ui.ForgeButton(
                Loc.Instance["changes.review.nextUndone"],
                ChangesDocNextUnviewedCommand,
                tier: ForgeButtonTier.Flat,
                size: ForgeButtonSize.Compact,
                disabled: completed >= state.Files.Count,
                trailingIcon: ForgeIcons.ChevronDown,
                id: "changes_doc_next_unviewed",
                tooltip: "下一个未完成 (J)");
            ui.ForgeButton(
                Loc.Instance["changes.review.markAllDone"],
                ChangesDocMarkAllDoneCommand,
                tier: ForgeButtonTier.Flat,
                size: ForgeButtonSize.Compact,
                leadingIcon: ForgeIcons.Check,
                disabled: completed >= state.Files.Count,
                id: "changes_doc_mark_all_done");
        }
    }

    private void RenderChangesDocRow(Ui<Command> ui, ForgePalette p, ChangesDocumentState state, int rowIndex, ChangesDocRow row)
    {
        if ((uint)row.FileIndex >= (uint)state.Files.Count)
        {
            return;
        }

        var file = state.Files[row.FileIndex];
        switch (row.Kind)
        {
            case ChangesDocRowKind.FileHeader:
                RenderChangesDocFileHeader(ui, p, state, rowIndex, row.FileIndex, file);
                break;
            case ChangesDocRowKind.BlockBar:
                RenderChangesDocBlockBar(ui, p, state, rowIndex, row.FileIndex, file, row.BlockIndex);
                break;
            case ChangesDocRowKind.Fold:
                RenderChangesDocFold(ui, p, state, rowIndex, row.FileIndex, file, row);
                break;
            case ChangesDocRowKind.Image:
                RenderChangesDocImage(ui, p, state, rowIndex, row.FileIndex, file);
                break;
            case ChangesDocRowKind.Markdown:
                RenderChangesDocMarkdown(ui, p, state, rowIndex, row.FileIndex, file);
                break;
            case ChangesDocRowKind.Line:
                RenderChangesDocLine(ui, p, state, rowIndex, row.FileIndex, file, row);
                break;
            case ChangesDocRowKind.SplitLine:
                RenderChangesDocSplitLine(ui, p, state, rowIndex, row.FileIndex, file, row);
                break;
        }
    }

    private void RenderChangesDocFileHeader(Ui<Command> ui, ForgePalette p, ChangesDocumentState state, int rowIndex, int fileIndex, ChangesDocFile file)
    {
        var viewed = IsChangesDocViewed(file);
        var statusColor = file.StatusCode switch
        {
            "A" => p.StatusSuccess,
            "D" => p.StatusError,
            "R" => p.StatusInfo,
            _ => p.StatusWarning,
        };
        using (ui.Column(id: (rowIndex * 8) + 1).FillWidth())
        {
            using (var header = ui.Row(id: "changes_doc_file_header")
                .FillWidth()
                .Height(36f)
                .Pad(new Edges(6f, 0f, 6f, 0f))
                .Gap(6f)
                .Fill(p.SurfaceSubtle)
                .BorderTop(1f, p.Border)
                .BorderBottom(1f, p.Border)
                .ItemsCenter())
            {
                var compact = header.Below(560f);
                ui.ForgeIconButton(
                    file.IsCollapsed ? ForgeIcons.ChevronRight : ForgeIcons.ChevronDown,
                    Loc.Instance["changes.diff.toggleCollapsed"],
                    ChangesDocToggleCollapsedCommand(fileIndex),
                    size: ForgeIconButtonSize.Small,
                    tooltip: Loc.Instance["changes.diff.toggleCollapsed"],
                    id: "changes_doc_file_collapse");
                ui.Icon(ForgeIcons.Document)
                    .Size(14f)
                    .TextColor(statusColor)
                    .Decorative();
                ui.Text(file.FileName)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .KeepSize()
                    .Tooltip(file.Path);
                if (file.DirectoryPath.Length > 0)
                {
                    ui.Text(file.DirectoryPath)
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .TextColor(p.TextMuted)
                        .Ellipsis()
                        .Grow()
                        .MinWidth(0f)
                        .Tooltip(file.Path);
                }
                else
                {
                    ui.Spacer();
                }

                ui.Text(file.Document.AddedSummary)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.StatusSuccess);
                ui.Text(file.Document.RemovedSummary)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.StatusError);

                if (!compact)
                {
                    ui.Text($"已保留 {CountChangesDocKept(file)}/{file.Blocks.Count}")
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted);
                }

                if (file.IsMarkdown)
                {
                    ui.ForgeButton(
                        Loc.Instance["changes.diff.preview"],
                        ChangesDocShowMarkdownPreviewCommand(fileIndex),
                        tier: file.IsMarkdownPreview ? ForgeButtonTier.Tinted : ForgeButtonTier.Flat,
                        size: ForgeButtonSize.Compact,
                        id: "changes_doc_md_preview");
                    ui.ForgeButton(
                        "源码",
                        ChangesDocShowMarkdownSourceCommand(fileIndex),
                        tier: !file.IsMarkdownPreview ? ForgeButtonTier.Tinted : ForgeButtonTier.Flat,
                        size: ForgeButtonSize.Compact,
                        id: "changes_doc_md_source");
                }

                using (ui.Row().Gap(ForgeMetrics.IconButtonGapSmall).ItemsCenter())
                {
                    ui.ForgeIconButton(
                        ForgeIcons.Undo,
                        Loc.Instance["changes.diff.revertFile"],
                        ChangesDocRevertFileCommand(fileIndex),
                        size: ForgeIconButtonSize.Small,
                        disabled: !CanRevertChangesDocFile(state, file) || file.IsReverting,
                        tooltip: Loc.Instance["changes.diff.revertFile"],
                        id: "changes_doc_file_revert");
                    ui.ForgeIconButton(
                        ForgeIcons.Copy,
                        Loc.Instance["changes.diff.copyPath"],
                        ChangesDocCopyPathCommand(fileIndex),
                        size: ForgeIconButtonSize.Small,
                        tooltip: Loc.Instance["changes.diff.copyPath"],
                        id: "changes_doc_file_copy");
                    ui.ForgeIconButton(
                        ForgeIcons.CodeBlock,
                        Loc.Instance["changes.diff.openInEditor"],
                        ChangesDocOpenFileCommand(fileIndex),
                        size: ForgeIconButtonSize.Small,
                        disabled: file.StatusCode == "D",
                        tooltip: Loc.Instance["changes.diff.openInEditor"],
                        id: "changes_doc_file_open");
                }

                ui.Checkbox(
                    viewed,
                    ChangesDocToggleViewedCommand(fileIndex),
                    id: "changes_doc_file_viewed",
                    label: file.ViewedLabel).Tooltip(Loc.Instance["changes.diff.viewed"]);
            }

            RenderChangesDocHeaderComments(ui, state, rowIndex, fileIndex, file);
        }
    }

    private enum ChangesDocCommentSlot
    {
        Line = 0,
        Fold = 1,
        Header = 2,
    }

    private static ChangesDocCommentSlot FindChangesDocCommentSlot(
        ChangesDocumentState state,
        int headerRowIndex,
        int fileIndex,
        ChangesDocFile file,
        ReviewComment comment)
    {
        if (file.IsCollapsed || file.LostComments.Contains(comment.Id))
        {
            return ChangesDocCommentSlot.Header;
        }

        var lineLookup = comment.NewLineStart;
        var onFold = false;
        for (var i = headerRowIndex + 1; i < state.RowList.Count; i++)
        {
            var row = state.RowList[i];
            if (row.FileIndex != fileIndex)
            {
                break;
            }

            if (row.Kind == ChangesDocRowKind.Line)
            {
                var line = row.LineIndex >= 0 && row.LineIndex < file.Document.Lines.Count ? file.Document.Lines[row.LineIndex] : null;
                if (line is not null
                    && (comment.Side == ReviewCommentSide.Base ? line.OldLineNo == lineLookup : line.NewLineNo == lineLookup))
                {
                    return ChangesDocCommentSlot.Line;
                }
            }
            else if (row.Kind == ChangesDocRowKind.SplitLine)
            {
                var left = row.LineIndex >= 0 && row.LineIndex < file.Document.Lines.Count ? file.Document.Lines[row.LineIndex] : null;
                var right = row.LineIndexRight >= 0 && row.LineIndexRight < file.Document.Lines.Count ? file.Document.Lines[row.LineIndexRight] : null;
                if (comment.Side == ReviewCommentSide.Base
                    ? left is not null && left.OldLineNo == lineLookup
                    : right is not null && right.NewLineNo == lineLookup)
                {
                    return ChangesDocCommentSlot.Line;
                }
            }
            else if (row.Kind == ChangesDocRowKind.Fold
                && onFold == false
                && comment.Side == ReviewCommentSide.Worktree
                && comment.NewLineStart > 0
                && row.FoldCount > 0
                && comment.NewLineStart >= row.FoldKey
                && comment.NewLineStart < row.FoldKey + row.FoldCount)
            {
                onFold = true;
            }
        }

        return onFold ? ChangesDocCommentSlot.Fold : ChangesDocCommentSlot.Header;
    }

    private void RenderChangesDocHeaderComments(Ui<Command> ui, ChangesDocumentState state, int rowIndex, int fileIndex, ChangesDocFile file)
    {
        var composerAnchorRow = state.ReviewComposer.IsOpen
            ? FindChangesDocComposerAnchorRow(state, fileIndex, file)
            : -2;
        if (file.Comments.Count == 0 && composerAnchorRow != -1)
        {
            return;
        }

        var activeId = state.ReviewComposer.ActiveCommentId;
        for (var i = 0; i < file.Comments.Count; i++)
        {
            var comment = file.Comments[i];
            if (FindChangesDocCommentSlot(state, rowIndex, fileIndex, file, comment) != ChangesDocCommentSlot.Header)
            {
                continue;
            }

            RenderChangesDocCommentCard(ui, file, comment, activeId);
        }

        if (composerAnchorRow == -1)
        {
            RenderChangesDocComposer(ui, state);
        }
    }

    private void RenderChangesDocComposer(Ui<Command> ui, ChangesDocumentState state)
    {
        if (!state.ReviewComposer.IsOpen)
        {
            return;
        }

        var actions = new ForgeReviewActionCallbacks<Command>(
            ReviewSurfaceSaveCommand,
            ReviewSurfaceSendCommand,
            ReviewSurfaceDeleteCommand,
            ReviewSurfaceCancelCommand,
            ReviewSurfaceSendFileCommand,
            ReviewSurfaceFocusChangedCommand);
        using (ui.Column().FillWidth().Pad(new Edges(18f, 2f, 8f, 4f)))
        {
            using (ui.Column().FillWidth().MaxWidth(560f))
            {
                ui.RenderForgeReviewComposer(state.ReviewComposer, in actions);
            }
        }
    }

    private void RenderChangesDocComposerOverlay(Ui<Command> ui, ChangesDocumentState state)
    {
        var composer = state.ReviewComposer;
        if (!composer.IsOpen)
        {
            state.ComposerAnchorRow = -1;
            state.ComposerAnchorValid = false;
            return;
        }

        if (state.SelectedFileIndex < 0 || state.SelectedFileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[state.SelectedFileIndex];
        var anchorRow = FindChangesDocComposerAnchorRow(state, state.SelectedFileIndex, file);
        if (anchorRow == -1 || anchorRow < 0 || anchorRow >= state.RowList.Count)
        {
            return;
        }

        if (state.ComposerAnchorRow != anchorRow)
        {
            state.ComposerAnchorRow = anchorRow;
            state.ComposerAnchorValid = false;
        }

        var root = BoundsOf(ChangesDocRootId);
        var list = BoundsOf(ChangesDocListId);
        if (root.Width <= 0f || root.Height <= 0f || list.Width <= 0f || list.Height <= 0f)
        {
            return;
        }

        var row = state.RowList[anchorRow];
        var anchor = BoundsOf(ChangesDocComposerAnchorId(anchorRow, row, composer.Side));
        var scrollY = ScrollOffsetOf(ChangesDocListId).Y;
        float anchorTop;
        float anchorBottom;
        float anchorX;
        float anchorWidth;
        if (anchor.Height > 0f)
        {
            anchorTop = anchor.Y - list.Y;
            anchorBottom = anchor.Bottom - list.Y;
            anchorX = anchor.X - list.X;
            anchorWidth = anchor.Width;
            state.ComposerAnchorTop = anchorTop;
            state.ComposerAnchorBottom = anchorBottom;
            state.ComposerAnchorX = anchorX;
            state.ComposerAnchorWidth = anchorWidth;
            state.ComposerAnchorScrollY = scrollY;
            state.ComposerAnchorValid = true;
        }
        else if (state.ComposerAnchorValid)
        {
            var delta = scrollY - state.ComposerAnchorScrollY;
            anchorTop = state.ComposerAnchorTop - delta;
            anchorBottom = state.ComposerAnchorBottom - delta;
            anchorX = state.ComposerAnchorX;
            anchorWidth = state.ComposerAnchorWidth;
        }
        else
        {
            return;
        }

        var splitSide = row.Kind == ChangesDocRowKind.SplitLine;
        var viewX = splitSide ? anchorX : 0f;
        var viewWidth = splitSide ? anchorWidth : list.Width;
        const float gutter = 8f;
        const float gap = 4f;
        const float edge = 8f;
        var width = MathF.Min(Math.Clamp(viewWidth - (2f * edge) - 40f, 220f, 560f), viewWidth - (2f * edge));
        if (width < 120f)
        {
            return;
        }

        var height = 142f;
        if (composer.StatusText.Length > 0)
        {
            height += 18f;
        }

        var minY = gap;
        var maxY = MathF.Max(minY, list.Height - gap - height);
        var y = anchorBottom + gap;
        if (y > maxY)
        {
            var above = anchorTop - gap - height;
            y = above >= minY ? above : maxY;
        }

        y = Math.Clamp(y, minY, maxY);
        var x = MathF.Max(viewX + gutter, MathF.Min(viewX + 48f, viewX + viewWidth - gutter - width));
        var rootX = (list.X - root.X) + x;
        var rootY = (list.Y - root.Y) + y;

        var actions = new ForgeReviewActionCallbacks<Command>(
            ReviewSurfaceSaveCommand,
            ReviewSurfaceSendCommand,
            ReviewSurfaceDeleteCommand,
            ReviewSurfaceCancelCommand,
            ReviewSurfaceSendFileCommand,
            ReviewSurfaceFocusChangedCommand);
        using (ui.Column()
            .Absolute(rootX, rootY)
            .Width(width)
            .MaxHeight(MathF.Max(120f, list.Height - (2f * gap))))
        {
            ui.RenderForgeReviewComposer(composer, in actions);
        }
    }

    private static ElementId ChangesDocComposerAnchorId(int rowIndex, ChangesDocRow row, ReviewCommentSide side)
    {
        return row.Kind switch
        {
            ChangesDocRowKind.Line => (rowIndex * 8) + 15,
            ChangesDocRowKind.SplitLine => (rowIndex * 8) + (side == ReviewCommentSide.Base ? 11 : 12),
            _ => (rowIndex * 8) + 3,
        };
    }

    [Command]
    private void ChangesDocScrolled()
    {
        if (ActiveChangesDocumentState() is { ReviewComposer.IsOpen: true })
        {
            Invalidate();
        }
    }

    private static int FindChangesDocComposerAnchorRow(ChangesDocumentState state, int fileIndex, ChangesDocFile file)
    {
        var composer = state.ReviewComposer;
        if (!composer.IsOpen || !StringEqualsPath(composer.FilePath, file.Path))
        {
            return -2;
        }

        var lineNo = Math.Max(1, composer.EndLine);
        for (var i = 0; i < state.RowList.Count; i++)
        {
            var row = state.RowList[i];
            if (row.FileIndex != fileIndex)
            {
                continue;
            }

            if (row.Kind == ChangesDocRowKind.Line)
            {
                var line = row.LineIndex >= 0 && row.LineIndex < file.Document.Lines.Count
                    ? file.Document.Lines[row.LineIndex]
                    : null;
                if (line is not null
                    && (composer.Side == ReviewCommentSide.Base ? line.OldLineNo == lineNo : line.NewLineNo == lineNo))
                {
                    return i;
                }
            }
            else if (row.Kind == ChangesDocRowKind.SplitLine)
            {
                var left = row.LineIndex >= 0 && row.LineIndex < file.Document.Lines.Count
                    ? file.Document.Lines[row.LineIndex]
                    : null;
                var right = row.LineIndexRight >= 0 && row.LineIndexRight < file.Document.Lines.Count
                    ? file.Document.Lines[row.LineIndexRight]
                    : null;
                if (composer.Side == ReviewCommentSide.Base
                    ? left is not null && left.OldLineNo == lineNo
                    : right is not null && right.NewLineNo == lineNo)
                {
                    return i;
                }
            }
            else if (row.Kind == ChangesDocRowKind.Fold
                && composer.Side == ReviewCommentSide.Worktree
                && row.FoldCount > 0
                && !file.ExpandedFolds.Contains(row.FoldKey)
                && lineNo >= row.FoldKey
                && lineNo < row.FoldKey + row.FoldCount)
            {
                return i;
            }
        }

        return -1;
    }

    private void RenderChangesDocCommentCard(Ui<Command> ui, ChangesDocFile file, ReviewComment comment, long activeId)
    {
        using (ui.Column(id: (comment.Id * 16) + 30000).FillWidth().Pad(new Edges(18f, 2f, 8f, 4f)))
        {
            ui.RenderForgeReviewCard(
                comment,
                activeId,
                ReviewCardActions,
                lost: file.LostComments.Contains(comment.Id));
        }
    }

    private void RenderChangesDocBlockBar(Ui<Command> ui, ForgePalette p, ChangesDocumentState state, int rowIndex, int fileIndex, ChangesDocFile file, int blockIndex)
    {
        if ((uint)blockIndex >= (uint)file.Blocks.Count)
        {
            return;
        }

        var kept = IsChangesDocBlockKept(file, blockIndex);
        var canRevert = CanRevertChangesDocFile(state, file);
        using (ui.Row(id: (rowIndex * 8) + 2)
            .FillWidth()
            .Height(24f)
            .Pad(new Edges(12f, 0f, 8f, 0f))
            .Gap(ForgeMetrics.IconButtonGapSmall)
            .Justify(Justify.End)
            .ItemsCenter())
        {
            ui.ForgeIconButton(
                ForgeIcons.Check,
                kept ? Loc.Instance["changes.block.kept"] : Loc.Instance["changes.block.keep"],
                ChangesDocToggleBlockKeptCommand(fileIndex, blockIndex),
                size: ForgeIconButtonSize.Small,
                isAccent: true,
                tooltip: Loc.Instance["changes.block.keep.tip"],
                id: "changes_doc_block_keep");
            ui.ForgeIconButton(
                ForgeIcons.Undo,
                Loc.Instance["changes.block.revert"],
                ChangesDocRevertBlockCommand(fileIndex, blockIndex),
                size: ForgeIconButtonSize.Small,
                isAccent: true,
                disabled: !canRevert || file.IsReverting,
                tooltip: Loc.Instance["changes.block.revert"],
                id: "changes_doc_block_revert");
        }
    }

    private void RenderChangesDocFold(Ui<Command> ui, ForgePalette p, ChangesDocumentState state, int rowIndex, int fileIndex, ChangesDocFile file, ChangesDocRow row)
    {
        var label = row.FoldLabel ?? string.Empty;
        var expandable = row.FoldExpandable;
        var expanded = expandable && row.FoldKey >= 0 && file.ExpandedFolds.Contains(row.FoldKey);
        using (ui.Column(id: (rowIndex * 8) + 3).FillWidth())
        {
            var foldRow = ui.Row(id: (rowIndex * 8) + 4, role: Role.Button, label: label)
                .FillWidth()
                .Height(26f)
                .Pad(new Edges(10f, 0f, 10f, 0f))
                .Gap(8f)
                .ItemsCenter();
            if (expandable)
            {
                foldRow.Cursor(PointerCursor.Pointer)
                    .HoverFill(p.SurfaceHover)
                    .OnClick(ChangesDocToggleFoldCommand(fileIndex, row.FoldKey))
                    .Tooltip(Loc.Instance["changes.diff.unmodified.tip"]);
            }
            else
            {
                foldRow.Disabled(true);
            }

            using (foldRow)
            {
                ui.Icon(expandable && expanded ? ForgeIcons.ChevronUp : ForgeIcons.ChevronDown)
                    .Size(12f)
                    .TextColor(p.TextMuted)
                    .Decorative();
                ui.Box().Grow().Height(1f).Fill(p.Border);
                ui.Text(label)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .KeepSize();
                ui.Box().Grow().Height(1f).Fill(p.Border);
            }

            if (!expanded && row.FoldCount > 0 && file.Comments.Count > 0)
            {
                var activeId = state.ReviewComposer.ActiveCommentId;
                for (var i = 0; i < file.Comments.Count; i++)
                {
                    var comment = file.Comments[i];
                    if (comment.Side != ReviewCommentSide.Worktree
                        || comment.NewLineStart < row.FoldKey
                        || comment.NewLineStart >= row.FoldKey + row.FoldCount
                        || file.LostComments.Contains(comment.Id))
                    {
                        continue;
                    }

                    RenderChangesDocCommentCard(ui, file, comment, activeId);
                }
            }
        }
    }

    private void RenderChangesDocImage(Ui<Command> ui, ForgePalette p, ChangesDocumentState state, int rowIndex, int fileIndex, ChangesDocFile file)
    {
        if (!file.ImageLoaded && !file.ImageLoading)
        {
            StartLoadChangesDocImage(state, fileIndex, file);
        }

        using (ui.Column(id: (rowIndex * 8) + 4)
            .FillWidth()
            .Pad(new Edges(12f, 8f, 12f, 10f))
            .Gap(6f))
        {
            if (file.ImageLoading)
            {
                ui.Text("正在加载图片…")
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted);
                return;
            }

            using (ui.Row().FillWidth().Gap(8f).ItemsStart())
            {
                RenderChangesDocImageSide(ui, p, Loc.Instance["changes.diff.image.before"], file.ImageBefore, file.ImageBeforeCaption);
                RenderChangesDocImageSide(ui, p, Loc.Instance["changes.diff.image.after"], file.ImageAfter, file.ImageAfterCaption);
            }
        }
    }

    private static void RenderChangesDocImageSide(Ui<Command> ui, ForgePalette p, string title, ImageSource? image, string caption)
    {
        using (ui.Column().Grow().MinWidth(0f).Gap(4f))
        {
            ui.Text(title)
                .FontSize(ForgeMetrics.FontSizeXs)
                .UiBold()
                .TextColor(p.TextSecondary);
            using (ui.Column()
                .FillWidth()
                .MinHeight(120f)
                .MaxHeight(260f)
                .Pad(new Edges(6f))
                .Radius(4f)
                .Fill(p.SurfaceSubtle)
                .Border(1f, p.Border)
                .ItemsCenter()
                .Justify(Justify.Center))
            {
                if (image is not null)
                {
                    ui.Image(image).Fit(ImageFit.Contain).Grow().Label(title);
                }
                else
                {
                    ui.Text(Loc.Instance["changes.diff.image.nothing"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Wrap()
                        .TextAlign(TextAlign.Center)
                        .MaxWidth(260f);
                }
            }

            if (image is not null && caption.Length > 0)
            {
                ui.Text(caption)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Ellipsis();
            }
        }
    }

    private void StartLoadChangesDocImage(ChangesDocumentState state, int fileIndex, ChangesDocFile file)
    {
        var backend = _backend;
        if (backend is null)
        {
            file.ImageLoaded = true;
            return;
        }

        file.ImageLoading = true;
        var imageVersion = ++file.ImageLoadVersion;
        var workspace = state.WorkspacePath;
        var fromRef = _scopeFromRef;
        var toRef = _scopeToRef;
        var path = file.Path;
        var oldPath = file.OldPath;
        var status = file.StatusCode;
        var sessionId = state.SessionId;
        _ = Task.Run(async () =>
        {
            ForgeImageSides sides;
            ImageSource? before = null;
            ImageSource? after = null;
            var beforeCaption = string.Empty;
            var afterCaption = string.Empty;
            sides = await backend
                .LoadImageSidesAsync(workspace, path, oldPath, status, fromRef, toRef)
                .ConfigureAwait(false);

            var imageName = Path.GetFileName(path);
            if (sides.Before is { Length: > 0 } beforeBytes)
            {
                (before, beforeCaption) = DecodeChangesDocImageSide(beforeBytes, imageName, "before", path);
            }

            if (sides.After is { Length: > 0 } afterBytes)
            {
                (after, afterCaption) = DecodeChangesDocImageSide(afterBytes, imageName, "after", path);
            }

            EnqueueUiUpdate(() =>
            {
                if (!IsTabStillOpen(state) || !string.Equals(_activeLiveSession?.Id ?? string.Empty, sessionId, StringComparison.Ordinal))
                {
                    before?.Dispose();
                    after?.Dispose();
                    return;
                }

                if (fileIndex >= 0 && fileIndex < state.Files.Count && ReferenceEquals(state.Files[fileIndex], file)
                    && file.ImageLoadVersion == imageVersion)
                {
                    file.ImageBefore?.Dispose();
                    file.ImageAfter?.Dispose();
                    file.ImageBefore = before;
                    file.ImageAfter = after;
                    file.ImageBeforeCaption = beforeCaption;
                    file.ImageAfterCaption = afterCaption;
                    file.ImageLoaded = true;
                    file.ImageLoading = false;
                    state.Rows.Reset(state.RowList.Count);
                }
                else
                {
                    before?.Dispose();
                    after?.Dispose();
                }
            });
        });
    }

    private static (ImageSource? Image, string Caption) DecodeChangesDocImageSide(byte[] bytes, string name, string side, string path)
    {
        ImageSource? source = null;
        try
        {
            source = ImageSource.FromEncoded(bytes);
            if (!source.Wait(TimeSpan.FromSeconds(5)) || source.State == ImageState.Failed)
            {
                source.Dispose();
                Forge.Logging.ForgeLog.Warn("changes", $"decoding image diff '{path}' ({side}) failed");
                return (null, string.Empty);
            }

            var size = bytes.Length.ToString("N0", CultureInfo.InvariantCulture);
            var caption = string.Create(
                CultureInfo.InvariantCulture,
                $"{name} 图片 · {source.PixelWidth}×{source.PixelHeight} · {size} 字节");
            return (source, caption);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            source?.Dispose();
            Forge.Logging.ForgeLog.Warn("changes", $"decoding image diff '{path}' ({side}) failed: {ex.Message}");
            return (null, string.Empty);
        }
    }

    private void RenderChangesDocLine(Ui<Command> ui, ForgePalette p, ChangesDocumentState state, int rowIndex, int fileIndex, ChangesDocFile file, ChangesDocRow row)
    {
        if (row.LineIndex < 0 || row.LineIndex >= file.Document.Lines.Count)
        {
            return;
        }

        var line = file.Document.Lines[row.LineIndex];
        var lineSide = line.Kind == ForgeDiffLineKind.Removed ? ReviewCommentSide.Base : ReviewCommentSide.Worktree;
        var dragLine = ChangesDocSignedLineIndex(row.LineIndex, lineSide);
        using (ui.Column(id: (rowIndex * 8) + 6).FillWidth())
        {
            var rowBg = line.Kind switch
            {
                ForgeDiffLineKind.Added => p.DiffAdd,
                ForgeDiffLineKind.Removed => p.DiffRemove,
                _ => ColorF.Transparent,
            };
            var sign = line.Kind switch
            {
                ForgeDiffLineKind.Added => "+",
                ForgeDiffLineKind.Removed => "-",
                _ => " ",
            };
            var signColor = line.Kind switch
            {
                ForgeDiffLineKind.Added => p.StatusSuccess,
                ForgeDiffLineKind.Removed => p.StatusError,
                _ => p.TextMuted,
            };
            var lineRow = ui.Row(id: (rowIndex * 8) + 15)
                .FillWidth()
                .MinHeight(24f)
                .Pad(new Edges(6f, 1f, 10f, 1f))
                .Gap(6f)
                .Fill(rowBg)
                .HoverFill(rowBg)
                .Cursor(PointerCursor.Text)
                .OnDrag(_changesDocLineDrag, ChangesDocLineDragCommand(fileIndex, dragLine))
                .ItemsStart();

            using (lineRow)
            {
                ui.Text(line.OldNoText)
                    .Font(ForgeFonts.Code)
                    .FontSize(10f)
                    .TextColor(p.TextMuted)
                    .Width(36f)
                    .TextAlign(TextAlign.End);
                ui.Text(line.NewNoText)
                    .Font(ForgeFonts.Code)
                    .FontSize(10f)
                    .TextColor(p.TextMuted)
                    .Width(36f)
                    .TextAlign(TextAlign.End);
                ui.Text(sign)
                    .Font(ForgeFonts.CodeBold)
                    .FontSize(ForgeMetrics.FontSizeCode)
                    .TextColor(signColor)
                    .Width(12f);
                RenderChangesDocLineSelectionBox(ui, p, state, fileIndex, rowIndex, row.LineIndex, lineSide, line, 102f, 0);
                if (line.RawCode.Length == 0)
                {
                    ui.Text(" ").Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).Grow();
                }
                else
                {
                    ui.Paragraph(line.GetStyledCode(file.Document.Language), ForgeSyntaxHighlighter.GetParagraphLooks(p), id: 31000 + rowIndex)
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeCode)
                        .Wrap(state.WordWrap)
                        .Grow()
                        .MinWidth(0f);
                }

                if (line.NewLineNo > 0 && line.Kind != ForgeDiffLineKind.Removed)
                {
                    RenderChangesDocLineHoverAdd(ui, p, state, fileIndex, rowIndex, line.NewLineNo, ReviewCommentSide.Worktree, left: 48f, top: -1f, slot: 1);
                }
            }

            RenderChangesDocCommentCards(ui, file, line.NewLineNo, ReviewCommentSide.Worktree, state.ReviewComposer.ActiveCommentId);
            RenderChangesDocCommentCards(ui, file, line.OldLineNo, ReviewCommentSide.Base, state.ReviewComposer.ActiveCommentId);
        }
    }

    private void RenderChangesDocSplitLine(Ui<Command> ui, ForgePalette p, ChangesDocumentState state, int rowIndex, int fileIndex, ChangesDocFile file, ChangesDocRow row)
    {
        var left = row.LineIndex >= 0 && row.LineIndex < file.Document.Lines.Count ? file.Document.Lines[row.LineIndex] : null;
        var right = row.LineIndexRight >= 0 && row.LineIndexRight < file.Document.Lines.Count ? file.Document.Lines[row.LineIndexRight] : null;
        using (ui.Column(id: (rowIndex * 8) + 7).FillWidth())
        {
            using (ui.Row(id: "changes_doc_split_line").FillWidth().MinHeight(24f).Gap(0f))
            {
                RenderChangesDocSplitCell(
                    ui,
                    p,
                    left,
                    state,
                    rowIndex,
                    isLeft: true,
                    row.LineIndex,
                    file,
                    fileIndex);
                ui.Box().Width(1f).FillHeight().Fill(p.Border);
                RenderChangesDocSplitCell(
                    ui,
                    p,
                    right,
                    state,
                    rowIndex,
                    isLeft: false,
                    row.LineIndexRight,
                    file,
                    fileIndex);
            }

            if (left is not null && left.OldLineNo > 0)
            {
                RenderChangesDocCommentCards(ui, file, left.OldLineNo, ReviewCommentSide.Base, state.ReviewComposer.ActiveCommentId);
            }

            if (right is not null && right.NewLineNo > 0)
            {
                RenderChangesDocCommentCards(ui, file, right.NewLineNo, ReviewCommentSide.Worktree, state.ReviewComposer.ActiveCommentId);
            }
        }
    }

    private void RenderChangesDocSplitCell(
        Ui<Command> ui,
        ForgePalette p,
        ForgeDiffLine? line,
        ChangesDocumentState state,
        int rowIndex,
        bool isLeft,
        int lineIndex,
        ChangesDocFile file,
        int fileIndex)
    {
        var bg = line is null
            ? p.SurfaceSubtle
            : line.Kind switch
            {
                ForgeDiffLineKind.Added => p.DiffAdd,
                ForgeDiffLineKind.Removed => p.DiffRemove,
                _ => ColorF.Transparent,
            };
        var lineNumber = line is null ? 0 : (isLeft ? line.OldLineNo : line.NewLineNo);
        var side = isLeft ? ReviewCommentSide.Base : ReviewCommentSide.Worktree;
        var cell = ui.Row(id: (rowIndex * 8) + (isLeft ? 11 : 12))
            .Share()
            .MinWidth(0f)
            .MinHeight(24f)
            .Pad(new Edges(6f, 1f, 8f, 1f))
            .Gap(6f)
            .Fill(bg)
            .HoverFill(bg)
            .ItemsStart();
        if (lineIndex >= 0)
        {
            cell.Cursor(PointerCursor.Text)
                .OnDrag(_changesDocLineDrag, ChangesDocLineDragCommand(fileIndex, ChangesDocSignedLineIndex(lineIndex, side)));
        }

        using (cell)
        {
            ui.Text(line is null ? string.Empty : (isLeft ? line.OldNoText : line.NewNoText))
                .Font(ForgeFonts.Code)
                .FontSize(10f)
                .TextColor(p.TextMuted)
                .Width(34f)
                .TextAlign(TextAlign.End);
            if (line is not null && lineIndex >= 0)
            {
                RenderChangesDocLineSelectionBox(ui, p, state, fileIndex, rowIndex, lineIndex, side, line, 40f, isLeft ? 1 : 2);
            }

            if (line is null || line.RawCode.Length == 0)
            {
                ui.Text(" ").Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).Grow();
            }
            else
            {
                ui.Paragraph(line.GetStyledCode(file.Document.Language), ForgeSyntaxHighlighter.GetParagraphLooks(p), id: (rowIndex * 8) + (isLeft ? 13 : 14))
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeCode)
                    .Wrap(state.WordWrap)
                    .Grow()
                    .MinWidth(0f)
                    .Clip();
            }

            if (lineNumber > 0)
            {
                RenderChangesDocLineHoverAdd(ui, p, state, fileIndex, rowIndex, lineNumber, side, left: 5f, top: -1f, slot: isLeft ? 3 : 4);
            }
        }
    }

    private void RenderChangesDocCommentCards(Ui<Command> ui, ChangesDocFile file, int lineNo, ReviewCommentSide side, long activeId)
    {
        if (lineNo <= 0)
        {
            return;
        }

        for (var i = 0; i < file.Comments.Count; i++)
        {
            var comment = file.Comments[i];
            if (comment.Side != side || comment.NewLineStart != lineNo || file.LostComments.Contains(comment.Id))
            {
                continue;
            }

            RenderChangesDocCommentCard(ui, file, comment, activeId);
        }
    }

    private static bool IsChangesDocViewed(ChangesDocFile file) => file.ViewedCached;

    private static bool IsChangesDocBlockKept(ChangesDocFile file, int blockIndex) =>
        (uint)blockIndex < (uint)file.BlockKept.Length && file.BlockKept[blockIndex];

    private static int CountChangesDocKept(ChangesDocFile file)
    {
        var count = 0;
        for (var i = 0; i < file.BlockKept.Length; i++)
        {
            if (file.BlockKept[i])
            {
                count++;
            }
        }

        return count;
    }

    private bool RefreshChangesDocMarksForFile(ChangesDocFile file)
    {
        var viewed = file.Fingerprint.Length > 0
            ? _viewedMarkKeys.Contains(ViewedMarkKey(file.Path, file.Fingerprint))
            : _viewedChangedPaths.Contains(file.Path);
        file.ViewedCached = viewed;
        var collapsedChanged = file.IsCollapsed != viewed;
        if (collapsedChanged)
        {
            file.IsCollapsed = viewed;
        }

        var count = file.Blocks.Count;
        if (file.BlockKept.Length != count)
        {
            file.BlockKept = count == 0 ? [] : new bool[count];
        }

        for (var i = 0; i < count; i++)
        {
            file.BlockKept[i] = _keptMarkKeys.Contains(ViewedMarkKey(file.Path, file.Blocks[i].Hash));
        }

        return collapsedChanged;
    }

    private bool RefreshChangesDocMarksForState(ChangesDocumentState state)
    {
        var collapsedChanged = false;
        for (var i = 0; i < state.Files.Count; i++)
        {
            collapsedChanged |= RefreshChangesDocMarksForFile(state.Files[i]);
        }

        return collapsedChanged;
    }

    private void RefreshOpenChangesDocMarks()
    {
        if (FindChangesDocumentState() is { } state)
        {
            if (RefreshChangesDocMarksForState(state) && state.RowList.Count > 0)
            {
                RebuildChangesDocRows(state);
            }
        }
    }

    private bool CanRevertChangesDocFile(ChangesDocumentState state, ChangesDocFile file)
    {
        return (_changedScopeMode == ChangedScopeMode.Uncommitted || _changedScopeMode == ChangedScopeMode.AllChanges)
            && string.Equals(state.SessionId, _activeLiveSession?.Id, StringComparison.Ordinal)
            && !file.IsBinary
            && !file.Diff.IsTruncated
            && !file.Diff.IsRenameOrCopy;
    }

    [Command]
    private void ChangesDocEdges()
    {
        if (ActiveChangesDocumentState() is null)
        {
            return;
        }
    }

    [Command]
    private void ChangesDocPrevFile() => MoveChangesDocSelection(-1);

    [Command]
    private void ChangesDocNextFile() => MoveChangesDocSelection(1);

    private void MoveChangesDocSelection(int delta)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || state.Files.Count == 0)
        {
            return;
        }

        var index = state.SelectedFileIndex < 0 ? 0 : Math.Clamp(state.SelectedFileIndex + delta, 0, state.Files.Count - 1);
        SelectChangesDocFile(state, index, scroll: true);
    }

    private void SelectChangesDocFile(ChangesDocumentState state, int index, bool scroll)
    {
        if (index < 0 || index >= state.Files.Count)
        {
            return;
        }

        state.SelectedFileIndex = index;
        state.Files[index].IsCollapsed = false;
        state.PendingRevealPath = null;
        ClearChangesDocTextSelection(state, clearReviewSelection: true);
        RevealChangedTreeFile(state.Files[index].Path);
        RebuildChangesDocRows(state);
        if (scroll)
        {
            ScrollChangesDocToFile(state, index);
        }
    }

    [Command]
    private void ChangesDocToggleWrap()
    {
        if (ActiveChangesDocumentState() is { } state)
        {
            state.WordWrap = !state.WordWrap;
        }
    }

    [Command]
    private void ChangesDocToggleWhitespace()
    {
        if (ActiveChangesDocumentState() is { } state)
        {
            state.IgnoreWhitespace = !state.IgnoreWhitespace;
            state.Message = state.IgnoreWhitespace ? "已隐藏空白字符差异 (-w)" : "已显示全部空白字符差异";
            state.MessageIsError = false;
            StartLoadChangesDocument(state, preserveState: false);
        }
    }

    [Command]
    private void ChangesDocSetInline()
    {
        if (ActiveChangesDocumentState() is { } state)
        {
            state.IsSplit = false;
            ClearChangesDocTextSelection(state, clearReviewSelection: true);
            RebuildChangesDocRows(state);
        }
    }

    [Command]
    private void ChangesDocSetSplit()
    {
        if (ActiveChangesDocumentState() is { } state)
        {
            state.IsSplit = true;
            ClearChangesDocTextSelection(state, clearReviewSelection: true);
            RebuildChangesDocRows(state);
        }
    }

    [Command]
    private void ChangesDocSetStacked()
    {
        if (ActiveChangesDocumentState() is { } state)
        {
            state.IsSingleLayout = false;
            ClearChangesDocTextSelection(state, clearReviewSelection: true);
            RebuildChangesDocRows(state);
        }
    }

    [Command]
    private void ChangesDocSetSingle()
    {
        if (ActiveChangesDocumentState() is { } state)
        {
            state.IsSingleLayout = true;
            if (state.SelectedFileIndex < 0 && state.Files.Count > 0)
            {
                state.SelectedFileIndex = 0;
            }

            ClearChangesDocTextSelection(state, clearReviewSelection: true);
            RebuildChangesDocRows(state);
        }
    }

    [Command]
    private void ChangesDocToggleGuide()
    {
        if (ActiveChangesDocumentState() is { } state)
        {
            state.GuideExpanded = !state.GuideExpanded;
        }
    }

    [Command]
    private void ChangesDocOpenGuideStep(int index)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || index < 0 || index >= state.GuideSteps.Count)
        {
            return;
        }

        var path = state.GuideSteps[index].Path;
        for (var i = 0; i < state.Files.Count; i++)
        {
            if (StringEqualsPath(state.Files[i].Path, path))
            {
                SelectChangesDocFile(state, i, scroll: true);
                return;
            }
        }
    }

    [Command]
    private void ChangesDocToggleCollapsed(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[fileIndex];
        file.IsCollapsed = !file.IsCollapsed;
        ClearChangesDocTextSelection(state, clearReviewSelection: true);
        RebuildChangesDocRows(state);
    }

    [Command]
    private void ChangesDocToggleViewed(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[fileIndex];
        if (IsChangesDocViewed(file))
        {
            UnmarkChangedFileViewedLocally(file.Path, file.Fingerprint);
            file.IsCollapsed = false;
            RefreshChangesDocMarksForFile(file);
            RebuildChangesDocRows(state);
            PersistChangesDocMark(state, file.Path, file.Fingerprint, ReviewMarkKind.Viewed, set: false);
            return;
        }

        if (_backend is not { } backend || _activeLiveSession is not { } session)
        {
            return;
        }

        var workspace = session.WorkspacePath;
        var sessionId = session.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                var blocking = await backend.LoadOpenReviewBlockingAsync(workspace, sessionId).ConfigureAwait(false);
                var open = 0;
                for (var i = 0; i < blocking.Count; i++)
                {
                    if (string.Equals(blocking[i].FilePath, file.Path, StringComparison.Ordinal))
                    {
                        open = blocking[i].Count;
                        break;
                    }
                }

                if (open > 0)
                {
                    EnqueueUiUpdate(() =>
                    {
                        if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                        {
                            state.Message = $"{file.Path} 还有 {open.ToString(CultureInfo.InvariantCulture)} 条未解决的意见：先解决或驳回它们，再标为完成。";
                            state.MessageIsError = true;
                        }
                    });
                    return;
                }

                await backend.SetReviewMarkAsync(workspace, sessionId, ReviewMarkKind.Viewed, file.Path, file.Fingerprint, set: true).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (!string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal) || !IsTabStillOpen(state))
                    {
                        return;
                    }

                    MarkChangedFileViewedLocally(file.Path, file.Fingerprint);
                    file.IsCollapsed = true;
                    RefreshChangesDocMarksForFile(file);
                    RebuildChangesDocRows(state);
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("changes", $"marking '{file.Path}' viewed failed: {ex.Message}");
                EnqueueUiUpdate(() =>
                {
                    if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        state.Message = ex.Message;
                        state.MessageIsError = true;
                    }
                });
            }
        });
    }

    private void PersistChangesDocMark(ChangesDocumentState state, string path, string hash, ReviewMarkKind kind, bool set)
    {
        if (_backend is not { } backend || _activeLiveSession is not { } session)
        {
            return;
        }

        var workspace = session.WorkspacePath;
        var sessionId = session.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                await backend.SetReviewMarkAsync(workspace, sessionId, kind, path, hash, set).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("changes", $"persisting review mark for '{path}' failed: {ex.Message}");
                EnqueueUiUpdate(() =>
                {
                    if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        state.Message = ex.Message;
                        state.MessageIsError = true;
                    }
                });
            }
        });
    }

    [Command]
    private void ChangesDocShowMarkdownPreview(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[fileIndex];
        file.IsMarkdownPreview = true;
        ClearChangesDocTextSelection(state, clearReviewSelection: true);
        RebuildChangesDocRows(state);
    }

    [Command]
    private void ChangesDocShowMarkdownSource(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[fileIndex];
        file.IsMarkdownPreview = false;
        ClearChangesDocTextSelection(state, clearReviewSelection: true);
        RebuildChangesDocRows(state);
    }

    [Command]
    private void ChangesDocCopyPath(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        SetClipboard(state.Files[fileIndex].Path);
        _statusMessage = "已复制路径：" + state.Files[fileIndex].Path;
    }

    [Command]
    private void ChangesDocOpenFile(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[fileIndex];
        if (file.StatusCode == "D")
        {
            return;
        }

        var root = state.WorkspacePath;
        var fullPath = Path.Combine(root, file.Path);
        OpenCodeFileTab(fullPath, file.Path);
    }

    [Command]
    private void ChangesDocRevertFile(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[fileIndex];
        if (!CanRevertChangesDocFile(state, file) || file.IsReverting)
        {
            return;
        }

        _changesDocRevertConfirmFileIndex = fileIndex;
        _changesDocRevertConfirmPath = file.Path;
    }

    [Command]
    private void DismissChangesDocRevertConfirm()
    {
        _changesDocRevertConfirmFileIndex = -1;
        _changesDocRevertConfirmPath = string.Empty;
    }

    [Command]
    private void ConfirmChangesDocRevert()
    {
        var state = ActiveChangesDocumentState();
        var fileIndex = _changesDocRevertConfirmFileIndex;
        _changesDocRevertConfirmFileIndex = -1;
        _changesDocRevertConfirmPath = string.Empty;
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[fileIndex];
        if (!CanRevertChangesDocFile(state, file) || file.IsReverting)
        {
            return;
        }

        if (_backend is not { } backend || _activeLiveSession is not { } session)
        {
            return;
        }

        var workspace = session.WorkspacePath;
        var fromRef = _scopeFromRef;
        var toRef = _scopeToRef;
        var includeUntracked = _scopeIncludeUntracked;
        file.IsReverting = true;
        state.Message = string.Empty;
        state.MessageIsError = false;
        _ = Task.Run(async () =>
        {
            RevertResult result;
            try
            {
                result = await backend
                    .RevertChangeFileAsync(workspace, file.Path, fromRef, toRef, includeUntracked, ignoreWhitespace: false)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("changes", $"reverting '{file.Path}' failed: {ex.Message}");
                result = new RevertResult(RevertOutcome.Unsupported, ex.Message);
            }

            EnqueueUiUpdate(() =>
            {
                file.IsReverting = false;
                if (!string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal))
                {
                    return;
                }

                if (!result.Succeeded)
                {
                    state.Message = ChangesDocRevertFailure(result.Outcome);
                    state.MessageIsError = true;
                    return;
                }

                ShowChangesDocRevertUndo(file.Path, result.Receipt);
                StartLoadChangesDocument(state, preserveState: false);
                RefreshLiveGitSnapshot(readShipState: false);
                LoadLiveReviewMarks();
            });
        });
    }

    [Command]
    private void ChangesDocRevertBlock(int fileIndex, int blockIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[fileIndex];
        if (!CanRevertChangesDocFile(state, file) || file.IsReverting)
        {
            return;
        }

        if (_backend is not { } backend || _activeLiveSession is not { } session)
        {
            return;
        }

        var workspace = session.WorkspacePath;
        var fromRef = _scopeFromRef;
        var toRef = _scopeToRef;
        var includeUntracked = _scopeIncludeUntracked;
        var ignoreWhitespace = state.IgnoreWhitespace;
        file.IsReverting = true;
        state.Message = string.Empty;
        state.MessageIsError = false;
        _ = Task.Run(async () =>
        {
            RevertResult result;
            try
            {
                result = await backend
                    .RevertChangeBlockAsync(workspace, file.Path, blockIndex, fromRef, toRef, includeUntracked, ignoreWhitespace)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("changes", $"reverting block {blockIndex} of '{file.Path}' failed: {ex.Message}");
                result = new RevertResult(RevertOutcome.Unsupported, ex.Message);
            }

            EnqueueUiUpdate(() =>
            {
                file.IsReverting = false;
                if (!string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal))
                {
                    return;
                }

                if (!result.Succeeded)
                {
                    state.Message = ChangesDocRevertFailure(result.Outcome);
                    state.MessageIsError = true;
                    return;
                }

                ShowChangesDocRevertUndo(file.Path, result.Receipt);
                StartLoadChangesDocument(state, preserveState: true);
                RefreshLiveGitSnapshot(readShipState: false);
                LoadLiveReviewMarks();
            });
        });
    }

    private static string ChangesDocRevertFailure(RevertOutcome outcome) => outcome switch
    {
        RevertOutcome.FileChanged => Loc.Instance["changes.review.revert.fileChanged"],
        RevertOutcome.Unsupported => Loc.Instance["changes.review.revert.unsupported"],
        RevertOutcome.Missing => Loc.Instance["changes.review.revert.missing"],
        _ => "无法撤销。",
    };

    private void ShowChangesDocRevertUndo(string path, RevertReceipt? receipt)
    {
        var sequence = Interlocked.Increment(ref _changesDocRevertSequence);
        var key = "revert:" + path + "#" + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (receipt is null)
        {
            ForgeNotificationCenter.Current.Notify(
                ForgeNotificationLevel.Success,
                new LocText("changes.review.reverted.title"),
                LocText.Literal(path),
                key);
            return;
        }

        ForgeNotificationCenter.Current.Notify(
            ForgeNotificationLevel.Success,
            new LocText("changes.review.reverted.title"),
            LocText.Literal(path),
            key,
            new ForgeNotificationAction(new LocText("changes.review.undo"), () => _ = UndoChangesDocRevertAsync(receipt)));
    }

    private async Task UndoChangesDocRevertAsync(RevertReceipt receipt)
    {
        UndoOutcome outcome;
        try
        {
            outcome = await Task.Run(() => ChangeBlockReverter.UndoAsync(receipt)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("changes", $"undoing revert failed: {ex.Message}");
            EnqueueUiUpdate(() => ForgeNotificationCenter.Current.Notify(
                ForgeNotificationLevel.Error,
                new LocText("changes.review.undo.title"),
                LocText.Literal(ex.Message),
                "revert-undo:" + receipt.FullPath));
            return;
        }

        EnqueueUiUpdate(() =>
        {
            if (outcome == UndoOutcome.Restored)
            {
                ForgeNotificationCenter.Current.Notify(
                    ForgeNotificationLevel.Success,
                    new LocText("changes.review.undo.done"),
                    LocText.Literal(receipt.FullPath),
                    "revert-undo-done:" + receipt.FullPath);
                var state = FindChangesDocumentState();
                if (state is not null)
                {
                    StartLoadChangesDocument(state, preserveState: true);
                }

                RefreshLiveGitSnapshot(readShipState: false);
                LoadLiveReviewMarks();
            }
            else
            {
                ForgeNotificationCenter.Current.Notify(
                    ForgeNotificationLevel.Error,
                    new LocText("changes.review.undo.title"),
                    new LocText("changes.review.undo.failed"),
                    "revert-undo:" + receipt.FullPath);
            }
        });
    }

    [Command]
    private void ChangesDocToggleBlockKept(int fileIndex, int blockIndex)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[fileIndex];
        if (blockIndex < 0 || blockIndex >= file.Blocks.Count)
        {
            return;
        }

        var block = file.Blocks[blockIndex];
        var set = !IsChangesDocBlockKept(file, blockIndex);
        var key = ViewedMarkKey(file.Path, block.Hash);
        if (set)
        {
            _keptMarkKeys.Add(key);
        }
        else
        {
            _keptMarkKeys.Remove(key);
        }

        if (file.BlockKept.Length == file.Blocks.Count)
        {
            file.BlockKept[blockIndex] = set;
        }

        PersistChangesDocMark(state, file.Path, block.Hash, ReviewMarkKind.Kept, set);
    }

    [Command]
    private void ChangesDocToggleFold(int fileIndex, int foldKey)
    {
        var state = ActiveChangesDocumentState();
        if (state is null || fileIndex < 0 || fileIndex >= state.Files.Count || foldKey < 0)
        {
            return;
        }

        var file = state.Files[fileIndex];
        var scrollAnchor = CaptureChangesDocScrollAnchor(state);
        if (file.ExpandedFolds.Remove(foldKey))
        {
            RebuildChangesDocRows(state, scrollAnchor);
            return;
        }

        if (!file.HasFullContext)
        {
            if (!file.CanLoadContextNow || file.LoadingContext)
            {
                return;
            }

            StartLoadChangesDocFullContext(state, fileIndex, file, foldKey);
            return;
        }

        file.ExpandedFolds.Add(foldKey);
        RebuildChangesDocRows(state, scrollAnchor);
    }

    private void StartLoadChangesDocFullContext(ChangesDocumentState state, int fileIndex, ChangesDocFile file, int foldKey)
    {
        if (_backend is not { } backend)
        {
            file.ExpandedFolds.Add(foldKey);
            RebuildChangesDocRows(state, CaptureChangesDocScrollAnchor(state));
            return;
        }

        var workspace = state.WorkspacePath;
        var fromRef = _scopeFromRef;
        var toRef = _scopeToRef;
        var includeUntracked = _scopeIncludeUntracked;
        var ignoreWhitespace = state.IgnoreWhitespace;
        var sessionId = state.SessionId;
        file.LoadingContext = true;
        var initial = file;
        _ = Task.Run(async () =>
        {
            var full = await backend
                .LoadFullScopedDiffAsync(workspace, file.Path, fromRef, toRef, includeUntracked, ignoreWhitespace)
                .ConfigureAwait(false);
            IReadOnlyList<ChangeBlock>? blocks = null;
            var fingerprintOk = false;
            if (full is not null)
            {
                blocks = DiffBlocks.Split(full);
                fingerprintOk = string.Equals(DiffBlocks.Fingerprint(full, blocks), initial.Fingerprint, StringComparison.Ordinal)
                    && blocks.Count == initial.Blocks.Count;
            }

            EnqueueUiUpdate(() =>
            {
                file.LoadingContext = false;
                if (full is null || blocks is null
                    || !IsTabStillOpen(state)
                    || !string.Equals(_activeLiveSession?.Id ?? string.Empty, sessionId, StringComparison.Ordinal))
                {
                    return;
                }

                if (fileIndex < 0 || fileIndex >= state.Files.Count || !ReferenceEquals(state.Files[fileIndex], file))
                {
                    return;
                }

                if (!fingerprintOk)
                {
                    state.Message = "文件内容已变化，请刷新后再展开未改动行。";
                    state.MessageIsError = true;
                    return;
                }

                var scrollAnchor = CaptureChangesDocScrollAnchor(state);
                file.Diff = full;
                file.Blocks = blocks;
                file.HasFullContext = true;
                file.Document = ForgeDiffDocument.FromFileDiff(full, file.Path);
                file.ExpandedFolds.Add(foldKey);
                ClearChangesDocTextSelection(state, clearReviewSelection: true);
                RefreshChangesDocComments(state);
                RebuildChangesDocRows(state, scrollAnchor);
            });
        });
    }

    [Command]
    private void ChangesDocToggleReviewCommentBox()
    {
        var state = ActiveChangesDocumentState();
        if (state is null)
        {
            return;
        }

        var composer = state.ReviewComposer;
        if (composer.IsOpen && !composer.IsExistingDraft)
        {
            if (!composer.IsBusy)
            {
                composer.Close();
            }

            return;
        }

        if (state.ReviewSelectionStart <= 0 || state.ReviewSelectionEnd < state.ReviewSelectionStart)
        {
            state.Message = "先在 diff 中选择若干行，然后点击评论图标。";
            state.MessageIsError = false;
            return;
        }

        if (state.SelectedFileIndex < 0 || state.SelectedFileIndex >= state.Files.Count)
        {
            return;
        }

        var file = state.Files[state.SelectedFileIndex];
        OpenNewReviewComposerFor(
            composer,
            file.Path,
            state.ReviewSelectionSide,
            state.ReviewSelectionStart,
            state.ReviewSelectionEnd);
    }

    private static void SelectChangesDocLine(ChangesDocumentState state, int fileIndex, int lineNo, ReviewCommentSide side)
    {
        if (fileIndex < 0 || fileIndex >= state.Files.Count || lineNo <= 0)
        {
            return;
        }

        state.SelectedFileIndex = fileIndex;
        state.ReviewSelectionStart = lineNo;
        state.ReviewSelectionEnd = lineNo;
        state.ReviewSelectionSide = side;
        state.ReviewSelectionAnchorLine = lineNo;
    }

    [Command]
    private void ChangesDocNextUnviewed()
    {
        var state = ActiveChangesDocumentState();
        if (state is null || state.Files.Count == 0)
        {
            return;
        }

        var start = state.SelectedFileIndex;
        for (var step = 1; step <= state.Files.Count; step++)
        {
            var index = ((start < 0 ? -1 : start) + step + state.Files.Count) % state.Files.Count;
            if (!IsChangesDocViewed(state.Files[index]))
            {
                SelectChangesDocFile(state, index, scroll: true);
                return;
            }
        }
    }

    [Command]
    private void ChangesDocMarkAllDone()
    {
        var state = ActiveChangesDocumentState();
        if (state is null || state.Files.Count == 0)
        {
            return;
        }

        var skipped = new List<string>();
        if (_backend is not { } backend || _activeLiveSession is not { } session)
        {
            return;
        }

        var workspace = session.WorkspacePath;
        var sessionId = session.Id;
        var items = new List<(string FilePath, string ItemHash)>();
        var batch = state.Files.ToArray();
        _ = Task.Run(async () =>
        {
            IReadOnlyList<FileBlockingCount> blocking;
            try
            {
                blocking = await backend.LoadOpenReviewBlockingAsync(workspace, sessionId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("changes", $"reading open review findings failed: {ex.Message}");
                EnqueueUiUpdate(() =>
                {
                    if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        state.Message = ex.Message;
                        state.MessageIsError = true;
                    }
                });
                return;
            }

            var blocked = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < blocking.Count; i++)
            {
                if (blocking[i].FilePath.Length > 0)
                {
                    blocked.Add(blocking[i].FilePath);
                }
            }

            var toMark = new List<string>();
            for (var i = 0; i < batch.Length; i++)
            {
                if (blocked.Contains(batch[i].Path))
                {
                    skipped.Add(batch[i].Path);
                    continue;
                }

                if (!IsChangesDocViewed(batch[i]))
                {
                    toMark.Add(batch[i].Path);
                    items.Add((batch[i].Path, batch[i].Fingerprint));
                }
            }

            try
            {
                if (items.Count > 0)
                {
                    await backend
                        .SetReviewMarksAsync(workspace, sessionId, ReviewMarkKind.Viewed, items)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("changes", $"marking files viewed failed: {ex.Message}");
                EnqueueUiUpdate(() =>
                {
                    if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        state.Message = ex.Message;
                        state.MessageIsError = true;
                    }
                });
                return;
            }

            EnqueueUiUpdate(() =>
            {
                if (!string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal) || !IsTabStillOpen(state))
                {
                    return;
                }

                for (var i = 0; i < toMark.Count; i++)
                {
                    for (var f = 0; f < state.Files.Count; f++)
                    {
                        if (StringEqualsPath(state.Files[f].Path, toMark[i]))
                        {
                            MarkChangedFileViewedLocally(state.Files[f].Path, state.Files[f].Fingerprint);
                            state.Files[f].IsCollapsed = true;
                            break;
                        }
                    }
                }

                RefreshChangesDocMarksForState(state);
                RebuildChangesDocRows(state);
                if (skipped.Count > 0)
                {
                    var named = skipped.Count <= 3
                        ? string.Join(", ", skipped)
                        : string.Join(", ", skipped.GetRange(0, 3)) + ", …";
                    state.Message = $"跳过了 {skipped.Count.ToString(CultureInfo.InvariantCulture)} 个还有未解决意见的文件：{named}";
                    state.MessageIsError = true;
                }
                else
                {
                    state.Message = string.Empty;
                    state.MessageIsError = false;
                }
            });
        });
    }

    private void ReviewSurfaceSendFileForChangesDoc(ChangesDocumentState state)
    {
        var ids = new List<long>();
        for (var i = 0; i < state.Files.Count; i++)
        {
            var file = state.Files[i];
            if (state.IsSingleLayout && i != state.SelectedFileIndex)
            {
                continue;
            }

            for (var c = 0; c < _reviewCommentsRaw.Count; c++)
            {
                var comment = _reviewCommentsRaw[c];
                if (comment.IsDraft && StringEqualsPath(comment.FilePath, file.Path) && !ids.Contains(comment.Id))
                {
                    ids.Add(comment.Id);
                }
            }
        }

        if (ids.Count == 0)
        {
            state.Message = Loc.Instance["review.editor.noDrafts"];
            state.MessageIsError = false;
            return;
        }

        for (var i = 0; i < state.Files.Count; i++)
        {
            var file = state.Files[i];
            for (var c = 0; c < ids.Count; c++)
            {
                if (file.LostComments.Contains(ids[c]))
                {
                    state.Message = ForgeReviewUi.LostTooltip;
                    state.MessageIsError = true;
                    return;
                }
            }
        }

        SendReviewDrafts(ids);
    }

    internal bool IsChangesDocumentOpenForTest => ActiveChangesDocumentState() is not null;
    internal bool IsChangesDocumentSplitForTest => ActiveChangesDocumentState()?.IsSplit ?? false;
    internal int ChangesDocumentFileCountForTest => ActiveChangesDocumentState()?.Files.Count ?? 0;

    internal bool IsChangesDocumentFileViewedForTest(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        return state is not null && fileIndex >= 0 && fileIndex < state.Files.Count && IsChangesDocViewed(state.Files[fileIndex]);
    }

    internal int ChangesDocumentFileCommentCountForTest(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        return state is not null && fileIndex >= 0 && fileIndex < state.Files.Count ? state.Files[fileIndex].Comments.Count : 0;
    }

    internal int ChangesDocumentFirstNewLineForTest()
    {
        var state = ActiveChangesDocumentState();
        if (state is null || state.SelectedFileIndex < 0 || state.SelectedFileIndex >= state.Files.Count)
        {
            return 0;
        }

        var file = state.Files[state.SelectedFileIndex];
        for (var i = 0; i < file.Document.Lines.Count; i++)
        {
            var line = file.Document.Lines[i];
            if (line.Kind != ForgeDiffLineKind.HunkHeader && line.NewLineNo > 0)
            {
                return line.NewLineNo;
            }
        }

        return 0;
    }

    internal void SelectChangesDocumentLineForTest(int line, bool baseSide = false)
    {
        var state = ActiveChangesDocumentState();
        if (state is null)
        {
            return;
        }

        ClearChangesDocTextSelection(state, clearReviewSelection: true);
        SelectChangesDocLine(state, state.SelectedFileIndex, line, baseSide ? ReviewCommentSide.Base : ReviewCommentSide.Worktree);
        Invalidate();
    }

    internal int ChangesDocumentReviewSelectionStartForTest => ActiveChangesDocumentState()?.ReviewSelectionStart ?? 0;

    internal void OpenChangesDocumentForTest() => OpenChangesDocumentTab();

    internal void InvalidateForTest() => Invalidate();

    internal void SelectTabForTest(int index) => SelectTab(index);

    internal void SetBottomMinimizedForTest(bool minimized)
    {
        SetBottomGroupMinimizedWish(minimized);
        Invalidate();
    }

    internal void ShowRightPanelStateForTest(int topTab, int filesSubTab, int artifactsSubTab, int bottomTab)
    {
        _rightTopTabIndex = topTab == 1 ? 1 : 0;
        _rightFilesSubTabIndex = filesSubTab == 1 ? 1 : 0;
        _rightArtifactsSubTabIndex = artifactsSubTab == 1 ? 1 : 0;
        _rightBottomTabIndex = Math.Clamp(bottomTab, 0, 2);
        Invalidate();
    }

    internal bool IsChangesDocumentLoadingForTest => FindChangesDocumentState()?.Loading ?? false;

    internal bool IsChangesDocumentLoadedForTest => FindChangesDocumentState() is { Loading: false, Files.Count: > 0 };

    internal int ChangesDocumentKeptCountForTest(int fileIndex)
    {
        var state = ActiveChangesDocumentState();
        return state is not null && fileIndex >= 0 && fileIndex < state.Files.Count
            ? CountChangesDocKept(state.Files[fileIndex])
            : 0;
    }

    internal void ToggleChangesDocumentBlockKeptForTest(int fileIndex, int blockIndex)
    {
        ChangesDocToggleBlockKept(fileIndex, blockIndex);
        Invalidate();
    }

    internal string ChangesDocumentSelectedFilePathForTest
    {
        get
        {
            var state = ActiveChangesDocumentState();
            return state is not null && state.SelectedFileIndex >= 0 && state.SelectedFileIndex < state.Files.Count
                ? state.Files[state.SelectedFileIndex].Path
                : string.Empty;
        }
    }

    internal async Task<long> SeedChangesDocumentReviewDraftForTestAsync(
        string path,
        int startLine,
        int endLine,
        string body,
        bool anchorFromCurrentDiff,
        bool clampToWorktree)
    {
        var state = ActiveChangesDocumentState();
        var backend = _backend;
        var session = _activeLiveSession;
        if (state is null || backend is null || session is null)
        {
            return 0;
        }

        ChangesDocFile? file = null;
        for (var i = 0; i < state.Files.Count; i++)
        {
            if (StringEqualsPath(state.Files[i].Path, path))
            {
                file = state.Files[i];
                break;
            }
        }

        if (file is null)
        {
            return 0;
        }

        DiffAnchor? anchor = null;
        if (anchorFromCurrentDiff)
        {
            try
            {
                anchor = DiffAnchor.Create(file.Diff, startLine, Math.Max(1, endLine - startLine + 1));
            }
            catch (ArgumentOutOfRangeException)
            {
                return 0;
            }
        }

        var comment = await backend
            .AddReviewDraftOnSideAsync(
                session.WorkspacePath ?? string.Empty,
                session.Id,
                file.Path,
                startLine,
                endLine,
                body,
                ReviewCommentSide.Worktree,
                null,
                clampToWorktree,
                anchor)
            .ConfigureAwait(false);
        UpsertReviewCommentSnapshot(comment);
        return comment.Id;
    }

    internal string ChangesDocumentCommentSlotForTest(string path, long commentId)
    {
        var state = ActiveChangesDocumentState();
        if (state is null)
        {
            return "None";
        }

        var fileIndex = -1;
        for (var i = 0; i < state.Files.Count; i++)
        {
            if (StringEqualsPath(state.Files[i].Path, path))
            {
                fileIndex = i;
                break;
            }
        }

        if (fileIndex < 0)
        {
            return "None";
        }

        var file = state.Files[fileIndex];
        ReviewComment? comment = null;
        for (var i = 0; i < file.Comments.Count; i++)
        {
            if (file.Comments[i].Id == commentId)
            {
                comment = file.Comments[i];
                break;
            }
        }

        if (comment is null)
        {
            return "Missing";
        }

        var headerRowIndex = -1;
        for (var i = 0; i < state.RowList.Count; i++)
        {
            if (state.RowList[i].Kind == ChangesDocRowKind.FileHeader && state.RowList[i].FileIndex == fileIndex)
            {
                headerRowIndex = i;
                break;
            }
        }

        return headerRowIndex < 0
            ? "NoHeader"
            : FindChangesDocCommentSlot(state, headerRowIndex, fileIndex, file, comment).ToString();
    }

    internal string ChangesDocumentFirstFoldLabelForTest(string path)
    {
        var state = ActiveChangesDocumentState();
        if (state is null)
        {
            return string.Empty;
        }

        for (var i = 0; i < state.RowList.Count; i++)
        {
            var row = state.RowList[i];
            if (row.Kind == ChangesDocRowKind.Fold && StringEqualsPath(state.Files[row.FileIndex].Path, path))
            {
                return row.FoldLabel ?? string.Empty;
            }
        }

        return string.Empty;
    }

    internal bool ToggleChangesDocumentFirstFoldForTest(string path)
    {
        var state = ActiveChangesDocumentState();
        if (state is null)
        {
            return false;
        }

        for (var i = 0; i < state.RowList.Count; i++)
        {
            var row = state.RowList[i];
            if (row.Kind == ChangesDocRowKind.Fold && StringEqualsPath(state.Files[row.FileIndex].Path, path))
            {
                ChangesDocToggleFold(row.FileIndex, row.FoldKey);
                Invalidate();
                return true;
            }
        }

        return false;
    }

    internal bool ChangesDocumentFileHasFullContextForTest(string path)
    {
        var state = ActiveChangesDocumentState();
        if (state is null)
        {
            return false;
        }

        for (var i = 0; i < state.Files.Count; i++)
        {
            if (StringEqualsPath(state.Files[i].Path, path))
            {
                return state.Files[i].HasFullContext;
            }
        }

        return false;
    }

    private void RenderChangesDocDialogs(Ui<Command> ui, ForgePalette p)
    {
        if (_changesDocRevertConfirmFileIndex < 0)
        {
            return;
        }

        using (ui.BeginForgeDialog(
            Loc.Instance["changes.review.revertFile.title"],
            DismissChangesDocRevertConfirmCommand,
            ForgeIcons.Close,
            width: 420f,
            id: "changes_doc_revert_confirm"))
        {
            using (ui.BeginForgeDialogBody())
            {
                ui.Text($"{_changesDocRevertConfirmPath} 的改动会还原到对比基线，此操作会直接修改工作区文件。")
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextSecondary)
                    .Wrap();
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(Loc.Instance["automations.banner.cancel"], DismissChangesDocRevertConfirmCommand, ForgeButtonTier.Outlined, size: ForgeButtonSize.Small);
                ui.ForgeButton(Loc.Instance["changes.review.revertFile.confirm"], ConfirmChangesDocRevertCommand, ForgeButtonTier.Primary, size: ForgeButtonSize.Small);
            }
        }
    }
}
