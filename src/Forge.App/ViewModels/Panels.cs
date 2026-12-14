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

/// <summary>The working context the right-hand panels follow: the active session's directory and its project root.</summary>
internal sealed record PanelContext(string SessionId, string WorkingDirectory, string? ProjectRoot)
{
    public static PanelContext Empty { get; } = new(string.Empty, string.Empty, null);

    public bool HasSession => SessionId.Length > 0;

    /// <summary>
    /// True when a <see cref="ReviewStore.Changed"/> event names this context's scope: the session shown and the directory it
    /// runs in, which is what the review rows are queried with. The session is compared ordinally (an id is one string) and the
    /// directory the way the file system spells it, because a store hands back the spelling its writer used - the session's own
    /// directory.
    /// </summary>
    internal bool CoversReviewScope(string workspacePath, string sessionId) =>
        HasSession
        && string.Equals(SessionId, sessionId, StringComparison.Ordinal)
        && string.Equals(
            WorkingDirectory,
            workspacePath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// False for an agent-session tab: only the root session owns the branch and the remote, so the git row there keeps its
    /// reads, its commit form and hides pull, push, the pull request menu, discard, amend and stash (forge-app "Agent 会话的
    /// 界面与接线"). A session the user drives commits its own paths - see <see cref="GitCommits"/>.
    /// </summary>
    public bool GitWrites { get; init; } = true;

    /// <summary>
    /// Whether the git row offers the commit form. True wherever a commit can land at all: the root's tab and a session the
    /// user opened under it, whose steps, <c>git_commit</c> tool and commit form all commit only its own paths.
    /// </summary>
    public bool GitCommits { get; init; } = true;
}

// ---------------------------------------------------------------- files

/// <summary>
/// What a file row can do, supplied by the panel that owns the tree. Every row command and every context-menu item goes
/// through this table, so the files tree and the artifacts tree share one row type and one menu instead of two copies: a
/// panel that cannot reveal or delete simply passes null and the menu drops the item.
/// </summary>
internal sealed record FileRowActions(
    Action<string> Open,
    Action<string> OpenInNewTab,
    Func<string, string> FullPath,
    Func<string, Task>? Reveal = null,
    Func<string, CancellationToken, Task>? Trash = null,

    /// <summary>The 复制/粘贴 pair both trees offer; a panel built without one simply omits both items.</summary>
    FileClipboardActions? Clipboard = null,

    /// <summary>Whether a reply of the session named this path; only the artifacts tree answers it.</summary>
    Func<string, bool>? IsNamed = null);

/// <summary>The file clipboard of a row menu: 复制 remembers the row's path, 粘贴 writes it into the row's own folder.</summary>
internal sealed record FileClipboardActions(
    Action<string> Remember,
    Func<string, CancellationToken, Task> PasteInto,
    Func<bool> HasRemembered);

/// <summary>
/// The working tree's git status as the <c>全部</c> tree draws it: one letter per changed path and the folders that hold at
/// least one of them. Built once per refresh (on a pool thread, like the index it decorates) and shared read-only by every
/// row, so a rebuild never re-reads it per node.
/// </summary>
internal sealed class FileStatusMap
{
    /// <summary>No status at all: a directory outside a repository, an unreadable one, and the artifacts tree's paths.</summary>
    public static readonly FileStatusMap None = new([], []);

    private readonly Dictionary<string, string> letters;
    private readonly HashSet<string> folders;

    private FileStatusMap(Dictionary<string, string> letters, HashSet<string> folders)
    {
        this.letters = letters;
        this.folders = folders;
    }

    /// <summary>
    /// The status of every entry, keyed the way the tree names its rows (session-relative): an entry outside the session
    /// directory (<paramref name="prefix"/>) is another worktree's file and is dropped.
    /// </summary>
    public static FileStatusMap From(IReadOnlyList<GitStatusEntry> entries, string prefix)
    {
        if (entries.Count == 0)
        {
            return None;
        }

        var letters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var path = entry.Path.Replace('\\', '/');
            if (prefix.Length > 0)
            {
                if (!path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                path = path[prefix.Length..];
            }

            if (path.Length == 0)
            {
                continue;
            }

            letters[path] = Letter(entry);
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            {
                folders.Add(path[..slash]);
            }
        }

        return new FileStatusMap(letters, folders);
    }

    /// <summary>The row's letter (A/M/D/R/C/U), or empty for a path git reports as unchanged.</summary>
    public string LetterFor(string relativePath) => letters.TryGetValue(relativePath, out var letter) ? letter : string.Empty;

    /// <summary>Whether this folder holds a changed file at any depth.</summary>
    public bool HoldsChanges(string relativeDirectory) => folders.Contains(relativeDirectory);

    /// <summary>The one letter a status entry gets: added, modified, deleted, renamed, copied or conflicted.</summary>
    public static string Letter(GitStatusEntry entry) => entry.Kind switch
    {
        GitStatusKind.Untracked => "A",
        GitStatusKind.Renamed => "R",
        GitStatusKind.Copied => "C",
        GitStatusKind.Unmerged => "U",
        _ => entry.IsStaged ? entry.IndexStatus switch
        {
            GitEntryStatus.Added => "A",
            GitEntryStatus.Deleted => "D",
            GitEntryStatus.Renamed => "R",
            _ => "M",
        }
        : entry.WorkTreeStatus switch
        {
            GitEntryStatus.Added => "A",
            GitEntryStatus.Deleted => "D",
            _ => "M",
        },
    };
}

/// <summary>
/// One node of the lazy file tree. Children come from the immutable <see cref="FileIndex"/>, and the tree is shown as one
/// flat, virtualized list of the rows that are currently visible (see <see cref="FlatTree{T}"/>).
/// </summary>
internal sealed class FileNodeViewModel : ObservableObject, IFlatTreeNode<FileNodeViewModel>
{
    private readonly FileIndex index;
    private readonly FileStatusMap status;
    private readonly FileRowActions actions;
    private readonly Action<FileNodeViewModel> expansionChanged;
    private readonly FileNodeViewModel? parent;
    private readonly List<FileNodeViewModel> children = [];
    private int guideMask;
    private bool isExpanded;

    public FileNodeViewModel(
        FileEntry entry,
        FileIndex index,
        FileStatusMap status,
        FileRowActions actions,
        int depth,
        FileNodeViewModel? parent,
        Action<FileNodeViewModel> expansionChanged)
    {
        Name = entry.Name;
        RelativePath = entry.RelativePath;
        IsDirectory = entry.IsDirectory;
        Depth = depth;
        StatusLetter = entry.IsDirectory ? string.Empty : status.LetterFor(entry.RelativePath);
        HoldsChanges = entry.IsDirectory && status.HoldsChanges(entry.RelativePath);
        this.index = index;
        this.status = status;
        this.actions = actions;
        this.expansionChanged = expansionChanged;
        this.parent = parent;
        guideMask = GuideMaskOf(parent);
        ToggleCommand = new RelayCommand(Toggle);
        OpenInNewTabCommand = new RelayCommand(() => actions.OpenInNewTab(RelativePath));
        RevealCommand = new RelayCommand(() => _ = actions.Reveal?.Invoke(actions.FullPath(RelativePath)));
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => actions.Trash is not null);
        if (actions.Clipboard is { } clipboard)
        {
            CopyCommand = new RelayCommand(() => clipboard.Remember(FullPath));
            PasteCommand = new AsyncRelayCommand(PasteAsync, () => clipboard.HasRemembered());
        }
    }

    public string Name { get; }

    public string RelativePath { get; }

    public bool IsDirectory { get; }

    /// <summary>
    /// The status letter the row draws at its right edge (A added, M modified, D deleted, R renamed, C copied,
    /// U conflicted); empty for a folder and for a file git reports as unchanged.
    /// </summary>
    public string StatusLetter { get; }

    /// <summary>
    /// A folder that holds at least one changed file at any depth: its name takes the one "something below here changed"
    /// colour, because the folder itself has no A/M/D of its own. Always false for a file.
    /// </summary>
    public bool HoldsChanges { get; }

    public bool IsAdded => StatusLetter == "A";

    public bool IsModified => StatusLetter == "M";

    public bool IsDeleted => StatusLetter == "D";

    public bool IsRenamed => StatusLetter is "R" or "C";

    public bool IsConflicted => StatusLetter == "U";

    public int Depth { get; }

    /// <summary>The guide lines of this row: one step per expanded ancestor folder, aligned to that ancestor's chevron.</summary>
    public IReadOnlyList<IndentMark> Guides => IndentMarks.ForMask(guideMask);

    /// <summary>The file or folder icon drawn before the name; an expanded folder shows the open shape.</summary>
    public Geometry Icon => IsDirectory
        ? (isExpanded ? TreeIcons.FolderOpen : TreeIcons.Folder)
        : TreeIcons.File;

    public IReadOnlyList<FileNodeViewModel> Children => children;

    /// <summary>Opens a file or folds a folder: the row's own click, and the menu's 打开.</summary>
    public RelayCommand ToggleCommand { get; }

    public RelayCommand OpenInNewTabCommand { get; }

    /// <summary>Shows the row in the OS file manager; does nothing when the panel has nowhere to reveal it.</summary>
    public RelayCommand RevealCommand { get; }

    /// <summary>Moves the row to the OS recycle bin; disabled when the panel was built without a trash.</summary>
    public AsyncRelayCommand DeleteCommand { get; }

    /// <summary>Remembers this row's path for 粘贴; null when the panel has no file clipboard.</summary>
    public RelayCommand? CopyCommand { get; }

    /// <summary>Pastes the remembered path into this row's folder; null when the panel has no file clipboard.</summary>
    public AsyncRelayCommand? PasteCommand { get; }

    /// <summary>The row's absolute path, as the clipboard and the reveal/trash verbs need it.</summary>
    public string FullPath => actions.FullPath(RelativePath);

    /// <summary>Whether the panel can show this row in the OS file manager; the menu drops the item when it cannot.</summary>
    public bool CanReveal => actions.Reveal is not null;

    /// <summary>Whether the panel can move this row to the OS recycle bin.</summary>
    public bool CanDelete => actions.Trash is not null;

    /// <summary>Whether the session's own replies named this path: the artifacts tree's dot, always false in the files tree.</summary>
    public bool IsNamed => actions.IsNamed?.Invoke(RelativePath) == true;

    /// <summary>Chevron points right when collapsed, down when expanded.</summary>
    public bool ChevronRotated => isExpanded;

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (Apply(value))
            {
                expansionChanged(this);
            }
        }
    }

    /// <summary>
    /// Opens a row of a tree being rebuilt off the UI thread, the way the panel remembers it: the panel already counts the
    /// folder as open, so it is not told - its notifications reach bound controls, which only the UI thread may touch.
    /// </summary>
    internal void Restore() => Apply(true);

    private bool Apply(bool value)
    {
        if (!Set(ref isExpanded, value))
        {
            return false;
        }

        OnPropertyChanged(nameof(ChevronRotated));
        OnPropertyChanged(nameof(Icon));
        if (value)
        {
            LoadChildren();
        }

        foreach (var child in children)
        {
            child.RefreshGuideMask();
        }

        return true;
    }

    private void Toggle()
    {
        if (IsDirectory)
        {
            IsExpanded = !IsExpanded;
            return;
        }

        actions.Open(RelativePath);
    }

    private async Task DeleteAsync(CancellationToken ct)
    {
        if (actions.Trash is { } trash)
        {
            await trash(FullPath, ct).ConfigureAwait(true);
        }
    }

    /// <summary>Pastes the remembered path beside this row: the folder the row lives in is the target.</summary>
    internal async Task PasteAsync(CancellationToken ct)
    {
        if (actions.Clipboard is { } clipboard && Path.GetDirectoryName(FullPath) is { Length: > 0 } directory)
        {
            await clipboard.PasteInto(directory, ct).ConfigureAwait(true);
        }
    }

    private void LoadChildren()
    {
        if (!IsDirectory || children.Count > 0)
        {
            return;
        }

        foreach (var entry in index.List(RelativePath))
        {
            children.Add(new FileNodeViewModel(entry, index, status, actions, Depth + 1, this, expansionChanged));
        }
    }

    /// <summary>The levels whose expanded ancestor folder draws a guide line above this row.</summary>
    private static int GuideMaskOf(FileNodeViewModel? parent) =>
        parent is null
            ? 0
            : parent.guideMask | (parent.isExpanded && parent.Depth < 31 ? 1 << parent.Depth : 0);

    /// <summary>Recomputes this node's guide mask after an ancestor expanded or collapsed, then its subtree.</summary>
    private void RefreshGuideMask()
    {
        var next = GuideMaskOf(parent);
        if (next == guideMask)
        {
            return;
        }

        guideMask = next;
        OnPropertyChanged(nameof(Guides));
        foreach (var child in children)
        {
            child.RefreshGuideMask();
        }
    }
}

/// <summary>
/// One row of <c>已改动</c>: the path, and at the far right the diff line counts followed by the status letter. A file
/// whose counts could not be read (no HEAD yet, an unreadable diff) shows the status letter alone, and so does a binary
/// file: a patch of a binary change has no line counts, so "+0 -0" would be a lie.
/// <para>The status description is kept as a <see cref="LocText"/> and resolved when the tooltip is read, so the row shows
/// the current language whenever the panel re-raises it. A row never subscribes to <see cref="Loc.LanguageChanged"/>: one
/// strong reference per row would keep the whole panel alive.</para>
/// </summary>
internal sealed class ChangedFileViewModel : ObservableObject
{
    private readonly LocText description;

    public ChangedFileViewModel(
        string path,
        string status,
        int? insertions,
        int? deletions,
        bool isBinary,
        LocText description)
    {
        Path = path;
        Status = status;
        Insertions = insertions;
        Deletions = deletions;
        IsBinary = isBinary;
        this.description = description;
    }

    public string Path { get; }

    public string Status { get; }

    public int? Insertions { get; }

    public int? Deletions { get; }

    public bool IsBinary { get; }

    /// <summary>Staged, staged and unstaged, or the working tree: the tooltip of the row.</summary>
    public string Description => description.Resolve();

    public string Meta => ChangeBadge.Format(Status, Insertions, Deletions, IsBinary);

    public string Display => Path + "  " + Meta;

    /// <summary>Re-reads the description after a language switch; the owning panel calls this, the row never listens itself.</summary>
    internal void RefreshText() => OnPropertyChanged(nameof(Description));
}

/// <summary>The line-count half of a <c>已改动</c> row: counts are shown only when the diff reported them.</summary>
internal static class ChangeBadge
{
    /// <summary>"+N -N M", or the status letter alone when the counts are unknown or the file is binary.</summary>
    public static string Format(string statusLetter, int? insertions, int? deletions, bool isBinary)
    {
        if (isBinary || insertions is not { } added || deletions is not { } removed)
        {
            return statusLetter;
        }

        return "+" + TextFormat.Id(added) + " -" + TextFormat.Id(removed) + " " + statusLetter;
    }
}

/// <summary>
/// The right-top "文件" tool: a lazy tree of everything (<c>全部</c>) and the git status list with M/A/D/?? badges
/// (<c>已改动</c>). Both refresh on turn end and on a debounced file-system watcher; the tree is rebuilt off the dispatcher
/// and re-applied as one virtualized row list, keeping every expanded folder and the row order. The panel's own texts are
/// resolved from <see cref="Loc"/> on every read and re-raised when the language changes.
/// </summary>
internal sealed class FilesPanelViewModel : NotifyingObject, IDisposable
{
    private readonly GitCli git;
    private readonly Action<string> openFile;
    private readonly Action<string> openFileInNewTab;
    private readonly Action<string> openChanges;
    private readonly ChangesViewModel? changeReview;
    private readonly ChangedFileTree changedTree;
    private readonly FlatTree<FileNodeViewModel> tree = new();
    private readonly HashSet<string> expandedPaths = new(StringComparer.OrdinalIgnoreCase);
    private FileIndex? index;

    /// <summary>The status read the shown tree was marked from; with the index it decides whether a tick changes the tree at all.</summary>
    private WorkingTreeStatus? treeStatus;
    private FileSystemWatcher? watcher;
    private DispatcherTimer? watcherTimer;

    /// <summary>Which watcher events reach the refresh (read on the watcher's pool threads).</summary>
    private WorkingTreeEvents? treeEvents;

    /// <summary>1 once an event since the last tick could change which files exist; the tick then re-reads the index.</summary>
    private int listingChanged;
    private CountsSnapshot? countsSnapshot;
    private readonly Func<string, CancellationToken, Task<Dictionary<string, LineCount>>>? lineCountsFactory;
    private readonly Func<string, Task> reveal;
    private readonly Func<string, CancellationToken, Task>? trash;
    private readonly Git.GitSyncViewModel? gitSync;
    private readonly FileClipboard clipboard;
    private readonly INotifications? notifications;
    private LocText error;
    private bool isLoading;
    private int selectedTab;
    private int refreshGeneration;

    /// <summary>The thread the panel was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    public FilesPanelViewModel(GitCli git, Action<string> openFile, Action<string> openFileInNewTab, Action<string> openChanges)
        : this(
            git,
            openFile,
            openFileInNewTab,
            openChanges,
            lineCountsFactory: null,
            changeReview: null,
            reveal: static _ => Task.CompletedTask,
            trash: null)
    {
    }

