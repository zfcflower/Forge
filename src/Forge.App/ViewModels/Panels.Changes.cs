using Forge.Core.Agents;
using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Git;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.App.Review;
using Forge.App.Services;
using Forge.Core.Tools;
using Forge.Editor.Highlighting;
using Forge.Editor.TextMate;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.ViewModels;

// ---------------------------------------------------------------- changes document

internal enum ChangeScope
{
    ByTurn = 0,
    Uncommitted = 1,
    All = 2,

    /// <summary>One commit of the current branch since the comparison base (<c>commit^..commit</c>).</summary>
    Commit = 3,
}

/// <summary>
/// One file of the changes document. The review half (blocks, viewed/kept marks, commands, <see cref="IDiffFileItem"/>)
/// lives in <c>FileDiffViewModel.Review.cs</c>.
/// </summary>
internal sealed partial class FileDiffViewModel
{
    private readonly int added;
    private readonly int removed;
    private readonly bool isBinary;

    /// <summary>Added line count (for the changed-file tree).</summary>
    public int Added => added;

    /// <summary>Removed line count (for the changed-file tree).</summary>
    public int Removed => removed;

    public bool IsBinary => isBinary;

    public FileDiffViewModel(FileDiff diff, string prefix = "")
    {
        Path = Strip(diff, prefix);
        added = diff.AddedLineCount;
        removed = diff.RemovedLineCount;
        isBinary = diff.IsBinary;
        Badge = diff.Status switch
        {
            FileDiffStatus.Added => "A",
            FileDiffStatus.Deleted => "D",
            FileDiffStatus.Renamed => "R",
            FileDiffStatus.Copied => "C",
            _ => "M",
        };
        Diff = diff;
        InitializeReview(diff);
    }

    public string Path { get; }

    public string Header => InspectorStrings.FileDiffHeader(Path, added, removed);

    public string Badge { get; }

    /// <summary>The added/removed counts and status shown in the file panel; binary patches do not invent zero counts.</summary>
    public string Meta => ChangeBadge.Format(Badge, added, removed, isBinary);

    public string Description => Header;

    /// <summary>Diff paths are repository-relative; the panel shows them relative to the session directory.</summary>
    private static string Strip(FileDiff diff, string prefix)
    {
        var path = diff.Path.Replace(System.IO.Path.DirectorySeparatorChar, '/');
        return prefix.Length > 0 && path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
    }
}

internal sealed class TurnChoiceViewModel : NotifyingObject
{
    private readonly LocText label;
    private bool isSelected;

    private int? fileCount;
    private bool isLatest;
    private bool isChecked;

    public TurnChoiceViewModel(
        int turn,
        LocText label,
        string treeBefore,
        string? treeAfter,
        Action<TurnChoiceViewModel> select,
        DateTimeOffset startedAt = default)
    {
        Turn = turn;
        StartedAt = startedAt;
        this.label = label;
        TreeBefore = treeBefore;
        TreeAfter = treeAfter;
        SelectCommand = new RelayCommand(() => select(this));
    }

    public int Turn { get; }

    public string AutomationId => "changes-turn-" + TextFormat.Id(Turn);

    /// <summary>The turn number and its start time, in the language of the moment the entry is read.</summary>
    public string Label => label.Resolve();

    public bool IsSelected
    {
        get => isSelected;
        private set => Set(ref isSelected, value);
    }

    public string TreeBefore { get; }

    public string? TreeAfter { get; }

    public DateTimeOffset StartedAt { get; }

    public RelayCommand SelectCommand { get; }

    /// <summary>How many files the turn changed; null until the picker has counted them in the background.</summary>
    public int? FileCount
    {
        get => fileCount;
        internal set => SetAndNotify(ref fileCount, value, nameof(Subtitle));
    }

    /// <summary>The newest turn: shown as "上一轮".</summary>
    public bool IsLatest
    {
        get => isLatest;
        internal set => SetAndNotify(ref isLatest, value, nameof(Title));
    }

    /// <summary>True when this turn is the scope in use (the ✓ of the picker row); <see cref="IsSelected"/> only remembers the choice.</summary>
    public bool IsChecked
    {
        get => isChecked;
        internal set => Set(ref isChecked, value);
    }

