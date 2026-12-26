using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.ViewModels.Preview;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Forge.Editor.TextMate;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class FileDocumentViewModel
{
    public const long MaxFileBytes = 8L * 1024 * 1024;
    private readonly record struct FileRead(TextDocument? Document, FilePreviewViewModel? Preview, bool Missing, long TooLargeBytes);
    private LanguageSessionPool? sessions;
    private LanguageSession? session;
    private string? openWorkspace;
    private TextDocument? document;
    private ForgeEditorMirror? editorMirror;
    private AsyncRelayCommand? saveCommand;
    private CancellationTokenSource? loadCts;
    private int loadVersion;
    private CancellationTokenSource? lspCts;
    private Task lspOpening = Task.CompletedTask;
    private TaskCompletionSource? lspReady;
    private DispatcherTimer? lspStartTimer;
    private bool lspStarted;
    private int programmaticEdits;
    private bool isEditing;
    private bool wrapLines;
    private bool isSaving;
    private string editText = string.Empty;
    private LocText saveError;
    private LocText lspStatus;
    private LocText editorNotice;
    private LocText foldingNotice;
    private LocText actionNotice;
    private LocText copyError;
    private RelayCommand? toggleWrapCommand;
    private RelayCommand? toggleEditCommand;
    private RelayCommand? openExternallyCommand;
    private RelayCommand? toggleMarkdownPreviewCommand;
    private bool markdownSource;
    private FilePreviewViewModel? preview;
    private FilePreviewSettings? previewSettings;
    private Func<byte[], Bitmap?>? imageDecoder;
    private (DateTime LastWriteUtc, long Length)? diskStamp;
    private FileSystemWatcher? externalWatcher;
    private CancellationTokenSource? externalCheckCts;
    private int externalCheckVersion;
    private bool hasExternalChange;
    private AsyncRelayCommand? reloadExternalCommand;
    private RelayCommand? dismissExternalChangeCommand;

    public string? Workspace { get; set; }

    /// <summary>
    /// True for the reusable preview tab: the next file opened without "in new tab" replaces it, and its language server
    /// loads on display like any other tab's. The first edit or semantic question turns it into a pinned tab.
    /// </summary>
    internal bool IsPreviewTab { get; set; }

    /// <summary>Raised when a preview tab's first edit or semantic action turns it into a pinned tab.</summary>
    internal event EventHandler? PinPreviewTabRequested;

    /// <summary>Raised once the server of the attached document is connected and its diagnostics/semantic/inlay loops are wired.</summary>
    internal event EventHandler? EditorLspAttached;

    /// <summary>The live editor options the view's toolbar and context menu bind to (compiled bindings need a property on the view model).</summary>
    public static EditorSettings EditorSettings => EditorSettings.Current;

    public Task LspOpening => lspOpening;
    public bool HasDocument => document is not null;
    internal TextDocument? EditorDocument => document;
    internal ForgeEditorMirror? EditorMirror => editorMirror;
    public bool IsEditorFaulted => editorMirror?.IsFaulted ?? false;
    internal GrammarRegistry? Grammars => grammars;
    private string CurrentText => document is { } current ? current.Snapshot.GetText() : editText;
    public bool IsDirty => IsEditorFaulted || (document?.IsDirty ?? false);
    public bool CanSave => document is not null && IsDirty && !isSaving && !IsEditorFaulted;
    public string NewLineText => document?.FileFormat?.LineEnding switch
    {
        LineEnding.CrLf => "\r\n",
        LineEnding.Cr => "\r",
        _ => "\n",
    };

    public bool WrapLines
    {
        get => wrapLines;
        set => Set(ref wrapLines, value);
    }

    public bool IsEditing
    {
        get => isEditing;
        set
        {
            if (value && document is null)
            {
                OnPropertyChanged();
                return;
            }

            Set(ref isEditing, value);
        }
    }

    public string EditText
    {
        get => CurrentText;
        set => ApplyEdit(value ?? string.Empty);
    }

    public bool IsSaving
    {
        get => isSaving;
        private set
        {
            if (Set(ref isSaving, value))
            {
                NotifyDirty();
            }
        }
    }

    public string? SaveError => saveError.IsEmpty ? null : saveError.Resolve();
    public bool HasSaveError => !saveError.IsEmpty;
    public string? LspStatus => lspStatus.IsEmpty ? null : lspStatus.Resolve();
    public bool HasLspStatus => !lspStatus.IsEmpty;
    public string? EditorNotice => editorNotice.IsEmpty ? null : editorNotice.Resolve();
    public bool HasEditorNotice => !editorNotice.IsEmpty;
    public string? FoldingNotice => foldingNotice.IsEmpty ? null : foldingNotice.Resolve();
    public bool HasFoldingNotice => !foldingNotice.IsEmpty;
    public string? EditorActionNotice => actionNotice.IsEmpty ? null : actionNotice.Resolve();
    public bool HasEditorActionNotice => !actionNotice.IsEmpty;
    public string? CopyError => copyError.IsEmpty ? null : copyError.Resolve();
    public bool HasCopyError => !copyError.IsEmpty;
    public bool HasExternalChange => hasExternalChange;
    public string ExternalChangeBanner => InspectorStrings.FilesExternalChangeBanner;
    public AsyncRelayCommand ReloadExternalCommand => reloadExternalCommand ??= new AsyncRelayCommand(
        ReloadFromDiskAsync,
        () => document is not null && !isSaving,
        exception => AppLogs.File.ZLogWarning($"reloading externally changed file failed: {exception.Message}"));
    public RelayCommand DismissExternalChangeCommand => dismissExternalChangeCommand ??= new RelayCommand(() =>
    {
        diskStamp = ReadDiskStamp(path);
        SetExternalChange(false);
    });
    public RelayCommand ToggleWrapCommand => toggleWrapCommand ??= new RelayCommand(() => WrapLines = !WrapLines);
    public RelayCommand ToggleEditCommand => toggleEditCommand ??= new RelayCommand(() => IsEditing = !IsEditing);
    public AsyncRelayCommand SaveCommand => saveCommand ??= new AsyncRelayCommand(
        SaveCoreAsync,
        () => CanSave,
        exception =>
        {
            AppLogs.File.ZLogError(exception, $"save failed");
            SetSaveError(InspectorStrings.FilesSaveFailedText(LocText.Literal(exception.Message)));
        });

    /// <summary>
    /// <paramref name="imageDecoder"/> gates the bitmap decoding of the image and notebook previews (the real Avalonia
    /// decoder by default) so a decoder-less host can skip decoding; <paramref name="previewSettings"/> pins the preview
    /// limits instead of the ambient <see cref="FilePreviewSettings.Current"/>.
    /// </summary>
    public static FileDocumentViewModel Create(
        GrammarRegistry? grammars = null,
        LanguageSessionPool? sessions = null,
        Func<byte[], Bitmap?>? imageDecoder = null,
        FilePreviewSettings? previewSettings = null) =>
        new(grammars) { sessions = sessions, imageDecoder = imageDecoder, previewSettings = previewSettings };

    public async Task LoadAsync(string filePath, CancellationToken ct, bool discardEdits = false)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        if (isSaving)
        {
            SetSaveError(InspectorStrings.FilesBusyText());
            return;
        }

        if (IsDirty && !discardEdits)
        {
            SetError(InspectorStrings.FilesUnsavedText());
            return;
        }

        loadCts?.Cancel();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        loadCts = cts;
        var version = ++loadVersion;
        var token = cts.Token;
        try
        {
            var full = System.IO.Path.GetFullPath(filePath);
            await ReleaseCoreAsync().ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (!string.Equals(path, full, StringComparison.Ordinal))
            {
                markdownSource = false;
            }

            Path = full;
            fileName = System.IO.Path.GetFileName(full);
            OnPropertyChanged(nameof(TabTitle));
            OnPropertyChanged(nameof(ExternalOpenLabel));
            OnPropertyChanged(nameof(IsHtmlDocument));
            SetError(default);
            SetSaveError(default);
            SetLspStatus(default);
            ReportEditorNotice(default);
            IsLoading = true;
            var read = await Task.Run(() => ReadFileAsync(full, token), token).ConfigureAwait(true);
            try
            {
                token.ThrowIfCancellationRequested();
                if (read.Missing)
                {
                    SetError(InspectorStrings.FileMissing(filePath));
                    return;
                }

                if (read.Preview is not null)
                {
                    AttachPreview(read.Preview);
                    return;
                }

                if (read.Document is null)
                {
                    SetError(InspectorStrings.FileTooLarge(read.TooLargeBytes));
                    return;
                }

                AttachDocument(read.Document);
            }
            finally
            {
                // A preview that lost the race (cancellation or a superseded load) must not keep its bitmaps.
                if (read.Preview is not null && !ReferenceEquals(preview, read.Preview))
                {
                    read.Preview.Release();
                }
            }
        }
        catch (OperationCanceledException) when (version != loadVersion && !ct.IsCancellationRequested)
        {
            // The newer load owns the state.
        }
        catch (Exception exception) when (version != loadVersion && exception is not OperationCanceledException)
        {
            AppLogs.File.ZLogWarning($"superseded load failed: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogs.File.ZLogWarning($"load failed: {exception.Message}");
            SetError(LocText.Literal(exception.Message));
        }
        finally
        {
            if (version == loadVersion)
            {
                IsLoading = false;
            }

            if (ReferenceEquals(loadCts, cts))
            {
                loadCts = null;
            }
        }
    }

    public async Task ReleaseDocumentAsync()
    {
        loadCts?.Cancel();
        loadVersion++;
        IsLoading = false;
        await ReleaseCoreAsync().ConfigureAwait(true);
    }

    private async Task ReleaseCoreAsync()
    {
        externalCheckVersion++;
        StopExternalWatcher();
        SetExternalChange(false);
        diskStamp = null;
        EndEditorLsp(clearCache: true);
        CancelLsp();
        var oldPreview = preview;
        if (oldPreview is not null)
        {
            preview = null;
            OnPropertyChanged(nameof(Preview));
            OnPropertyChanged(nameof(HasPreview));
            oldPreview.Release();
        }

        var doc = document;
        if (doc is null)
        {
            return;
        }

        var pool = sessions;
        var workspace = openWorkspace;
        document = null;
        editorMirror?.Dispose();
        editorMirror = null;
        OnPropertyChanged(nameof(IsEditorFaulted));
        SetSession(null);
        openWorkspace = null;
        isEditing = false;
        editText = string.Empty;
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(EditText));
        OnPropertyChanged(nameof(HasDocument));
        NotifyMarkdownMode();
        OnPropertyChanged(nameof(EditorDocument));
        NotifyDirty();
        if (pool is not null && workspace is not null)
        {
            await CloseInPoolAsync(pool, workspace, doc).ConfigureAwait(true);
        }
    }

    private async Task<FileRead> ReadFileAsync(string full, CancellationToken ct)
    {
        var info = new FileInfo(full);
        if (!info.Exists)
        {
            return new FileRead(null, null, true, 0);
        }

        // The kind decides before anything is read as text: a preview kind returns here, text and binary fall through.
        var firstBytes = ReadFirstBytes(full);
        switch (FilePreviewClassifier.Classify(full, firstBytes))
        {
            case FilePreviewKind.Lfs:
                return new FileRead(null, PlaceholderFilePreviewViewModel.ForLfs(full, info.Length, firstBytes), false, 0);
            case FilePreviewKind.Image:
                return ReadImagePreview(full, info);
            case FilePreviewKind.Text when FilePreviewClassifier.IsSvgExtension(full):
                return ReadImagePreview(full, info);
            case FilePreviewKind.Table:
                return new FileRead(
                    null,
                    TableFilePreviewViewModel.Build(
                        full,
                        info.Length,
                        PreviewSettings.PreviewRows,
                        FilePreviewClassifier.TableSeparator(full),
                        PreviewSettings.TableCharWidth,
                        ct),
                    false,
                    0);
            case FilePreviewKind.Notebook:
                return new FileRead(
                    null,
                    NotebookFilePreviewViewModel.Build(full, info.Length, PreviewSettings.NotebookOutputChars, imageDecoder, ct),
                    false,
                    0);
            case FilePreviewKind.Pdf:
                return new FileRead(null, PlaceholderFilePreviewViewModel.ForPdf(full, info.Length), false, 0);
        }

        if (info.Length > MaxFileBytes)
        {
            return new FileRead(null, null, false, info.Length);
        }

        try
        {
            var loaded = await TextDocument.LoadAsync(full, ct).ConfigureAwait(false);
            return new FileRead(loaded, null, false, 0);
        }
        catch (NotSupportedException)
        {
            return new FileRead(null, PlaceholderFilePreviewViewModel.ForBinary(full, info.Length), false, 0);
        }
    }

    /// <summary>The first bytes of a file, enough for the LFS pointer marker; empty when the peek failed.</summary>
    private static byte[] ReadFirstBytes(string full)
    {
        try
        {
            using var stream = new FileStream(
                full,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan);
            var count = (int)Math.Min(FilePreviewClassifier.PeekBytes, stream.Length);
            var buffer = new byte[count];
            stream.ReadExactly(buffer);
            return buffer;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Classification falls back to the extension; the text path will surface the error if it persists.
            AppLogs.File.ZLogWarning($"peek failed: {exception.Message}");
            return [];
        }
    }

    private FileRead ReadImagePreview(string full, FileInfo info)
    {
        var limit = PreviewSettings.PreviewImageBytes;
        if (info.Length > limit)
        {
            return new FileRead(null, PlaceholderFilePreviewViewModel.ForImageTooLarge(full, info.Length, limit), false, 0);
        }

        return new FileRead(null, ImageFilePreviewViewModel.Build(full, info.Length, imageDecoder), false, 0);
    }

    /// <summary>The live preview limits: the instance pinned by <see cref="Create"/>, or the ambient projection.</summary>
    private FilePreviewSettings PreviewSettings => previewSettings ?? FilePreviewSettings.Current;

    /// <summary>The read-only preview of the current file, or null while the editor document is open.</summary>
    public FilePreviewViewModel? Preview => preview;

    public bool HasPreview => preview is not null;

    /// <summary>
    /// The toolbar's permanently visible open-externally button: hands the current file to the OS default program for
    /// any loaded file, preview or editor document alike.
    /// </summary>
    public RelayCommand OpenExternallyCommand => openExternallyCommand ??= new RelayCommand(OpenExternally);

    /// <summary>
    /// What the toolbar's open button says for the current file. A page is not rendered inside the panel — the editor shows
    /// its source — so for an <c>.html</c> file the same button reads "open in browser", the default program for a page.
    /// Read on every access, so a language switch and a new file both land.
    /// </summary>
    public string ExternalOpenLabel =>