    internal FilesPanelViewModel(
        GitCli git,
        Action<string> openFile,
        Action<string> openFileInNewTab,
        Action<string> openChanges,
        Func<string, CancellationToken, Task<Dictionary<string, LineCount>>>? lineCountsFactory,
        ChangesViewModel? changeReview = null,
        Git.GitSyncViewModel? gitSync = null,
        Func<string, Task>? reveal = null,
        Func<string, CancellationToken, Task>? trash = null,
        FileClipboard? clipboard = null,
        INotifications? notifications = null)
    {
        this.git = git;
        this.gitSync = gitSync;
        this.reveal = reveal ?? (static _ => Task.CompletedTask);
        this.trash = trash;
        this.clipboard = clipboard ?? new FileClipboard();
        this.openFile = openFile;
        this.openFileInNewTab = openFileInNewTab;
        this.openChanges = openChanges;
        this.lineCountsFactory = lineCountsFactory;
        this.changeReview = changeReview;
        this.notifications = notifications;
        changedTree = new ChangedFileTree(OpenChanged);
        changedTree.FoldingChanged += OnChangedFoldingChanged;
        ToggleChangedFoldingCommand = new RelayCommand(() => changedTree.SetAllExpanded(changedTree.IsAllCollapsed));
        CollapseAllFilesCommand = new AsyncRelayCommand(CollapseAllFilesAsync, () => expandedPaths.Count > 0, OnFailed);
        if (changeReview is not null)
        {
            changeReview.Files.CollectionChanged += OnChangeReviewFilesChanged;
            changeReview.PropertyChanged += OnChangeReviewPropertyChanged;
            changeReview.FocusRequested += OnFocusRequested;
            RebuildChangedTree();
            changedTree.SetSelected(changeReview.SelectedFile);
        }

        if (gitSync is not null)
        {
            changedTree.PicksChanged += OnPicksChanged;
        }

        ChangedCommand = new AsyncRelayCommand(ct => RefreshAsync(ct), () => true, OnFailed);
        AllTabCommand = new RelayCommand(() => SelectedTab = 0);
        ChangedTabCommand = new RelayCommand(() => SelectedTab = 1);
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The visible rows of the "全部" tree, in display order; the view virtualizes this one list.</summary>
    public RangeObservableCollection<FileNodeViewModel> Rows => tree.Rows;

    /// <summary>The legacy status rows; the shared diff view model is the review surface.</summary>
    public ObservableCollection<ChangedFileViewModel> Changes { get; } = [];

    public ChangesViewModel? ChangeReview => changeReview;

    /// <summary>
    /// The git row at the bottom of the panel: branch, ahead/behind and the three sync verbs for the active session's
    /// worktree. It sits here because the 已改动 tree compares against a local ref, and only a fetch makes that ref current.
    /// </summary>
    public Git.GitSyncViewModel? Git => gitSync;

    /// <summary>The 已改动 tab's rows: the shared change set as a folder tree (virtualized flat list).</summary>
    public RangeObservableCollection<ChangedTreeNodeViewModel> ChangedRows => changedTree.Rows;

    internal ChangedFileTree ChangedTree => changedTree;

    /// <summary>Folds or unfolds every folder of the changed tree.</summary>
    public RelayCommand ToggleChangedFoldingCommand { get; }

    /// <summary>
    /// Folds every folder the 全部 tree has open. The tree keeps its open folders in <see cref="expandedPaths"/>, so
    /// clearing that set and rebuilding is the same thing a collapse of each folder would do, in one pass.
    /// </summary>
    public AsyncRelayCommand CollapseAllFilesCommand { get; }

    /// <summary>Whether the 全部 tree currently has a folder open, which is when the collapse-all tool is worth showing.</summary>
    public bool HasExpandedFiles => expandedPaths.Count > 0;

    private async Task CollapseAllFilesAsync(CancellationToken ct)
    {
        expandedPaths.Clear();
        await RefreshAsync(ct).ConfigureAwait(true);
    }

    /// <summary>The 全部 tab's own fold-all tool: visible only while it has a folder to fold.</summary>
    public bool ShowCollapseAllButton => !ShowSharedChanges && HasExpandedFiles;

    public bool ShowFoldingButton => ShowSharedChanges;

    public bool IsChangedFolded => changedTree.IsAllCollapsed;

    public bool IsChangedUnfolded => !IsChangedFolded;

    /// <summary>Tooltip/name of the fold toggle: what pressing it does now.</summary>
    public string FoldingToggleText => IsChangedFolded ? ChangesPickerStrings.ChangesPickerExpandAll : ChangesPickerStrings.ChangesPickerCollapseAll;

    public bool HasSharedChanges => changeReview is not null;

    public AsyncRelayCommand ChangedCommand { get; }

    public RelayCommand AllTabCommand { get; }

    public RelayCommand ChangedTabCommand { get; }

    public PanelContext Context { get; private set; } = PanelContext.Empty;

    public int SelectedTab
    {
        get => selectedTab;
        set
        {
            if (SetAndNotify(ref selectedTab, value, nameof(IsAllTab)))
            {
                OnPropertyChanged(nameof(IsChangedTab));
                OnPropertyChanged(nameof(ShowSharedChanges));
                OnPropertyChanged(nameof(ShowFallbackChanges));
                OnPropertyChanged(nameof(ShowFoldingButton));
                RaisePanelState();
            }
        }
    }

    public bool IsAllTab => selectedTab == 0;

    public bool IsChangedTab => selectedTab == 1;

    public bool ShowSharedChanges => IsChangedTab && changeReview is not null;

    public bool ShowFallbackChanges => IsChangedTab && changeReview is null;

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (Set(ref isLoading, value))
            {
                RaisePanelState();
            }
        }
    }

    /// <summary>
    /// Whether the active tab has any row. The panel's state layer only speaks when it does not: a list the reader can see is
    /// never replaced by a spinner or an error, and a failure that happens beside one goes to a notification instead.
    /// </summary>
    private bool ActiveTabHasRows => IsAllTab ? AllCount > 0 : ChangedCount > 0;

    /// <summary>Nothing to show yet and a read in flight: a spinner rather than an empty list that reads as "no changes".</summary>
    public bool ShowsLoadingState => IsLoading && error.IsEmpty && !ActiveTabHasRows;

    /// <summary>Nothing to show and the read failed: the only place the reason and the retry reach the user.</summary>
    public bool ShowsReadFailure => !error.IsEmpty && !ActiveTabHasRows;

    /// <summary>The reason behind <see cref="ShowsReadFailure"/>, for the hint on the retry line.</summary>
    public string ReadFailureText => error.Resolve();

    /// <summary>
    /// The "全部" tab's badge: every file the index holds. The tree is lazy, so this is the index's count rather than the
    /// rows on screen — collapsing a folder must not shrink "all files".
    /// </summary>
    public int AllCount => index?.FileCount ?? 0;

    /// <summary>The "已改动" tab's badge: one per row of <see cref="Changes"/>.</summary>
    public int ChangedCount => changeReview?.Files.Count ?? Changes.Count;

    /// <summary>
    /// The tabs' accessible names. Assistive technology replaces a button's content with this name, so the badge's number has
    /// to appear here or the count would be invisible to it.
    /// </summary>
    public string AllTabName => InspectorStrings.FilesAllCountName(AllCount);

    public string ChangedTabName => InspectorStrings.FilesChangedCountName(ChangedCount);

    /// <summary>Re-raises everything the toolbar reads off the two counts: the badges, the accessible names and the state layer.</summary>
    private void RaiseCounts()
    {
        OnPropertyChanged(nameof(AllCount));
        OnPropertyChanged(nameof(ChangedCount));
        OnPropertyChanged(nameof(AllTabName));
        OnPropertyChanged(nameof(ChangedTabName));
        RaisePanelState();
    }

    /// <summary>Re-raises what the state layer reads: its two branches and the reason behind the failing one.</summary>
    private void RaisePanelState()
    {
        OnPropertyChanged(nameof(ShowsLoadingState));
        OnPropertyChanged(nameof(ShowsReadFailure));
        OnPropertyChanged(nameof(ReadFailureText));
    }

    private void OnChangeReviewFilesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        RaiseCounts();
        if (changeReview is not null)
        {
            RebuildChangedTree();
        }
    }

    /// <summary>
    /// Whether the 已改动 rows can be picked for the dock: only the uncommitted scope lists what a commit would take, and only
    /// the root session writes git.
    /// </summary>
    public bool CanPick => gitSync is { ShowsDock: true } && changeReview?.SelectedScope == ChangeScope.Uncommitted;

    internal ChangedFileTree ChangedTreeForPicking => changedTree;

    /// <summary>Whether "select viewed / unviewed files" may answer: not while the marks are still being read onto new rows.</summary>
    public bool CanPickByViewed => CanPick && changeReview?.MarksReady == true;

    private void RebuildChangedTree()
    {
        changedTree.Replace(changeReview!.Files);
        changedTree.Prune(CanPick);
        if (gitSync is not null)
        {
            // Every rebuild states the pick to the dock again: the dock forgets it on a worktree switch, the tree may not.
            OnPicksChanged();
        }
    }

    private void OnPicksChanged() => gitSync?.SetPicked([.. changedTree.Picked]);

    private void OnChangeReviewPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(ChangesViewModel.SelectedFile), StringComparison.Ordinal))
        {
            changedTree.SetSelected(changeReview?.SelectedFile);
        }
    }

    /// <summary>
    /// The document put a file in front (the previous/next-file keys, the review guide, a click in the tree): the changed tree
    /// opens the folders on the way to it and asks the view to bring its row into sight. Only this path expands - a rebuild
    /// re-marks the same file many times a minute and must leave the reader's folded folders alone.
    /// </summary>
    private void OnFocusRequested(FileDiffViewModel file)
    {
        if (changedTree.Reveal(file) is { } row)
        {
            RevealRequested?.Invoke(row);
        }
    }

    /// <summary>Asks the view to scroll one revealed row into the list's viewport.</summary>
    public event Action<ChangedTreeNodeViewModel>? RevealRequested;

    private void OnChangedFoldingChanged()
    {
        OnPropertyChanged(nameof(IsChangedFolded));
        OnPropertyChanged(nameof(IsChangedUnfolded));
        OnPropertyChanged(nameof(FoldingToggleText));
    }

    /// <summary>Why the last refresh failed, in the language of the moment it is read; null when it did not fail.</summary>
    public string? Error => error.IsEmpty ? null : error.Resolve();

    public void Attach(PanelContext context)
    {
        // The file tree, its expansion and the changed-file list belong to the directory, not to the session: a tab switch
        // inside one worktree (a restore, a promotion that reopens a tab, two sessions of one branch) keeps them. Only the
        // session's review marks follow, and the changes panel attaches on its own for those.
        var sameWorkspace = context.HasSession
            && Context.HasSession
            && index is not null
            && string.Equals(Context.WorkingDirectory, context.WorkingDirectory, StringComparison.OrdinalIgnoreCase);
        var changed = !string.Equals(Context.SessionId, context.SessionId, StringComparison.Ordinal);
        Context = context;
        OnPropertyChanged(nameof(Context));
        RaiseCounts();
        if (sameWorkspace)
        {
            return;
        }

        if (changed)
        {
            expandedPaths.Clear();
            tree.Clear();
            Changes.Clear();
            index = null;
            Volatile.Write(ref countsSnapshot, null);
        }

        RestartWatcher();
        _ = RefreshAsync(refreshChangeReview: false, fromWatcher: false, ct: CancellationToken.None);
    }

    public Task RefreshAsync(CancellationToken ct) => RefreshAsync(refreshChangeReview: true, fromWatcher: false, ct: ct);

    private async Task RefreshAsync(bool refreshChangeReview, bool fromWatcher, bool keepIndex = false, CancellationToken ct = default)
    {
        var context = Context;
        if (!context.HasSession || !Directory.Exists(context.WorkingDirectory))
        {
            tree.Clear();
            if (changeReview is null)
            {
                Changes.Clear();
            }

            index = null;
            if (changeReview is not null && refreshChangeReview)
            {
                await changeReview.LoadAsync(ct).ConfigureAwait(true);
            }

            RaiseCounts();
            return;
        }

        var generation = Interlocked.Increment(ref refreshGeneration);
        var dockTold = !fromWatcher;
        IsLoading = true;
        try
        {
            var workingDirectory = context.WorkingDirectory;
            var expanded = new HashSet<string>(expandedPaths, StringComparer.OrdinalIgnoreCase);
            var reuse = keepIndex ? index : null;
            var marked = reuse is null ? null : treeStatus;
            var built = await Task.Run(() => BuildTreeAsync(workingDirectory, reuse, marked, expanded, ct), ct).ConfigureAwait(true);
            if (!dockTold)
            {
                dockTold = true;
                gitSync?.NotifyWorkingTreeChanged(built.Status);
            }

            var status = changeReview is null
                ? await Task.Run(() => ReadStatusAsync(workingDirectory, built.Status, ct), ct).ConfigureAwait(true)
                : null;
            if (generation != Volatile.Read(ref refreshGeneration))
            {
                return;
            }

            index = built.Index;
            treeStatus = built.Status;
            if (built.Rows is not null)
            {
                tree.Replace(built.Rows);
            }

            if (status is not null)
            {
                Changes.Clear();
                foreach (var change in status)
                {
                    Changes.Add(change);
                }
            }
            else if (refreshChangeReview)
            {
                await changeReview!.LoadAsync(ct).ConfigureAwait(true);
            }
            else if (fromWatcher)
            {
                await changeReview!.RefreshFromFileSystemChangeAsync(built.Status, ct).ConfigureAwait(true);
            }

            error = default;
            RaiseCounts();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or GitException or UnauthorizedAccessException)
        {
            error = LocText.Literal(exception.Message);
            RaisePanelState();

            // The tree failed, not the change: the dock reads the status for itself.
            if (!dockTold)
            {
                gitSync?.NotifyWorkingTreeChanged();
            }

            // A list still on screen is not taken away for a failed read of its replacement; the failure says so beside it,
            // once per worktree rather than once per watcher tick.
            if (ActiveTabHasRows)
            {
                notifications.Notify(
                    NotificationLevel.Warning,
                    new LocText(InspectorStrings.Keys.FilesReadFailed),
                    error,
                    "files-read:" + context.WorkingDirectory);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref refreshGeneration))
            {
                IsLoading = false;
            }
        }
    }

    /// <summary>Index, node view models and visible rows are all built here, on a pool thread.</summary>
    /// <param name="reuse">The index to keep when nothing since it was read can have added, removed or renamed a file; null reads it again.</param>
    /// <param name="marked">The status read the shown tree was marked from, when <paramref name="reuse"/> is the shown index.</param>
    /// <returns>
    /// The tree - no rows when the kept index and an unchanged status would rebuild the very tree on screen (a file written
    /// again, the common tick while an agent works: replacing the rows re-lays and re-draws the whole list for nothing) - and
    /// the status read it was marked from (null when there was none) for the panels that follow it.
    /// </returns>
    private async Task<(FileIndex Index, List<FileNodeViewModel>? Rows, WorkingTreeStatus? Status)> BuildTreeAsync(
        string workingDirectory,
        FileIndex? reuse,
        WorkingTreeStatus? marked,
        HashSet<string> expanded,
        CancellationToken ct)
    {
        // The status read runs beside the index walk: the tree decorates what it lists, it never waits twice for git.
        var indexTask = reuse is null ? FileIndex.BuildAsync(workingDirectory, git, ct) : Task.FromResult(reuse);
        var statusTask = ReadFileStatusAsync(workingDirectory, ct);
        var built = await indexTask.ConfigureAwait(false);
        var (status, read) = await statusTask.ConfigureAwait(false);
        if (reuse is not null && read is not null && marked is not null && marked.Describes(workingDirectory)
            && read.Entries.SequenceEqual(marked.Entries))
        {
            return (reuse, null, read);
        }

        var actions = new FileRowActions(
            openFile,
            openFileInNewTab,
            path => Path.Combine(workingDirectory, path),
            reveal,
            trash is null ? null : TrashAsync,
            new FileClipboardActions(clipboard.Remember, clipboard.PasteIntoAsync, () => clipboard.HasFile));
        var roots = new List<FileNodeViewModel>();
        foreach (var entry in built.List(string.Empty))
        {
            var node = new FileNodeViewModel(entry, built, status, actions, 0, null, OnExpansionChanged);
            Expand(node, expanded);
            roots.Add(node);
        }

        return (built, FlatTree<FileNodeViewModel>.Flatten(roots), read);
    }

    /// <summary>
    /// What the tree marks: the working tree's own status. A read that fails leaves the tree unmarked rather than empty -
    /// a directory that git cannot describe still lists its files.
    /// </summary>
    private async Task<(FileStatusMap Map, WorkingTreeStatus? Read)> ReadFileStatusAsync(string workingDirectory, CancellationToken ct)
    {
        try
        {
            var read = await WorkingTreeStatus.ReadAsync(git, workingDirectory, ct).ConfigureAwait(false);
            return (read is null ? FileStatusMap.None : FileStatusMap.From(read.Entries, read.Prefix), read);
        }
        catch (Exception exception) when (exception is GitException or IOException or InvalidOperationException)
        {
            return (FileStatusMap.None, null);
        }
    }

    /// <summary>Moves one path to the OS recycle bin, then rebuilds the tree; the row's DeleteCommand.</summary>
    public async Task TrashAsync(string path, CancellationToken ct)
    {
        if (trash is null || path.Length == 0)
        {
            return;
        }

        try
        {
            await trash(path, ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            OnFailed(exception);
            return;
        }

        await RefreshAsync(ct).ConfigureAwait(true);
    }

    private static void Expand(FileNodeViewModel node, HashSet<string> expanded)
    {
        if (!node.IsDirectory || !expanded.Contains(node.RelativePath))
        {
            return;
        }

        node.Restore();
        foreach (var child in node.Children)
        {
            Expand(child, expanded);
        }
    }

    private void OnExpansionChanged(FileNodeViewModel node)
    {
        if (node.IsExpanded)
        {
            expandedPaths.Add(node.RelativePath);
        }
        else
        {
            expandedPaths.Remove(node.RelativePath);
        }

        tree.ExpansionChanged(node);
        CollapseAllFilesCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasExpandedFiles));
        OnPropertyChanged(nameof(ShowCollapseAllButton));
    }

    /// <summary>Opens the changes document scoped to one changed file.</summary>
    public void OpenChanged(ChangedFileViewModel change) => openChanges(change.Path);

    public void OpenChanged(FileDiffViewModel change) => openChanges(change.Path);

    /// <summary>Opens one changed file itself in an editor tab of its own: what a double click on its row asks for.</summary>
    public void OpenChangedInNewTab(ChangedTreeNodeViewModel row)
    {
        if (row.File is { } file)
        {
            openFileInNewTab(file.Path);
        }
    }

    /// <param name="read">The tree's read; null reads again, so a git failure the tree swallowed surfaces as the panel's error.</param>
    private async Task<IReadOnlyList<ChangedFileViewModel>> ReadStatusAsync(string workingDirectory, WorkingTreeStatus? read, CancellationToken ct)
    {
        read ??= await WorkingTreeStatus.ReadAsync(git, workingDirectory, ct).ConfigureAwait(false);
        if (read is not { Entries: { Count: > 0 } entries })
        {
            return [];
        }

        var prefix = read.Prefix;
        var counts = await ReadLineCountsAsync(workingDirectory, read.Root, entries, ct).ConfigureAwait(false);
        var result = new List<ChangedFileViewModel>(entries.Count);
        foreach (var entry in entries)
        {
            var path = entry.Path;
            if (prefix.Length > 0)
            {
                if (!path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                path = path[prefix.Length..];
            }

            var known = counts.TryGetValue(path.Replace(Path.DirectorySeparatorChar, '/'), out var lines);
            result.Add(new ChangedFileViewModel(
                path,
                FileStatusMap.Letter(entry),
                known ? lines.Added : null,
                known ? lines.Removed : null,
                known && lines.IsBinary,
                Describe(entry)));
        }

        result.Sort(static (left, right) => string.Compare(left.Path, right.Path, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    /// <summary>
    /// Insertions and deletions per path with the same semantics as <c>git diff --numstat HEAD</c>, which is also what the
    /// changes document shows for "未提交改动": the working tree against HEAD, untracked files included, paths kept
    /// relative to the session directory so a session in a subdirectory of the repository (the general workspace's
    /// <c>scratch/…</c>) still finds its rows. A patch of a binary change carries no counts and stays unknown.
    /// The whole diff is read at most once per file-system fingerprint: the watcher ticks every 700 ms and rebuilding a
    /// full patch each time is what makes the panel expensive.
    /// </summary>
    private async Task<Dictionary<string, LineCount>> ReadLineCountsAsync(
        string workingDirectory,
        string repositoryRoot,
        IReadOnlyList<GitStatusEntry> entries,
        CancellationToken ct)
    {
        var fingerprint = CountsFingerprint(workingDirectory, repositoryRoot, entries);
        var snapshot = Volatile.Read(ref countsSnapshot);
        if (snapshot is not null && string.Equals(fingerprint, snapshot.Fingerprint, StringComparison.Ordinal))
        {
            return snapshot.Counts;
        }

        var counts = lineCountsFactory is not null
            ? await lineCountsFactory(fingerprint, ct).ConfigureAwait(false)
            : await ComputeLineCountsAsync(workingDirectory, repositoryRoot, entries, ct).ConfigureAwait(false);

        Volatile.Write(ref countsSnapshot, new CountsSnapshot(fingerprint, counts));
        return counts;
    }

    private async Task<Dictionary<string, LineCount>> ComputeLineCountsAsync(
        string workingDirectory,
        string repositoryRoot,
        IReadOnlyList<GitStatusEntry> entries,
        CancellationToken ct)
    {
        var counts = new Dictionary<string, LineCount>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var head = await git.RevParseAsync(repositoryRoot, "HEAD", ct).ConfigureAwait(false);
            // Run from the repository root so tracked and untracked paths are both repository-relative; the row keys
            // below are session-relative, which is what RelativeTo turns them into.
            var diffs = await git.GetDiffAsync(
                    repositoryRoot,
                    new GitDiffOptions
                    {
                        From = head is null ? null : "HEAD",
                        IncludeUntracked = true,
                        Paths = ["."],
                    },
                    ct)
                .ConfigureAwait(false);
            var root = await git.GetRepositoryRootAsync(repositoryRoot, ct).ConfigureAwait(false) ?? repositoryRoot;
            foreach (var diff in diffs)
            {
                var path = RelativeTo(root, workingDirectory, diff.Path);
                if (path is null)
                {
                    continue;
                }

                counts[path] = counts.TryGetValue(path, out var existing)
                    ? new LineCount(existing.Added + diff.AddedLineCount, existing.Removed + diff.RemovedLineCount, existing.IsBinary || diff.IsBinary)
                    : new LineCount(diff.AddedLineCount, diff.RemovedLineCount, diff.IsBinary);
            }
        }
        catch (Exception exception) when (exception is GitException or IOException or InvalidOperationException)
        {
            counts.Clear();
        }

        return counts;
    }

    /// <summary>Cheap change detector: the status entries plus the size and write time of every file they name.</summary>
    private static string CountsFingerprint(
        string workingDirectory,
        string repositoryRoot,
        IReadOnlyList<GitStatusEntry> entries)
    {
        if (entries.Count == 0)
        {
            return workingDirectory;
        }

        var builder = new System.Text.StringBuilder(workingDirectory);
        foreach (var entry in entries)
        {
            builder.Append('\n').Append(entry.Path).Append(':').Append((int)entry.Kind).Append(entry.IsStaged ? "s" : "w");
            try
            {
                var info = new FileInfo(Path.Combine(repositoryRoot, entry.Path));
                if (info.Exists)
                {
                    builder.Append(':').Append(info.Length.ToString(CultureInfo.InvariantCulture))
                        .Append(':').Append(info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                }
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
            {
                builder.Append(":?");
            }
        }

        return builder.ToString();
    }

    /// <summary>The diff path (repository-relative) as the row shows it (session-relative), or null when outside.</summary>
    private static string? RelativeTo(string repositoryRoot, string workingDirectory, string path)
    {
        var normalized = path.Replace(Path.DirectorySeparatorChar, '/');
        var relative = Path.GetRelativePath(repositoryRoot, workingDirectory).Replace(Path.DirectorySeparatorChar, '/');
        if (string.Equals(relative, ".", StringComparison.Ordinal) || relative.Length == 0)
        {
            return normalized;
        }

        var prefix = relative + "/";
        return normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? normalized[prefix.Length..] : null;
    }

    internal readonly record struct LineCount(int Added, int Removed, bool IsBinary);

    /// <summary>An immutable fingerprint/result pair so the two halves of the line-count cache can only be read and written together.</summary>
    internal sealed record CountsSnapshot(string Fingerprint, Dictionary<string, LineCount> Counts);

    private static LocText Describe(GitStatusEntry entry) =>
        InspectorStrings.ChangeDescription(entry.IsStaged, entry.IsUnstaged);

    private void RestartWatcher()
    {
        watcher?.Dispose();
        watcher = null;
        watcherTimer?.Stop();
        Volatile.Write(ref treeEvents, null);
        if (!Context.HasSession || !Directory.Exists(Context.WorkingDirectory))
        {
            return;
        }

        try
        {
            if (watcherTimer is null)
            {
                watcherTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(700) };
                watcherTimer.Tick += OnWatcherTick;
            }

            Volatile.Write(ref treeEvents, new WorkingTreeEvents(Context.WorkingDirectory));
            watcher = new FileSystemWatcher(Context.WorkingDirectory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            watcher.Changed += OnFileSystemChanged;
            watcher.Created += OnFileSystemChanged;
            watcher.Deleted += OnFileSystemChanged;
            watcher.Renamed += OnFileSystemChanged;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            error = InspectorStrings.WatchUnavailable(exception.Message);
        }
    }

    /// <summary>
    /// Runs on a pool thread for every file anything touches under the worktree: only what can change the panel restarts the
    /// debounce (see <see cref="WorkingTreeEvents"/>), so a build in ignored folders or the agent's git commands cost nothing.
    /// </summary>
    private void OnFileSystemChanged(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref treeEvents) is not { } events)
        {
            return;
        }

        var name = e.Name ?? string.Empty;
        if (!events.Refreshes(name) && !(e is RenamedEventArgs { OldName: { } old } && events.Refreshes(old)))
        {
            return;
        }

        if (events.ChangesTheListing(e.ChangeType, name))
        {
            Volatile.Write(ref listingChanged, 1);
        }

        Dispatcher.UIThread.Post(RestartDebounce);
    }

    private void RestartDebounce()
    {
        watcherTimer?.Stop();
        watcherTimer?.Start();
    }

    private void OnWatcherTick(object? sender, EventArgs e)
    {
        watcherTimer?.Stop();
        if (IsLoading)
        {
            watcherTimer?.Start();
            return;
        }

        _ = RefreshFromWatcherAsync(Interlocked.Exchange(ref listingChanged, 0) != 0);
    }

    /// <summary>One debounced file-system change: what the watcher's tick runs.</summary>
    /// <param name="listingChanged">A file appeared, went or was renamed; content and status changes keep the index.</param>
    /// <remarks>
    /// The tree reads the status once and the change review and the Git dock take that read instead of their own; each git
    /// process costs tens of milliseconds and an agent at work edits files all the time.
    /// </remarks>
    internal Task RefreshFromWatcherAsync(bool listingChanged) =>
        RefreshAsync(refreshChangeReview: false, fromWatcher: true, keepIndex: !listingChanged, ct: CancellationToken.None);

    private void OnFailed(Exception exception) => error = LocText.Literal(exception.Message);

    /// <summary>
    /// Re-reads the panel's own texts and hands the refresh down to every changed-file row: a row never subscribes to
    /// <see cref="Loc.LanguageChanged"/> itself, one strong reference per row would keep the whole panel alive.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the flat tree and the changed
        // rows are spliced and bound on the thread that built the panel.
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        RaiseCounts();
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(FoldingToggleText));
        foreach (var change in Changes)
        {
            change.RefreshText();
        }
    }

    /// <summary>
    /// Drops the language subscription (a panel that is gone must not be refreshed by the next language switch) and the
    /// file watcher with its debounce timer: a stopped <see cref="DispatcherTimer"/> stays in its dispatcher's list until
    /// the dispatcher next runs, so its Tick handler is unhooked to end the reference to this panel.
    /// </summary>
    public void Dispose()
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        if (changeReview is not null)
        {
            changeReview.Files.CollectionChanged -= OnChangeReviewFilesChanged;
            changeReview.PropertyChanged -= OnChangeReviewPropertyChanged;
            changeReview.FocusRequested -= OnFocusRequested;
        }

        changedTree.FoldingChanged -= OnChangedFoldingChanged;
        changedTree.PicksChanged -= OnPicksChanged;

        watcher?.Dispose();
        watcher = null;
        if (watcherTimer is not null)
        {
            watcherTimer.Stop();
            watcherTimer.Tick -= OnWatcherTick;
            watcherTimer = null;
        }
    }
}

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

    public ObservableCollection<TurnChoiceViewModel> Turns { get; } = [];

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
            RestoreState(panelContext.WorkingDirectory);
        }

        _ = LoadAsync(CancellationToken.None);
        _ = LoadReviewGuideAsync();
    }

    /// <summary>Opens (and scrolls to) one file of the current change set.</summary>
    public async Task ShowFileAsync(string path, CancellationToken ct)
    {
        var match = files.FirstOrDefault(
            file => string.Equals(file.Path.Replace('\\', '/'), path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            await LoadAsync(ct).ConfigureAwait(true);
            match = files.FirstOrDefault(
                file => string.Equals(file.Path.Replace('\\', '/'), path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        }

        if (match is not null)
        {
            SelectedFile = match;
            FocusRequested?.Invoke(match);
        }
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
            var uncommitted = scopeSnapshot == ChangeScope.Uncommitted
                ? precomputed ?? await ReadUncommittedAsync(workingDirectory, null, source.Token).ConfigureAwait(true)
                : null;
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
            if (scopeSnapshot == ChangeScope.Uncommitted)
            {
                Volatile.Write(ref uncommittedFingerprint, uncommitted?.Fingerprint);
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
        for (var index = Turns.Count - 1; index >= 0; index--)
        {
            if (wanted.All(checkpoint => checkpoint.Turn != Turns[index].Turn))
            {
                Turns.RemoveAt(index);
            }
        }

        for (var index = 0; index < wanted.Length; index++)
        {
            var checkpoint = wanted[index];
            if (Turns.Any(turn => turn.Turn == checkpoint.Turn))
            {
                continue;
            }

            Turns.Insert(index, new TurnChoiceViewModel(
                checkpoint.Turn,
                InspectorStrings.ChangeTurnLabel(checkpoint.Turn, checkpoint.StartedAt),
                checkpoint.TreeBefore,
                checkpoint.TreeAfter,
                SelectTurn,
                checkpoint.StartedAt));
        }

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

// ---------------------------------------------------------------- todo

/// <summary>
/// One row of the TODO panel: a loose item of the session queue, or a step of a group. The row shows the outcome of its step
/// commit below the title (the short sha once committed, or the failure reason with a "Retry commit" button) and marks an item
/// the user queued with an outline user icon.
/// <para>A row is patched in place when the store changes - its status, title, layer and commit outcome are re-read into the
/// object that is already on screen - so a status the agent writes appears on that row at the next read instead of waiting for
/// the panel to be rebuilt or reopened.</para>
/// <para>Only an item the user added carries a delete button: a step of the plan is the agent's to finish or correct, and a
/// click in the panel must not be able to throw one away. Nothing here writes the status either - the agent's <c>todo</c> tool
/// is the only writer, so the panel cannot tick a row done and a tick never commits a step.</para>
/// </summary>
internal sealed class TodoRowViewModel : NotifyingObject
{
    /// <summary>Length of the commit id shown on the row.</summary>
    internal const int ShortCommitLength = 7;

    private readonly TodoListViewModel owner;
    private string title = string.Empty;
    private TodoStatus status;
    private int order;
    private string? groupId;
    private string? commitId;
    private string? commitError;
    private bool isReadOnly;

    /// <param name="owner">The panel the row acts on (delete, retry).</param>
    /// <param name="item">The stored item the row mirrors; a refresh patches the row from a fresh read.</param>
    /// <param name="readOnly">True for a row of the panel's done section, which is a record and not an editor.</param>
    public TodoRowViewModel(TodoListViewModel owner, TodoItem item, bool readOnly = false)
    {
        this.owner = owner;
        Id = item.Id;
        Origin = item.Origin;

        // The commands come first: patching the row notifies them (a row that moves into the done section cannot be deleted).
        RetryCommitCommand = new AsyncRelayCommand(
            ct => owner.RetryCommitAsync(Id, ct),
            () => HasCommitError,
            owner.ReportFailure);
        RemoveCommand = new AsyncRelayCommand(
            ct => owner.RemoveAsync(this, ct),
            () => CanRemove,
            owner.ReportFailure);
        Apply(item, readOnly);
    }

    /// <summary>The stored item's id: what the agent's <c>todo</c> call needs to find the row.</summary>
    public string Id { get; }

    /// <summary>The group this row is a step of, or null for a loose item of the session queue (both are a layer of their own).</summary>
    public string? GroupId
    {
        get => groupId;
        private set => Set(ref groupId, value);
    }

    /// <summary>Dense, zero-based position inside the row's own layer (the loose queue, or one group).</summary>
    public int Order
    {
        get => order;
        private set => Set(ref order, value);
    }

    public string Title
    {
        get => title;
        private set => Set(ref title, value);
    }

    public TodoStatus Status
    {
        get => status;
        private set
        {
            if (!Set(ref status, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsDone));
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(IsInProgress));
            OnPropertyChanged(nameof(IsPending));
            OnPropertyChanged(nameof(StatusName));
            OnPropertyChanged(nameof(CanDrag));
        }
    }

    /// <summary>Who added the item; it decides whether the panel may delete it, and never changes.</summary>
    public TodoOrigin Origin { get; }

    public bool IsDone => status == TodoStatus.Done;

    public bool IsPaused => status == TodoStatus.Paused;

    public bool IsInProgress => status == TodoStatus.InProgress;

    public bool IsPending => status == TodoStatus.Pending;

    /// <summary>Only a not-started row may be dragged, and a drag only ever reorders it inside its own layer.</summary>
    public bool CanDrag => IsPending;

    /// <summary>True for an item the user queued in the panel, which shows the outline user mark at its right end.</summary>
    public bool IsUserAdded => Origin == TodoOrigin.User;

    /// <summary>True for a row of the done section: it has no delete button, the section is a record of what happened.</summary>
    public bool IsReadOnly
    {
        get => isReadOnly;
        private set
        {
            if (SetAndNotify(ref isReadOnly, value, nameof(CanRemove)))
            {
                RemoveCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>True only for a live item the user added: the plan's items are the agent's to remove, this panel's are the user's.</summary>
    public bool CanRemove => !isReadOnly && IsUserAdded;

    /// <summary>The accessible name of the row's status icon ("not started", "in progress", "paused", "done").</summary>
    public string StatusName => Loc.Instance[StatusKey(Status)];

    /// <summary>The full commit id of the step, or null when the step has no commit.</summary>
    public string? CommitId
    {
        get => commitId;
        private set
        {
            if (SetAndNotify(ref commitId, value, nameof(HasCommitId)) | SetDetail())
            {
                OnPropertyChanged(nameof(CommitShort));
            }
        }
    }

    /// <summary>The first <see cref="ShortCommitLength"/> characters of <see cref="CommitId"/>; empty when there is none.</summary>
    public string CommitShort => commitId is null ? string.Empty : commitId[..Math.Min(ShortCommitLength, commitId.Length)];

    public bool HasCommitId => commitId is not null;

    /// <summary>Why the step commit failed (git's message, English), or null.</summary>
    public string? CommitError
    {
        get => commitError;
        private set
        {
            if (SetAndNotify(ref commitError, value, nameof(HasCommitError)) | SetDetail())
            {
                RetryCommitCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasCommitError => commitError is not null;

    /// <summary>The row's second line: the short sha of the step's commit, or the failure that has to be dealt with.</summary>
    public bool HasDetailLine => HasCommitId || HasCommitError;

    /// <summary>Commits the step again (the failure was a hook, a rebase in progress, a detached HEAD, ...).</summary>
    public AsyncRelayCommand RetryCommitCommand { get; }

    /// <summary>Deletes the row; only a row of a user-added item offers it.</summary>
    public AsyncRelayCommand RemoveCommand { get; }

    /// <summary>The table key of one status, shared by a row and the group it belongs to.</summary>
    internal static string StatusKey(TodoStatus status) => status switch
    {
        TodoStatus.InProgress => InspectorStrings.Keys.TodoStatusInProgress,
        TodoStatus.Paused => InspectorStrings.Keys.TodoStatusPaused,
        TodoStatus.Done => InspectorStrings.Keys.TodoStatusDone,
        _ => InspectorStrings.Keys.TodoStatusPending,
    };

    /// <summary>Patches the row from a fresh read of its item, raising a notification only for what actually changed.</summary>
    internal void Apply(TodoItem item, bool readOnly)
    {
        GroupId = item.GroupId;
        Order = item.Order;
        Title = item.Title;
        CommitId = string.IsNullOrEmpty(item.CommitId) ? null : item.CommitId;
        CommitError = string.IsNullOrWhiteSpace(item.CommitError) ? null : item.CommitError;
        IsReadOnly = readOnly;
        Status = item.Status;
    }

    /// <summary>Re-reads the texts that follow the interface language (the panel calls this on a language switch).</summary>
    internal void RefreshTexts() => OnPropertyChanged(nameof(StatusName));

    /// <summary>Raises the detail line's own notification; true so the callers can use it as a short-circuit operand.</summary>
    private bool SetDetail()
    {
        OnPropertyChanged(nameof(HasDetailLine));
        return true;
    }
}

/// <summary>
/// One group of the session's plan: a title, its steps and the progress the steps add up to. The status is derived from the
/// steps and never stored - all done, one in progress, one paused, else pending (an empty group is pending). A group carries
/// no actions of its own: no delete button and no chevron while it is unfinished, because an unfinished plan stays open. A
/// finished group folds to a single row in the done section and opens again from there.
/// </summary>
internal sealed class TodoGroupViewModel : NotifyingObject
{
    private readonly TodoListViewModel owner;
    private string title = string.Empty;
    private int order;
    private TodoStatus status;
    private bool isReadOnly;
    private bool isExpanded;

    /// <param name="owner">The panel its step rows act on.</param>
    /// <param name="group">The stored group the row mirrors.</param>
    /// <param name="readOnly">True when the group is finished and sits in the done section.</param>
    public TodoGroupViewModel(TodoListViewModel owner, TodoGroup group, bool readOnly)
    {
        this.owner = owner;
        Id = group.Id;
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        Apply(group, readOnly);
        Recompute();
    }

    public string Id { get; }

    /// <summary>The panel the group's rows belong to, for the rows the panel creates while patching.</summary>
    internal TodoListViewModel Owner => owner;

    /// <summary>Dense, zero-based position across the session's groups.</summary>
    public int Order
    {
        get => order;
        private set => Set(ref order, value);
    }

    public string Title
    {
        get => title;
        private set => Set(ref title, value);
    }

    /// <summary>The group's steps, in their own layer order; the panel patches this list in place.</summary>
    public ObservableCollection<TodoRowViewModel> Entries { get; } = [];

    /// <summary>What the steps add up to, recomputed from <see cref="Entries"/> after every patch.</summary>
    public TodoStatus Status
    {
        get => status;
        private set
        {
            if (!Set(ref status, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsDone));
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(IsInProgress));
            OnPropertyChanged(nameof(IsPending));
            OnPropertyChanged(nameof(StatusName));
        }
    }

    public bool IsDone => status == TodoStatus.Done;

    public bool IsPaused => status == TodoStatus.Paused;

    public bool IsInProgress => status == TodoStatus.InProgress;

    public bool IsPending => status == TodoStatus.Pending;

    public int TotalCount => Entries.Count;

    public int DoneCount => Entries.Count(static entry => entry.IsDone);

    /// <summary>"1/3": how many of the group's steps are done, out of all of them.</summary>
    public string Progress => InspectorStrings.TodoProgress(DoneCount, TotalCount);

    /// <summary>"4 个步骤" / "4 steps": the count a folded group shows in the done section.</summary>
    public string StepsText => InspectorStrings.TodoGroupStepsText(TotalCount).Resolve();

    /// <summary>The accessible name of the group's status icon (its derived status).</summary>
    public string StatusName => Loc.Instance[TodoRowViewModel.StatusKey(Status)];

    /// <summary>"展开" / "收起": what the done section's fold row does next.</summary>
    public string ToggleName => IsExpanded ? InspectorStrings.TodoCollapse : InspectorStrings.TodoExpand;

    /// <summary>True for a group of the done section, folded to one row.</summary>
    public bool IsReadOnly => isReadOnly;

    /// <summary>Open in the done section (a finished group is folded by default); an unfinished group is always open.</summary>
    public bool IsExpanded
    {
        get => isExpanded;
        set => SetAndNotify(ref isExpanded, value, nameof(ToggleName));
    }

    public RelayCommand ToggleCommand { get; }

    /// <summary>Patches the group from a fresh read; a group that just finished folds itself back to its one row.</summary>
    internal void Apply(TodoGroup group, bool readOnly)
    {
        Title = group.Title;
        Order = group.Order;
        if (isReadOnly != readOnly)
        {
            isReadOnly = readOnly;
            IsExpanded = false;
            OnPropertyChanged(nameof(IsReadOnly));
        }
    }

    /// <summary>Re-reads the status and the counts its steps add up to, after the panel patched <see cref="Entries"/>.</summary>
    internal void Recompute()
    {
        Status = TodoStatusRule.Derive(Entries, static step => step.Status);
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(DoneCount));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(StepsText));
    }

    /// <summary>Re-reads the texts that follow the interface language (the panel calls this on a language switch).</summary>
    internal void RefreshTexts()
    {
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(StepsText));
        OnPropertyChanged(nameof(StatusName));
        OnPropertyChanged(nameof(ToggleName));
        foreach (var entry in Entries)
        {
            entry.RefreshTexts();
        }
    }
}

/// <summary>
/// The TODO panel of the active session: the pinned queue row on top, then the unfinished groups with their steps, the loose
/// queue, and last the done section (finished groups folded, then finished loose items). The agent's <c>todo</c> tool is the
/// only writer of the status; the panel queues an item, deletes an item the user added, reorders a row inside its own layer,
/// retries a failed step commit, and opens the plan overlay.
/// <para>A store change never rebuilds the panel: it coalesces into one read (a change arriving while a read runs schedules
/// one follow-up read instead of a second one), and the read patches the rows it already holds, so a status the agent writes
/// lands on the row on screen and neither the scroll position nor the row under the pointer is lost.</para>
/// <para>Adding an item also starts the work: while the session runs nothing and has nothing queued, the new item is handed to
/// the agent as a message, and deleting that item while it is being worked on stops the turn.</para>
/// </summary>
internal sealed class TodoListViewModel : ObservableObject, IDisposable
{
    private readonly ITodoStore store;
    private readonly IStepCommitter? committer;
    private readonly ITodoPanelHost? host;
    private string sessionId = string.Empty;
    private string newTitle = string.Empty;
    private LocText statusText = InspectorStrings.TodoNoSessionText();
    private bool statusIsFailure;
    private bool statusIsReport;
    private bool statusIsReadFailure;
    private bool refreshing;
    private bool refreshQueued;
    private bool disposed;
    private Task refreshTask = Task.CompletedTask;

    /// <summary>The item whose hand-off is what the running turn is working on; null when the panel started nothing.</summary>
    private string? workItemId;

    /// <summary>The thread the panel was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    /// <param name="store">The checklist the panel reads and edits.</param>
    /// <param name="committer">
    /// Commits a step again when its row's "Retry commit" button runs; null means the panel only reads and
    /// edits the checklist. The agent's own updates commit inside Core, never through here.
    /// </param>
    /// <param name="host">
    /// The shell seam: the plan overlay's entry, and the hand-off to the agent a newly queued item triggers. Null leaves the
    /// panel a plain checklist (no plan button, nothing started) - what a window-less composition and the tests get.
    /// </param>
    public TodoListViewModel(ITodoStore store, IStepCommitter? committer = null, ITodoPanelHost? host = null)
    {
        this.store = store;
        this.committer = committer;
        this.host = host;
        AddCommand = new AsyncRelayCommand(
            ct => AddAsync(ct),
            () => sessionId.Length > 0 && !string.IsNullOrWhiteSpace(newTitle),
            exception => SetStatus(LocText.Literal(exception.Message), failure: true));
        OpenPlanCommand = new RelayCommand(() => host?.OpenPlan(), () => host is not null && sessionId.Length > 0);
        store.Changed += OnStoreChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The unfinished groups, in group order; each one carries its steps.</summary>
    public ObservableCollection<TodoGroupViewModel> Groups { get; } = [];

    /// <summary>The unfinished loose items of the session queue, in queue order.</summary>
    public ObservableCollection<TodoRowViewModel> Loose { get; } = [];

    /// <summary>The finished groups, in group order; each is folded to one row and opens on demand.</summary>
    public ObservableCollection<TodoGroupViewModel> DoneGroups { get; } = [];

    /// <summary>The finished loose items, in queue order.</summary>
    public ObservableCollection<TodoRowViewModel> DoneLoose { get; } = [];

    public AsyncRelayCommand AddCommand { get; }

    /// <summary>Opens the plan overlay of this session: the plan button at the head of the panel's input row.</summary>
    public RelayCommand OpenPlanCommand { get; }

    /// <summary>True while the session's plan waits for the user's approval; the plan button then carries its reminder dot.</summary>
    public bool PlanAwaitsApproval => host?.PlanAwaitsApproval ?? false;

    public string SessionId => sessionId;

    public string NewTitle
    {
        get => newTitle;
        set
        {
            if (Set(ref newTitle, value))
            {
                AddCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>Why there is nothing to show, a store failure, or what happened to the last hand-off; empty when there is nothing to say.</summary>
    public string StatusText => statusText.Resolve();

    /// <summary>Only "nothing to show", failures and hand-off reports get a line; a panel with rows shows none of its own.</summary>
    public bool HasStatus => StatusText.Length > 0;

    /// <summary>True when the status line reports a failure (the view draws it in the danger colour).</summary>
    public bool StatusIsFailure => statusIsFailure;

    /// <summary>True when the done section has anything in it.</summary>
    public bool HasDone => DoneGroups.Count > 0 || DoneLoose.Count > 0;

    /// <summary>True when the session has no group, no loose item and nothing done.</summary>
    public bool IsEmpty => Groups.Count == 0 && Loose.Count == 0 && !HasDone;

    public void Attach(string? newSessionId)
    {
        var next = newSessionId ?? string.Empty;
        if (string.Equals(sessionId, next, StringComparison.Ordinal))
        {
            return;
        }

        sessionId = next;
        workItemId = null;
        ClearLists();
        SetInformation(next.Length == 0 ? InspectorStrings.TodoNoSessionText() : default);
        AddCommand.NotifyCanExecuteChanged();
        OpenPlanCommand.NotifyCanExecuteChanged();
        _ = RefreshAsync(CancellationToken.None);
    }

    /// <summary>
    /// Reads the session's items and groups (one read each) and patches the panel from them. A change that arrives while the
    /// read runs schedules exactly one follow-up read, so a burst of writes settles into the newest state instead of queueing a
    /// read per write; a failure lands in the status line and never leaves the panel silently stale.
    /// </summary>
    public Task RefreshAsync(CancellationToken ct)
    {
        if (disposed)
        {
            return Task.CompletedTask;
        }

        if (refreshing)
        {
            // One follow-up read, not a read per change: the caller waits for the run that already covers its change.
            refreshQueued = true;
            return refreshTask;
        }

        refreshing = true;
        refreshTask = RefreshLoopAsync(ct);
        return refreshTask;
    }

    /// <summary>The read loop behind <see cref="RefreshAsync"/>: one read now, plus one more if a change arrived meanwhile.</summary>
    private async Task RefreshLoopAsync(CancellationToken ct)
    {
        try
        {
            do
            {
                refreshQueued = false;
                await LoadAsync(ct).ConfigureAwait(true);
            }
            while (refreshQueued && !disposed);
        }
        finally
        {
            refreshing = false;
        }
    }

    /// <summary>The shell's plan badge moved: the panel's plan button follows it.</summary>
    public void RefreshPlanBadge() => OnPropertyChanged(nameof(PlanAwaitsApproval));

    /// <summary>
    /// Clears the tracked work item when that session's turn ends so deleting an old loose item later cannot stop an unrelated turn.
    /// </summary>
    public void NotifyTurnCompleted(string completedSessionId)
    {
        if (string.Equals(sessionId, completedSessionId, StringComparison.Ordinal))
        {
            workItemId = null;
        }
    }

    /// <summary>
    /// The "Retry commit" button: reads the item again (the agent may have changed its summary or committed meanwhile),
    /// and commits it if it is still done. Runs on the thread pool; the awaiting command stays disabled until it ends.
    /// </summary>
    internal Task RetryCommitAsync(string id, CancellationToken ct)
    {
        var owningSession = sessionId;
        if (committer is null || owningSession.Length == 0)
        {
            return Task.CompletedTask;
        }

        return BackgroundRead.RunAsync(
            async token =>
            {
                var items = await store.ListAsync(owningSession, token).ConfigureAwait(false);
                var item = items.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
                if (item is { Status: TodoStatus.Done })
                {
                    await committer.CommitStepAsync(item, token).ConfigureAwait(false);
                }
            },
            ct);
    }

    /// <summary>Shows an unexpected failure of a row command in the panel's status line.</summary>
    internal void ReportFailure(Exception exception) => SetStatus(LocText.Literal(exception.Message), failure: true);

    /// <summary>
    /// Deletes a row the user added. Deleting the item the panel handed to the agent while that turn is still running stops the
    /// turn: the work the user just took back must not keep going. A plan item is never deleted here - its row offers no button,
    /// and the guard keeps a command that outlived its row from taking one out.
    /// </summary>
    internal async Task RemoveAsync(TodoRowViewModel row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!row.CanRemove)
        {
            return;
        }

        // The stop comes first: the turn must not keep working on an item that is already on its way out of the checklist.
        if (string.Equals(workItemId, row.Id, StringComparison.Ordinal))
        {
            workItemId = null;
            if (host is { IsRunning: true } running)
            {
                running.StopTurn();
                SetStatus(InspectorStrings.TodoStoppedText(row.Title));
            }
        }

        try
        {
            var id = row.Id;
            await BackgroundRead.RunAsync(token => store.RemoveAsync(id, token), ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            SetStatus(LocText.Literal(exception.Message), failure: true);
        }
    }

    /// <summary>
    /// Reorders a row inside its own layer (a drag inside the loose queue or inside one group); the store clamps the order to
    /// the layer. Runs on the thread pool; a failure lands in the status line.
    /// </summary>
    internal Task MoveAsync(string id, int order, CancellationToken ct) =>
        BackgroundRead.RunAsync(
            async token =>
            {
                try
                {
                    await store.MoveAsync(id, order, token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => SetStatus(LocText.Literal(exception.Message), failure: true));
                }
            },
            ct);

    /// <summary>
    /// Queues a loose item for the agent, then offers it to the agent when nothing is running and nothing is queued: a todo the
    /// user added would otherwise sit there until the user also typed a message. The agent promotes the item into a group when
    /// it takes the work on.
    /// </summary>
    internal async Task AddAsync(CancellationToken ct)
    {
        var title = newTitle.Trim();
        if (title.Length == 0 || sessionId.Length == 0)
        {
            return;
        }

        NewTitle = string.Empty;
        var id = sessionId;
        var added = await BackgroundRead
            .RunAsync(token => store.AddAsync(new TodoAddRequest(id, title, Origin: TodoOrigin.User), token), ct)
            .ConfigureAwait(true);
        OfferToAgent(added);
    }

    /// <summary>
    /// Hands a freshly added item to the agent when the session is idle and its queue is empty - the case where nobody would
    /// pick the item up. The message is the user's, so it appears in the transcript and can be stopped like any other turn.
    /// </summary>
    private void OfferToAgent(TodoItem item)
    {
        if (host is not { IsRunning: false, HasQueuedWork: false } current)
        {
            return;
        }

        var outcome = current.HandoffToAgent(TodoPrompts.WorkItemPrompt(item.Title, item.Id));
        switch (outcome)
        {
            case AgentHandoff.Sent:
                workItemId = item.Id;
                SetStatus(InspectorStrings.TodoHandoffSentText(item.Title));
                break;
            case AgentHandoff.Queued:
                workItemId = item.Id;
                SetStatus(InspectorStrings.TodoHandoffQueuedText(item.Title));
                break;
            case AgentHandoff.BlockedByDraft:
                SetStatus(InspectorStrings.TodoHandoffBlockedText(), failure: true);
                break;
            default:
                SetStatus(InspectorStrings.TodoHandoffUnavailableText(), failure: true);
                break;
        }
    }

    /// <summary>One read of the checklist; a failure is reported instead of leaving the previous rows in place unannounced.</summary>
    private async Task LoadAsync(CancellationToken ct)
    {
        if (sessionId.Length == 0)
        {
            SetInformation(InspectorStrings.TodoNoSessionText());
            ClearLists();
            return;
        }

        try
        {
            var id = sessionId;
            var items = await BackgroundRead.RunAsync(token => store.ListAsync(id, token), ct).ConfigureAwait(true);
            var groups = await BackgroundRead.RunAsync(token => store.ListGroupsAsync(id, token), ct).ConfigureAwait(true);
            if (disposed)
            {
                return;
            }

            Apply(items, groups);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"could not read the TODO panel of session '{sessionId}': {exception.Message}");
            SetStatus(LocText.Literal(exception.Message), failure: true);
            statusIsReadFailure = true;
        }
    }

    /// <summary>
    /// Patches the panel to what the store returned: groups and rows keep the objects already on screen (by id), a row that
    /// changed layer - a step that finished, a group that finished, a promoted loose item - moves to its section, and the ones
    /// the store no longer holds leave. Sections are the same four collections the panel has always had.
    /// </summary>
    private void Apply(IReadOnlyList<TodoItem> items, IReadOnlyList<TodoGroup> groups)
    {
        var rows = new Dictionary<string, TodoRowViewModel>(StringComparer.Ordinal);
        var groupModels = new Dictionary<string, TodoGroupViewModel>(StringComparer.Ordinal);
        foreach (var group in Groups.Concat(DoneGroups))
        {
            groupModels[group.Id] = group;
            foreach (var row in group.Entries)
            {
                rows[row.Id] = row;
            }
        }

        foreach (var row in Loose.Concat(DoneLoose))
        {
            rows[row.Id] = row;
        }

        var stepsByGroup = new Dictionary<string, List<TodoItem>>(StringComparer.Ordinal);
        var loose = new List<TodoItem>();
        foreach (var item in items)
        {
            if (item.GroupId is { Length: > 0 } groupId)
            {
                if (!stepsByGroup.TryGetValue(groupId, out var steps))
                {
                    stepsByGroup[groupId] = steps = [];
                }

                steps.Add(item);
            }
            else
            {
                loose.Add(item);
            }
        }

        // Once the handed-off loose item is promoted, completed, or removed, it is no longer the active loose work item.
        if (workItemId is not null
            && !loose.Any(item => item.Status != TodoStatus.Done && string.Equals(item.Id, workItemId, StringComparison.Ordinal)))
        {
            workItemId = null;
        }

        var openGroups = new List<TodoGroupViewModel>();
        var finishedGroups = new List<TodoGroupViewModel>();
        foreach (var group in groups.OrderBy(static group => group.Order).ThenBy(static group => group.Id, StringComparer.Ordinal))
        {
            stepsByGroup.Remove(group.Id, out var steps);
            steps ??= [];
            SortLayer(steps);
            var finished = steps.Count > 0 && steps.All(static step => step.Status == TodoStatus.Done);
            if (!groupModels.TryGetValue(group.Id, out var model))
            {
                model = new TodoGroupViewModel(this, group, readOnly: finished);
                groupModels[group.Id] = model;
            }
            else
            {
                model.Apply(group, readOnly: finished);
            }

            SyncGroupSteps(model, steps, finished, rows);
            (finished ? finishedGroups : openGroups).Add(model);
        }

        // A step whose group the store no longer returns falls into the queue instead of vanishing (the plan panel's rule).
        foreach (var orphaned in stepsByGroup.Values)
        {
            loose.AddRange(orphaned);
        }

        SortLayer(loose);
        var openLoose = new List<TodoRowViewModel>();
        var doneLoose = new List<TodoRowViewModel>();
        foreach (var item in loose)
        {
            var done = item.Status == TodoStatus.Done;
            if (!rows.TryGetValue(item.Id, out var row))
            {
                row = new TodoRowViewModel(this, item, readOnly: done);
                rows[item.Id] = row;
            }
            else
            {
                row.Apply(item, readOnly: done);
            }

            (done ? doneLoose : openLoose).Add(row);
        }

        SyncSection(Groups, DoneGroups, openGroups);
        SyncSection(DoneGroups, Groups, finishedGroups);
        SyncSection(Loose, DoneLoose, openLoose);
        SyncSection(DoneLoose, Loose, doneLoose);

        OnPropertyChanged(nameof(HasDone));
        OnPropertyChanged(nameof(IsEmpty));

        // A read that succeeds again retires the report of the one that failed; a hand-off or stop report stays.
        if (statusIsReadFailure || !statusIsReport)
        {
            SetInformation(IsEmpty ? InspectorStrings.TodoEmptyText() : default);
        }
    }

    /// <summary>Patches one group's steps in place, keeping the row objects it already holds.</summary>
    private static void SyncGroupSteps(
        TodoGroupViewModel group,
        IReadOnlyList<TodoItem> steps,
        bool readOnly,
        Dictionary<string, TodoRowViewModel> rows)
    {
        var desired = new List<TodoRowViewModel>(steps.Count);
        foreach (var step in steps)
        {
            if (!rows.TryGetValue(step.Id, out var row))
            {
                row = new TodoRowViewModel(group.Owner, step, readOnly);
                rows[step.Id] = row;
            }
            else
            {
                row.Apply(step, readOnly);
            }

            desired.Add(row);
        }

        Sync(group.Entries, desired);
        group.Recompute();
    }

    /// <summary>Moves the wanted models into <paramref name="primary"/>, in order, out of <paramref name="secondary"/>.</summary>
    private static void SyncSection(
        ObservableCollection<TodoGroupViewModel> primary,
        ObservableCollection<TodoGroupViewModel> secondary,
        IReadOnlyList<TodoGroupViewModel> desired)
    {
        foreach (var model in desired)
        {
            secondary.Remove(model);
        }

        Sync(primary, desired);
    }

    private static void SyncSection(
        ObservableCollection<TodoRowViewModel> primary,
        ObservableCollection<TodoRowViewModel> secondary,
        IReadOnlyList<TodoRowViewModel> desired)
    {
        foreach (var model in desired)
        {
            secondary.Remove(model);
        }

        Sync(primary, desired);
    }

    /// <summary>Brings one collection to exactly <paramref name="desired"/>, moving the items it already holds instead of replacing them.</summary>
    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        for (var index = 0; index < desired.Count; index++)
        {
            var item = desired[index];
            var current = target.IndexOf(item);
            if (current < 0)
            {
                target.Insert(index, item);
            }
            else if (current != index)
            {
                target.Move(current, index);
            }
        }

        while (target.Count > desired.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    /// <summary>One layer's order: the stored order, ties broken by id so a refresh never reorders two equal entries by chance.</summary>
    private static void SortLayer(List<TodoItem> items) =>
        items.Sort(static (left, right) =>
        {
            var byOrder = left.Order.CompareTo(right.Order);
            return byOrder != 0 ? byOrder : string.CompareOrdinal(left.Id, right.Id);
        });

    private void ClearLists()
    {
        Groups.Clear();
        Loose.Clear();
        DoneGroups.Clear();
        DoneLoose.Clear();
        OnPropertyChanged(nameof(HasDone));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void OnStoreChanged(string changedSessionId)
    {
        if (disposed || !string.Equals(changedSessionId, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        Dispatcher.UIThread.Post(() => _ = RefreshAsync(CancellationToken.None));
    }

    /// <summary>A line that says what the panel has to say about itself (nothing to show, a read failure, a hand-off).</summary>
    private void SetStatus(LocText value, bool failure = false)
    {
        statusText = value;
        statusIsFailure = failure;
        statusIsReport = true;
        statusIsReadFailure = false;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(StatusIsFailure));
    }

    /// <summary>The panel's own state, which a refresh recomputes: a report from a row command is not cleared by a later read.</summary>
    private void SetInformation(LocText value)
    {
        statusText = value;
        statusIsFailure = false;
        statusIsReport = false;
        statusIsReadFailure = false;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(StatusIsFailure));
    }

    /// <summary>The status line and the rows' derived texts are resolved when they are read; a language switch re-reads them.</summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the groups and rows are bound on
        // the thread that built the panel.
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(StatusIsFailure));
        foreach (var group in Groups.Concat(DoneGroups))
        {
            group.RefreshTexts();
        }

        foreach (var row in Loose.Concat(DoneLoose))
        {
            row.RefreshTexts();
        }
    }

    /// <summary>Drops the store and language subscriptions; a panel that is gone must not be refreshed by either.</summary>
    public void Dispose()
    {
        disposed = true;
        store.Changed -= OnStoreChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }
}

// ---------------------------------------------------------------- review

/// <summary>
/// Where a review row, a file head or a guide step opens: a workspace-relative file, the line range the comment is about (0
/// when the target is only the file), the side of the diff (a base-side comment opens the changes diff at its old-side line), a
/// region comment (no lines: the rich preview owns the position) and the comment to focus when the destination shows it. The
/// panel hands this to the shell and never knows which editor or tab opens it.
/// </summary>
internal sealed record ReviewOpenTarget(
    string Path,
    int StartLine,
    int EndLine,
    ReviewCommentSide Side,
    bool IsRegion,
    long? CommentId);

/// <summary>
/// One review comment row. The position and the status are formatted when they are read, so the row follows the language
/// without subscribing to <see cref="Loc.LanguageChanged"/> itself; the body and the agent's answer are text somebody wrote
/// and are never translated.
/// <para>What the row offers is decided by the store's own facts - who wrote the comment, how heavy it is and what state it
/// waits in - and every action writes through the panel's store and stops there: the change event the write raises is what
/// refreshes the panel. A draft offers the three things only its own message can do (send it, open the code it is about,
/// delete it) and none of the answers a sent comment waits for. The three plain actions (resolve, dismiss, downgrade) are
/// offered only while a sent comment waits for nothing in particular; a disputed or awaiting one offers the decision it waits
/// for instead. The row draws its body first, then the meta line (author and weight), its position and its state, so the
/// comment itself is what the reader scans.</para>
/// </summary>
internal sealed class ReviewEntryViewModel : ObservableObject
{
    private readonly ReviewPanelViewModel panel;
    private readonly ReviewComment comment;
    private readonly int lineStart;
    private readonly int lineEnd;
    private bool isSelected;
    private int ordinal;

    public ReviewEntryViewModel(ReviewPanelViewModel panel, ReviewComment comment, bool isSelected)
    {
        ArgumentNullException.ThrowIfNull(panel);
        ArgumentNullException.ThrowIfNull(comment);
        this.panel = panel;
        this.comment = comment;
        this.isSelected = isSelected;
        lineStart = comment.NewLineStart;
        lineEnd = comment.NewLineEnd;
        OpenCommand = new RelayCommand(() => panel.Open(this), () => CanOpen);
        SendCommand = new AsyncRelayCommand(ct => panel.SendDraftsAsync([Id], ct), () => IsDraft);
        DeleteCommand = new AsyncRelayCommand(ct => panel.DeleteDraftsAsync([Id], ct), () => IsDraft);
        ResolveCommand = new AsyncRelayCommand(ct => panel.ResolveAsync(Id, ct), () => CanResolve);
        DismissCommand = new AsyncRelayCommand(ct => panel.DismissAsync(Id, ct), () => CanDismiss);
        DowngradeCommand = new AsyncRelayCommand(ct => panel.DowngradeAsync(Id, ct), () => CanDowngrade);
        BlockCommand = new AsyncRelayCommand(ct => panel.BlockAsync(Id, ct), () => CanBlock);
        AcceptPushBackCommand = new AsyncRelayCommand(ct => panel.AcceptPushBackAsync(Id, ct), () => CanAdjudicate);
        UpholdCommand = new AsyncRelayCommand(ct => panel.UpholdAsync(Id, ct), () => CanAdjudicate);
        AnswerCommand = new AsyncRelayCommand(ct => panel.AnswerAsync(Id, ct), () => CanAnswer);
    }

    /// <summary>The review comment id in <c>review_comments</c> (the same id the agent answers with <c>review_comment_resolve</c>).</summary>
    public long Id => comment.Id;

    /// <summary>The file as stored; empty for a review-level comment, which is about no file.</summary>
    public string Path => comment.FilePath;

    /// <summary>The comment is about the review, not a line: it is stored with no file, no lines and no anchor.</summary>
    public bool IsReviewLevel => comment.IsReviewLevel;

    /// <summary>The comment points at a region of a rich file rather than at lines, so its position is geometry and its anchor a hash.</summary>
    public bool IsRegion => comment.IsRegion;

    /// <summary>The comment is about the base side of the diff, so its line numbers count the base commit's lines.</summary>
    public bool IsBaseSide => comment.Side == ReviewCommentSide.Base;

    /// <summary>
    /// Where the comment sits: "L12" or "L12–14" on the new side, "旧侧 · L88" on the old one, the region it was drawn on for a
    /// comment about a part of a rich file ("区域 · 图片区域 12%-40%…"), and the word for the review itself on a review-level
    /// comment - its stored lines are 0, which is not a position and would read as one. A region whose file's bytes changed since
    /// says so: its hash is the only anchor there is, so "outdated" is the one honest thing to add.
    /// </summary>
    public string Line
    {
        get
        {
            if (IsReviewLevel)
            {
                return InspectorStrings.ReviewPanelReviewLevel;
            }

            if (comment.Region is { } region)
            {
                var where = InspectorStrings.ReviewPanelMeta(InspectorStrings.ReviewPanelRegion, region.Describe());
                return region.IsOutdatedAgainst(currentHash)
                    ? InspectorStrings.ReviewPanelMeta(where, PreviewStrings.RegionOutdatedLabel)
                    : where;
            }

            return IsBaseSide
                ? InspectorStrings.ReviewPanelMeta(InspectorStrings.ReviewPanelBaseSide, InspectorStrings.ReviewLine(lineStart, lineEnd))
                : InspectorStrings.ReviewLine(lineStart, lineEnd);
        }
    }

    /// <summary>
    /// The hash of the file's current bytes, for a region comment: the panel is given the same answer the preview computes, so
    /// "outdated" means the same thing in both places. Null for every other comment, which have lines to be re-anchored instead.
    /// </summary>
    internal string? CurrentHash
    {
        get => currentHash;
        set
        {
            if (string.Equals(currentHash, value, StringComparison.Ordinal))
            {
                return;
            }

            currentHash = value;
            OnPropertyChanged(nameof(Line));
        }
    }

    private string? currentHash;

    /// <summary>
    /// A review-level comment has no position of its own (its file slot already says "评审整体"), and a base-side one says which
    /// side its numbers belong to. Drawing the word twice would spend the position column on a repeat.
    /// </summary>
    public bool HasLine => !IsReviewLevel;

    public string Body => comment.Body;

    /// <summary>"草稿" / "未解决" / "待裁决" / "待回答" / "已解决" / "已驳回": the one state word the row carries.</summary>
    public string Status => InspectorStrings.ReviewPanelRowStatus(comment.Status == ReviewCommentStatus.Draft, comment.IsResolved, comment.State);

    /// <summary>"我 · 严重" / "Me · Major": who wrote the comment and how heavy it is; a note adds no weight word.</summary>
    public string Meta => InspectorStrings.ReviewPanelRowMeta(Author, Severity);

    /// <summary>The agent's answer (apply, push back or a clarifying question); empty until it has answered.</summary>
    public string Reply => InspectorStrings.ReviewReplyLine(comment.ReplyVerdict, comment.ReplyText);

    public bool HasReply => !string.IsNullOrWhiteSpace(comment.ReplyVerdict);

    /// <summary>The user, or the reviewer that reported the finding (the panel writes <c>author</c> and nothing else).</summary>
    public ReviewAuthor Author => comment.Author;

    public ReviewSeverity Severity => comment.Severity;

    /// <summary>Nothing, a dispute waiting for the user's decision, a question waiting for an answer, or the user's own dismissal.</summary>
    public ReviewCommentState State => comment.State;

    /// <summary>Still to be dealt with: not resolved and not dismissed (the store's one definition).</summary>
    public bool IsOpen => comment.IsOpen;

    /// <summary>Never given to the agent: the panel's first subsection, and the only rows it sends.</summary>
    public bool IsDraft => comment.Status == ReviewCommentStatus.Draft;

    /// <summary>Done with: resolved by somebody or dismissed by the user. The archive batch is the only action left on it.</summary>
    public bool IsClosed => !IsDraft && !comment.IsOpen;

    /// <summary>Whether the row carries a tick at all: a draft (to send or delete) or a closed comment (to archive).</summary>
    public bool IsSelectable => IsDraft || IsClosed;

    /// <summary>A review-level comment is about no file, so there is nothing to open for it.</summary>
    public bool CanOpen => comment.FilePath.Length > 0;

    /// <summary>"1.", "2.": where a draft sits in its file's draft subsection; empty for every other row.</summary>
    public string OrdinalText => IsDraft && ordinal > 0 ? ordinal.ToString(CultureInfo.InvariantCulture) + "." : string.Empty;

    public bool HasOrdinal => OrdinalText.Length > 0;

    /// <summary>
    /// Sent and waiting for no decision of the user's: the three plain actions apply to this one. A draft is not here because
    /// it was never given to the agent - its only actions live in the row's own menu (send, edit, delete).
    /// </summary>
    private bool IsPlain =>
        comment.IsOpen && comment.Status == ReviewCommentStatus.Sent && comment.State == ReviewCommentState.None;

    public bool CanResolve => IsPlain;

    public bool CanDismiss => IsPlain;

    /// <summary>Only a comment above <see cref="ReviewSeverity.Note"/> has anything to lower: note is already the lowest.</summary>
    public bool CanDowngrade => IsPlain && comment.Severity != ReviewSeverity.Note;

    /// <summary>
    /// A note or minor comment can be raised to blocking: the user's explicit "this one has to gate the step". A new comment
    /// starts as a note (writing a remark must not lock a step by accident), so this is the only way a person makes their own
    /// finding block — including overall, region, or comments created before a step started (<c>BlockAsync</c> binds the
    /// current in-progress step before raising severity).
    /// </summary>
    public bool CanBlock => IsPlain && comment.Severity is ReviewSeverity.Note or ReviewSeverity.Minor;

    /// <summary>The agent pushed back and the user has to say whether the push back stands.</summary>
    public bool CanAdjudicate => comment.IsOpen && comment.State == ReviewCommentState.Disputed;

    /// <summary>The agent asked a question; answering it puts the comment back in the open queue.</summary>
    public bool CanAnswer => comment.IsOpen && comment.State == ReviewCommentState.Awaiting;

    /// <summary>Whether the row offers any of the decisions a sent comment can take, so a closed row draws no empty ellipsis.</summary>
    public bool HasActions => CanResolve || CanDismiss || CanDowngrade || CanBlock || CanAdjudicate || CanAnswer;

    /// <summary>Whether the row draws the ellipsis at all: a draft's three message actions or a sent comment's decision.</summary>
    public bool HasAnyActions => IsDraft || HasActions;

    /// <summary>"Edit" needs a file to open: a review-level draft has none, so it offers only send and delete.</summary>
    public bool ShowEdit => IsDraft && CanOpen;

    /// <summary>The tick of the row's checkbox; a change of it is what moves the panel's batch labels.</summary>
    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (!Set(ref isSelected, value) || !IsSelectable)
            {
                return;
            }

            panel.RowSelectionChanged(this);
        }
    }

    /// <summary>Where the row opens: its file, its line range or region, its side and its own id so the destination can focus it.</summary>
    internal ReviewOpenTarget Target => new(Path, lineStart, lineEnd, comment.Side, IsRegion, Id);

    public RelayCommand OpenCommand { get; }

    public AsyncRelayCommand SendCommand { get; }

    public AsyncRelayCommand DeleteCommand { get; }

    public AsyncRelayCommand ResolveCommand { get; }

    public AsyncRelayCommand DismissCommand { get; }

    public AsyncRelayCommand DowngradeCommand { get; }

    public AsyncRelayCommand BlockCommand { get; }

    public AsyncRelayCommand AcceptPushBackCommand { get; }

    public AsyncRelayCommand UpholdCommand { get; }

    public AsyncRelayCommand AnswerCommand { get; }

    /// <summary>Sets the tick without telling the panel (a bulk selection); the panel notifies once.</summary>
    internal void SetSelected(bool value) => Set(ref isSelected, value);

    /// <summary>Numbers a draft inside its file: "1.", "2.", ...; other rows ignore it.</summary>
    internal void SetOrdinal(int value)
    {
        ordinal = value;
        OnPropertyChanged(nameof(OrdinalText));
        OnPropertyChanged(nameof(HasOrdinal));
    }

    /// <summary>Re-reads the localized texts after a language switch; the panel calls this for every row.</summary>
    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Line));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Meta));
        OnPropertyChanged(nameof(Reply));
    }
}

/// <summary>
/// One step of the reviewer's suggested reading order: which file to open and the reviewer's one line saying why a reader
/// should start there. Guidance, not a finding - clicking it opens the file in the code editor.
/// </summary>
internal sealed class ReviewGuideStepViewModel : ObservableObject
{
    private readonly Action<ReviewOpenTarget> open;

    public ReviewGuideStepViewModel(int position, string path, string why, Action<ReviewOpenTarget> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        Position = position;
        Path = path;
        Why = why;
        this.open = open;
        OpenCommand = new RelayCommand(() => this.open(new ReviewOpenTarget(Path, 0, 0, ReviewCommentSide.Worktree, false, null)));
    }

    /// <summary>Where this step sits in the order, from 1.</summary>
    public int Position { get; }

    /// <summary>The workspace-relative file the reviewer pointed at.</summary>
    public string Path { get; }

    /// <summary>The reviewer's one line: why a reader should start here.</summary>
    public string Why { get; }

    /// <summary>Opens the file in the code editor.</summary>
    public RelayCommand OpenCommand { get; }
}

/// <summary>
/// One file of the review panel: its heading (path or "评审整体", the blocking count it still holds, its draft/unresolved/resolved
/// counts and its own "done") and, when expanded, its three subsections of rows. Every comment of one file - draft, open and
/// closed - lives here, so a file is read top to bottom in one place; a review-level comment has no file and is its own group
/// whose heading is a word and which opens nothing.
/// </summary>
internal sealed class ReviewFileGroupViewModel : ObservableObject
{
    private readonly ReviewPanelViewModel panel;
    private readonly int blockingCount;
    private bool isExpanded;

    public ReviewFileGroupViewModel(
        ReviewPanelViewModel panel,
        string path,
        int blockingCount,
        IReadOnlyList<ReviewEntryViewModel> drafts,
        IReadOnlyList<ReviewEntryViewModel> open,
        IReadOnlyList<ReviewEntryViewModel> resolved,
        bool isExpanded,
        Action<ReviewFileGroupViewModel>? finish)
    {
        ArgumentNullException.ThrowIfNull(panel);
        ArgumentNullException.ThrowIfNull(drafts);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(resolved);
        this.panel = panel;
        Path = path;
        this.blockingCount = blockingCount;
        this.isExpanded = isExpanded;
        var ordinal = 0;
        foreach (var item in drafts)
        {
            item.SetOrdinal(++ordinal);
            Drafts.Add(item);
        }

        foreach (var item in open)
        {
            Open.Add(item);
        }

        foreach (var item in resolved)
        {
            Resolved.Add(item);
        }

        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        OpenCommand = new RelayCommand(() => panel.Open(this));
        FinishCommand = finish is null
            ? null
            : new AsyncRelayCommand(ct => { finish(this); return Task.CompletedTask; }, () => true);
    }

    /// <summary>The file's path as stored, or empty for the group of review-level comments.</summary>
    public string Path { get; }

    /// <summary>The path, or the word that stands in for it when the comments are about the review as a whole.</summary>
    public string Title => Path.Length > 0 ? Path : InspectorStrings.ReviewPanelReviewLevel;

    /// <summary>Whether the heading opens anything: a review-level group has no file to open.</summary>
    public bool CanOpen => Path.Length > 0;

    public ObservableCollection<ReviewEntryViewModel> Drafts { get; } = [];

    public ObservableCollection<ReviewEntryViewModel> Open { get; } = [];

    public ObservableCollection<ReviewEntryViewModel> Resolved { get; } = [];

    public int DraftCount => Drafts.Count;

    public int OpenCount => Open.Count;

    public int ResolvedCount => Resolved.Count;

    public bool HasDrafts => Drafts.Count > 0;

    public bool HasOpen => Open.Count > 0;

    public bool HasResolved => Resolved.Count > 0;

    /// <summary>Whether this file still holds something that gates its step; a count of zero draws no badge at all.</summary>
    public bool HasBlocking => blockingCount > 0;

    public int BlockingCount => blockingCount;

    /// <summary>"3 条阻塞" / "3 blocking": how many blocking comments this file still holds.</summary>
    public string BlockingLabel => HasBlocking ? InspectorStrings.ReviewPanelBlockingCount(blockingCount) : string.Empty;

    /// <summary>"草稿 1 · 未解决 1 · 已解决 2": the file's rows by subsection, so the collapsed heading still says what is inside.</summary>
    public string CountsText => InspectorStrings.ReviewPanelFileCounts(DraftCount, OpenCount, ResolvedCount);

    /// <summary>Whether the subsections are shown; folded by the reader and remembered across refreshes by path.</summary>
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (Set(ref isExpanded, value))
            {
                panel.GroupExpansionChanged(this);
            }
        }
    }

    /// <summary>Folds or unfolds the file's subsections.</summary>
    public RelayCommand ToggleCommand { get; }

    /// <summary>Opens the file (at the first comment's anchor when it has one; the panel turns it into a shell jump).</summary>
    public RelayCommand OpenCommand { get; }

    /// <summary>
    /// "Done": mark this file finished from the review panel, with the same mark the changes view writes (its own "done"). Null
    /// when the panel was built without a way to learn the file's content fingerprint, which is what a test gets; the button is
    /// then not drawn. A review-level group has no file to finish, and a file with open blocking findings is refused there.
    /// </summary>
    public AsyncRelayCommand? FinishCommand { get; }

    /// <summary>Whether this group draws a "done" action at all.</summary>
    public bool CanFinish => FinishCommand is not null && Path.Length > 0;

    /// <summary>Re-reads the localized texts after a language switch; the panel calls this for every group.</summary>
    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(BlockingLabel));
        OnPropertyChanged(nameof(CountsText));
        foreach (var row in Drafts)
        {
            row.RefreshText();
        }

        foreach (var row in Open)
        {
            row.RefreshText();
        }

        foreach (var row in Resolved)
        {
            row.RefreshText();
        }
    }
}

