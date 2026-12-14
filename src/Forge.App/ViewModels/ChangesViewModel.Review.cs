using System.Diagnostics;
using Avalonia.Threading;
using Forge.App.Changes;
using Forge.App.Localization;
using Forge.App.ViewModels.Preview;
using Forge.App.Review;
using Forge.Workspace;
using Forge.App.Logging;
using Forge.App.Notifications;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// One step of the reviewer's suggested reading order in the changes view: the file and the reviewer's one line saying why a
/// reader should start there. Clicking it selects that file, whose own diff is where its review lives.
/// </summary>
internal sealed class ChangesReviewGuideStepViewModel : ObservableObject
{
    private readonly Action<string> open;

    public ChangesReviewGuideStepViewModel(int position, string path, string why, Action<string> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        Position = position;
        Path = path;
        Why = why;
        this.open = open;
        OpenCommand = new RelayCommand(() => this.open(Path));
    }

    /// <summary>Where this step sits in the order, from 1.</summary>
    public int Position { get; }

    /// <summary>The workspace-relative file the reviewer pointed at.</summary>
    public string Path { get; }

    /// <summary>The reviewer's one line: why a reader should start here.</summary>
    public string Why { get; }

    /// <summary>Selects the file in this document.</summary>
    public RelayCommand OpenCommand { get; }
}

/// <summary>
/// The review half of the changes document: view mode/layout, per-file "done" and per-block "kept" marks (persisted per
/// session in <see cref="ReviewStore"/>, content-addressed so a changed diff drops them), block/file revert and navigation.
/// A file is done once its diff was reviewed end to end; the review itself can refuse that - a file whose comments still hold
/// open blocking findings is not done, and the refusal names them.
/// </summary>
internal sealed partial class ChangesViewModel
{
    /// <summary>How many blocked files the "mark all done" refusal names before it stops listing them.</summary>
    private const int MaxNamedBlockedFiles = 3;

    /// <summary>What a file with no open blocking findings answers with; shared, because it is the common case.</summary>
    private static readonly IReadOnlyDictionary<string, int> NoOpenBlocking = new Dictionary<string, int>(StringComparer.Ordinal);

    private ReviewServices? reviewServices;
    private Func<string, string, string, string, Task<bool>>? confirm;
    private string repositoryRoot = string.Empty;
    private string? diffBaseCommit;
    private DiffSource? diffSource;
    private DiffViewMode viewMode = DiffViewMode.Inline;
    private DiffLayout layout = DiffLayout.Stacked;
    private bool wordWrap;
    private bool ignoreWhitespace;
    private bool reviewCommandsReady;
    private int marksGeneration;
    private IReadOnlyList<IDiffFileItem> visibleFiles = [];
    private DiffReviewContext? reviewContext;
    private bool isReverting;
    private int revertSequence;
    private bool filesRevertable;
    private Task persistTail = Task.CompletedTask;
    private int marksLoadsInFlight;
    private bool marksReloadPending;

    /// <summary>True while the status line carries this document's own refusal, so completing a file can take it back.</summary>
    private bool messageIsDoneRefusal;

    private StoredReviewGuide? reviewGuide;
    private bool reviewGuideExpanded;

    public RelayCommand InlineModeCommand { get; private set; } = null!;

    public RelayCommand SplitModeCommand { get; private set; } = null!;

    public RelayCommand StackedLayoutCommand { get; private set; } = null!;

    public RelayCommand SingleLayoutCommand { get; private set; } = null!;

    public RelayCommand ToggleWrapCommand { get; private set; } = null!;

    /// <summary>Turns 「忽略空白」 on or off; the change set is read again under the new answer.</summary>
    public RelayCommand ToggleWhitespaceCommand { get; private set; } = null!;

    public RelayCommand NextUnviewedCommand { get; private set; } = null!;

    public RelayCommand MarkAllDoneCommand { get; private set; } = null!;

    /// <summary>Asks the view to put a path on the clipboard (the view model has no clipboard).</summary>
    public event Action<string>? CopyPathRequested;

    public DiffViewMode ViewMode => viewMode;

    public bool IsInline => viewMode == DiffViewMode.Inline;

    public bool IsSplit => viewMode == DiffViewMode.Split;

    public DiffLayout Layout => layout;

    public bool IsStacked => layout == DiffLayout.Stacked;

    public bool IsSingle => layout == DiffLayout.Single;

    public bool WordWrap => wordWrap;

    /// <summary>
    /// Whether the diff hides changes that are only whitespace (<c>forge-app-ui/R12</c>). A view mode, like split/stacked or wrap:
    /// it is not saved, and it changes which blocks exist, so the 「已查看」「已保留」 marks - both content-addressed - start over
    /// when it is switched.
    /// </summary>
    public bool IgnoreWhitespace => ignoreWhitespace;

