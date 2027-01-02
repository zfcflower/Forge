using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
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
    private enum RichPreviewKind : byte
    {
        Text = 0,
        Image = 1,
        Table = 2,
        Notebook = 3,
        Placeholder = 4,
    }

    private sealed class NotebookCellPreview
    {
        public string CellType { get; init; } = "code";
        public string Source { get; init; } = string.Empty;
        public MarkdownDocument? Markdown { get; set; }
        public List<string> Outputs { get; } = [];
        public bool Truncated { get; set; }
    }

    private sealed class RichPreviewState
    {
        public required RichPreviewKind Kind { get; init; }
        public required string FullPath { get; init; }
        public required string RelativePath { get; init; }
        public long ByteSize { get; set; }
        public bool Loading { get; set; } = true;
        public string? Error { get; set; }
        public string Caption { get; set; } = string.Empty;
        public string? Notice { get; set; }
        public ImageSource? Image { get; set; }
        public List<string>? TableHeaders { get; set; }
        public List<string[]>? TableRows { get; set; }
        public int TableTotalRows { get; set; }
        public List<NotebookCellPreview>? NotebookCells { get; set; }
        public int NotebookTotalCells { get; set; }
        public string PlaceholderBody { get; set; } = string.Empty;
        /// <summary>The parsed table rows or notebook cells were dropped while the tab was off screen.</summary>
        public bool Unloaded { get; set; }
        public ForgeReviewComposerState RegionComposer { get; set; } = new();
        public ReviewRegionAnchor? PendingRegion { get; set; }
        public bool RegionMode { get; set; }
    }

    private sealed class PreviewTabState
    {
        public required string Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string? WorkspaceRoot { get; set; }
        public bool IsReusable { get; set; }
        public bool IsChangesTab { get; init; }
        public bool IsFloating { get; set; }
        public long DragKey { get; set; }
        public int LoadVersion { get; set; }
        public CodeTabState? Code { get; set; }
        public RichPreviewState? Rich { get; set; }
        public ChangesDocumentState? Changes { get; set; }
        public ForgeReviewComposerState? SavedCodeReviewComposer { get; set; }
        public HashSet<long>? SavedLostReviewComments { get; set; }
        public ForgeReviewComposerState? SavedRichRegionComposer { get; set; }
        public ReviewRegionAnchor? SavedRichPendingRegion { get; set; }
        public bool SavedRichRegionMode { get; set; }
    }

    private const string PreviewTabStripId = "preview_tab_strip";
    private const string PreviewTabStripLaneId = "preview_tab_strip_lane";
    private long _nextPreviewDragKey = PreviewTabDragKeyBase;
    private readonly List<int> _previewOverflowTabIndices = [];
    private bool _previewOverflowOpen;
    private long _previewOverflowSignature = -1;
    private const float PreviewMinWidth = 240f;
    private const float PreviewDefaultWidth = 420f;
    private const int PreviewTableMaxColumns = 40;
    private const int PreviewNotebookMaxCells = 120;
    private const int PreviewMaxTextBytes = 8 * 1024 * 1024;
    private const int PreviewUnloadTextMinChars = 512 * 1024;

    private readonly List<PreviewTabState> _previewTabs = [];
    private readonly List<ForgeChromeTabSpec<Command>> _previewTabSpecs = [];
    private int _activePreviewTabIndex = -1;
    private int _previewContextTabIndex = -1;
    private float _previewWidth = PreviewDefaultWidth;
    private float _dragStartPreviewWidth;
    private bool _previewCoveringMain;
    private bool _previewPaneActive;
    private PreviewTabState? _pendingPreviewFocusTab;
    private bool _previewMinimized;
    private bool _previewFloatingWithFiles;
    private PreviewTabState? _commandPreviewTabOverride;
    private readonly PointerDrag _splitterFloatingPreviewDrag = new();
    private float _floatingWindowWidth;
    private float _dragStartFloatingPreviewWidth;
    private readonly PointerDrag _splitterPreviewDrag = new();
    private readonly PointerDrag _richImageRegionDrag = new();
    private readonly PointerDrag _richTableCellDrag = new();
    private ForgeReviewComposerState? _focusedReviewComposer;
    private string _activeReviewSurfacePath = string.Empty;
    private string _activeReviewSurfaceChangesPath = string.Empty;
    private int _rightDrawerPanel = -1;

    private static readonly PartialComparer PathComparison = new();

    private sealed class PartialComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) =>
            string.Equals(x, y, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        public int GetHashCode(string obj) =>
            (OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).GetHashCode(obj);
    }

    private bool HasPreviewTabs
    {
        get
        {
            for (var i = 0; i < _previewTabs.Count; i++)
            {
                if (!_previewTabs[i].IsFloating)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private bool HasAnyPreviewTabs => _previewTabs.Count > 0;

    private PreviewTabState? ContextPreviewTab => _commandPreviewTabOverride ?? ActivePreviewTab;

    private PreviewTabState? ActivePreviewTab =>
        _activePreviewTabIndex >= 0 && _activePreviewTabIndex < _previewTabs.Count && !_previewTabs[_activePreviewTabIndex].IsFloating
            ? _previewTabs[_activePreviewTabIndex]
            : null;

    private int FindPreviewTabIndexById(string tabId)
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (string.Equals(_previewTabs[i].Id, tabId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private void NormalizeActivePreviewTab()
    {
        if (_previewTabs.Count == 0)
        {
            _activePreviewTabIndex = -1;
            _previewCoveringMain = false;
            _previewPaneActive = false;
            _previewMinimized = false;
            return;
        }

        if (_activePreviewTabIndex >= 0 && _activePreviewTabIndex < _previewTabs.Count && !_previewTabs[_activePreviewTabIndex].IsFloating)
        {
            return;
        }

        var from = Math.Clamp(_activePreviewTabIndex, 0, _previewTabs.Count - 1);
        var chosen = -1;
        for (var i = from; i < _previewTabs.Count; i++)
        {
            if (!_previewTabs[i].IsFloating)
            {
                chosen = i;
                break;
            }
        }

        for (var i = from - 1; chosen < 0 && i >= 0; i--)
        {
            if (!_previewTabs[i].IsFloating)
            {
                chosen = i;
            }
        }

        _activePreviewTabIndex = chosen;
        if (chosen < 0)
        {
            _previewCoveringMain = false;
            _previewMinimized = false;
            _previewPaneActive = false;
            return;
        }

        if (!_previewTabs[chosen].IsFloating)
        {
            EnsurePreviewTabLoaded(_previewTabs[chosen]);
        }
    }

    private bool IsPreviewLeftOfFiles()
    {
        var inspector = Array.IndexOf(_regionOrder, WorkbenchRegion.Inspector);
        var main = Array.IndexOf(_regionOrder, WorkbenchRegion.Main);
        return inspector > main;
    }

    private float EffectivePreviewWidth()
    {
        if (!_showRightInspector || !_rightPinned || !HasPreviewTabs || _previewFloatingWithFiles)
        {
            return 0f;
        }

        var windowWidth = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1440f;
        var sidebar = 0f;
        if (_showLeftSidebar)
        {
            sidebar = _leftPinned ? _sidebarWidth : DockAutoHideWidth;
        }

        var mainMin = MainMinWidth;
        var gaps = IsRegionVisible(WorkbenchRegion.Sidebar) ? 2f : 1f;
        var filesWidth = AnyDockedRightTopPage || AnyDockedRightBottomPage ? _inspectorWidth + 1f : 0f;
        var available = windowWidth - sidebar - filesWidth - mainMin - gaps;
        if (available < PreviewMinWidth)
        {
            return 0f;
        }

        return MathF.Min(_previewWidth, available);
    }

    private bool IsPreviewColumnVisible => EffectivePreviewWidth() > 0f;

    private void SelectPreviewTabIndex(
        int index,
        bool userActivated = true,
        int revealStartLine = 0,
        int revealEndLine = 0,
        long revealCommentId = 0,
        bool? requestedMarkdownPreview = null)
    {
        if (index < 0 || index >= _previewTabs.Count || _previewTabs[index].IsFloating)
        {
            return;
        }

        _activePreviewTabIndex = index;
        _previewMinimized = false;
        if (_commandPreviewTabOverride is { IsFloating: false })
        {
            _commandPreviewTabOverride = _previewTabs[index];
        }

        if (userActivated)
        {
            _previewPaneActive = true;
        }

        var selectedTab = _previewTabs[index];
        EnsurePreviewTabLoaded(selectedTab, revealStartLine, revealEndLine, revealCommentId, requestedMarkdownPreview);
        FocusCodeEditorIfReady(selectedTab);
    }

    private void EnsurePreviewTabLoaded(
        PreviewTabState tab,
        int revealStartLine = 0,
        int revealEndLine = 0,
        long revealCommentId = 0,
        bool? requestedMarkdownPreview = null)
    {
        if (tab.IsChangesTab || tab.Changes is not null)
        {
            return;
        }

        if (tab.Code is { UnloadedText: true } || tab.Rich is { Unloaded: true })
        {
            ReloadPreviewTab(tab, revealStartLine, revealEndLine, revealCommentId, requestedMarkdownPreview);
            return;
        }

        if (tab.Rich is { Kind: RichPreviewKind.Image, Image: null, Loading: false, Error: null })
        {
            var ws = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty;
            StartLoadRichPreviewImage(tab, ws, ++tab.LoadVersion);
        }
    }

    /// <summary>Reloads a preview tab whose content was unloaded while it sat inactive.</summary>
    private void ReloadPreviewTab(
        PreviewTabState tab,
        int revealStartLine = 0,
        int revealEndLine = 0,
        long revealCommentId = 0,
        bool? requestedMarkdownPreview = null)
    {
        if (tab.IsChangesTab)
        {
            return;
        }

        var startMarkdownPreview = requestedMarkdownPreview ?? tab.Code is { IsMarkdownPreview: true };
        if (tab.Code is { } oldCode)
        {
            tab.SavedCodeReviewComposer = oldCode.ReviewComposer;
            tab.SavedLostReviewComments = oldCode.LostReviewComments;
        }

        if (tab.Rich is { } oldRich)
        {
            tab.SavedRichRegionComposer = oldRich.RegionComposer;
            tab.SavedRichPendingRegion = oldRich.PendingRegion;
            tab.SavedRichRegionMode = oldRich.RegionMode;
        }

        DisposePreviewContent(tab, discardReviewState: false);
        tab.LoadVersion++;
        tab.Code = null;
        tab.Rich = null;
        LoadPreviewTabContent(
            tab,
            revealStartLine: revealStartLine,
            revealEndLine: revealEndLine,
            revealCommentId: revealCommentId,
            startMarkdownPreview: startMarkdownPreview);
    }

    private void FocusCodeEditorIfReady(PreviewTabState tab)
    {
        if (!_previewPaneActive || !ReferenceEquals(tab, ActivePreviewTab))
        {
            return;
        }

        if (tab.Code is not { IsImageFile: false } code)
        {
            _pendingPreviewFocusTab = tab.Code is null && tab.Rich is null ? tab : null;
            return;
        }

        _pendingPreviewFocusTab = null;
        if (code.ReviewComposer.IsOpen
            || (code.IsMarkdownFile && code.IsMarkdownPreview)
            || HasOtherEditingFocus())
        {
            return;
        }

        Focus(ForgeCodeDiffView.CodeEditorFieldId);
    }

    private void CompletePendingCodeEditorFocus(PreviewTabState tab)
    {
        if (!ReferenceEquals(_pendingPreviewFocusTab, tab))
        {
            return;
        }

        _pendingPreviewFocusTab = null;
        if (!HasOtherEditingFocus())
        {
            FocusCodeEditorIfReady(tab);
        }
    }

    private bool HasOtherEditingFocus() =>
        FocusIsIn(ComposerEditorId)
        || FocusIsIn(SidebarSearchId)
        || FocusIsIn("code_editor_find")
        || FocusIsIn("code_editor_replace")
        || FocusIsIn("live_terminal_input")
        || FocusIsIn(ForgeReviewUi.ComposerCardId)
        || FocusIsIn(ForgeReviewUi.RegionComposerCardId);

    private void OpenPreviewFileTab(
        string fullPath,
        string relativePath,
        string? workspaceRootOverride = null,
        bool newTab = false,
        int revealStartLine = 0,
        int revealEndLine = 0,
        long revealCommentId = 0,
        bool startMarkdownPreview = false)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        var normalizedFull = NormalizePreviewFullPath(fullPath);
        var normalizedRel = NormalizeRelativePath(relativePath);
        var fileName = Path.GetFileName(normalizedRel);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = normalizedRel;
        }

        var existingIndex = FindPreviewTabByFullPath(normalizedFull);
        if (existingIndex >= 0)
        {
            var existing = _previewTabs[existingIndex];
            if (existing.IsFloating)
            {
                RaiseFloatingPreviewWindow(existing);
                return;
            }

            if (newTab && existing.IsReusable)
            {
                existing.IsReusable = false;
                existing.Id = PinnedPreviewId(normalizedFull);
            }

            SelectPreviewTabIndex(
                existingIndex,
                revealStartLine: revealStartLine,
                revealEndLine: revealEndLine,
                revealCommentId: revealCommentId,
                requestedMarkdownPreview: startMarkdownPreview ? true : null);
            RevealOpenPreview(existing, revealStartLine, revealEndLine, revealCommentId, startMarkdownPreview);
            RevealPreviewTab(existing);
            _statusMessage = normalizedRel;
            return;
        }

        PreviewTabState tab;
        if (newTab)
        {
            tab = new PreviewTabState
            {
                Id = PinnedPreviewId(normalizedFull),
                Title = fileName,
                FullPath = normalizedFull,
                RelativePath = normalizedRel,
                WorkspaceRoot = workspaceRootOverride,
                IsReusable = false,
                DragKey = _nextPreviewDragKey++,
            };
            _previewTabs.Add(tab);
            SelectPreviewTabIndex(_previewTabs.Count - 1);
        }
        else
        {
            var reusableIndex = _previewTabs.FindIndex(static t => t.IsReusable && !t.IsFloating);
            if (reusableIndex >= 0)
            {
                tab = _previewTabs[reusableIndex];
                DisposePreviewContent(tab);
                tab.LoadVersion++;
                tab.Id = ReusablePreviewId;
                tab.Title = fileName;
                tab.FullPath = normalizedFull;
                tab.RelativePath = normalizedRel;
                tab.WorkspaceRoot = workspaceRootOverride;
                tab.IsReusable = true;
                tab.Code = null;
                tab.Rich = null;
                SelectPreviewTabIndex(reusableIndex);
            }
            else
            {
                tab = new PreviewTabState
                {
                    Id = ReusablePreviewId,
                    Title = fileName,
                    FullPath = normalizedFull,
                    RelativePath = normalizedRel,
                    WorkspaceRoot = workspaceRootOverride,
                    IsReusable = true,
                    DragKey = _nextPreviewDragKey++,
                };
                _previewTabs.Add(tab);
                SelectPreviewTabIndex(_previewTabs.Count - 1);
            }
        }

        tab.LoadVersion++;
        LoadPreviewTabContent(tab, revealStartLine, revealEndLine, revealCommentId, startMarkdownPreview);
        RevealPreviewTab(tab);
        _statusMessage = normalizedRel;
        RefreshTelemetryText();
    }

    private void RevealPreviewTab(PreviewTabState tab)
    {
        if (_previewFloatingWithFiles)
        {
            foreach (var entry in _floatingItemApps)
            {
                if (entry.Key.Kind == ForgeFloatingItemKind.RightTopPage && entry.Key.RidesPreview)
                {
                    entry.Value.ScrollElementIntoView(tab.Id);
                    return;
                }
            }

            return;
        }

        if (!_showRightInspector || !HasPreviewTabs)
        {
            return;
        }

        var visible = _rightPinned
            ? EffectivePreviewWidth() > 0f
            : _rightDrawerPanel is 0 or 2 && !_previewFloatingWithFiles;
        if (!visible)
        {
            return;
        }

        ScrollIntoView(tab.Id);
    }

    private const string ReusablePreviewId = "preview-file";

    private static string PinnedPreviewId(string fullPath) => "file:" + fullPath;

    private static string NormalizePreviewFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private int FindPreviewTabByFullPath(string fullPath)
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (PathComparison.Equals(_previewTabs[i].FullPath, fullPath))
            {
                return i;
            }
        }

        return -1;
    }

    private void RevealOpenPreview(
        PreviewTabState tab,
        int revealStartLine,
        int revealEndLine,
        long revealCommentId,
        bool startMarkdownPreview)
    {
        if (tab.Code is { } state)
        {
            if (revealStartLine > 0 && !state.IsImageFile && !state.IsMarkdownPreview)
            {
                var line = RevealCodeLines(state, revealStartLine, revealEndLine);
                if (line > 0)
                {
                    ScrollToCodeLine(state, line - 1);
                }
            }

            if (startMarkdownPreview && state.IsMarkdownFile && !state.IsImageFile)
            {
                EnableMarkdownPreview(state);
            }

            if (revealCommentId > 0 && FindReviewCommentById(revealCommentId) is { } comment)
            {
                RevealReviewComment(state.ReviewComposer, comment);
            }
        }
    }

    private void LoadPreviewTabContent(
        PreviewTabState tab,
        int revealStartLine,
        int revealEndLine,
        long revealCommentId,
        bool startMarkdownPreview)
    {
        var fullPath = tab.FullPath;
        var relativePath = tab.RelativePath;
        var workspaceRoot = tab.WorkspaceRoot;
        var version = tab.LoadVersion;
        var isImage = IsPreviewImagePath(relativePath) || IsIcoImagePath(relativePath);

        if (_backend is null)
        {
            return;
        }

        var workspaceDir = workspaceRoot ?? _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        if (isImage)
        {
            tab.Rich = new RichPreviewState
            {
                Kind = RichPreviewKind.Image,
                FullPath = fullPath,
                RelativePath = relativePath,
                Caption = "Image preview",
            };
            StartLoadRichPreviewImage(tab, workspaceDir, version);
            return;
        }

        _ = Task.Run(async () =>
        {
            RichPreviewState? rich = null;
            CodeTabState? code = null;
            var isRich = false;
            try
            {
                var kind = ClassifyPreviewKindByExtension(relativePath);
                if (kind == RichPreviewKind.Table || kind == RichPreviewKind.Notebook || kind == RichPreviewKind.Placeholder)
                {
                    rich = await LoadRichPreviewAsync(fullPath, relativePath, kind).ConfigureAwait(false);
                    isRich = true;
                }
                else
                {
                    var firstBytes = ReadPreviewHead(fullPath);
                    if (IsLfsPointer(firstBytes))
                    {
                        rich = BuildPlaceholder(fullPath, relativePath, RichPreviewKind.Placeholder, GetLfsPlaceholderText());
                        isRich = true;
                    }
                    else
                    {
                        var info = new FileInfo(fullPath);
                        if (!info.Exists)
                        {
                            rich = BuildPlaceholder(fullPath, relativePath, RichPreviewKind.Placeholder, Loc.Instance.Format("files.missing", fullPath));
                            isRich = true;
                        }
                        else if (info.Length > PreviewMaxTextBytes)
                        {
                            rich = BuildPlaceholder(fullPath, relativePath, RichPreviewKind.Placeholder, FormatLargeText(info.Length));
                            isRich = true;
                        }
                        else
                        {
                            var res = await ForgeBackendService.ReadWorkspaceFileAsync(workspaceDir, fullPath).ConfigureAwait(false);
                            if (!res.Ok)
                            {
                                rich = BuildPlaceholder(fullPath, relativePath, RichPreviewKind.Placeholder, res.Error ?? Loc.Instance["files.readFailed"]);
                                isRich = true;
                            }
                            else
                            {
                                var outsideWorkspace = false;
                                if (!string.IsNullOrWhiteSpace(workspaceDir))
                                {
                                    try
                                    {
                                        var relativeToWorkspace = Path.GetRelativePath(workspaceDir, fullPath);
                                        outsideWorkspace = relativeToWorkspace.StartsWith("..", StringComparison.Ordinal)
                                            || Path.IsPathRooted(relativeToWorkspace);
                                    }
                                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                                    {
                                        Forge.Logging.ForgeLog.Warn("workspace", $"could not classify workspace path '{fullPath}': {ex.Message}");
                                        outsideWorkspace = true;
                                    }
                                }

                                code = CreateCodeTabState(fullPath, relativePath, res.Content, isReadOnly: outsideWorkspace, workspaceRoot: workspaceRoot);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
            {
                rich = BuildPlaceholder(fullPath, relativePath, RichPreviewKind.Placeholder, ex.Message);
                isRich = true;
            }

            EnqueueUiUpdate(() =>
            {
                var idx = _previewTabs.FindIndex(t => ReferenceEquals(t, tab) || (string.Equals(t.Id, tab.Id, StringComparison.Ordinal) && t.LoadVersion == version));
                if (idx < 0)
                {
                    rich?.Image?.Dispose();
                    return;
                }

                var liveTab = _previewTabs[idx];
                if (liveTab.LoadVersion != version)
                {
                    rich?.Image?.Dispose();
                    return;
                }

                if (isRich && rich is not null)
                {
                    FinishRichPreviewState(rich);
                    if (liveTab.SavedRichRegionComposer is { } savedComposer)
                    {
                        rich.RegionComposer = savedComposer;
                        rich.PendingRegion = liveTab.SavedRichPendingRegion;
                        rich.RegionMode = liveTab.SavedRichRegionMode;
                    }

                    liveTab.SavedRichRegionComposer = null;
                    liveTab.SavedRichPendingRegion = null;
                    liveTab.SavedRichRegionMode = false;
                    liveTab.Rich = rich;
                    liveTab.Code = null;
                }
                else if (code is not null)
                {
                    if (liveTab.SavedCodeReviewComposer is { } savedComposer)
                    {
                        code.ReviewComposer = savedComposer;
                        if (liveTab.SavedLostReviewComments is { } lost)
                        {
                            code.LostReviewComments.Clear();
                            code.LostReviewComments.UnionWith(lost);
                        }
                    }

                    liveTab.SavedCodeReviewComposer = null;
                    liveTab.SavedLostReviewComments = null;
                    liveTab.Code = code;
                    liveTab.Rich = null;
                    EnsureCodeTabTokenized(code);
                    EnsureCodeLspForState(code);
                    if (startMarkdownPreview && code.IsMarkdownFile)
                    {
                        EnableMarkdownPreview(code);
                    }

                    RevealOpenPreview(liveTab, revealStartLine, revealEndLine, revealCommentId, startMarkdownPreview);
                    CompletePendingCodeEditorFocus(liveTab);
                }

                RefreshPreviewTabTitle(liveTab);
            });
        });
    }

    private void StartLoadRichPreviewImage(PreviewTabState tab, string workspaceDir, int version)
    {
        if (tab.Rich is not { } state)
        {
            return;
        }

        state.Loading = true;
        state.Error = null;
        if (_backend is not { } backend)
        {
            state.Loading = false;
            state.Error = Loc.Instance.Format("files.preview.image.decodeFailed", state.RelativePath);
            return;
        }

        var fullPath = tab.FullPath;
        var relativePath = tab.RelativePath;
        _ = Task.Run(async () =>
        {
            ImageSource? preview = null;
            string? error = null;
            try
            {
                var res = await backend.ReadPreviewImageAsync(fullPath).ConfigureAwait(false);
                if (res.Bytes is null)
                {
                    error = res.Error ?? Loc.Instance.Format("files.preview.image.decodeFailed", state.RelativePath);
                }
                else
                {
                    var imageBytes = IsIcoBytes(res.Bytes) ? ExtractIcoFrame(res.Bytes) : res.Bytes;
                    if (imageBytes is null)
                    {
                        error = Loc.Instance.Format("files.preview.image.decodeFailed", state.RelativePath);
                    }
                    else
                    {
                        preview = ImageSource.FromEncoded(imageBytes);
                        if (!preview.Wait(TimeSpan.FromSeconds(30)) || preview.State == ImageState.Failed)
                        {
                            error = Loc.Instance.Format("files.preview.image.decodeFailed", state.RelativePath)
                                + (string.IsNullOrEmpty(preview.Error) ? string.Empty : " " + preview.Error);
                            preview.Dispose();
                            preview = null;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = Loc.Instance.Format("files.preview.image.decodeFailed", state.RelativePath) + " " + ex.Message;
            }

            EnqueueUiUpdate(() =>
            {
                if (tab.LoadVersion != version || !_previewTabs.Contains(tab) || !ReferenceEquals(tab.Rich, state))
                {
                    preview?.Dispose();
                    return;
                }

                state.Loading = false;
                state.Error = error;
                state.Image?.Dispose();
                state.Image = preview;
                state.Caption = FormatPreviewCaption(fullPath, relativePath);
            });
        });
    }

    private async Task<RichPreviewState> LoadRichPreviewAsync(string fullPath, string relativePath, RichPreviewKind kind)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            return BuildPlaceholder(fullPath, relativePath, RichPreviewKind.Placeholder, "File not found: " + fullPath);
        }

        if (kind == RichPreviewKind.Placeholder)
        {
            var extension = Path.GetExtension(relativePath);
            if (string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase))
            {
                return BuildPlaceholder(fullPath, relativePath, RichPreviewKind.Placeholder, Loc.Instance["files.preview.pdf.reason"]);
            }

            return BuildPlaceholder(fullPath, relativePath, RichPreviewKind.Placeholder, "No inline preview for this file type.");
        }

        var text = await File.ReadAllTextAsync(fullPath).ConfigureAwait(false);
        if (kind == RichPreviewKind.Table)
        {
            var separator = string.Equals(Path.GetExtension(relativePath), ".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
            var maxRows = Math.Max(1, _filesCsvMaxRows);
            var rows = ParseTablePreview(text, separator, maxRows, PreviewTableMaxColumns, out var totalRows);
            var state = new RichPreviewState
            {
                Kind = RichPreviewKind.Table,
                FullPath = fullPath,
                RelativePath = relativePath,
                ByteSize = info.Length,
                Loading = false,
                Caption = FormatPreviewCaption(fullPath, relativePath),
                TableTotalRows = totalRows,
                TableHeaders = rows.Count > 0 ? [.. rows[0]] : [],
                TableRows = rows.Count > 1 ? rows.GetRange(1, rows.Count - 1) : [],
            };
            if (totalRows > maxRows)
            {
                state.Notice = Loc.Instance.Format("files.preview.table.rowsSkipped", maxRows, totalRows - maxRows);
            }

            return state;
        }

        var notebook = ParseNotebookPreview(text, PreviewNotebookMaxCells, _filesNotebookOutputChars, out var totalCells);
        var notebookState = new RichPreviewState
        {
            Kind = RichPreviewKind.Notebook,
            FullPath = fullPath,
            RelativePath = relativePath,
            ByteSize = info.Length,
            Loading = false,
            Caption = FormatPreviewCaption(fullPath, relativePath),
            NotebookCells = notebook,
            NotebookTotalCells = totalCells,
        };
        if (totalCells > PreviewNotebookMaxCells)
        {
            notebookState.Notice = Loc.Instance["files.preview.truncated"];
        }

        return notebookState;
    }

    private static RichPreviewState BuildPlaceholder(string fullPath, string relativePath, RichPreviewKind kind, string body)
    {
        long size = 0;
        try
        {
            var info = new FileInfo(fullPath);
            size = info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            size = 0;
        }

        return new RichPreviewState
        {
            Kind = kind,
            FullPath = fullPath,
            RelativePath = relativePath,
            ByteSize = size,
            Loading = false,
            Caption = FormatPreviewCaption(fullPath, relativePath),
            PlaceholderBody = body,
        };
    }

    private static void FinishRichPreviewState(RichPreviewState state)
    {
        state.Loading = false;
        state.Caption = FormatPreviewCaption(state.FullPath, state.RelativePath);
    }

    private static string FormatPreviewCaption(string fullPath, string relativePath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            return info.Exists
                ? string.Create(CultureInfo.InvariantCulture, $"{relativePath} · {info.Length} B")
                : relativePath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return relativePath;
        }
    }

    private static string FormatLargeText(long size) =>
        string.Create(CultureInfo.InvariantCulture, $"File is too large for the inline editor ({size} B > {PreviewMaxTextBytes} B).");

    private static byte[] ReadPreviewHead(string fullPath)
    {
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024, FileOptions.SequentialScan);
            var count = (int)Math.Min(512, stream.Length);
            var buffer = new byte[count];
            stream.ReadExactly(buffer);
            return buffer;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsLfsPointer(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith("version https://git-lfs.github.com/spec/v1"u8);

    private static bool IsPreviewImagePath(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg";

    private static bool IsIcoImagePath(string path) =>
        string.Equals(Path.GetExtension(path), ".ico", StringComparison.OrdinalIgnoreCase);

    private static bool IsIcoBytes(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 6 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 1 && bytes[3] == 0;

    private static byte[]? ExtractIcoFrame(byte[] bytes)
    {
        if (!IsIcoBytes(bytes))
        {
            return null;
        }

        var count = BitConverter.ToUInt16(bytes, 4);
        if (count == 0 || bytes.Length < 6 + (count * 16))
        {
            return null;
        }

        var bestOffset = -1;
        var bestLength = 0;
        var bestArea = -1;
        for (var i = 0; i < count; i++)
        {
            var entry = 6 + (i * 16);
            var width = bytes[entry] == 0 ? 256 : bytes[entry];
            var height = bytes[entry + 1] == 0 ? 256 : bytes[entry + 1];
            var length = BitConverter.ToInt32(bytes, entry + 8);
            var offset = BitConverter.ToInt32(bytes, entry + 12);
            if (length <= 0 || offset < 0 || offset > bytes.Length - length)
            {
                continue;
            }

            var area = width * height;
            if (area > bestArea)
            {
                bestArea = area;
                bestOffset = offset;
                bestLength = length;
            }
        }

        if (bestOffset < 0)
        {
            return null;
        }

        var frame = new byte[bestLength];
        Buffer.BlockCopy(bytes, bestOffset, frame, 0, bestLength);
        if (frame.Length >= 8 && frame[0] == 0x89 && frame[1] == 0x50 && frame[2] == 0x4E && frame[3] == 0x47)
        {
            return frame;
        }

        return ConvertIcoDibToBmp(frame);
    }

    private static byte[]? ConvertIcoDibToBmp(byte[] dib)
    {
        if (dib.Length < 40)
        {
            return null;
        }

        var headerSize = BitConverter.ToInt32(dib, 0);
        if (headerSize < 40 || headerSize > dib.Length)
        {
            return null;
        }

        var width = BitConverter.ToInt32(dib, 4);
        var rawHeight = BitConverter.ToInt32(dib, 8);
        var height = Math.Max(1, Math.Abs(rawHeight) / 2);
        var bitCount = BitConverter.ToUInt16(dib, 14);
        if (width <= 0 || height <= 0 || bitCount == 0 || bitCount > 32)
        {
            return null;
        }

        var compression = BitConverter.ToInt32(dib, 16);
        var paletteBytes = bitCount <= 8 ? (1 << bitCount) * 4 : 0;
        var masksBytes = compression == 3 && headerSize == 40 ? 12 : 0;
        var rowStride = ((width * bitCount) + 31) / 32 * 4;
        var pixelBytes = rowStride * height;
        var pixelOffset = headerSize + masksBytes + paletteBytes;
        if (pixelBytes <= 0 || pixelOffset > dib.Length || pixelBytes > dib.Length - pixelOffset)
        {
            return null;
        }

        var bmp = new byte[14 + pixelOffset + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(bmp.Length).CopyTo(bmp, 2);
        BitConverter.GetBytes(14 + pixelOffset).CopyTo(bmp, 10);
        Buffer.BlockCopy(dib, 0, bmp, 14, pixelOffset);
        BitConverter.GetBytes(rawHeight < 0 ? -height : height).CopyTo(bmp, 14 + 8);
        Buffer.BlockCopy(dib, pixelOffset, bmp, 14 + pixelOffset, pixelBytes);
        return bmp;
    }

    private static RichPreviewKind ClassifyPreviewKindByExtension(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".csv" or ".tsv" => RichPreviewKind.Table,
            ".ipynb" => RichPreviewKind.Notebook,
            ".pdf" => RichPreviewKind.Placeholder,
            _ => RichPreviewKind.Text,
        };
    }

    private static List<string[]> ParseTablePreview(string text, char separator, int maxRows, int maxColumns, out int totalRows)
    {
        var rows = new List<string[]>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        totalRows = 0;
        var rowCount = 0;
        var line = new List<string>();
        var i = 0;
        var length = text.Length;

        void CommitField()
        {
            fields.Add(field.ToString());
            field.Clear();
        }

        void CommitRow()
        {
            CommitField();
            if (fields.Count > maxColumns)
            {
                fields.RemoveRange(maxColumns, fields.Count - maxColumns);
            }

            if (rowCount < maxRows)
            {
                rows.Add(fields.ToArray());
            }

            rowCount++;
            fields.Clear();
        }

        while (i < length)
        {
            var ch = text[i++];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i < length && text[i] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }

                continue;
            }

            if (ch == '"' && field.Length == 0)
            {
                inQuotes = true;
            }
            else if (ch == separator)
            {
                CommitField();
            }
            else if (ch == '\r')
            {
                if (i < length && text[i] == '\n')
                {
                    i++;
                }

                if (field.Length > 0 || fields.Count > 0)
                {
                    CommitRow();
                }
            }
            else if (ch == '\n')
            {
                if (field.Length > 0 || fields.Count > 0)
                {
                    CommitRow();
                }
            }
            else
            {
                field.Append(ch);
            }
        }

        if (field.Length > 0 || fields.Count > 0)
        {
            CommitRow();
        }

        totalRows = rowCount;
        return rows;
    }

    private static List<NotebookCellPreview> ParseNotebookPreview(string text, int maxCells, int maxOutputChars, out int totalCells)
    {
        var cells = new List<NotebookCellPreview>();
        totalCells = 0;
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("cells", out var cellsElement) ||
            cellsElement.ValueKind != JsonValueKind.Array)
        {
            return cells;
        }

        foreach (var cell in cellsElement.EnumerateArray())
        {
            totalCells++;
            if (cells.Count >= maxCells)
            {
                continue;
            }

            var cellType = cell.TryGetProperty("cell_type", out var ct) && ct.ValueKind == JsonValueKind.String
                ? ct.GetString() ?? "code"
                : "code";
            var source = ReadNotebookText(cell, "source");
            var item = new NotebookCellPreview
            {
                CellType = cellType,
                Source = source,
            };
            if (string.Equals(cellType, "markdown", StringComparison.OrdinalIgnoreCase))
            {
                item.Markdown = MarkdownDocument.Parse(ForgeMath.PreprocessMarkdownForMath(source));
            }

            if (cell.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Array)
            {
                foreach (var output in outputs.EnumerateArray())
                {
                    if (output.TryGetProperty("text", out var textElement))
                    {
                        AppendNotebookOutput(item, "text", ReadNotebookTextElement(textElement), maxOutputChars);
                    }
                    else if (output.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                    {
                        var mime = data.TryGetProperty("text/plain", out var plain) ? plain : default;
                        if (mime.ValueKind != JsonValueKind.Undefined)
                        {
                            AppendNotebookOutput(item, "text/plain", ReadNotebookTextElement(mime), maxOutputChars);
                        }
                    }
                    else if (output.TryGetProperty("ename", out var ename) && ename.ValueKind == JsonValueKind.String)
                    {
                        var evalue = output.TryGetProperty("evalue", out var ev) && ev.ValueKind == JsonValueKind.String ? ev.GetString() : string.Empty;
                        AppendNotebookOutput(item, "error", (ename.GetString() ?? "Error") + ": " + evalue, maxOutputChars);
                    }
                }
            }

            cells.Add(item);
        }

        return cells;
    }

    private static void AppendNotebookOutput(NotebookCellPreview cell, string prefix, string text, int maxOutputChars)
    {
        if (cell.Source.Length == 0 && cell.Outputs.Count == 0 && text.Length == 0)
        {
            return;
        }

        var remaining = Math.Max(1, maxOutputChars);
        foreach (var existing in cell.Outputs)
        {
            remaining -= existing.Length + 8;
            if (remaining <= 0)
            {
                cell.Truncated = true;
                return;
            }
        }

        var clipped = text.Length > remaining ? text[..Math.Max(0, remaining)] : text;
        if (clipped.Length < text.Length || cell.Outputs.Count > 24)
        {
            cell.Truncated = true;
        }

        cell.Outputs.Add(prefix + ": " + clipped);
    }

    private static string ReadNotebookText(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var element) ? ReadNotebookTextElement(element) : string.Empty;

    private static string ReadNotebookTextElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString() ?? string.Empty;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var line in element.EnumerateArray())
            {
                if (line.ValueKind == JsonValueKind.String)
                {
                    sb.Append(line.GetString());
                }
            }

            return sb.ToString();
        }

        return string.Empty;
    }

    private static string GetLfsPlaceholderText() => Loc.Instance["files.preview.lfs.reason"];

    private void RefreshPreviewTabTitle(PreviewTabState tab)
    {
        if (tab.IsChangesTab)
        {
            var changesTitle = FormatChangesTabTitle();
            if (!string.Equals(tab.Title, changesTitle, StringComparison.Ordinal))
            {
                tab.Title = changesTitle;
            }

            return;
        }

        var name = Path.GetFileName(tab.RelativePath);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = Path.GetFileName(tab.FullPath);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = tab.RelativePath;
        }

        var dirty = tab.Code?.IsDirty == true;
        var title = dirty ? name + " *" : name;
        if (!string.Equals(tab.Title, title, StringComparison.Ordinal))
        {
            tab.Title = title;
        }
    }

    private static void EnsureCodeTabTokenized(CodeTabState code)
    {
        if (code.SyntaxRuns.Count == 0 && code.Editor.Length > 0 && code.Language != ForgeCodeLanguage.PlainText)
        {
            code.SyntaxRuns = ForgeSyntaxHighlighter.Tokenize(code.Editor.Value, code.Language);
        }
    }

    private void HibernateInactivePreviewTabs()
    {
        var active = ActivePreviewTab;
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            var tab = _previewTabs[i];
            if (tab.IsFloating || ReferenceEquals(tab, active))
            {
                continue;
            }

            if (tab.Code is { IsDirty: false } code)
            {
                code.EditorMetrics.Clear();
                code.Editor.TrimUndoBuffer();
                code.EditorControl.ClearReviewControls();
                code.SyntaxRuns.Clear();
                code.SyntaxRuns.TrimExcess();
                code.SemanticRuns.Clear();
                code.SemanticRuns.TrimExcess();
                code.DisplayRuns.Clear();
                code.DisplayRuns.TrimExcess();
                code.UseDisplayRuns = false;
                code.MarkdownDoc = null;
                code.MarkdownDocVersion = -1;
                if (code.IsImageFile)
                {
                    code.ImagePreview?.Dispose();
                    code.ImagePreview = null;
                }

                DisposeCodeLspForState(code);
                if (code.IsReadOnly && code.Editor.Length > PreviewUnloadTextMinChars)
                {
                    // A read-only file preview outside the workspace can be many megabytes of editor text and runs;
                    // even its empty Markdown/undo state kept the full char buffer and token runs alive. Drop the text
                    // and reload it from disk when the tab is selected again.
                    code.Editor.UnloadText();
                    code.FindMatches = [];
                    code.CurrentMatchIndex = 0;
                    code.UnloadedText = true;
                }
            }
            else if (tab.Changes is { } changes)
            {
                if (!string.Equals(changes.SessionId, _activeLiveSession?.Id, StringComparison.Ordinal))
                {
                    changes.ReleaseResources();
                }
                else
                {
                    changes.ReleaseCachedMediaAndPlans();
                }
            }
            else if (tab.Rich is { } rich)
            {
                if (rich.Image is not null)
                {
                    tab.LoadVersion++;
                    rich.Image.Dispose();
                    rich.Image = null;
                    rich.Loading = false;
                    rich.Error = null;
                }

                if (rich.Kind is RichPreviewKind.Table or RichPreviewKind.Notebook &&
                    (rich.TableRows is not null || rich.NotebookCells is not null))
                {
                    rich.TableRows = null;
                    rich.NotebookCells = null;
                    rich.Unloaded = true;
                }
            }
        }
    }

    private void DisposePreviewContent(PreviewTabState tab, bool discardReviewState = true)
    {
        tab.LoadVersion++;
        if (tab.Rich is { } rich)
        {
            if (discardReviewState)
            {
                if (ReferenceEquals(_focusedReviewComposer, rich.RegionComposer))
                {
                    _focusedReviewComposer = null;
                }

                rich.PendingRegion = null;
                rich.RegionComposer.Close();
            }

            rich.Image?.Dispose();
            rich.Image = null;
            rich.NotebookCells?.Clear();
        }

        if (tab.Code is { } disposedCode)
        {
            DisposeCodeLspForState(disposedCode);
            disposedCode.EditorMetrics.Clear();
            disposedCode.Editor.TrimUndoBuffer();
            disposedCode.EditorControl.ClearReviewControls();
            disposedCode.MarkdownDoc = null;
            disposedCode.MarkdownDocVersion = -1;
            if (disposedCode.IsImageFile)
            {
                disposedCode.ImagePreview?.Dispose();
                disposedCode.ImagePreview = null;
            }
        }

        if (tab.Changes is { } disposedChanges)
        {
            disposedChanges.ReleaseResources();
        }
    }

    private void RemovePreviewTab(PreviewTabState tab)
    {
        var index = _previewTabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        var wasFloating = tab.IsFloating;
        if (wasFloating)
        {
            CloseFloatingPreviewTabWindow(tab);
        }

        if (ReferenceEquals(_focusedReviewComposer, tab.Changes?.ReviewComposer)
            || ReferenceEquals(_focusedReviewComposer, tab.Code?.ReviewComposer))
        {
            _focusedReviewComposer = null;
        }

        if (_previewContextTabIndex == index)
        {
            _previewContextTabIndex = -1;
        }
        else if (_previewContextTabIndex > index)
        {
            _previewContextTabIndex--;
        }

        DisposePreviewContent(tab);
        _previewTabs.RemoveAt(index);
        if (!wasFloating)
        {
            var wasActive = index == _activePreviewTabIndex;
            if (wasActive)
            {
                _previewPaneActive = true;
                _activePreviewTabIndex = _previewTabs.Count > 0
                    ? Math.Min(index, _previewTabs.Count - 1)
                    : -1;
            }
            else if (index < _activePreviewTabIndex)
            {
                _activePreviewTabIndex--;
            }
        }

        NormalizeActivePreviewTab();
        Invalidate();
    }

    private void ClosePreviewTabAt(int index)
    {
        if (index < 0 || index >= _previewTabs.Count)
        {
            return;
        }

        var tab = _previewTabs[index];
        if (tab.IsFloating)
        {
            return;
        }

        RemovePreviewTab(tab);
    }

    private async Task ClosePreviewTabGuardedAsync(PreviewTabState tab)
    {
        if (tab.IsFloating || !_previewTabs.Contains(tab))
        {
            return;
        }

        if (!await ConfirmClosePreviewTabAsync(tab).ConfigureAwait(true))
        {
            return;
        }

        if (_previewTabs.Contains(tab))
        {
            RemovePreviewTab(tab);
        }
    }

    [Command]
    private void SelectPreviewTab(int index)
    {
        SelectPreviewTabIndex(index);
        if (index >= 0 && index < _previewTabs.Count)
        {
            RevealPreviewTab(_previewTabs[index]);
        }
    }

    [Command]
    private void ClosePreviewTab(int index)
    {
        if (index >= 0 && index < _previewTabs.Count)
        {
            _ = ClosePreviewTabGuardedAsync(_previewTabs[index]);
        }
    }

    [Command]
    private void OpenPreviewTabContextMenu(int index)
    {
        if (index < 0 || index >= _previewTabs.Count || _previewTabs[index].IsFloating)
        {
            return;
        }

        DismissAllContextMenus();
        _previewContextTabIndex = index;
    }

    [Command]
    private void DismissPreviewTabContextMenu() => _previewContextTabIndex = -1;

    [Command]
    private void FloatPreviewTabFromMenu(int index)
    {
        _previewContextTabIndex = -1;
        FloatPreviewTabAt(index);
    }

    [Command]
    private async void ClosePreviewGroup()
    {
        while (_previewTabs.Count > 0)
        {
            var tab = _previewTabs[^1];
            if (!await ConfirmClosePreviewTabAsync(tab).ConfigureAwait(true))
            {
                Invalidate();
                return;
            }

            if (_previewTabs.Contains(tab))
            {
                RemovePreviewTab(tab);
            }
        }

        _activePreviewTabIndex = -1;
        _previewContextTabIndex = -1;
        _previewCoveringMain = false;
        _previewPaneActive = false;
        _previewMinimized = false;
        Invalidate();
    }

    [Command]
    private void TogglePreviewCoverMain()
    {
        if (HasPreviewTabs)
        {
            _previewCoveringMain = !_previewCoveringMain;
        }
    }

    [Command]
    private void TogglePreviewMinimize()
    {
        if (!HasPreviewTabs)
        {
            return;
        }

        _previewMinimized = !_previewMinimized;
    }

    [Command]
    private void DragPreviewSplitter()
    {
        if (_splitterPreviewDrag.Phase == DragPhase.Down)
        {
            var windowWidth = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1440f;
            var displayedPreview = _rightPinned ? EffectivePreviewWidth() : DrawerPreviewWidth(windowWidth, 0);
            _dragStartPreviewWidth = displayedPreview > 0f ? displayedPreview : _previewWidth;
            _dragStartInspectorTotalWidth = _inspectorWidth + _dragStartPreviewWidth + 1f;
            return;
        }

        if (_splitterPreviewDrag.Phase != DragPhase.Move)
        {
            return;
        }

        var deltaX = _splitterPreviewDrag.WindowPoint.X - _splitterPreviewDrag.StartWindowPoint.X;
        var desired = _dragStartPreviewWidth + (IsPreviewLeftOfFiles() ? deltaX : -deltaX);
        var pairWidth = _dragStartInspectorTotalWidth - 1f;
        var minPreview = MathF.Max(PreviewMinWidth, pairWidth - SidePanelMaxWidth);
        var maxPreview = MathF.Max(minPreview, pairWidth - InspectorMinWidth);
        var previewWidth = Math.Clamp(desired, minPreview, maxPreview);
        _previewWidth = previewWidth;
        _inspectorWidth = pairWidth - previewWidth;
    }

    [Command]
    private void PreviewOpenExternal(int index)
    {
        if (index < 0 || index >= _previewTabs.Count)
        {
            return;
        }

        var tab = _previewTabs[index];
        try
        {
            Process.Start(new ProcessStartInfo { FileName = tab.FullPath, UseShellExecute = true });
            _statusMessage = Loc.Instance["files.preview.openExternal"];
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            _statusMessage = Loc.Instance.Format("files.preview.openFailed", Path.GetFileName(tab.FullPath), ex.Message);
        }
    }

    [Command]
    private void PreviewRevealInExplorer(int index)
    {
        if (index < 0 || index >= _previewTabs.Count)
        {
            return;
        }

        var result = ForgeBackendService.RevealInExplorer(_previewTabs[index].FullPath);
        _statusMessage = result.Message;
    }

    [Command]
    private void PreviewCopyPath(int index)
    {
        if (index < 0 || index >= _previewTabs.Count)
        {
            return;
        }

        SetClipboard(_previewTabs[index].RelativePath);
        _statusMessage = "Copied relative path: " + _previewTabs[index].RelativePath;
    }

    private int ContextPreviewTabIndex() =>
        ContextPreviewTab is { } context ? _previewTabs.IndexOf(context) : _activePreviewTabIndex;

    [Command]
    private void PreviewRichOpenExternal() => PreviewOpenExternal(ContextPreviewTabIndex());

    [Command]
    private void PreviewRichReveal() => PreviewRevealInExplorer(ContextPreviewTabIndex());

    [Command]
    private void PreviewRichCopyPath() => PreviewCopyPath(ContextPreviewTabIndex());

    private void BuildPreviewTabSpecs()
    {
        _previewTabSpecs.Clear();
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            var tab = _previewTabs[i];
            if (tab.IsFloating)
            {
                continue;
            }

            var isChanges = tab.IsChangesTab;
            _previewTabSpecs.Add(new ForgeChromeTabSpec<Command>(
                Id: tab.Id,
                Title: tab.Title,
                IsActive: i == _activePreviewTabIndex,
                OnSelect: SelectPreviewTabCommand(i),
                Icon: isChanges ? null : ForgeIcons.Document,
                IconTone: isChanges ? ForgeTabIconTone.History : ForgeTabIconTone.Default,
                CanClose: !isChanges,
                IsDirty: false,
                OnClose: isChanges ? null : ClosePreviewTabCommand(i),
                OnContextMenu: OpenPreviewTabContextMenuCommand(i),
                DragKey: tab.DragKey,
                Tooltip: isChanges ? tab.Title : tab.RelativePath));
        }
    }

    [Command]
    private void DropPreviewTab()
    {
        _previewContextTabIndex = -1;
        if (!Drag.Active && !Drag.Dropped)
        {
            return;
        }

        var fromIdx = _previewTabs.FindIndex(t => t.DragKey == Drag.Payload);
        if (fromIdx < 0 || Drag.Slot < 0)
        {
            return;
        }

        var activeRef = _activePreviewTabIndex >= 0 && _activePreviewTabIndex < _previewTabs.Count
            ? _previewTabs[_activePreviewTabIndex]
            : null;
        MoveTabToSlot(_previewTabs, fromIdx, Drag.Slot, static t => t.IsFloating);
        if (activeRef is not null)
        {
            var newActive = _previewTabs.IndexOf(activeRef);
            if (newActive >= 0)
            {
                _activePreviewTabIndex = newActive;
            }
        }

        InvalidateFloatingPanelWindows();
    }

    private void EmitPreviewChromeButtons(Ui<Command> ui, bool includeMinimize)
    {
        var coverTip = _previewCoveringMain ? Loc.Instance["workbench.uncover"] : Loc.Instance["workbench.cover"];
        ui.ForgeIconButton(
            ForgeIcons.CoverMain,
            coverTip,
            TogglePreviewCoverMainCommand,
            size: ForgeIconButtonSize.Medium,
            isActive: _previewCoveringMain,
            tooltip: coverTip,
            id: "preview-cover-main");
        ui.ForgeIconButton(
            _rightPinned ? ForgeIcons.PinSolid : ForgeIcons.Pin,
            Loc.Instance["workbench.autoHide"],
            ToggleRightPinCommand,
            size: ForgeIconButtonSize.Medium,
            tooltip: Loc.Instance["workbench.autoHide"],
            id: "preview-pin");
        if (includeMinimize && HasExpandedInspectorPeer())
        {
            var minimizeLabel = _previewMinimized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["workbench.minimizePanel"];
            ui.ForgeIconButton(
                _previewMinimized ? ForgeIcons.Restore : ForgeIcons.Minimize,
                minimizeLabel,
                TogglePreviewMinimizeCommand,
                size: ForgeIconButtonSize.Medium,
                tooltip: minimizeLabel,
                id: "preview-minimize");
        }

        ui.ForgeIconButton(
            ForgeIcons.WindowExternal,
            Loc.Instance["workbench.float"],
            FloatActivePreviewTabCommand,
            size: ForgeIconButtonSize.Medium,
            tooltip: Loc.Instance["workbench.float"],
            id: "preview-float");
        ui.ForgeIconButton(
            ForgeIcons.Close,
            Loc.Instance["providers.acp.close"],
            ClosePreviewGroupCommand,
            size: ForgeIconButtonSize.Medium,
            tooltip: Loc.Instance["providers.acp.close"],
            id: "preview-close-group");
    }

    private bool HasExpandedInspectorPeer() =>
        AnyDockedRightTopPage || AnyDockedRightBottomPage;

    private void RefreshPreviewTabOverflow(IForgeFloatingWindowMetrics? windowMetrics, string laneId = PreviewTabStripLaneId)
    {
        _previewOverflowTabIndices.Clear();
        if (_previewTabSpecs.Count == 0)
        {
            _previewOverflowOpen = false;
            _previewOverflowSignature = 0;
            return;
        }

        var lane = windowMetrics is not null
            ? windowMetrics.BoundsOf(laneId)
            : BoundsOf(laneId);
        var needsLayoutPass = lane.Width <= 0f;
        if (lane.Width > 0f)
        {
            var left = lane.X - 0.5f;
            var right = lane.X + lane.Width + 0.5f;
            for (var i = 0; i < _previewTabs.Count; i++)
            {
                var tab = _previewTabs[i];
                if (tab.IsFloating)
                {
                    continue;
                }

                var bounds = windowMetrics is not null ? windowMetrics.BoundsOf(tab.Id) : BoundsOf(tab.Id);
                if (bounds.Width <= 0f)
                {
                    needsLayoutPass = true;
                    continue;
                }

                if (bounds.X < left || bounds.X + bounds.Width > right)
                {
                    _previewOverflowTabIndices.Add(i);
                }
            }
        }

        if (_previewOverflowTabIndices.Count == 0)
        {
            _previewOverflowOpen = false;
        }

        var count = _previewOverflowTabIndices.Count;
        var signature = count == 0
            ? 0L
            : ((long)count << 32) |
              ((long)_previewOverflowTabIndices[0] << 16) |
              (long)_previewOverflowTabIndices[count - 1];
        if (needsLayoutPass || signature != _previewOverflowSignature)
        {
            _previewOverflowSignature = signature;
            Post(PreviewTabStripResizedCommand);
        }
    }

    [Command]
    private void PreviewTabStripResized()
    {
        Invalidate();
        InvalidateFloatingPanelWindows();
    }

    [Command]
    private void TogglePreviewTabOverflow()
    {
        _previewOverflowOpen = !_previewOverflowOpen;
        if (_previewOverflowOpen && ActivePreviewTab is { } active)
        {
            RevealPreviewTab(active);
        }

        InvalidateFloatingPanelWindows();
    }

    [Command]
    private void DismissPreviewTabOverflow()
    {
        _previewOverflowOpen = false;
        InvalidateFloatingPanelWindows();
    }

    [Command]
    private void OpenPreviewOverflowTab(int index)
    {
        _previewOverflowOpen = false;
        if (index >= 0 && index < _previewTabs.Count)
        {
            SelectPreviewTabIndex(index);
            RevealPreviewTab(_previewTabs[index]);
        }

        InvalidateFloatingPanelWindows();
    }

    private void EmitPreviewOverflowActions(Ui<Command> ui, ForgePalette p)
    {
        if (_previewOverflowTabIndices.Count == 0)
        {
            return;
        }

        ui.ForgeIconButton(
            ForgeIcons.EllipsisSolid,
            Loc.Instance["workbench.moreTabs"],
            TogglePreviewTabOverflowCommand,
            size: ForgeIconButtonSize.Medium,
            isActive: _previewOverflowOpen,
            tooltip: Loc.Instance["workbench.moreTabs"],
            id: "preview_tab_overflow");
        if (_previewOverflowOpen)
        {
            using (ui.ForgeFlyout(
                DismissPreviewTabOverflowCommand,
                placement: PopupPlacement.BelowEnd,
                minWidth: 180f,
                maxWidth: 240f,
                id: "preview_tab_overflow_flyout"))
            {
                for (var i = 0; i < _previewOverflowTabIndices.Count; i++)
                {
                    var index = _previewOverflowTabIndices[i];
                    if (index < 0 || index >= _previewTabs.Count)
                    {
                        continue;
                    }

                    var tab = _previewTabs[index];
                    ui.ForgeMenuRow(tab.Title, OpenPreviewOverflowTabCommand(index), id: "tab-" + tab.Id + "-overflow-item");
                }
            }
        }
    }

    private void RenderPreviewColumn(
        Ui<Command> ui,
        ForgePalette p,
        float width,
        long? dragRegionKey,
        bool floatingHost = false,
        bool inDrawer = false,
        IForgeFloatingWindowMetrics? windowMetrics = null)
    {
        BuildPreviewTabSpecs();
        RefreshPreviewTabOverflow(windowMetrics);
        var isRegionDrag = Drag.Active && Drag.Payload >= RegionDragKeyBase && Drag.Payload < RegionDragKeyBase + 3;
        var isPreviewTabDrag = ActiveTabDragGroup == TabDragGroup.Preview;
        using (ui.Column()
            .Width(width)
            .FillHeight()
            .KeepSize()
            .MinWidth(0f)
            .MinHeight(0f)
            .Fill(p.CardBg))
        {
            using (ui.BeginForgeChromeTabStrip(
                _previewTabSpecs,
                ForgeIcons.Close,
                Loc.Instance["workbench.preview"],
                onDropTabLane: isRegionDrag ? null : DropPreviewTabCommand,
                draggedTabKey: isPreviewTabDrag ? Drag.Payload : null,
                dragRegionKey: dragRegionKey,
                dropGapId: "preview_tab_drop_gap",
                id: PreviewTabStripId,
                laneId: PreviewTabStripLaneId,
                onResize: PreviewTabStripResizedCommand))
            {
                EmitPreviewOverflowActions(ui, p);
                if (!floatingHost)
                {
                    EmitPreviewChromeButtons(ui, includeMinimize: !inDrawer);
                }

                RenderPreviewTabContextMenu(ui);
            }

            if (ActivePreviewTab is not { } active)
            {
                ui.Spacer();
                return;
            }

            RenderPreviewTabBody(ui, p, active, windowMetrics);
        }
    }

    private void RenderPreviewMinimizedStrip(Ui<Command> ui, ForgePalette p, long? dragRegionKey)
    {
        BuildPreviewTabSpecs();
        RefreshPreviewTabOverflow(null, PreviewTabStripLaneId + "_min");
        var isRegionDrag = Drag.Active && Drag.Payload >= RegionDragKeyBase && Drag.Payload < RegionDragKeyBase + 3;
        var isPreviewTabDrag = ActiveTabDragGroup == TabDragGroup.Preview;
        using (ui.Column()
            .FillWidth()
            .Height(ForgeChromeTabs.StripHeight)
            .KeepSize()
            .Fill(p.CardBg))
        {
            using (ui.BeginForgeChromeTabStrip(
                _previewTabSpecs,
                ForgeIcons.Close,
                Loc.Instance["workbench.preview"],
                onDropTabLane: isRegionDrag ? null : DropPreviewTabCommand,
                draggedTabKey: isPreviewTabDrag ? Drag.Payload : null,
                dragRegionKey: dragRegionKey,
                dropGapId: "preview_tab_drop_gap",
                id: PreviewTabStripId + "_min",
                laneId: PreviewTabStripLaneId + "_min",
                onResize: PreviewTabStripResizedCommand))
            {
                EmitPreviewOverflowActions(ui, p);
                EmitPreviewChromeButtons(ui, includeMinimize: true);
                RenderPreviewTabContextMenu(ui);
            }
        }
    }

    private void RenderPreviewTabContextMenu(Ui<Command> ui)
    {
        var index = _previewContextTabIndex;
        if (index < 0 || index >= _previewTabs.Count || _previewTabs[index].IsFloating)
        {
            return;
        }

        using (ui.ForgeContextMenu(DismissPreviewTabContextMenuCommand, minWidth: 180f, maxWidth: 260f, id: "preview_tab_ctx_menu"))
        {
            ui.ForgeMenuRow(
                Loc.Instance["workbench.float"],
                FloatPreviewTabFromMenuCommand(index));
        }
    }

    private void RenderPreviewTabBody(Ui<Command> ui, ForgePalette p, PreviewTabState tab, IForgeFloatingWindowMetrics? windowMetrics = null)
    {
        if (tab.Changes is { } changes)
        {
            var selectedPath = changes.SelectedFileIndex >= 0 && changes.SelectedFileIndex < changes.Files.Count
                ? changes.Files[changes.SelectedFileIndex].Path
                : string.Empty;
            _activeReviewSurfacePath = selectedPath;
            _activeReviewSurfaceChangesPath = selectedPath;
            RenderChangesDocument(ui, p, changes);
            return;
        }

        EnsurePreviewTabLoaded(tab);
        if (tab.Rich is { } rich)
        {
            RenderRichFilePreview(ui, p, rich);
            return;
        }

        if (tab.Code is { } code)
        {
            if (code.IsImageFile)
            {
                // Image state for initial demo tabs: render a simple image preview panel.
                using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Pad(16f).Fill(p.CardBg))
                {
                    if (code.ImagePreview is not null)
                    {
                        ui.Image(code.ImagePreview).Fit(ImageFit.Contain).Grow().MinWidth(0f).MinHeight(0f);
                    }
                    else
                    {
                        ui.Text(code.ImagePreviewError ?? "Image preview").FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextMuted);
                    }
                }

                return;
            }

            EnsureCodeTabTokenized(code);
            EnsureCodeLspForState(code);
            if (code.IsMarkdownFile && code.IsMarkdownPreview && code.MarkdownDoc is not null)
            {
                code.EditorMetrics.Shaper = null;
            }
            else
            {
                code.EditorMetrics.Shaper = Context.Shaper;
            }
            var editorBounds = windowMetrics is not null
                ? windowMetrics.BoundsOf(ForgeCodeDiffView.CodeEditorFieldId)
                : BoundsOf(ForgeCodeDiffView.CodeEditorFieldId);
            var comments = CollectCodeReviewComments(code);
            var draftCount = ForgeReviewText.CountDrafts(comments);
            _activeReviewSurfacePath = code.RelativePath;
            _activeReviewSurfaceChangesPath = string.Empty;
            using (ui.Column(id: CodeReviewRootId).Grow().MinWidth(0f).MinHeight(0f))
            {
                ui.RenderForgeCodeEditor(
                    tab.Id,
                    code.RelativePath,
                    code.Language,
                    code.Editor,
                    code.UseDisplayRuns ? code.DisplayRuns : code.SyntaxRuns,
                    code.FindEditor,
                    code.FindMatches,
                    code.FindTruncated,
                    code.CurrentMatchIndex,
                    code.WordWrap,
                    code.IsReadOnly,
                    code.IsDirty,
                    code.IsMarkdownFile,
                    code.IsMarkdownPreview,
                    code.MarkdownDoc,
                    code.ShowLineNumbers,
                    _editorAutoFolding,
                    _editorShowInlayHints,
                    InlayHintsForCodeState(code),
                    MarksForCodeState(code),
                    LspUiStateFor(code),
                    showReviewTools: true,
                    draftCount,
                    reviewComments: comments,
                    lostReviewComments: code.LostReviewComments,
                    code.ReviewComposer,
                    code.LinePointer,
                    code.InlayPointer,
                    code.ContextMenuMode,
                    code.ContextSubmenu,
                    code.ContextSubmenuPointers,
                    IsLspCompletionOpenFor(code),
                    HasCodeActionsForState(code),
                    code.EditorControl,
                    code.EditorMetrics,
                    code.ReplaceEditor,
                    code.ReplaceOpen,
                    code.FindOpen,
                    editorBounds.Width,
                    editorBounds.Height,
                    EditorDisplayOptions,
                    _keymap,
                    in _codeEditorCallbacks);
                RenderCodeReviewOverlays(ui, p, code, windowMetrics);
                RenderCodeLspPanels(ui, p, code, windowMetrics);
            }

            return;
        }

        ui.Spacer();
    }

    private void RenderRichFilePreview(Ui<Command> ui, ForgePalette p, RichPreviewState state)
    {
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
        {
            RenderRichPreviewToolbar(ui, p, state);
            if (!state.Loading && state.Notice is { Length: > 0 } notice)
            {
                ui.Text(notice)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Wrap()
                    .Pad(new Edges(10f, 4f, 10f, 4f))
                    .Fill(p.SurfaceSubtle);
            }

            if (state.Loading)
            {
                using (ui.Column().Grow().ItemsCenter().JustifyCenter().Gap(8f))
                {
                    ui.Spinner().Size(18f);
                    ui.Text(Loc.Instance["files.loading"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted);
                }

                return;
            }

            if (state.Error is { Length: > 0 } error)
            {
                using (ui.Column().Grow().Pad(20f).ItemsCenter().JustifyCenter().Gap(8f))
                {
                    ui.Icon(ForgeIcons.Close).Size(18f).TextColor(p.StatusError).Decorative();
                    ui.Text(error).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.StatusError).Wrap().TextAlign(TextAlign.Center);
                }

                return;
            }

            switch (state.Kind)
            {
                case RichPreviewKind.Image:
                    RenderRichImage(ui, p, state);
                    break;
                case RichPreviewKind.Table:
                    RenderRichTable(ui, p, state);
                    break;
                case RichPreviewKind.Notebook:
                    RenderRichNotebook(ui, p, state);
                    break;
                default:
                    RenderRichPlaceholder(ui, p, state);
                    break;
            }
        }
    }

    private void RenderRichPreviewToolbar(Ui<Command> ui, ForgePalette p, RichPreviewState state)
    {
        using (ui.Row()
            .FillWidth()
            .Height(32f)
            .Pad(new Edges(10f, 0f, 8f, 0f))
            .Gap(ForgeMetrics.IconButtonGapSmall)
            .Fill(p.PanelBand)
            .BorderBottom(1f, p.Border)
            .ItemsCenter())
        {
            var icon = state.Kind switch
            {
                RichPreviewKind.Image => ForgeIcons.Image,
                RichPreviewKind.Table => ForgeIcons.ChangesDocument,
                RichPreviewKind.Notebook => ForgeIcons.Document,
                _ => ForgeIcons.Document,
            };
            ui.Icon(icon).Size(14f).TextColor(p.BrandAction).Decorative();
            ui.Text(state.Caption)
                .Font(ForgeFonts.Code)
                .FontSize(ForgeMetrics.FontSizeSm)
                .TextColor(p.TextPrimary)
                .Ellipsis()
                .Grow()
                .MinWidth(0f)
                .Tooltip(state.FullPath);
            ui.ForgeIconButton(
                ForgeIcons.WindowExternal,
                Loc.Instance["project.openVscode"],
                PreviewRichOpenExternalCommand,
                size: ForgeIconButtonSize.Small,
                tooltip: Loc.Instance["files.preview.openExternal"]);
            ui.ForgeIconButton(
                ForgeIcons.Folder,
                Loc.Instance["files.reveal"],
                PreviewRichRevealCommand,
                size: ForgeIconButtonSize.Small,
                tooltip: Loc.Instance["files.reveal"]);
            ui.ForgeIconButton(
                ForgeIcons.Copy,
                Loc.Instance["files.copyRelativePath"],
                PreviewRichCopyPathCommand,
                size: ForgeIconButtonSize.Small,
                tooltip: Loc.Instance["files.copyRelativePath"]);
            if (state.Kind == RichPreviewKind.Image && CanRichRegionComment(state))
            {
                var hint = Loc.Instance["files.preview.region.hint"];
                using (ui.Row(id: "image-region-mode", role: Role.Button, label: hint)
                    .Width(24f)
                    .Height(24f)
                    .MinWidth(24f)
                    .MinHeight(24f)
                    .Radius(ForgeMetrics.RadiusSm)
                    .Fill(state.RegionMode ? p.BrandTint : ColorF.Transparent)
                    .HoverFill(p.SurfaceHover)
                    .PressedFill(p.Border)
                    .Cursor(PointerCursor.Pointer)
                    .ItemsCenter()
                    .JustifyCenter()
                    .Tooltip(hint)
                    .OnClick(ToggleRichImageRegionModeCommand))
                {
                    ui.Text("?")
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .UiBold()
                        .TextColor(state.RegionMode ? p.BrandAction : p.TextSecondary);
                }
            }
        }
    }

    private bool CanRichRegionComment(RichPreviewState state) =>
        _backend is not null
        && _activeLiveSession is not null
        && !_activeLiveSessionReadOnly
        && state.Kind is RichPreviewKind.Image or RichPreviewKind.Table or RichPreviewKind.Notebook
        && File.Exists(state.FullPath);

    private RichPreviewState? ActiveRichPreviewState => ContextPreviewTab?.Rich;

    private RichPreviewState? FindRichStateForComposer(ForgeReviewComposerState composer)
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (_previewTabs[i].Rich is { } rich && ReferenceEquals(rich.RegionComposer, composer))
            {
                return rich;
            }
        }

        return null;
    }

    private void ClearRichRegionPending(ForgeReviewComposerState composer)
    {
        if (FindRichStateForComposer(composer) is { } rich)
        {
            rich.PendingRegion = null;
        }
    }

    private void BeginRichRegionComment(RichPreviewState state, Func<string, ReviewRegionAnchor> createRegion)
    {
        if (!CanRichRegionComment(state) || ForgeReviewSupport.HashFile(state.FullPath) is not { Length: > 0 } hash)
        {
            return;
        }

        ReviewRegionAnchor region;
        try
        {
            region = createRegion(hash);
        }
        catch (ArgumentOutOfRangeException)
        {
            return;
        }

        var composer = state.RegionComposer;
        composer.Close(clearBody: false);
        composer.IsOpen = true;
        composer.FilePath = state.RelativePath;
        composer.Side = ReviewCommentSide.Worktree;
        composer.RangeLabelOverride = region.Describe();
        composer.StatusText = string.Empty;
        composer.StatusIsError = false;
        state.PendingRegion = region;
        _focusedReviewComposer = composer;
        Focus("region-body");
    }

    private void RenderRichRegionComposer(Ui<Command> ui, RichPreviewState state)
    {
        if (!state.RegionComposer.IsOpen)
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
        using (ui.Column()
            .Pin(Align.End, Align.Start, -12f, 12f)
            .Width(360f)
            .MaxWidth(360f))
        {
            ui.RenderForgeRegionComposer(state.RegionComposer, in actions);
        }
    }

    [Command]
    private void ToggleRichImageRegionMode()
    {
        if (ActiveRichPreviewState is { Kind: RichPreviewKind.Image } rich)
        {
            rich.RegionMode = !rich.RegionMode;
        }
    }

    [Command]
    private void RichImageRegionDrag()
    {
        if (ActiveRichPreviewState is not { Kind: RichPreviewKind.Image } rich || !rich.RegionMode || !CanRichRegionComment(rich))
        {
            return;
        }

        if (_richImageRegionDrag.Phase != DragPhase.Up)
        {
            return;
        }

        if (_richImageRegionDrag.Cancelled)
        {
            return;
        }

        var size = _richImageRegionDrag.Size;
        if (size.X <= 0f || size.Y <= 0f)
        {
            return;
        }

        var start = _richImageRegionDrag.StartPoint;
        var end = _richImageRegionDrag.Point;
        var left = Math.Clamp(Math.Min(start.X, end.X) / size.X, 0f, 1f);
        var top = Math.Clamp(Math.Min(start.Y, end.Y) / size.Y, 0f, 1f);
        var right = Math.Clamp(Math.Max(start.X, end.X) / size.X, 0f, 1f);
        var bottom = Math.Clamp(Math.Max(start.Y, end.Y) / size.Y, 0f, 1f);
        if (right - left < 0.02f || bottom - top < 0.02f)
        {
            return;
        }

        BeginRichRegionComment(rich, hash => ReviewRegionAnchor.Image(left, top, right - left, bottom - top, hash));
    }

    [Command]
    private void RichTableCellDrag(int payload)
    {
        if (ActiveRichPreviewState is not { Kind: RichPreviewKind.Table } rich || !CanRichRegionComment(rich))
        {
            return;
        }

        if (_richTableCellDrag.Phase != DragPhase.Up || _richTableCellDrag.Cancelled)
        {
            return;
        }

        const float cellWidth = 140f;
        const float cellHeight = 24f;
        var startRow = payload >> 8;
        var startColumn = payload & 0xFF;
        var rowCount = rich.TableRows?.Count ?? 0;
        var columnCount = rich.TableHeaders?.Count ?? 0;
        if (rowCount <= 0 || columnCount <= 0)
        {
            return;
        }

        var endRow = Math.Clamp(startRow + (int)MathF.Floor(_richTableCellDrag.Point.Y / cellHeight), 0, rowCount - 1);
        var endColumn = Math.Clamp(startColumn + (int)MathF.Floor(_richTableCellDrag.Point.X / cellWidth), 0, columnCount - 1);
        var firstRow = Math.Min(startRow, endRow);
        var lastRow = Math.Max(startRow, endRow);
        var firstColumn = Math.Min(startColumn, endColumn);
        var lastColumn = Math.Max(startColumn, endColumn);
        BeginRichRegionComment(
            rich,
            hash => ReviewRegionAnchor.Table(firstRow, lastRow, firstColumn, lastColumn, hash));
    }

    [Command]
    private void OpenRichNotebookCellComment(int cellIndex)
    {
        if (ActiveRichPreviewState is not { Kind: RichPreviewKind.Notebook } rich || !CanRichRegionComment(rich))
        {
            return;
        }

        BeginRichRegionComment(rich, hash => ReviewRegionAnchor.Notebook(cellIndex, hash));
    }

    private void RenderRichImage(Ui<Command> ui, ForgePalette p, RichPreviewState state)
    {
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f))
        {
            var regionMode = state.RegionMode && CanRichRegionComment(state);
            using (var host = ui.Column(id: "image_preview_stage")
                .Grow()
                .MinWidth(0f)
                .MinHeight(0f)
                .Clip())
            {
                if (regionMode)
                {
                    host.OnDrag(_richImageRegionDrag, RichImageRegionDragCommand);
                }

                using (ui.Column().FillWidth().FillHeight().Pad(16f).ItemsCenter().JustifyCenter())
                {
                    if (state.Image is not null)
                    {
                        ui.Image(state.Image)
                            .Label(state.Caption.Length > 0 ? state.Caption : state.RelativePath)
                            .Fit(ImageFit.Contain)
                            .Grow()
                            .MinWidth(0f)
                            .MinHeight(0f);
                    }
                    else
                    {
                        ui.Text(Loc.Instance["files.preview.image.caption"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextMuted);
                    }
                }

                if (regionMode && _richImageRegionDrag.Held && _richImageRegionDrag.Phase != DragPhase.Up)
                {
                    var size = _richImageRegionDrag.Size;
                    var start = _richImageRegionDrag.StartPoint;
                    var end = _richImageRegionDrag.Point;
                    var left = MathF.Max(0f, MathF.Min(start.X, end.X));
                    var top = MathF.Max(0f, MathF.Min(start.Y, end.Y));
                    var right = MathF.Min(size.X, MathF.Max(start.X, end.X));
                    var bottom = MathF.Min(size.Y, MathF.Max(start.Y, end.Y));
                    if (right > left && bottom > top)
                    {
                        ui.Box()
                            .Absolute(left, top)
                            .Width(right - left)
                            .Height(bottom - top)
                            .Fill(p.RegionSelectionFill)
                            .Border(1f, p.RegionSelectionBorder)
                            .KeepSize();
                    }
                }
            }

            RenderRichRegionComposer(ui, state);
        }
    }

    private void RenderRichTable(Ui<Command> ui, ForgePalette p, RichPreviewState state)
    {
        var headers = state.TableHeaders ?? [];
        var rows = state.TableRows ?? [];
        var canComment = CanRichRegionComment(state);
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f))
        {
            using (ui.Column(id: "table_preview_stage").Grow().MinWidth(0f).MinHeight(0f).Scroll().Scrollbars(ForgeMetrics.ScrollBarSize, true))
            {
                if (headers.Count > 0)
                {
                    using (ui.Row().FillWidth().Height(28f).Fill(p.PanelTitleBar).BorderBottom(1f, p.Border))
                    {
                        for (var c = 0; c < headers.Count; c++)
                        {
                            ui.Text(headers[c], id: 100000 + c)
                                .Font(ForgeFonts.CodeBold)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextPrimary)
                                .Width(140f)
                                .KeepSize()
                                .Pad(new Edges(8f, 0f, 8f, 0f))
                                .Ellipsis()
                                .Tooltip(headers[c]);
                        }
                    }
                }

                for (var r = 0; r < rows.Count; r++)
                {
                    var row = rows[r];
                    var band = r % 2 == 0 ? p.CardBg : p.SurfaceSubtle;
                    using (ui.Row(id: r).FillWidth().MinHeight(24f).Fill(band))
                    {
                        for (var c = 0; c < headers.Count && c < row.Length; c++)
                        {
                            var value = row[c];
                            using (var cell = ui.Row(id: 150000 + (r * 64) + c)
                                .Width(140f)
                                .Height(24f)
                                .KeepSize()
                                .Pad(new Edges(8f, 0f, 8f, 0f))
                                .Fill(band)
                                .ItemsCenter())
                            {
                                if (canComment)
                                {
                                    cell.OnDrag(_richTableCellDrag, RichTableCellDragCommand((r << 8) | c));
                                }

                                ui.Text(value, id: 200000 + (r * 64) + c)
                                    .Font(ForgeFonts.Code)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.TextSecondary)
                                    .Grow()
                                    .MinWidth(0f)
                                    .Ellipsis()
                                    .Tooltip(value);
                            }
                        }
                    }
                }
            }

            RenderRichRegionComposer(ui, state);
        }
    }

    private void RenderRichNotebook(Ui<Command> ui, ForgePalette p, RichPreviewState state)
    {
        var cells = state.NotebookCells ?? [];
        var richStyle = ForgeTranscript.GetRichTextStyle(p);
        var canComment = CanRichRegionComment(state);
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f))
        {
            using (ui.Column(id: "notebook_preview_stage").Grow().MinWidth(0f).MinHeight(0f).Pad(12f).Gap(8f).Scroll().Scrollbars(ForgeMetrics.ScrollBarSize, true))
            {
                for (var i = 0; i < cells.Count; i++)
                {
                    var cell = cells[i];
                    using (ui.Column(id: i * 8 + 1)
                        .FillWidth()
                        .Pad(10f)
                        .Gap(6f)
                        .Radius(ForgeMetrics.RadiusSm)
                        .Fill(p.SurfaceSubtle)
                        .Border(1f, p.DividerSubtle))
                    {
                        using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                        {
                            ui.Text($"[{cell.CellType}]")
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSize2xs)
                                .TextColor(p.TextMuted);
                            if (cell.Truncated)
                            {
                                ui.Text(Loc.Instance["files.preview.truncated"]).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
                            }

                            ui.Spacer();
                            if (canComment)
                            {
                                var label = Loc.Instance["files.preview.region.title"];
                                using (var commentButton = ui.Row(id: 500000 + i, role: Role.Button, label: label)
                                    .Height(24f)
                                    .MinWidth(24f)
                                    .MinHeight(24f)
                                    .PadX(6f)
                                    .Radius(ForgeMetrics.RadiusSm)
                                    .Fill(ColorF.Transparent)
                                    .HoverFill(p.SurfaceHover)
                                    .Cursor(PointerCursor.Pointer)
                                    .ItemsCenter()
                                    .OnClick(OpenRichNotebookCellCommentCommand(i)))
                                {
                                    ui.Text(label)
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.BrandAction);
                                }
                            }
                        }

                        if (cell.Markdown is not null)
                        {
                            ForgeTranscript.RenderMarkdownDocument(ui, p, cell.Markdown, richStyle, default, rowIndex: 2000 + i);
                        }
                        else if (cell.Source.Length > 0)
                        {
                            ui.Text(cell.Source, id: 340000 + i)
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSizeCode)
                                .TextColor(p.TextPrimary)
                                .Selectable(true)
                                .OnContextMenuCommand(ForgeTextContextMenu.SelectableCommand(340000 + i))
                                .Wrap();
                        }

                        for (var o = 0; o < cell.Outputs.Count; o++)
                        {
                            ui.Text(cell.Outputs[o], id: 300000 + (i * 32) + o)
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextSecondary)
                                .Selectable(true)
                                .OnContextMenuCommand(ForgeTextContextMenu.SelectableCommand(300000 + (i * 32) + o))
                                .Wrap();
                        }
                    }
                }
            }

            RenderRichRegionComposer(ui, state);
        }
    }

    private static void RenderRichPlaceholder(Ui<Command> ui, ForgePalette p, RichPreviewState state)
    {
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Pad(20f).ItemsCenter().JustifyCenter().Gap(8f))
        {
            ui.Icon(ForgeIcons.Document).Size(28f).TextColor(p.TextMuted).Decorative();
            if (state.PlaceholderBody.Length > 0)
            {
                ui.Text(state.PlaceholderBody)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextSecondary)
                    .Wrap()
                    .TextAlign(TextAlign.Center);
            }

            if (state.ByteSize > 0)
            {
                ui.Text(CultureInfo.InvariantCulture, $"{state.ByteSize:N0} B")
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted);
            }
        }
    }

    private bool IsPinnedPreviewCoverActive =>
        _previewCoveringMain && _rightPinned && !_previewMinimized && EffectivePreviewWidth() > 0f;

    private bool IsRegionInsidePinnedPreviewCover(WorkbenchRegion region)
    {
        if (!IsPinnedPreviewCoverActive)
        {
            return false;
        }

        if (region is WorkbenchRegion.Main or WorkbenchRegion.Inspector)
        {
            return true;
        }

        var main = Array.IndexOf(_regionOrder, WorkbenchRegion.Main);
        var inspector = Array.IndexOf(_regionOrder, WorkbenchRegion.Inspector);
        var sidebar = Array.IndexOf(_regionOrder, region);
        return (main < sidebar && sidebar < inspector) || (inspector < sidebar && sidebar < main);
    }

    private void RenderPreviewCoverOverlay(Ui<Command> ui, ForgePalette p)
    {
        if (!IsPinnedPreviewCoverActive)
        {
            return;
        }

        var titleBarHeight = MathF.Max(ForgeMetrics.TitleBarHeight, ui.TitleBarHeight);
        var windowWidth = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1440f;
        var windowHeight = Window.Bounds.Height > 0 ? Window.Bounds.Height : 900f;
        var height = MathF.Max(0f, windowHeight - titleBarHeight);
        if (height <= 0f)
        {
            return;
        }

        var main = RegionSlotBounds(WorkbenchRegion.Main, windowWidth);
        var inspector = RegionSlotBounds(WorkbenchRegion.Inspector, windowWidth);
        var coverLeft = MathF.Min(main.X, inspector.X);
        var coverRight = MathF.Max(main.X + main.Width, inspector.X + inspector.Width);
        var coverWidth = MathF.Max(0f, coverRight - coverLeft);
        if (coverWidth <= 0f)
        {
            return;
        }

        var hasFilesColumn = AnyDockedRightTopPage || AnyDockedRightBottomPage;
        var filesWidth = hasFilesColumn ? MathF.Min(_inspectorWidth, MathF.Max(0f, coverWidth - 1f)) : 0f;
        var previewWidth = MathF.Max(0f, coverWidth - (hasFilesColumn ? filesWidth + 1f : 0f));
        using (ui.Row(id: "preview_cover_overlay")
            .Pin(Align.Start, Align.Start, coverLeft, titleBarHeight)
            .Width(coverWidth)
            .Height(height)
            .KeepSize()
            .Fill(p.WindowBg))
        {
            if (IsPreviewLeftOfFiles())
            {
                RenderPreviewColumn(ui, p, previewWidth, null);
                if (hasFilesColumn)
                {
                    ui.Box().Width(1f).FillHeight().Fill(p.Border).KeepSize();
                    using (ui.Column().Width(filesWidth).FillHeight().KeepSize().Fill(p.SidebarBg))
                    {
                        RenderRightFilesColumn(ui, p, null);
                    }
                }
            }
            else
            {
                if (hasFilesColumn)
                {
                    using (ui.Column().Width(filesWidth).FillHeight().KeepSize().Fill(p.SidebarBg))
                    {
                        RenderRightFilesColumn(ui, p, null);
                    }

                    ui.Box().Width(1f).FillHeight().Fill(p.Border).KeepSize();
                }

                RenderPreviewColumn(ui, p, previewWidth, null);
            }
        }
    }
}