/// <summary>
/// What the review panel needs from the changes view to finish a file there: the fingerprint the file's "done" mark is stored
/// against. The changes view is the one that computes it (from the diff), so the panel asks instead of deriving a second answer -
/// a mark the changes view cannot match is a file that stays unfinished however often it is ticked.
/// </summary>
/// <param name="FingerprintOf">The diff fingerprint of a workspace-relative path, or null when the file is not in the change set.</param>
internal sealed record FileReviewSeam(Func<string, string?> FingerprintOf)
{
    /// <summary>
    /// The hash of a file's current bytes, for a region comment's "outdated": the review panel has no file reader of its own,
    /// and the answer has to be the same one the preview's own region surface computes. It takes the workspace and the
    /// workspace-relative path, which is the shape the panel holds - an absolute path would have to be guessed against the
    /// process's current directory.
    /// </summary>
    public Func<string, string, string?>? ContentHashOf { get; init; }
}

/// <summary>
/// What the review panel's "review all steps" needs from the shell: the session's checklist (the steps to review, in the
/// order the plan holds them) and the one entry that starts a step review without a turn - the same entry the plan panel's row
/// uses, so a review started from either door is the same review. Null when the panel was built without it, which is what a
/// panel in a test has: the button is then not drawn at all.
/// </summary>
/// <param name="Todos">Where the session's plan is read from; the panel knows the session, not the steps.</param>
/// <param name="Start">Starts one review of a step of that session; the answer is Core's three-way result.</param>
internal sealed record StepReviewSeam(
    ITodoStore Todos,
    Func<string, string, CancellationToken, Task<ReviewStartResult>> Start,
    Func<string, string, CancellationToken, Task<StepReviewApproval>> Approve)
{
    /// <summary>The step a session is working on right now, read from its own plan: what a comment must be bound to before it can
    /// hold anything back. Null when nothing is in progress - a comment raised to blocking then would gate nothing.</summary>
    internal async Task<string?> CurrentStepIdAsync(string sessionId, CancellationToken ct)
    {
        var items = await Todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        foreach (var item in items)
        {
            if (item.Status == TodoStatus.InProgress)
            {
                return item.Id;
            }
        }

        return null;
    }

    /// <summary>The checklist item with this id from the session's plan, or null when the plan has none.</summary>
    internal async Task<TodoItem?> StepAsync(string sessionId, string stepId, CancellationToken ct)
    {
        var items = await Todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        foreach (var item in items)
        {
            if (string.Equals(item.Id, stepId, StringComparison.Ordinal))
            {
                return item;
            }
        }

        return null;
    }
}