    /// <summary>The files the diff editor shows: every file when stacked, only the selected one in single-file layout.</summary>
    public IReadOnlyList<IDiffFileItem> VisibleFiles => visibleFiles;

    /// <summary>What the diff editor needs to create review comments; null without a session or review services.</summary>
    public DiffReviewContext? ReviewContext => reviewContext;

    public bool HasFiles => files.Count > 0;

    public string FileCountText => InspectorStrings.ChangesSummaryFilesText(files.Count).Resolve();

    public string TotalAddedText => "+" + TextFormat.Number(files.Sum(static file => ((IDiffFileItem)file).Added));

    public string TotalRemovedText => "−" + TextFormat.Number(files.Sum(static file => ((IDiffFileItem)file).Removed));

    public int CompletedCount => files.Count(static file => file.IsViewed);

    /// <summary>"Done a/N": one label for the whole document, read from the same stored mark that the file headers tick.</summary>
    public string CompletedText => ChangesReviewStrings.ChangesReviewCompleted(TextFormat.Number(CompletedCount), TextFormat.Number(files.Count));

    /// <summary>0–100 for the footer progress bar.</summary>
    public double CompletedPercent => files.Count == 0 ? 0 : 100.0 * CompletedCount / files.Count;

    /// <summary>
    /// The diff fingerprint this document holds for a path, or null when the change set does not list it. This is the value the
    /// per-file "done" mark is stored against, so anything else asking for it (the review panel's own "done") gets the one the
    /// changes view will match when it reads its marks back.
    /// </summary>
    internal string? FingerprintOf(string path)
    {
        foreach (var file in files)
        {
            if (string.Equals(file.Path, path, StringComparison.Ordinal))
            {
                return file.Fingerprint;
            }
        }

        return null;
    }

    /// <summary>
    /// What the last review of this session's branch said about the change itself: one paragraph on what it does and the order
    /// that makes it readable. Guidance, never a finding, so it never gates anything - it is what somebody reopening the diff
    /// needs before reading it.
    /// </summary>
    public string ReviewGuideSummary => reviewGuide?.Guide.Summary ?? string.Empty;

    /// <summary>The suggested reading order, one row per file the reviewer pointed at.</summary>
    public IReadOnlyList<ChangesReviewGuideStepViewModel> ReviewGuideSteps { get; private set; } = [];

    /// <summary>Whether anything at all is shown of the guide, so the band can be left out entirely.</summary>
    public bool HasReviewGuide => ReviewGuideSummary.Length > 0 || ReviewGuideSteps.Count > 0;

    /// <summary>Whether the guide is unfolded; folded by default, because it is guidance and not the work.</summary>
    public bool IsReviewGuideExpanded
    {
        get => reviewGuideExpanded;
        set
        {
            if (Set(ref reviewGuideExpanded, value))
            {
                OnPropertyChanged(nameof(ReviewGuideChevron));
            }
        }
    }

    private ReviewStore? subscribedGuideStore;
    private int guideLoadGeneration;

    /// <summary>The chevron the toggle draws for the current state.</summary>
    public string ReviewGuideChevron => reviewGuideExpanded ? "" : "";

    private void OnReviewStoreChanged(object? sender, ReviewChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!context.HasSession)
            {
                return;
            }

