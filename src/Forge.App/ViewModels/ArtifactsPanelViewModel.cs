using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Services;

namespace Forge.App.ViewModels;

/// <summary>
/// The artifacts panel: what the agent produced for the user, as a tree of the workspace's <c>.forge/context</c> folders. Two
/// scopes (this session's worktree, or every worktree of the project) and an eye that hides the files no reply ever pointed at.
/// </summary>
/// <remarks>
/// The tree is the same <see cref="FileNodeViewModel"/> list the files panel shows: one row anatomy, one context menu, one
/// tap-to-activate rule. Only the index differs - the artifacts live under a git-ignored folder, so the panel enumerates the
/// paths itself and hands them to <see cref="FileIndex.FromPaths"/> instead of letting git list them.
/// <para>Everything here is git-ignored by the folder's own seeded <c>.gitignore</c>, so the panel never asks git what changed.
/// The named set is the paths the session's own assistant messages carry, which is the closest thing to a publish channel this
/// product has: the reply names the path, the tree dots it.</para>
/// </remarks>
internal sealed class ArtifactsPanelViewModel : ObservableObject, IDisposable
{
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<string>>>? replies;
    private readonly Action<string> openFile;
    private readonly Action<string> openInNewTab;
    private readonly Func<string, Task> reveal;
    private readonly Func<string, CancellationToken, Task>? trash;
    private readonly FileClipboard clipboard;
    private readonly FlatTree<FileNodeViewModel> tree = new();
    private readonly HashSet<string> expandedPaths = new(StringComparer.OrdinalIgnoreCase);
    private PanelContext context = PanelContext.Empty;
    private bool allSessions;
    private bool hideUnnamed;
    private int thisSessionCount;
    private int allSessionsCount;

    /// <summary>Serialises refreshes: a scope click, an eye click and an attach can overlap, and the tree is one collection.</summary>
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>One watcher per worktree's context folder: the panel has no refresh button, so a change must arrive by itself.</summary>
    private readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock timerGate = new();
    private bool disposed;

    /// <summary>Coalesces a burst of writes (a build of several files) into one rebuild.</summary>
    private System.Threading.Timer? settle;

    /// <summary>The UI context the watchers post through; null in a headless test, which then refreshes inline.</summary>
    private readonly SynchronizationContext? ui = SynchronizationContext.Current;