/// <summary>
/// Review comments of the active tab's session, grouped by file the way a reader walks them: every file has its heading
/// (blocking count, the three counts, its own "done") and, when expanded, its drafts, unresolved and closed rows. A comment
/// belongs to the session that wrote it, so the sessions sharing one worktree each read only their own.
/// <para>Ticks are kept as comment ids, not as row objects: a refresh rebuilds every row, because the store is the only truth,
/// and a selection that lived on the rows would be gone after the first write of another overlay. The action bar's batches
/// write through <see cref="ReviewSender"/>, the store or one of its batch calls and stop there - the change event the write
/// raises is the panel's one refresh path, and a refresh of its own would read the same rows twice. What a batch did goes into
/// the status line, which a refresh does not clear: it stays until the next action or another session.</para>
/// </summary>
internal sealed class ReviewPanelViewModel : ObservableObject, IDisposable
{
    /// <summary>The <c>review_comments.resolved_by</c> word a resolve made in this panel is stored with.</summary>
    private const string UserResolver = "user";

    private readonly ReviewStore store;
    private readonly Action<ReviewOpenTarget> openTarget;
    private readonly Func<ReviewServices?> services;
    private readonly StepReviewSeam? stepReviews;
    private readonly FileReviewSeam? fileReview;

    /// <summary>The drafts the user ticked, by id; the rows of that subsection are rebuilt on every refresh.</summary>
    private readonly HashSet<long> selectedDrafts = [];

