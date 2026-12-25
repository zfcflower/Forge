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

        var letters = new Dictionary<string, string>(entries.Count, StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folderLookup = folders.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var entry in entries)
        {
            var rawPath = entry.Path;
            var path = rawPath.Contains('\\') ? rawPath.Replace('\\', '/') : rawPath;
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
                folderLookup.Add(path.AsSpan(0, slash));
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
    private List<FileNodeViewModel>? children;
    private RelayCommand? toggleCommand;
    private int guideMask;
    private bool isExpanded;
    private RelayCommand? openInNewTabCommand;
    private RelayCommand? revealCommand;
    private AsyncRelayCommand? deleteCommand;
    private RelayCommand? copyCommand;
    private AsyncRelayCommand? pasteCommand;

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

    /// <summary>Bitmask of expanded ancestor folders, rendered by <see cref="Views.IndentGuideControl"/>.</summary>
    public int GuideMask => guideMask;

    /// <summary>The file or folder icon drawn before the name; an expanded folder shows the open shape.</summary>
    public Geometry Icon => IsDirectory
        ? (isExpanded ? TreeIcons.FolderOpen : TreeIcons.Folder)
        : TreeIcons.File;

    public IReadOnlyList<FileNodeViewModel> Children => (IReadOnlyList<FileNodeViewModel>?)children ?? [];

    /// <summary>Opens a file or folds a folder: the row's own click, and the menu's 打开.</summary>
    public RelayCommand ToggleCommand => toggleCommand ??= new RelayCommand(Toggle);

    public RelayCommand OpenInNewTabCommand => openInNewTabCommand ??= new RelayCommand(() => actions.OpenInNewTab(RelativePath));

    /// <summary>Shows the row in the OS file manager; does nothing when the panel has nowhere to reveal it.</summary>
    public RelayCommand RevealCommand => revealCommand ??= new RelayCommand(() => _ = actions.Reveal?.Invoke(actions.FullPath(RelativePath)));

    /// <summary>Moves the row to the OS recycle bin; disabled when the panel was built without a trash.</summary>
    public AsyncRelayCommand DeleteCommand => deleteCommand ??= new AsyncRelayCommand(DeleteAsync, () => actions.Trash is not null);

    /// <summary>Remembers this row's path for 粘贴; null when the panel has no file clipboard.</summary>
    public RelayCommand? CopyCommand => actions.Clipboard is null
        ? null
        : copyCommand ??= new RelayCommand(() => actions.Clipboard.Remember(FullPath));

    /// <summary>Pastes the remembered path into this row's folder; null when the panel has no file clipboard.</summary>
    public AsyncRelayCommand? PasteCommand => actions.Clipboard is null
        ? null
        : pasteCommand ??= new AsyncRelayCommand(PasteAsync, () => actions.Clipboard.HasRemembered());

    /// <summary>The row's absolute path, as the clipboard and the reveal/trash verbs need it.</summary>
    public string FullPath => actions.FullPath(RelativePath);

    /// <summary>Whether the panel can show this row in the OS file manager; the menu drops the item when it cannot.</summary>
    public bool CanReveal => actions.Reveal is not null;

    /// <summary>Whether the panel can move this row to the OS recycle bin.</summary>
    public bool CanDelete => actions.Trash is not null;

    /// <summary>Whether the session's own replies named this path: the artifacts tree's dot, always false in the files tree.</summary>
    public bool IsNamed => !IsDirectory && actions.IsNamed?.Invoke(RelativePath) == true;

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

    /// <summary>Recursively opens directories whose path is in <paramref name="expanded"/> without firing expansion events.</summary>
    internal static void ExpandMatching(FileNodeViewModel node, HashSet<string> expanded)
    {
        if (!node.IsDirectory || !expanded.Contains(node.RelativePath))
        {
            return;
        }

        node.Restore();
        foreach (var child in node.Children)
        {
            ExpandMatching(child, expanded);
        }
    }

    /// <summary>Collapses this node and loaded descendants in memory without firing expansion notifications.</summary>
    internal void CollapseSilently()
    {
        if (isExpanded)
        {
            Set(ref isExpanded, false);
            OnPropertyChanged(nameof(ChevronRotated));
            OnPropertyChanged(nameof(Icon));
        }

        if (children is not null)
        {
            for (var i = 0; i < children.Count; i++)
            {
                children[i].CollapseSilently();
                children[i].RefreshGuideMask();
            }
        }
    }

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

        if (children is not null)
        {
            for (var i = 0; i < children.Count; i++)
            {
                children[i].RefreshGuideMask();
            }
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
        if (!IsDirectory || children is { Count: > 0 })
        {
            return;
        }

        var entries = index.List(RelativePath);
        if (entries.Count == 0)
        {
            return;
        }

        var list = children ??= new List<FileNodeViewModel>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            list.Add(new FileNodeViewModel(entries[i], index, status, actions, Depth + 1, this, expansionChanged));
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
        OnPropertyChanged(nameof(GuideMask));
        if (children is not null)
        {
            for (var i = 0; i < children.Count; i++)
            {
                children[i].RefreshGuideMask();
            }
        }
    }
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
    /// Folds every folder the 全部 tree has open in memory without restarting git or file scans.
    /// </summary>
    public AsyncRelayCommand CollapseAllFilesCommand { get; }

    /// <summary>Whether the 全部 tree currently has a folder open, which is when the collapse-all tool is worth showing.</summary>
    public bool HasExpandedFiles => expandedPaths.Count > 0;

    private Task CollapseAllFilesAsync(CancellationToken ct)
    {
        expandedPaths.Clear();
        if (tree.Rows.Count > 0)
        {
            var roots = new List<FileNodeViewModel>();
            for (var i = 0; i < tree.Rows.Count; i++)
            {
                var row = tree.Rows[i];
                if (row.Depth == 0)
                {
                    row.CollapseSilently();
                    roots.Add(row);
                }
            }

            tree.Replace(roots);
        }

        CollapseAllFilesCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasExpandedFiles));
        OnPropertyChanged(nameof(ShowCollapseAllButton));
        return Task.CompletedTask;
    }

    /// <summary>The 全部 tab's own fold-all tool: visible only while it has a folder to fold.</summary>
    public bool ShowCollapseAllButton => IsAllTab && HasExpandedFiles;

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
                OnPropertyChanged(nameof(ShowCollapseAllButton));
                OnPropertyChanged(nameof(ShowFoldingButton));
                RaisePanelState();
            }
        }
    }

    public bool IsAllTab => selectedTab == 0;

    public bool IsChangedTab => selectedTab == 1;

    public bool ShowSharedChanges => IsChangedTab && changeReview is not null;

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

    /// <summary>The "已改动" tab's badge.</summary>
    public int ChangedCount => changeReview?.Files.Count ?? 0;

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
        changedTree.ReplaceAndPrune(changeReview!.Files, CanPick);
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
            index = null;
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

            if (changeReview is not null)
            {
                if (refreshChangeReview)
                {
                    await changeReview.LoadAsync(ct).ConfigureAwait(true);
                }
                else if (fromWatcher)
                {
                    await changeReview.RefreshFromFileSystemChangeAsync(built.Status, ct).ConfigureAwait(true);
                }
            }

            error = default;
            RaiseCounts();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or GitException or UnauthorizedAccessException)
        {
            // A refresh a newer one superseded owns nothing: its failure must not overwrite what that one left behind (the
            // success path and the finally guard on the same generation).
            if (generation != Volatile.Read(ref refreshGeneration))
            {
                return;
            }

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
        // Both reads are awaited to their end: an index that fails first must not leave the status read's own failure
        // unobserved.
        await Task.WhenAll(indexTask, statusTask).ConfigureAwait(false);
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
            FileNodeViewModel.ExpandMatching(node, expanded);
            roots.Add(node);
        }

        return (built, FlatTree<FileNodeViewModel>.Flatten(roots), read);
    }

    /// <summary>
    /// What the tree marks: the working tree's own status (<c>null</c> for a directory that is no working tree, which lists
    /// its files unmarked). A repository git refuses to describe throws, and the refresh reports that read as failed.
    /// </summary>
    private async Task<(FileStatusMap Map, WorkingTreeStatus? Read)> ReadFileStatusAsync(string workingDirectory, CancellationToken ct)
    {
        var read = await WorkingTreeStatus.ReadAsync(git, workingDirectory, ct).ConfigureAwait(false);
        return (read is null ? FileStatusMap.None : FileStatusMap.From(read.Entries, read.Prefix), read);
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

    public void OpenChanged(FileDiffViewModel change) => openChanges(change.Path);

    /// <summary>Opens one changed file itself in an editor tab of its own: what a double click on its row asks for.</summary>
    public void OpenChangedInNewTab(ChangedTreeNodeViewModel row)
    {
        if (row.File is { } file)
        {
            openFileInNewTab(file.Path);
        }
    }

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