    /// <summary>"上一轮" for the newest turn, otherwise "第 14:05 轮".</summary>
    public string Title => IsLatest ? ChangesPickerStrings.ChangesPickerLatestTurn : ChangesPickerStrings.TurnTitle(StartedAt);

    /// <summary>"3 个文件 · 3 天前".</summary>
    public string Subtitle => ChangesPickerStrings.TurnSubtitle(fileCount, StartedAt, DateTimeOffset.Now);

    internal void SetSelected(bool value) => IsSelected = value;

    /// <summary>Re-reads the label after a language switch; the panel calls this for every entry.</summary>
    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
    }
}

/// <summary>
/// The fixed "改动" document. Scope "按轮次" diffs the two trees the workspace layer recorded around one main-session turn
/// (<see cref="GitCli.GetTreeDiffAsync"/> over the hashes in <c>turn_checkpoints</c>); "未提交改动" diffs the working tree
/// against HEAD including untracked files. All files are stacked into one flat row list that the view virtualizes;
/// selecting one scrolls the view to it.
/// </summary>
internal sealed partial class ChangesViewModel : NotifyingObject, IDisposable
{
    private readonly GitCli git;
    private readonly ITurnCheckpointStore checkpoints;
    private readonly Action<string>? openFile;
    private readonly INotifications? notifications;
    private readonly RangeObservableCollection<FileDiffViewModel> files = [];
    private PanelContext context = PanelContext.Empty;
    private ChangeScope scope = ChangeScope.Uncommitted;

    /// <summary>
    /// True once the range is the reader's own: picked in the panel or restored from a worktree's saved state. While it
    /// is false the panel follows <see cref="DefaultScope"/> — uncommitted changes while there are any, the branch's
    /// committed changes against the compare base once the tree is clean — so a commit does not empty the list.
    /// </summary>
    private bool scopeChosen;
    private TurnChoiceViewModel? selectedTurn;
    private FileDiffViewModel? selectedFile;
    private bool isLoading;
    private LocText message;
    private int generation;