    /// <summary>The closed comments the user ticked, by id; kept apart from the drafts so one batch never mixes them.</summary>
    private readonly HashSet<long> selectedClosed = [];

    /// <summary>The files the reader folded, by path; an untouched file starts expanded and the fold survives a refresh.</summary>
    private readonly HashSet<string> collapsedPaths = new(StringComparer.Ordinal);

    private PanelContext context = PanelContext.Empty;
    private LocText? receipt;
    private bool receiptIsFailure;

    /// <summary>Whether the inline editor of an overall comment is open.</summary>
    private bool writingOverall;

    /// <summary>What is typed in that editor; empty until somebody writes something.</summary>
    private string overallText = string.Empty;

    /// <summary>
    /// One write at a time from this panel's own buttons: the batch buttons are disabled while one runs, because two sends that
    /// overlap would hand the same draft to the agent twice. A row's own decision shares the flag for its brief duration, so
    /// the batches never start in the middle of one.
    /// </summary>
    private bool busy;

    private bool isLoading;
    private LocText? loadError;
    private int draftCount;
    private int openCount;
    private int closedCount;
    private StoredReviewGuide? guide;
    private bool guideExpanded;
    private int refreshGeneration;
    private bool disposed;

    /// <summary>The thread the panel was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    public ReviewPanelViewModel(
        ReviewStore store,
        Action<ReviewOpenTarget> openTarget,
        Func<ReviewServices?> services,
        StepReviewSeam? stepReviews = null,
        FileReviewSeam? fileReview = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(openTarget);
        ArgumentNullException.ThrowIfNull(services);
        this.store = store;
        this.openTarget = openTarget;
        this.services = services;
        this.stepReviews = stepReviews;
        this.fileReview = fileReview;
        RefreshCommand = new AsyncRelayCommand(
            ct => RefreshAsync(ct),
            () => true,
            exception => SetReceipt(LocText.Literal(exception.Message), failure: true));
        SendSelectedCommand = new AsyncRelayCommand(
            ct => SendDraftsAsync([.. selectedDrafts], ct),
            () => !busy && selectedDrafts.Count > 0 && context.HasSession && services() is not null,
            Report);
        DeleteSelectedCommand = new AsyncRelayCommand(
            ct => DeleteDraftsAsync([.. selectedDrafts], ct),
            () => !busy && selectedDrafts.Count > 0 && context.HasSession,
            Report);
        SendAllCommand = new AsyncRelayCommand(
            ct => SendDraftsAsync([.. AllDrafts()], ct),
            () => !busy && draftCount > 0,
            Report);
        ArchiveSelectedCommand = new AsyncRelayCommand(
            ct => ArchiveAsync([.. selectedClosed], ct),
            () => !busy && selectedClosed.Count > 0 && context.HasSession,
            Report);
        ReviewAllCommand = new AsyncRelayCommand(ReviewAllAsync, () => CanReviewAll, Report);
        CompleteRoundCommand = new AsyncRelayCommand(CompleteRoundAsync, () => CanCompleteRound, Report);
        OpenOverallCommentCommand = new RelayCommand(OpenOverallComment, () => CanWriteOverallComment && !writingOverall);
        SaveOverallCommentCommand = new AsyncRelayCommand(ct => WriteOverallCommentAsync(send: false, ct), () => CanWriteOverallComment && HasOverallText, Report);
        SendOverallCommentCommand = new AsyncRelayCommand(ct => WriteOverallCommentAsync(send: true, ct), () => CanWriteOverallComment && HasOverallText, Report);
        CancelOverallCommentCommand = new RelayCommand(CloseOverallComment, () => writingOverall);
        // One subscription for the life of the panel: the store never changes, and an event names its scope, which is
        // compared with the context attached at that moment (a tab switch re-reads on its own anyway).
        store.Changed += OnStoreChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The file-grouped list: one group per file (and one for the review-level comments), sorted by path.</summary>
    public ObservableCollection<ReviewFileGroupViewModel> Files { get; } = [];

