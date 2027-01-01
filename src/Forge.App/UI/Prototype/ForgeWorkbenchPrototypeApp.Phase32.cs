using System.Globalization;
using System.Text;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{

    private string _changedStatsSummary = "工作区干净";
    private string _selectedSpecNodeId = string.Empty;

    private sealed class CodeTabState
    {
        public required string FullPath { get; init; }
        public required string RelativePath { get; init; }
        public string? WorkspaceRoot { get; init; }
        public required ForgeCodeLanguage Language { get; init; }
        public required ForgeCodeDocument Editor { get; init; }
        public required ForgeCodeEditorControl<Command> EditorControl { get; init; }
        public required TextEditor FindEditor { get; init; }
        public required TextEditor ReplaceEditor { get; init; }
        public bool FindOpen { get; set; }
        public bool ReplaceOpen { get; set; }
        public ForgeCodeEditorMetrics EditorMetrics { get; } = new();
        public PointerState LinePointer { get; } = new();
        public PointerState InlayPointer { get; } = new();
        public List<StyledRun> SyntaxRuns { get; set; } = [];
        public List<TextMatch> FindMatches { get; set; } = [];
        public bool FindTruncated { get; set; }
        public int CurrentMatchIndex { get; set; }
        public List<TextMatch> DisplayMatches { get; } = [];
        public List<StyledRun> DisplayRuns { get; } = [];
        public List<StyledRun> SemanticRuns { get; } = [];
        public bool UseDisplayRuns { get; set; }
        public int DisplayMatchCurrent { get; set; } = -1;
        public int DisplayMatchVersion { get; set; }
        public int LastTextVersion { get; set; }
        public int LastCaret { get; set; }
        public int LastAnchor { get; set; }
        public bool FoldingInitialized { get; set; }
        public bool FoldingScheduled { get; set; }
        public double FoldingDueTime { get; set; }
        public long FoldingGeneration { get; set; }
        public bool FoldingRefreshRequested { get; set; }
        public bool WordWrap { get; set; }
        public bool IsReadOnly { get; set; }
        public bool IsDirty { get; set; }
        public bool IsSaving { get; set; }
        public bool SavePending { get; set; }
        public int EditVersion { get; set; }
        public bool IsMarkdownFile { get; init; }
        public bool IsMarkdownPreview { get; set; }
        public MarkdownDocument? MarkdownDoc { get; set; }
        public int MarkdownDocVersion { get; set; } = -1;
        public bool ShowLineNumbers { get; set; } = true;
        public bool IsImageFile { get; init; }
        /// <summary>The read-only text buffer was dropped while the tab was off screen and reloads when selected.</summary>
        public bool UnloadedText { get; set; }
        public ImageSource? ImagePreview { get; set; }
        public string? ImagePreviewError { get; set; }
        public bool ImagePreviewLoading { get; set; }
        public ForgeReviewComposerState ReviewComposer { get; set; } = new();
        public ForgeCodeEditorMenuMode ContextMenuMode { get; set; }
        public int ContextSubmenu { get; set; } = -1;
        public PointerState[] ContextSubmenuPointers { get; } = [new(), new(), new(), new()];
        public long ReviewCommentsVersion { get; set; } = -1;
        public int ReviewCommentsEditVersion { get; set; } = -1;
        public List<ReviewComment> ResolvedReviewComments { get; } = [];
        public HashSet<long> LostReviewComments { get; } = [];
    }

    // Cached readonly callbacks (constructed once in ctor -> zero per-frame closure allocations)
    private ForgeCodeEditorCallbacks<Command> _codeEditorCallbacks;

    // Phase 3.2a: Left Sidebar Mode (0 = Project/Session Tree, 1 = Workspace File Tree)
    private int _sidebarBandIndex;
    private readonly List<ForgeFileTreeItem> _fileTreeRoots = [];
    private readonly List<ForgeFileTreeItem> _flattenedFileTree = [];
    private string _selectedFileTreePath = string.Empty;
    private string _lastFileTreeFilter = string.Empty;
    private bool _fileTreeDirty = true;
    private long _fileTreeLoadGeneration;

    // Phase 3.2a: Right Inspector Changed File Tree & Review Comments
    private const string ChangedTreeListId = "changed_tree_list";
    private readonly HashSet<string> _collapsedChangedDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _viewedChangedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ForgeChangedTreeNode> _changedTreeNodes = [];
    private bool _changedTreeDirty = true;

    private void InitializePhase32Callbacks()
    {
        _codeEditorCallbacks = new ForgeCodeEditorCallbacks<Command>(
            OnTextChanged: CodeEditorTextChangedCommand,
            OnFindChanged: CodeEditorFindChangedCommand,
            OnPrevMatch: CodeEditorPrevMatchCommand,
            OnNextMatch: CodeEditorNextMatchCommand,
            OnToggleWrap: CodeEditorToggleWrapCommand,
            OnToggleReadOnly: CodeEditorToggleReadOnlyCommand,
            OnSave: CodeEditorSaveCommand,
            OnToggleMarkdownPreview: CodeEditorToggleMarkdownPreviewCommand,
            OnCopyAll: CodeEditorCopyAllCommand,
            OnCopyRelativePath: CodeEditorCopyRelativePathCommand,
            OnOpenExternal: CodeEditorOpenExternalCommand,
            OnRevealInExplorer: CodeEditorRevealInExplorerCommand,
            OnToggleLineNumbers: CodeEditorToggleLineNumbersCommand,
            OnToggleReviewCommentBox: CodeEditorToggleReviewCommentBoxCommand,
            OnOpenReviewCommentAtLine: CodeEditorOpenReviewCommentAtLineCommand,
            OnReviewSave: ReviewSurfaceSaveCommand,
            OnReviewSend: ReviewSurfaceSendCommand,
            OnReviewDelete: ReviewSurfaceDeleteCommand,
            OnReviewCancel: ReviewSurfaceCancelCommand,
            OnReviewSendFile: ReviewSurfaceSendFileCommand,
            OnReviewFocusChanged: ReviewSurfaceFocusChangedCommand,
            OnOpenContextMenu: CodeEditorOpenContextMenuCommand,
            OnToggleContextMenu: CodeEditorToggleContextMenuCommand,
            OnDismissContextMenu: CodeEditorDismissContextMenuCommand,
            ReviewCardActions: ReviewCardActions,
            OnLspCompletion: CodeLspCompletionCommand,
            OnLspHover: CodeLspHoverCommand,
            OnLspDefinition: CodeLspDefinitionCommand,
            OnLspImplementation: CodeLspImplementationCommand,
            OnLspReferences: CodeLspReferencesCommand,
            OnLspRename: CodeLspRenameCommand,
            OnLspCodeActions: CodeLspCodeActionsCommand,
            OnLspFormat: CodeLspFormatCommand,
            OnLspSymbols: CodeLspSymbolsCommand,
            OnLspDiagnostics: CodeLspDiagnosticsCommand,
            OnLspNextCompletion: CodeLspNextCompletionCommand,
            OnLspPrevCompletion: CodeLspPrevCompletionCommand,
            OnLspAcceptCompletion: CodeLspAcceptCompletionCommand,
            OnLspSignatureHelp: CodeLspSignatureHelpCommand,
            OnLspSignatureNext: CodeLspSignatureNextCommand,
            OnLspSignaturePrev: CodeLspSignaturePrevCommand,
            OnLspWorkspaceSymbol: CodeLspWorkspaceSymbolCommand,
            OnLspDocumentHighlight: CodeLspDocumentHighlightCommand,
            OnLspDismissBanner: CodeLspDismissBannerCommand,
            OnLspDismissPopups: CodeLspDismissPopupsCommand,
            OnToggleFoldAtLine: CodeEditorToggleFoldAtLineCommand,
            OnToggleFold: CodeEditorToggleFoldCommand,
            OnFoldAll: CodeEditorFoldAllCommand,
            OnUnfoldAll: CodeEditorUnfoldAllCommand,
            OnToggleAutoFolding: CodeEditorToggleAutoFoldingCommand,
            OnToggleInlayHints: CodeEditorToggleInlayHintsCommand,
            OnCodeEditorScrolled: CodeEditorScrolledCommand,
            OnEditorLinePointerMove: CodeEditorLineHoverCommand,
            OnInlayHintPointerMove: CodeEditorInlayHoverCommand,
            OnInlayHintClick: CodeEditorInlayClickCommand,
            OnDiagnosticClick: CodeLspDiagnosticClickCommand,
            OnLspDiagnosticsFilter: CodeLspSetDiagnosticFilterCommand,
            OnContextSubmenu: CodeEditorOpenContextSubmenuCommand,
            OnContextSubmenuHover: CodeEditorHoverContextSubmenuCommand,
            OnDismissContextSubmenu: CodeEditorDismissContextSubmenuCommand,
            OnUndo: CodeEditorUndoCommand,
            OnRedo: CodeEditorRedoCommand,
            OnCut: CodeEditorCutCommand,
            OnCopy: CodeEditorCopyCommand,
            OnPaste: CodeEditorPasteCommand,
            OnSelectAll: CodeEditorSelectAllCommand,
            OnTransformUpper: CodeEditorTransformUpperCommand,
            OnTransformLower: CodeEditorTransformLowerCommand,
            OnTransformTitle: CodeEditorTransformTitleCommand,
            OnTransformInvertCase: CodeEditorTransformInvertCaseCommand,
            OnLeadingTabsToSpaces: CodeEditorLeadingTabsToSpacesCommand,
            OnLeadingSpacesToTabs: CodeEditorLeadingSpacesToTabsCommand,
            OnIndentSelection: CodeEditorIndentSelectionCommand,
            OnDeleteLine: CodeEditorDeleteLineCommand,
            OnFind: CodeEditorFindCommand,
            OnReplace: CodeEditorReplaceCommand,
            OnReplaceChanged: CodeEditorReplaceChangedCommand,
            OnReplaceCurrent: CodeEditorReplaceCurrentCommand,
            OnReplaceAll: CodeEditorReplaceAllCommand,
            OnCloseReplace: CodeEditorCloseReplaceCommand,
            OnEditorEscape: CodeEditorEscapeCommand,
            OnToggleEditorDisplay: CodeEditorToggleDisplayOptionCommand,
            OnEditorResized: CodeEditorResizedCommand,
            OnLinkFollowed: CodeEditorLinkFollowedCommand,
            OnEditorFocusChanged: CodeEditorFocusChangedCommand);
    }

    private CodeTabState CreateCodeTabState(
        string fullPath,
        string relativePath,
        string content,
        bool isReadOnly = false,
        string? workspaceRoot = null,
        bool isImage = false)
    {
        var lang = ForgeSyntaxHighlighter.DetectLanguage(relativePath);
        var isMd = relativePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith(".mdx", StringComparison.OrdinalIgnoreCase);
        var editor = new ForgeCodeDocument(Math.Max(64, content.Length + 16))
        {
            Language = lang,
            KeymapHandler = TryHandleCodeDocumentKeymap,
        };
        editor.SetText(content);
        // Start at the top: leaving the caret at the end made focusing the editor reveal the end and jump the viewport
        // to the bottom.
        editor.MoveTo(0);
        editor.IsReadOnly = isReadOnly;
        editor.IndentationSize = _editorIndentationSize;
        editor.TabsToSpaces = _editorTabsToSpaces;
        editor.UseCSharpIndentation = IsCSharpPath(relativePath);
        editor.HyperlinksEnabled = _editorHyperlinks;
        editor.OpenHyperlink = OpenCodeHyperlink;
        var control = new ForgeCodeEditorControl<Command>
        {
            Document = editor,
            NextCompletionCommand = CodeLspNextCompletionCommand,
            PrevCompletionCommand = CodeLspPrevCompletionCommand,
            AcceptCompletionCommand = CodeLspAcceptCompletionCommand,
            DismissCompletionCommand = CodeLspDismissCompletionCommand,
            ToggleFoldAtLineCommand = CodeEditorToggleFoldAtLineCommand,
            CodeActionsCommand = CodeLspCodeActionsCommand,
            DiagnosticClickCommand = CodeLspDiagnosticClickCommand,
            InlayClickCommand = CodeEditorInlayClickCommand,
            OpenReviewAtLineCommand = CodeEditorOpenReviewCommentAtLineCommand,
        };
        var runs = ForgeSyntaxHighlighter.Tokenize(content, lang);
        return new CodeTabState
        {
            FullPath = fullPath,
            RelativePath = relativePath,
            WorkspaceRoot = workspaceRoot,
            Language = lang,
            Editor = editor,
            EditorControl = control,
            FindEditor = new TextEditor { Multiline = false },
            ReplaceEditor = new TextEditor { Multiline = false },
            SyntaxRuns = runs,
            IsReadOnly = isReadOnly,
            WordWrap = _editorWordWrap,
            IsDirty = false,
            IsMarkdownFile = isMd,
            IsMarkdownPreview = false,
            MarkdownDocVersion = -1,
            ShowLineNumbers = _editorShowLineNumbers,
            IsImageFile = isImage,
            LastTextVersion = editor.TextVersion,
            LastCaret = editor.Caret,
            LastAnchor = editor.Anchor,
        };
    }

    private void RebuildChangedTreeIfDirty()
    {
        if (!_changedTreeDirty)
        {
            return;
        }

        var items = new List<(string Path, string StatusCode, int Added, int Removed, bool IsBinary, bool IsStaged, bool IsViewed)>(_activeChangedFiles.Count);
        for (var i = 0; i < _activeChangedFiles.Count; i++)
        {
            var f = _activeChangedFiles[i];
            items.Add((
                f.Path,
                f.Code,
                f.AddedLines,
                f.RemovedLines,
                f.IsBinary,
                f.IsStaged,
                IsChangedFileViewed(f)));
        }

        ForgeTrees.BuildChangedFileTree(items, _collapsedChangedDirs, _pickedChangedPaths, _changedTreeNodes);
        _changedTreeDirty = false;
    }

    private void RebuildFileTreeIfDirty()
    {
        if (!_fileTreeDirty)
        {
            return;
        }

        ForgeTrees.FlattenFileTree(_fileTreeRoots, ReadOnlySpan<char>.Empty, _flattenedFileTree);
        _fileTreeDirty = false;
    }

    private int _totalWorkspaceFileCount;

    private static int CountNonDirectoryFiles(IReadOnlyList<ForgeFileTreeItem> nodes)
    {
        var count = 0;
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsDirectory)
            {
                count += CountNonDirectoryFiles(node.Children);
            }
            else
            {
                count++;
            }
        }

        return count;
    }

    [Command]
    private void SelectSidebarBand(int index)
    {
        _sidebarBandIndex = index == 1 ? 1 : 0;
        if (_sidebarBandIndex == 1 && _fileTreeRoots.Count == 0 && _backend is not null)
        {
            var rootDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
            LoadLiveWorkspaceFileTreeRoot(rootDir);
        }
    }



    [Command]
    private void ClickFileTreeNode(int flatIndex)
    {
        if (flatIndex < 0 || flatIndex >= _flattenedFileTree.Count)
        {
            return;
        }

        var node = _flattenedFileTree[flatIndex];
        _selectedFileTreePath = node.RelativePath;

        if (node.IsDirectory)
        {
            node.IsExpanded = !node.IsExpanded;
            var key = NormalizeRelativePath(node.RelativePath);
            if (node.IsExpanded)
            {
                _expandedFileTreePaths.Add(key);
                EnsureFileTreeChildrenMaterialized(node);
                ApplyFileTreeGitStatus();
            }
            else
            {
                _expandedFileTreePaths.Remove(key);
            }

            _fileTreeDirty = true;
            return;
        }

        OpenCodeFileTab(node.FullPath, node.RelativePath);
    }

    [Command]
    private void ClickChangedTreeNode(int treeIndex)
    {
        if (treeIndex < 0 || treeIndex >= _changedTreeNodes.Count)
        {
            return;
        }

        var node = _changedTreeNodes[treeIndex];
        var modifiers = CanPickChangedRows ? Modifiers : KeyModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Ctrl) || modifiers.HasFlag(KeyModifiers.Meta))
        {
            ToggleChangedNodePick(node);
            return;
        }

        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            ExtendChangedNodePick(node);
            return;
        }

        _changedPickAnchorKey = node.Key;
        if (node.IsDirectory)
        {
            if (!_collapsedChangedDirs.Remove(node.Key))
            {
                _collapsedChangedDirs.Add(node.Key);
            }

            _changedTreeDirty = true;
            return;
        }

        if (_pickedChangedPaths.Count > 0)
        {
            SetChangedPicksIEnumerable([]);
        }

        if (node.FileIndex >= 0 && node.FileIndex < _activeChangedFiles.Count)
        {
            SelectChangedFile(node.FileIndex);
        }
    }

    [Command]
    private void ToggleChangedTreeNodePick(int treeIndex)
    {
        if (!CanPickChangedRows || treeIndex < 0 || treeIndex >= _changedTreeNodes.Count)
        {
            return;
        }

        ToggleChangedNodePick(_changedTreeNodes[treeIndex]);
    }

    [Command]
    private void ExtendChangedTreeNodePick(int treeIndex)
    {
        if (!CanPickChangedRows || treeIndex < 0 || treeIndex >= _changedTreeNodes.Count)
        {
            return;
        }

        ExtendChangedNodePick(_changedTreeNodes[treeIndex]);
    }

    private void OpenCodeFileTab(
        string fullPath,
        string relativePath,
        string? workspaceRootOverride = null,
        bool newTab = false,
        int revealStartLine = 0,
        int revealEndLine = 0,
        long revealCommentId = 0,
        bool startMarkdownPreview = false) =>
        OpenPreviewFileTab(
            fullPath,
            relativePath,
            workspaceRootOverride,
            newTab,
            revealStartLine,
            revealEndLine,
            revealCommentId,
            startMarkdownPreview);

    private PreviewTabState? FindPreviewTabForCodeState(CodeTabState state)
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (ReferenceEquals(_previewTabs[i].Code, state))
            {
                return _previewTabs[i];
            }
        }

        return null;
    }

    private void RefreshPreviewTitleForCodeState(CodeTabState state)
    {
        if (FindPreviewTabForCodeState(state) is { } tab)
        {
            RefreshPreviewTabTitle(tab);
        }
    }

    private static void EnableMarkdownPreview(CodeTabState state)
    {
        state.IsMarkdownPreview = true;
        var raw = state.Editor.Value;
        state.MarkdownDoc = MarkdownDocument.Parse(ForgeMath.PreprocessMarkdownForMath(raw));
        state.MarkdownDocVersion = state.EditVersion;
    }

    private void RenderCodeImagePreview(Ui<Command> ui, ForgePalette p, CodeTabState state)
    {
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
        {
            using (ui.Row()
                .FillWidth()
                .Height(32f)
                .Pad(new Edges(10f, 0f, 8f, 0f))
                .Gap(5f)
                .Fill(p.PanelBand)
                .BorderBottom(1f, p.Border)
                .ItemsCenter())
            {
                ui.Icon(ForgeIcons.Image).Size(14f).TextColor(p.BrandAction).Decorative();
                ui.Text(state.RelativePath)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f)
                    .Tooltip(state.RelativePath);
                ui.ForgeStatusPill("只读预览", ForgeTone.Brand);
                using (ui.Row().Gap(ForgeMetrics.IconButtonGapSmall).ItemsCenter())
                {
                    ui.ForgeIconButton(ForgeIcons.WindowExternal, Loc.Instance["project.openVscode"], CodeEditorOpenExternalCommand, size: ForgeIconButtonSize.Small, tooltip: "在外部编辑器中打开");
                    ui.ForgeIconButton(ForgeIcons.Folder, "在资源管理器中显示", CodeEditorRevealInExplorerCommand, size: ForgeIconButtonSize.Small, tooltip: "在资源管理器中显示");
                }
            }

            if (state.ReviewComposer.IsOpen)
            {
                var actions = new ForgeReviewActionCallbacks<Command>(
                    ReviewSurfaceSaveCommand,
                    ReviewSurfaceSendCommand,
                    ReviewSurfaceDeleteCommand,
                    ReviewSurfaceCancelCommand,
                    ReviewSurfaceSendFileCommand,
                    ReviewSurfaceFocusChangedCommand);
                ui.RenderForgeReviewComposer(state.ReviewComposer, in actions);
            }

            using (ui.Column()
                .Grow()
                .MinWidth(0f)
                .MinHeight(0f)
                .Pad(new Edges(20f))
                .ScrollY()
                .Scrollbars(ForgeMetrics.ScrollBarSize, true)
                .ItemsCenter()
                .Justify(Justify.Center))
            {
                if (state.ImagePreviewLoading)
                {
                    ui.Text("正在加载图片…")
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextMuted);
                }
                else if (state.ImagePreviewError is { Length: > 0 } error)
                {
                    ui.Text(error)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.StatusError)
                        .Wrap()
                        .TextAlign(TextAlign.Center);
                }
                else if (state.ImagePreview is not null)
                {
                    ui.Image(state.ImagePreview)
                        .Fit(ImageFit.Contain)
                        .Grow()
                        .MinWidth(0f)
                        .MinHeight(0f);
                }
                else
                {
                    ui.Text("没有可显示的图片。")
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextMuted);
                }
            }
        }
    }

    private static int RevealCodeLines(CodeTabState state, int startLine, int endLine)
    {
        if (startLine <= 0 || state.IsMarkdownPreview)
        {
            return 0;
        }

        var text = state.Editor.Text;
        var totalLines = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                totalLines++;
            }
        }

        var from = Math.Clamp(startLine, 1, totalLines);
        var to = Math.Clamp(endLine > 0 ? endLine : from, from, totalLines);
        var line = 1;
        var startOffset = from == 1 ? 0 : text.Length;
        var endOffset = text.Length;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n')
            {
                continue;
            }

            if (line == to)
            {
                endOffset = i;
                break;
            }

            line++;
            if (line == from)
            {
                startOffset = i + 1;
            }
        }

        if (endOffset < startOffset)
        {
            endOffset = startOffset;
        }

        state.Editor.UnfoldContaining(from - 1);
        state.Editor.Select(startOffset, endOffset);
        state.LastCaret = state.Editor.Caret;
        state.LastAnchor = state.Editor.Anchor;
        return from;
    }

    private CodeTabState? ActiveCodeState
    {
        get
        {
            if (_commandPreviewTabOverride?.Code is { } overrideCode)
            {
                return overrideCode;
            }

            if (_previewPaneActive && ActivePreviewTab?.Code is { } previewCode)
            {
                return previewCode;
            }

            if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count && _tabs[_activeTabIndex].CodeState is { } tabCode)
            {
                return tabCode;
            }

            return ActivePreviewTab?.Code;
        }
    }

    // ─── Code Editor Commands ──────────────────────────────────────────────
    [Command]
    private void CodeEditorFocusChanged()
    {
        if (ActiveCodeState is not { } state || !FocusIsIn(ForgeCodeDiffView.CodeEditorFieldId) || !PointerIsInCodeEditorBody(state))
        {
            return;
        }

        ScrollCodeEditorFieldTo(state, CodeEditorScrollY(state));
    }

    [Command]
    private void CodeEditorTextChanged()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        var textVersion = state.Editor.TextVersion;
        var textChanged = textVersion != state.LastTextVersion;
        var caretChanged = state.Editor.Caret != state.LastCaret || state.Editor.Anchor != state.LastAnchor;
        state.LastTextVersion = textVersion;
        state.LastCaret = state.Editor.Caret;
        state.LastAnchor = state.Editor.Anchor;
        if (!textChanged && !caretChanged)
        {
            return;
        }

        if (!textChanged)
        {
            if (state.ReviewComposer is { IsOpen: true, IsBusy: false } composer)
            {
                composer.Close();
            }

            CloseCodeLspCompletionForState(state);
            RequestCodeLspHighlights(state);
            ScheduleCodeLspCodeActions(state, immediate: false);
            return;
        }

        var text = state.Editor.Value;
        state.SyntaxRuns = ForgeSyntaxHighlighter.Tokenize(text, state.Language);
        state.EditVersion++;
        state.IsDirty = true;
        OnCodeLspTextChanged(state, text);
        ScheduleCodeFolding(state, immediate: false);
        var previewTab = FindPreviewTabForCodeState(state);
        if (previewTab is not null)
        {
            if (previewTab.IsReusable)
            {
                previewTab.IsReusable = false;
                previewTab.Id = PinnedPreviewId(previewTab.FullPath);
            }

            RefreshPreviewTabTitle(previewTab);
        }
        else if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
        {
            _tabs[_activeTabIndex].IsDirty = true;
        }

        if (state.FindOpen || state.ReplaceOpen)
        {
            var query = state.FindEditor.Text.ToString();
            if (!string.IsNullOrEmpty(query))
            {
                state.FindMatches = ForgeSyntaxHighlighter.FindMatches(text, query, out var truncated);
                state.FindTruncated = truncated;
                state.CurrentMatchIndex = state.FindMatches.Count > 0
                    ? Math.Clamp(state.CurrentMatchIndex, 0, state.FindMatches.Count - 1)
                    : 0;
            }
            else
            {
                state.FindMatches = [];
                state.FindTruncated = false;
                state.CurrentMatchIndex = 0;
            }

            RefreshCodeDisplayMatches(state);
        }

        RebuildCodeDisplayRuns(state);
    }

    private void RefreshCodeFindMatches(CodeTabState state, bool revealCurrent)
    {
        var query = state.FindEditor.Text.ToString();
        if (string.IsNullOrEmpty(query))
        {
            state.FindMatches = [];
            state.FindTruncated = false;
            state.CurrentMatchIndex = 0;
        }
        else
        {
            state.FindMatches = ForgeSyntaxHighlighter.FindMatches(state.Editor.Value, query, out var truncated);
            state.FindTruncated = truncated;
            state.CurrentMatchIndex = state.FindMatches.Count > 0
                ? Math.Clamp(state.CurrentMatchIndex, 0, state.FindMatches.Count - 1)
                : 0;
        }

        RefreshCodeDisplayMatches(state, revealCurrent);
    }

    private void CloseCodeEditorFindPanel(CodeTabState state, bool focusEditor)
    {
        state.ReplaceOpen = false;
        state.FindOpen = false;
        state.FindMatches = [];
        state.FindTruncated = false;
        state.CurrentMatchIndex = 0;
        RefreshCodeDisplayMatches(state);
        if (focusEditor)
        {
            var scrollY = CodeEditorScrollY(state);
            Focus(ForgeCodeDiffView.CodeEditorFieldId);
            ScrollCodeEditorFieldTo(state, scrollY);
        }

        Invalidate();
    }

    [Command]
    private void CodeEditorFindChanged()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        state.CurrentMatchIndex = 0;
        RefreshCodeFindMatches(state, revealCurrent: true);
    }

    [Command]
    private void CodeEditorPrevMatch()
    {
        if (ActiveCodeState is { FindMatches.Count: > 0 } state)
        {
            state.CurrentMatchIndex = (state.CurrentMatchIndex - 1 + state.FindMatches.Count) % state.FindMatches.Count;
            RefreshCodeDisplayMatches(state, revealCurrent: true);
        }
    }

    [Command]
    private void CodeEditorNextMatch()
    {
        if (ActiveCodeState is { FindMatches.Count: > 0 } state)
        {
            state.CurrentMatchIndex = (state.CurrentMatchIndex + 1) % state.FindMatches.Count;
            RefreshCodeDisplayMatches(state, revealCurrent: true);
        }
    }

    [Command]
    private void CodeEditorToggleWrap()
    {
        if (ActiveCodeState is { } state)
        {
            state.WordWrap = !state.WordWrap;
            state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
        }
    }

    [Command]
    private void CodeEditorToggleReadOnly()
    {
        if (ActiveCodeState is { } state)
        {
            state.IsReadOnly = !state.IsReadOnly;
            state.Editor.IsReadOnly = state.IsReadOnly;
            state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
            if (state.IsReadOnly)
            {
                CloseCodeLspCompletionForState(state);
                CloseCodeLspCodeActionsForState(state);
            }
        }
    }

    [Command]
    private void CodeEditorToggleMarkdownPreview()
    {
        if (ActiveCodeState is not { IsMarkdownFile: true } state)
        {
            return;
        }

        state.IsMarkdownPreview = !state.IsMarkdownPreview;
        state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
        if (state.IsMarkdownPreview && (state.MarkdownDoc is null || state.MarkdownDocVersion != state.EditVersion))
        {
            var raw = state.Editor.Text.ToString();
            state.MarkdownDoc = MarkdownDocument.Parse(ForgeMath.PreprocessMarkdownForMath(raw));
            state.MarkdownDocVersion = state.EditVersion;
        }
    }

    [Command]
    private void CodeEditorCopyAll()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
        SetClipboard(state.Editor.Text.ToString());
        _statusMessage = "已复制全文：" + state.RelativePath;
    }

    [Command]
    private void CodeEditorCopyRelativePath()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
        SetClipboard(state.RelativePath);
        _statusMessage = "已复制相对路径：" + state.RelativePath;
    }

    [Command]
    private void CodeEditorOpenExternal()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
        var res = ForgeBackendService.OpenInVsCode(state.FullPath);
        _statusMessage = res.Message;
    }

    [Command]
    private void CodeEditorRevealInExplorer()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
        var res = ForgeBackendService.RevealInExplorer(state.FullPath);
        _statusMessage = res.Message;
    }

    [Command]
    private void CodeEditorToggleLineNumbers()
    {
        if (ActiveCodeState is { } state)
        {
            state.ShowLineNumbers = !state.ShowLineNumbers;
            state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
        }
    }

    [Command]
    private void CodeEditorOpenContextMenu()
    {
        if (ActiveCodeState is { } state)
        {
            DismissAllContextMenus();
            state.ContextMenuMode = ForgeCodeEditorMenuMode.Context;
        }
    }

    [Command]
    private void CodeEditorToggleContextMenu()
    {
        if (ActiveCodeState is { } state)
        {
            var reopen = state.ContextMenuMode != ForgeCodeEditorMenuMode.Toolbar;
            DismissAllContextMenus();
            if (reopen)
            {
                state.ContextMenuMode = ForgeCodeEditorMenuMode.Toolbar;
            }
        }
    }

    [Command]
    private void CodeEditorDismissContextMenu()
    {
        if (ActiveCodeState is { } state)
        {
            state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
            state.ContextSubmenu = -1;
        }
    }

    [Command]
    private void CodeEditorOpenContextSubmenu(int submenu)
    {
        if (ActiveCodeState is { } state)
        {
            state.ContextSubmenu = submenu;
        }
    }

    [Command]
    private void CodeEditorHoverContextSubmenu(int submenu)
    {
        if (ActiveCodeState is { } state
            && (uint)submenu < (uint)state.ContextSubmenuPointers.Length
            && state.ContextSubmenuPointers[submenu].Inside
            && state.ContextSubmenu != submenu)
        {
            state.ContextSubmenu = submenu;
        }
    }

    [Command]
    private void CodeEditorDismissContextSubmenu()
    {
        if (ActiveCodeState is { } state)
        {
            state.ContextSubmenu = -1;
        }
    }

    [Command]
    private void CodeEditorUndo()
    {
        if (ActiveCodeState is { } state && !state.IsReadOnly && state.Editor.Undo())
        {
            CloseCodeEditorMenu(state);
            CodeEditorTextChanged();
        }
    }

    [Command]
    private void CodeEditorRedo()
    {
        if (ActiveCodeState is { } state && !state.IsReadOnly && state.Editor.Redo())
        {
            CloseCodeEditorMenu(state);
            CodeEditorTextChanged();
        }
    }

    [Command]
    private void CodeEditorCut()
    {
        if (ActiveCodeState is not { } state || state.IsReadOnly || !state.Editor.HasSelection)
        {
            return;
        }

        SetClipboard(state.Editor.SelectedText());
        state.Editor.DeleteBackward();
        CloseCodeEditorMenu(state);
        CodeEditorTextChanged();
    }

    [Command]
    private void CodeEditorCopy()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        SetClipboard(state.Editor.HasSelection ? state.Editor.SelectedText() : state.Editor.Value);
        CloseCodeEditorMenu(state);
    }

    [Command]
    private void CodeEditorPaste()
    {
        if (ActiveCodeState is not { } state || state.IsReadOnly)
        {
            return;
        }

        var text = ClipboardText();
        CloseCodeEditorMenu(state);
        if (text.Length == 0)
        {
            return;
        }

        state.Editor.Paste(text);
        CodeEditorTextChanged();
    }

    [Command]
    private void CodeEditorSelectAll()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        CloseCodeEditorMenu(state);
        state.Editor.SelectAll();
        CodeEditorTextChanged();
    }

    [Command]
    private void CodeEditorTransformUpper() => TransformCodeSelection(static text => text.ToUpperInvariant());

    [Command]
    private void CodeEditorTransformLower() => TransformCodeSelection(static text => text.ToLowerInvariant());

    [Command]
    private void CodeEditorTransformTitle() =>
        TransformCodeSelection(static text => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(text.ToLower(CultureInfo.CurrentCulture)));

    [Command]
    private void CodeEditorTransformInvertCase() => TransformCodeSelection(static text =>
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = char.IsUpper(chars[i])
                ? char.ToLowerInvariant(chars[i])
                : char.IsLower(chars[i]) ? char.ToUpperInvariant(chars[i]) : chars[i];
        }

        return new string(chars);
    });

    private void TransformCodeSelection(Func<string, string> transform)
    {
        if (ActiveCodeState is not { } state || state.IsReadOnly || !state.Editor.HasSelection)
        {
            return;
        }

        var start = state.Editor.SelectionStart;
        var length = state.Editor.SelectionEnd - start;
        var selected = state.Editor.SelectedText();
        var transformed = transform(selected);
        CloseCodeEditorMenu(state);
        if (string.Equals(selected, transformed, StringComparison.Ordinal))
        {
            return;
        }

        state.Editor.Replace(start, length, transformed, start, start + transformed.Length);
        CodeEditorTextChanged();
    }

    [Command]
    private void CodeEditorLeadingTabsToSpaces() => TransformLeadingIndentation(static (line, size) =>
    {
        var index = 0;
        while (index < line.Length && line[index] == '\t')
        {
            index++;
        }

        return index == 0 ? line : new string(' ', index * size) + line[index..];
    });

    [Command]
    private void CodeEditorLeadingSpacesToTabs() => TransformLeadingIndentation(static (line, size) =>
    {
        var index = 0;
        while (index < line.Length && line[index] == ' ')
        {
            index++;
        }

        if (index == 0)
        {
            return line;
        }

        var tabs = index / size;
        var spaces = index % size;
        return new string('\t', tabs) + new string(' ', spaces) + line[index..];
    });

    private void TransformLeadingIndentation(Func<string, int, string> transform)
    {
        if (ActiveCodeState is not { } state || state.IsReadOnly)
        {
            return;
        }

        var editor = state.Editor;
        var (firstLine, lastLine) = SelectedCodeLineRange(editor);
        var regionStart = editor.BlockStart(firstLine);
        var regionEnd = editor.BlockEnd(lastLine);
        var size = Math.Clamp(editor.IndentationSize, 1, 8);
        var builder = new StringBuilder(regionEnd - regionStart + 16);
        for (var line = firstLine; line <= lastLine; line++)
        {
            var lineStart = editor.BlockStart(line);
            var lineEnd = editor.BlockEnd(line);
            var lineText = editor.Text[lineStart..lineEnd].ToString();
            builder.Append(transform(lineText, size));
            if (line < lastLine)
            {
                builder.Append(editor.Text[lineEnd..editor.BlockStart(line + 1)]);
            }
        }

        var replacement = builder.ToString();
        var original = editor.Text[regionStart..regionEnd];
        CloseCodeEditorMenu(state);
        if (replacement.AsSpan().SequenceEqual(original))
        {
            return;
        }

        editor.Replace(regionStart, regionEnd - regionStart, replacement, regionStart, regionStart + replacement.Length);
        CodeEditorTextChanged();
    }

    [Command]
    private void CodeEditorIndentSelection()
    {
        if (ActiveCodeState is not { } state || state.IsReadOnly)
        {
            return;
        }

        var editor = state.Editor;
        var (firstLine, lastLine) = SelectedCodeLineRange(editor);
        var regionStart = editor.BlockStart(firstLine);
        var regionEnd = editor.BlockEnd(lastLine);
        var unit = editor.TabsToSpaces ? new string(' ', Math.Clamp(editor.IndentationSize, 1, 8)) : "\t";
        var builder = new StringBuilder(regionEnd - regionStart + (unit.Length * (lastLine - firstLine + 1)));
        for (var line = firstLine; line <= lastLine; line++)
        {
            var lineStart = editor.BlockStart(line);
            var lineEnd = editor.BlockEnd(line);
            builder.Append(unit);
            builder.Append(editor.Text[lineStart..lineEnd]);
            if (line < lastLine)
            {
                builder.Append(editor.Text[lineEnd..editor.BlockStart(line + 1)]);
            }
        }

        CloseCodeEditorMenu(state);
        var replacement = builder.ToString();
        editor.Replace(regionStart, regionEnd - regionStart, replacement, regionStart, regionStart + replacement.Length);
        CodeEditorTextChanged();
    }

    [Command]
    private void CodeEditorDeleteLine()
    {
        if (ActiveCodeState is not { } state || state.IsReadOnly)
        {
            return;
        }

        var editor = state.Editor;
        var (firstLine, lastLine) = SelectedCodeLineRange(editor);
        var start = editor.BlockStart(firstLine);
        var end = lastLine + 1 < editor.BlockCount ? editor.BlockStart(lastLine + 1) : editor.BlockEnd(lastLine);
        if (end == editor.Length && start > 0 && lastLine + 1 >= editor.BlockCount)
        {
            start = Math.Max(0, start - 1);
        }

        if (end <= start)
        {
            return;
        }

        CloseCodeEditorMenu(state);
        editor.Replace(start, end - start, ReadOnlySpan<char>.Empty, start, start);
        CodeEditorTextChanged();
    }

    [Command]
    private void CodeEditorFind()
    {
        if (ActiveCodeState is { } state)
        {
            CloseCodeEditorMenu(state);
            state.FindOpen = true;
            state.ReplaceOpen = false;
            if (state.FindEditor.Text.Length > 0)
            {
                state.CurrentMatchIndex = 0;
                RefreshCodeFindMatches(state, revealCurrent: true);
            }

            Invalidate();
            Focus("code_editor_find");
        }
    }

    [Command]
    private void CodeEditorReplace()
    {
        if (ActiveCodeState is { } state && !state.IsReadOnly)
        {
            CloseCodeEditorMenu(state);
            state.FindOpen = true;
            state.ReplaceOpen = true;
            if (state.FindEditor.Text.Length > 0)
            {
                state.CurrentMatchIndex = 0;
                RefreshCodeFindMatches(state, revealCurrent: true);
            }

            Invalidate();
            Focus("code_editor_find");
        }
    }

    [Command]
    private void CodeEditorReplaceChanged()
    {
        if (ActiveCodeState is not null)
        {
            Invalidate();
        }
    }

    [Command]
    private void CodeEditorCloseReplace()
    {
        if (ActiveCodeState is not { } state || (!state.ReplaceOpen && !state.FindOpen))
        {
            return;
        }

        CloseCodeEditorFindPanel(state, focusEditor: true);
    }

    [Command]
    private void CodeEditorEscape()
    {
        if (ActiveCodeState is { } state)
        {
            if (state.ContextMenuMode != ForgeCodeEditorMenuMode.Closed)
            {
                CloseCodeEditorMenu(state);
                Invalidate();
                return;
            }

            if (state.ReplaceOpen || state.FindOpen)
            {
                CloseCodeEditorFindPanel(state, focusEditor: true);
                return;
            }
        }

        CodeLspDismissPopups();
    }

    [Command]
    private void CodeEditorReplaceCurrent()
    {
        if (ActiveCodeState is not { IsReadOnly: false } state)
        {
            return;
        }

        var query = state.FindEditor.Value;
        if (query.Length == 0 || state.FindMatches.Count == 0)
        {
            return;
        }

        var index = Math.Clamp(state.CurrentMatchIndex, 0, state.FindMatches.Count - 1);
        var match = state.FindMatches[index];
        if (match.Start < 0 || match.Length <= 0 || match.Start + match.Length > state.Editor.Length)
        {
            return;
        }

        var newLine = NewLineStyleOf(state.Editor.Value);
        var replacement = NormalizeNewlinesTo(state.ReplaceEditor.Value, newLine);
        var insertedLength = replacement.Length;
        CloseCodeEditorMenu(state);
        if (!state.Editor.ReplacePreservingNewlines(match.Start, match.Length, replacement, match.Start + insertedLength, match.Start + insertedLength))
        {
            return;
        }

        CodeEditorTextChanged();
    }

    [Command]
    private void CodeEditorReplaceAll()
    {
        if (ActiveCodeState is not { IsReadOnly: false } state)
        {
            return;
        }

        var query = state.FindEditor.Value;
        if (query.Length == 0 || state.FindMatches.Count == 0)
        {
            return;
        }

        var replacement = NormalizeNewlinesTo(state.ReplaceEditor.Value, NewLineStyleOf(state.Editor.Value));
        var source = state.Editor.Text;
        var builder = new StringBuilder(source.Length);
        var cursor = 0;
        var firstMatch = -1;
        while (cursor < source.Length)
        {
            var found = source[cursor..].IndexOf(query.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                break;
            }

            var start = cursor + found;
            if (firstMatch < 0)
            {
                firstMatch = start;
            }

            builder.Append(source[cursor..start]);
            builder.Append(replacement);
            cursor = start + query.Length;
        }

        if (firstMatch < 0)
        {
            return;
        }

        builder.Append(source[cursor..]);
        var updated = builder.ToString();
        if (source.SequenceEqual(updated.AsSpan()))
        {
            return;
        }

        CloseCodeEditorMenu(state);
        if (!state.Editor.ReplacePreservingNewlines(0, state.Editor.Length, updated, firstMatch, firstMatch))
        {
            return;
        }

        state.CurrentMatchIndex = 0;
        CodeEditorTextChanged();
    }

    [Command]
    private void CodeEditorResized()
    {
        if (ActiveCodeState is not null)
        {
            Invalidate();
        }
    }

    [Command]
    private void CodeEditorLinkFollowed()
    {
        if (ActiveCodeState is not null)
        {
            Invalidate();
        }
    }

    private static (int FirstLine, int LastLine) SelectedCodeLineRange(ForgeCodeDocument editor)
    {
        if (!editor.HasSelection)
        {
            var line = editor.BlockOf(Math.Clamp(editor.Caret, 0, editor.Length));
            return (line, line);
        }

        var start = Math.Clamp(editor.SelectionStart, 0, editor.Length);
        var end = Math.Clamp(editor.SelectionEnd, 0, editor.Length);
        var first = editor.BlockOf(start);
        var last = editor.BlockOf(end);
        if (last > first && end == editor.BlockStart(last))
        {
            last--;
        }

        return (first, last);
    }

    private static void CloseCodeEditorMenu(CodeTabState state)
    {
        state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
        state.ContextSubmenu = -1;
    }

    private void CloseActiveCodeEditorMenu()
    {
        if (ActiveCodeState is { } state && (state.ContextMenuMode != ForgeCodeEditorMenuMode.Closed || state.ContextSubmenu >= 0))
        {
            CloseCodeEditorMenu(state);
            Invalidate();
        }
    }

    [Command]
    private void CodeEditorSave()
    {
        if (_backend is null)
        {
            return;
        }

        if (ActiveCodeState is not { } state)
        {
            return;
        }

        state.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
        SaveCodeState(state);
    }

    private void SaveCodeState(CodeTabState state)
    {
        if (_backend is null || state.IsReadOnly || !state.IsDirty)
        {
            return;
        }

        if (state.IsSaving)
        {
            state.SavePending = true;
            return;
        }

        var text = state.Editor.Text.ToString();
        var workspaceDir = state.WorkspaceRoot ?? _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var fullPath = state.FullPath;
        var savedVersion = state.EditVersion;
        state.IsSaving = true;
        state.SavePending = false;
        _ = Task.Run(async () =>
        {
            var res = await SaveCodeTextFileAsync(workspaceDir, fullPath, text).ConfigureAwait(false);

            EnqueueUiUpdate(() =>
            {
                state.IsSaving = false;
                if (res.Ok)
                {
                    if (state.EditVersion == savedVersion)
                    {
                        state.IsDirty = false;
                        for (var i = 0; i < _tabs.Count; i++)
                        {
                            if (ReferenceEquals(_tabs[i].CodeState, state))
                            {
                                _tabs[i].IsDirty = false;
                                break;
                            }
                        }

                        if (IsCodeStateOpen(state))
                        {
                            RefreshPreviewTitleForCodeState(state);
                            SyncCodeLspOnSave(state);
                        }
                    }
                }

                if (res.Ok)
                {
                    RefreshLiveGitSnapshot();
                }

                _statusMessage = res.Message;
                if (!res.Ok)
                {
                    ForgeNotificationCenter.Current.Notify(
                        ForgeNotificationLevel.Error,
                        new LocText("notifications.title.saveFailed"),
                        LocText.Literal(res.Message),
                        "save-failed:" + fullPath);
                }

                if (state.SavePending)
                {
                    state.SavePending = false;
                    if (IsCodeStateOpen(state) && !state.IsReadOnly && state.IsDirty)
                    {
                        SaveCodeState(state);
                    }
                }
            });
        });
    }

    private bool IsCodeStateOpen(CodeTabState state)
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (ReferenceEquals(_previewTabs[i].Code, state))
            {
                return true;
            }
        }

        for (var i = 0; i < _tabs.Count; i++)
        {
            if (ReferenceEquals(_tabs[i].CodeState, state))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<(bool Ok, string Message)> SaveCodeTextFileAsync(string workspaceDir, string fullPath, string text)
    {
        try
        {
            return await ForgeBackendService.SaveWorkspaceFileAsync(workspaceDir, fullPath, text).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (false, "保存失败：" + exception.Message);
        }
    }

    private void RenderRightChangedFileTree(Ui<Command> ui, ForgePalette p)
    {
        RebuildChangedTreeIfDirty();
        if (_changedTreeNodes.Count == 0)
        {
            ui.Text("当前工作区没有未提交的变更文件。")
                .FontSize(ForgeMetrics.FontSizeSm)
                .TextColor(p.TextMuted)
                .Pad(8f);
            return;
        }

        for (var i = 0; i < _changedTreeNodes.Count; i++)
        {
            var node = _changedTreeNodes[i];
            var isCollapsed = node.IsDirectory && _collapsedChangedDirs.Contains(node.Key);
            var isSelected = !node.IsDirectory && node.FileIndex == _selectedChangedFileIndex;
            ui.RenderForgeChangedTreeRow(
                node.Key,
                node,
                isCollapsed,
                isSelected,
                onClick: ClickChangedTreeNodeCommand(i),
                onContextMenu: node.IsDirectory ? null : OpenPanelContextMenuCommand((int)PanelContextTarget.ChangedTreeNode, i));
        }
    }

    [Command]
    private void ToggleFoldChangedTree()
    {
        RebuildChangedTreeIfDirty();
        var anyDir = false;
        var allCollapsed = true;
        for (var i = 0; i < _changedTreeNodes.Count; i++)
        {
            if (_changedTreeNodes[i].IsDirectory)
            {
                anyDir = true;
                if (!_collapsedChangedDirs.Contains(_changedTreeNodes[i].Key))
                {
                    allCollapsed = false;
                }
            }
        }

        if (!anyDir)
        {
            return;
        }

        if (allCollapsed)
        {
            _collapsedChangedDirs.Clear();
        }
        else
        {
            for (var i = 0; i < _changedTreeNodes.Count; i++)
            {
                if (_changedTreeNodes[i].IsDirectory)
                {
                    _collapsedChangedDirs.Add(_changedTreeNodes[i].Key);
                }
            }
        }

        _changedTreeDirty = true;
    }

    [Command]
    private void StageAllChangedFiles()
    {
        if (_backend is null)
        {
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        _ = Task.Run(async () =>
        {
            var res = await _backend.StageAllAsync(workspaceDir).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _statusMessage = res.Message;
                if (res.Ok)
                {
                    RefreshLiveGitSnapshot();
                }
            });
        });
    }

    internal int ProjectGroupCountForTest => _liveProjects.Count;
    internal int FileTreeRowCountForTest
    {
        get
        {
            RebuildFileTreeIfDirty();
            return _flattenedFileTree.Count;
        }
    }

    internal int ChangedTreeRowCountForTest
    {
        get
        {
            RebuildChangedTreeIfDirty();
            return _changedTreeNodes.Count;
        }
    }

    internal int ReviewCommentCountForTest => _reviewDraftCount;
}