IsHtmlDocument ? PreviewStrings.FilesPreviewOpenInBrowser : PreviewStrings.FilesPreviewOpenExternal;

    /// <summary>
    /// Re-raises every text this document resolves in the current language — the tab title, the toolbar's open label, the
    /// error and notice lines and the preview's own captions — after a language switch. The document never subscribes to
    /// <see cref="Loc.LanguageChanged"/> itself (a strong reference from the process-wide table would keep a closed tab
    /// alive); its view does, for as long as it is on screen, and calls this.
    /// </summary>
    internal void RefreshText()
    {
        OnPropertyChanged(nameof(TabTitle));
        OnPropertyChanged(nameof(ExternalOpenLabel));
        OnPropertyChanged(nameof(MarkdownToggleLabel));
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(SaveError));
        OnPropertyChanged(nameof(LspStatus));
        OnPropertyChanged(nameof(LspBanner));
        OnPropertyChanged(nameof(EditorNotice));
        OnPropertyChanged(nameof(FoldingNotice));
        OnPropertyChanged(nameof(EditorActionNotice));
        OnPropertyChanged(nameof(CopyError));
        OnPropertyChanged(nameof(ExternalChangeBanner));
        preview?.RefreshText();
    }

    /// <summary>A loaded Markdown file: it opens rendered, and the toolbar switches it to the source editor and back.</summary>
    public bool IsMarkdownFile => document is not null && FileDiffViewModel.IsMarkdownPath(path);

    public bool IsMarkdownPreview => IsMarkdownFile && !markdownSource;

    public bool IsSourceVisible => document is not null && !IsMarkdownPreview;

    /// <summary>The text the rendered view shows: the document as it stands, read when the preview is shown or the file reloads.</summary>
    public string MarkdownText => IsMarkdownPreview ? CurrentText : string.Empty;

    /// <summary>The toolbar button's label: it names the mode the click switches to.</summary>
    public string MarkdownToggleLabel => IsMarkdownPreview ? DiffStrings.ChangesDiffSource : DiffStrings.ChangesDiffPreview;

    public RelayCommand ToggleMarkdownPreviewCommand => toggleMarkdownPreviewCommand ??= new RelayCommand(() =>
    {
        markdownSource = !markdownSource;
        NotifyMarkdownMode();
    });

    private void NotifyMarkdownMode()
    {
        OnPropertyChanged(nameof(IsMarkdownFile));
        OnPropertyChanged(nameof(IsMarkdownPreview));
        OnPropertyChanged(nameof(IsSourceVisible));
        OnPropertyChanged(nameof(MarkdownText));
        OnPropertyChanged(nameof(MarkdownToggleLabel));
    }

    /// <summary>Whether the current file is a page: opened as editable source, handed to the browser in one click.</summary>
    public bool IsHtmlDocument =>
        path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);

    private void OpenExternally()
    {
        if (path.Length == 0)
        {
            return;
        }

        if (PreviewOpener.TryOpen(path) is { } failure)
        {
            ReportEditorActionNotice(failure);
        }
    }

    private void AttachPreview(FilePreviewViewModel value)
    {
        preview = value;
        // The preview is built long after the document was configured with its store and session, so the region surface is
        // wired here: a preview attached without it would offer no comment on any picture, table or notebook.
        value.ConfigureRegionReview(reviewServices, PinnedReviewOwner ?? ReviewOwner);
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(HasPreview));
    }

    private static bool IsLspFailure(Exception exception) =>
        exception is LspProtocolException or LanguageServerCrashedException or LanguageServerNotFoundException
            or IOException or InvalidOperationException;

    private static async Task CloseInPoolAsync(LanguageSessionPool pool, string workspace, TextDocument doc)
    {
        try
        {
            await pool.CloseDocumentAsync(workspace, doc).ConfigureAwait(true);
        }
        catch (Exception exception) when (IsLspFailure(exception) || exception is OperationCanceledException)
        {
            AppLogs.File.ZLogWarning($"closing the document in the language server failed: {exception.Message}");
        }
    }

    private void CancelLsp()
    {
        StopDiagnosticsPull();
        CancelLspStartTimer();
        var ready = lspReady;
        lspReady = null;
        ready?.TrySetCanceled();
        var cts = lspCts;
        lspCts = null;
        if (cts is null)
        {
            return;
        }

        cts.Cancel();
    }

    private void AttachDocument(TextDocument doc)
    {
        document = doc;
        // CurrentText reads from document.Snapshot while a document is attached; keeping editText empty avoids pinning
        // an extra full-file UTF-16 copy alongside the rope and AvaloniaEdit mirror.
        editText = string.Empty;
        isEditing = true;
        WrapLines = EditorSettings.Current.WordWrap;
        ReportEditorActionNotice(default);
        ReportFoldingNotice(default);
        editorMirror?.Dispose();
        editorMirror = new ForgeEditorMirror(this, doc);
        externalCheckVersion++;
        diskStamp = ReadDiskStamp(doc.Path ?? path);
        SetExternalChange(false);
        StartExternalWatcher(doc.Path ?? path, doc);

        // Reset the language state before anything tells the view the document is bound: a view that is already attached
        // answers EditorDocument by rebinding and starting the editor LSP for the new document, and that needs lspReady.
        var pool = sessions;
        var workspace = Workspace;
        CancelLsp();
        openWorkspace = string.IsNullOrEmpty(workspace) ? null : workspace;
        lspStarted = false;
        lspOpening = Task.CompletedTask;
        lspReady = pool is not null && openWorkspace is not null
            ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;

        OnPropertyChanged(nameof(IsEditorFaulted));
        OnPropertyChanged(nameof(EditText));
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(NewLineText));
        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(EditorDocument));
        NotifyMarkdownMode();
        NotifyDirty();

        // The session starts once the document is on screen (the view's activation quiet period), not when the document
        // attaches: restored and background tabs have no view and must not launch a server.
        UpdateLspBanner(null);
    }

    /// <summary>
    /// Starts the language server for the attached document, at most once per document: a displayed tab calls this after its
    /// activation quiet period, and an edit or semantic action asks for it without waiting.
    /// </summary>
    internal void StartEditorLsp()
    {
        if (lspStarted || lspReady is null || document is not { } doc || sessions is not { } pool ||
            string.IsNullOrEmpty(openWorkspace))
        {
            return;
        }

        lspStarted = true;
        CancelLspStartTimer();
        var cts = new CancellationTokenSource();
        lspCts = cts;
        lspOpening = OpenInLspAsync(pool, openWorkspace, doc, cts, lspReady);
    }

    /// <summary>
    /// The user edited the document or asked an explicit semantic question: a preview tab becomes a pinned tab and the
    /// server starts now instead of after the activation quiet period.
    /// </summary>
    internal void StartEditorLspForUserAction()
    {
        PinPreviewTab();
        StartEditorLsp();
    }

    /// <summary>The awaited form for a view gesture that checks a capability before its request (F2, workspace symbols).</summary>
    internal async Task StartEditorLspForUserActionAsync(CancellationToken ct)
    {
        StartEditorLspForUserAction();
        try
        {
            await lspOpening.WaitAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void PinPreviewTab()
    {
        if (!IsPreviewTab)
        {
            return;
        }

        IsPreviewTab = false;
        PinPreviewTabRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Quiet period after a pinned tab reaches the screen before its server starts, so switching through tabs starts none of the ones passed through.</summary>
    private static readonly TimeSpan ActivationStartDelay = TimeSpan.FromMilliseconds(300);

    private void ScheduleLspStart()
    {
        CancelLspStartTimer();
        if (lspStarted || document is null || lspReady is null)
        {
            return;
        }

        var timer = new DispatcherTimer { Interval = ActivationStartDelay };
        timer.Tick += OnLspStartTimerTick;
        lspStartTimer = timer;
        timer.Start();
    }

    private void OnLspStartTimerTick(object? sender, EventArgs e)
    {
        CancelLspStartTimer();
        StartEditorLsp();
    }

    private void CancelLspStartTimer()
    {
        if (lspStartTimer is { } timer)
        {
            lspStartTimer = null;
            timer.Stop();
            timer.Tick -= OnLspStartTimerTick;
        }
    }

    /// <summary>Follows the session's state, so a server that gives up after the file was opened updates the banner and the status line too.</summary>
    private void SetSession(LanguageSession? value)
    {
        if (ReferenceEquals(session, value))
        {
            return;
        }

        if (session is { } old)
        {
            old.StateChanged -= OnSessionStateChanged;
        }

        session = value;
        if (value is not null)
        {
            value.StateChanged += OnSessionStateChanged;
        }
    }

    private void OnSessionStateChanged(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (session is { } active && ReferenceEquals(active, sender))
            {
                SetLspStatus(StatusFor(active));
                UpdateLspBanner(active);
                if (active.State == LanguageSessionState.Running)
                {
                    ResumeLspLoopsAfterRecovery(active);
                }
            }
        });

    private async Task OpenInLspAsync(
        LanguageSessionPool pool,
        string workspace,
        TextDocument doc,
        CancellationTokenSource cts,
        TaskCompletionSource ready)
    {
        var ct = cts.Token;
        try
        {
            var opened = await pool.OpenDocumentAsync(workspace, doc, ct).ConfigureAwait(true);
            if (!ReferenceEquals(document, doc))
            {
                await CloseInPoolAsync(pool, workspace, doc).ConfigureAwait(true);
                return;
            }

            SetSession(opened);
            SetLspStatus(StatusFor(opened));
            UpdateLspBanner(opened);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CloseInPoolAsync(pool, workspace, doc).ConfigureAwait(true);
        }
        catch (Exception exception) when (IsLspFailure(exception))
        {
            AppLogs.File.ZLogWarning($"language server unavailable: {exception.Message}");
            if (ReferenceEquals(document, doc))
            {
                SetSession(null);
                SetLspStatus(InspectorStrings.FilesLspUnavailableText(LocText.Literal(exception.Message)));
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.File.ZLogWarning($"unexpected language server open failure: {exception.Message}");
            if (ReferenceEquals(document, doc))
            {
                SetSession(null);
                SetLspStatus(InspectorStrings.FilesLspUnavailableText(LocText.Literal(exception.Message)));
            }
        }
        finally
        {
            if (ReferenceEquals(lspCts, cts))
            {
                lspCts = null;
            }

            cts.Dispose();
            ready.TrySetResult();
        }
    }

    /// <summary>
    /// The line under the editor: why no server runs, or which already-installed server serves this file. A server the
    /// user configured is not announced — it is what they asked for — while a discovered one is, so a feature that
    /// suddenly works has a visible reason.
    /// </summary>
    private static LocText StatusFor(LanguageSession? opened)
    {
        if (opened is { State: LanguageSessionState.Unavailable })
        {
            return InspectorStrings.FilesLspStoppedText();
        }

        // The session knows which server it really runs: after a fallback that is not the one the language table names.
        if (opened?.Options.ServerOrigin is not { } origin)
        {
            return default;
        }

        return InspectorStrings.FilesLspServerText(            LocText.Literal(ServerName(opened.Launch.Command, opened.Launch.Arguments ?? [])),             LocText.Literal(origin));
    }

    /// <summary>
    /// What to call the server: a launcher hides the real one (<c>dotnet Microsoft.CodeAnalysis.LanguageServer.dll</c> and
    /// <c>node jsonServerMain.js</c> both read as "dotnet"/"node"), so the launched file names the server.
    /// </summary>
    private static string ServerName(string serverCommand, IReadOnlyList<string> arguments)
    {
        var command = System.IO.Path.GetFileName(serverCommand);
        if (arguments.Count == 0 || command is not ("dotnet" or "dotnet.exe" or "node" or "node.exe"))
        {
            return command;
        }

        var launched = System.IO.Path.GetFileName(arguments[0]);
        return launched.Length == 0 ? command : launched;
    }

    private void ApplyEdit(string value)
    {
        var doc = document;
        var old = CurrentText;
        if (doc is null || string.Equals(old, value, StringComparison.Ordinal))
        {
            return;
        }

        var max = Math.Min(old.Length, value.Length);
        var prefix = 0;
        while (prefix < max && old[prefix] == value[prefix])
        {
            prefix++;
        }

        if (prefix > 0 && char.IsHighSurrogate(old[prefix - 1]))
        {
            prefix--;
        }

        var suffix = 0;
        var limit = max - prefix;
        while (suffix < limit && old[old.Length - 1 - suffix] == value[value.Length - 1 - suffix])
        {
            suffix++;
        }

        if (suffix > 0 && char.IsLowSurrogate(old[old.Length - suffix]))
        {
            suffix--;
        }

        editText = string.Empty;
        doc.ApplyChange(new TextChange(prefix, old.Length - prefix - suffix, value.Substring(prefix, value.Length - prefix - suffix)));
        OnPropertyChanged(nameof(EditText));
        NotifyDirty();
    }

    private async Task SaveCoreAsync(CancellationToken ct)
    {
        var doc = document;
        if (doc is null || isSaving)
        {
            return;
        }

        if (IsEditorFaulted)
        {
            SetSaveError(InspectorStrings.FilesEditorDesyncedText());
            return;
        }

        SetSaveError(default);
        IsSaving = true;
        try
        {
            try
            {
                await Task.Run(() => doc.SaveAsync(null, ct).AsTask(), ct).ConfigureAwait(true);
                externalCheckVersion++;
                diskStamp = ReadDiskStamp(doc.Path ?? path);
                SetExternalChange(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                AppLogs.File.ZLogError(exception, $"save failed");
                SetSaveError(InspectorStrings.FilesSaveFailedText(LocText.Literal(exception.Message)));
                return;
            }

            if (ReferenceEquals(document, doc) && session is { } active)
            {
                try
                {
                    await active.SaveAsync(doc, ct).ConfigureAwait(true);
                }
                catch (Exception exception) when (IsLspFailure(exception))
                {
                    AppLogs.File.ZLogWarning($"language server save notification failed: {exception.Message}");
                    SetLspStatus(InspectorStrings.FilesLspUnavailableText(LocText.Literal(exception.Message)));
                }
            }
        }
        finally
        {
            IsSaving = false;
        }
    }

    public string GetLinesText(int firstLine, int lastLine)
    {
        if (document is { Snapshot: { } snapshot })
        {
            var lines = snapshot.Lines;
            var totalLines = lines.LineCount;
            if (totalLines == 0 || firstLine > totalLines || lastLine < firstLine)
            {
                return string.Empty;
            }

            var startIdx = Math.Max(0, firstLine - 1);
            var endIdx = Math.Min(totalLines - 1, lastLine - 1);
            var start = lines.GetLineStart(startIdx);
            var end = endIdx >= totalLines - 1 ? snapshot.Length : lines.GetLineEndIncludingBreak(endIdx);
            return end > start ? snapshot.GetText(start, end - start) : string.Empty;
        }

        var text = CurrentText;
        var line = 1;
        var textStart = firstLine <= 1 ? 0 : -1;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is not ('\n' or '\r'))
            {
                continue;
            }

            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                i++;
            }

            if (line == lastLine)
            {
                return textStart < 0 ? string.Empty : text.Substring(textStart, i + 1 - textStart);
            }

            line++;
            if (line == firstLine)
            {
                textStart = i + 1;
            }
        }

        return textStart < 0 ? string.Empty : text.Substring(textStart);
    }

    internal void NotifyDocumentEdited()
    {
        NotifyDirty();
        // Text that arrives from outside (a disk reload) runs under programmaticEdits and is no reason to pin or start
        // anything: a user edit pins a preview tab and starts its server without the activation quiet period.
        if (programmaticEdits == 0)
        {
            StartEditorLspForUserAction();
        }
    }

    /// <summary>Stops watching the file on disk (e.g. before trashing/removing its workspace directory on Windows).</summary>
    internal void SuspendExternalWatcher() => StopExternalWatcher();

    /// <summary>
    /// Checks whether the open file changed on disk outside Forge (for example via an Agent <c>edit</c>/<c>write</c> tool or
    /// git). Clean buffers update in place (preserving the bridge and sending <c>didChange</c> to LSP); dirty buffers keep
    /// local edits and surface a reload banner.
    /// </summary>
    internal async Task CheckExternalChangeAsync(CancellationToken ct = default)
    {
        if (document is not { } doc || editorMirror is not { IsFaulted: false } mirror || isSaving || string.IsNullOrEmpty(path))
        {
            return;
        }

        var full = doc.Path ?? path;
        var currentStamp = ReadDiskStamp(full);
        if (currentStamp is null || currentStamp == diskStamp)
        {
            return;
        }

        if (currentStamp.Value.Length > MaxFileBytes)
        {
            diskStamp = currentStamp;
            if (IsDirty)
            {
                SetExternalChange(true);
            }

            return;
        }

        var checkVersion = ++externalCheckVersion;
        TextFileData read;
        try
        {
            read = await Task.Run(() => TextFileCodec.ReadAsync(full, ct).AsTask(), ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.File.ZLogWarning($"reading external change for '{full}' failed: {exception.Message}");
            return;
        }

        if (checkVersion != externalCheckVersion || !ReferenceEquals(document, doc) || !ReferenceEquals(editorMirror, mirror) ||
            isSaving || IsEditorFaulted || read.IsBinary)
        {
            return;
        }

        var latestStamp = ReadDiskStamp(full) ?? currentStamp;
        var existing = doc.Snapshot.GetText();
        if (string.Equals(existing, read.Text, StringComparison.Ordinal))
        {
            diskStamp = latestStamp;
            SetExternalChange(false);
            return;
        }

        if (IsDirty)
        {
            SetExternalChange(true);
            return;
        }

        ApplyExternalText(doc, mirror, read.Text, read.Format, latestStamp);
    }

    private async Task ReloadFromDiskAsync(CancellationToken ct)
    {
        if (document is not { } doc || editorMirror is not { IsFaulted: false } mirror || isSaving || string.IsNullOrEmpty(path))
        {
            return;
        }

        var full = doc.Path ?? path;
        var stamp = ReadDiskStamp(full);
        if (stamp is { Length: > MaxFileBytes } oversized)
        {
            ReportEditorActionNotice(InspectorStrings.FileTooLarge(oversized.Length));
            return;
        }

        var checkVersion = ++externalCheckVersion;
        TextFileData read;
        try
        {
            read = await Task.Run(() => TextFileCodec.ReadAsync(full, ct).AsTask(), ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ReportEditorActionNotice(LocText.Literal(exception.Message));
            return;
        }

        if (checkVersion != externalCheckVersion || !ReferenceEquals(document, doc) || !ReferenceEquals(editorMirror, mirror) || isSaving)
        {
            return;
        }

        if (read.IsBinary)
        {
            await LoadAsync(full, ct, discardEdits: true).ConfigureAwait(true);
            return;
        }

        ApplyExternalText(doc, mirror, read.Text, read.Format, ReadDiskStamp(full) ?? stamp);
    }

    private void ApplyExternalText(
        TextDocument doc,
        ForgeEditorMirror mirror,
        string newText,
        TextFileFormat format,
        (DateTime LastWriteUtc, long Length)? newStamp)
    {
        var oldText = doc.Snapshot.GetText();
        var (prefix, removed, inserted) = DiffMinimalRange(oldText, newText);
        if (removed > 0 || inserted.Length > 0)
        {
            // A disk reload is not the user editing: it must not start a language server or pin a preview tab.
            programmaticEdits++;
            try
            {
                mirror.Document.Replace(prefix, removed, inserted);
            }
            finally
            {
                programmaticEdits--;
            }
        }

        doc.FileFormat = format;
        doc.MarkSaved();
        editText = string.Empty;
        diskStamp = newStamp;
        SetExternalChange(false);
        OnPropertyChanged(nameof(NewLineText));
        OnPropertyChanged(nameof(EditText));
        OnPropertyChanged(nameof(MarkdownText));
        NotifyDirty();
    }

    private static (int Offset, int Removed, string Inserted) DiffMinimalRange(string oldText, string newText)
    {
        var max = Math.Min(oldText.Length, newText.Length);
        var prefix = 0;
        while (prefix < max && oldText[prefix] == newText[prefix])
        {
            prefix++;
        }

        if (prefix > 0 && char.IsHighSurrogate(oldText[prefix - 1]))
        {
            prefix--;
        }

        var suffix = 0;
        var limit = max - prefix;
        while (suffix < limit && oldText[oldText.Length - 1 - suffix] == newText[newText.Length - 1 - suffix])
        {
            suffix++;
        }

        if (suffix > 0 && char.IsLowSurrogate(oldText[oldText.Length - suffix]))
        {
            suffix--;
        }

        return (prefix, oldText.Length - prefix - suffix, newText.Substring(prefix, newText.Length - prefix - suffix));
    }

    private void StartExternalWatcher(string filePath, TextDocument doc)
    {
        StopExternalWatcher();
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        var directory = System.IO.Path.GetDirectoryName(filePath);
        var name = System.IO.Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(name) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(directory, name)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
            };
            void Schedule() => Avalonia.Threading.Dispatcher.UIThread.Post(() => ScheduleExternalCheck(doc));
            watcher.Changed += (_, _) => Schedule();
            watcher.Created += (_, _) => Schedule();
            watcher.Renamed += (_, _) => Schedule();
            watcher.EnableRaisingEvents = true;
            externalWatcher = watcher;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            // Watching is a best-effort accelerator; re-attaching the tab still runs CheckExternalChangeAsync.
            AppLogs.File.ZLogWarning($"watching '{filePath}' for external changes failed: {exception.Message}");
        }
    }

    private void ScheduleExternalCheck(TextDocument doc)
    {
        if (!ReferenceEquals(document, doc) || isSaving)
        {
            return;
        }

        var previous = externalCheckCts;
        var next = new CancellationTokenSource();
        externalCheckCts = next;
        previous?.Cancel();
        _ = RunExternalCheckAfterDelayAsync(doc, next);
    }

    private async Task RunExternalCheckAfterDelayAsync(TextDocument doc, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(200, cts.Token).ConfigureAwait(true);
            if (!cts.IsCancellationRequested && ReferenceEquals(document, doc))
            {
                await CheckExternalChangeAsync(cts.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(externalCheckCts, cts))
            {
                externalCheckCts = null;
            }

            cts.Dispose();
        }
    }

    private void StopExternalWatcher()
    {
        var watcher = externalWatcher;
        externalWatcher = null;
        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }

        var cts = externalCheckCts;
        externalCheckCts = null;
        cts?.Cancel();
    }

    private void SetExternalChange(bool value)
    {
        if (Set(ref hasExternalChange, value, nameof(HasExternalChange)))
        {
            reloadExternalCommand?.NotifyCanExecuteChanged();
        }
    }

    private static (DateTime LastWriteUtc, long Length)? ReadDiskStamp(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(filePath);
            return info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal void ReportEditorFault(LocText notice)
    {
        ReportEditorNotice(notice);
        OnPropertyChanged(nameof(IsEditorFaulted));
        NotifyDirty();
    }

    internal void ReportEditorNotice(LocText notice)
    {
        editorNotice = notice;
        OnPropertyChanged(nameof(EditorNotice));
        OnPropertyChanged(nameof(HasEditorNotice));
    }

    /// <summary>Folding's own line: a size cap here must not overwrite the syntax-highlighting notice.</summary>
    internal void ReportFoldingNotice(LocText notice)
    {
        foldingNotice = notice;
        OnPropertyChanged(nameof(FoldingNotice));
        OnPropertyChanged(nameof(HasFoldingNotice));
    }

    /// <summary>A transient result of an editor action (a link that could not be opened).</summary>
    internal void ReportEditorActionNotice(LocText notice)
    {
        actionNotice = notice;
        OnPropertyChanged(nameof(EditorActionNotice));
        OnPropertyChanged(nameof(HasEditorActionNotice));
    }

    public void ReportCopyError(string message)
    {
        copyError = message.Length == 0 ? default : InspectorStrings.FilesCopyFailedText(LocText.Literal(message));
        OnPropertyChanged(nameof(CopyError));
        OnPropertyChanged(nameof(HasCopyError));
    }

    private void SetSaveError(LocText value)
    {
        saveError = value;
        OnPropertyChanged(nameof(SaveError));
        OnPropertyChanged(nameof(HasSaveError));

        // The editor's own banner is the record; the toast is what reaches a user whose focus is on another panel or window.
        if (!value.IsEmpty)
        {
            NotificationCenter.Current?.Notify(
                NotificationLevel.Error,
                NotificationsStrings.NotificationsTitleSaveFailedText(),
                value,
                "save-failed:" + path);
        }
    }

    private void SetLspStatus(LocText value)
    {
        lspStatus = value;
        editorLspNotice = false;
        OnPropertyChanged(nameof(LspStatus));
        OnPropertyChanged(nameof(HasLspStatus));
    }

    private void NotifyDirty()
    {
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(TabTitle));
        saveCommand?.NotifyCanExecuteChanged();
    }

}