    public AsyncRelayCommand RefreshCommand { get; }

    /// <summary>Sends the ticked drafts, one message per file, through <see cref="ReviewSender"/>.</summary>
    public AsyncRelayCommand SendSelectedCommand { get; }

    /// <summary>Deletes the ticked drafts; only a draft can go, so nothing the agent was given is lost.</summary>
    public AsyncRelayCommand DeleteSelectedCommand { get; }

    /// <summary>Sends every draft of the session, ticked or not: the whole list in one go.</summary>
    public AsyncRelayCommand SendAllCommand { get; }

    /// <summary>Files away the ticked closed comments (the store archives only a resolved or dismissed row).</summary>
    public AsyncRelayCommand ArchiveSelectedCommand { get; }

    /// <summary>
    /// Reviews this session's plan one step at a time: no turn, no queue, nothing waiting for a reviewer - each step of the
    /// plan that has a change set (done, or being worked on) is handed to the same entry the plan panel's row uses, in plan
    /// order, and Core's one-review-per-working-directory rule is what a press meets after the first step (the status line then
    /// says how many started and how many are left).
    /// </summary>
    public AsyncRelayCommand ReviewAllCommand { get; }

    /// <summary>"Finish round": the person's own approval plus archiving what is closed. Needs a step in progress, a store, and
    /// no open blocking finding on that step - the same three conditions the gate itself would apply.</summary>
    public AsyncRelayCommand CompleteRoundCommand { get; }

    public bool CanCompleteRound => stepReviews is not null && context.HasSession && !busy;

    public bool ShowCompleteRound => stepReviews is not null;

    /// <summary>True when this panel was given the step-review seam at all: without it there is no button to draw.</summary>
    public bool ShowReviewAll => stepReviews is not null;

    /// <summary>
    /// What the last finished review said about the change itself: one paragraph on what it does, and the order that makes it
    /// readable. Empty when no review of this session left a guide, which is the ordinary state before the first one.
    /// </summary>
    public string GuideSummary => guide?.Guide.Summary ?? string.Empty;

    /// <summary>Whether a guide carries a summary worth showing.</summary>
    public bool HasGuideSummary => GuideSummary.Length > 0;

    /// <summary>The suggested reading order, one row per step; empty when the reviewer named none.</summary>
    public IReadOnlyList<ReviewGuideStepViewModel> GuideSteps { get; private set; } = [];

    /// <summary>Whether the guide names any file to read first.</summary>
    public bool HasGuideSteps => GuideSteps.Count > 0;

    /// <summary>Whether anything at all is shown of the guide, so the section can fold away when it is not.</summary>
    public bool HasGuide => HasGuideSummary || HasGuideSteps;

    /// <summary>Whether the guide section is expanded; collapsed by default, because it is guidance and not the work.</summary>
    public bool IsGuideExpanded
    {
        get => guideExpanded;
        set
        {
            if (Set(ref guideExpanded, value))
            {
                OnPropertyChanged(nameof(GuideChevron));
            }
        }
    }

    public string GuideChevron => isGuideExpandedGlyph(guideExpanded);

    private static string isGuideExpandedGlyph(bool expanded) => expanded ? "" : "";

    private bool CanReviewAll => !busy && stepReviews is not null && context.HasSession;

    /// <summary>
    /// "整体评论…": whether the panel may open the editor of a comment about the whole change. It needs a session (the comment
    /// belongs to one) and no other write in flight; it needs no file, which is the whole point of the row.
    /// </summary>
    public bool CanWriteOverallComment => !busy && context.HasSession;

    /// <summary>Whether the inline overall-comment editor is on screen.</summary>
    public bool IsOverallCommentOpen => writingOverall;

    /// <summary>What the overall-comment editor holds; a write needs something that is not only whitespace.</summary>
    public string OverallCommentText
    {
        get => overallText;
        set
        {
            if (!Set(ref overallText, value ?? string.Empty))
            {
                return;
            }

            OnPropertyChanged(nameof(HasOverallText));
            NotifyActions();
        }
    }

    /// <summary>Whether the editor holds text, which is what enables its two write buttons.</summary>
    public bool HasOverallText => overallText.Trim().Length > 0;

    /// <summary>Opens the inline editor below the overall-comment button; nothing is written until one of its buttons is pressed.</summary>
    public RelayCommand OpenOverallCommentCommand { get; }

    /// <summary>"保存草稿": stores the comment as a draft, where the drafts subsection picks it up like any other draft.</summary>
    public AsyncRelayCommand SaveOverallCommentCommand { get; }

    /// <summary>"发送": stores the comment and delivers it through <see cref="ReviewSender"/> in one press.</summary>
    public AsyncRelayCommand SendOverallCommentCommand { get; }

    /// <summary>"取消": closes the editor and drops what was typed; nothing was written yet, so nothing is deleted.</summary>
    public RelayCommand CancelOverallCommentCommand { get; }

    public int DraftCount => draftCount;

    /// <summary>How many rows sit in the open subsections; the groups they are spread over are its files.</summary>
    public int OpenCount => openCount;

    public int ResolvedCount => closedCount;

    public int TotalCount => draftCount + openCount + closedCount;

    public bool HasDrafts => draftCount > 0;

    public bool HasOpen => openCount > 0;

    public bool HasResolved => closedCount > 0;

    /// <summary>An open session with nothing in it: the panel says so instead of drawing an empty list.</summary>
    public bool IsEmpty => context.HasSession && TotalCount == 0 && !isLoading && loadError is null;

    /// <summary>No rows yet and a read in flight: a caption rather than an empty list that would read as "no comments".</summary>
    public bool ShowsLoading => isLoading && TotalCount == 0;

    /// <summary>No rows and the read failed: the only place the reason and the retry reach the user.</summary>
    public bool ShowLoadFailure => loadError is { IsEmpty: false } && TotalCount == 0;

    public string LoadFailureText => loadError?.Resolve() ?? string.Empty;

    /// <summary>
    /// "已发送 2 个文件 · 1 个文件未发出：a.cs（已撤回）" after a batch, "没有打开的会话" without a session, and empty the rest of
    /// the time - the file heads carry their own counts.
    /// </summary>
    public string Summary => StatusText().Resolve();

    public bool HasSummary => !StatusText().IsEmpty;

    /// <summary>"发送所选 2" / "Send 2 selected": the button names its own scope, so it never reads as "send everything".</summary>
    public string SendSelectedLabel => InspectorStrings.ReviewPanelSendSelected(selectedDrafts.Count);

    public string DeleteSelectedLabel => InspectorStrings.ReviewPanelDeleteSelected(selectedDrafts.Count);

    /// <summary>"归档所选 2" / "Archive 2 selected".</summary>
    public string ArchiveSelectedLabel => InspectorStrings.ReviewPanelArchiveSelected(selectedClosed.Count);

    /// <summary>"发送全部 3" / "Send all 3".</summary>
    public string SendAllLabel => InspectorStrings.ReviewPanelSendAllCount(draftCount);

    /// <summary>"已选 2" / "2 selected": how many rows the two batches would take.</summary>
    public string SelectionLabel => InspectorStrings.ReviewPanelSelectedCount(selectedDrafts.Count + selectedClosed.Count);

    public bool HasSelection => selectedDrafts.Count > 0 || selectedClosed.Count > 0;

    public bool HasSelectedDrafts => selectedDrafts.Count > 0;

    public bool HasSelectedClosed => selectedClosed.Count > 0;

    /// <summary>Whether the bottom action bar has anything to offer: drafts to send or rows ticked.</summary>
    public bool ShowActionBar => draftCount > 0 || HasSelection;

    public void Attach(PanelContext panelContext)
    {
        var changed = !context.CoversReviewScope(panelContext.WorkingDirectory, panelContext.SessionId);
        context = panelContext;
        if (changed)
        {
            // Another session's rows are not this one's to keep, not even for the moment a read takes: the ticks, the folds,
            // the status line and every group all start from nothing.
            Clear();
        }

        // Always re-read: the rows are one query for one context, and a tab switch must never leave another session's
        // rows on screen.
        _ = RefreshAsync(CancellationToken.None);
    }

