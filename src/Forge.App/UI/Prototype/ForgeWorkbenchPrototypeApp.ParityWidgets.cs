using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using Forge.App.Terminal;
using Forge.App.Terminal.Vt;
using System.Text.RegularExpressions;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.Speech;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Providers;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    // ═══════════════════════════════════════════════════════════════════════
    // 1. Speech Input (1:1 Forge.App SpeechInputController + Alt+M / Alt+N)
    // ═══════════════════════════════════════════════════════════════════════

    private ForgeSpeechController? _speechController;
    private HttpClient? _fallbackSpeechHttp;
    private ForgeSpeechState _speechState = ForgeSpeechState.Idle;
    private string? _speechError;
    private string _speechErrorTooltip = string.Empty;

    private readonly List<SpeechTextInputTarget> _speechTextInputs = [];

    private readonly record struct SpeechTextInputTarget(
        ElementId Id,
        object Content,
        bool Editable,
        Command? OnChange);

    void IRenderedTextInputObserver<Command>.TextEditorRendered(ElementId id, TextEditor editor, bool editable, Command? onChange) =>
        _speechTextInputs.Add(new SpeechTextInputTarget(id, editor, editable, onChange));

    void IRenderedTextInputObserver<Command>.TextDocumentRendered(ElementId id, DocumentState document, bool editable, Command? onChange) =>
        _speechTextInputs.Add(new SpeechTextInputTarget(id, document, editable, onChange));

    private void InitializeParityWidgets()
    {
        var httpClient = _backend?.SpeechHttpClient ?? (_fallbackSpeechHttp = ProviderHttpClient.Create());
        _speechController = new ForgeSpeechController(ResolveSpeechConfig, httpClient, EnqueueUiUpdate);
        _speechController.StateChanged += OnSpeechControllerStateChanged;
        _speechController.TranscriptionCompleted += OnSpeechTranscriptionCompleted;
    }

    private void RegisterWorkbenchShortcuts()
    {
        RegisterWorkbenchShortcut("window.toggleSpeech", ToggleVoiceCommand);
        RegisterWorkbenchShortcut("window.cancelSpeech", CancelVoiceCommand);
        RegisterWorkbenchShortcut("window.openFilePalette", OpenPaletteFilesCommand);
        RegisterWorkbenchShortcut("window.openCommandPalette", OpenPaletteCommandsCommand);
        RegisterWorkbenchShortcut("window.openSearchPalette", OpenPaletteContentCommand);
        RegisterWorkbenchShortcut("window.toggleCommandPalette", ToggleCommandPaletteCommand);
        RegisterWorkbenchShortcut("window.newTerminal", OpenNewTerminalTabCommand);

        // The left/right drawers close on Escape like the workbench preview key handler.
        Shortcut(Keys.Escape, KeyModifiers.None, DismissLeftDrawerIfOpenCommand);
        Shortcut(Keys.Escape, KeyModifiers.None, DismissRightDrawerIfOpenCommand);
        RegisterWorkbenchShortcut("view.nextUnviewedChange", ChangesDocNextUnviewedCommand);
    }

    private ForgeSpeechConfigResult ResolveSpeechConfig()
    {
        if (_backend is not null)
        {
            return _backend.LoadSpeechConfig();
        }

        var paths = ForgeAppPaths.Create();
        return ForgeProviderConfigReader.LoadSpeechConfig(paths.SettingsPath, paths.UserDataDirectory);
    }

    private void OnSpeechControllerStateChanged()
    {
        if (_speechController is null)
        {
            return;
        }

        _speechState = _speechController.State;
        _speechError = _speechController.ErrorMessage;
        _speechErrorTooltip = $"语音输入失败：{_speechError ?? "未知错误"}（{SpeechToggleKey()} 开始语音输入，{SpeechToggleKey()} 停止语音输入，{SpeechCancelKey()} 取消语音输入）";
        _isVoiceActive = _speechState is ForgeSpeechState.Recording or ForgeSpeechState.Transcribing;

        _statusMessage = _speechState switch
        {
            ForgeSpeechState.Recording => $"正在录音… 按 {SpeechToggleKey()} 停止并转写，按 {SpeechCancelKey()} 取消",
            ForgeSpeechState.Transcribing => $"正在转写语音… 按 {SpeechCancelKey()} 可取消",
            ForgeSpeechState.Error => "语音输入失败：" + (_speechError ?? "未知错误"),
            _ => _statusMessage,
        };
    }

    /// <summary>The chord the speech toggle is bound to right now — the keymap is the only place that knows it.</summary>
    private string SpeechToggleKey() => _keymap.Format("window.toggleSpeech");

    private string SpeechCancelKey() => _keymap.Format("window.cancelSpeech");

    private void OnSpeechTranscriptionCompleted(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (!TryInsertSpeechTextAtPointer(text))
        {
            if (_isCommandPaletteOpen)
            {
                InsertSpeechText(_commandPaletteEditor, text);
            }
            else if (GetActiveTerminalTabState() is { IsSearchVisible: true } termState)
            {
                InsertSpeechText(termState.SearchEditor, text);
            }
            else
            {
                InsertSpeechText(_composerEditor, text);
                ComposerTextChanged();
            }
        }

        _statusMessage = "语音转写已插入输入框";
    }

    /// <summary>
    /// Inserts into the editable input under the pointer at its caret (replacing any selection and running its change
    /// command), so speech lands in whichever input the user is pointing at before falling back to the active input.
    /// </summary>
    private bool TryInsertSpeechTextAtPointer(string text)
    {
        for (var i = _speechTextInputs.Count - 1; i >= 0; i--)
        {
            var target = _speechTextInputs[i];
            if (!target.Editable || !PointerIsIn(target.Id))
            {
                continue;
            }

            InsertSpeechText(target.Content, text);
            if (target.OnChange is { } onChange)
            {
                Post(onChange);
            }

            return true;
        }

        return false;
    }

    private static void InsertSpeechText(TextEditor editor, string spoken) => editor.Insert(spoken);

    private static void InsertSpeechText(DocumentState document, string spoken) => document.Insert(spoken);

    private static void InsertSpeechText(object content, string spoken)
    {
        switch (content)
        {
            case TextEditor editor:
                InsertSpeechText(editor, spoken);
                break;
            case DocumentState document:
                InsertSpeechText(document, spoken);
                break;
        }
    }

    private string GetSpeechButtonTooltip() => _speechState switch
    {
        ForgeSpeechState.Recording => $"录音中… {SpeechToggleKey()} 停止语音输入，{SpeechCancelKey()} 取消语音输入",
        ForgeSpeechState.Transcribing => $"正在转写…（{SpeechCancelKey()} 取消语音输入）",
        ForgeSpeechState.Error => _speechErrorTooltip,
        _ => $"{SpeechToggleKey()} 开始语音输入，{SpeechToggleKey()} 停止语音输入，{SpeechCancelKey()} 取消语音输入",
    };

    [Command]
    private void CancelVoice()
    {
        if (_speechController is null)
        {
            return;
        }

        if (_speechState != ForgeSpeechState.Idle)
        {
            _speechController.Cancel();
            _statusMessage = "已取消语音输入";
        }
    }

    private void DisposeParityWidgets()
    {
        CancelPaletteAsyncWork();

        if (_speechController is not null)
        {
            _speechController.StateChanged -= OnSpeechControllerStateChanged;
            _speechController.TranscriptionCompleted -= OnSpeechTranscriptionCompleted;
            _speechController.Dispose();
            _speechController = null;
        }

        _fallbackSpeechHttp?.Dispose();
        _fallbackSpeechHttp = null;

        if (_backend is not null && _terminalTabs.Count > 0)
        {
            var backend = _backend;
            var ids = new List<string>(_terminalTabs.Count);
            foreach (var state in _terminalTabs.Values)
            {
                if (!string.IsNullOrEmpty(state.HostTerminalId))
                {
                    ids.Add(state.HostTerminalId);
                }
            }

            if (ids.Count > 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var tasks = new Task[ids.Count];
                        for (var i = 0; i < ids.Count; i++)
                        {
                            tasks[i] = backend.StopTerminalTabAsync(ids[i]);
                        }

                        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                });
            }
        }

        _terminalTabs.Clear();
    }

    private void RenderTitleBarSpeechButton(Ui<Command> ui, ForgePalette p)
    {
        var isRecording = _speechState == ForgeSpeechState.Recording;
        var isTranscribing = _speechState == ForgeSpeechState.Transcribing;
        var isError = _speechState == ForgeSpeechState.Error;

        var iconColor = isRecording
            ? p.BrandAction
            : isError
                ? p.StatusError
                : isTranscribing
                    ? p.TextSecondary
                    : p.TextPrimary;

        using (ui.Row(id: "titlebar_voice_btn", role: Role.Button, label: Loc.Instance["speech.title"])
            .Size(ForgeMetrics.IconButtonBoxLarge)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(ColorF.Transparent)
            .HoverFill(p.IconButtonHover)
            .PressedFill(p.IconButtonPressed)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter()
            .Justify(Justify.Center)
            .OnClick(ToggleVoiceCommand)
            .Tooltip(GetSpeechButtonTooltip()))
        {
            ui.Icon(ForgeIcons.Mic)
                .Size(ForgeMetrics.IconButtonGlyphLarge)
                .TextColor(iconColor)
                .Decorative();
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // 2. Command Palette / Search Overlay
    // ═══════════════════════════════════════════════════════════════════════

    private enum PaletteSourceKind
    {
        Files = 0,
        Content = 1,
        Sessions = 2,
        Commands = 3,
    }

    private enum PaletteResizeEdge
    {
        Left,
        Right,
        Top,
        Bottom,
    }

    private sealed record PaletteSourceTab(PaletteSourceKind Kind, string Label, string Gesture);

    private sealed record PaletteResultRow(
        PaletteSourceKind Source,
        string Title,
        string Detail,
        string Badge,
        string? FullPath = null,
        string? RelativePath = null,
        int LineNumber = 0,
        int SessionIndex = -1,
        int RegularChatIndex = -1,
        string? CommandId = null,
        string? PreviewOverride = null,
        SessionInfo? Session = null);

    private sealed record PaletteCommandDef(string Id, string Title, string Category, string Gesture);

    private static readonly PaletteSourceTab[] PaletteSourcesList =
    [
        new(PaletteSourceKind.Files, Loc.Instance["files.name"], "Ctrl+P"),
        new(PaletteSourceKind.Content, Loc.Instance["palette.source.content"], "Ctrl+Shift+F"),
        new(PaletteSourceKind.Sessions, Loc.Instance["agentSession.mention.badge"], string.Empty),
        new(PaletteSourceKind.Commands, Loc.Instance["extensions.tool.mcpCommand"], "Ctrl+Shift+P"),
    ];

    private static readonly PaletteCommandDef[] PaletteBuiltInCommands =
    [
        new("palette.files", "转到文件", "导航", "Ctrl+P"),
        new("palette.content", "在工作区中搜索", "导航", "Ctrl+Shift+F"),
        new("palette.sessions", "切换会话", "导航", string.Empty),
        new("palette.commands", Loc.Instance["keymap.action.window.openCommandPalette"], "导航", "Ctrl+Shift+P"),
        new("view.changes", "查看变更", Loc.Instance["keymap.scope.view"], string.Empty),
        new("view.terminal", Loc.Instance["keymap.action.window.newTerminal"], Loc.Instance["keymap.scope.view"], "Ctrl+`"),
        new("view.projects", "切换项目侧栏", Loc.Instance["keymap.scope.view"], string.Empty),
        new("view.files", "切换文件树", Loc.Instance["keymap.scope.view"], string.Empty),
        new("view.preview", "切换预览", Loc.Instance["keymap.scope.view"], string.Empty),
        new("view.todo", "切换到待办", Loc.Instance["keymap.scope.view"], string.Empty),
        new("view.reviews", "切换到评审", Loc.Instance["keymap.scope.view"], string.Empty),
        new("view.specs", "切换到规格", Loc.Instance["keymap.scope.view"], string.Empty),
        new("project.add", Loc.Instance["home.addProject.title"], Loc.Instance["automations.settings.editor.project"], string.Empty),
        new("project.revealGeneral", "显示常规对话", Loc.Instance["automations.settings.editor.project"], string.Empty),
        new("settings.open", Loc.Instance["palette.command.openSettings"], Loc.Instance["settings.title"], string.Empty),
        new("settings.reload", Loc.Instance["settings.reload"], Loc.Instance["settings.title"], string.Empty),
        new("git.fetch", "Git Fetch", Loc.Instance["git.settings.section"], string.Empty),
        new("git.pull", "Git Pull", Loc.Instance["git.settings.section"], string.Empty),
        new("git.push", "Git Push", Loc.Instance["git.settings.section"], string.Empty),
    ];

    private static readonly HashSet<string> PaletteExcludedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", "TestResults", ".nuget", "packages",
    };

    private static readonly HashSet<string> PaletteBinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".pdb", ".png", ".jpg", ".jpeg", ".gif", ".ico", ".webp", ".bmp",
        ".pdf", ".zip", ".7z", ".gz", ".tar", ".woff", ".woff2", ".ttf", ".otf", ".eot",
        ".mp3", ".mp4", ".wav", ".db", ".sqlite", ".bin", ".so", ".dylib",
    };

    private const int MinPaletteResultLimit = 10;
    private const int DefaultPaletteResultLimit = 50;
    private const int MaxPaletteResultLimit = 500;
    private const int MaxPaletteSessionSearchLimit = 20;

    private static readonly string[] PaletteSourceIds =
        Enumerable.Range(0, PaletteSourcesList.Length).Select(static i => "palette_src_" + i.ToString(CultureInfo.InvariantCulture)).ToArray();

    private static readonly string[] PaletteRowIds =
        Enumerable.Range(0, MaxPaletteResultLimit).Select(static i => "palette_row_" + i.ToString(CultureInfo.InvariantCulture)).ToArray();

    private int _paletteResultLimit = DefaultPaletteResultLimit;
    private const float PaletteDialogDefaultWidth = 920f;
    private const float PaletteDialogDefaultHeight = 584f;
    private const float PaletteDialogMinWidth = 560f;
    private const float PaletteDialogMinHeight = 360f;
    private const float PaletteDialogWindowMargin = 8f;
    private const float PaletteResizeHitSize = 6f;
    private float _paletteDialogWidth = PaletteDialogDefaultWidth;
    private float _paletteDialogHeight = PaletteDialogDefaultHeight;
    private float _palettePreviewRatio = 0.5f;
    private float _dragStartPalettePreviewWidth;
    private float _paletteWindowWidth = 1440f;
    private float _paletteWindowHeight = 900f;
    private Vector2 _paletteDialogOffset;
    private Vector2 _paletteResizeStartOffset;
    private float _paletteResizeStartWidth;
    private float _paletteResizeStartHeight;
    private PointerDrag? _paletteDialogDrag;
    private readonly PointerDrag _splitterPalettePreviewDrag = new();
    private readonly PointerDrag _paletteResizeLeftDrag = new();
    private readonly PointerDrag _paletteResizeRightDrag = new();
    private readonly PointerDrag _paletteResizeTopDrag = new();
    private readonly PointerDrag _paletteResizeBottomDrag = new();

    private PaletteSourceKind _paletteManualSource = PaletteSourceKind.Files;
    private PaletteSourceKind _paletteSource = PaletteSourceKind.Files;
    private string _paletteLastRawQuery = "\0";
    private string _paletteLastEffectiveQuery = string.Empty;
    private PaletteSourceKind _paletteLastEvaluatedSource = (PaletteSourceKind)(-1);
    private readonly List<PaletteResultRow> _paletteResults = [];
    private int _paletteSelectedIndex = -1;
    private string _palettePreviewTitle = string.Empty;
    private string _palettePreviewText = string.Empty;
    private ForgeCodeLanguage _palettePreviewLanguage = ForgeCodeLanguage.PlainText;
    private ImageSource? _palettePreviewImage;
    private ShapedGlyph[] _palettePreviewGlyphs = new ShapedGlyph[256];
    private string _palettePreviewMeasuredText = string.Empty;
    private float _palettePreviewMeasuredFontSize = -1f;
    private int _palettePreviewMeasuredFontVersion = -1;
    private float _palettePreviewMeasuredWidth;
    private string _paletteStatusText = string.Empty;
    private string? _paletteCachedWorkspaceRoot;
    private DateTime _paletteCacheTimestampUtc;
    private List<string> _paletteCachedFiles = [];
    private CancellationTokenSource? _paletteSearchCts;
    private int _paletteSearchVersion;
    private CancellationTokenSource? _palettePreviewCts;
    private int _palettePreviewVersion;

    private void CancelPaletteAsyncWork()
    {
        _paletteSearchVersion++;
        _palettePreviewVersion++;
        _palettePreviewImage?.Dispose();
        _palettePreviewImage = null;

        // Only cancel here; each background Task's finally block owns Dispose().
        var searchCts = Interlocked.Exchange(ref _paletteSearchCts, null);
        if (searchCts is not null)
        {
            try { searchCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        var previewCts = Interlocked.Exchange(ref _palettePreviewCts, null);
        if (previewCts is not null)
        {
            try { previewCts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    [Command]
    private void OpenPaletteFiles() => OpenPaletteWithSource(PaletteSourceKind.Files);

    [Command]
    private void OpenPaletteCommands() => OpenPaletteWithSource(PaletteSourceKind.Commands);

    [Command]
    private void OpenPaletteContent() => OpenPaletteWithSource(PaletteSourceKind.Content);

    [Command]
    private void SelectPaletteSource(int sourceIndex)
    {
        if (sourceIndex < 0 || sourceIndex >= PaletteSourcesList.Length)
        {
            return;
        }

        var next = PaletteSourcesList[sourceIndex].Kind;
        var raw = _commandPaletteEditor.Text.ToString();
        var (prefixSource, stripped) = ParsePalettePrefix(raw);
        if (prefixSource.HasValue)
        {
            _commandPaletteEditor.SetText(stripped);
        }

        _paletteManualSource = next;
        _paletteSource = next;
        _paletteLastEvaluatedSource = (PaletteSourceKind)(-1);
        RefreshPaletteResultsIfNeeded(force: true);
    }

    [Command]
    private void SelectPaletteResult(int index)
    {
        if (index < 0 || index >= _paletteResults.Count)
        {
            return;
        }

        if (_paletteSelectedIndex == index)
        {
            ActivatePaletteResult(index);
            return;
        }

        _paletteSelectedIndex = index;
        UpdatePalettePreview();
    }

    [Command]
    private void PaletteMoveSelection(int delta)
    {
        if (!_isCommandPaletteOpen || _paletteResults.Count == 0)
        {
            return;
        }

        var next = _paletteSelectedIndex < 0
            ? (delta > 0 ? 0 : _paletteResults.Count - 1)
            : (_paletteSelectedIndex + delta + _paletteResults.Count) % _paletteResults.Count;
        _paletteSelectedIndex = next;
        UpdatePalettePreview();
    }

    [Command]
    private void PaletteActivateSelected()
    {
        if (!_isCommandPaletteOpen || _paletteResults.Count == 0)
        {
            return;
        }

        var idx = _paletteSelectedIndex >= 0 && _paletteSelectedIndex < _paletteResults.Count ? _paletteSelectedIndex : 0;
        ActivatePaletteResult(idx);
    }

    private void OpenPaletteWithSource(PaletteSourceKind source)
    {
        _paletteManualSource = source;
        _paletteSource = source;
        _isCommandPaletteOpen = true;
        _commandPaletteEditor.SetText(string.Empty);
        var root = GetActiveWorkspaceRootForPalette();
        if (!string.Equals(_paletteCachedWorkspaceRoot, root, StringComparison.OrdinalIgnoreCase) ||
            (DateTime.UtcNow - _paletteCacheTimestampUtc) > TimeSpan.FromSeconds(30))
        {
            _paletteCachedWorkspaceRoot = null;
            _paletteCachedFiles = [];
        }
        _paletteLastRawQuery = "\0";
        _paletteLastEffectiveQuery = string.Empty;
        _paletteLastEvaluatedSource = (PaletteSourceKind)(-1);
        RefreshPaletteResultsIfNeeded(force: true);
        Focus(CommandPaletteInputId);
    }

    [Command]
    private void DragPalettePreviewSplitter()
    {
        if (_splitterPalettePreviewDrag.Phase == DragPhase.Down)
        {
            _dragStartPalettePreviewWidth = PalettePreviewWidthFor(PaletteSplitWidth());
            return;
        }

        if (_splitterPalettePreviewDrag.Phase != DragPhase.Move)
        {
            return;
        }

        var splitWidth = PaletteSplitWidth();
        if (splitWidth <= 0f)
        {
            return;
        }

        var deltaX = _splitterPalettePreviewDrag.WindowPoint.X - _splitterPalettePreviewDrag.StartWindowPoint.X;
        var max = MathF.Max(PreviewMinWidth, splitWidth - PreviewMinWidth);
        var width = Math.Clamp(_dragStartPalettePreviewWidth - deltaX, PreviewMinWidth, max);
        _palettePreviewRatio = width / splitWidth;
    }

    [Command]
    private void DragPaletteLeftEdge() => DragPaletteEdge(PaletteResizeEdge.Left, _paletteResizeLeftDrag);

    [Command]
    private void DragPaletteRightEdge() => DragPaletteEdge(PaletteResizeEdge.Right, _paletteResizeRightDrag);

    [Command]
    private void DragPaletteTopEdge() => DragPaletteEdge(PaletteResizeEdge.Top, _paletteResizeTopDrag);

    [Command]
    private void DragPaletteBottomEdge() => DragPaletteEdge(PaletteResizeEdge.Bottom, _paletteResizeBottomDrag);

    private void DragPaletteEdge(PaletteResizeEdge edge, PointerDrag drag)
    {
        if (drag.Phase == DragPhase.Down)
        {
            _paletteResizeStartWidth = _paletteDialogWidth;
            _paletteResizeStartHeight = _paletteDialogHeight;
            _paletteResizeStartOffset = _paletteDialogOffset;
            return;
        }

        if (drag.Phase != DragPhase.Move)
        {
            return;
        }

        var deltaX = drag.WindowPoint.X - drag.StartWindowPoint.X;
        var deltaY = drag.WindowPoint.Y - drag.StartWindowPoint.Y;
        var width = _paletteResizeStartWidth;
        var height = _paletteResizeStartHeight;
        var offset = _paletteResizeStartOffset;
        if (edge == PaletteResizeEdge.Left)
        {
            width = ClampPaletteDialogWidth(_paletteResizeStartWidth - deltaX);
            offset.X -= (width - _paletteResizeStartWidth) * 0.5f;
        }
        else if (edge == PaletteResizeEdge.Right)
        {
            width = ClampPaletteDialogWidth(_paletteResizeStartWidth + deltaX);
            offset.X += (width - _paletteResizeStartWidth) * 0.5f;
        }
        else if (edge == PaletteResizeEdge.Top)
        {
            height = ClampPaletteDialogHeight(_paletteResizeStartHeight - deltaY);
            offset.Y -= (height - _paletteResizeStartHeight) * 0.5f;
        }
        else
        {
            height = ClampPaletteDialogHeight(_paletteResizeStartHeight + deltaY);
            offset.Y += (height - _paletteResizeStartHeight) * 0.5f;
        }

        offset = ClampPaletteDialogOffset(offset, width, height, _paletteWindowWidth, _paletteWindowHeight);
        _paletteDialogWidth = width;
        _paletteDialogHeight = height;
        _paletteDialogOffset = offset;
        if (_paletteDialogDrag is { } dialogDrag)
        {
            ForgeOverlays.SetOverlayDragOffset(dialogDrag, offset);
        }
    }

    private float PaletteSplitWidth() => MathF.Max(0f, _paletteDialogWidth - 3f);

    private float PalettePreviewWidthFor(float splitWidth)
    {
        if (splitWidth <= 0f)
        {
            return 0f;
        }

        var min = MathF.Min(PreviewMinWidth, splitWidth * 0.5f);
        var max = MathF.Max(min, splitWidth - PreviewMinWidth);
        return Math.Clamp(splitWidth * _palettePreviewRatio, min, max);
    }

    private float ClampPaletteDialogWidth(float width) =>
        Math.Clamp(
            width,
            PaletteDialogMinWidth,
            MathF.Max(PaletteDialogMinWidth, _paletteWindowWidth - (PaletteDialogWindowMargin * 2f)));

    private float ClampPaletteDialogHeight(float height) =>
        Math.Clamp(
            height,
            PaletteDialogMinHeight,
            MathF.Max(PaletteDialogMinHeight, _paletteWindowHeight - (PaletteDialogWindowMargin * 2f)));

    private static Vector2 ClampPaletteDialogOffset(
        Vector2 offset,
        float width,
        float height,
        float windowWidth,
        float windowHeight)
    {
        var maxX = MathF.Max(0f, ((windowWidth - width) * 0.5f) - PaletteDialogWindowMargin);
        var maxY = MathF.Max(0f, ((windowHeight - height) * 0.5f) - PaletteDialogWindowMargin);
        return new Vector2(
            Math.Clamp(offset.X, -maxX, maxX),
            Math.Clamp(offset.Y, -maxY, maxY));
    }

    private string GetActiveWorkspaceRootForPalette()
    {
        var liveDir = _activeLiveSession?.WorkspacePath;
        if (!string.IsNullOrWhiteSpace(liveDir) && Directory.Exists(liveDir))
        {
            return liveDir;
        }

        if (_backend is not null && Directory.Exists(_backend.Paths.WorkspaceDirectory))
        {
            return _backend.Paths.WorkspaceDirectory;
        }

        return Directory.GetCurrentDirectory();
    }

    private static (PaletteSourceKind? Source, string Text) ParsePalettePrefix(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return (null, string.Empty);
        }

        PaletteSourceKind? source = raw[0] switch
        {
            '>' => PaletteSourceKind.Commands,
            '#' => PaletteSourceKind.Content,
            ':' => PaletteSourceKind.Sessions,
            _ => null,
        };

        return source.HasValue ? (source, raw[1..]) : (null, raw);
    }

    private static int ScorePaletteText(string? text, string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return 0;
        }

        if (string.IsNullOrEmpty(text))
        {
            return -1;
        }

        if (text.Equals(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (text.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        for (var i = 1; i + query.Length <= text.Length; i++)
        {
            var prev = text[i - 1];
            if (prev is '/' or '\\' or '.' or ':' or '-' or ' ' or '_' or '(' &&
                text.AsSpan(i).StartsWith(query, StringComparison.OrdinalIgnoreCase))
            {
                return 2;
            }
        }

        if (text.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        var qi = 0;
        for (var ti = 0; ti < text.Length && qi < query.Length; ti++)
        {
            if (char.ToUpperInvariant(text[ti]) == char.ToUpperInvariant(query[qi]))
            {
                qi++;
            }
        }

        return qi == query.Length ? 4 : -1;
    }

    private static int ScorePalettePair(string? primary, string? secondary, string query)
    {
        var first = ScorePaletteText(primary, query);
        var second = ScorePaletteText(secondary, query);
        if (second < 0)
        {
            return first;
        }

        return first < 0 ? second + 1 : Math.Min(first, second + 1);
    }

    private void RefreshPaletteResultsIfNeeded(bool force = false)
    {
        var raw = _commandPaletteEditor.Text.ToString();
        var (prefixSource, queryText) = ParsePalettePrefix(raw);
        var effectiveSource = prefixSource ?? _paletteManualSource;
        if (effectiveSource != _paletteSource)
        {
            _paletteSource = effectiveSource;
        }

        if (!force &&
            string.Equals(raw, _paletteLastRawQuery, StringComparison.Ordinal) &&
            _paletteSource == _paletteLastEvaluatedSource)
        {
            return;
        }

        _paletteLastRawQuery = raw;
        _paletteLastEvaluatedSource = _paletteSource;
        var q = queryText.Trim();
        _paletteLastEffectiveQuery = q;

        var prevCts = Interlocked.Exchange(ref _paletteSearchCts, null);
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        var version = ++_paletteSearchVersion;

        if (_paletteSource is PaletteSourceKind.Files or PaletteSourceKind.Content)
        {
            if (_paletteSource == PaletteSourceKind.Content && string.IsNullOrEmpty(q))
            {
                _paletteResults.Clear();
                _paletteSelectedIndex = -1;
                _paletteStatusText = "0 项结果";
                UpdatePalettePreview();
                return;
            }

            var root = GetActiveWorkspaceRootForPalette();
            var cachedFiles = string.Equals(_paletteCachedWorkspaceRoot, root, StringComparison.OrdinalIgnoreCase) && _paletteCachedFiles.Count > 0
                ? _paletteCachedFiles
                : null;
            var sourceSnapshot = _paletteSource;
            var limit = _paletteResultLimit;
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            _paletteSearchCts = cts;
            _paletteStatusText = "正在搜索…";

            _ = Task.Run(() =>
            {
                try
                {
                    var files = cachedFiles ?? EnumerateWorkspaceFiles(root, token);
                    token.ThrowIfCancellationRequested();
                    var rows = sourceSnapshot == PaletteSourceKind.Files
                        ? BuildPaletteFileRows(root, files, q, limit, token)
                        : BuildPaletteContentRows(root, files, q, limit, token);
                    token.ThrowIfCancellationRequested();

                    EnqueueUiUpdate(() =>
                    {
                        if (!_isCommandPaletteOpen || version != _paletteSearchVersion)
                        {
                            return;
                        }

                        if (cachedFiles is null)
                        {
                            _paletteCachedWorkspaceRoot = root;
                            _paletteCachedFiles = files;
                            _paletteCacheTimestampUtc = DateTime.UtcNow;
                        }

                        _paletteResults.Clear();
                        _paletteResults.AddRange(rows);
                        _paletteSelectedIndex = _paletteResults.Count > 0 ? 0 : -1;
                        _paletteStatusText = PaletteResultStatus(_paletteResults.Count, limit);
                        UpdatePalettePreview();
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch
                {
                }
                finally
                {
                    Interlocked.CompareExchange(ref _paletteSearchCts, null, cts);
                    cts.Dispose();
                }
            });
            return;
        }

        if (_paletteSource == PaletteSourceKind.Sessions && !string.IsNullOrEmpty(q) && _backend is not null)
        {
            var limit = Math.Min(_paletteResultLimit, MaxPaletteSessionSearchLimit);
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            _paletteSearchCts = cts;
            _paletteStatusText = Loc.Instance["palette.status.searching"];
            var backend = _backend;
            _ = Task.Run(async () =>
            {
                SessionSearchResult? result = null;
                string? error = null;
                try
                {
                    result = await backend.SearchSessionsAsync(
                        new SessionSearchQuery(q, Subagents: false, Limit: limit),
                        token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    error = ex.Message;
                }
                finally
                {
                    Interlocked.CompareExchange(ref _paletteSearchCts, null, cts);
                    cts.Dispose();
                }

                EnqueueUiUpdate(() =>
                {
                    if (!_isCommandPaletteOpen || version != _paletteSearchVersion)
                    {
                        return;
                    }

                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    PopulatePaletteSessionSearchResults(result, limit, seen);
                    if (_paletteResults.Count < limit)
                    {
                        PopulatePaletteSessions(q, seen, limit);
                    }

                    _paletteSelectedIndex = _paletteResults.Count > 0 ? 0 : -1;
                    _paletteStatusText = error is null
                        ? PaletteResultStatus(_paletteResults.Count, limit)
                        : Loc.Instance.Format("palette.notice.searchFailed", error);
                    UpdatePalettePreview();
                });
            });
            return;
        }

        _paletteResults.Clear();
        switch (_paletteSource)
        {
            case PaletteSourceKind.Sessions:
                PopulatePaletteSessions(q);
                break;
            case PaletteSourceKind.Commands:
                PopulatePaletteCommands(q);
                break;
        }

        _paletteSelectedIndex = _paletteResults.Count > 0 ? 0 : -1;
        _paletteStatusText = PaletteResultStatus(_paletteResults.Count, _paletteResultLimit);
        UpdatePalettePreview();
    }

    private static string PaletteResultStatus(int count, int limit) => count == 0
        ? "0 项结果"
        : count >= limit
            ? string.Format(CultureInfo.InvariantCulture, Loc.Instance["palette.status.truncated"], limit)
            : $"共 {count} 项结果";

    private static List<string> EnumerateWorkspaceFiles(string root, CancellationToken ct)
    {
        var list = new List<string>(256);
        try
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0 && list.Count < 8000)
            {
                ct.ThrowIfCancellationRequested();
                var current = stack.Pop();
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(current); } catch { continue; }
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    list.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
                    if (list.Count >= 8000) break;
                }

                IEnumerable<string> dirs;
                try { dirs = Directory.EnumerateDirectories(current); } catch { continue; }
                foreach (var dir in dirs)
                {
                    var name = Path.GetFileName(dir);
                    if (!string.IsNullOrEmpty(name) && !PaletteExcludedDirs.Contains(name))
                    {
                        stack.Push(dir);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        return list;
    }

    private static List<PaletteResultRow> BuildPaletteFileRows(string root, IReadOnlyList<string> files, string query, int limit, CancellationToken ct)
    {
        var scored = new List<(string Rel, int Rank)>(Math.Min(files.Count, 256));
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rel = files[i];
            var slash = rel.LastIndexOf('/');
            var name = slash < 0 ? rel : rel[(slash + 1)..];
            var dir = slash < 0 ? string.Empty : rel[..slash];
            var rank = ScorePalettePair(name, dir, query);
            if (rank >= 0)
            {
                scored.Add((rel, rank));
            }
        }

        scored.Sort(static (a, b) =>
        {
            var cmp = a.Rank.CompareTo(b.Rank);
            return cmp != 0 ? cmp : string.Compare(a.Rel, b.Rel, StringComparison.OrdinalIgnoreCase);
        });

        var take = Math.Min(scored.Count, limit);
        var rows = new List<PaletteResultRow>(take);
        for (var i = 0; i < take; i++)
        {
            var rel = scored[i].Rel;
            var slash = rel.LastIndexOf('/');
            var name = slash < 0 ? rel : rel[(slash + 1)..];
            var dir = slash < 0 ? string.Empty : rel[..slash];
            rows.Add(new PaletteResultRow(
                PaletteSourceKind.Files,
                name,
                dir,
                string.Empty,
                FullPath: Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)),
                RelativePath: rel));
        }

        return rows;
    }

    private static List<PaletteResultRow> BuildPaletteContentRows(string root, IReadOnlyList<string> files, string query, int limit, CancellationToken ct)
    {
        var rows = new List<PaletteResultRow>(limit);
        var scannedFiles = 0;
        for (var f = 0; f < files.Count && rows.Count < limit && scannedFiles < 600; f++)
        {
            ct.ThrowIfCancellationRequested();
            var rel = files[f];
            var ext = Path.GetExtension(rel);
            if (PaletteBinaryExtensions.Contains(ext))
            {
                continue;
            }

            var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                var info = new FileInfo(full);
                if (!info.Exists || info.Length > 256 * 1024)
                {
                    continue;
                }

                scannedFiles++;
                var lineNum = 0;
                foreach (var line in File.ReadLines(full))
                {
                    ct.ThrowIfCancellationRequested();
                    lineNum++;
                    if (line.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        rows.Add(new PaletteResultRow(
                            PaletteSourceKind.Content,
                            rel + ":" + lineNum.ToString(CultureInfo.InvariantCulture),
                            line.Trim(),
                            "L" + lineNum.ToString(CultureInfo.InvariantCulture),
                            FullPath: full,
                            RelativePath: rel,
                            LineNumber: lineNum));
                        if (rows.Count >= limit)
                        {
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        return rows;
    }

    private void PopulatePaletteSessions(string query, HashSet<string>? excludeIds = null, int? limit = null)
    {
        var scored = new List<(PaletteResultRow Row, int Rank, string Id)>();
        for (var i = 0; i < _sessions.Count; i++)
        {
            var s = _sessions[i];
            var rank = ScorePalettePair(s.Title, s.Subtitle, query);
            if (rank >= 0)
            {
                scored.Add((new PaletteResultRow(
                    PaletteSourceKind.Sessions,
                    s.Title,
                    string.IsNullOrEmpty(s.Subtitle) ? s.TimeText : $"{s.Subtitle} · {s.TimeText}",
                    s.IsArchived ? Loc.Instance["palette.badge.archived"] : (s.IsRunning ? Loc.Instance["automations.settings.global.running"] : string.Empty),
                    SessionIndex: i,
                    PreviewOverride: $"会话：{s.Title}\n状态：{(s.IsRunning ? Loc.Instance["automations.settings.global.running"] : s.IsArchived ? Loc.Instance["palette.badge.archived"] : "空闲")}\n时间：{s.TimeText}\n摘要：{s.Subtitle}"), rank, s.Id));
            }
        }

        for (var i = 0; i < _regularChats.Count; i++)
        {
            var r = _regularChats[i];
            var rank = ScorePalettePair(r.Title, Loc.Instance["project.generalSection"], query);
            if (rank >= 0)
            {
                scored.Add((new PaletteResultRow(
                    PaletteSourceKind.Sessions,
                    r.Title,
                    "常规对话 · " + r.TimeText,
                    r.IsArchived ? Loc.Instance["palette.badge.archived"] : string.Empty,
                    RegularChatIndex: i,
                    PreviewOverride: $"常规对话：{r.Title}\n时间：{r.TimeText}"), rank, r.Id));
            }
        }

        scored.Sort(static (a, b) => a.Rank.CompareTo(b.Rank));
        var max = Math.Min(scored.Count, limit ?? _paletteResultLimit);
        var added = 0;
        for (var i = 0; i < scored.Count && added < max; i++)
        {
            if (excludeIds is not null && !excludeIds.Add(scored[i].Id))
            {
                continue;
            }

            _paletteResults.Add(scored[i].Row);
            added++;
        }
    }

    private void PopulatePaletteSessionSearchResults(SessionSearchResult? result, int limit, HashSet<string> seen)
    {
        _paletteResults.Clear();
        if (result?.Results is not { Count: > 0 } hits)
        {
            return;
        }

        var take = Math.Min(hits.Count, limit);
        for (var i = 0; i < take; i++)
        {
            var hit = hits[i];
            var session = hit.Session;
            if (!seen.Add(session.Id))
            {
                continue;
            }

            var title = SidebarSessionName(session.Title) ?? session.Title;
            var matches = hit.Matches;
            SessionSearchMatch? firstMatch = null;
            for (var m = 0; m < matches.Count; m++)
            {
                var match = matches[m];
                if (!string.Equals(match.Type, "title", StringComparison.Ordinal))
                {
                    firstMatch = match;
                    break;
                }

                firstMatch ??= match;
            }

            var detail = firstMatch is null ? string.Empty : PaletteSnippet(firstMatch.Text);
            var archived = session.Status == SessionStatus.Archived;
            var running = IsSidebarLiveSessionRunning(session.Id);
            var badge = archived
                ? Loc.Instance["palette.badge.archived"]
                : running ? Loc.Instance["automations.settings.global.running"] : string.Empty;
            var preview = new StringBuilder();
            preview.Append("会话：").Append(title).Append('\n');
            preview.Append("时间：").Append(FormatRelativeTime(session.LastActiveAt)).Append('\n');
            preview.Append("状态：").Append(archived
                ? Loc.Instance["palette.badge.archived"]
                : running ? Loc.Instance["automations.settings.global.running"] : "空闲");
            for (var m = 0; m < matches.Count; m++)
            {
                var match = matches[m];
                var label = match.Type switch
                {
                    "title" => "标题",
                    "user" => "用户",
                    "assistant" => "助手",
                    "compaction" => "压缩摘要",
                    _ => match.Type,
                };
                preview.Append('\n').Append(label).Append('：').Append(match.Text);
            }

            _paletteResults.Add(new PaletteResultRow(
                PaletteSourceKind.Sessions,
                title,
                detail,
                badge,
                Session: session,
                PreviewOverride: preview.ToString()));
        }
    }

    private static string PaletteSnippet(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var snippet = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return snippet.Length > 120 ? snippet[..120] + "…" : snippet;
    }

    private float PalettePreviewContentWidth(string text, float fontSize)
    {
        if (ReferenceEquals(text, _palettePreviewMeasuredText) &&
            MathF.Abs(_palettePreviewMeasuredFontSize - fontSize) < 0.01f &&
            _palettePreviewMeasuredFontVersion == ForgeFonts.Version)
        {
            return _palettePreviewMeasuredWidth;
        }

        var width = 0f;
        if (Context.Shaper is { } shaper && text.Length > 0)
        {
            var lineStart = 0;
            while (lineStart <= text.Length)
            {
                var lineEnd = text.IndexOf('\n', lineStart);
                if (lineEnd < 0)
                {
                    lineEnd = text.Length;
                }

                var length = lineEnd - lineStart;
                if (length > 0 && text[lineEnd - 1] == '\r')
                {
                    length--;
                }

                if (length > 0)
                {
                    if (_palettePreviewGlyphs.Length < length)
                    {
                        Array.Resize(ref _palettePreviewGlyphs, Math.Max(length, _palettePreviewGlyphs.Length * 2));
                    }

                    var count = shaper.Shape(text.AsSpan(lineStart, length), ForgeFonts.Code, fontSize, ref _palettePreviewGlyphs);
                    var lineWidth = 0f;
                    for (var i = 0; i < count && i < _palettePreviewGlyphs.Length; i++)
                    {
                        lineWidth += _palettePreviewGlyphs[i].Advance;
                    }

                    if (lineWidth > width)
                    {
                        width = lineWidth;
                    }
                }

                if (lineEnd >= text.Length)
                {
                    break;
                }

                lineStart = lineEnd + 1;
            }
        }

        if (width <= 0f)
        {
            var cellWidth = ForgeFonts.CodeCellWidth(fontSize);
            if (cellWidth <= 0f)
            {
                cellWidth = fontSize * 0.6f;
            }

            var maxLine = 0;
            var current = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n')
                {
                    if (current > maxLine)
                    {
                        maxLine = current;
                    }

                    current = 0;
                }
                else if (text[i] != '\r')
                {
                    current++;
                }
            }

            if (current > maxLine)
            {
                maxLine = current;
            }

            width = maxLine * cellWidth;
        }

        _palettePreviewMeasuredText = text;
        _palettePreviewMeasuredFontSize = fontSize;
        _palettePreviewMeasuredFontVersion = ForgeFonts.Version;
        _palettePreviewMeasuredWidth = MathF.Ceiling(width);
        return _palettePreviewMeasuredWidth;
    }

    private void PopulatePaletteCommands(string query)
    {
        var scored = new List<(PaletteCommandDef Cmd, int Rank)>(PaletteBuiltInCommands.Length);
        for (var i = 0; i < PaletteBuiltInCommands.Length; i++)
        {
            var cmd = PaletteBuiltInCommands[i];
            var rank = ScorePalettePair(cmd.Title, cmd.Category, query);
            if (rank >= 0)
            {
                scored.Add((cmd, rank));
            }
        }

        scored.Sort(static (a, b) => a.Rank.CompareTo(b.Rank));
        for (var i = 0; i < scored.Count && i < _paletteResultLimit; i++)
        {
            var cmd = scored[i].Cmd;
            _paletteResults.Add(new PaletteResultRow(
                PaletteSourceKind.Commands,
                cmd.Title,
                cmd.Category,
                cmd.Gesture,
                CommandId: cmd.Id));
        }
    }

    private void UpdatePalettePreview()
    {
        var prevCts = Interlocked.Exchange(ref _palettePreviewCts, null);
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        var previewVersion = ++_palettePreviewVersion;
        _palettePreviewImage?.Dispose();
        _palettePreviewImage = null;
        _palettePreviewLanguage = ForgeCodeLanguage.PlainText;

        if (_paletteSource == PaletteSourceKind.Commands)
        {
            _palettePreviewTitle = string.Empty;
            _palettePreviewText = string.Empty;
            return;
        }

        if (_paletteSelectedIndex < 0 || _paletteSelectedIndex >= _paletteResults.Count)
        {
            _palettePreviewTitle = string.Empty;
            _palettePreviewText = string.Empty;
            return;
        }

        var item = _paletteResults[_paletteSelectedIndex];
        _palettePreviewTitle = string.IsNullOrEmpty(item.RelativePath) ? item.Title : item.RelativePath;

        if (!string.IsNullOrEmpty(item.PreviewOverride))
        {
            _palettePreviewText = item.PreviewOverride;
            return;
        }

        if (!string.IsNullOrEmpty(item.FullPath))
        {
            var fullPath = item.FullPath;
            var ext = Path.GetExtension(fullPath);
            if (IsPreviewImagePath(fullPath) || IsIcoImagePath(fullPath))
            {
                var imageCts = new CancellationTokenSource();
                var imageToken = imageCts.Token;
                _palettePreviewCts = imageCts;
                _palettePreviewText = "正在加载预览…";
                var backend = _backend;
                _ = Task.Run(async () =>
                {
                    ImageSource? image = null;
                    string? error = null;
                    try
                    {
                        if (backend is null)
                        {
                            error = Loc.Instance.Format("files.preview.image.readFailed", fullPath, Loc.Instance["files.readFailed"]);
                        }
                        else
                        {
                            var res = await backend.ReadPreviewImageAsync(fullPath, imageToken).ConfigureAwait(false);
                            imageToken.ThrowIfCancellationRequested();
                            if (res.Bytes is null)
                            {
                                error = res.Error ?? Loc.Instance.Format("files.preview.image.decodeFailed", fullPath);
                            }
                            else
                            {
                                var imageBytes = IsIcoBytes(res.Bytes) ? ExtractIcoFrame(res.Bytes) : res.Bytes;
                                if (imageBytes is null)
                                {
                                    error = Loc.Instance.Format("files.preview.image.decodeFailed", fullPath);
                                }
                                else
                                {
                                    image = ImageSource.FromEncoded(imageBytes);
                                    if (!image.Wait(TimeSpan.FromSeconds(30)) || image.State == ImageState.Failed)
                                    {
                                        error = Loc.Instance.Format("files.preview.image.decodeFailed", fullPath)
                                            + (string.IsNullOrEmpty(image.Error) ? string.Empty : " " + image.Error);
                                        image.Dispose();
                                        image = null;
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        error = Loc.Instance.Format("files.preview.image.decodeFailed", fullPath) + " " + ex.Message;
                    }
                    finally
                    {
                        Interlocked.CompareExchange(ref _palettePreviewCts, null, imageCts);
                        imageCts.Dispose();
                    }

                    EnqueueUiUpdate(() =>
                    {
                        if (_isCommandPaletteOpen && previewVersion == _palettePreviewVersion)
                        {
                            _palettePreviewImage?.Dispose();
                            _palettePreviewImage = image;
                            _palettePreviewText = error ?? string.Empty;
                        }
                        else
                        {
                            image?.Dispose();
                        }
                    });
                });
                return;
            }

            if (PaletteBinaryExtensions.Contains(ext))
            {
                _palettePreviewText = Loc.Instance["palette.preview.binary"];
                return;
            }

            var cts = new CancellationTokenSource();
            var token = cts.Token;
            _palettePreviewCts = cts;
            _palettePreviewText = "正在加载预览…";
            var targetLine = item.LineNumber > 0 ? item.LineNumber : 1;
            var highlightLine = item.LineNumber;
            var language = ForgeSyntaxHighlighter.DetectLanguage(fullPath);
            var binaryMessage = Loc.Instance["palette.preview.binary"];

            _ = Task.Run(() =>
            {
                string preview;
                var previewLanguage = ForgeCodeLanguage.PlainText;
                try
                {
                    if (!File.Exists(fullPath))
                    {
                        preview = "(文件不存在)";
                    }
                    else if (IsPaletteBinaryFile(fullPath))
                    {
                        preview = binaryMessage;
                    }
                    else
                    {
                        var sb = new StringBuilder();
                        var startLine = Math.Max(1, targetLine - 8);
                        var endLine = startLine + 45;
                        var lineNo = 0;
                        foreach (var line in File.ReadLines(fullPath))
                        {
                            token.ThrowIfCancellationRequested();
                            lineNo++;
                            if (lineNo < startLine) continue;
                            if (lineNo > endLine) break;
                            var marker = lineNo == highlightLine ? "▶" : " ";
                            sb.Append(marker);
                            sb.Append(lineNo.ToString(CultureInfo.InvariantCulture).PadLeft(4));
                            sb.Append(" | ");
                            sb.AppendLine(line);
                        }

                        if (sb.Length > 0)
                        {
                            preview = sb.ToString();
                            previewLanguage = language;
                        }
                        else
                        {
                            preview = "(空文件)";
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    preview = "无法读取预览：" + ex.Message;
                }
                finally
                {
                    Interlocked.CompareExchange(ref _palettePreviewCts, null, cts);
                    cts.Dispose();
                }

                EnqueueUiUpdate(() =>
                {
                    if (_isCommandPaletteOpen && previewVersion == _palettePreviewVersion)
                    {
                        _palettePreviewText = preview;
                        _palettePreviewLanguage = previewLanguage;
                    }
                });
            });
            return;
        }

        _palettePreviewText = item.Detail;
    }

    private static bool IsPaletteBinaryFile(string fullPath)
    {
        using var stream = File.OpenRead(fullPath);
        Span<byte> buffer = stackalloc byte[8192];
        var read = stream.Read(buffer);
        return read > 0 && buffer[..read].IndexOf((byte)0) >= 0;
    }

    private void ActivatePaletteResult(int index)
    {
        if (index < 0 || index >= _paletteResults.Count)
        {
            return;
        }

        var item = _paletteResults[index];
        switch (item.Source)
        {
            case PaletteSourceKind.Files:
            case PaletteSourceKind.Content:
                CloseCommandPalette();
                if (!string.IsNullOrEmpty(item.FullPath) && !string.IsNullOrEmpty(item.RelativePath))
                {
                    OpenCodeFileTab(
                        item.FullPath,
                        item.RelativePath,
                        revealStartLine: item.LineNumber,
                        revealEndLine: item.LineNumber);
                    if (item.LineNumber > 0)
                    {
                        _statusMessage = $"已定位到 {item.RelativePath}:{item.LineNumber}";
                    }
                }
                break;

            case PaletteSourceKind.Sessions:
                CloseCommandPalette();
                if (item.Session is { } session)
                {
                    OpenLiveSidebarSession(session);
                }
                else if (item.RegularChatIndex >= 0)
                {
                    SelectRegularChat(item.RegularChatIndex);
                }
                else if (item.SessionIndex >= 0)
                {
                    SelectSession(item.SessionIndex);
                }
                break;

            case PaletteSourceKind.Commands:
                ExecutePaletteCommand(item.CommandId ?? string.Empty);
                break;
        }
    }

    private void ExecutePaletteCommand(string commandId)
    {
        switch (commandId)
        {
            case "palette.files":
                OpenPaletteWithSource(PaletteSourceKind.Files);
                return;
            case "palette.content":
                OpenPaletteWithSource(PaletteSourceKind.Content);
                return;
            case "palette.sessions":
                OpenPaletteWithSource(PaletteSourceKind.Sessions);
                return;
            case "palette.commands":
                OpenPaletteWithSource(PaletteSourceKind.Commands);
                return;
        }

        _isCommandPaletteOpen = false;

        switch (commandId)
        {
            case "view.changes":
                _showRightInspector = true;
                _rightTopTabIndex = 0;
                _rightFilesSubTabIndex = 1;
                _statusMessage = "已切换到变更视图";
                break;
            case "view.terminal":
                OpenNewTerminalTab();
                break;
            case "view.projects":
                _showLeftSidebar = !_showLeftSidebar;
                _statusMessage = _showLeftSidebar ? "已显示项目侧栏" : "已隐藏项目侧栏";
                break;
            case "view.files":
                _showRightInspector = true;
                _rightTopTabIndex = 0;
                _rightFilesSubTabIndex = 0;
                _statusMessage = "已切换到文件树";
                break;
            case "view.preview":
                _showRightInspector = true;
                _rightTopTabIndex = 1;
                _statusMessage = "已切换到预览";
                break;
            case "view.todo":
                _showRightInspector = true;
                _rightBottomTabIndex = 0;
                _statusMessage = "已切换到待办";
                break;
            case "view.reviews":
                _showRightInspector = true;
                _rightBottomTabIndex = 1;
                _statusMessage = "已切换到评审";
                break;
            case "view.specs":
                _showRightInspector = true;
                _rightBottomTabIndex = 2;
                _statusMessage = "已切换到规格";
                break;
            case "project.add":
                OpenAddProjectModal();
                break;
            case "project.revealGeneral":
                _showLeftSidebar = true;
                _leftPinned = true;
                _leftProjectMinimized = false;
                _leftGeneralMinimized = false;
                _leftDrawerPanel = -1;
                _statusMessage = "已展开常规对话";
                break;
            case "settings.open":
                OpenSettingsWindow(0);
                break;
            case "settings.reload":
                ReloadLiveProviders();
                _statusMessage = "已重新加载设置与模型列表";
                break;
            case "git.fetch":
                GitFetchAction();
                break;
            case "git.pull":
                GitPullAction();
                break;
            case "git.push":
                GitPushAction();
                break;
        }
    }

    private string GetPalettePlaceholder() => _paletteSource switch
    {
        PaletteSourceKind.Content => Loc.Instance["palette.placeholder.content"],
        PaletteSourceKind.Sessions => Loc.Instance["palette.placeholder.sessions"],
        PaletteSourceKind.Commands => Loc.Instance["palette.placeholder.commands"],
        _ => Loc.Instance["palette.placeholder.files"],
    };

    private string GetPaletteEmptyText() => _paletteSource switch
    {
        PaletteSourceKind.Content => string.IsNullOrWhiteSpace(_paletteLastEffectiveQuery)
            ? "输入关键词以在工作区文本中搜索"
            : "未找到匹配的工作区内容",
        PaletteSourceKind.Sessions => "未找到匹配的会话",
        PaletteSourceKind.Commands => "未找到匹配的命令",
        _ => "未找到匹配的文件",
    };

    private void RenderParityCommandPaletteModal(Ui<Command> ui, ForgePalette p)
    {
        if (!_isCommandPaletteOpen)
        {
            return;
        }

        RefreshPaletteResultsIfNeeded();

        var windowWidth = MathF.Max(1f, ui.Width);
        var windowHeight = MathF.Max(1f, ui.Height);
        _paletteWindowWidth = windowWidth;
        _paletteWindowHeight = windowHeight;
        _paletteDialogWidth = ClampPaletteDialogWidth(_paletteDialogWidth);
        _paletteDialogHeight = ClampPaletteDialogHeight(_paletteDialogHeight);
        var paletteDrag = ForgeOverlays.PrepareOverlayDrag(
            ui,
            "workbench_command_palette",
            windowWidth,
            windowHeight,
            out var paletteOffset);
        var paletteDialogOffset = ClampPaletteDialogOffset(
            paletteOffset,
            _paletteDialogWidth,
            _paletteDialogHeight,
            windowWidth,
            windowHeight);
        if (MathF.Abs(paletteDialogOffset.X - paletteOffset.X) > 0.01f ||
            MathF.Abs(paletteDialogOffset.Y - paletteOffset.Y) > 0.01f)
        {
            ForgeOverlays.SetOverlayDragOffset(paletteDrag, paletteDialogOffset);
        }

        _paletteDialogDrag = paletteDrag;
        _paletteDialogOffset = paletteDialogOffset;
        var showPreview = _paletteSource != PaletteSourceKind.Commands;
        var previewWidth = showPreview ? PalettePreviewWidthFor(PaletteSplitWidth()) : 0f;
        using (ui.Dialog(id: "workbench_command_palette", label: Loc.Instance["keymap.action.window.openCommandPalette"])
            .Width(_paletteDialogWidth)
            .Height(_paletteDialogHeight)
            .Pad(1f)
            .Gap(0f)
            .Fill(p.CardBg)
            .Border(1f, p.BorderStrong)
            .Radius(ForgeMetrics.RadiusMd)
            .Shadow(p.ShadowMd)
            .Scrim(ColorF.Transparent)
            .Clip()
            .Translate(paletteDialogOffset.X, paletteDialogOffset.Y)
            .OnDismiss(CloseCommandPaletteCommand)
            .DismissOnScrim())
        {
            using (ui.Column().Grow().FillWidth().MinHeight(0f).Gap(0f).Radius(ForgeMetrics.RadiusMd - 1f).Clip())
            {
                // Header: Loc.Instance["keymap.action.window.openCommandPalette"] + Close button
                using (ui.Row()
                    .FillWidth()
                    .Height(MathF.Max(ForgeMetrics.TitleBarHeight, ui.TitleBarHeight))
                    .Pad(new Edges(14f, 0f, 8f, 0f))
                    .Fill(p.PanelTitleBar)
                    .BorderBottom(1f, p.Border)
                    .ItemsCenter()
                    .OnDrag(paletteDrag, default))
                {
                    ui.Text(Loc.Instance["keymap.action.window.openCommandPalette"]).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary);
                    ui.Spacer();
                    ui.ForgeIconButton(
                        ForgeIcons.Close,
                        "关闭命令面板",
                        CloseCommandPaletteCommand,
                        size: ForgeIconButtonSize.Small,
                        tooltip: "关闭 (Esc)");
                }

                // Source strip: 文件 / 内容 / 会话 / 命令
                using (ui.Row()
                    .FillWidth()
                    .Pad(new Edges(12f, 8f, 12f, 6f))
                    .Gap(4f)
                    .BorderBottom(1f, p.Border)
                    .ItemsCenter())
                {
                    for (var i = 0; i < PaletteSourcesList.Length; i++)
                    {
                        var src = PaletteSourcesList[i];
                        var selected = src.Kind == _paletteSource;
                        using (ui.Row(id: PaletteSourceIds[i], role: Role.Tab, label: src.Label)
                            .MinWidth(24f)
                            .MinHeight(24f)
                            .KeepSize()
                            .Pad(new Edges(8f, 4f, 8f, 4f))
                            .Gap(6f)
                            .Radius(ForgeMetrics.RadiusSm)
                            .Fill(selected ? p.SurfaceSelected : ColorF.Transparent)
                            .HoverFill(selected ? p.SurfaceSelectedStrong : p.SurfaceHover)
                            .Cursor(PointerCursor.Pointer)
                            .ItemsCenter()
                            .OnClick(SelectPaletteSourceCommand(i)))
                        {
                            var labelText = ui.Text(src.Label)
                                .FontSize(ForgeMetrics.FontSizeSm)
                                .TextColor(selected ? p.BrandAction : p.TextSecondary);
                            if (selected)
                            {
                                labelText.UiBold();
                            }

                            if (!string.IsNullOrEmpty(src.Gesture))
                            {
                                ui.Text(src.Gesture)
                                    .FontSize(ForgeMetrics.FontSize2xs)
                                    .TextColor(p.TextMuted);
                            }
                        }
                    }
                }

                // Query input
                using (ui.Row()
                    .FillWidth()
                    .Pad(new Edges(12f, 8f, 12f, 8f))
                    .ItemsCenter())
                {
                    using (ui.Row()
                        .Grow()
                        .MinHeight(30f)
                        .PadX(8f)
                        .Gap(6f)
                        .Radius(ForgeMetrics.RadiusControl)
                        .Fill(p.SurfaceInput)
                        .Border(1f, p.FocusRing)
                        .ItemsCenter())
                    {
                        ui.Icon(ForgeIcons.Search).Size(14f).TextColor(p.BrandAction).Decorative();
                        RenderedTextInputs.Editor<Command>(CommandPaletteInputId, _commandPaletteEditor);
                        ui.TextField(_commandPaletteEditor, GetPalettePlaceholder(), id: CommandPaletteInputId, label: "搜索命令、文件或会话")
                            .Grow()
                            .MinHeight(26f)
                            .FontSize(ForgeMetrics.FontSizeBase)
                            .TextColor(p.TextPrimary)
                            .Fill(ColorF.Transparent)
                            .Border(0f, ColorF.Transparent)
                            .FocusRing(false)
                            .OnKey(Keys.Up, PaletteMoveSelectionCommand(-1))
                            .OnKey(Keys.Down, PaletteMoveSelectionCommand(1))
                            .OnKey(Keys.Enter, PaletteActivateSelectedCommand)
                            .OnKey(Keys.Escape, CloseCommandPaletteCommand)
                            .OnContextMenuCommand(ForgeTextContextMenu.EditableCommand(
                                _commandPaletteEditor,
                                CommandPaletteInputId,
                                editable: true));
                    }
                }

                // Main split: Left results list (*) | draggable preview pane (except commands)
                using (ui.Row().Grow().FillWidth().MinHeight(0f).Gap(0f))
                {
                    // Left: results list
                    using (ui.Column(id: "palette_results_list")
                        .Grow()
                        .MinWidth(0f)
                        .MinHeight(0f)
                        .Pad(new Edges(6f, 0f, 6f, 6f))
                        .Gap(2f)
                        .ScrollY()
                        .Scrollbars(ForgeMetrics.ScrollBarSize, false))
                    {
                        if (_paletteResults.Count == 0)
                        {
                            using (ui.Column().Grow().FillWidth().ItemsCenter().Justify(Justify.Center).Pad(24f))
                            {
                                ui.Text(GetPaletteEmptyText())
                                    .FontSize(ForgeMetrics.FontSizeSm)
                                    .TextColor(p.TextMuted)
                                    .Wrap();
                            }
                        }
                        else
                        {
                            for (var i = 0; i < _paletteResults.Count; i++)
                            {
                                var row = _paletteResults[i];
                                var isSel = i == _paletteSelectedIndex;
                                using (ui.Row(id: PaletteRowIds[i], role: Role.ListItem, label: row.Title)
                                    .FillWidth()
                                    .MinHeight(28f)
                                    .Pad(new Edges(10f, 6f, 10f, 6f))
                                    .Gap(8f)
                                    .Radius(ForgeMetrics.RadiusSm)
                                    .Fill(isSel ? p.SurfaceSelected : ColorF.Transparent)
                                    .HoverFill(isSel ? p.SurfaceSelectedStrong : p.SurfaceHover)
                                    .Cursor(PointerCursor.Pointer)
                                    .ItemsCenter()
                                    .OnClick(SelectPaletteResultCommand(i)))
                                {
                                    using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                                    {
                                        ui.Text(row.Title)
                                            .FontSize(ForgeMetrics.FontSizeBase)
                                            .TextColor(isSel ? p.BrandAction : p.TextPrimary)
                                            .Ellipsis();
                                        if (!string.IsNullOrEmpty(row.Detail))
                                        {
                                            ui.Text(row.Detail)
                                                .FontSize(ForgeMetrics.FontSize2xs)
                                                .TextColor(p.TextMuted)
                                                .Ellipsis();
                                        }
                                    }

                                    if (!string.IsNullOrEmpty(row.Badge))
                                    {
                                        using (ui.Row()
                                            .Pad(new Edges(6f, 2f, 6f, 2f))
                                            .Radius(ForgeMetrics.RadiusSm)
                                            .Fill(p.CountBadge)
                                            .ItemsCenter())
                                        {
                                            ui.Text(row.Badge)
                                                .FontSize(10f)
                                                .TextColor(p.TextSecondary);
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (showPreview)
                    {
                        ui.ForgeVerticalSplitterGap();

                        // Right: preview pane
                        using (ui.Column()
                            .Width(previewWidth)
                            .FillHeight()
                            .KeepSize()
                            .MinHeight(0f)
                            .Fill(p.SurfaceSubtle))
                        {
                            using (ui.Row()
                                .FillWidth()
                                .MinHeight(30f)
                                .Pad(new Edges(12f, 6f, 8f, 6f))
                                .Gap(6f)
                                .BorderBottom(1f, p.Border)
                                .ItemsCenter())
                            {
                                ui.Text(string.IsNullOrEmpty(_palettePreviewTitle) ? Loc.Instance["changes.diff.preview"] : _palettePreviewTitle)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .UiBold()
                                    .TextColor(p.TextSecondary)
                                    .Ellipsis()
                                    .Grow()
                                    .MinWidth(0f);

                                if (_paletteSelectedIndex >= 0 && _paletteSelectedIndex < _paletteResults.Count)
                                {
                                    ui.ForgeButton(
                                        Loc.Instance["files.open"],
                                        PaletteActivateSelectedCommand,
                                        ForgeButtonTier.Primary,
                                        ForgeButtonSize.Compact)
                                        .KeepSize();
                                }
                            }

                            using (ui.Column(id: "palette_preview_text")
                                .Grow()
                                .MinHeight(0f)
                                .Pad(12f)
                                .ScrollBoth()
                                .Scrollbars(ForgeMetrics.ScrollBarSize, true)
                                .ItemsStart()
                                .Selectable(true)
                                .OnContextMenuCommand(ForgeTextContextMenu.SelectableCommand("palette_preview_text")))
                            {
                                if (_palettePreviewImage is not null)
                                {
                                    using (ui.Column().Grow().FillWidth().MinHeight(0f).Pad(8f).ItemsCenter().JustifyCenter())
                                    {
                                        ui.Image(_palettePreviewImage)
                                            .Label(_palettePreviewTitle)
                                            .Fit(ImageFit.Contain)
                                            .Grow()
                                            .MinWidth(0f)
                                            .MinHeight(0f);
                                    }
                                }
                                else if (!string.IsNullOrEmpty(_palettePreviewText))
                                {
                                    if (_palettePreviewLanguage != ForgeCodeLanguage.PlainText)
                                    {
                                        var contentWidth = PalettePreviewContentWidth(_palettePreviewText, ForgeMetrics.FontSizeXs);
                                        ui.Paragraph(
                                                ForgeSyntaxHighlighter.CreateStyledText(_palettePreviewText, _palettePreviewLanguage),
                                                ForgeSyntaxHighlighter.GetParagraphLooks(p))
                                            .Font(ForgeFonts.Code)
                                            .FontSize(ForgeMetrics.FontSizeXs)
                                            .Wrap(false)
                                            .Width(contentWidth);
                                    }
                                    else
                                    {
                                        var contentWidth = PalettePreviewContentWidth(_palettePreviewText, ForgeMetrics.FontSizeXs);
                                        ui.Text(_palettePreviewText)
                                            .Font(ForgeFonts.Code)
                                            .FontSize(ForgeMetrics.FontSizeXs)
                                            .TextColor(p.TextPrimary)
                                            .Wrap(false)
                                            .Width(contentWidth);
                                    }
                                }
                                else
                                {
                                    ui.Text("选择左侧结果项可在此查看预览。")
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextMuted)
                                        .KeepSize();
                                }
                            }
                        }

                        ui.ForgeVerticalSplitterOverlay(
                            _splitterPalettePreviewDrag,
                            DragPalettePreviewSplitterCommand,
                            "workbench_splitter_command_palette_preview",
                            Align.End,
                            previewWidth,
                            Loc.Instance["workbench.preview"]);
                    }
                }

                // Footer: keyboard hints + status text
                using (ui.Row()
                    .FillWidth()
                    .MinHeight(28f)
                    .Pad(new Edges(12f, 6f, 12f, 6f))
                    .BorderTop(1f, p.Border)
                    .ItemsCenter())
                {
                    using (ui.Row().Gap(12f).ItemsCenter())
                    {
                        ui.Text(Loc.Instance["palette.hint.navigate"]).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
                        ui.Text(Loc.Instance["palette.hint.open"]).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
                        ui.Text(Loc.Instance["palette.hint.close"]).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
                        ui.Text(Loc.Instance["palette.hint.sources"]).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
                    }

                    ui.Spacer();
                    ui.Text(_paletteStatusText).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
                }

                RenderPaletteResizeHandles(ui);

                ForgeTextContextMenu.Render(ui, this, insideModal: true);
            }
        }
    }

    private void RenderPaletteResizeHandles(Ui<Command> ui)
    {
        var widthLabel = Loc.Instance["layout.resizeWidth"];
        var heightLabel = Loc.Instance["layout.resizeHeight"];
        using (ui.Row(id: "palette_resize_left", role: Role.Separator, label: widthLabel)
            .Pin(Align.Start, Align.Start)
            .Width(PaletteResizeHitSize)
            .FillHeight()
            .KeepSize()
            .Fill(ColorF.Transparent)
            .HoverFill(ColorF.Transparent)
            .Cursor(PointerCursor.ResizeHorizontal)
            .OnDrag(_paletteResizeLeftDrag, DragPaletteLeftEdgeCommand))
        {
        }

        using (ui.Row(id: "palette_resize_right", role: Role.Separator, label: widthLabel)
            .Pin(Align.End, Align.Start)
            .Width(PaletteResizeHitSize)
            .FillHeight()
            .KeepSize()
            .Fill(ColorF.Transparent)
            .HoverFill(ColorF.Transparent)
            .Cursor(PointerCursor.ResizeHorizontal)
            .OnDrag(_paletteResizeRightDrag, DragPaletteRightEdgeCommand))
        {
        }

        using (ui.Column(id: "palette_resize_top", role: Role.Separator, label: heightLabel)
            .Pin(Align.Start, Align.Start)
            .FillWidth()
            .Height(PaletteResizeHitSize)
            .KeepSize()
            .Fill(ColorF.Transparent)
            .HoverFill(ColorF.Transparent)
            .Cursor(PointerCursor.ResizeVertical)
            .OnDrag(_paletteResizeTopDrag, DragPaletteTopEdgeCommand))
        {
        }

        using (ui.Column(id: "palette_resize_bottom", role: Role.Separator, label: heightLabel)
            .Pin(Align.Start, Align.End)
            .FillWidth()
            .Height(PaletteResizeHitSize)
            .KeepSize()
            .Fill(ColorF.Transparent)
            .HoverFill(ColorF.Transparent)
            .Cursor(PointerCursor.ResizeVertical)
            .OnDrag(_paletteResizeBottomDrag, DragPaletteBottomEdgeCommand))
        {
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // 3. Terminal Workbench & Overhauled Terminal Panel
    // ═══════════════════════════════════════════════════════════════════════

    internal enum TerminalTabStatus
    {
        Starting = 0,
        Running = 1,
        Exited = 2,
        Failed = 3,
    }

    internal sealed class TerminalTabState : ITerminalEmulatorHost
    {
        public const int InitialColumns = 100;
        public const int InitialRows = 30;
        public const int DefaultScrollbackLines = 1000;

        public required string TabId { get; init; }
        public required string SessionId { get; init; }
        public required string Title { get; set; }
        public required int DisplayIndex { get; init; }
        public required string WorkingDirectory { get; init; }
        public required string SearchInputId { get; init; }
        public required string SearchCaseId { get; init; }
        public required string SurfaceId { get; init; }
        public long DragKey { get; init; }
        public TextState TypedText { get; } = new();
        public TerminalEmulator Emulator { get; }
        public bool IsCloseProbePending { get; set; }
        public string? HostTerminalId { get; set; }
        public TerminalTabStatus Status { get; private set; } = TerminalTabStatus.Starting;
        public string StatusText { get; private set; } = Loc.Instance["terminal.status.starting"];
        public bool IsClosePromptVisible { get; set; }
        public bool IsSearchVisible { get; set; }
        public bool IsSurfaceFocused { get; set; }
        public bool IsContextMenuOpen { get; set; }
        public bool SearchCaseSensitive { get; set; }
        public bool SearchDirty { get; set; }
        public string LastSearchQuery { get; set; } = string.Empty;
        public bool LastSearchCaseSensitive { get; set; }
        public List<TerminalSearchMatch> SearchMatchLines { get; } = [];
        public int SearchMatchCursor { get; set; } = -1;
        public string SearchMatchLabel { get; private set; } = "0/0";
        public bool HasSelection { get; set; }
        public bool IsSelecting { get; set; }
        public bool ForwardedMousePress { get; set; }
        public bool HasMotionCell { get; set; }
        public int LastMotionColumn { get; set; }
        public int LastMotionRow { get; set; }
        public long SelectionAnchorLineKey { get; set; }
        public int SelectionAnchorColumn { get; set; }
        public long SelectionFocusLineKey { get; set; }
        public int SelectionFocusColumn { get; set; }
        public TextEditor SearchEditor { get; } = new() { Multiline = false };
        public char[] RenderChars = new char[512];
        public float FontSize { get; set; } = TerminalFontSize;
        public float CellWidth { get; set; } = DefaultTerminalCellWidth;
        public float RowHeight { get; set; } = UiComponents.TerminalRowHeight(TerminalFontSize);
        public FontId FontRegular { get; set; } = ForgeFonts.Code;
        public FontId FontBold { get; set; } = ForgeFonts.CodeBold;
        public FontId FontItalic { get; set; } = ForgeFonts.CodeItalic;
        public FontId FontBoldItalic { get; set; } = ForgeFonts.CodeBoldItalic;

        public float VerticalRemainder { get; set; }
        internal float PendingScrollbackDropPixels { get; set; }
        internal string? PendingAmbiguousFallback { get; set; }
        internal float LastViewportWidth { get; set; }
        internal float LastViewportHeight { get; set; }

        public void EnsureRenderCapacity(int needed)
        {
            if (RenderChars.Length < needed)
            {
                Array.Resize(
                    ref RenderChars,
                    Math.Max(needed, RenderChars.Length * 2));
            }
        }

        public void PruneSelectionAfterScrollbackDrop()
        {
            if (!HasSelection)
            {
                return;
            }

            var dropped = Emulator.ScrollbackDropped;
            var firstLineKey = Math.Min(SelectionAnchorLineKey, SelectionFocusLineKey);
            if (firstLineKey < dropped)
            {
                HasSelection = false;
                IsSelecting = false;
                ForwardedMousePress = false;
            }
        }

        internal ForgeWorkbenchPrototypeApp? Owner { get; set; }
        public bool CanRestart => Status is TerminalTabStatus.Exited or TerminalTabStatus.Failed;
        public bool ShowStatus => Status != TerminalTabStatus.Running;

        public TerminalTabState(int scrollbackLines = DefaultScrollbackLines)
        {
            Emulator = new TerminalEmulator(InitialColumns, InitialRows, scrollbackLines, this);
        }

        public void ClearBuffer()
        {
            Emulator.Feed("\u001b[2J\u001b[H"u8);
            Emulator.ClearScrollback();
            SearchMatchLines.Clear();
            SearchMatchCursor = -1;
            SearchDirty = IsSearchVisible;
            HasSelection = false;
            IsSelecting = false;
            ForwardedMousePress = false;
            HasMotionCell = false;
            UpdateSearchMatchLabel();
            Owner?.ScrollTerminalToBottom(this);
        }

        public void UpdateStatus(TerminalTabStatus status, int? exitCode = null, string? errorDetail = null)
        {
            Status = status;
            StatusText = status switch
            {
                TerminalTabStatus.Starting => Loc.Instance["terminal.status.starting"],
                TerminalTabStatus.Exited => $"进程已退出（退出码 {exitCode ?? 0}）",
                TerminalTabStatus.Failed => "终端已停止：" + (errorDetail ?? "无法启动进程"),
                _ => string.Empty,
            };
        }

        public void UpdateSearchMatchLabel()
        {
            SearchMatchLabel = SearchMatchLines.Count > 0 && SearchMatchCursor >= 0
                ? (SearchMatchCursor + 1).ToString(CultureInfo.InvariantCulture) + "/" +
                  SearchMatchLines.Count.ToString(CultureInfo.InvariantCulture)
                : "0/0";
        }

        void ITerminalEmulatorHost.Respond(ReadOnlySpan<byte> bytes) => Owner?.SendTerminalReplyBytes(this, bytes);

        void ITerminalEmulatorHost.TitleChanged(string value) => Owner?.ApplyTerminalTitle(this, value);

        void ITerminalEmulatorHost.Bell()
        {
        }

        void ITerminalEmulatorHost.ClipboardWrite(string text)
        {
            if (text.Length > 0)
            {
                Owner?.SetTerminalClipboard(text);
            }
        }

        Forge.App.Terminal.Vt.TerminalColor ITerminalEmulatorHost.DefaultForeground =>
            Owner?.TerminalDefaultForegroundColor ?? Forge.App.Terminal.Vt.TerminalColor.Rgb(0xFF, 0xFF, 0xFF);

        Forge.App.Terminal.Vt.TerminalColor ITerminalEmulatorHost.DefaultBackground =>
            Owner?.TerminalDefaultBackgroundColor ?? Forge.App.Terminal.Vt.TerminalColor.Rgb(0x00, 0x00, 0x00);
    }

    private readonly Dictionary<string, TerminalTabState> _terminalTabs = new(StringComparer.Ordinal);
    private TerminalViewCommands? _terminalViewCommands;
    private int _nextTerminalDisplayIndex = 1;
    private const long GlobalTerminalScrollbackBudgetBytes = 64L * 1024 * 1024;

    private void RebalanceTerminalScrollbackBudgets()
    {
        var count = _terminalTabs.Count;
        if (count == 0)
        {
            return;
        }

        var share = GlobalTerminalScrollbackBudgetBytes / count;
        foreach (var state in _terminalTabs.Values)
        {
            var scrollbackBefore = state.Emulator.ScrollbackCount;
            var droppedBefore = state.Emulator.ScrollbackDropped;
            state.Emulator.ScrollbackByteBudget = share;
            var droppedDelta = state.Emulator.ScrollbackDropped - droppedBefore;
            if (droppedDelta > 0)
            {
                AnchorTerminalAfterScrollbackDrop(state, scrollbackBefore, droppedDelta);
                state.PruneSelectionAfterScrollbackDrop();
                if (state.IsSearchVisible)
                {
                    state.SearchDirty = true;
                }
            }
        }
    }

    [Command]
    private void OpenNewTerminalTab()
    {
        if (_activeLiveSession is null)
        {
            _statusMessage = Loc.Instance["terminal.failure.noSession"];
            return;
        }

        _showBottomDock = true;
        _bottomDockMinimized = false;
        _bottomGroupOpenWhileEmpty = false;

        var displayIdx = _nextTerminalDisplayIndex++;
        var tabId = "terminal:" + displayIdx.ToString(CultureInfo.InvariantCulture);
        var title = "终端 " + displayIdx.ToString(CultureInfo.InvariantCulture);
        var workDir = GetActiveWorkspaceRootForPalette();
        var sessionId = GetCurrentTerminalSessionId();
        var dragKey = _nextBottomDragKey++;

        var state = CreateTerminalTabState(tabId, sessionId, title, displayIdx, workDir, dragKey);
        _terminalTabs[tabId] = state;
        RebalanceTerminalScrollbackBudgets();

        _bottomTabs.Add(new WorkbenchTab
        {
            Id = tabId,
            Title = title,
            Kind = WorkbenchTabKind.Terminal,
            Icon = ForgeIcons.Terminal,
            Tone = ForgeTabIconTone.Default,
            CanClose = true,
            DragKey = dragKey,
        });
        _activeBottomTabIndex = _bottomTabs.Count - 1;
        NormalizeBottomGroupState();
        ScrollIntoView(tabId);

        StartTerminalTabProcess(state);
        Focus(state.SurfaceId);
        _statusMessage = "已在底部标签组打开 " + title;
    }

    private string GetCurrentTerminalSessionId()
    {
        if (!string.IsNullOrEmpty(_activeLiveSession?.Id))
        {
            return _activeLiveSession.Id;
        }

        if (_selectedSessionIndex >= 0 && _selectedSessionIndex < _sessions.Count)
        {
            return _sessions[_selectedSessionIndex].Id;
        }

        return "default";
    }

    private void SyncTerminalTabsForActiveSession()
    {
        var activeSessionId = GetCurrentTerminalSessionId();
        for (var i = _bottomTabs.Count - 1; i >= 0; i--)
        {
            var tab = _bottomTabs[i];
            if (tab.Kind == WorkbenchTabKind.Terminal &&
                !IsBottomTabFloating(tab) &&
                _terminalTabs.TryGetValue(tab.Id, out var st) &&
                !string.Equals(st.SessionId, activeSessionId, StringComparison.Ordinal))
            {
                RemoveBottomTabAt(i, selectNeighbour: true);
            }
        }

        foreach (var st in _terminalTabs.Values)
        {
            if (!string.Equals(st.SessionId, activeSessionId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!_bottomTabs.Exists(t => string.Equals(t.Id, st.TabId, StringComparison.Ordinal)))
            {
                _bottomTabs.Add(new WorkbenchTab
                {
                    Id = st.TabId,
                    Title = st.Title,
                    Kind = WorkbenchTabKind.Terminal,
                    Icon = ForgeIcons.Terminal,
                    Tone = ForgeTabIconTone.Default,
                    CanClose = true,
                    DragKey = st.DragKey,
                });
            }
        }

        NormalizeBottomGroupState();
    }

    private TerminalTabState CreateTerminalTabState(string tabId, string sessionId, string title, int displayIdx, string workDir, long dragKey)
    {
        var state = new TerminalTabState(_terminalPreferences.ScrollbackLines)
        {
            Owner = this,
            TabId = tabId,
            SessionId = sessionId,
            Title = title,
            DisplayIndex = displayIdx,
            WorkingDirectory = workDir,
            DragKey = dragKey,
            SearchInputId = "terminal_search_input_" + tabId,
            SearchCaseId = "terminal_search_case_" + tabId,
            SurfaceId = "terminal_surface_" + tabId,
        };
        ApplyTerminalFontToState(state);
        return state;
    }

    private TerminalTabState EnsureTerminalTabState(WorkbenchTab tab)
    {
        if (_terminalTabs.TryGetValue(tab.Id, out var existing))
        {
            return existing;
        }

        var displayIdx = _nextTerminalDisplayIndex++;
        var state = CreateTerminalTabState(tab.Id, GetCurrentTerminalSessionId(), tab.Title, displayIdx, GetActiveWorkspaceRootForPalette(), tab.DragKey);
        _terminalTabs[tab.Id] = state;
        RebalanceTerminalScrollbackBudgets();
        StartTerminalTabProcess(state);
        return state;
    }

    private bool RunTerminalProgram(
        IReadOnlyList<string> program,
        IReadOnlyDictionary<string, string>? environment,
        Action? onExited)
    {
        if (program.Count == 0 || _backend is null)
        {
            return false;
        }

        _showBottomDock = true;
        _bottomDockMinimized = false;
        _bottomGroupOpenWhileEmpty = false;
        var displayIdx = _nextTerminalDisplayIndex++;
        var tabId = "terminal:" + displayIdx.ToString(CultureInfo.InvariantCulture);
        var title = "终端 " + displayIdx.ToString(CultureInfo.InvariantCulture);
        var workDir = GetActiveWorkspaceRootForPalette();
        var sessionId = GetCurrentTerminalSessionId();
        var dragKey = _nextBottomDragKey++;
        var state = CreateTerminalTabState(tabId, sessionId, title, displayIdx, workDir, dragKey);
        _terminalTabs[tabId] = state;
        RebalanceTerminalScrollbackBudgets();
        _bottomTabs.Add(new WorkbenchTab
        {
            Id = tabId,
            Title = title,
            Kind = WorkbenchTabKind.Terminal,
            Icon = ForgeIcons.Terminal,
            Tone = ForgeTabIconTone.Default,
            CanClose = true,
            DragKey = dragKey,
        });
        _activeBottomTabIndex = _bottomTabs.Count - 1;
        NormalizeBottomGroupState();
        ScrollIntoView(tabId);

        state.IsClosePromptVisible = false;
        state.UpdateStatus(TerminalTabStatus.Starting);
        IReadOnlyList<string>? arguments = program.Count > 1 ? program.Skip(1).ToArray() : null;
        var ok = _backend.TryStartTerminalTab(
            state.WorkingDirectory,
            chunk => EnqueueUiUpdate(() => AppendTerminalTabOutput(state, chunk)),
            exitCode => EnqueueUiUpdate(() =>
            {
                state.UpdateStatus(TerminalTabStatus.Exited, exitCode: exitCode);
                state.HostTerminalId = null;
                state.IsClosePromptVisible = false;
                NotifyTerminalExited(sessionId, displayIdx, title, exitCode);
                onExited?.Invoke();
            }),
            out var hostTerminalId,
            out var error,
            columns: state.Emulator.Columns,
            rows: state.Emulator.Rows,
            shell: program[0],
            arguments: arguments,
            environment: environment);
        if (ok && !string.IsNullOrEmpty(hostTerminalId))
        {
            state.HostTerminalId = hostTerminalId;
            state.UpdateStatus(TerminalTabStatus.Running);
            Focus(state.SurfaceId);
            _statusMessage = "已在底部标签打开 " + title;
            return true;
        }

        state.UpdateStatus(TerminalTabStatus.Failed, errorDetail: error ?? "终端进程启动失败");
        _statusMessage = "无法启动终端：" + (error ?? "未知错误");
        onExited?.Invoke();
        return false;
    }

    private void StartTerminalTabProcess(TerminalTabState state)
    {
        state.IsClosePromptVisible = false;

        if (_backend is not null)
        {
            state.UpdateStatus(TerminalTabStatus.Starting);
            var ok = _backend.TryStartTerminalTab(
                state.WorkingDirectory,
                chunk => EnqueueUiUpdate(() => AppendTerminalTabOutput(state, chunk)),
                exitCode => EnqueueUiUpdate(() =>
                {
                    state.UpdateStatus(TerminalTabStatus.Exited, exitCode: exitCode);
                    state.HostTerminalId = null;
                    state.IsClosePromptVisible = false;
                    NotifyTerminalExited(state.SessionId, state.DisplayIndex, state.Title, exitCode);
                }),
                out var hostTerminalId,
                out var error,
                columns: state.Emulator.Columns,
                rows: state.Emulator.Rows,
                shell: _terminalPreferences.Shell.Length == 0 ? null : _terminalPreferences.Shell,
                arguments: TerminalCommandLine.Split(_terminalPreferences.Arguments));

            if (ok && !string.IsNullOrEmpty(hostTerminalId))
            {
                state.HostTerminalId = hostTerminalId;
                state.UpdateStatus(TerminalTabStatus.Running);
            }
            else
            {
                state.UpdateStatus(TerminalTabStatus.Failed, errorDetail: error ?? "终端宿主启动失败");
            }
        }
    }

    private void CloseTerminalTabsForSession(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || _terminalTabs.Count == 0)
        {
            return;
        }

        List<string>? toRemove = null;
        foreach (var (tabId, state) in _terminalTabs)
        {
            if (string.Equals(state.SessionId, sessionId, StringComparison.Ordinal))
            {
                toRemove ??= [];
                toRemove.Add(tabId);
            }
        }

        if (toRemove is null)
        {
            return;
        }

        var stopTasks = new List<Task>(toRemove.Count);
        for (var i = 0; i < toRemove.Count; i++)
        {
            var tabId = toRemove[i];
            if (_terminalTabs.Remove(tabId, out var state))
            {
                state.IsCloseProbePending = false;
                if (_backend is not null && !string.IsNullOrEmpty(state.HostTerminalId))
                {
                    try
                    {
                        stopTasks.Add(_backend.StopTerminalTabAsync(state.HostTerminalId));
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Forge.Logging.ForgeLog.Warn("terminal", $"stopping terminal tab '{tabId}' failed: {ex.Message}", ex);
                    }
                }
            }

            for (var t = _bottomTabs.Count - 1; t >= 0; t--)
            {
                if (IsTerminalBottomTab(_bottomTabs[t]) && string.Equals(_bottomTabs[t].Id, tabId, StringComparison.Ordinal))
                {
                    RemoveBottomTabAt(t, selectNeighbour: true);
                }
            }
        }

        NormalizeBottomGroupState();
        RebalanceTerminalScrollbackBudgets();

        if (stopTasks.Count > 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.WhenAll(stopTasks).WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Forge.Logging.ForgeLog.Warn("terminal", $"stopping {stopTasks.Count} terminal tab(s) for session '{sessionId}' failed or timed out: {ex.Message}", ex);
                }
            });
        }
    }

    private static void AppendTerminalTabOutput(TerminalTabState state, string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        var scrollbackBefore = state.Emulator.ScrollbackCount;
        var droppedBefore = state.Emulator.ScrollbackDropped;
        FeedTerminalEmulatorText(state, chunk);
        var droppedDelta = state.Emulator.ScrollbackDropped - droppedBefore;
        if (droppedDelta > 0)
        {
            state.Owner?.AnchorTerminalAfterScrollbackDrop(state, scrollbackBefore, droppedDelta);
        }

        state.PruneSelectionAfterScrollbackDrop();
        if (state.IsSearchVisible)
        {
            state.SearchDirty = true;
        }
    }

    internal void AnchorTerminalAfterScrollbackDrop(
        TerminalTabState state,
        int scrollbackBefore,
        long droppedDelta)
    {
        var rowHeight = state.RowHeight;
        var dropPixels = droppedDelta * rowHeight;
        if (_floatingBottomTabApps.TryGetValue(state.TabId, out var floating))
        {
            var offset = floating.ScrollOffsetOf(state.SurfaceId).Y;
            if (offset > 0.01f && offset < scrollbackBefore * rowHeight - 0.5f)
            {
                state.PendingScrollbackDropPixels += dropPixels;
                floating.ScrollTo(state.SurfaceId, MathF.Max(0f, offset - state.PendingScrollbackDropPixels));
            }

            return;
        }

        var mainOffset = ScrollOffsetOf(state.SurfaceId).Y;
        if (mainOffset > 0.01f && mainOffset < scrollbackBefore * rowHeight - 0.5f)
        {
            state.PendingScrollbackDropPixels += dropPixels;
            ScrollTo(state.SurfaceId, MathF.Max(0f, mainOffset - state.PendingScrollbackDropPixels));
        }
    }

    private static void FeedTerminalEmulatorText(TerminalTabState state, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var byteCount = Encoding.UTF8.GetMaxByteCount(text.Length);
        byte[]? rented = null;
        Span<byte> buffer = byteCount <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            var written = Encoding.UTF8.GetBytes(text, buffer);
            state.Emulator.Feed(buffer[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private bool TryRequestCloseTerminalTab(int tabIndex)
    {
        if (tabIndex < 0 || tabIndex >= _bottomTabs.Count)
        {
            return false;
        }

        var tab = _bottomTabs[tabIndex];
        if (!IsTerminalBottomTab(tab))
        {
            return false;
        }

        if (_terminalTabs.TryGetValue(tab.Id, out var state) &&
            state.Status == TerminalTabStatus.Running &&
            !string.IsNullOrEmpty(state.HostTerminalId) &&
            _backend is not null &&
            !state.IsClosePromptVisible)
        {
            if (state.IsCloseProbePending)
            {
                return true;
            }

            state.IsCloseProbePending = true;
            var backend = _backend;
            var hostId = state.HostTerminalId;
            var tabId = tab.Id;
            _ = Task.Run(async () =>
            {
                bool hasChild;
                try
                {
                    hasChild = await Task.Run(() => backend.HasTerminalTabForegroundChild(hostId))
                        .WaitAsync(TimeSpan.FromSeconds(2))
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Timeout or probe error: conservatively treat as busy so user decides.
                    Forge.Logging.ForgeLog.Warn("terminal", $"foreground child probe failed for terminal '{hostId}': {ex.Message}", ex);
                    hasChild = true;
                }

                EnqueueUiUpdate(() =>
                {
                    if (!_terminalTabs.TryGetValue(tabId, out var current))
                    {
                        return;
                    }

                    current.IsCloseProbePending = false;
                    if (hasChild)
                    {
                        var idx = _bottomTabs.FindIndex(t => string.Equals(t.Id, tabId, StringComparison.Ordinal));
                        if (idx >= 0)
                        {
                            _activeBottomTabIndex = idx;
                        }

                        current.IsClosePromptVisible = true;
                        _statusMessage = "终端中有前台进程正在运行，请确认是否关闭";
                    }
                    else
                    {
                        ForceCloseTerminalTabById(tabId);
                    }
                });
            });
            return true;
        }

        ForceCloseTerminalTabById(tab.Id);
        return true;
    }

    private void ForceCloseTerminalTabById(string tabId)
    {
        var removed = _terminalTabs.Remove(tabId, out var state);
        if (removed)
        {
            RebalanceTerminalScrollbackBudgets();
        }

        if (removed &&
            state is not null &&
            !string.IsNullOrEmpty(state.HostTerminalId) &&
            _backend is not null)
        {
            _ = _backend.StopTerminalTabAsync(state.HostTerminalId);
        }

        var idx = _bottomTabs.FindIndex(t => string.Equals(t.Id, tabId, StringComparison.Ordinal));
        if (idx >= 0)
        {
            RemoveBottomTabAt(idx, selectNeighbour: true);
        }
    }

    private static bool IsTerminalBottomTab(WorkbenchTab? tab) =>
        tab is not null && (tab.Kind == WorkbenchTabKind.Terminal || string.Equals(tab.Id, "btab_terminal", StringComparison.Ordinal));

    private bool IsBottomDockVisibleOrFloated() => IsBottomBodyOpenNow();

    private TerminalTabState? GetActiveTerminalTabState()
    {
        NormalizeBottomGroupState();
        if (!IsBottomDockVisibleOrFloated() || _activeBottomTabIndex < 0 || _activeBottomTabIndex >= _bottomTabs.Count)
        {
            return null;
        }

        var tab = _bottomTabs[_activeBottomTabIndex];
        return IsTerminalBottomTab(tab) ? EnsureTerminalTabState(tab) : null;
    }

    [Command]
    private void ConfirmCloseActiveTerminal()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            ForceCloseTerminalTabById(state.TabId);
            _statusMessage = "已关闭终端标签";
        }
    }

    internal static void OpenTerminalSearchState(TerminalTabState state)
    {
        state.IsSearchVisible = true;
        RecomputeTerminalSearch(state, force: true);
        state.SearchEditor.SelectAll();
    }

    internal static void CloseTerminalSearchState(TerminalTabState state)
    {
        state.IsSearchVisible = false;
        state.SearchMatchLines.Clear();
        state.SearchMatchCursor = -1;
        state.UpdateSearchMatchLabel();
    }

    internal static void ToggleTerminalSearchCaseState(TerminalTabState state)
    {
        state.SearchCaseSensitive = !state.SearchCaseSensitive;
        RecomputeTerminalSearch(state, force: true);
    }

    internal static int StepTerminalSearchState(TerminalTabState state, int delta)
    {
        RecomputeTerminalSearch(state);
        if (state.SearchMatchLines.Count == 0)
        {
            return -1;
        }

        state.SearchMatchCursor = state.SearchMatchCursor < 0
            ? (delta > 0 ? 0 : state.SearchMatchLines.Count - 1)
            : (state.SearchMatchCursor + delta + state.SearchMatchLines.Count) % state.SearchMatchLines.Count;
        state.UpdateSearchMatchLabel();
        return state.SearchMatchLines[state.SearchMatchCursor].AbsoluteLine(state.Emulator.ScrollbackDropped);
    }

    internal const float TerminalFontSize = 13f;
    private const float DefaultTerminalCellWidth = 7.8f;

    private sealed record TerminalPreferences(
        string Shell,
        string Arguments,
        int ScrollbackLines,
        string FontFamily,
        float FontSize);

    private TerminalPreferences _terminalPreferences = CreateDefaultTerminalPreferences();

    private static TerminalPreferences CreateDefaultTerminalPreferences() =>
        CreateTerminalPreferences(ForgeSettingsStore.CreateDefaultPreferencesSnapshot());

    private static TerminalPreferences CreateTerminalPreferences(ForgePreferencesSnapshot preferences)
    {
        var shell = (preferences.TerminalShell ?? string.Empty).Trim();
        var arguments = preferences.TerminalArguments ?? string.Empty;
        var scrollback = Math.Clamp(preferences.TerminalScrollbackLines, 1000, 100000);
        var fontSize = (float)Math.Clamp(preferences.TerminalFontSize ?? preferences.CodeFontSize, 8d, 32d);
        var fontFamily = string.IsNullOrWhiteSpace(preferences.TerminalFontFamily)
            ? string.Empty
            : ForgeFontChain.Primary(preferences.TerminalFontFamily);
        return new TerminalPreferences(shell, arguments, scrollback, fontFamily, fontSize);
    }

    internal void ApplyTerminalPreferences(ForgePreferencesSnapshot preferences)
    {
        var previous = _terminalPreferences;
        var next = CreateTerminalPreferences(preferences);
        if (next == previous)
        {
            return;
        }

        _terminalPreferences = next;
        var fontChanged = !string.Equals(next.FontFamily, previous.FontFamily, StringComparison.OrdinalIgnoreCase) ||
                          next.FontSize != previous.FontSize;
        var scrollbackChanged = next.ScrollbackLines != previous.ScrollbackLines;
        if ((!fontChanged && !scrollbackChanged) || _terminalTabs.Count == 0)
        {
            return;
        }

        ApplyTerminalPreferencesToStates(fontChanged, scrollbackChanged);
        Invalidate();
        InvalidateFloatingBottomTabWindows();
    }

    private void RefreshTerminalPreferencesFromSettings()
    {
        if (_backend is null)
        {
            return;
        }

        var preferences = ForgeSettingsStore.LoadPreferencesSnapshot(_backend.Paths.SettingsPath);
        if (_uiBaseTextScale > 0f)
        {
            ApplyWorkbenchUiPreferences(preferences);
        }

        ApplyTerminalPreferences(preferences);
    }

    private void ApplyTerminalPreferencesToStates(bool fontChanged, bool scrollbackChanged)
    {
        foreach (var state in _terminalTabs.Values)
        {
            if (scrollbackChanged && state.Emulator.ScrollbackLimit != _terminalPreferences.ScrollbackLines)
            {
                var scrollbackBefore = state.Emulator.ScrollbackCount;
                var droppedBefore = state.Emulator.ScrollbackDropped;
                state.Emulator.ScrollbackLimit = _terminalPreferences.ScrollbackLines;
                var droppedDelta = state.Emulator.ScrollbackDropped - droppedBefore;
                if (droppedDelta > 0)
                {
                    AnchorTerminalAfterScrollbackDrop(state, scrollbackBefore, droppedDelta);
                    state.PruneSelectionAfterScrollbackDrop();
                    if (state.IsSearchVisible)
                    {
                        state.SearchDirty = true;
                    }
                }
            }

            if (!fontChanged)
            {
                continue;
            }

            ApplyTerminalFontToState(state);
            if (state.LastViewportWidth > 0f && state.LastViewportHeight > 0f)
            {
                ResizeTerminalToBounds(
                    state,
                    new RectF(0f, 0f, state.LastViewportWidth, state.LastViewportHeight));
            }
        }
    }

    private void ApplyTerminalFontToState(TerminalTabState state)
    {
        var textScale = Context.TextScale > 0f ? Context.TextScale : 1f;
        var effectiveSize = _terminalPreferences.FontSize * textScale;
        var font = ForgeFonts.ResolveTerminalFont(_terminalPreferences.FontFamily, effectiveSize);
        state.FontSize = _terminalPreferences.FontSize;
        state.RowHeight = UiComponents.TerminalRowHeight(effectiveSize);
        state.CellWidth = font.CellWidth;
        state.FontRegular = font.Regular;
        state.FontBold = font.Bold;
        state.FontItalic = font.Italic;
        state.FontBoldItalic = font.BoldItalic;
    }

    internal static float TerminalSearchScrollY(TerminalTabState state, int lineIndex)
    {
        var rowHeight = state.RowHeight;
        var rows = Math.Max(1, state.Emulator.Rows);
        var targetLine = Math.Clamp(lineIndex - rows / 2, 0, Math.Max(0, state.Emulator.ScrollbackCount));
        return targetLine * rowHeight;
    }

    internal static bool ShouldScrollTerminalSearchToLine(
        TerminalTabState state,
        int lineIndex,
        float scrollOffsetY)
    {
        if (lineIndex < 0)
        {
            return false;
        }

        var topLine = (int)MathF.Floor(scrollOffsetY / state.RowHeight + 0.01f);
        return lineIndex < topLine || lineIndex >= topLine + state.Emulator.Rows;
    }

    internal static bool TryGetCurrentTerminalSearchLine(TerminalTabState state, out int lineIndex)
    {
        RecomputeTerminalSearch(state);
        if (state.SearchMatchCursor >= 0 && state.SearchMatchCursor < state.SearchMatchLines.Count)
        {
            lineIndex = state.SearchMatchLines[state.SearchMatchCursor].AbsoluteLine(state.Emulator.ScrollbackDropped);
            return lineIndex >= 0;
        }

        lineIndex = -1;
        return false;
    }

    private static TerminalColors BuildTerminalColors(ForgePalette p, uint[] ansi)
    {
        var palette = new ColorF[16];
        for (var i = 0; i < palette.Length; i++)
        {
            palette[i] = ColorF.FromRgb(ansi[i]);
        }

        return new TerminalColors(p.WindowBg, p.TextPrimary, p.TextPrimary.WithAlpha(120f / 255f), palette);
    }

    private static readonly TerminalColors TerminalColorsLight = BuildTerminalColors(ForgePalette.Light,
    [
        0x2B2F2C, 0xB3261E, 0x2F7449, 0x8A5A00, 0x1C5FA8, 0x7B3FA0, 0x146C7E, 0x6E7671,
        0x5C625E, 0xC7372E, 0x3A8F5C, 0xA06A00, 0x2A74C2, 0x9350B8, 0x1B8399, 0x3F4541,
    ]);

    private static readonly TerminalColors TerminalColorsDark = BuildTerminalColors(ForgePalette.Dark,
    [
        0x3F4541, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xDDE3DF,
        0x5C625E, 0xFF7B86, 0xB0D98C, 0xF0D098, 0x7CC0FF, 0xD79AE8, 0x7FD4DE, 0xF5F7F5,
    ]);

    private static TerminalColors TerminalColorsFor(ForgePalette p) =>
        p.IsDark ? TerminalColorsDark : TerminalColorsLight;

    internal static void ResizeTerminalToBounds(TerminalTabState state, RectF bounds)
    {
        if (bounds.Width <= 0f || bounds.Height <= 0f)
        {
            return;
        }

        state.LastViewportWidth = bounds.Width;
        state.LastViewportHeight = bounds.Height;
        var rowHeight = state.RowHeight;
        var columns = Math.Clamp(
            (int)MathF.Floor(bounds.Width / state.CellWidth),
            1,
            TerminalEmulator.MaxColumns);
        var rows = Math.Clamp(
            (int)MathF.Floor(bounds.Height / rowHeight),
            1,
            TerminalEmulator.MaxRows);
        var remainder = MathF.Max(0f, bounds.Height - rows * rowHeight);
        if (state.VerticalRemainder != remainder)
        {
            state.VerticalRemainder = remainder;
        }

        var emulator = state.Emulator;
        if (columns != emulator.Columns || rows != emulator.Rows)
        {
            var trimmedBefore = emulator.ScreenTrimmed;
            emulator.Resize(columns, rows);
            if (emulator.ScreenTrimmed != trimmedBefore && state.HasSelection)
            {
                state.HasSelection = false;
                state.IsSelecting = false;
                state.ForwardedMousePress = false;
            }

            state.PruneSelectionAfterScrollbackDrop();
            state.Owner?.OnTerminalResized(state);
            if (state.IsSearchVisible)
            {
                state.SearchDirty = true;
            }
        }

    }

    [Command]
    private void TerminalSurfaceResized()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            ResizeTerminalToBounds(state, LaidOutBoundsOf(state.SurfaceId));
        }
    }

    [Command]
    private void TerminalSurfaceFocusChanged()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            state.IsSurfaceFocused = FocusIsIn(state.SurfaceId);
        }
    }

    [Command]
    private void CancelCloseActiveTerminal()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            state.IsClosePromptVisible = false;
        }
    }

    [Command]
    private void OpenActiveTerminalSearch()
    {
        if (_isCommandPaletteOpen || GetActiveTerminalTabState() is not { } state)
        {
            return;
        }

        OpenTerminalSearchState(state);
        Focus(state.SearchInputId);
    }

    [Command]
    private void CloseActiveTerminalSearch()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            CloseTerminalSearchState(state);
        }
    }

    [Command]
    private void ToggleActiveTerminalSearchCase()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            ToggleTerminalSearchCaseState(state);
            ScrollActiveTerminalSearchIntoView(state);
        }
    }

    [Command]
    private void StepActiveTerminalSearch(int delta)
    {
        if (GetActiveTerminalTabState() is not { } state)
        {
            return;
        }

        var lineIndex = StepTerminalSearchState(state, delta);
        if (lineIndex >= 0 &&
            ShouldScrollTerminalSearchToLine(state, lineIndex, ScrollOffsetOf(state.SurfaceId).Y))
        {
            ScrollTo(state.SurfaceId, TerminalSearchScrollY(state, lineIndex));
        }
    }

    private void SendTerminalInput(TerminalTabState state, string data)
    {
        if (string.IsNullOrEmpty(data))
        {
            return;
        }

        if (_backend is null)
        {
            return;
        }

        if (state.Status != TerminalTabStatus.Running || string.IsNullOrEmpty(state.HostTerminalId))
        {
            return;
        }

        _backend.WriteTerminalTabInput(state.HostTerminalId, data);
        ScrollTerminalToBottom(state);
    }

    internal void ScrollTerminalToBottom(TerminalTabState state)
    {
        if (_floatingBottomTabApps.TryGetValue(state.TabId, out var floating))
        {
            floating.ScrollTo(state.SurfaceId, float.MaxValue);
            return;
        }

        ScrollTo(state.SurfaceId, float.MaxValue);
    }

    private void HandleTerminalKey(TerminalTabState state, string data) => SendTerminalInput(state, data);

    [Command]
    private void TerminalSurfaceTyped()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            var text = state.TypedText.Text;
            if (ContainsPrintableTerminalText(text))
            {
                ClearPendingTerminalAmbiguous(state);
                if (ReferenceEquals(_pendingAmbiguousTerminalState, state))
                {
                    _pendingAmbiguousTerminalState = null;
                }

                SendTerminalInput(state, text.ToString());
            }
        }
    }

    internal static bool ContainsPrintableTerminalText(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] >= ' ' && text[i] != '\u007f')
            {
                return true;
            }
        }

        return false;
    }

    [Command]
    private void TerminalKeyTab()
    {
        if (GetActiveTerminalTabState() is { } state) HandleTerminalKey(state, "\t");
    }

    [Command]
    private void TerminalKeyInput(string data)
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            SendTerminalInput(state, data);
        }
    }

    internal static string NormalizeTerminalPaste(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                builder.Append('\r');
            }
            else if (ch == '\n')
            {
                builder.Append('\r');
            }
            else if (ch == '\u001b' || (ch >= '\u0080' && ch <= '\u009f'))
            {
                continue;
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    [Command]
    private void TerminalKeyPaste()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            SendTerminalInput(state, WrapTerminalPaste(state, NormalizeTerminalPaste(ClipboardText())));
        }
    }

    internal static string WrapTerminalPaste(TerminalTabState state, string text) =>
        (state.Emulator.Modes & TerminalModes.BracketedPaste) != 0 && text.Length > 0
            ? "\u001b[200~" + text + "\u001b[201~"
            : text;

    [Command]
    private void TerminalCopySelection()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            CopyTerminalSelection(state);
        }
    }

    [Command]
    private void TerminalOpenContextMenu()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            DismissAllContextMenus();
            state.IsContextMenuOpen = true;
            Focus(state.SurfaceId);
        }
    }

    [Command]
    private void TerminalDismissContextMenu()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            state.IsContextMenuOpen = false;
        }
    }

    [Command]
    private void TerminalClearScreen()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            state.IsContextMenuOpen = false;
            state.ClearBuffer();
        }
    }

    [Command]
    private void TerminalSearchChanged()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            state.SearchDirty = true;
            RecomputeTerminalSearch(state, force: true);
            ScrollActiveTerminalSearchIntoView(state);
        }
    }

    private void ScrollActiveTerminalSearchIntoView(TerminalTabState state)
    {
        if (GetActiveTerminalTabState() is not { } active || !ReferenceEquals(active, state))
        {
            return;
        }

        if (TryGetCurrentTerminalSearchLine(state, out var lineIndex) &&
            ShouldScrollTerminalSearchToLine(state, lineIndex, ScrollOffsetOf(state.SurfaceId).Y))
        {
            ScrollTo(state.SurfaceId, TerminalSearchScrollY(state, lineIndex));
        }
    }

    private void RestartTerminalState(TerminalTabState state)
    {
        if (!state.CanRestart)
        {
            return;
        }

        StartTerminalTabProcess(state);
        _statusMessage = "已重启终端";
    }

    [Command]
    private void RestartActiveTerminal()
    {
        if (GetActiveTerminalTabState() is { } state)
        {
            RestartTerminalState(state);
        }
    }

    internal static void RecomputeTerminalSearch(TerminalTabState state, bool force = false)
    {
        var typed = state.SearchEditor.Text;
        if (!force &&
            !state.SearchDirty &&
            state.SearchCaseSensitive == state.LastSearchCaseSensitive &&
            typed.SequenceEqual(state.LastSearchQuery.AsSpan()))
        {
            return;
        }

        var query = typed.ToString();
        state.SearchDirty = false;
        state.LastSearchQuery = query;
        state.LastSearchCaseSensitive = state.SearchCaseSensitive;
        state.SearchMatchLines.Clear();
        state.SearchMatchCursor = -1;

        if (string.IsNullOrEmpty(query))
        {
            state.UpdateSearchMatchLabel();
            return;
        }

        var emulator = state.Emulator;
        var totalLines = emulator.TotalLines;
        var lines = new TerminalSearchLine[totalLines];
        var builder = new StringBuilder();
        for (var i = 0; i < totalLines; i++)
        {
            var row = emulator.GetLine(i);
            if (!IsBlankTerminalLine(row))
            {
                lines[i] = TerminalSearch.SnapshotLine(row, builder);
            }
        }

        var matches = TerminalSearch.Find(lines, query, state.SearchCaseSensitive, emulator.ScrollbackDropped);
        for (var i = 0; i < matches.Count; i++)
        {
            state.SearchMatchLines.Add(matches[i]);
        }

        if (state.SearchMatchLines.Count > 0)
        {
            state.SearchMatchCursor = 0;
        }

        state.UpdateSearchMatchLabel();
    }

    private static bool IsBlankTerminalLine(TerminalLine line)
    {
        for (var column = 0; column < line.Count; column++)
        {
            if (line[column].Rune != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static void TerminalOutlineButton(
        Ui<Command> ui,
        ForgePalette p,
        string label,
        Command onClick,
        string tooltip,
        float height,
        float padX,
        float fontSize,
        float padLeft = 0f,
        ElementId? id = null)
    {
        using (var button = ui.Row(id: id, role: Role.Button, label: tooltip)
            .MinWidth(28f)
            .Height(height)
            .Margin(new Edges(padLeft, 0f, 0f, 0f))
            .PadX(padX)
            .Radius(ForgeMetrics.RadiusButton)
            .Fill(p.CardBg)
            .Border(1f, p.Border)
            .HoverFill(p.SurfaceHover)
            .PressedFill(p.IconButtonHover)
            .HoverBorder(1f, p.Border)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter()
            .JustifyCenter()
            .OnClick(onClick)
            .Tooltip(tooltip))
        {
            ui.Text(label)
                .FontSize(fontSize)
                .TextColor(p.TextPrimary);
        }
    }

    internal readonly record struct TerminalViewCommands(
        Command ConfirmClose,
        Command CancelClose,
        Command ToggleSearchCase,
        Command StepPrev,
        Command StepNext,
        Command CloseSearch,
        Command SurfaceTyped,
        Command KeyTab,
        Command KeyShiftTab,
        Command KeyPaste,
        Command Restart,
        Command CopySelection,
        Command OpenContextMenu,
        Command DismissContextMenu,
        Command ClearScreen,
        Command SearchChanged,
        Command SurfaceResized,
        Command SurfaceFocusChanged,
        Command KeyEvent,
        Command PointerDragEvent,
        Command PointerMoveEvent,
        Command WheelEvent,
        KeyState KeyState,
        PointerDrag DragState,
        PointerState PointerState,
        TerminalWheelState WheelState);

    /// <summary>
    /// Terminal view 4-row layout: close banner, buffer-search bar, 8 px inset
    /// terminal surface (keyboard input lives on the surface as in <c>TerminalControl</c>), status line.
    /// </summary>
    private TerminalViewCommands GetTerminalViewCommands()
    {
        if (_terminalViewCommands is { } cached)
        {
            return cached;
        }

        var commands = new TerminalViewCommands(
            ConfirmClose: ConfirmCloseActiveTerminalCommand,
            CancelClose: CancelCloseActiveTerminalCommand,
            ToggleSearchCase: ToggleActiveTerminalSearchCaseCommand,
            StepPrev: StepActiveTerminalSearchCommand(-1),
            StepNext: StepActiveTerminalSearchCommand(1),
            CloseSearch: CloseActiveTerminalSearchCommand,
            SurfaceTyped: TerminalSurfaceTypedCommand,
            KeyTab: TerminalKeyTabCommand,
            KeyShiftTab: TerminalKeyInputCommand("\x1b[Z"),
            KeyPaste: TerminalKeyPasteCommand,
            Restart: RestartActiveTerminalCommand,
            CopySelection: TerminalCopySelectionCommand,
            OpenContextMenu: TerminalOpenContextMenuCommand,
            DismissContextMenu: TerminalDismissContextMenuCommand,
            ClearScreen: TerminalClearScreenCommand,
            SearchChanged: TerminalSearchChangedCommand,
            SurfaceResized: TerminalSurfaceResizedCommand,
            SurfaceFocusChanged: TerminalSurfaceFocusChangedCommand,
            KeyEvent: TerminalKeyEventCommand,
            PointerDragEvent: TerminalPointerDragEventCommand,
            PointerMoveEvent: TerminalPointerMoveEventCommand,
            WheelEvent: TerminalWheelEventCommand,
            KeyState: _terminalKeyState,
            DragState: _terminalPointerDrag,
            PointerState: _terminalPointerState,
            WheelState: _terminalWheelState);
        _terminalViewCommands = commands;
        return commands;
    }

    private void RenderOverhauledTerminalBody(Ui<Command> ui, ForgePalette p, WorkbenchTab tab, Func<Command, Command>? wrap = null)
    {
        var state = EnsureTerminalTabState(tab);
        var commands = GetTerminalViewCommands();
        if (wrap is not null)
        {
            commands = new TerminalViewCommands(
                ConfirmClose: WrapCommand(wrap, commands.ConfirmClose),
                CancelClose: WrapCommand(wrap, commands.CancelClose),
                ToggleSearchCase: WrapCommand(wrap, commands.ToggleSearchCase),
                StepPrev: WrapCommand(wrap, commands.StepPrev),
                StepNext: WrapCommand(wrap, commands.StepNext),
                CloseSearch: WrapCommand(wrap, commands.CloseSearch),
                SurfaceTyped: WrapCommand(wrap, commands.SurfaceTyped),
                KeyTab: WrapCommand(wrap, commands.KeyTab),
                KeyShiftTab: WrapCommand(wrap, commands.KeyShiftTab),
                KeyPaste: WrapCommand(wrap, commands.KeyPaste),
                Restart: WrapCommand(wrap, commands.Restart),
                CopySelection: WrapCommand(wrap, commands.CopySelection),
                OpenContextMenu: WrapCommand(wrap, commands.OpenContextMenu),
                DismissContextMenu: WrapCommand(wrap, commands.DismissContextMenu),
                ClearScreen: WrapCommand(wrap, commands.ClearScreen),
                SearchChanged: WrapCommand(wrap, commands.SearchChanged),
                SurfaceResized: WrapCommand(wrap, commands.SurfaceResized),
                SurfaceFocusChanged: WrapCommand(wrap, commands.SurfaceFocusChanged),
                KeyEvent: WrapCommand(wrap, commands.KeyEvent),
                PointerDragEvent: WrapCommand(wrap, commands.PointerDragEvent),
                PointerMoveEvent: WrapCommand(wrap, commands.PointerMoveEvent),
                WheelEvent: WrapCommand(wrap, commands.WheelEvent),
                KeyState: commands.KeyState,
                DragState: commands.DragState,
                PointerState: commands.PointerState,
                WheelState: commands.WheelState);
        }

        RenderTerminalView(ui, p, state, in commands);
    }

    internal static void RenderTerminalView(Ui<Command> ui, ForgePalette p, TerminalTabState state, in TerminalViewCommands cmds)
    {
        if (state.IsSearchVisible)
        {
            RecomputeTerminalSearch(state);
        }

        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.WindowBg).Gap(0f))
        {
            // Row 0: Vetoed close notice (Border.notice: 2 px accent edge, caption text, primary + ghost buttons).
            if (state.IsClosePromptVisible)
            {
                using (ui.Row()
                    .FillWidth()
                    .Pad(new Edges(8f, 6f, 8f, 0f)))
                {
                    using (ui.Row()
                        .FillWidth()
                        .Pad(new Edges(8f, 3f, 8f, 3f))
                        .BorderStart(2f, p.BrandInteractive)
                        .ItemsCenter())
                    {
                        ui.Text(Loc.Instance["terminal.close.prompt"])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextMuted)
                            .Wrap()
                            .Grow()
                            .MinWidth(0f);

                        using (ui.Row().Pad(new Edges(10f, 0f, 0f, 0f)).Gap(6f).ItemsCenter())
                        {
                            ui.ForgeButton(Loc.Instance["terminal.close.confirm"], cmds.ConfirmClose, ForgeButtonTier.Primary, ForgeButtonSize.Large);
                            ui.ForgeButton(Loc.Instance["automations.banner.cancel"], cmds.CancelClose, ForgeButtonTier.Outlined, ForgeButtonSize.Large);
                        }
                    }
                }
            }

            // Row 1: Ctrl+F buffer search (query, outline case toggle, count, outline prev/next/close).
            if (state.IsSearchVisible)
            {
                var hasQuery = !string.IsNullOrEmpty(state.LastSearchQuery);
                var matchLabel = state.SearchMatchLabel;

                using (ui.Row()
                    .FillWidth()
                    .Pad(new Edges(8f, 5f, 8f, 5f))
                    .Fill(p.CardBg)
                    .BorderBottom(1f, p.Border)
                    .ItemsCenter()
                    .OnKey(Keys.Enter, KeyModifiers.Shift, cmds.StepPrev)
                    .OnKey(Keys.Escape, cmds.CloseSearch))
                {
                    RenderedTextInputs.Editor<Command>(state.SearchInputId, state.SearchEditor, onChange: cmds.SearchChanged);
                    ui.TextField(
                            state.SearchEditor,
                            Loc.Instance["terminal.search.placeholder"],
                            id: state.SearchInputId,
                            label: Loc.Instance["terminal.search.placeholder"])
                        .Grow()
                        .MinWidth(120f)
                        .MinHeight(28f)
                        .Height(28f)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextPrimary)
                        .OnChange(cmds.SearchChanged)
                        .OnKey(Keys.Enter, cmds.StepNext)
                        .OnContextMenuCommand(ForgeTextContextMenu.EditableCommand(
                            state.SearchEditor,
                            state.SearchInputId,
                            editable: true,
                            onChange: cmds.SearchChanged));

                    using (ui.Row().Pad(new Edges(6f, 0f, 0f, 0f)).ItemsCenter())
                    {
                        using (var searchCase = ui.Row(id: state.SearchCaseId, role: Role.Button, label: Loc.Instance["terminal.search.case"])
                            .MinWidth(24f)
                            .Height(28f)
                            .MinHeight(28f)
                            .PadX(8f)
                            .Radius(ForgeMetrics.RadiusButton)
                            .Fill(state.SearchCaseSensitive ? p.BrandTint : p.CardBg)
                            .Border(1f, state.SearchCaseSensitive ? p.BrandInteractive : p.Border)
                            .HoverFill(state.SearchCaseSensitive ? p.BrandTintHover : p.SurfaceHover)
                            .PressedFill(state.SearchCaseSensitive ? p.BrandTintHover : p.IconButtonHover)
                            .HoverBorder(1f, state.SearchCaseSensitive ? p.BrandInteractive : p.Border)
                            .Cursor(PointerCursor.Pointer)
                            .Focusable(true)
                            .FocusRing(true)
                            .ItemsCenter()
                            .OnClick(cmds.ToggleSearchCase)
                            .Tooltip(Loc.Instance["terminal.search.case"]))
                        {
                            ui.Text(Loc.Instance["terminal.search.case"])
                                .FontSize(ForgeMetrics.FontSizeBase)
                                .TextColor(state.SearchCaseSensitive ? p.BrandAction : p.TextPrimary);
                        }
                    }

                    ui.Text(matchLabel)
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextPrimary)
                        .Pad(new Edges(10f, 0f, 0f, 0f));

                    if (hasQuery && state.SearchMatchLines.Count == 0)
                    {
                        ui.Text(Loc.Instance["terminal.search.noMatches"])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextMuted)
                            .Pad(new Edges(8f, 0f, 0f, 0f));
                    }

                    TerminalOutlineButton(ui, p, "↑", cmds.StepPrev, Loc.Instance["terminal.search.previous"], 28f, 6f, ForgeMetrics.FontSizeBase, padLeft: 8f, id: "terminal_search_prev_" + state.TabId);
                    TerminalOutlineButton(ui, p, "↓", cmds.StepNext, Loc.Instance["terminal.search.next"], 28f, 6f, ForgeMetrics.FontSizeBase, padLeft: 4f, id: "terminal_search_next_" + state.TabId);
                    TerminalOutlineButton(ui, p, "✕", cmds.CloseSearch, Loc.Instance["terminal.search.close"], 28f, 6f, ForgeMetrics.FontSizeBase, padLeft: 4f, id: "terminal_search_close_" + state.TabId);
                }
            }

            // Row 2: 8 px inset terminal surface (Forge.App VT emulator port: VT100/xterm modes, colours, scrollback,
            // selection; the surface keeps the old focus/context-menu/key semantics).
            using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Pad(8f))
            {
                RenderTerminalSurface(ui, p, state, in cmds);
            }

            if (state.IsContextMenuOpen)
            {
                using (ui.ForgeContextMenu(cmds.DismissContextMenu, minWidth: 176f, maxWidth: 240f, id: "terminal_ctx_menu"))
                {
                    ui.ForgeMenuRow(Loc.Instance["chat.selection.copy"], cmds.CopySelection);
                    ui.ForgeMenuRow(Loc.Instance["editor.menu.paste"], cmds.KeyPaste);
                    ui.ForgeMenuRow(Loc.Instance["terminal.menu.clear"], cmds.ClearScreen);
                }
            }

            // Row 3: Bottom status line (Starting / Exited / Failed + Restart).
            if (state.ShowStatus)
            {
                using (ui.Row()
                    .FillWidth()
                    .Pad(new Edges(10f, 3f, 10f, 3f))
                    .Fill(p.CardBg)
                    .BorderTop(1f, p.Border)
                    .ItemsCenter())
                {
                    ui.Text(state.StatusText)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Wrap()
                        .Grow()
                        .MinWidth(0f);

                    if (state.CanRestart)
                    {
                        using (ui.Row().Pad(new Edges(10f, 0f, 0f, 0f)).ItemsCenter())
                        {
                            TerminalOutlineButton(ui, p, Loc.Instance["settings.mcp.row.restart"], cmds.Restart, Loc.Instance["settings.mcp.row.restart"], 24f, 8f, ForgeMetrics.FontSizeMd, id: "terminal_restart_" + state.TabId);
                        }
                    }
                }
            }
        }
    }
    private static readonly byte[] TerminalCubeLevels = [0x00, 0x5F, 0x87, 0xAF, 0xD7, 0xFF];

    private static void RenderTerminalSurface(Ui<Command> ui, ForgePalette p, TerminalTabState state, in TerminalViewCommands cmds)
    {
        var emulator = state.Emulator;
        state.PendingScrollbackDropPixels = 0f;
        cmds.WheelState.Accept = true;
        var root = ui.Box(id: state.SurfaceId, role: Role.Log, label: Loc.Instance["settings.section.terminal"])
            .Direction(Axis.Column)
            .Grow()
            .MinWidth(0f)
            .MinHeight(0f)
            .Pad(new Edges(0f, 0f, 0f, state.VerticalRemainder))
            .Fill(p.WindowBg)
            .Scroll(ScrollMode.Vertical)
            .Virtualize(emulator.TotalLines, state.RowHeight)
            .StickToEnd()
            .Focusable(true)
            .FocusRing(false)
            .Cursor(PointerCursor.Text)
            .OnDrag(cmds.DragState, cmds.PointerDragEvent)
            .OnPointerMove(cmds.PointerState, cmds.PointerMoveEvent)
            .OnWheel(cmds.WheelState, cmds.WheelEvent)
            .OnContextMenu(cmds.OpenContextMenu)
            .OnText(state.TypedText, cmds.SurfaceTyped)
            .OnKey(Keys.Tab, KeyModifiers.None, cmds.KeyTab)
            .OnKey(Keys.Tab, KeyModifiers.Shift, cmds.KeyShiftTab)
            .OnKey(cmds.KeyState, cmds.KeyEvent)
            .OnResize(cmds.SurfaceResized)
            .OnFocusChange(cmds.SurfaceFocusChanged);
        using (var open = ui.Open(root))
        {
            var window = open.RowsOnScreen;
            foreach (var line in window)
            {
                RenderTerminalEmulatorRow(ui, p, state, line, state.RowHeight, window.ScrollOffset);
            }
        }
    }

    private static void RenderTerminalEmulatorRow(
        Ui<Command> ui,
        ForgePalette p,
        TerminalTabState state,
        int line,
        float rowHeight,
        float scrollOffsetY)
    {
        var emulator = state.Emulator;
        var columns = emulator.Columns;
        var terminalLine = emulator.GetLine(line);
        var cells = terminalLine.Cells;
        var dropped = emulator.ScrollbackDropped;
        var lineKey = dropped + line;
        var cursor = emulator.Cursor;
        var cursorLine = emulator.ScrollbackCount + cursor.Row;
        var cursorAtBottom = scrollOffsetY >= emulator.ScrollbackCount * rowHeight - 0.5f;
        var cursorColumn = cursor.Visible && cursorAtBottom && line == cursorLine && cursor.Column < columns
            ? cursor.Column
            : -1;
        var reverse = (emulator.Modes & TerminalModes.ReverseVideo) != 0;
        var hasSelection = TryComputeTerminalSelectionForLine(
            state,
            lineKey,
            columns,
            out var selectionFrom,
            out var selectionTo);
        var hasSearch = state.IsSearchVisible && state.SearchMatchLines.Count > 0;
        var matchFirst = 0;
        var matchEnd = 0;
        if (hasSearch)
        {
            FindSearchMatchRange(state.SearchMatchLines, lineKey, out matchFirst, out matchEnd);
        }

        var renderThrough = 0;
        if (reverse)
        {
            renderThrough = columns;
        }
        else
        {
            for (var i = cells.Length - 1; i >= 0; i--)
            {
                var cell = cells[i];
                if (cell.Rune != 0 || cell.Flags != 0 || !cell.Foreground.IsDefault || !cell.Background.IsDefault)
                {
                    renderThrough = i + 1;
                    break;
                }
            }

            if (hasSelection && selectionTo + 1 > renderThrough)
            {
                renderThrough = selectionTo + 1;
            }

            if (hasSearch && matchFirst < matchEnd)
            {
                var searchThrough = Math.Max(
                    state.SearchMatchLines[matchFirst].EndColumn,
                    state.SearchMatchLines[matchEnd - 1].EndColumn) + 1;
                if (searchThrough > renderThrough)
                {
                    renderThrough = searchThrough;
                }
            }

            if (cursorColumn + 1 > renderThrough)
            {
                renderThrough = cursorColumn + 1;
            }

            renderThrough = Math.Clamp(renderThrough, 0, columns);
        }

        using (var row = ui.Open(ui.Box(id: lineKey)
            .Decorative()
            .FillWidth()
            .Height(rowHeight)))
        {
            if (renderThrough > 0)
            {
                var segmentStart = -1;
                var segmentColor = p.WindowBg;
                var matchCursor = matchFirst;
                for (var column = 0; column < renderThrough; column++)
                {
                    var cell = cells[column];
                    ResolveTerminalCellColors(p, in cell, reverse, out _, out var background);
                    var backgroundVisible = background != p.WindowBg;
                    var fillColor = backgroundVisible ? background : p.WindowBg;
                    if (!backgroundVisible)
                    {
                        while (matchCursor < matchEnd && state.SearchMatchLines[matchCursor].EndColumn < column)
                        {
                            matchCursor++;
                        }

                        if (matchCursor < matchEnd)
                        {
                            var match = state.SearchMatchLines[matchCursor];
                            if (column >= match.StartColumn && column <= match.EndColumn)
                            {
                                var alpha = matchCursor == state.SearchMatchCursor ? 135f / 255f : 55f / 255f;
                                fillColor = BlendOver(p.BrandPrimary, alpha, fillColor);
                            }
                        }
                    }

                    if (hasSelection && column >= selectionFrom && column <= selectionTo)
                    {
                        fillColor = BlendOver(p.BrandPrimary, 90f / 255f, fillColor);
                    }

                    var fill = fillColor != p.WindowBg;
                    if (fill)
                    {
                        if (segmentStart < 0)
                        {
                            segmentStart = column;
                            segmentColor = fillColor;
                        }
                        else if (segmentColor != fillColor)
                        {
                            EmitTerminalBackground(ui, state, segmentStart, column, rowHeight, segmentColor);
                            segmentStart = column;
                            segmentColor = fillColor;
                        }
                    }
                    else if (segmentStart >= 0)
                    {
                        EmitTerminalBackground(ui, state, segmentStart, column, rowHeight, segmentColor);
                        segmentStart = -1;
                    }
                }

                if (segmentStart >= 0)
                {
                    EmitTerminalBackground(ui, state, segmentStart, renderThrough, rowHeight, segmentColor);
                }

                RenderTerminalLineText(ui, p, state, terminalLine, cells, renderThrough, reverse, rowHeight);
            }

            if (cursorColumn >= 0)
            {
                RenderTerminalCursor(ui, p, state, cursor, cursorColumn, rowHeight, columns);
            }
        }
    }

    private static void EmitTerminalBackground(
        Ui<Command> ui,
        TerminalTabState state,
        int startColumn,
        int endColumn,
        float rowHeight,
        ColorF color)
    {
        ui.Box(id: startColumn * 2)
            .Decorative()
            .Absolute(startColumn * state.CellWidth, 0f)
            .Width((endColumn - startColumn) * state.CellWidth)
            .Height(rowHeight)
            .Fill(color);
    }

    private static void RenderTerminalLineText(
        Ui<Command> ui,
        ForgePalette p,
        TerminalTabState state,
        TerminalLine terminalLine,
        ReadOnlySpan<TerminalCell> cells,
        int renderThrough,
        bool reverse,
        float rowHeight)
    {
        EnsureRenderCapacityForLine(state, cells.Length * 2 + 128);
        var scratch = state.RenderChars;
        var scratchLength = 0;
        var runStart = -1;
        var runColor = p.TextPrimary;
        var runFlags = CellFlags.None;
        Span<char> utf16 = stackalloc char[2];
        for (var column = 0; column < renderThrough; column++)
        {
            var cell = cells[column];
            if (cell.IsWideContinuation)
            {
                continue;
            }

            var combining = terminalLine.GetCombining(column);
            if ((cell.Rune == 0 && combining is null) || (cell.Flags & CellFlags.Hidden) != 0)
            {
                if (runStart >= 0 && scratchLength > 0)
                {
                    EmitTerminalTextRun(ui, state, scratch, scratchLength, runStart, rowHeight, runColor, runFlags);
                }

                scratchLength = 0;
                runStart = -1;
                continue;
            }

            ResolveTerminalCellColors(p, in cell, reverse, out var foreground, out _);
            if ((cell.Flags & CellFlags.Dim) != 0)
            {
                foreground = foreground.WithAlpha(170f / 255f);
            }

            var flags = cell.Flags & (CellFlags.Bold | CellFlags.Italic | CellFlags.Underline |
                                      CellFlags.DoubleUnderline | CellFlags.Strikethrough);
            var isolate = cell.Rune > 0x7E || CellWidth.Of(cell.Rune) == 2 || combining is not null;
            if (isolate)
            {
                if (runStart >= 0 && scratchLength > 0)
                {
                    EmitTerminalTextRun(ui, state, scratch, scratchLength, runStart, rowHeight, runColor, runFlags);
                }

                scratchLength = 0;
                runStart = -1;
                var length = 0;
                if (cell.Rune != 0)
                {
                    var written = new Rune(cell.Rune).EncodeToUtf16(utf16);
                    utf16[..written].CopyTo(scratch);
                    length = written;
                }

                if (combining is not null)
                {
                    EnsureRenderCapacityForLine(state, length + combining.Length);
                    scratch = state.RenderChars;
                    combining.AsSpan().CopyTo(scratch.AsSpan(length));
                    length += combining.Length;
                }

                if (length > 0)
                {
                    EmitTerminalTextRun(ui, state, scratch, length, column, rowHeight, foreground, flags);
                }

                scratchLength = 0;
                continue;
            }

            if (runStart >= 0 && (foreground != runColor || flags != runFlags))
            {
                if (scratchLength > 0)
                {
                    EmitTerminalTextRun(ui, state, scratch, scratchLength, runStart, rowHeight, runColor, runFlags);
                }

                scratchLength = 0;
                runStart = -1;
            }

            if (runStart < 0)
            {
                runStart = column;
                runColor = foreground;
                runFlags = flags;
            }

            EnsureRenderCapacityForLine(state, scratchLength + 1);
            scratch = state.RenderChars;
            scratch[scratchLength++] = (char)cell.Rune;
        }

        if (runStart >= 0 && scratchLength > 0)
        {
            EmitTerminalTextRun(ui, state, scratch, scratchLength, runStart, rowHeight, runColor, runFlags);
        }
    }

    private static void EnsureRenderCapacityForLine(TerminalTabState state, int needed)
    {
        if (state.RenderChars.Length < needed)
        {
            state.EnsureRenderCapacity(needed);
        }
    }

    private static void EmitTerminalTextRun(
        Ui<Command> ui,
        TerminalTabState state,
        char[] chars,
        int length,
        int startColumn,
        float rowHeight,
        ColorF color,
        CellFlags flags)
    {
        var isBold = (flags & CellFlags.Bold) != 0;
        var isItalic = (flags & CellFlags.Italic) != 0;
        var font = (isBold, isItalic) switch
        {
            (true, true) => state.FontBoldItalic,
            (true, false) => state.FontBold,
            (false, true) => state.FontItalic,
            _ => state.FontRegular,
        };
        var renderedSize = state.FontSize * (ui.TextScale > 0f ? ui.TextScale : 1f);
        var text = ui.Text(new ReadOnlySpan<char>(chars, 0, length), id: startColumn * 2 + 1)
            .Decorative()
            .Absolute(startColumn * state.CellWidth, 0f)
            .Height(rowHeight)
            .Wrap(false)
            .Font(font)
            .FontSize(state.FontSize)
            .LineHeight(rowHeight / renderedSize)
            .TextColor(color);

        if ((flags & (CellFlags.Underline | CellFlags.DoubleUnderline)) != 0)
        {
            text = text.Underline();
        }

        if ((flags & CellFlags.Strikethrough) != 0)
        {
            text = text.Strikethrough();
        }
    }

    private static void RenderTerminalCursor(
        Ui<Command> ui,
        ForgePalette p,
        TerminalTabState state,
        in TerminalCursor cursor,
        int column,
        float rowHeight,
        int columns)
    {
        var x = column * state.CellWidth;
        if (!state.IsSurfaceFocused)
        {
            ui.Box(id: columns * 2 + 2)
                .Decorative()
                .Absolute(x + 0.5f, 0.5f)
                .Width(MathF.Max(1f, state.CellWidth - 1f))
                .Height(MathF.Max(1f, rowHeight - 1f))
                .Border(1f, p.TextPrimary);
            return;
        }

        var tint = p.TextPrimary.WithAlpha(120f / 255f);
        switch (cursor.Shape)
        {
            case CursorShape.Underline:
                ui.Box(id: columns * 2 + 2)
                    .Decorative()
                    .Absolute(x, rowHeight - 2f)
                    .Width(state.CellWidth)
                    .Height(2f)
                    .Fill(tint);
                break;
            case CursorShape.Bar:
                ui.Box(id: columns * 2 + 2)
                    .Decorative()
                    .Absolute(x, 0f)
                    .Width(2f)
                    .Height(rowHeight)
                    .Fill(tint);
                break;
            default:
                ui.Box(id: columns * 2 + 2)
                    .Decorative()
                    .Absolute(x, 0f)
                    .Width(state.CellWidth)
                    .Height(rowHeight)
                    .Fill(tint);
                break;
        }
    }

    private static void ResolveTerminalCellColors(
        ForgePalette p,
        in TerminalCell cell,
        bool reverse,
        out ColorF foreground,
        out ColorF background)
    {
        foreground = ResolveTerminalCellColor(p, cell.Foreground, foreground: true);
        background = ResolveTerminalCellColor(p, cell.Background, foreground: false);
        if (((cell.Flags & CellFlags.Inverse) != 0) ^ reverse)
        {
            (foreground, background) = (background, foreground);
        }
    }

    private static ColorF ResolveTerminalCellColor(
        ForgePalette p,
        Forge.App.Terminal.Vt.TerminalColor color,
        bool foreground)
    {
        if (color.IsDefault)
        {
            return foreground ? p.TextPrimary : p.WindowBg;
        }

        if (color.IsPalette)
        {
            var index = color.PaletteIndex;
            if (index < 16)
            {
                return TerminalColorsFor(p).Palette[index];
            }

            if (index < 232)
            {
                var cube = index - 16;
                return ColorF.FromRgb(
                    ((uint)TerminalCubeLevels[cube / 36] << 16) |
                    ((uint)TerminalCubeLevels[cube / 6 % 6] << 8) |
                    TerminalCubeLevels[cube % 6]);
            }

            var level = (byte)Math.Clamp(8 + ((index - 232) * 10), 0, 255);
            return ColorF.FromRgb(((uint)level << 16) | ((uint)level << 8) | level);
        }

        return ColorF.FromRgb(((uint)color.Red << 16) | ((uint)color.Green << 8) | color.Blue);
    }

    private static void FindSearchMatchRange(List<TerminalSearchMatch> matches, long lineBase, out int first, out int end)
    {
        var low = 0;
        var high = matches.Count;
        while (low < high)
        {
            var mid = (low + high) >> 1;
            if (matches[mid].LineBase < lineBase)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        first = low;
        end = low;
        while (end < matches.Count && matches[end].LineBase == lineBase)
        {
            end++;
        }
    }

    private static ColorF BlendOver(ColorF top, float alpha, ColorF bottom)
    {
        var inverse = 1f - alpha;
        return new ColorF(
            top.R * alpha + bottom.R * inverse,
            top.G * alpha + bottom.G * inverse,
            top.B * alpha + bottom.B * inverse,
            1f);
    }

}