    /// <summary>The thread the tree was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    public ArtifactsPanelViewModel(
        Func<string, CancellationToken, Task<IReadOnlyList<string>>>? replies,
        Action<string> openFile,
        Func<string, Task> reveal,
        Func<string, CancellationToken, Task>? trash,
        FileClipboard clipboard,
        Action<string> openInNewTab)
    {
        this.replies = replies;
        this.openFile = openFile;
        this.openInNewTab = openInNewTab;
        this.reveal = reveal;
        this.trash = trash;
        this.clipboard = clipboard;
        ToggleEyeCommand = new RelayCommand(() => HideUnnamed = !HideUnnamed);
        ThisSessionCommand = new RelayCommand(() => AllSessions = false);
        AllSessionsCommand = new RelayCommand(() => AllSessions = true);
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The visible rows, in display order: the flat list the shared file tree virtualizes.</summary>
    public RangeObservableCollection<FileNodeViewModel> Rows => tree.Rows;

    /// <summary>The two segments of the scope row, styled like the files panel's 全部 / 已改动.</summary>
    public RelayCommand ThisSessionCommand { get; }

    public RelayCommand AllSessionsCommand { get; }

    public RelayCommand ToggleEyeCommand { get; }

    /// <summary>Every worktree of the project rather than this session's own.</summary>
    public bool AllSessions
    {
        get => allSessions;
        set
        {
            if (allSessions == value)
            {
                return;
            }

            allSessions = value;
            OnPropertyChanged(nameof(AllSessions));
            OnPropertyChanged(nameof(IsAllSessions));
            OnPropertyChanged(nameof(IsThisSession));
            _ = RefreshAsync(CancellationToken.None);
        }
    }

    /// <summary>The eye: hide the files no reply ever named, leaving what the agent actually pointed at.</summary>
    public bool HideUnnamed
    {
        get => hideUnnamed;
        set
        {
            if (hideUnnamed == value)
            {
                return;
            }

            hideUnnamed = value;
            OnPropertyChanged(nameof(HideUnnamed));
            OnPropertyChanged(nameof(EyeTip));
            OnPropertyChanged(nameof(EyeName));
            _ = RefreshAsync(CancellationToken.None);
        }
    }

    public bool IsAllSessions => AllSessions;

    public bool IsThisSession => !AllSessions;

    public string ThisSessionName => InspectorStrings.ArtifactsScopeThis;

    public string AllSessionsName => InspectorStrings.ArtifactsScopeAll;

    /// <summary>The icon's name is the contract: <c>Eye Tracking On</c> while the unnamed files are hidden, <c>Eye Tracking Off</c>
    /// while they show — the same two strings in either language.</summary>
    public string EyeName => HideUnnamed ? InspectorStrings.ArtifactsEyeOn : InspectorStrings.ArtifactsEyeOff;

    public string EyeTip => HideUnnamed ? InspectorStrings.ArtifactsEyeShow : InspectorStrings.ArtifactsEyeHide;

    /// <summary>The 本次会话 badge: the files this worktree's context folder holds, with the eye applied like the tree.</summary>
    public int ThisSessionCount => thisSessionCount;

    /// <summary>The 所有会话 badge: every listed worktree's files, with the eye applied.</summary>
    public int AllSessionsCount => allSessionsCount;

    /// <summary>True while the tree has nothing to show; the row then carries one line saying why instead of a count.</summary>
    public bool IsEmpty => Rows.Count == 0;

    public string EmptyText => InspectorStrings.ArtifactsEmpty;

    public void Attach(PanelContext panelContext)
    {
        var changed = !string.Equals(context.SessionId, panelContext.SessionId, StringComparison.Ordinal)
                      || !string.Equals(context.WorkingDirectory, panelContext.WorkingDirectory, StringComparison.OrdinalIgnoreCase);
        context = panelContext;
        if (changed)
        {
            _ = RefreshAsync(CancellationToken.None);
        }
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            await RefreshCoreAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RefreshCoreAsync(CancellationToken ct)
    {
        var snapshotContext = context;
        if (!snapshotContext.HasSession || snapshotContext.WorkingDirectory.Length == 0)
        {
            Replace([], 0, 0);
            StopWatching();
            return;
        }

        var showNamed = allSessions;
        var hideUnnamedSnapshot = hideUnnamed;
        var expanded = new HashSet<string>(expandedPaths, StringComparer.OrdinalIgnoreCase);

        var named = await NamedAsync(ct).ConfigureAwait(true);
        var (rows, mine, total, worktrees) = await Task.Run(
            () => BuildArtifactsSnapshot(snapshotContext.WorkingDirectory, named, showNamed, hideUnnamedSnapshot, expanded),
            ct).ConfigureAwait(true);

        if (!string.Equals(context.SessionId, snapshotContext.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        Replace(rows, mine, total);
        Watch(worktrees);
    }

    private (List<FileNodeViewModel> Rows, int Mine, int Total, IReadOnlyList<string> Worktrees) BuildArtifactsSnapshot(
        string workingDirectory,
        IReadOnlyList<string> named,
        bool showNamed,
        bool hideUnnamedSnapshot,
        HashSet<string> expanded)
    {
        // Both scopes are counted over every worktree of the project, so the two badges always mean "how many rows that scope
        // has": this session's view is what its own replies pointed at, the all-sessions view is the whole tree (narrowed by
        // the eye). Only the all-sessions view carries a worktree row per session, so two `reports/` never merge.
        var worktrees = SiblingWorktrees(workingDirectory);
        var mineRoot = Path.GetFullPath(workingDirectory);
        var several = worktrees.Count > 1;
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var indexed = new List<string>();
        var namedPaths = showNamed ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        var mine = 0;
        var total = 0;
        foreach (var worktree in worktrees)
        {
            var folder = WorkspaceLayout.ContextPath(worktree);
            if (!Directory.Exists(folder))
            {
                continue;
            }

            var isMine = string.Equals(Path.GetFullPath(worktree), mineRoot, StringComparison.OrdinalIgnoreCase);
            var inScope = showNamed || isMine;
            var prefix = showNamed && several ? Path.GetFileName(worktree) : string.Empty;
            if (inScope)
            {
                roots[prefix] = folder;
            }

            foreach (var path in EnumerateFiles(folder))
            {
                var relative = Relative(folder, path);
                var pointedAt = WorkspaceArtifacts.IsNamed(named, relative);
                if (isMine && pointedAt)
                {
                    mine++;
                }

                if (hideUnnamedSnapshot && !pointedAt)
                {
                    continue;
                }

                total++;
                // This session's own view is the hand-over: the files its own replies named, nothing else.
                if (!inScope || (!showNamed && !pointedAt))
                {
                    continue;
                }

                var indexPath = prefix.Length == 0 ? relative : prefix + "/" + relative;
                indexed.Add(indexPath);
                if (pointedAt && namedPaths is not null)
                {
                    namedPaths.Add(indexPath);
                }
            }
        }

        // The named dot is the one thing the "all sessions" scope adds to a row: there it says "a reply of this session
        // pointed at this file", which is what tells this session's artifacts from every other worktree's.
        var actions = new FileRowActions(
            path => openFile(Absolute(roots, path)),
            path => openInNewTab(Absolute(roots, path)),
            path => Absolute(roots, path),
            path => reveal(path),
            trash,
            new FileClipboardActions(clipboard.Remember, clipboard.PasteIntoAsync, () => clipboard.HasFile),
            namedPaths is not null ? path => namedPaths.Contains(path) : null);

        var index = FileIndex.FromPaths(indexed);
        var built = new List<FileNodeViewModel>();
        foreach (var entry in index.List(string.Empty))
        {
            var node = new FileNodeViewModel(entry, index, FileStatusMap.None, actions, 0, null, OnExpansionChanged);
            FileNodeViewModel.ExpandMatching(node, expanded);
            built.Add(node);
        }

        return (FlatTree<FileNodeViewModel>.Flatten(built), mine, total, worktrees);
    }

    /// <summary>The row's real path: its worktree's context folder plus what follows the worktree's segment.</summary>
    private static string Absolute(Dictionary<string, string> roots, string indexPath) =>
        Path.Combine(RootOf(roots, indexPath), RelativeIn(roots, indexPath).Replace('/', Path.DirectorySeparatorChar));

    private static string RootOf(Dictionary<string, string> roots, string indexPath)
    {
        var separator = indexPath.IndexOf('/');
        if (separator > 0 && roots.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(indexPath.AsSpan(0, separator), out var root))
        {
            return root;
        }

        return roots[string.Empty];
    }

    private static string RelativeIn(Dictionary<string, string> roots, string indexPath)
    {
        var separator = indexPath.IndexOf('/');
        if (separator > 0 && roots.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(indexPath.AsSpan(0, separator)))
        {
            return indexPath[(separator + 1)..];
        }

        return indexPath;
    }

    /// <summary>Watches every listed worktree's context folder, reusing active watchers whose directory stayed in scope.</summary>
    private void Watch(IReadOnlyList<string> worktrees)
    {
        var active = new HashSet<string>(worktrees.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var worktree in worktrees)
        {
            var folder = WorkspaceLayout.ContextPath(worktree);
            if (!Directory.Exists(folder))
            {
                continue;
            }

            active.Add(folder);
            if (watchers.ContainsKey(folder))
            {
                continue;
            }

            try
            {
                var watcher = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 32 * 1024,
                };
                watcher.Created += OnChanged;
                watcher.Changed += OnChanged;
                watcher.Deleted += OnChanged;
                watcher.Renamed += OnChanged;
                watcher.EnableRaisingEvents = true;
                watchers[folder] = watcher;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A folder the OS refuses to watch costs instant updates, not the tree: the next attach rebuilds it.
            }
        }

        List<string>? stale = null;
        foreach (var existing in watchers.Keys)
        {
            if (!active.Contains(existing))
            {
                (stale ??= []).Add(existing);
            }
        }

        if (stale is not null)
        {
            foreach (var folder in stale)
            {
                watchers[folder].Dispose();
                watchers.Remove(folder);
            }
        }
    }

    private void StopWatching()
    {
        foreach (var watcher in watchers.Values)
        {
            watcher.Dispose();
        }

        watchers.Clear();
    }

    private void OnChanged(object sender, FileSystemEventArgs e) => Schedule();

    /// <summary>One rebuild per quiet moment: a burst of writes must not rebuild the tree per file.</summary>
    private void Schedule()
    {
        lock (timerGate)
        {
            if (disposed)
            {
                return;
            }

            settle ??= new System.Threading.Timer(static state => ((ArtifactsPanelViewModel)state!).RebuildFromWatcher(), this, Timeout.Infinite, Timeout.Infinite);
            settle.Change(250, Timeout.Infinite);
        }
    }

    private void RebuildFromWatcher()
    {
        if (ui is { } context)
        {
            context.Post(_ => _ = RefreshAsync(CancellationToken.None), null);
            return;
        }

        _ = RefreshAsync(CancellationToken.None);
    }

    private void Replace(List<FileNodeViewModel> rows, int mine, int total)
    {
        tree.Replace(rows);
        thisSessionCount = mine;
        allSessionsCount = total;
        OnPropertyChanged(nameof(ThisSessionCount));
        OnPropertyChanged(nameof(AllSessionsCount));
        OnPropertyChanged(nameof(IsEmpty));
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
    }

    /// <summary>The session's assistant reply texts, off the dispatcher; nothing to match when the session has no replies.</summary>
    private async Task<IReadOnlyList<string>> NamedAsync(CancellationToken ct) =>
        replies is null || !context.HasSession
            ? []
            : await replies(context.SessionId, ct).ConfigureAwait(true);

    /// <summary>Worktree-relative, <c>/</c>-separated: the form the agent writes in a reply, and the key the eye matches.</summary>
    private static string Relative(string worktree, string path) =>
        Path.GetRelativePath(worktree, path).Replace('\\', '/');

    private static IEnumerable<string> EnumerateFiles(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The project's other worktrees, from FORGE's own layout (<c>&lt;repo&gt;.worktrees/&lt;slug&gt;</c>): every session of the
    /// project lives under that one directory, so the folder answers "all sessions" without a store query and without listing
    /// another project's work.
    /// </summary>
    private static IReadOnlyList<string> SiblingWorktrees(string workingDirectory)
    {
        var full = Path.GetFullPath(workingDirectory);
        var parent = Path.GetDirectoryName(full);
        var group = parent is null ? null : Path.GetFileName(parent);
        if (group is null || !group.EndsWith(".worktrees", StringComparison.OrdinalIgnoreCase))
        {
            return [full];
        }

        var roots = new List<string> { full };
        try
        {
            foreach (var sibling in Directory.EnumerateDirectories(parent!))
            {
                if (!string.Equals(Path.GetFullPath(sibling), full, StringComparison.OrdinalIgnoreCase))
                {
                    roots.Add(Path.GetFullPath(sibling));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A sibling directory that cannot be listed simply contributes no roots.
        }

        return roots;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(ThisSessionName));
        OnPropertyChanged(nameof(AllSessionsName));
        OnPropertyChanged(nameof(EyeTip));
        OnPropertyChanged(nameof(EmptyText));
    }

    public void Dispose()
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        lock (timerGate)
        {
            disposed = true;
            settle?.Dispose();
            settle = null;
        }

        StopWatching();
        gate.Dispose();
    }
}