    /// <summary>Opens the code the row is about (the shell decides which editor, diff or preview shows it and focuses it).</summary>
    internal void Open(ReviewEntryViewModel entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.CanOpen)
        {
            openTarget(entry.Target);
        }
    }

    /// <summary>Opens the file: the first anchored comment of the group (open, then draft, then closed) decides which surface shows it.</summary>
    internal void Open(ReviewFileGroupViewModel group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var row = group.Open.FirstOrDefault(static item => item.CanOpen)
            ?? group.Drafts.FirstOrDefault(static item => item.CanOpen)
            ?? group.Resolved.FirstOrDefault(static item => item.CanOpen);
        if (row is not null)
        {
            openTarget(row.Target);
        }
        else if (group.CanOpen)
        {
            openTarget(new ReviewOpenTarget(group.Path, 0, 0, ReviewCommentSide.Worktree, false, null));
        }
    }
    public async Task RefreshAsync(CancellationToken ct)
    {
        var generation = Interlocked.Increment(ref refreshGeneration);
        if (!context.HasSession)
        {
            Clear();
            return;
        }

        if (TotalCount == 0)
        {
            isLoading = true;
            loadError = null;
            RaiseState();
        }

        var workingDirectory = context.WorkingDirectory;
        var sessionId = context.SessionId;
        try
        {
            var read = await BackgroundRead.RunAsync(
                    async token =>
                    {
                        var comments = await store
                            // Same ceiling the gate's own reads use (the store clamps to its maximum): a panel that stopped at the
                            // default page size would hide an old blocking row the step gate still counts.
                            .QueryAsync(
                                new ReviewQuery { WorkspacePath = workingDirectory, SessionId = sessionId, Limit = int.MaxValue },
                                token)
                            .ConfigureAwait(false);
                        // The file heads say how much each file still blocks; the counts are one query of their own, read
                        // with the rows so both describe the same moment.
                        var blocking = await store
                            .OpenBlockingByFileAsync(workingDirectory, sessionId, token)
                            .ConfigureAwait(false);
                        // The reviewer's guide is guidance, not a comment: read the most recent guide (step or branch) so the
                        // panel shows what the change does and where to start reading it.
                        var guide = await store
                            .GetLatestGuideAsync(workingDirectory, sessionId, token)
                            .ConfigureAwait(false);
                        return new ReviewRead(comments, blocking, guide);
                    },
                    ct)
                .ConfigureAwait(true);
            if (generation != Volatile.Read(ref refreshGeneration) || disposed)
            {
                // Another context was attached while this read ran: its rows belong to the session that asked for them.
                return;
            }

            Apply(read);
        }
        catch (Exception exception) when (ReviewSurfaceCore.IsStoreFailure(exception))
        {
            if (generation != Volatile.Read(ref refreshGeneration) || disposed)
            {
                return;
            }

            AppLogs.Review.ZLogWarning($"review panel read failed: {exception.Message}");
            loadError = LocText.Literal(exception.Message);
            isLoading = false;
            SetReceipt(loadError, failure: true);
            RaiseState();
        }
    }

    /// <summary>
    /// "Done" on one file group: the same mark the changes view's own per-file done writes, stored against the file's content
    /// fingerprint so a changed diff drops it. Refused with the count when that file still holds an open blocking or major
    /// comment - the same judgement the changes view applies, read from the same rows - because a file with queued findings is
    /// not finished. A file the changes view does not list has no fingerprint to bind to and is refused by name.
    /// </summary>
    private async Task FinishFileAsync(ReviewFileGroupViewModel group)
    {
        if (fileReview is not { } files || !context.HasSession)
        {
            return;
        }

        await RunAsync(async () =>
        {
            if (files.FingerprintOf(group.Path) is not { } fingerprint)
            {
                SetReceipt(InspectorStrings.ReviewPanelFinishNoFileText(group.Path), failure: true);
                return;
            }

            var sessionId = context.SessionId;
            var blocking = await store
                .OpenBlockingByFileAsync(context.WorkingDirectory, sessionId, ct: CancellationToken.None)
                .ConfigureAwait(true);
            foreach (var file in blocking)
            {
                if (!string.Equals(file.FilePath, group.Path, StringComparison.Ordinal))
                {
                    continue;
                }

                SetReceipt(InspectorStrings.ReviewPanelFinishBlockedText(group.Path, file.Count), failure: true);
                return;
            }

            // The changes view reads marks back through the store's change event, so this mark is the "done" the file shows
            // there - one mark, one answer, no second table.
            await store
                .SetMarkAsync(context.WorkingDirectory, sessionId, ReviewMarkKind.Viewed, group.Path, fingerprint)
                .ConfigureAwait(true);
            SetReceipt(InspectorStrings.ReviewPanelFinishDoneText(group.Path));
        }).ConfigureAwait(true);
    }

    /// <summary>
    /// "Resolve": the comment was dealt with. Written as the user, so the row says who closed it; the store's change event
    /// brings the panel to the new state.
    /// </summary>
    internal Task ResolveAsync(long id, CancellationToken ct) =>
        WriteAsync(() => store.ResolveAsync(id, UserResolver, ct));

    /// <summary>"Dismiss": the user rejects the comment. It stays unresolved on purpose (that is what dismissed means) and leaves the open queue.</summary>
    internal Task DismissAsync(long id, CancellationToken ct) => WriteAsync(() => store.DismissAsync(id, ct));

    /// <summary>
    /// "Downgrade": the comment drops to <see cref="ReviewSeverity.Minor"/>, the severities below the two the step gate reads,
    /// so it stops holding its step back without pretending it was dealt with.
    /// </summary>
    internal Task DowngradeAsync(long id, CancellationToken ct) =>
        WriteAsync(() => store.SetSeverityAsync(id, ReviewSeverity.Minor, ct));

    /// <summary>Raises one of the user's comments to blocking, so the step cannot be done until it is closed.</summary>
    internal async Task BlockAsync(long id, CancellationToken ct)
    {
        // A comment keeps the step it was written for, and that step may be done by now: binding it to nothing would show a
        // "blocking" row that holds no step back. So the step is re-stamped to whatever is in progress now, and when nothing is,
        // the raise is refused with that reason rather than pretending.
        var sessionId = context.SessionId;
        var stepId = stepReviews is null || sessionId.Length == 0
            ? null
            : await stepReviews.CurrentStepIdAsync(sessionId, ct).ConfigureAwait(true);
        if (string.IsNullOrEmpty(stepId))
        {
            SetReceipt(InspectorStrings.ReviewPanelBlockNeedsStepText(), failure: true);
            return;
        }

        await WriteAsync(async () =>
        {
            await store.SetStepAsync(id, stepId, ct).ConfigureAwait(false);
            return await store.SetSeverityAsync(id, ReviewSeverity.Blocking, ct).ConfigureAwait(false);
        }).ConfigureAwait(true);
    }

    /// <summary>"Accept the push back": the user agrees with the agent, and the store dismisses the comment as the agent's answer having been right.</summary>
    internal Task AcceptPushBackAsync(long id, CancellationToken ct) =>
        WriteAsync(() => store.AdjudicateAsync(id, accept: true, ct));

    /// <summary>"It stands": the push back is rejected and the comment is open again for a new answer.</summary>
    internal Task UpholdAsync(long id, CancellationToken ct) =>
        WriteAsync(() => store.AdjudicateAsync(id, accept: false, ct));

    /// <summary>
    /// "Answer": the user answered the agent's question, so the comment returns to the open queue and waits for the agent to
    /// act on it. The answer itself is not typed here - the user's words go to the agent in the composer, where they belong to
    /// a turn.
    /// </summary>
    internal Task AnswerAsync(long id, CancellationToken ct) => WriteAsync(() => store.AnswerAsync(id, ct));

    /// <summary>
    /// "Send": one message per file, each file atomic on its own (see <see cref="ReviewSender"/>), and the result - files sent,
    /// files not sent and why - into the status line. A file that fails does not stop the ones after it, and the store's
    /// change event refreshes the rows that went out.
    /// </summary>
    internal Task SendDraftsAsync(IReadOnlyList<long> ids, CancellationToken ct) =>
        RunAsync(async () =>
        {
            if (ids.Count == 0)
            {
                return;
            }

            if (!context.HasSession || services() is not { } svc)
            {
                SetReceipt(InspectorStrings.ReviewNoSessionText());
                return;
            }

            var sender = new ReviewSender(store, new ReviewOwner(context.WorkingDirectory, context.SessionId), svc);
            var result = await sender.SendAsync(ids, ct).ConfigureAwait(true);
            SetReceipt(SendResultText(result));
        });

    /// <summary>"Delete": the ticked drafts go; the store refuses every id that is not a draft, so a row the agent was given is never lost.</summary>
    internal Task DeleteDraftsAsync(IReadOnlyList<long> ids, CancellationToken ct) =>
        RunAsync(async () =>
        {
            if (ids.Count == 0)
            {
                return;
            }

            var removed = await store.DeleteDraftsAsync(ids, ct).ConfigureAwait(true);
            SetReceipt(InspectorStrings.ReviewPanelDeletedCountText(removed));
        });

    /// <summary>"Archive": the ticked closed comments leave the panel but stay rows - the store archives only a resolved or dismissed one.</summary>
    internal Task ArchiveAsync(IReadOnlyList<long> ids, CancellationToken ct) =>
        RunAsync(async () =>
        {
            if (ids.Count == 0)
            {
                return;
            }

            var archived = await store.ArchiveAsync(ids, ct).ConfigureAwait(true);
            SetReceipt(InspectorStrings.ReviewPanelArchivedCountText(archived));
        });

    /// <summary>Opens the inline overall-comment editor; the text is whatever was left from a cancelled edit.</summary>
    private void OpenOverallComment()
    {
        writingOverall = true;
        OnPropertyChanged(nameof(IsOverallCommentOpen));
        NotifyActions();
    }

    /// <summary>Closes it and forgets the text: nothing was stored, so nothing is deleted.</summary>
    private void CloseOverallComment()
    {
        writingOverall = false;
        overallText = string.Empty;
        OnPropertyChanged(nameof(IsOverallCommentOpen));
        OnPropertyChanged(nameof(OverallCommentText));
        OnPropertyChanged(nameof(HasOverallText));
        NotifyActions();
    }

    /// <summary>
    /// The one write of the overall-comment editor: a comment about the review itself - no file, no line, no anchor,
    /// <see cref="ReviewCommentKind.Review"/> - stored as a draft, and with <paramref name="send"/> also handed to
    /// <see cref="ReviewSender"/> in the same press. Saving leaves it in the drafts subsection, where it is sent, edited or
    /// deleted like any other draft; the store's change event is what puts it on screen.
    /// </summary>
    private Task WriteOverallCommentAsync(bool send, CancellationToken ct) =>
        RunAsync(async () =>
        {
            if (!context.HasSession)
            {
                SetReceipt(InspectorStrings.ReviewNoSessionText());
                return;
            }

            var svc = services();
            if (send && svc is null)
            {
                SetReceipt(InspectorStrings.ReviewNoSessionText());
                return;
            }

            if (overallText.Trim() is not { Length: > 0 } body)
            {
                return;
            }

            string? stepId = null;
            if (svc?.CurrentStepId is { } readStep)
            {
                stepId = await readStep(context.SessionId, ct).ConfigureAwait(true);
            }
            else if (stepReviews is { } seam)
            {
                stepId = await seam.CurrentStepIdAsync(context.SessionId, ct).ConfigureAwait(true);
            }

            var added = await store.AddAsync(
                new NewReviewComment
                {
                    WorkspacePath = context.WorkingDirectory,
                    SessionId = context.SessionId,
                    // About the review and no file: the store keeps such a row with an empty path and lines 0, which is what
                    // makes it its own group in the panel and its own message here.
                    FilePath = string.Empty,
                    NewLineStart = 0,
                    Body = body,
                    Kind = ReviewCommentKind.Review,
                    Severity = ReviewSeverity.Note,
                    StepId = stepId,
                },
                ct).ConfigureAwait(true);
            CloseOverallComment();
            if (!send || svc is null)
            {
                // "Save draft" stops here: the row is in the drafts subsection, and nothing has been given to the agent yet.
                SetReceipt(ReviewStrings.ReviewEditorSavedText());
                return;
            }

            var sender = new ReviewSender(store, new ReviewOwner(context.WorkingDirectory, context.SessionId), svc);
            var result = await sender.SendAsync([added.Id], ct).ConfigureAwait(true);
            SetReceipt(SendResultText(result));
        });

    /// <summary>
    /// "Finish round": record a human approval of the step in progress - the same coverage a reviewer's approve leaves - and
    /// archive the comments that are already closed. Refused when nothing is in progress, when a blocking comment is still open
    /// (the gate would refuse the step anyway, so approving first would only lie), or when the host cannot name the worktree.
    /// </summary>
    internal Task CompleteRoundAsync(CancellationToken ct) =>
        RunAsync(async () =>
        {
            if (stepReviews is not { } seam || !context.HasSession)
            {
                SetReceipt(InspectorStrings.ReviewNoSessionText());
                return;
            }

            var sessionId = context.SessionId;
            var stepId = await seam.CurrentStepIdAsync(sessionId, ct).ConfigureAwait(true);
            if (string.IsNullOrEmpty(stepId))
            {
                SetReceipt(InspectorStrings.ReviewPanelCompleteRoundNoStepText(), failure: true);
                return;
            }

            var blocking = await store.OpenBlockingAsync(sessionId, stepId, ct).ConfigureAwait(true);
            if (blocking.Count > 0)
            {
                SetReceipt(InspectorStrings.ReviewPanelCompleteRoundBlockedText(blocking.Count), failure: true);
                return;
            }

            var approval = await seam.Approve(sessionId, stepId, ct).ConfigureAwait(true);
            if (!approval.Ok)
            {
                SetReceipt(approval.Reason is { Length: > 0 } reason ? LocText.Literal(reason) : InspectorStrings.ReviewPanelCompleteRoundNoStepText(), failure: true);
                return;
            }

            var all = await store
                .QueryAsync(
                    new ReviewQuery { WorkspacePath = context.WorkingDirectory, SessionId = sessionId, Limit = int.MaxValue },
                    ct)
                .ConfigureAwait(true);
            var closed = all
                .Where(static comment => comment.IsResolved || comment.State == ReviewCommentState.Dismissed)
                .Select(static comment => comment.Id)
                .ToArray();
            var archived = closed.Length == 0 ? 0 : await store.ArchiveAsync(closed, ct).ConfigureAwait(true);
            // An approval is one condition of the gate, not all of them: the step still needs evidence of what was run. The receipt
            // says so rather than letting a person believe the round just marked the step complete.
            var step = await seam.StepAsync(sessionId, stepId, ct).ConfigureAwait(true);
            SetReceipt(Forge.Core.Tools.StepGate.IsVerified(step?.Verification)
                ? InspectorStrings.ReviewPanelCompleteRoundDoneText(archived)
                : InspectorStrings.ReviewPanelCompleteRoundNeedsVerificationText(archived));
        });

    /// <summary>
    /// "全部评审": one review per step of this session's plan, one after another and never in parallel - a review runs in the
    /// background and Core keeps one per working directory, so the second step's start is answered "busy" while the first one
    /// is still reading. That answer ends the walk (nothing more can start here) and the status line says how many started and
    /// how many are left; a refusal is about one step, so it is remembered and the walk goes on, and the line then names that
    /// reason after the two counts. Nothing here waits for a reviewer or starts another turn, and a plan that cannot be read, or
    /// one without a step that has a change set, says so instead of pressing the same button twice.
    /// </summary>
    internal Task ReviewAllAsync(CancellationToken ct) =>
        RunAsync(async () =>
        {
            if (stepReviews is not { } seam)
            {
                return;
            }

            if (!context.HasSession)
            {
                SetReceipt(InspectorStrings.ReviewNoSessionText());
                return;
            }

            var sessionId = context.SessionId;
            IReadOnlyList<TodoItem> plan;
            IReadOnlyList<TodoGroup> groups;
            IReadOnlyList<StepVerdictRow> verdicts;
            try
            {
                // The store reads run on the thread pool: forge.db is busy with the session store's writes, and the UI thread
                // must not wait for it.
                plan = await BackgroundRead
                    .RunAsync(token => seam.Todos.ListAsync(sessionId, token), ct)
                    .ConfigureAwait(true);
                groups = await BackgroundRead
                    .RunAsync(token => seam.Todos.ListGroupsAsync(sessionId, token), ct)
                    .ConfigureAwait(true);
                verdicts = await BackgroundRead
                    .RunAsync(token => store.GetStepVerdictsAsync(sessionId, token), ct)
                    .ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                AppLogs.Review.ZLogWarning($"could not read the plan of session '{sessionId}': {exception.Message}");
                SetReceipt(InspectorStrings.ReviewPanelReviewAllFailedText(LocText.Literal(exception.Message)), failure: true);
                return;
            }

            // Order steps by plan group order first, then by step order within each group (ungrouped items last), so multiple
            // groups whose per-group order_index values each start at 0 are never interleaved.
            var groupOrder = groups
                .OrderBy(static group => group.Order)
                .ThenBy(static group => group.Id, StringComparer.Ordinal)
                .Select((group, index) => (group.Id, Index: index))
                .ToDictionary(static entry => entry.Id, static entry => entry.Index, StringComparer.Ordinal);

            // Skip steps whose last recorded verdict is already Approve so pressing "Review next step" advances through the plan
            // instead of repeating step #1 forever.
            var approved = verdicts
                .Where(static row => row.Verdict == (int)Forge.Core.Tools.ReviewVerdict.Approve)
                .Select(static row => row.StepId)
                .ToHashSet(StringComparer.Ordinal);
            var steps = plan
                .Where(item => item.Status is TodoStatus.Done or TodoStatus.InProgress && !approved.Contains(item.Id))
                .OrderBy(item => item.GroupId is { Length: > 0 } gid && groupOrder.TryGetValue(gid, out var idx) ? idx : int.MaxValue)
                .ThenBy(static item => item.Order)
                .ThenBy(static item => item.Id, StringComparer.Ordinal)
                .ToArray();
            if (steps.Length == 0)
            {
                SetReceipt(InspectorStrings.ReviewPanelReviewAllNoneText());
                return;
            }

            var started = 0;
            var skipped = 0;
            var busy = false;
            var refused = default(LocText);
            foreach (var step in steps)
            {
                var result = await seam.Start(sessionId, step.Id, ct).ConfigureAwait(true);
                if (result.Status == ReviewStartStatus.Started)
                {
                    // Core keeps one starter review in flight per working directory, so stop after starting the next eligible step.
                    started++;
                    break;
                }

                // "Busy" is about the working directory, not about this step: nothing more can start here, so stop and say to wait.
                if (result.Status == ReviewStartStatus.Busy)
                {
                    busy = true;
                    break;
                }

                if (result.Status == ReviewStartStatus.NothingToReview)
                {
                    skipped++;
                    continue;
                }

                if (refused.IsEmpty)
                {
                    refused = result.Reason is { Length: > 0 } reason
                        ? LocText.Literal(reason)
                        : InspectorStrings.ReviewPanelReviewAllNotStartedText();
                }
            }

            if (started > 0)
            {
                SetReceipt(InspectorStrings.ReviewPanelReviewAllDoneText(started));
                return;
            }

            var left = steps.Length - skipped;
            if (busy)
            {
                SetReceipt(InspectorStrings.ReviewPanelReviewAllBusyText(0, left), failure: true);
                return;
            }

            if (!refused.IsEmpty)
            {
                SetReceipt(InspectorStrings.ReviewPanelReviewAllStoppedText(0, left, refused), failure: true);
                return;
            }

            SetReceipt(InspectorStrings.ReviewPanelReviewAllNoneText());
        });

    /// <summary>
    /// A row's tick changed. It is kept by id in the subsection the row belongs to, and the things a tick moves are re-read at
    /// once: the labels and the batch commands behind them.
    /// </summary>
    internal void RowSelectionChanged(ReviewEntryViewModel row)
    {
        var selected = row.IsDraft ? selectedDrafts : selectedClosed;
        if (row.IsSelected)
        {
            selected.Add(row.Id);
        }
        else
        {
            selected.Remove(row.Id);
        }

        NotifyActions();
    }

    /// <summary>Remembers which files the reader folded, so a refresh (or another overlay's write) does not open them again.</summary>
    internal void GroupExpansionChanged(ReviewFileGroupViewModel group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.IsExpanded)
        {
            collapsedPaths.Remove(group.Path);
        }
        else
        {
            collapsedPaths.Add(group.Path);
        }
    }

    /// <summary>
    /// Rebuilds the file list from one read. Rows are new objects every time, so the ticks are reconciled against what
    /// the store still holds: one that survived keeps its tick, one that left (sent, deleted, archived, resolved elsewhere) is
    /// forgotten rather than waiting to reappear on an id that may be reused later in the session.
    /// </summary>
    private void Apply(ReviewRead read)
    {
        var blocking = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in read.Blocking)
        {
            blocking[file.FilePath] = file.Count;
        }

        selectedDrafts.IntersectWith(read.Comments
            .Where(static comment => comment.Status == ReviewCommentStatus.Draft)
            .Select(static comment => comment.Id));
        selectedClosed.IntersectWith(read.Comments
            .Where(static comment => comment.Status != ReviewCommentStatus.Draft && !comment.IsOpen)
            .Select(static comment => comment.Id));

        var rows = new List<ReviewEntryViewModel>(read.Comments.Count);
        foreach (var comment in read.Comments)
        {
            rows.Add(new ReviewEntryViewModel(
                this,
                comment,
                selectedDrafts.Contains(comment.Id) || selectedClosed.Contains(comment.Id)));
        }

        var files = new List<ReviewFileGroupViewModel>(read.Comments.Count);
        foreach (var group in rows
            .GroupBy(static row => row.Path, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            var drafts = new List<ReviewEntryViewModel>();
            var open = new List<ReviewEntryViewModel>();
            var closed = new List<ReviewEntryViewModel>();
            foreach (var row in group)
            {
                if (row.IsDraft)
                {
                    drafts.Add(row);
                }
                else if (row.IsOpen)
                {
                    open.Add(row);
                }
                else
                {
                    closed.Add(row);
                }
            }

            files.Add(new ReviewFileGroupViewModel(
                this,
                group.Key,
                blocking.GetValueOrDefault(group.Key),
                drafts,
                open,
                closed,
                !collapsedPaths.Contains(group.Key),
                fileReview is null ? null : rowGroup => _ = FinishFileAsync(rowGroup)));
        }

        Files.Clear();
        foreach (var file in files)
        {
            Files.Add(file);
        }

        SetGuide(read.Guide);
        _ = ApplyRegionHashesAsync(files);

        if (receiptIsFailure)
        {
            // A read that succeeded withdraws the failure the previous one reported; a batch's own receipt is not a failure
            // and stays, because it is what the user asked for.
            receipt = null;
            receiptIsFailure = false;
        }

        isLoading = false;
        loadError = null;
        draftCount = rows.Count(static row => row.IsDraft);
        openCount = rows.Count(static row => !row.IsDraft && row.IsOpen);
        closedCount = rows.Count - draftCount - openCount;
        RaiseCounts();
    }

    /// <summary>
    /// Hands each region comment the hash of its file's current bytes, which is what makes "outdated" observable: the same
    /// predicate the preview uses, answered from the same place. Read off the UI thread, once per file that has a region
    /// comment, and only when the panel was given the seam - without it a region row simply shows where it points.
    /// </summary>
    private async Task ApplyRegionHashesAsync(IReadOnlyList<ReviewFileGroupViewModel> files)
    {
        if (fileReview?.ContentHashOf is not { } hashOf)
        {
            return;
        }

        var rows = files
            .SelectMany(static group => group.Drafts.Concat(group.Open).Concat(group.Resolved))
            .Where(static row => row.IsRegion)
            .ToArray();
        if (rows.Length == 0)
        {
            return;
        }

        var hashes = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var path in rows.Select(static row => row.Path).Distinct(StringComparer.Ordinal))
        {
            try
            {
                hashes[path] = await Task.Run(() => hashOf(context.WorkingDirectory, path)).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLogs.Review.ZLogWarning($"could not hash '{path}' for its region comments: {exception.Message}");
                hashes[path] = null;
            }
        }

        if (disposed)
        {
            return;
        }

        foreach (var row in rows)
        {
            row.CurrentHash = hashes.GetValueOrDefault(row.Path);
        }
    }

    /// <summary>Drops every group and everything selected with it, for a context that has no session to read.</summary>
    private void Clear()
    {
        receipt = null;
        receiptIsFailure = false;
        loadError = null;
        isLoading = false;
        selectedDrafts.Clear();
        selectedClosed.Clear();
        collapsedPaths.Clear();
        Files.Clear();
        SetGuide(null);
        draftCount = 0;
        openCount = 0;
        closedCount = 0;
        RaiseCounts();
    }

    /// <summary>
    /// Takes the guide one read returned: the summary and the reading order, or nothing when no review of this session left
    /// one. Only a real change notifies, so a refresh that read the same guide does not rebuild the section's rows.
    /// </summary>
    private void SetGuide(StoredReviewGuide? read)
    {
        var steps = read?.Guide.ReadingOrder ?? [];
        var summary = read?.Guide.Summary ?? string.Empty;
        var same = string.Equals(summary, GuideSummary, StringComparison.Ordinal)
            && steps.Count == GuideSteps.Count
            && !steps.Where((step, index) =>
                !string.Equals(step.Path, GuideSteps[index].Path, StringComparison.Ordinal)
                || !string.Equals(step.Why, GuideSteps[index].Why, StringComparison.Ordinal)).Any();
        guide = read;
        if (same)
        {
            return;
        }

        GuideSteps = steps.Select((step, index) => new ReviewGuideStepViewModel(index + 1, step.Path, step.Why, openTarget)).ToArray();
        OnPropertyChanged(nameof(GuideSummary));
        OnPropertyChanged(nameof(HasGuideSummary));
        OnPropertyChanged(nameof(GuideSteps));
        OnPropertyChanged(nameof(HasGuideSteps));
        OnPropertyChanged(nameof(HasGuide));
    }

    /// <summary>The drafts currently listed, across every file group; the send-all batch works on this set.</summary>
    private IReadOnlyList<long> AllDrafts()
    {
        var ids = new List<long>(draftCount);
        foreach (var file in Files)
        {
            foreach (var row in file.Drafts)
            {
                ids.Add(row.Id);
            }
        }

        return ids;
    }

    /// <summary>
    /// Runs one row action or batch. Nothing is refreshed afterwards: every write raises <see cref="ReviewStore.Changed"/>, which
    /// is the panel's one refresh path, and a refresh here as well would read the same rows twice. A store failure lands in the
    /// status line, exactly like a failed read; the rows it did not reach are left as the store has them.
    /// </summary>
    private async Task RunAsync(Func<Task> action)
    {
        busy = true;
        NotifyActions();
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception exception) when (ReviewSurfaceCore.IsStoreFailure(exception))
        {
            AppLogs.Review.ZLogWarning($"review panel action failed: {exception.Message}");
            SetReceipt(LocText.Literal(exception.Message), failure: true);
        }
        finally
        {
            busy = false;
            NotifyActions();
        }
    }

    private Task WriteAsync(Func<Task<bool>> write) => RunAsync(async () => await write().ConfigureAwait(true));

    /// <summary>
    /// "已发送 2 个文件" / "2 files sent", and when a file did not go out, why: one entry per failing file, in the order the sender
    /// tried them, each naming the file (or the review-level word for the group that has none).
    /// </summary>
    private static LocText SendResultText(ReviewSendResult result)
    {
        var failures = default(LocText);
        foreach (var failure in result.Failures)
        {
            var path = failure.FilePath.Length > 0
                ? LocText.Literal(failure.FilePath)
                : InspectorStrings.ReviewPanelReviewLevelText();
            var item = InspectorStrings.ReviewPanelSendFailureText(path, ReasonText(failure.Problem));
            failures = failures.IsEmpty ? item : InspectorStrings.ReviewPanelSendFailuresText(failures, item);
        }

        return InspectorStrings.ReviewPanelSendResult(result.SentFiles, result.FailedFiles, failures);
    }

    private static LocText ReasonText(ReviewSendProblem problem) => problem switch
    {
        ReviewSendProblem.SessionGone => InspectorStrings.ReviewPanelReasonSessionGoneText(),
        ReviewSendProblem.Withdrawn => InspectorStrings.ReviewPanelReasonWithdrawnText(),
        ReviewSendProblem.NotMarked => InspectorStrings.ReviewPanelReasonNotMarkedText(),
        ReviewSendProblem.RestoreFailed => InspectorStrings.ReviewPanelReasonRestoreFailedText(),
        _ => InspectorStrings.ReviewPanelReasonNoDraftsText(),
    };

    private LocText StatusText()
    {
        if (receipt is { } text)
        {
            return text;
        }

        return context.HasSession ? default : InspectorStrings.ReviewNoSessionText();
    }

    private void SetReceipt(LocText? value, bool failure = false)
    {
        receipt = value;
        receiptIsFailure = failure && value is { IsEmpty: false };
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasSummary));
    }

    /// <summary>
    /// Re-reads the counts the group heads and the action bar show and everything derived from them: the loading, failure and
    /// empty states, the status line and the labels and commands a selection moves.
    /// </summary>
    private void RaiseCounts()
    {
        OnPropertyChanged(nameof(DraftCount));
        OnPropertyChanged(nameof(OpenCount));
        OnPropertyChanged(nameof(ResolvedCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(HasDrafts));
        OnPropertyChanged(nameof(HasOpen));
        OnPropertyChanged(nameof(HasResolved));
        RaiseState();
        NotifyActions();
    }

    /// <summary>The state layer reads these: it only speaks while the list has no rows.</summary>
    private void RaiseState()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowsLoading));
        OnPropertyChanged(nameof(ShowLoadFailure));
        OnPropertyChanged(nameof(LoadFailureText));
    }

    private void NotifyActions()
    {
        OnPropertyChanged(nameof(SendSelectedLabel));
        OnPropertyChanged(nameof(DeleteSelectedLabel));
        OnPropertyChanged(nameof(ArchiveSelectedLabel));
        OnPropertyChanged(nameof(SendAllLabel));
        OnPropertyChanged(nameof(SelectionLabel));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasSelectedDrafts));
        OnPropertyChanged(nameof(HasSelectedClosed));
        OnPropertyChanged(nameof(ShowActionBar));
        OnPropertyChanged(nameof(CanWriteOverallComment));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasSummary));
        SendSelectedCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        SendAllCommand.NotifyCanExecuteChanged();
        ArchiveSelectedCommand.NotifyCanExecuteChanged();
        ReviewAllCommand.NotifyCanExecuteChanged();
        CompleteRoundCommand.NotifyCanExecuteChanged();
        OpenOverallCommentCommand.NotifyCanExecuteChanged();
        SaveOverallCommentCommand.NotifyCanExecuteChanged();
        SendOverallCommentCommand.NotifyCanExecuteChanged();
        CancelOverallCommentCommand.NotifyCanExecuteChanged();
    }

    /// <summary>A command that failed outside the store's own channel reports itself in the status line instead of vanishing.</summary>
    private void Report(Exception exception) => SetReceipt(LocText.Literal(exception.Message), failure: true);

    /// <summary>
    /// A review write in this panel's scope - one of the row actions, another overlay saving a draft, the agent answering a
    /// comment, the reviewer's findings landing - means the rows on screen are stale. The event is raised on the thread that
    /// committed the write, so the read is queued onto the UI thread the rows are bound to; another session or another
    /// worktree is not this panel's business.
    /// </summary>
    private void OnStoreChanged(object? sender, ReviewChangedEventArgs e)
    {
        if (disposed || !context.CoversReviewScope(e.WorkspacePath, e.SessionId))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && context.CoversReviewScope(e.WorkspacePath, e.SessionId))
            {
                _ = RefreshAsync(CancellationToken.None);
            }
        });
    }

    /// <summary>
    /// Re-reads the status line, the batch labels and hands the refresh down to every group and row: a row never subscribes to
    /// <see cref="Loc.LanguageChanged"/> itself, one strong reference per row would keep the panel alive.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the comment rows are bound on the
        // thread that built the panel.
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(SendSelectedLabel));
        OnPropertyChanged(nameof(DeleteSelectedLabel));
        OnPropertyChanged(nameof(ArchiveSelectedLabel));
        OnPropertyChanged(nameof(SendAllLabel));
        OnPropertyChanged(nameof(SelectionLabel));
        foreach (var file in Files)
        {
            file.RefreshText();
        }
    }

    /// <summary>Drops the store and language subscriptions; a panel that is gone must not be refreshed by either.</summary>
    public void Dispose()
    {
        disposed = true;
        store.Changed -= OnStoreChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    /// <summary>One read of the panel: the comments themselves, the blocking count of every file and the latest guide.</summary>
    private sealed record ReviewRead(
        IReadOnlyList<ReviewComment> Comments,
        IReadOnlyList<FileBlockingCount> Blocking,
        StoredReviewGuide? Guide);
}