    /// <summary>The thread the document was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    public ChangesViewModel(
        GitCli git,
        ITurnCheckpointStore checkpoints,
        Action<string>? openFile = null,
        INotifications? notifications = null,
        Forge.App.Workbench.ChangesStateStore? states = null)
    {
        this.git = git;
        this.checkpoints = checkpoints;
        this.openFile = openFile;
        this.notifications = notifications;
        this.states = states;
        // One picker instance hosts both the compare-base flyout and (through the dialog service) the new-branch dialog;
        // picking another base reloads the diff only where the scope compares against a branch.
        picker = new BranchPickerViewModel(
            git,
            OnBranchPicked,
            exception => SetMessage(LocText.Literal(exception.Message)));
        picker.PropertyChanged += OnPickerPropertyChanged;
        RefreshCommand = new AsyncRelayCommand(
            ct => LoadAsync(ct),
            () => true,
            exception => SetMessage(LocText.Literal(exception.Message)));
        AllChangesCommand = new RelayCommand(() => SetScope(ChangeScope.All));
        UncommittedCommand = new RelayCommand(() => SetScope(ChangeScope.Uncommitted));
        PreviousFileCommand = new RelayCommand(() => SelectAdjacentFile(-1), CanGoPreviousFile);
        NextFileCommand = new RelayCommand(() => SelectAdjacentFile(1), CanGoNextFile);
        OpenInEditorCommand = new RelayCommand(OpenSelectedFile, () => openFile is not null && selectedFile is not null);
        EnsureReviewCommands();
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    public RangeObservableCollection<TurnChoiceViewModel> Turns { get; } = [];

    public RangeObservableCollection<FileDiffViewModel> Files => files;

    public AsyncRelayCommand RefreshCommand { get; }

    public RelayCommand UncommittedCommand { get; }

    public RelayCommand PreviousFileCommand { get; }

    public RelayCommand NextFileCommand { get; }

    public RelayCommand OpenInEditorCommand { get; }

    public bool HasSelectedFile => selectedFile is not null;

    public PanelContext Context => context;

    public bool IsByTurn => scope == ChangeScope.ByTurn;

    public bool IsUncommitted => scope == ChangeScope.Uncommitted;

    public TurnChoiceViewModel? SelectedTurn
    {
        get => selectedTurn;
        set
        {
            if (value is null)
            {
                return;
            }

            if (SetSelectedTurn(value))
            {
                _ = LoadAsync(reloadChoices: false, ct: CancellationToken.None);
            }
        }
    }

    public FileDiffViewModel? SelectedFile
    {
        get => selectedFile;
        set
        {
            if (SetAndNotify(ref selectedFile, value, nameof(HasSelectedFile)))
            {
                PreviousFileCommand.NotifyCanExecuteChanged();
                NextFileCommand.NotifyCanExecuteChanged();
                OpenInEditorCommand.NotifyCanExecuteChanged();
                OnSelectedFileChanged();
            }
        }
    }

    public bool IsLoading
    {
        get => isLoading;
        private set => Set(ref isLoading, value);
    }

    /// <summary>"没有改动。" or why the last load failed, in the language of the moment it is read.</summary>
    public string Message => message.Resolve();

    public bool HasMessage => !message.IsEmpty;

    public string Summary => context.HasSession
        ? InspectorStrings.ChangesSummaryLine(files.Count, IsByTurn, IsAllChanges)
        : InspectorStrings.ChangesNoSession;

    public event Action<FileDiffViewModel>? FocusRequested;

    public void Attach(PanelContext panelContext)
    {
        var changed = !string.Equals(context.SessionId, panelContext.SessionId, StringComparison.Ordinal);
        var moved = !string.Equals(
            context.WorkingDirectory,
            panelContext.WorkingDirectory,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        context = panelContext;
        OnPropertyChanged(nameof(Context));
        if (changed)
        {
            files.ReplaceAll(Array.Empty<FileDiffViewModel>());
            OnFilesReplaced(string.Empty);
            Turns.Clear();
            SetSelectedTurn(null);
            OnPropertyChanged(nameof(HasNoTurns));
            ClearBranchChoices();
            ClearCommitChoices();
            ClearReviewGuide();
            Volatile.Write(ref uncommittedFingerprint, null);
        }

        if (moved)
        {
            // The range belongs to the worktree, not to the panel: another worktree opens on the panel's own default (or
            // the state it was left in), never on a range or commit chosen in the one before.
            scopeChosen = false;
            if (scope != ChangeScope.Uncommitted)
            {
                scope = ChangeScope.Uncommitted;
                RaiseScopeChanged();
            }

            RestoreState(panelContext.WorkingDirectory);
        }

        _ = LoadAsync(CancellationToken.None);
        _ = LoadReviewGuideAsync();
    }

    /// <summary>Opens (and scrolls to) one file of the current change set.</summary>
    public async Task ShowFileAsync(string path, CancellationToken ct)
    {
        var normalized = path.Contains('\\') ? path.Replace('\\', '/') : path;
        var match = FindFileByPath(normalized);
        if (match is null)
        {
            await LoadAsync(ct).ConfigureAwait(true);
            match = FindFileByPath(normalized);
        }

        if (match is not null)
        {
            SelectedFile = match;
            FocusRequested?.Invoke(match);
        }
    }

    private FileDiffViewModel? FindFileByPath(string normalized)
    {
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var raw = file.Path;
            var candidate = raw.Contains('\\') ? raw.Replace('\\', '/') : raw;
            if (string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return file;
            }
        }

        return null;
    }

    public Task LoadAsync(CancellationToken ct) => LoadAsync(reloadChoices: true, ct: ct);

    private async Task LoadAsync(bool reloadChoices, UncommittedRead? precomputed = null, CancellationToken ct = default)
    {
        var current = Interlocked.Increment(ref generation);
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var previous = Interlocked.Exchange(ref loadSource, source);

        // What this load was asked for: the catch below has to know which scope failed, and `scope` itself belongs to the
        // reader and may have moved on while this read was in flight.
        var attemptedScope = scope;
        var workingDirectory = context.WorkingDirectory;
        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            var panelContext = context;
            if (!panelContext.HasSession || !Directory.Exists(panelContext.WorkingDirectory))
            {
                files.ReplaceAll(Array.Empty<FileDiffViewModel>());
                OnFilesReplaced(string.Empty);
                if (reloadChoices)
                {
                    Turns.Clear();
                    SetSelectedTurn(null);
                    OnPropertyChanged(nameof(HasNoTurns));
                    ClearBranchChoices();
                    Volatile.Write(ref uncommittedFingerprint, null);
                }

                SelectedFile = null;
                SetMessage(panelContext.HasSession
                    ? InspectorStrings.ChangesNoChangesText()
                    : InspectorStrings.ChangesNoSessionText());
                OnPropertyChanged(nameof(Summary));
                OnPropertyChanged(nameof(ScopeLabel));
                return;
            }

            IsLoading = true;
            workingDirectory = panelContext.WorkingDirectory;
            picker.SetWorkingDirectory(workingDirectory);
            if (reloadChoices)
            {
                if (await ReloadTurnsAsync(source.Token).ConfigureAwait(true)
                    && current == Volatile.Read(ref generation)
                    && scope == ChangeScope.ByTurn)
                {
                    // The turn whose snapshot this document was showing is gone from the store: say so and move to the scope
                    // that still has something to read, rather than quietly showing the newest turn instead.
                    AnnounceScopeGone(ChangeScope.ByTurn, workingDirectory);
                    return;
                }

                // A load that a newer one has already replaced must not touch the shared picker: its read would bump the
                // picker's generation and then be cancelled, so the newer load's answer would be discarded and the picker
                // would stay empty (attaching a context fires a load of its own, so two loads overlapping is normal).
                if (current != Volatile.Read(ref generation))
                {
                    return;
                }

                await picker.LoadAsync(workingDirectory, skipCurrentBranch: true, source.Token).ConfigureAwait(true);
            }

            var scopeSnapshot = scope;
            var ignoringWhitespace = ignoreWhitespace;
            var turn = selectedTurn;
            var branch = picker.SelectedBranch;
            var readsUncommitted = scopeSnapshot == ChangeScope.Uncommitted || !scopeChosen;
            var uncommitted = readsUncommitted
                ? precomputed ?? await ReadUncommittedAsync(workingDirectory, null, source.Token, branch?.RefName).ConfigureAwait(true)
                : null;
            if (!scopeChosen)
            {
                // The panel's own default: what is uncommitted while there is anything, the branch's committed changes
                // against the base once the tree is clean. Not a reader choice, so it is not saved and does not fence.
                var fallback = DefaultScope(uncommitted is { ChangedCount: > 0 }, branch is not null);
                if (fallback != scopeSnapshot)
                {
                    ApplyDefaultScope(fallback);
                    scopeSnapshot = fallback;
                }
            }

            var built = await Task.Run(
                    () => BuildRowsAsync(workingDirectory, scopeSnapshot, turn, branch, uncommitted, ignoringWhitespace, source.Token),
                    source.Token)
                .ConfigureAwait(true);
            if (current != Volatile.Read(ref generation) || source.IsCancellationRequested)
            {
                return;
            }

            var previousSelection = selectedFile?.Path;
            Volatile.Write(ref diffBaseCommit, built.BaseCommit);
            diffSource = built.Source;
            files.ReplaceAll(built.Files);
            OnFilesReplaced(built.RepositoryRoot, scopeSnapshot is ChangeScope.Uncommitted or ChangeScope.All);
            if (uncommitted is not null)
            {
                Volatile.Write(ref uncommittedFingerprint, uncommitted.Fingerprint);
            }

            var nextMessage = built.Message.IsEmpty
                ? files.Count == 0 ? InspectorStrings.ChangesNoChangesText() : default
                : built.Message;
            SetMessage(nextMessage);
            SelectedFile = files.FirstOrDefault(file => string.Equals(file.Path, previousSelection, StringComparison.Ordinal))
                ?? files.FirstOrDefault();
            OnPropertyChanged(nameof(Summary));
            OnPropertyChanged(nameof(ScopeLabel));
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException or GitException or UnauthorizedAccessException)
        {
            if (current != Volatile.Read(ref generation))
            {
                return;
            }

            // A scope naming an object git no longer has (a commit rebased away, a turn's tree pruned) is not an error to hand
            // back as git's own sentence: the panel names it and opens the scope that still lists something.
            if (await ScopeIsGoneAsync(attemptedScope, workingDirectory, source.Token).ConfigureAwait(true))
            {
                AnnounceScopeGone(attemptedScope, workingDirectory);
                return;
            }

            SetMessage(LocText.Literal(exception.Message));
        }
        finally
        {
            if (current == Volatile.Read(ref generation))
            {
                IsLoading = false;
            }

            Interlocked.CompareExchange(ref loadSource, null, source);
            source.Dispose();
        }
    }

    /// <summary>
    /// Whether the scope this load asked for names something git no longer has: the commit of a commit scope, or the two trees
    /// of a turn scope. Asked of git directly (<c>rev-parse --verify</c>) rather than by reading the failure's wording: an
    /// object that is gone is a fact, and git's sentence for it is not a contract.
    /// </summary>
    private async Task<bool> ScopeIsGoneAsync(ChangeScope attempted, string workingDirectory, CancellationToken ct)
    {
        if (workingDirectory.Length == 0 || !Directory.Exists(workingDirectory))
        {
            return false;
        }

        try
        {
            // The suffixes are what make the question answerable: a bare object id resolves by syntax even with the object
            // itself deleted from the store, and `<id>^{commit}` / `<id>^{tree}` are the forms git only answers when it holds
            // the object.
            if (attempted == ChangeScope.Commit && Volatile.Read(ref selectedCommit) is { } commit)
            {
                return await git.RevParseAsync(workingDirectory, commit.Sha + "^{commit}", ct).ConfigureAwait(false) is null;
            }

            if (attempted == ChangeScope.ByTurn && selectedTurn is { } turn)
            {
                return turn.TreeAfter is { } after
                    && turn.TreeBefore is { } before
                    && (await git.RevParseAsync(workingDirectory, after + "^{tree}", ct).ConfigureAwait(false) is null
                        || await git.RevParseAsync(workingDirectory, before + "^{tree}", ct).ConfigureAwait(false) is null);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or GitException or UnauthorizedAccessException)
        {
            // Asking whether it is gone must not itself fail the load: an unanswerable question means the failure keeps its
            // own text.
            return false;
        }

        return false;
    }

    /// <summary>
    /// The scope lost what it pointed at: move to 「全部改动」 - the one comparison that still lists something - and say why.
    /// The sentence goes through the notification rather than the document's own line because the scope belongs to the panel:
    /// the reader may be looking at the file list, not at this document.
    /// </summary>
    private void AnnounceScopeGone(ChangeScope gone, string workingDirectory)
    {
        notifications.Notify(
            NotificationLevel.Info,
            new LocText(gone == ChangeScope.ByTurn
                ? InspectorStrings.Keys.ChangesPanelTurnGone
                : InspectorStrings.Keys.ChangesPanelCommitGone),
            default,
            "changes-scope:" + workingDirectory);
        SetScope(ChangeScope.All);
    }

    /// <param name="ct">Cancels the store read; the turn list only exists for a session.</param>
    /// <returns>True when the turn this document was showing is no longer in the store (and another one took its place).</returns>
    private async Task<bool> ReloadTurnsAsync(CancellationToken ct)
    {
        if (!context.HasSession)
        {
            return false;
        }

        var sessionId = context.SessionId;
        var showing = selectedTurn?.Turn;
        var stored = await BackgroundRead.RunAsync(token => checkpoints.ListAsync(sessionId, token), ct).ConfigureAwait(true);
        var wanted = stored.Where(static checkpoint => checkpoint.Turn > 0 && checkpoint.TreeAfter is not null).Reverse().ToArray();
        var existingByTurn = new Dictionary<int, TurnChoiceViewModel>(Turns.Count);
        for (var i = 0; i < Turns.Count; i++)
        {
            existingByTurn[Turns[i].Turn] = Turns[i];
        }

        var next = new List<TurnChoiceViewModel>(wanted.Length);
        for (var index = 0; index < wanted.Length; index++)
        {
            var checkpoint = wanted[index];
            next.Add(existingByTurn.TryGetValue(checkpoint.Turn, out var reused)
                ? reused
                : new TurnChoiceViewModel(
                    checkpoint.Turn,
                    InspectorStrings.ChangeTurnLabel(checkpoint.Turn, checkpoint.StartedAt),
                    checkpoint.TreeBefore,
                    checkpoint.TreeAfter,
                    SelectTurn,
                    checkpoint.StartedAt));
        }

        CollectionSync.Sync(Turns, next);

        OnPropertyChanged(nameof(HasNoTurns));
        var vanished = showing is { } turn && Turns.All(candidate => candidate.Turn != turn);
        if (selectedTurn is null || vanished)
        {
            SetSelectedTurn(Turns.FirstOrDefault());
        }

        return vanished;
    }

    private void SetMessage(LocText value)
    {
        message = value;
        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(HasMessage));
    }

    /// <summary>
    /// Re-reads the document's own texts and hands the refresh down to the turn entries and diff rows: a row never
    /// subscribes to <see cref="Loc.LanguageChanged"/> itself, one strong reference per row would keep the document alive.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the turn entries and diff rows
        // are bound on the thread that built the document.
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ScopeLabel));
        OnPropertyChanged(nameof(CompareBranchLabel));
        OnPropertyChanged(nameof(Message));
        foreach (var turn in Turns)
        {
            turn.RefreshText();
        }

        RefreshReviewTexts();
    }

    /// <summary>Drops the language subscription and cancels any in-flight diff; a gone document must not be refreshed later.</summary>
    public void Dispose()
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        picker.PropertyChanged -= OnPickerPropertyChanged;
        DisposeReviewGuideSubscription();
        Interlocked.Increment(ref generation);
        try
        {
            Interlocked.Exchange(ref loadSource, null)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed record BuiltChanges(
        List<FileDiffViewModel> Files, string RepositoryRoot, LocText Message, string? BaseCommit, DiffSource? Source);

    /// <summary>
    /// Hunk context of the changes view: only the changes and three lines around them are read. The unmodified stretches
    /// between hunks are "N unmodified lines" bars, loaded per file on demand (<see cref="LoadFullContextAsync"/>).
    /// </summary>
    private const int SummaryContextLines = 3;

    private sealed record DiffRead(IReadOnlyList<FileDiff> Diffs, string Prefix, LocText Message, string? BaseCommit, DiffSource? Source);

    /// <summary>The diff is read and mapped to view models on a pool thread; the caller applies it once.</summary>
    private async Task<BuiltChanges> BuildRowsAsync(
        string workingDirectory,
        ChangeScope selectedScope,
        TurnChoiceViewModel? turn,
        BranchChoiceViewModel? branch,
        UncommittedRead? uncommitted,
        bool ignoreWhitespace,
        CancellationToken ct)
    {
        var root = uncommitted?.Root ?? await git.GetRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false);
        if (root is null)
        {
            return new BuiltChanges([], workingDirectory, default, null, null);
        }

        // Only the changes are read up front; unmodified stretches stay unloaded until the user opens one.
        var read = await ReadDiffAsync(workingDirectory, root, selectedScope, turn, branch, SummaryContextLines, uncommitted, ignoreWhitespace, ct).ConfigureAwait(false);

        var builtFiles = new List<FileDiffViewModel>(read.Diffs.Count);
        foreach (var diff in read.Diffs)
        {
            ct.ThrowIfCancellationRequested();
            builtFiles.Add(new FileDiffViewModel(diff, read.Prefix));
        }

        return new BuiltChanges(builtFiles, root, read.Message, read.BaseCommit, read.Source);
    }

    /// <summary>The whole-file diffs of <paramref name="files"/> under the same refs as the loaded set.</summary>
    private Task<IReadOnlyList<FileDiff>> ReadWholeAsync(DiffSource source, IReadOnlyList<FileDiff> files, CancellationToken ct)
    {
        var paths = new List<string>(files.Count * 2);
        foreach (var file in files)
        {
            // ":(top)" anchors at the repository root (diff paths are root-relative); a rename needs both sides for git to pair them.
            if (file.NewPath is { Length: > 0 } newPath)
            {
                paths.Add(":(top)" + newPath);
            }

            if (file.OldPath is { Length: > 0 } oldPath && !string.Equals(oldPath, file.NewPath, StringComparison.Ordinal))
            {
                paths.Add(":(top)" + oldPath);
            }
        }

        return git.GetDiffAsync(
            source.WorkingDirectory,
            new GitDiffOptions
            {
                From = source.From,
                To = source.To,
                Paths = paths,
                ContextLines = GitCli.FullContextLines,
                IgnoreWhitespace = source.IgnoreWhitespace,
            },
            ct);
    }

    /// <param name="uncommitted">The working tree read the uncommitted scope was fingerprinted with; its HEAD is reused.</param>
    private async Task<DiffRead> ReadDiffAsync(
        string workingDirectory,
        string root,
        ChangeScope selectedScope,
        TurnChoiceViewModel? turn,
        BranchChoiceViewModel? branch,
        int contextLines,
        UncommittedRead? uncommitted,
        bool ignoreWhitespace,
        CancellationToken ct)
    {
        var relative = Path.GetRelativePath(root, workingDirectory).Replace(Path.DirectorySeparatorChar, '/');
        var prefix = string.Equals(relative, ".", StringComparison.Ordinal) ? string.Empty : relative + "/";

        if (selectedScope == ChangeScope.ByTurn)
        {
            if (turn is not { TreeAfter: { } after })
            {
                return new DiffRead([], prefix, default, null, null);
            }

            return new DiffRead(
                await git.GetTreeDiffAsync(workingDirectory, turn.TreeBefore, after, contextLines, ct).ConfigureAwait(false),
                prefix,
                default,
                null,
                new DiffSource(workingDirectory, turn.TreeBefore, after) { IgnoreWhitespace = ignoreWhitespace });
        }

        if (selectedScope == ChangeScope.Commit)
        {
            var commit = Volatile.Read(ref selectedCommit);
            return new DiffRead(
                await ReadCommitDiffAsync(workingDirectory, contextLines, ct).ConfigureAwait(false),
                prefix,
                default,
                null,
                commit is { ParentSha: { } parent } ? new DiffSource(workingDirectory, parent, commit.Sha) { IgnoreWhitespace = ignoreWhitespace } : null);
        }

        if (selectedScope == ChangeScope.All)
        {
            if (branch is null)
            {
                return new DiffRead([], prefix, InspectorStrings.ChangesCompareBranchNoneText(), null, null);
            }

            if (await git.GetCurrentBranchAsync(workingDirectory, ct).ConfigureAwait(false) is null)
            {
                return new DiffRead([], prefix, InspectorStrings.ChangesCompareBranchNoCurrentBranchText(), null, null);
            }

            var mergeBase = await git.GetMergeBaseAsync(workingDirectory, branch.RefName, "HEAD", ct).ConfigureAwait(false);
            if (mergeBase is null)
            {
                return new DiffRead([], prefix, InspectorStrings.ChangesCompareBranchNoCommonHistoryText(), null, null);
            }

            var branchDiffs = await git.GetDiffAsync(
                    workingDirectory,
                    new GitDiffOptions
                    {
                        From = mergeBase,
                        To = "HEAD",
                        Paths = ["."],
                        ContextLines = contextLines,
                        IgnoreWhitespace = ignoreWhitespace,
                    },
                    ct)
                .ConfigureAwait(false);
            return new DiffRead(branchDiffs, prefix, default, mergeBase, new DiffSource(workingDirectory, mergeBase, "HEAD") { IgnoreWhitespace = ignoreWhitespace });
        }

        var head = uncommitted is null ? await git.RevParseAsync(workingDirectory, "HEAD", ct).ConfigureAwait(false) : uncommitted.Head;
        var diffs = await git.GetDiffAsync(
                workingDirectory,
                new GitDiffOptions
                {
                    From = head is null ? null : "HEAD",
                    IncludeUntracked = true,
                    Paths = ["."],
                    ContextLines = contextLines,
                    IgnoreWhitespace = ignoreWhitespace,
                },
                ct)
            .ConfigureAwait(false);
        return new DiffRead(diffs, prefix, default, head, new DiffSource(workingDirectory, head is null ? null : "HEAD", null) { IgnoreWhitespace = ignoreWhitespace });
    }
}