            if (string.Equals(e.SessionId, context.SessionId, StringComparison.Ordinal)
                && string.Equals(
                    e.WorkspacePath,
                    context.WorkingDirectory,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                _ = LoadReviewGuideAsync();
            }
        });
    }

    private void ClearReviewGuide()
    {
        Interlocked.Increment(ref guideLoadGeneration);
        if (reviewGuide is null && ReviewGuideSteps.Count == 0)
        {
            return;
        }

        reviewGuide = null;
        ReviewGuideSteps = [];
        OnPropertyChanged(nameof(ReviewGuideSummary));
        OnPropertyChanged(nameof(ReviewGuideSteps));
        OnPropertyChanged(nameof(HasReviewGuide));
    }

    private void DisposeReviewGuideSubscription()
    {
        if (subscribedGuideStore is { } store)
        {
            store.Changed -= OnReviewStoreChanged;
            subscribedGuideStore = null;
        }
    }

    /// <summary>
    /// Reads the guide of this session's review, if any. Called on configure, session attach, and whenever the store
    /// announces a write for the active workspace/session.
    /// </summary>
    internal async Task LoadReviewGuideAsync()
    {
        var loadId = Interlocked.Increment(ref guideLoadGeneration);
        if (reviewServices is not { } services || !context.HasSession)
        {
            ClearReviewGuide();
            return;
        }

        var workingDirectory = context.WorkingDirectory;
        var sessionId = context.SessionId;
        StoredReviewGuide? read;
        try
        {
            read = await Task.Run(() => services.Store.GetLatestGuideAsync(workingDirectory, sessionId))
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Changes.ZLogWarning($"loading the review guide failed: {exception.Message}");
            return;
        }

        if (loadId != Volatile.Read(ref guideLoadGeneration)
            || !string.Equals(context.SessionId, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        var summary = read?.Guide.Summary ?? string.Empty;
        var steps = read?.Guide.ReadingOrder ?? [];
        if (reviewGuide?.At == read?.At
            && string.Equals(summary, ReviewGuideSummary, StringComparison.Ordinal)
            && steps.Count == ReviewGuideSteps.Count
            && !steps.Where((step, i) =>
                !string.Equals(step.Path, ReviewGuideSteps[i].Path, StringComparison.Ordinal)
                || !string.Equals(step.Why, ReviewGuideSteps[i].Why, StringComparison.Ordinal)).Any())
        {
            return;
        }

        reviewGuide = read;
        ReviewGuideSteps = steps.Select((step, index) => new ChangesReviewGuideStepViewModel(index + 1, step.Path, step.Why, OpenReviewGuideStep)).ToArray();
        OnPropertyChanged(nameof(ReviewGuideSummary));
        OnPropertyChanged(nameof(ReviewGuideSteps));
        OnPropertyChanged(nameof(HasReviewGuide));
    }

    /// <summary>The diff reveal the view has not consumed yet; a reveal that lands before the view is bound is kept for it.</summary>
    private DiffReviewReveal? pendingReviewReveal;

    /// <summary>Raised when the review panel asks the diff to reveal a file's line (and the stored comment on it).</summary>
    internal event Action? ReviewRevealRequested;

    /// <summary>
    /// The review panel's jump into the diff: opens this file's diff, makes sure the side the comment names is on screen (a
    /// base-side comment needs the split view's old side) and asks the view to scroll to the line and focus the comment. The
    /// file is selected through the same focus path the tree uses, so the changed tree reveals its row too.
    /// </summary>
    internal async Task RevealReviewAsync(string path, ReviewCommentSide side, int startLine, int endLine, long? commentId)
    {
        if (side == ReviewCommentSide.Base && !IsSplit)
        {
            SetViewMode(DiffViewMode.Split);
        }

        await ShowFileAsync(path, CancellationToken.None).ConfigureAwait(true);
        pendingReviewReveal = new DiffReviewReveal(path, side, startLine, endLine, commentId);
        ReviewRevealRequested?.Invoke();
    }

    /// <summary>Takes the pending reveal, if any: the view asks on bind and after every announcement, so none is lost.</summary>
    internal DiffReviewReveal? TakePendingReviewReveal()
    {
        var reveal = pendingReviewReveal;
        pendingReviewReveal = null;
        return reveal;
    }

    /// <summary>Opens one file of the reading order: the file's own diff, which is where its review lives.</summary>
    private void OpenReviewGuideStep(string path)
    {
        var target = files.FirstOrDefault(file => string.Equals(file.Path, path, StringComparison.Ordinal));
        if (target is not null)
        {
            SelectedFile = target;
        }
    }

    /// <summary>Wires the review store and the confirmation dialog; called once by the composition root.</summary>
    public void ConfigureReview(ReviewServices? services, Func<string, string, string, string, Task<bool>>? confirmAsync)
    {
        DisposeReviewGuideSubscription();
        reviewServices = services;
        confirm = confirmAsync;
        if (services?.Store is { } store)
        {
            subscribedGuideStore = store;
            store.Changed += OnReviewStoreChanged;
        }

        UpdateReviewContext();
        if (files.Count > 0)
        {
            _ = LoadMarksAsync();
        }

        _ = LoadReviewGuideAsync();
    }

    private void EnsureReviewCommands()
    {
        if (reviewCommandsReady)
        {
            return;
        }

        reviewCommandsReady = true;
        InlineModeCommand = new RelayCommand(() => SetViewMode(DiffViewMode.Inline));
        SplitModeCommand = new RelayCommand(() => SetViewMode(DiffViewMode.Split));
        StackedLayoutCommand = new RelayCommand(() => SetLayout(DiffLayout.Stacked));
        SingleLayoutCommand = new RelayCommand(() => SetLayout(DiffLayout.Single));
        ToggleWrapCommand = new RelayCommand(() =>
        {
            wordWrap = !wordWrap;
            OnPropertyChanged(nameof(WordWrap));
        });
        ToggleWhitespaceCommand = new RelayCommand(() => SetIgnoreWhitespace(!ignoreWhitespace));
        NextUnviewedCommand = new RelayCommand(SelectNextUnviewed, () => files.Any(static file => !file.IsViewed));
        MarkAllDoneCommand = new RelayCommand(MarkAllDone, () => files.Any(static file => !file.IsViewed));
    }

    public void SetViewMode(DiffViewMode value)
    {
        if (viewMode == value)
        {
            return;
        }

        viewMode = value;
        OnPropertyChanged(nameof(ViewMode));
        OnPropertyChanged(nameof(IsInline));
        OnPropertyChanged(nameof(IsSplit));
    }

    public void SetLayout(DiffLayout value)
    {
        if (layout == value)
        {
            return;
        }

        layout = value;
        OnPropertyChanged(nameof(Layout));
        OnPropertyChanged(nameof(IsStacked));
        OnPropertyChanged(nameof(IsSingle));
        UpdateVisibleFiles();
        if (selectedFile is not null)
        {
            FocusRequested?.Invoke(selectedFile);
        }
    }

    /// <summary>The diff editor scrolled another file to the top: follow it without scrolling back.</summary>
    public void SyncSelectionFromScroll(IDiffFileItem file)
    {
        if (layout == DiffLayout.Stacked && file is FileDiffViewModel model && !ReferenceEquals(model, selectedFile))
        {
            SelectedFile = model;
        }
    }

    private void OnSelectedFileChanged()
    {
        if (layout == DiffLayout.Single)
        {
            UpdateVisibleFiles();
        }
    }

    /// <summary>
    /// Both pictures of one image change: the old side is the base blob (<see cref="DiffSource.From"/>) at the file's old path,
    /// the new side the working-tree file when the change set ends in the working tree, otherwise the blob at
    /// <see cref="DiffSource.To"/>. Reads run off the UI thread; a side that is missing or above the image preview limit is null,
    /// which the side-by-side view shows as "nothing on this side" instead of failing the whole row.
    /// </summary>
    internal async Task<ImageDiffSides> ReadImageSidesAsync(FileDiffViewModel file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        var root = repositoryRoot;
        if (diffSource is not { } refs || root.Length == 0 || !file.IsImage)
        {
            return ImageDiffSides.None;
        }

        var diff = file.Diff;
        var limit = FilePreviewSettings.Current.PreviewImageBytes;
        try
        {
            var before = diff.Status == FileDiffStatus.Added || diff.OldPath is not { Length: > 0 } oldPath || refs.From is not { Length: > 0 } from
                ? null
                : await git.GetFileBytesAtRevisionAsync(root, from, oldPath, limit, ct).ConfigureAwait(false);
            var after = diff.Status == FileDiffStatus.Deleted || diff.NewPath is not { Length: > 0 } newPath
                ? null
                : refs.To is { Length: > 0 } to
                    ? await git.GetFileBytesAtRevisionAsync(root, to, newPath, limit, ct).ConfigureAwait(false)
                    : await Task.Run(() => ReadWorkingFile(System.IO.Path.Combine(root, newPath), limit), ct).ConfigureAwait(false);
            return new ImageDiffSides(before, after);
        }
        catch (Exception exception) when (exception is GitException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppLogs.Changes.ZLogWarning($"reading the two sides of {file.Path} failed: {exception.Message}");
            return ImageDiffSides.None;
        }
    }

    /// <summary>The new side of a change set that ends in the working tree: the file on disk, read up to the preview limit.</summary>
    private static byte[]? ReadWorkingFile(string path, int limit)
    {
        try
        {
            return new FileInfo(path) is { Exists: true } info && info.Length <= limit ? File.ReadAllBytes(path) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when the loaded diff's new side is the working tree (uncommitted changes) or HEAD under it (branch compare), so
    /// a block can be restored by editing the working file. Turn and commit diffs are history: reverting them would edit
    /// (or delete) the current file on a coincidental match, so they never offer revert.
    /// </summary>
    internal bool FilesRevertable => filesRevertable;

    /// <summary>Called after every replacement of <see cref="Files"/> (UI thread).</summary>
    private void OnFilesReplaced(string root, bool revertable = false)
    {
        EnsureReviewCommands();
        repositoryRoot = root;
        filesRevertable = revertable && root.Length > 0;
        foreach (var file in files)
        {
            file.AttachOwner(this);
        }

        UpdateReviewContext();
        UpdateVisibleFiles();
        RaiseReviewTotals();
        // The status line belongs to the load that follows: a refusal this document wrote is about the files it replaced.
        messageIsDoneRefusal = false;

        // Every replacement builds new file view models with nothing viewed until the marks are read back onto them.
        MarksReady = files.Count == 0 || reviewServices is null || !context.HasSession;
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(FileCountText));
        OnPropertyChanged(nameof(TotalAddedText));
        OnPropertyChanged(nameof(TotalRemovedText));
        if (files.Count > 0)
        {
            _ = LoadMarksAsync();
        }
    }

    private void UpdateVisibleFiles()
    {
        visibleFiles = layout == DiffLayout.Stacked
            ? files.ToArray()
            : selectedFile is null ? [] : [selectedFile];
        OnPropertyChanged(nameof(VisibleFiles));
    }

    private void UpdateReviewContext()
    {
        var next = reviewServices is not null && context.HasSession && context.WorkingDirectory.Length > 0
            ? new DiffReviewContext(reviewServices, new ReviewOwner(context.WorkingDirectory, context.SessionId), Volatile.Read(ref diffBaseCommit))
            : null;
        if (next != reviewContext)
        {
            reviewContext = next;
            OnPropertyChanged(nameof(ReviewContext));
        }
    }

    private void RaiseReviewTotals()
    {
        OnPropertyChanged(nameof(CompletedCount));
        OnPropertyChanged(nameof(CompletedText));
        OnPropertyChanged(nameof(CompletedPercent));
        NextUnviewedCommand.NotifyCanExecuteChanged();
        MarkAllDoneCommand.NotifyCanExecuteChanged();
    }

    private void RefreshReviewTexts()
    {
        OnPropertyChanged(nameof(FileCountText));
        RaiseReviewTotals();
        foreach (var file in files)
        {
            file.RefreshReviewText();
        }
    }

    // ---------------------------------------------------------------- marks

    /// <summary>
    /// False between a replacement of <see cref="Files"/> and the moment the stored marks are on the new file view models: a
    /// "viewed" answer given in that window would call every file unviewed.
    /// </summary>
    internal bool MarksReady { get; private set; } = true;

    private async Task LoadMarksAsync()
    {
        if (reviewServices is not { } services || !context.HasSession)
        {
            return;
        }

        var current = Interlocked.Increment(ref marksGeneration);
        var workspace = context.WorkingDirectory;
        var session = context.SessionId;
        var snapshot = files.ToArray();
        // The read queues behind every pending write, so it sees all toggles made before it started.
        var pendingWrites = persistTail;
        IReadOnlyList<ReviewMark> marks;
        marksLoadsInFlight++;
        try
        {
            marks = await Task.Run(async () =>
                {
                    await pendingWrites.ConfigureAwait(false);
                    return await services.Store.GetMarksAsync(workspace, session).ConfigureAwait(false);
                })
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Changes.ZLogWarning($"loading review marks failed: {exception.Message}");
            return;
        }
        finally
        {
            marksLoadsInFlight--;
        }

        if (current != Volatile.Read(ref marksGeneration))
        {
            // A toggle landed while this read was in flight and would be overwritten: read again behind it.
            if (marksReloadPending && marksLoadsInFlight == 0)
            {
                marksReloadPending = false;
                _ = LoadMarksAsync();
            }

            return;
        }

        var viewed = new HashSet<(string, string)>();
        var kept = new HashSet<(string, string)>();
        foreach (var mark in marks)
        {
            (mark.Kind == ReviewMarkKind.Viewed ? viewed : kept).Add((mark.FilePath, mark.ItemHash));
        }

        MarksReady = true;
        foreach (var file in snapshot)
        {
            file.SetViewed(viewed.Contains((file.Path, file.Fingerprint)));
            foreach (var block in file.Blocks)
            {
                block.SetKept(kept.Contains((file.Path, block.Block.Hash)));
            }
        }

        RaiseReviewTotals();
    }

    private void Persist(Func<ReviewStore, string, string, Task> write)
    {
        if (reviewServices is not { } services || !context.HasSession)
        {
            return;
        }

        var workspace = context.WorkingDirectory;
        var session = context.SessionId;
        if (marksLoadsInFlight > 0)
        {
            // An in-flight mark load would reapply the stale stored state over this toggle; drop it and read again.
            Interlocked.Increment(ref marksGeneration);
            marksReloadPending = true;
        }

        // Writes run one after another in toggle order, so "viewed, then unviewed" can never land reversed in the store.
        var previous = persistTail;
        persistTail = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try
            {
                await write(services.Store, workspace, session).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                AppLogs.Changes.ZLogWarning($"saving a review mark failed: {exception.Message}");
            }
        });
    }

    /// <summary>Completes when every mark write queued so far has reached the store (shutdown).</summary>
    internal Task FlushMarksAsync() => persistTail;

    /// <summary>True when the loaded set can be re-read per file with whole-file context (its refs are known).</summary>
    internal bool CanLoadContext => diffSource is not null;

    /// <summary>
    /// Reads <paramref name="file"/> again with whole-file context under the refs of the loaded set and hands it the result,
    /// so its "N unmodified lines" bars can open. False when the set was replaced meanwhile, the read failed or overflowed,
    /// or the file's changes are no longer the ones shown (a reload follows from the watcher then).
    /// </summary>
    internal async Task<bool> LoadFullContextAsync(FileDiffViewModel file)
    {
        if (diffSource is not { } source)
        {
            return false;
        }

        IReadOnlyList<FileDiff> diffs;
        try
        {
            diffs = await Task.Run(() => ReadWholeAsync(source, [file.Diff], CancellationToken.None)).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is GitException or IOException or InvalidOperationException)
        {
            // GitOutputTruncatedException is a GitException: a file too large to read whole keeps its folded stretches.
            AppLogs.Changes.ZLogWarning($"loading whole-file context failed: {exception.Message}");
            return false;
        }

        if (!ReferenceEquals(source, diffSource) || !files.Contains(file))
        {
            return false;
        }

        var full = diffs.FirstOrDefault(diff => string.Equals(diff.Path, file.Diff.Path, StringComparison.Ordinal));
        return full is not null && file.ApplyFullContext(full);
    }

    /// <summary>
    /// The file's header tick (or the model's <see cref="FileDiffViewModel.IsViewed"/>): completing asks the review first. A
    /// file with open blocking findings is not completed - the tick goes back, nothing is written and the status line names how
    /// many findings are in the way; unticking is always allowed, because the file that just turned out to be held back must be
    /// reopenable.
    /// </summary>
    internal async void OnViewedToggled(FileDiffViewModel file)
    {
        var path = file.Path;
        var hash = file.Fingerprint;
        if (!file.IsViewed)
        {
            Persist((store, workspace, session) => store.ClearMarkAsync(workspace, session, ReviewMarkKind.Viewed, path, hash));
            RaiseReviewTotals();
            return;
        }

        var blocking = await ReadOpenBlockingAsync().ConfigureAwait(true);
        if (!file.IsViewed)
        {
            // The user unticked the box while this read ran: that tick already wrote its own clear, and the file is not done.
            RaiseReviewTotals();
            return;
        }

        if (blocking.TryGetValue(path, out var open))
        {
            // Refused: the tick is taken back, so the file stays unfinished until the findings are resolved or dismissed.
            file.SetViewed(false);
            ReportRefusal(ChangesReviewStrings.ChangesReviewBlockedText(open));
            RaiseReviewTotals();
            return;
        }

        ClearRefusal();
        Persist((store, workspace, session) => store.SetMarkAsync(workspace, session, ReviewMarkKind.Viewed, path, hash));
        RaiseReviewTotals();
    }

    /// <summary>Writes the refusal on the status line and remembers that it is ours to take back.</summary>
    private void ReportRefusal(LocText text)
    {
        SetMessage(text);
        messageIsDoneRefusal = true;
    }

    /// <summary>Takes back a refusal this document wrote; a message of the document's own (a failed load) stays.</summary>
    private void ClearRefusal()
    {
        if (!messageIsDoneRefusal)
        {
            return;
        }

        messageIsDoneRefusal = false;
        SetMessage(default);
    }

    /// <summary>
    /// How many blocking comments each file still has, by repository-relative path (the store's own key: the same path the
    /// comments were written with). Read on demand rather than cached, so a finding resolved a moment ago no longer holds its
    /// file back. A store that cannot be read answers "nothing blocks" and is logged: a broken database must not lock the
    /// checklist. Review-level comments belong to no file and so hold no file back.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, int>> ReadOpenBlockingAsync()
    {
        if (reviewServices is not { } services || !context.HasSession)
        {
            return NoOpenBlocking;
        }

        var workspace = context.WorkingDirectory;
        var session = context.SessionId;
        try
        {
            var counts = await Task.Run(async () =>
                    await services.Store.OpenBlockingByFileAsync(workspace, session).ConfigureAwait(false))
                .ConfigureAwait(true);
            if (counts.Count == 0)
            {
                return NoOpenBlocking;
            }

            var byFile = new Dictionary<string, int>(counts.Count, StringComparer.Ordinal);
            foreach (var count in counts)
            {
                if (count.FilePath.Length > 0)
                {
                    byFile[count.FilePath] = count.Count;
                }
            }

            return byFile;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLogs.Changes.ZLogWarning($"reading the open review findings of this change set failed: {exception.Message}");
            return NoOpenBlocking;
        }
    }

    internal void ToggleKept(FileDiffViewModel file, ChangeBlockItemViewModel block)
    {
        var kept = !block.IsKept;
        block.SetKept(kept);
        var path = file.Path;
        var hash = block.Block.Hash;
        Persist((store, workspace, session) => kept
            ? store.SetMarkAsync(workspace, session, ReviewMarkKind.Kept, path, hash)
            : store.ClearMarkAsync(workspace, session, ReviewMarkKind.Kept, path, hash));
    }

    /// <summary>
    /// "Mark all done": completes every file the review does not hold back and names the ones it skipped, so one click never
    /// claims a file was reviewed while a reviewer's finding is still open on it.
    /// </summary>
    private async void MarkAllDone()
    {
        var blocking = await ReadOpenBlockingAsync().ConfigureAwait(true);
        var items = new List<(string FilePath, string ItemHash)>();
        var skipped = new List<string>();
        foreach (var file in files)
        {
            if (!file.IsViewed && blocking.TryGetValue(file.Path, out _))
            {
                skipped.Add(file.Path);
                continue;
            }

            if (file.SetViewed(true))
            {
                items.Add((file.Path, file.Fingerprint));
            }
        }

        if (items.Count > 0)
        {
            Persist((store, workspace, session) => store.SetMarksAsync(workspace, session, ReviewMarkKind.Viewed, items));
        }

        if (skipped.Count > 0)
        {
            ReportRefusal(ChangesReviewStrings.ChangesReviewBlockedAllText(skipped.Count, NameBlockedFiles(skipped)));
        }
        else
        {
            ClearRefusal();
        }

        RaiseReviewTotals();
    }

    /// <summary>The skipped files as one line, cut to <see cref="MaxNamedBlockedFiles"/> so a long review still fits the status line.</summary>
    private static string NameBlockedFiles(List<string> paths) =>
        paths.Count <= MaxNamedBlockedFiles
            ? string.Join(", ", paths)
            : string.Join(", ", paths.Take(MaxNamedBlockedFiles)) + ", …";

    /// <summary>"Next unfinished" (J): the first file that is not done yet after the selected one, wrapping around.</summary>
    private void SelectNextUnviewed()
    {
        if (files.Count == 0)
        {
            return;
        }

        var start = selectedFile is null ? -1 : files.IndexOf(selectedFile);
        for (var step = 1; step <= files.Count; step++)
        {
            var candidate = files[(start + step + files.Count) % files.Count];
            if (!candidate.IsViewed)
            {
                SelectedFile = candidate;
                candidate.IsCollapsed = false;
                FocusRequested?.Invoke(candidate);
                return;
            }
        }
    }

    // ---------------------------------------------------------------- file actions

    /// <summary>Switches the whitespace setting and reads the change set again: the diff itself is what changed.</summary>
    private void SetIgnoreWhitespace(bool value)
    {
        if (ignoreWhitespace == value)
        {
            return;
        }

        ignoreWhitespace = value;
        OnPropertyChanged(nameof(IgnoreWhitespace));
        _ = LoadAsync(reloadChoices: false, ct: CancellationToken.None);
    }

    internal void OpenInEditor(FileDiffViewModel file) => openFile?.Invoke(file.Path);

    internal void RequestCopyPath(FileDiffViewModel file) => CopyPathRequested?.Invoke(file.Path);

    internal void RevertBlock(FileDiffViewModel file, ChangeBlockItemViewModel block)
    {
        if (file.CanRevert)
        {
            _ = RunRevertAsync(file.Path, root => ChangeBlockReverter.RevertBlockAsync(root, file.Diff, block.Block));
        }
    }

    /// <summary>
    /// Reverts the whole file, confirming first. Returns the work rather than being an <c>async void</c>: the command discards
    /// it, a test (and anything that has to wait for the file to be written) awaits it.
    /// </summary>
    internal async Task RevertFileAsync(FileDiffViewModel file)
    {
        if (!file.CanRevert)
        {
            return;
        }

        if (confirm is not null)
        {
            bool confirmed;
            try
            {
                confirmed = await confirm(
                        ChangesReviewStrings.ChangesReviewRevertFileTitle,
                        ChangesReviewStrings.ChangesReviewRevertFileMessage(file.Path),
                        ChangesReviewStrings.ChangesReviewRevertFileConfirm,
                        ShellStrings.DialogCancel)
                    .ConfigureAwait(true);
            }
            catch (InvalidOperationException exception)
            {
                AppLogs.Changes.ZLogWarning($"revert confirmation failed: {exception.Message}");
                return;
            }

            if (!confirmed)
            {
                return;
            }
        }

        await RunRevertAsync(file.Path, root => RevertWholeFileAsync(root, file)).ConfigureAwait(true);
    }

    /// <summary>
    /// Reverts every change in the file. Under 「忽略空白」 the loaded diff hides the lines that only differ in whitespace, so
    /// reverting by it would leave the file still dirty: that one action reads the file's own diff again, whitespace included,
    /// before writing (<c>forge-app-ui/R12</c>). A confirmation already happened, and the read is one call on one path.
    /// </summary>
    private async Task<RevertResult> RevertWholeFileAsync(string root, FileDiffViewModel file)
    {
        var diff = file.Diff;
        if (ignoreWhitespace && diffSource is { } source)
        {
            var paths = new List<string>(2) { ":(top)" + (diff.NewPath ?? diff.Path) };
            if (diff.OldPath is { Length: > 0 } oldPath && !string.Equals(oldPath, diff.NewPath, StringComparison.Ordinal))
            {
                paths.Add(":(top)" + oldPath);
            }

            var exact = await git.GetDiffAsync(
                    source.WorkingDirectory,
                    new GitDiffOptions
                    {
                        From = source.From,
                        To = source.To,
                        Paths = paths,
                        ContextLines = GitCli.FullContextLines,
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
            if (exact.FirstOrDefault(candidate => string.Equals(candidate.Path, diff.Path, StringComparison.Ordinal)) is { } full)
            {
                diff = full;
            }
        }

        return await ChangeBlockReverter.RevertFileAsync(root, diff).ConfigureAwait(false);
    }

    internal async Task RunRevertAsync(string path, Func<string, Task<RevertResult>> revert)
    {
        if (isReverting || repositoryRoot.Length == 0)
        {
            return;
        }

        isReverting = true;
        var root = repositoryRoot;
        try
        {
            var result = await Task.Run(() => revert(root)).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                SetMessage(new LocText(ChangesReviewStrings.RevertFailedKey(result.Outcome)));
                return;
            }

            if (result.Receipt is { } receipt)
            {
                OfferUndo(path, receipt);
            }

            await LoadAsync(reloadChoices: false, ct: CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetMessage(LocText.Literal(exception.Message));
        }
        finally
        {
            isReverting = false;
        }
    }

    /// <summary>
    /// Says that the revert happened and offers to take it back (<c>forge-app-ui/R9</c>): the undo lives on the toast that
    /// reports the write, because it is the write's own receipt and expires with the offer. Nothing goes on the status line -
    /// a successful revert is done, and its sentence already has a place.
    /// </summary>
    private void OfferUndo(string path, RevertReceipt receipt)
    {
        if (notifications is null)
        {
            return;
        }

        // One key per receipt: a second revert of the same file is a second thing to undo, and collapsing the two onto one
        // toast would leave the first state unreachable while claiming otherwise.
        var sequence = Interlocked.Increment(ref revertSequence);
        notifications.Notify(
            NotificationLevel.Success,
            new LocText(ChangesReviewStrings.Keys.ChangesReviewRevertedTitle),
            LocText.Literal(path),
            "revert:" + path + "#" + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            new NotificationAction(new LocText(ChangesReviewStrings.Keys.ChangesReviewUndo), () => _ = UndoRevertAsync(receipt)));
    }

    /// <summary>Takes back one revert, but only while the file still is what that revert left behind.</summary>
    internal async Task UndoRevertAsync(RevertReceipt receipt)
    {
        if (isReverting)
        {
            return;
        }

        isReverting = true;
        try
        {
            var outcome = await Task.Run(() => ChangeBlockReverter.UndoAsync(receipt)).ConfigureAwait(true);
            if (outcome != UndoOutcome.Restored)
            {
                ReportUndoFailed(new LocText(ChangesReviewStrings.Keys.ChangesReviewUndoFailed));
                return;
            }

            await LoadAsync(reloadChoices: false, ct: CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReportUndoFailed(LocText.Literal(exception.Message));
        }
        finally
        {
            isReverting = false;
        }
    }

    /// <summary>
    /// A refused or failed undo is an error the user asked for by pressing undo: it is reported as one (sticky), because the file
    /// was not restored and nothing else on screen says so.
    /// </summary>
    private void ReportUndoFailed(LocText reason) =>
        notifications.Notify(
            NotificationLevel.Error,
            new LocText(ChangesReviewStrings.Keys.ChangesReviewUndoTitle),
            reason,
            "revert-undo:" + repositoryRoot);
}

/// <summary>
/// The refs a loaded change set was read under, so one file can be read again with more context: <see cref="From"/> null is
/// the empty side of an unborn repository, <see cref="To"/> null is the working tree.
/// </summary>
internal sealed record DiffSource(string WorkingDirectory, string? From, string? To)
{
    /// <summary>
    /// The whitespace setting the change set was read with, so a whole-file re-read matches it: the two reads are compared by
    /// fingerprint, and a re-read under other options would never match (the "open this stretch" fold would wait for the watcher
    /// forever while the toggle is on).
    /// </summary>
    public bool IgnoreWhitespace { get; init; }
}