// ---------------------------------------------------------------- spec tree

/// <summary>One spec of the graph, shown as part of the flat, virtualized row list of the spec tree.</summary>
internal sealed class SpecNodeViewModel : ObservableObject, IFlatTreeNode<SpecNodeViewModel>
{
    private readonly Action<SpecNodeViewModel> expansionChanged;
    private readonly List<SpecNodeViewModel> children = [];
    private SpecNodeViewModel? parent;
    private int guideMask;
    private bool isExpanded;

    public SpecNodeViewModel(int depth, bool isExpanded, Action<SpecNodeViewModel> expansionChanged)
    {
        Depth = depth;
        this.isExpanded = isExpanded;
        this.expansionChanged = expansionChanged;
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        OpenCommand = new RelayCommand(Open);
    }

    public required string Title { get; init; }

    public required string FullPath { get; init; }

    public required string Id { get; init; }

    public int Depth { get; private set; }

    /// <summary>The guide lines of this row: one step per expanded ancestor, aligned to that ancestor's chevron.</summary>
    public IReadOnlyList<IndentMark> Guides => IndentMarks.ForMask(guideMask);

    /// <summary>Documents use the file shape; a node with children uses the closed/open folder shape.</summary>
    public Geometry Icon => children.Count > 0
        ? (isExpanded ? TreeIcons.FolderOpen : TreeIcons.Folder)
        : TreeIcons.File;

    public IReadOnlyList<SpecNodeViewModel> Children => children;

    public bool HasToggle => children.Count > 0;

    public RelayCommand ToggleCommand { get; }

    public RelayCommand OpenCommand { get; }

    /// <summary>Chevron points right when collapsed, down when expanded.</summary>
    public bool ChevronRotated => isExpanded;

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (!Set(ref isExpanded, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ChevronRotated));
            OnPropertyChanged(nameof(Icon));
            foreach (var child in children)
            {
                child.RefreshGuideMask();
            }

            expansionChanged(this);
        }
    }

    public Action<string>? OpenFile { get; init; }

    public void Add(SpecNodeViewModel child)
    {
        children.Add(child);
        child.parent = this;
    }

    /// <summary>Sets the row's depth during the top-down build; the guide mask is derived from the parent, which is
    /// already assigned because the build walks parents first.</summary>
    public void SetDepth(int depth)
    {
        Depth = depth;
        guideMask = GuideMaskOf(parent);
        OnPropertyChanged(nameof(Guides));
    }

    private static int GuideMaskOf(SpecNodeViewModel? parent) =>
        parent is null
            ? 0
            : parent.guideMask | (parent.isExpanded && parent.Depth < 31 ? 1 << parent.Depth : 0);

    /// <summary>Recomputes this node's guide mask after an ancestor expanded or collapsed, then its subtree.</summary>
    private void RefreshGuideMask()
    {
        var next = GuideMaskOf(parent);
        if (next == guideMask)
        {
            return;
        }

        guideMask = next;
        OnPropertyChanged(nameof(Guides));
        foreach (var child in children)
        {
            child.RefreshGuideMask();
        }
    }

    private void Open() => OpenFile?.Invoke(FullPath);
}

/// <summary>
/// The spec tree of the active project root, following the declared parent hierarchy. The graph is read and the row list
/// is built on a pool thread; the panel keeps a virtualized row list and remembers which nodes the user collapsed. The
/// rows show the graph's own titles and status words, so only the summary is language-dependent and it is kept as a
/// <see cref="LocText"/>.
/// </summary>
internal sealed class SpecTreeViewModel : ObservableObject, IDisposable
{
    private readonly Func<string, SpecGraph> graphFactory;
    private readonly Action<string> openFile;
    private readonly FlatTree<SpecNodeViewModel> tree = new();
    private readonly HashSet<string> collapsedIds = new(StringComparer.Ordinal);
    private PanelContext context = PanelContext.Empty;
    private LocText summary = InspectorStrings.SpecNoProjectText();

    /// <summary>The thread the tree was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    public SpecTreeViewModel(Func<string, SpecGraph> graphFactory, Action<string> openFile)
    {
        this.graphFactory = graphFactory;
        this.openFile = openFile;
        RefreshCommand = new AsyncRelayCommand(
            ct => RefreshAsync(ct),
            () => Context.ProjectRoot is not null,
            exception => SetSummary(LocText.Literal(exception.Message)));
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The visible rows of the tree, in display order; the view virtualizes this one list.</summary>
    public RangeObservableCollection<SpecNodeViewModel> Rows => tree.Rows;

    public AsyncRelayCommand RefreshCommand { get; }

    public PanelContext Context => context;

    /// <summary>"12 份规格" / "12 specs", or why there is no tree, in the language of the moment it is read.</summary>
    public string Summary => summary.Resolve();

    public void Attach(PanelContext panelContext)
    {
        var changed = !string.Equals(context.ProjectRoot, panelContext.ProjectRoot, StringComparison.OrdinalIgnoreCase);
        context = panelContext;
        OnPropertyChanged(nameof(Context));
        if (changed)
        {
            collapsedIds.Clear();
            tree.Clear();
            _ = RefreshAsync(CancellationToken.None);
        }
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (context.ProjectRoot is not { } root || !Directory.Exists(root))
        {
            tree.Clear();
            SetSummary(InspectorStrings.SpecNoProjectText());
            return;
        }

        var collapsed = new HashSet<string>(collapsedIds, StringComparer.Ordinal);
        try
        {
            var built = await Task.Run(() => BuildAsync(root, collapsed, ct), ct).ConfigureAwait(true);
            tree.Replace(built.Rows);
            SetSummary(InspectorStrings.SpecCountText(built.Count));
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            SetSummary(LocText.Literal(exception.Message));
        }
    }

    private void SetSummary(LocText value)
    {
        summary = value;
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>The rows carry the graph's own titles; only the summary is resolved from the string table.</summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the summary is bound on the
        // thread that built the tree.
        if (Environment.CurrentManagedThreadId == uiThread)
        {
            OnPropertyChanged(nameof(Summary));
        }
    }

    /// <summary>Drops the language subscription; a panel that is gone must not be refreshed by the next language switch.</summary>
    public void Dispose() => Loc.Instance.LanguageChanged -= OnLanguageChanged;

    /// <summary>Reads the graph, maps it to node view models and flattens the visible rows, all on one pool thread.</summary>
    private async Task<(List<SpecNodeViewModel> Rows, int Count)> BuildAsync(
        string root,
        HashSet<string> collapsed,
        CancellationToken ct)
    {
        var graph = graphFactory(root);
        var nodes = await graph.ListAsync(ct).ConfigureAwait(false);
        var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();
            var view = await graph.GetAsync(node.Id, ct).ConfigureAwait(false);
            parents[node.Id] = view?.Frontmatter.Parent;
        }

        var byId = new Dictionary<string, SpecNodeViewModel>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            byId[node.Id] = new SpecNodeViewModel(0, !collapsed.Contains(node.Id), OnExpansionChanged)
            {
                Id = node.Id,
                Title = node.Title ?? node.Id,
                FullPath = Path.Combine(root, node.Path.Replace('/', Path.DirectorySeparatorChar)),
                OpenFile = openFile,
            };
        }

        var roots = new List<SpecNodeViewModel>();
        foreach (var node in nodes)
        {
            var parent = parents[node.Id];
            if (parent is not null && byId.TryGetValue(parent, out var parentNode))
            {
                parentNode.Add(byId[node.Id]);
            }
            else
            {
                roots.Add(byId[node.Id]);
            }
        }

        foreach (var node in roots)
        {
            AssignDepth(node, 0);
        }

        return (FlatTree<SpecNodeViewModel>.Flatten(roots), nodes.Count);
    }

    private static void AssignDepth(SpecNodeViewModel node, int depth)
    {
        node.SetDepth(depth);
        foreach (var child in node.Children)
        {
            AssignDepth(child, depth + 1);
        }
    }

    private void OnExpansionChanged(SpecNodeViewModel node)
    {
        if (node.IsExpanded)
        {
            collapsedIds.Remove(node.Id);
        }
        else
        {
            collapsedIds.Add(node.Id);
        }

        tree.ExpansionChanged(node);
    }
}
