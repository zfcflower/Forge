using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Logging;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

internal enum ChangedScopeMode
{
    Uncommitted,
    AllChanges,
    LatestTurn,
    Commit,
}

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private ForgeWorkspaceFileIndex? _workspaceFileIndex;
    private readonly HashSet<string> _expandedFileTreePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _gitChangedFileMap = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<string> _gitChangedFolderSet = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private bool _filesLoading;
    private string? _filesError;
    private string? _gitSnapshotError;

    private readonly List<ChangedFileEntry> _uncommittedChangedFiles = [];
    private readonly HashSet<string> _pickedChangedPaths = new(StringComparer.Ordinal);
    private readonly HashSet<string> _viewedMarkKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _keptMarkKeys = new(StringComparer.Ordinal);
    private long _viewedMarksLoadGeneration;
    private bool _reviewMarksReady = true;
    private string _reviewMarksLoadedSessionId = string.Empty;
    private string _reviewMarksLoadedWorkspace = string.Empty;
    private string? _changedPickAnchorKey;

    private ChangedScopeMode _changedScopeMode = ChangedScopeMode.Uncommitted;
    private bool _changedScopeChosen;
    private bool _changedScopeMenuOpen;
    private bool _compareBranchMenuOpen;
    private bool _changedScopeLoading;
    private long _changedScopeLoadGeneration;
    private readonly List<ForgeGitBranchInfo> _gitBranches = [];
    private readonly List<ForgeGitCommitOption> _gitCommits = [];
    private readonly List<ForgeGitTurnOption> _gitTurns = [];
    private readonly List<string> _visibleBranchRemotes = [];
    private readonly TextEditor _branchSearchEditor = new() { Multiline = false };
    private readonly List<string> _gitTurnTitles = [];
    private readonly List<string> _gitTurnSubtitles = [];
    private readonly List<string> _gitCommitSubtitles = [];
    private string _scopeLatestTurnLabel = string.Empty;
    private string _branchSearchText = string.Empty;
    private string _branchSearchQuery = string.Empty;
    private bool _branchFlyoutFilterDirty = true;
    private bool _branchFlyoutHasRemote;
    private bool _branchFlyoutHasLocal;
    private readonly Dictionary<string, string> _branchShortNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _branchRemoteNames = new(StringComparer.Ordinal);
    private long _scopePickerLoadGeneration;
    private string? _selectedCommitSha;
    private string? _selectedCommitParent;
    private string _selectedCommitSubject = string.Empty;
    private int? _selectedTurn;
    private string _selectedTurnTitle = string.Empty;
    private string? _scopeFromRef;
    private string? _scopeToRef;
    private bool _scopeIncludeUntracked = true;
    private bool _scopeIsWorkingTree = true;
    private string? _uncommittedFromRef;
    private string _compareBranchRef = string.Empty;
    private string _compareBranchDisplay = string.Empty;
    private string _changedScopeLabelCache = Loc.Instance["changes.uncommitted"];
    private string _compareBranchLabelCache = Loc.Instance["changes.compareBranch.placeholder"];

    private GitOperationKind _gitOperation = GitOperationKind.None;
    private readonly List<string> _gitConflictedPaths = [];
    private string _gitOperationTitle = string.Empty;

    private FileSystemWatcher? _workspaceWatcher;
    private ForgeWorkspaceWatchEvents? _workspaceWatchEvents;
    private readonly Dictionary<string, FileSystemWatcher> _artifactWatchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _artifactWatchersLock = new();
    private System.Threading.Timer? _workspaceWatchTimer;
    private readonly object _workspaceWatchLock = new();
    private int _workspaceWatchDelay = 700;
    private int _watcherWorkspacePending;
    private int _watcherWorkspaceListingPending;
    private int _watcherArtifactsPending;

    private static string FormatChangeCount(char sign, int value)
    {
        Span<char> buffer = stackalloc char[16];
        buffer[0] = sign;
        value.TryFormat(buffer[1..], out var written, default, System.Globalization.CultureInfo.InvariantCulture);
        return new string(buffer[..(written + 1)]);
    }

    private static string NormalizeRelativePath(string path) => path.Replace('\\', '/').Trim('/');

    private static string ViewedMarkKey(string path, string fingerprint) =>
        NormalizeRelativePath(path) + "\u0001" + fingerprint;

    private bool IsChangedFileViewed(ChangedFileEntry entry) =>
        entry.Fingerprint.Length > 0
            ? _viewedMarkKeys.Contains(ViewedMarkKey(entry.Path, entry.Fingerprint))
            : _viewedChangedPaths.Contains(entry.Path);

    private bool IsChangedPathViewed(string relativePath)
    {
        for (var i = 0; i < _activeChangedFiles.Count; i++)
        {
            if (string.Equals(_activeChangedFiles[i].Path, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                return IsChangedFileViewed(_activeChangedFiles[i]);
            }
        }

        for (var i = 0; i < _uncommittedChangedFiles.Count; i++)
        {
            if (string.Equals(_uncommittedChangedFiles[i].Path, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                return IsChangedFileViewed(_uncommittedChangedFiles[i]);
            }
        }

        return _viewedChangedPaths.Contains(relativePath);
    }

    private void MarkChangedFileViewedLocally(string relativePath, string fingerprint)
    {
        if (fingerprint.Length > 0)
        {
            _viewedMarkKeys.Add(ViewedMarkKey(relativePath, fingerprint));
        }

        _viewedChangedPaths.Add(relativePath);
        _changedTreeDirty = true;
    }

    private void UnmarkChangedFileViewedLocally(string relativePath, string fingerprint)
    {
        if (fingerprint.Length > 0)
        {
            _viewedMarkKeys.Remove(ViewedMarkKey(relativePath, fingerprint));
        }

        _viewedChangedPaths.Remove(relativePath);
        _changedTreeDirty = true;
    }

    private void LoadLiveReviewMarks()
    {
        if (_backend is null || _activeLiveSession is not { } session)
        {
            _viewedMarksLoadGeneration++;
            _reviewMarksReady = true;
            _reviewMarksLoadedSessionId = string.Empty;
            _reviewMarksLoadedWorkspace = string.Empty;
            _viewedMarkKeys.Clear();
            _keptMarkKeys.Clear();
            _viewedChangedPaths.Clear();
            RefreshOpenChangesDocMarks();
            _changedTreeDirty = true;
            return;
        }

        var gen = Interlocked.Increment(ref _viewedMarksLoadGeneration);
        var sessionId = session.Id;
        var workspace = session.WorkspacePath;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(_reviewMarksLoadedSessionId, sessionId, StringComparison.Ordinal)
            || !string.Equals(_reviewMarksLoadedWorkspace, workspace, pathComparison))
        {
            _viewedMarkKeys.Clear();
            _keptMarkKeys.Clear();
            _viewedChangedPaths.Clear();
            RefreshOpenChangesDocMarks();
            _changedTreeDirty = true;
        }

        _reviewMarksReady = false;
        _ = Task.Run(async () =>
        {
            try
            {
                var marks = await _backend.LoadReviewMarksAsync(workspace, sessionId).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (gen != Interlocked.Read(ref _viewedMarksLoadGeneration)
                        || !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _viewedMarkKeys.Clear();
                    _keptMarkKeys.Clear();
                    for (var i = 0; i < marks.Count; i++)
                    {
                        var mark = marks[i];
                        if (mark.Kind == ReviewMarkKind.Viewed)
                        {
                            _viewedMarkKeys.Add(ViewedMarkKey(mark.FilePath, mark.ItemHash));
                        }
                        else if (mark.Kind == ReviewMarkKind.Kept)
                        {
                            _keptMarkKeys.Add(ViewedMarkKey(mark.FilePath, mark.ItemHash));
                        }
                    }

                    _viewedChangedPaths.Clear();
                    _reviewMarksLoadedSessionId = sessionId;
                    _reviewMarksLoadedWorkspace = workspace;
                    _reviewMarksReady = true;
                    RefreshOpenChangesDocMarks();
                    _changedTreeDirty = true;
                });
            }
            catch (Exception ex)
            {
                Forge.Logging.ForgeLog.Warn("review", $"could not load review marks: {ex.Message}");
                EnqueueUiUpdate(() =>
                {
                    if (gen == Interlocked.Read(ref _viewedMarksLoadGeneration)
                        && string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        _reviewMarksReady = true;
                    }
                });
            }
        });
    }

    private void ToggleChangedFileViewed(string relativePath)
    {
        ChangedFileEntry? entry = null;
        for (var i = 0; i < _activeChangedFiles.Count; i++)
        {
            if (string.Equals(_activeChangedFiles[i].Path, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                entry = _activeChangedFiles[i];
                break;
            }
        }

        if (entry is null)
        {
            return;
        }

        if (IsChangedFileViewed(entry))
        {
            UnmarkChangedFileViewedLocally(entry.Path, entry.Fingerprint);
            RefreshOpenChangesDocMarks();
            if (_backend is not null && _activeLiveSession is { } session && entry.Fingerprint.Length > 0)
            {
                var workspace = session.WorkspacePath;
                var sessionId = session.Id;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _backend.SetReviewedMarkAsync(workspace, sessionId, entry.Path, entry.Fingerprint, viewed: false).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Forge.Logging.ForgeLog.Warn("review", $"could not clear the viewed mark: {ex.Message}");
                        EnqueueUiUpdate(LoadLiveReviewMarks);
                    }
                });
            }

            return;
        }

        if (_backend is null || _activeLiveSession is not { } liveSession)
        {
            MarkChangedFileViewedLocally(entry.Path, entry.Fingerprint);
            RefreshOpenChangesDocMarks();
            return;
        }

        var owningEntry = entry;
        var liveWorkspace = liveSession.WorkspacePath;
        var liveSessionId = liveSession.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                var blocking = await _backend.LoadOpenReviewBlockingAsync(liveWorkspace, liveSessionId).ConfigureAwait(false);
                var open = 0;
                for (var i = 0; i < blocking.Count; i++)
                {
                    if (string.Equals(blocking[i].FilePath, owningEntry.Path, StringComparison.Ordinal))
                    {
                        open = blocking[i].Count;
                        break;
                    }
                }

                if (open > 0)
                {
                    EnqueueUiUpdate(() =>
                    {
                        if (_activeLiveSession?.Id == liveSessionId)
                        {
                            _statusMessage = "这个文件还有 " + open.ToString(CultureInfo.InvariantCulture) + " 条未解决的意见：先解决或驳回它们，再标为完成。";
                        }
                    });
                    return;
                }

                await _backend.SetReviewedMarkAsync(liveWorkspace, liveSessionId, owningEntry.Path, owningEntry.Fingerprint, viewed: true).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (_activeLiveSession?.Id == liveSessionId)
                    {
                        MarkChangedFileViewedLocally(owningEntry.Path, owningEntry.Fingerprint);
                        RefreshOpenChangesDocMarks();
                    }
                });
            }
            catch (Exception ex)
            {
                Forge.Logging.ForgeLog.Warn("review", $"could not mark the file viewed: {ex.Message}");
                EnqueueUiUpdate(() => _statusMessage = ex.Message);
            }
        });
    }

    private void RebuildGitStatusMaps()
    {
        _gitChangedFileMap.Clear();
        _gitChangedFolderSet.Clear();
        for (var i = 0; i < _uncommittedChangedFiles.Count; i++)
        {
            var entry = _uncommittedChangedFiles[i];
            var path = NormalizeRelativePath(entry.Path);
            if (path.Length == 0)
            {
                continue;
            }

            _gitChangedFileMap[path] = entry.Code;
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            {
                _gitChangedFolderSet.Add(path[..slash]);
            }
        }
    }

    private void ApplyFileTreeGitStatus()
    {
        ApplyFileTreeGitStatusRecursive(_fileTreeRoots);
    }

    private void ApplyFileTreeGitStatusRecursive(List<ForgeFileTreeItem> nodes)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var rel = NormalizeRelativePath(node.RelativePath);
            if (node.IsDirectory)
            {
                node.StatusCode = string.Empty;
                node.HoldsChanges = _gitChangedFolderSet.Contains(rel);
                if (node.Children.Count > 0)
                {
                    ApplyFileTreeGitStatusRecursive(node.Children);
                }
            }
            else
            {
                node.HoldsChanges = false;
                node.StatusCode = _gitChangedFileMap.TryGetValue(rel, out var code) ? code : string.Empty;
            }
        }
    }

    private bool HasExpandedFileTreeFolder() => _expandedFileTreePaths.Count > 0;

    [Command]
    private void CollapseAllFileTree()
    {
        if (_expandedFileTreePaths.Count == 0)
        {
            return;
        }

        _expandedFileTreePaths.Clear();
        RebuildMaterializedFileTree();
    }

    private CodeTabState? ActiveCodeFileTab() =>
        _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count ? _tabs[_activeTabIndex].CodeState : null;

    private ForgeFileTreeItem CreateFileTreeNode(ForgeDirectoryEntry entry, int depth)
    {
        var expanded = entry.IsDirectory && _expandedFileTreePaths.Contains(NormalizeRelativePath(entry.RelativePath));
        var node = new ForgeFileTreeItem
        {
            FullPath = entry.FullPath,
            RelativePath = entry.RelativePath,
            Name = entry.Name,
            IsDirectory = entry.IsDirectory,
            Depth = depth,
            IsExpanded = expanded,
            IsLoaded = expanded,
        };

        if (expanded && _workspaceFileIndex is { } index)
        {
            var children = index.List(entry.RelativePath);
            for (var i = 0; i < children.Count; i++)
            {
                node.Children.Add(CreateFileTreeNode(children[i], depth + 1));
            }
        }

        return node;
    }

    private void RebuildMaterializedFileTree()
    {
        _fileTreeRoots.Clear();
        if (_workspaceFileIndex is not { } index)
        {
            _totalWorkspaceFileCount = 0;
            _fileTreeDirty = true;
            return;
        }

        var roots = index.List(string.Empty);
        for (var i = 0; i < roots.Count; i++)
        {
            _fileTreeRoots.Add(CreateFileTreeNode(roots[i], 0));
        }

        _totalWorkspaceFileCount = index.FileCount;
        ApplyFileTreeGitStatus();
        _fileTreeDirty = true;
    }

    private void ApplyWorkspaceFileIndex(string rootDirectory, IReadOnlyList<string> paths)
    {
        _workspaceFileIndex = ForgeWorkspaceFileIndex.FromPaths(rootDirectory, paths);
        var valid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < paths.Count; i++)
        {
            var normalized = NormalizeRelativePath(paths[i]);
            var slash = normalized.LastIndexOf('/');
            while (slash > 0)
            {
                valid.Add(normalized[..slash]);
                slash = normalized.LastIndexOf('/', slash - 1);
            }
        }

        _expandedFileTreePaths.RemoveWhere(path => !valid.Contains(path));
        RebuildMaterializedFileTree();
        _filesLoading = false;
        _filesError = null;
    }

    private void EnsureFileTreeChildrenMaterialized(ForgeFileTreeItem node)
    {
        if (!node.IsDirectory || node.IsLoaded || _workspaceFileIndex is not { } index)
        {
            return;
        }

        var children = index.List(node.RelativePath);
        node.Children.Clear();
        for (var i = 0; i < children.Count; i++)
        {
            node.Children.Add(CreateFileTreeNode(children[i], node.Depth + 1));
        }

        node.IsLoaded = true;
    }

    private void LoadLiveWorkspaceFileTreeRoot(string rootDirectory, bool loadArtifacts = true)
    {
        var gen = Interlocked.Increment(ref _fileTreeLoadGeneration);
        if (_backend is not { } backend || string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
        {
            DisposeWorkspaceWatcher();
            _fileTreeRoots.Clear();
            _workspaceFileIndex = null;
            _totalWorkspaceFileCount = 0;
            _expandedFileTreePaths.Clear();
            _fileTreeDirty = true;
            _filesLoading = false;
            _filesError = null;
            return;
        }

        StartWorkspaceWatcher(rootDirectory);
        _filesLoading = true;
        _filesError = null;
        if (_fileTreeRoots.Count == 0)
        {
            _totalWorkspaceFileCount = 0;
        }

        BeginBackgroundLoad();
        _ = Task.Run(async () =>
        {
            var scheduled = false;
            try
            {
                var result = await backend.LoadWorkspaceFilePathsAsync(rootDirectory).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    EndBackgroundLoad();
                    if (gen != Interlocked.Read(ref _fileTreeLoadGeneration))
                    {
                        return;
                    }

                    if (result.Error is { Length: > 0 } error)
                    {
                        _filesLoading = false;
                        if (_fileTreeRoots.Count == 0)
                        {
                            _filesError = error;
                        }
                        else
                        {
                            _statusMessage = "刷新文件树失败：" + error;
                        }

                        _fileTreeDirty = true;
                        return;
                    }

                    ApplyWorkspaceFileIndex(rootDirectory, result.Paths);
                });
                scheduled = true;
            }
            catch (Exception ex)
            {
                ForgeLog.Warn("files", "workspace file tree load failed: " + ex.Message, ex);
                EnqueueUiUpdate(() =>
                {
                    EndBackgroundLoad();
                    _filesLoading = false;
                    _statusMessage = "刷新文件树失败：" + ex.Message;
                });
                scheduled = true;
            }
            finally
            {
                if (!scheduled)
                {
                    EndBackgroundLoad();
                }
            }
        });

        if (loadArtifacts)
        {
            LoadLiveArtifactsTree(rootDirectory);
        }
    }

    [Command]
    private void RetryLoadFiles()
    {
        var root = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory;
        if (!string.IsNullOrEmpty(root))
        {
            _filesError = null;
            _gitSnapshotError = null;
            LoadLiveWorkspaceFileTreeRoot(root, loadArtifacts: false);
            RefreshLiveGitSnapshot();
            if (_changedScopeMode == ChangedScopeMode.AllChanges)
            {
                StartLoadCommittedScope();
            }
            else if (_changedScopeMode == ChangedScopeMode.LatestTurn && _selectedTurn is { } turn)
            {
                StartLoadTurnScope(turn);
            }
            else if (_changedScopeMode == ChangedScopeMode.Commit && _selectedCommitSha is { Length: > 0 })
            {
                StartLoadCommitScope(new ForgeGitCommitOption(_selectedCommitSha, _selectedCommitSha[..Math.Min(7, _selectedCommitSha.Length)], _selectedCommitSubject, DateTimeOffset.Now, _selectedCommitParent));
            }
        }
    }

    // ─── Workspace file-system watcher (debounced, mirrors Forge.App's FileSystemWatcher on the worktree) ───

    private void StartWorkspaceWatcher(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
        {
            return;
        }

        if (string.Equals(_watchedWorkspacePath, rootDirectory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return;
        }

        DisposeWorkspaceWatcher();
        _watchedWorkspacePath = rootDirectory;
        _workspaceWatchEvents = new ForgeWorkspaceWatchEvents(rootDirectory);
        try
        {
            var watcher = new FileSystemWatcher(rootDirectory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            watcher.Created += OnWorkspaceFileSystemChanged;
            watcher.Changed += OnWorkspaceFileSystemChanged;
            watcher.Deleted += OnWorkspaceFileSystemChanged;
            watcher.Renamed += OnWorkspaceFileSystemChanged;
            watcher.EnableRaisingEvents = true;
            _workspaceWatcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Forge.Logging.ForgeLog.Warn("files", $"workspace watcher could not start for '{rootDirectory}': {ex.Message}", ex);
            _statusMessage = "文件监视不可用：" + ex.Message;
        }
    }

    private string? _watchedWorkspacePath;

    private void DisposeWorkspaceWatcher()
    {
        var watcher = _workspaceWatcher;
        _workspaceWatcher = null;
        _watchedWorkspacePath = null;
        _workspaceWatchEvents = null;
        if (watcher is not null)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Created -= OnWorkspaceFileSystemChanged;
                watcher.Changed -= OnWorkspaceFileSystemChanged;
                watcher.Deleted -= OnWorkspaceFileSystemChanged;
                watcher.Renamed -= OnWorkspaceFileSystemChanged;
                watcher.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                Forge.Logging.ForgeLog.Warn("files", $"workspace watcher dispose failed: {ex.Message}", ex);
            }
        }

        lock (_workspaceWatchLock)
        {
            _workspaceWatchTimer?.Dispose();
            _workspaceWatchTimer = null;
        }
    }

    private void SyncArtifactWatchers(IReadOnlyList<string> worktrees)
    {
        var active = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        lock (_artifactWatchersLock)
        {
            for (var i = 0; i < worktrees.Count; i++)
            {
                var contextDir = WorkspaceLayout.ContextPath(worktrees[i]);
                if (!Directory.Exists(contextDir))
                {
                    continue;
                }

                active.Add(contextDir);
                if (_artifactWatchers.ContainsKey(contextDir))
                {
                    continue;
                }

                try
                {
                    var watcher = new FileSystemWatcher(contextDir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        InternalBufferSize = 32 * 1024,
                    };
                    watcher.Created += OnArtifactFileSystemChanged;
                    watcher.Changed += OnArtifactFileSystemChanged;
                    watcher.Deleted += OnArtifactFileSystemChanged;
                    watcher.Renamed += OnArtifactFileSystemChanged;
                    watcher.EnableRaisingEvents = true;
                    _artifactWatchers[contextDir] = watcher;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // A folder the OS refuses to watch costs instant updates, not the tree.
                    Forge.Logging.ForgeLog.Warn("artifacts", $"artifact watcher could not start for '{contextDir}': {ex.Message}", ex);
                }
            }

            List<string>? stale = null;
            foreach (var existing in _artifactWatchers.Keys)
            {
                if (!active.Contains(existing))
                {
                    (stale ??= []).Add(existing);
                }
            }

            if (stale is not null)
            {
                for (var i = 0; i < stale.Count; i++)
                {
                    DisposeArtifactWatcher(stale[i]);
                }
            }
        }
    }

    private void DisposeArtifactWatcher(string contextDir)
    {
        if (!_artifactWatchers.Remove(contextDir, out var watcher))
        {
            return;
        }

        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnArtifactFileSystemChanged;
            watcher.Changed -= OnArtifactFileSystemChanged;
            watcher.Deleted -= OnArtifactFileSystemChanged;
            watcher.Renamed -= OnArtifactFileSystemChanged;
            watcher.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Forge.Logging.ForgeLog.Warn("artifacts", $"artifact watcher dispose failed for '{contextDir}': {ex.Message}", ex);
        }
    }

    private void DisposeArtifactWatchers()
    {
        lock (_artifactWatchersLock)
        {
            var keys = new List<string>(_artifactWatchers.Keys);
            for (var i = 0; i < keys.Count; i++)
            {
                DisposeArtifactWatcher(keys[i]);
            }
        }
    }

    private void OnArtifactFileSystemChanged(object sender, FileSystemEventArgs e)
    {
        Volatile.Write(ref _watcherArtifactsPending, 1);
        ScheduleWorkspaceWatchTick(250);
    }

    private void OnWorkspaceFileSystemChanged(object sender, FileSystemEventArgs e)
    {
        var name = (e.Name ?? string.Empty).Replace('\\', '/');
        if (name.Length == 0)
        {
            return;
        }

        if (name.StartsWith(".forge/context/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, ".forge/context", StringComparison.OrdinalIgnoreCase))
        {
            Volatile.Write(ref _watcherArtifactsPending, 1);
            ScheduleWorkspaceWatchTick(250);
            return;
        }

        if (_workspaceWatchEvents is not { } events)
        {
            return;
        }

        if (!events.Refreshes(name)
            && !(e is RenamedEventArgs { OldName: { Length: > 0 } oldName }
                && events.Refreshes(oldName.Replace('\\', '/'))))
        {
            return;
        }

        if (events.ChangesTheListing(e.ChangeType, name))
        {
            Interlocked.Exchange(ref _watcherWorkspaceListingPending, 1);
        }

        Volatile.Write(ref _watcherWorkspacePending, 1);
        ScheduleWorkspaceWatchTick();
    }

    private void ScheduleWorkspaceWatchTick(int delayMs = 700)
    {
        lock (_workspaceWatchLock)
        {
            if (_workspaceWatchTimer is null)
            {
                _workspaceWatchTimer = new System.Threading.Timer(static state => ((ForgeWorkbenchPrototypeApp)state!).OnWorkspaceWatchTimer(), this, Timeout.Infinite, Timeout.Infinite);
                _workspaceWatchDelay = delayMs;
            }
            else if (delayMs < _workspaceWatchDelay)
            {
                _workspaceWatchDelay = delayMs;
            }

            _workspaceWatchTimer.Change(_workspaceWatchDelay, Timeout.Infinite);
        }
    }

    private void OnWorkspaceWatchTimer()
    {
        if (_isDisposing)
        {
            return;
        }

        lock (_workspaceWatchLock)
        {
            _workspaceWatchDelay = 700;
        }

        var refreshWorkspace = Interlocked.Exchange(ref _watcherWorkspacePending, 0) != 0;
        var refreshListing = Interlocked.Exchange(ref _watcherWorkspaceListingPending, 0) != 0;
        var refreshArtifacts = Interlocked.Exchange(ref _watcherArtifactsPending, 0) != 0;
        if (!refreshWorkspace && !refreshArtifacts)
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            if (refreshWorkspace)
            {
                if (_filesLoading)
                {
                    Volatile.Write(ref _watcherWorkspacePending, 1);
                    if (refreshListing)
                    {
                        Interlocked.Exchange(ref _watcherWorkspaceListingPending, 1);
                    }

                    ScheduleWorkspaceWatchTick();
                }
                else
                {
                    RefreshLiveWorkspaceAfterWatcher(refreshListing);
                }
            }

            if (refreshArtifacts)
            {
                RefreshLiveArtifactsAfterWatcher();
            }
        });
    }

    private void RefreshLiveWorkspaceAfterWatcher(bool listingChanged)
    {
        if (_backend is null || _activeLiveSession is not { } session)
        {
            return;
        }

        if (listingChanged)
        {
            LoadLiveWorkspaceFileTreeRoot(session.WorkspacePath, loadArtifacts: false);
        }

        RefreshLiveGitSnapshot(readShipState: false);
    }

    private void RefreshLiveArtifactsAfterWatcher()
    {
        if (_backend is null || _activeLiveSession is not { } session)
        {
            return;
        }

        LoadLiveArtifactsTree(session.WorkspacePath);
    }

    // ─── Git change scope picker ───────────────────────────────────────────

    private void ClearPanelsForNoActiveSession()
    {
        InitializeChangedScopeForWorkspace(string.Empty);
        DetachActiveWorkspaceFiles();
        _gitChangedFileMap.Clear();
        _gitChangedFolderSet.Clear();
        _gitHasRepository = false;
        _gitHasRemote = false;
        _gitHasUpstream = false;
        _gitIsDetached = false;
        _gitAheadCount = 0;
        _gitBehindCount = 0;
        _gitOperation = GitOperationKind.None;
        _gitOperationTitle = string.Empty;
        _gitConflictedPaths.Clear();
        _gitSnapshotError = null;
        _selectedChangedFileIndex = -1;
        _changedTreeDirty = true;
        InitializeReviewContext();
        LoadLiveReviewMarks();
        LoadLiveSpecTreeForActiveSession();
    }

    private void InitializeChangedScopeForWorkspace(string workspaceDirectory)
    {
        Interlocked.Increment(ref _gitBranchLoadGeneration);
        Interlocked.Increment(ref _scopePickerLoadGeneration);
        Interlocked.Increment(ref _changedScopeLoadGeneration);
        _changesScopeUserTouched = false;
        _changedScopeLoading = false;
        _changedScopeMenuOpen = false;
        _compareBranchMenuOpen = false;
        _changedScopeChosen = false;
        _changedScopeMode = ChangedScopeMode.Uncommitted;
        _pickedChangedPaths.Clear();
        _changedPickAnchorKey = null;
        _activeChangedFiles.Clear();
        _uncommittedChangedFiles.Clear();
        _selectedChangedFileIndex = -1;
        _changedTreeDirty = true;
        _gitBranches.Clear();
        _gitCommits.Clear();
        _gitTurns.Clear();
        _branchShortNames.Clear();
        _branchRemoteNames.Clear();
        _branchFlyoutFilterDirty = true;
        _branchSearchQuery = string.Empty;
        RefreshScopePickerLabels();
        _selectedCommitSha = null;
        _selectedCommitParent = null;
        _selectedCommitSubject = string.Empty;
        _selectedTurn = null;
        _selectedTurnTitle = string.Empty;
        _scopeFromRef = _uncommittedFromRef;
        _scopeToRef = null;
        _scopeIncludeUntracked = true;
        _scopeIsWorkingTree = true;
        _branchSearchText = string.Empty;
        _branchSearchEditor.SetText(string.Empty);
        _compareBranchRef = string.Empty;
        _compareBranchDisplay = string.Empty;
        RecomputeChangedStatsSummary();
        RefreshChangedScopeLabels();
        RestoreChangesScopeStateForWorkspace(workspaceDirectory);
        LoadGitBranchesForWorkspace(workspaceDirectory);
    }

    private void RefreshChangedScopeLabels()
    {
        _changedScopeLabelCache = _changedScopeMode switch
        {
            ChangedScopeMode.AllChanges => Loc.Instance["changes.all"],
            ChangedScopeMode.LatestTurn => _selectedTurnTitle.Length > 0 ? _selectedTurnTitle : Loc.Instance["changes.byTurn"],
            ChangedScopeMode.Commit => _selectedCommitSubject.Length > 0 ? _selectedCommitSubject : Loc.Instance["changes.picker.commits"],
            _ => Loc.Instance["changes.uncommitted"],
        };
        _compareBranchLabelCache = _compareBranchDisplay.Length > 0
            ? Loc.Instance.Format("changes.compareBranch.label", _compareBranchDisplay)
            : Loc.Instance["changes.compareBranch.placeholder"];
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (_previewTabs[i].IsChangesTab)
            {
                _previewTabs[i].Title = FormatChangesTabTitle();
            }
        }
    }

    private static string BranchShortName(ForgeGitBranchInfo branch)
    {
        if (!branch.IsRemote)
        {
            return branch.Name;
        }

        var slash = branch.Name.IndexOf('/');
        return slash > 0 && slash + 1 < branch.Name.Length ? branch.Name[(slash + 1)..] : branch.Name;
    }

    private static string BranchRemoteName(ForgeGitBranchInfo branch)
    {
        if (!branch.IsRemote)
        {
            return string.Empty;
        }

        var slash = branch.Name.IndexOf('/');
        return slash > 0 ? branch.Name[..slash] : string.Empty;
    }

    private string BranchRemoteNameCached(ForgeGitBranchInfo branch)
    {
        if (!branch.IsRemote)
        {
            return string.Empty;
        }

        if (_branchRemoteNames.TryGetValue(branch.RefName, out var remote))
        {
            return remote;
        }

        remote = BranchRemoteName(branch);
        _branchRemoteNames[branch.RefName] = remote;
        return remote;
    }

    private string BranchShortNameCached(ForgeGitBranchInfo branch)
    {
        if (_branchShortNames.TryGetValue(branch.RefName, out var shortName))
        {
            return shortName;
        }

        shortName = BranchShortName(branch);
        _branchShortNames[branch.RefName] = shortName;
        return shortName;
    }

    private void RefreshScopePickerLabels()
    {
        _gitTurnTitles.Clear();
        _gitTurnSubtitles.Clear();
        _gitCommitSubtitles.Clear();
        _scopeLatestTurnLabel = string.Empty;
        for (var i = 0; i < _gitTurns.Count; i++)
        {
            var turn = _gitTurns[i];
            _gitTurnTitles.Add(FormatTurnTitle(i, turn.StartedAt));
            _gitTurnSubtitles.Add(FormatTurnSubtitle(turn));
        }

        if (_gitTurns.Count > 0)
        {
            var latest = _gitTurns[0];
            _scopeLatestTurnLabel = latest.FileCount is { } count
                ? Loc.Instance.Format("changes.picker.latestTurnShortcut", InspectorStrings.ChangesSummaryFiles(count))
                : Loc.Instance["changes.picker.latestTurn"];
        }

        for (var i = 0; i < _gitCommits.Count; i++)
        {
            _gitCommitSubtitles.Add(FormatCommitSubtitle(_gitCommits[i]));
        }
    }

    private void LoadGitBranchesForWorkspace(string workspaceDirectory)
    {
        if (_backend is not { } backend || string.IsNullOrWhiteSpace(workspaceDirectory))
        {
            return;
        }

        var gen = Interlocked.Increment(ref _gitBranchLoadGeneration);
        _ = Task.Run(async () =>
        {
            var branches = await backend.LoadGitBranchesAsync(workspaceDirectory).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                if (gen != Interlocked.Read(ref _gitBranchLoadGeneration))
                {
                    return;
                }

                var previousRef = _compareBranchRef;
                _gitBranches.Clear();
                _branchShortNames.Clear();
                _branchRemoteNames.Clear();
                _branchFlyoutFilterDirty = true;
                for (var i = 0; i < branches.Count; i++)
                {
                    var branch = branches[i];
                    if (!branch.IsCurrent)
                    {
                        _gitBranches.Add(branch);
                    }
                }

                ForgeGitBranchInfo? chosen = null;
                if (previousRef.Length > 0)
                {
                    for (var i = 0; i < _gitBranches.Count; i++)
                    {
                        if (string.Equals(_gitBranches[i].RefName, previousRef, StringComparison.Ordinal))
                        {
                            chosen = _gitBranches[i];
                            break;
                        }
                    }
                }

                for (var i = 0; i < _gitBranches.Count && chosen is null; i++)
                {
                    var b = _gitBranches[i];
                    if (b.IsRemote && b.IsDefault)
                    {
                        chosen = b;
                    }
                }

                for (var i = 0; i < _gitBranches.Count && chosen is null; i++)
                {
                    var b = _gitBranches[i];
                    if (!b.IsRemote && b.IsDefault)
                    {
                        chosen = b;
                    }
                }

                for (var i = 0; i < _gitBranches.Count && chosen is null; i++)
                {
                    chosen = _gitBranches[i];
                }

                _compareBranchRef = chosen?.RefName ?? string.Empty;
                _compareBranchDisplay = chosen?.Name ?? string.Empty;
                RefreshChangedScopeLabels();

                if (!_changedScopeChosen
                    && _uncommittedChangedFiles.Count == 0
                    && _compareBranchRef.Length > 0
                    && _gitHasRepository)
                {
                    _changedScopeMode = ChangedScopeMode.AllChanges;
                    RefreshChangedScopeLabels();
                    StartLoadCommittedScope();
                }
                else if (_changedScopeChosen
                    && _changedScopeMode == ChangedScopeMode.AllChanges
                    && _compareBranchRef.Length > 0)
                {
                    StartLoadCommittedScope();
                }

                RefreshScopePickerData();
            });
        });
    }

    private long _gitBranchLoadGeneration;

    [Command]
    private void BranchSearchChanged()
    {
        _branchSearchText = _branchSearchEditor.Text.ToString();
        _branchSearchQuery = _branchSearchText.Trim();
        _branchFlyoutFilterDirty = true;
    }

    [Command]
    private void ReloadBranches()
    {
        var root = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory;
        if (!string.IsNullOrEmpty(root))
        {
            LoadGitBranchesForWorkspace(root);
        }
    }

    private bool BranchMatchesSearch(ForgeGitBranchInfo branch) =>
        _branchSearchQuery.Length == 0 || branch.Name.Contains(_branchSearchQuery, StringComparison.OrdinalIgnoreCase);

    [Command]
    private void ToggleChangedScopeMenu()
    {
        if (!_changedScopeMenuOpen)
        {
            _changedScopeMenuOpen = true;
            _compareBranchMenuOpen = false;
            RefreshScopePickerData();
        }
        else
        {
            _changedScopeMenuOpen = false;
        }
    }

    [Command]
    private void DismissChangedScopeMenu() => _changedScopeMenuOpen = false;

    private void RefreshScopePickerData()
    {
        if (_backend is null || _activeLiveSession is not { } session)
        {
            _gitCommits.Clear();
            _gitTurns.Clear();
            RefreshScopePickerLabels();
            return;
        }

        var gen = Interlocked.Increment(ref _scopePickerLoadGeneration);
        var workspace = session.WorkspacePath;
        var sessionId = session.Id;
        var baseRef = _compareBranchRef;
        _ = Task.Run(async () =>
        {
            var commits = baseRef.Length > 0
                ? await _backend.LoadGitCommitsAsync(workspace, baseRef).ConfigureAwait(false)
                : [];
            var turns = await _backend.LoadGitTurnsAsync(workspace, sessionId).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                if (gen != Interlocked.Read(ref _scopePickerLoadGeneration))
                {
                    return;
                }

                _gitCommits.Clear();
                _gitCommits.AddRange(commits);
                _gitTurns.Clear();
                _gitTurns.AddRange(turns);
                RefreshScopePickerLabels();
            });
        });
    }

    [Command]
    private void ToggleCompareBranchMenu()
    {
        if (!_compareBranchMenuOpen)
        {
            _compareBranchMenuOpen = true;
            _changedScopeMenuOpen = false;
            _branchSearchText = string.Empty;
            _branchSearchQuery = string.Empty;
            _branchFlyoutFilterDirty = true;
            _branchSearchEditor.SetText(string.Empty);
        }
        else
        {
            _compareBranchMenuOpen = false;
        }
    }

    [Command]
    private void DismissCompareBranchMenu() => _compareBranchMenuOpen = false;

    private void ApplyChangedScopeSnapshot(ForgeGitChangeSnapshot snapshot, string prefix)
    {
        var previousSelection = SelectedChangedPath();
        _activeChangedFiles.Clear();
        var changes = snapshot.Changes;
        for (var i = 0; i < changes.Count; i++)
        {
            var c = changes[i];
            _activeChangedFiles.Add(new ChangedFileEntry(
                prefix + i.ToString(CultureInfo.InvariantCulture),
                NormalizeRelativePath(c.Path),
                c.IsBinary ? string.Empty : FormatChangeCount('+', c.Added),
                c.IsBinary ? string.Empty : FormatChangeCount('−', c.Removed),
                c.StatusCode,
                c.IsUntracked,
                c.IsStaged,
                c.IsUnstaged,
                c.Added,
                c.Removed,
                c.IsBinary,
                c.OriginalPath is { Length: > 0 } original ? NormalizeRelativePath(original) : null,
                c.Fingerprint,
                c.IsNewFile));
        }

        RestoreSelectedChangedPath(previousSelection);
        PruneChangedPicks();
        RecomputeChangedStatsSummary();
        _changedTreeDirty = true;
        ReloadChangesDocumentForScopeIfOpen();
    }

    private void ApplyUncommittedScope()
    {
        var previousSelection = SelectedChangedPath();
        _changedScopeMode = ChangedScopeMode.Uncommitted;
        _changedScopeLoadGeneration++;
        _changedScopeLoading = false;
        _activeChangedFiles.Clear();
        _activeChangedFiles.AddRange(_uncommittedChangedFiles);
        _scopeFromRef = _uncommittedFromRef;
        _scopeToRef = null;
        _scopeIncludeUntracked = true;
        _scopeIsWorkingTree = true;
        RestoreSelectedChangedPath(previousSelection);
        PruneChangedPicks();
        RecomputeChangedStatsSummary();
        _changedTreeDirty = true;
        RefreshChangedScopeLabels();
        ReloadChangesDocumentForScopeIfOpen();
    }

    [Command]
    private void SelectUncommittedScope()
    {
        if (_changedScopeMode == ChangedScopeMode.Uncommitted && _changedScopeChosen)
        {
            _changedScopeMenuOpen = false;
            return;
        }

        if (_gitHasRepository && _uncommittedChangedFiles.Count == 0)
        {
            return;
        }

        _changedScopeMenuOpen = false;
        _changesScopeUserTouched = true;
        _changedScopeChosen = true;
        ApplyUncommittedScope();
        PersistChangesScopeState();
    }

    [Command]
    private void SelectAllChangesScope()
    {
        _changedScopeMenuOpen = false;
        _changesScopeUserTouched = true;
        _changedScopeChosen = true;
        if (_changedScopeMode == ChangedScopeMode.AllChanges)
        {
            PersistChangesScopeState();
            return;
        }

        ClearChangedPicksForScopeSwitch();
        _changedScopeMode = ChangedScopeMode.AllChanges;
        RefreshChangedScopeLabels();
        StartLoadCommittedScope();
        PersistChangesScopeState();
    }

    [Command]
    private void SelectLatestTurnScope()
    {
        if (_gitTurns.Count == 0)
        {
            return;
        }

        SelectTurnScope(0);
    }

    [Command]
    private void SelectTurnScope(int index)
    {
        if (index < 0 || index >= _gitTurns.Count)
        {
            return;
        }

        var turn = _gitTurns[index];
        _changedScopeMenuOpen = false;
        _changesScopeUserTouched = true;
        _changedScopeChosen = true;
        ClearChangedPicksForScopeSwitch();
        _selectedTurn = turn.Turn;
        _selectedTurnTitle = index == 0
            ? Loc.Instance["changes.picker.latestTurn"]
            : Loc.Instance.Format(
                "changes.picker.turnTitle",
                turn.StartedAt.ToLocalTime().ToString(
                    Loc.Instance["automations.settings.editor.timesHint"],
                    CultureInfo.InvariantCulture));
        _selectedCommitSha = null;
        _selectedCommitParent = null;
        _selectedCommitSubject = string.Empty;
        _changedScopeMode = ChangedScopeMode.LatestTurn;
        RefreshChangedScopeLabels();
        StartLoadTurnScope(turn.Turn);
        PersistChangesScopeState();
    }

    [Command]
    private void SelectCommitScope(int index)
    {
        if (index < 0 || index >= _gitCommits.Count)
        {
            return;
        }

        var commit = _gitCommits[index];
        _changedScopeMenuOpen = false;
        _changesScopeUserTouched = true;
        _changedScopeChosen = true;
        ClearChangedPicksForScopeSwitch();
        _selectedCommitSha = commit.Sha;
        _selectedCommitParent = commit.ParentSha;
        _selectedCommitSubject = commit.Subject;
        _selectedTurn = null;
        _selectedTurnTitle = string.Empty;
        _changedScopeMode = ChangedScopeMode.Commit;
        RefreshChangedScopeLabels();
        StartLoadCommitScope(commit);
        PersistChangesScopeState();
    }

    [Command]
    private void SelectCompareBranch(string refName)
    {
        _compareBranchMenuOpen = false;
        if (string.IsNullOrEmpty(refName))
        {
            return;
        }

        for (var i = 0; i < _gitBranches.Count; i++)
        {
            if (string.Equals(_gitBranches[i].RefName, refName, StringComparison.Ordinal))
            {
                _compareBranchRef = _gitBranches[i].RefName;
                _compareBranchDisplay = _gitBranches[i].Name;
                _changesScopeUserTouched = true;
                RefreshChangedScopeLabels();
                if (_changedScopeMode == ChangedScopeMode.AllChanges)
                {
                    _changedScopeChosen = true;
                    StartLoadCommittedScope();
                }

                PersistChangesScopeState();
                return;
            }
        }
    }

    private void StartLoadCommittedScope()
    {
        if (_backend is not { } backend || _activeLiveSession is null || _compareBranchRef.Length == 0)
        {
            _activeChangedFiles.Clear();
            _changedTreeDirty = true;
            return;
        }

        var workspaceDir = _activeLiveSession.WorkspacePath;
        var compareRef = _compareBranchRef;
        var gen = Interlocked.Increment(ref _changedScopeLoadGeneration);
        _changedScopeLoading = true;
        _ = Task.Run(async () =>
        {
            var snapshot = await backend.LoadCommittedChangesAsync(workspaceDir, compareRef, "HEAD").ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                if (gen != Interlocked.Read(ref _changedScopeLoadGeneration) || _changedScopeMode != ChangedScopeMode.AllChanges)
                {
                    return;
                }

                _changedScopeLoading = false;
                _scopeFromRef = snapshot.FromRef;
                _scopeToRef = snapshot.ToRef;
                _scopeIncludeUntracked = false;
                _scopeIsWorkingTree = false;
                ApplyChangedScopeSnapshot(snapshot, "scope_");
                if (snapshot.Error is { Length: > 0 } error)
                {
                    _statusMessage = error;
                }
            });
        });
    }

    private void StartLoadCommitScope(ForgeGitCommitOption commit, bool fallbackToUncommitted = false)
    {
        if (_backend is not { } backend || _activeLiveSession is null)
        {
            return;
        }

        var workspaceDir = _activeLiveSession.WorkspacePath;
        var gen = Interlocked.Increment(ref _changedScopeLoadGeneration);
        _changedScopeLoading = true;
        _ = Task.Run(async () =>
        {
            var snapshot = await backend.LoadCommitChangesAsync(workspaceDir, commit.Sha, commit.ParentSha).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                if (gen != Interlocked.Read(ref _changedScopeLoadGeneration)
                    || _changedScopeMode != ChangedScopeMode.Commit
                    || !string.Equals(_selectedCommitSha, commit.Sha, StringComparison.Ordinal))
                {
                    return;
                }

                _changedScopeLoading = false;
                if (fallbackToUncommitted && snapshot.Error is { Length: > 0 } missingError && snapshot.Changes.Count == 0)
                {
                    _statusMessage = missingError;
                    FallbackChangesScopeToUncommitted();
                    PersistChangesScopeState();
                    return;
                }

                _scopeFromRef = snapshot.FromRef;
                _scopeToRef = snapshot.ToRef;
                _scopeIncludeUntracked = false;
                _scopeIsWorkingTree = false;
                ApplyChangedScopeSnapshot(snapshot, "commit_");
                if (snapshot.Error is { Length: > 0 } error)
                {
                    _statusMessage = error;
                }
            });
        });
    }

    private void StartLoadTurnScope(int turnNumber, bool fallbackToUncommitted = false)
    {
        if (_backend is not { } backend || _activeLiveSession is not { } session)
        {
            return;
        }

        var workspaceDir = session.WorkspacePath;
        var sessionId = session.Id;
        var gen = Interlocked.Increment(ref _changedScopeLoadGeneration);
        _changedScopeLoading = true;
        _ = Task.Run(async () =>
        {
            var snapshot = await backend.LoadTurnChangesAsync(workspaceDir, sessionId, turnNumber).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                if (gen != Interlocked.Read(ref _changedScopeLoadGeneration)
                    || _changedScopeMode != ChangedScopeMode.LatestTurn
                    || _selectedTurn != turnNumber)
                {
                    return;
                }

                _changedScopeLoading = false;
                if (snapshot.Error is { Length: > 0 } error && snapshot.Changes.Count == 0)
                {
                    _statusMessage = error;
                    if (fallbackToUncommitted)
                    {
                        FallbackChangesScopeToUncommitted();
                        PersistChangesScopeState();
                        return;
                    }

                    _changedScopeMode = ChangedScopeMode.AllChanges;
                    RefreshChangedScopeLabels();
                    StartLoadCommittedScope();
                    return;
                }

                _scopeFromRef = snapshot.FromRef;
                _scopeToRef = snapshot.ToRef;
                _scopeIncludeUntracked = false;
                _scopeIsWorkingTree = false;
                ApplyChangedScopeSnapshot(snapshot, "turn_");
                if (snapshot.Error is { Length: > 0 } turnError)
                {
                    _statusMessage = turnError;
                }
            });
        });
    }

    private void DescribeGitOperation(GitOperationKind operation)
    {
        _gitOperation = operation;
        _gitOperationTitle = operation switch
        {
            GitOperationKind.Rebase => Loc.Instance["git.operation.rebase"],
            GitOperationKind.Merge => Loc.Instance["git.operation.merge"],
            GitOperationKind.CherryPick => Loc.Instance["git.operation.cherryPick"],
            GitOperationKind.Revert => Loc.Instance["git.operation.revert"],
            _ => string.Empty,
        };
    }

    [Command]
    private void ContinueGitOperation()
    {
        if (_backend is null || _gitDockRunning)
        {
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Other;
        _gitDockRunningLabel = string.Empty;
        _ = Task.Run(async () =>
        {
            var res = await _backend.ContinueGitOperationAsync(workspaceDir).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _statusMessage = res.Message;
                RefreshLiveGitSnapshot();
            });
        });
    }

    [Command]
    private void AbortGitOperation()
    {
        if (_backend is null || _gitDockRunning)
        {
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Other;
        _gitDockRunningLabel = string.Empty;
        _ = Task.Run(async () =>
        {
            var res = await _backend.AbortGitOperationAsync(workspaceDir).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _statusMessage = res.Message;
                RefreshLiveGitSnapshot();
            });
        });
    }

    [Command]
    private void OpenConflictedFile(string relativePath)
    {
        var rootDir = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty;
        var fullPath = string.IsNullOrEmpty(rootDir) ? relativePath : Path.Combine(rootDir, relativePath);
        OpenCodeFileTab(fullPath, relativePath);
    }

    // ─── Picked changed-file scope ─────────────────────────────────────────

    private bool IsChangedPickActive => _pickedChangedPaths.Count > 0 && CanPickChangedRows;

    private void RevealChangedTreeFile(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return;
        }

        var normalized = NormalizeRelativePath(relativePath);
        for (var i = 0; i < _activeChangedFiles.Count; i++)
        {
            if (StringEqualsPath(_activeChangedFiles[i].Path, normalized))
            {
                _selectedChangedFileIndex = i;
                break;
            }
        }

        var slash = normalized.IndexOf('/');
        while (slash > 0)
        {
            if (_collapsedChangedDirs.Remove(normalized[..slash]))
            {
                _changedTreeDirty = true;
            }

            slash = normalized.IndexOf('/', slash + 1);
        }

        if (_changedTreeDirty)
        {
            RebuildChangedTreeIfDirty();
        }

        for (var i = 0; i < _changedTreeNodes.Count; i++)
        {
            var node = _changedTreeNodes[i];
            if (!node.IsDirectory
                && node.FileIndex >= 0
                && node.FileIndex < _activeChangedFiles.Count
                && StringEqualsPath(_activeChangedFiles[node.FileIndex].Path, normalized))
            {
                ScrollToRow(ChangedTreeListId, i);
                return;
            }
        }
    }

    [Command]
    private void TogglePickViewedChangedRows(int viewed)
    {
        if (!CanPickByViewed)
        {
            return;
        }

        PickViewedChangedRows(viewed != 0);
    }

    private bool CanPickChangedRows => CanWriteGitSession && _gitHasRepository && _changedScopeMode == ChangedScopeMode.Uncommitted;

    private bool CanPickByViewed => CanPickChangedRows && _reviewMarksReady;

    private void PruneChangedPicks()
    {
        if (!CanPickChangedRows)
        {
            if (_pickedChangedPaths.Count > 0)
            {
                ClearChangedPicks();
            }
            else
            {
                _changedPickAnchorKey = null;
            }

            return;
        }

        if (_pickedChangedPaths.Count == 0)
        {
            return;
        }

        _pickedChangedPaths.RemoveWhere(path =>
        {
            for (var i = 0; i < _uncommittedChangedFiles.Count; i++)
            {
                if (string.Equals(NormalizeRelativePath(_uncommittedChangedFiles[i].Path), path, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        });
        _changedTreeDirty = true;
    }

    private string SelectedChangedPath() =>
        _selectedChangedFileIndex >= 0 && _selectedChangedFileIndex < _activeChangedFiles.Count
            ? _activeChangedFiles[_selectedChangedFileIndex].Path
            : string.Empty;

    private void RestoreSelectedChangedPath(string previousPath)
    {
        if (_activeChangedFiles.Count == 0)
        {
            _selectedChangedFileIndex = -1;
            return;
        }

        if (previousPath.Length > 0)
        {
            for (var i = 0; i < _activeChangedFiles.Count; i++)
            {
                if (StringEqualsPath(_activeChangedFiles[i].Path, previousPath))
                {
                    _selectedChangedFileIndex = i;
                    return;
                }
            }
        }

        if (_selectedChangedFileIndex < 0 || _selectedChangedFileIndex >= _activeChangedFiles.Count)
        {
            _selectedChangedFileIndex = 0;
        }
    }

    private void PickViewedChangedRows(bool viewed)
    {
        RebuildChangedTreeIfDirty();
        var next = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < _activeChangedFiles.Count; i++)
        {
            var entry = _activeChangedFiles[i];
            if (IsChangedFileViewed(entry) == viewed)
            {
                next.Add(NormalizeRelativePath(entry.Path));
            }
        }

        _changedPickAnchorKey = null;
        SetChangedPicksIEnumerable(next);
    }

    private int CountViewedChangedRows(bool viewed)
    {
        var count = 0;
        for (var i = 0; i < _activeChangedFiles.Count; i++)
        {
            if (IsChangedFileViewed(_activeChangedFiles[i]) == viewed)
            {
                count++;
            }
        }

        return count;
    }

    private string ChangedNodePath(ForgeChangedTreeNode node)
    {
        if (!node.IsDirectory && node.FileIndex >= 0 && node.FileIndex < _activeChangedFiles.Count)
        {
            return _activeChangedFiles[node.FileIndex].Path;
        }

        return node.Key;
    }

    private void ClearChangedPicks()
    {
        _changedPickAnchorKey = null;
        if (_pickedChangedPaths.Count > 0)
        {
            _pickedChangedPaths.Clear();
            _changedTreeDirty = true;
        }
    }

    private void ClearChangedPicksForScopeSwitch() => ClearChangedPicks();

    private bool ScopeMatchesAllUncommitted(IReadOnlyList<ChangedFileEntry> scope)
    {
        if (scope.Count != _uncommittedChangedFiles.Count)
        {
            return false;
        }

        for (var i = 0; i < scope.Count; i++)
        {
            var path = NormalizeRelativePath(scope[i].Path);
            var found = false;
            for (var j = 0; j < _uncommittedChangedFiles.Count; j++)
            {
                if (string.Equals(_uncommittedChangedFiles[j].Path, path, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private bool IsGitPartial
    {
        get
        {
            if (!IsChangedPickActive)
            {
                return false;
            }

            var matched = 0;
            for (var i = 0; i < _uncommittedChangedFiles.Count; i++)
            {
                if (_pickedChangedPaths.Contains(NormalizeRelativePath(_uncommittedChangedFiles[i].Path)))
                {
                    matched++;
                }
            }

            return matched != _uncommittedChangedFiles.Count || _pickedChangedPaths.Count != matched;
        }
    }

    private int GitScopeCount()
    {
        if (!IsChangedPickActive)
        {
            return _uncommittedChangedFiles.Count;
        }

        var count = 0;
        for (var i = 0; i < _uncommittedChangedFiles.Count; i++)
        {
            if (_pickedChangedPaths.Contains(NormalizeRelativePath(_uncommittedChangedFiles[i].Path)))
            {
                count++;
            }
        }

        return count;
    }

    private List<ChangedFileEntry> GitScopeEntries()
    {
        var list = new List<ChangedFileEntry>(_uncommittedChangedFiles.Count);
        if (!IsChangedPickActive)
        {
            for (var i = 0; i < _uncommittedChangedFiles.Count; i++)
            {
                list.Add(_uncommittedChangedFiles[i]);
            }

            return list;
        }

        for (var i = 0; i < _uncommittedChangedFiles.Count; i++)
        {
            if (_pickedChangedPaths.Contains(NormalizeRelativePath(_uncommittedChangedFiles[i].Path)))
            {
                list.Add(_uncommittedChangedFiles[i]);
            }
        }

        return list;
    }

    private void SetChangedPicksIEnumerable(IEnumerable<string> paths)
    {
        var next = new HashSet<string>(paths, StringComparer.Ordinal);
        if (_pickedChangedPaths.SetEquals(next))
        {
            return;
        }

        _pickedChangedPaths.Clear();
        _pickedChangedPaths.UnionWith(next);
        _changedTreeDirty = true;
    }

    private void ToggleChangedNodePick(ForgeChangedTreeNode node)
    {
        var files = CollectChangedFiles(node);
        var next = new HashSet<string>(_pickedChangedPaths, StringComparer.Ordinal);
        var allIn = files.Count > 0;
        for (var i = 0; i < files.Count; i++)
        {
            if (!next.Contains(files[i]))
            {
                allIn = false;
                break;
            }
        }

        for (var i = 0; i < files.Count; i++)
        {
            if (allIn)
            {
                next.Remove(files[i]);
            }
            else
            {
                next.Add(files[i]);
            }
        }

        _changedPickAnchorKey = node.Key;
        SetChangedPicksIEnumerable(next);
    }

    private void ExtendChangedNodePick(ForgeChangedTreeNode node)
    {
        RebuildChangedTreeIfDirty();
        var toIndex = -1;
        for (var i = 0; i < _changedTreeNodes.Count; i++)
        {
            if (ReferenceEquals(_changedTreeNodes[i], node) || string.Equals(_changedTreeNodes[i].Key, node.Key, StringComparison.Ordinal))
            {
                toIndex = i;
                break;
            }
        }

        if (toIndex < 0)
        {
            return;
        }

        var fromIndex = -1;
        if (_changedPickAnchorKey is { Length: > 0 } anchorKey)
        {
            for (var i = 0; i < _changedTreeNodes.Count; i++)
            {
                if (string.Equals(_changedTreeNodes[i].Key, anchorKey, StringComparison.Ordinal))
                {
                    fromIndex = i;
                    break;
                }
            }
        }

        if (fromIndex < 0)
        {
            fromIndex = toIndex;
        }

        var next = new HashSet<string>(StringComparer.Ordinal);
        var lo = Math.Min(fromIndex, toIndex);
        var hi = Math.Max(fromIndex, toIndex);
        for (var i = lo; i <= hi; i++)
        {
            var files = CollectChangedFiles(_changedTreeNodes[i]);
            for (var f = 0; f < files.Count; f++)
            {
                next.Add(files[f]);
            }
        }

        SetChangedPicksIEnumerable(next);
    }

    private List<string> CollectChangedFiles(ForgeChangedTreeNode node)
    {
        var result = new List<string>();
        if (!node.IsDirectory)
        {
            if (node.FileIndex >= 0 && node.FileIndex < _activeChangedFiles.Count)
            {
                result.Add(NormalizeRelativePath(_activeChangedFiles[node.FileIndex].Path));
            }

            return result;
        }

        RebuildChangedTreeIfDirty();
        var prefix = node.Key + "/";
        for (var i = 0; i < _changedTreeNodes.Count; i++)
        {
            var candidate = _changedTreeNodes[i];
            if (candidate.IsDirectory)
            {
                continue;
            }

            // Directory nodes are listed before their children; accept files whose path starts with this folder.
            if (candidate.FileIndex >= 0 && candidate.FileIndex < _activeChangedFiles.Count)
            {
                var path = NormalizeRelativePath(_activeChangedFiles[candidate.FileIndex].Path);
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(path);
                }
            }
        }

        return result;
    }

    private void EnsureChangedNodePicked(ForgeChangedTreeNode node)
    {
        var files = CollectChangedFiles(node);
        if (files.Count == 0)
        {
            return;
        }

        var allPicked = true;
        for (var i = 0; i < files.Count; i++)
        {
            if (!_pickedChangedPaths.Contains(files[i]))
            {
                allPicked = false;
                break;
            }
        }

        if (!allPicked)
        {
            _changedPickAnchorKey = node.Key;
            SetChangedPicksIEnumerable(files);
        }
    }

    private bool AreAllChangedFoldersCollapsed()
    {
        RebuildChangedTreeIfDirty();
        var any = false;
        for (var i = 0; i < _changedTreeNodes.Count; i++)
        {
            var node = _changedTreeNodes[i];
            if (!node.IsDirectory)
            {
                continue;
            }

            any = true;
            if (!_collapsedChangedDirs.Contains(node.Key))
            {
                return false;
            }
        }

        return any;
    }

    [Command]
    private void OpenSelectedOrFirstChange()
    {
        if (_activeChangedFiles.Count == 0)
        {
            OpenChangesDocumentTab();
            return;
        }

        var index = _selectedChangedFileIndex >= 0 && _selectedChangedFileIndex < _activeChangedFiles.Count
            ? _selectedChangedFileIndex
            : 0;
        SelectChangedFile(index);
    }

    private void RenderFilesPanelContent(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column().Grow().MinHeight(0f).Fill(p.CardBg))
        {
            using (ui.Row()
                .FillWidth()
                .Height(ForgeMetrics.BandHeight)
                .Pad(new Edges(8f, 0f, 8f, 0f))
                .Gap(4f)
                .Fill(p.PanelBand)
                .BorderBottom(1f, p.Border)
                .ItemsCenter())
            {
                ui.ForgeBandTab(Loc.Instance["files.all"], _rightFilesSubTabIndex == 0, SelectRightFilesSubTabCommand(0), count: _totalWorkspaceFileCount);
                ui.ForgeBandTab(Loc.Instance["files.changed"], _rightFilesSubTabIndex == 1, SelectRightFilesSubTabCommand(1), count: _activeChangedFiles.Count);
                ui.Spacer();
                if (_rightFilesSubTabIndex == 0)
                {
                    if (HasExpandedFileTreeFolder())
                    {
                        ui.ForgeIconButton(
                            ForgeIcons.ArrowCollapseAll,
                            Loc.Instance["changes.picker.collapseAll"],
                            CollapseAllFileTreeCommand,
                            size: ForgeIconButtonSize.Medium,
                            tooltip: Loc.Instance["changes.picker.collapseAll"]);
                    }
                }
                else
                {
                    var allCollapsed = AreAllChangedFoldersCollapsed();
                    ui.ForgeIconButton(
                        allCollapsed ? ForgeIcons.ArrowMaximizeVertical : ForgeIcons.ArrowMinimizeVertical,
                        allCollapsed ? Loc.Instance["changes.picker.expandAll"] : Loc.Instance["changes.picker.collapseAll"],
                        ToggleFoldChangedTreeCommand,
                        size: ForgeIconButtonSize.Medium,
                        tooltip: allCollapsed ? Loc.Instance["changes.picker.expandAll"] : Loc.Instance["changes.picker.collapseAll"]);
                }
            }

            if (_rightFilesSubTabIndex == 0)
            {
                if (_gitOperation != GitOperationKind.None)
                {
                    RenderGitOperationBanner(ui, p);
                }

                RenderAllFilesTree(ui, p);
            }
            else
            {
                RenderChangedFilesTab(ui, p);
            }

            RenderGitDockSplitSection(ui, p);
            RenderGitFooterRow(ui, p);
        }
    }

    private string? FilesPanelError => _filesError ?? _gitSnapshotError;

    private void RenderFilesReadFailure(Ui<Command> ui, ForgePalette p, string error)
    {
        using (ui.Column().Grow().ItemsCenter().Justify(Justify.Center).Gap(8f).Pad(12f))
        {
            using (var retry = ui.Row(id: "files-read-failed", role: Role.Button, label: Loc.Instance["files.readFailedRetry"])
                .Height(24f)
                .Radius(ForgeMetrics.RadiusSm)
                .Pad(new Edges(8f, 0f, 8f, 0f))
                .HoverFill(p.SurfaceHover)
                .Cursor(PointerCursor.Pointer)
                .ItemsCenter()
                .OnClick(RetryLoadFilesCommand)
                .Tooltip(error))
            {
                ui.Text(Loc.Instance["files.readFailedRetry"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.StatusError);
            }
        }
    }

    private static void RenderFilesLoadingState(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column().Grow().ItemsCenter().Justify(Justify.Center).Gap(8f))
        {
            ui.Spinner().Size(18f);
            ui.Text(Loc.Instance["files.loading"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted);
        }
    }

    private void RenderAllFilesTree(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column().Grow().MinHeight(0f))
        {
            if (_fileTreeRoots.Count == 0 && FilesPanelError is { Length: > 0 } error)
            {
                RenderFilesReadFailure(ui, p, error);
                return;
            }

            if (_fileTreeRoots.Count == 0 && _filesLoading)
            {
                RenderFilesLoadingState(ui, p);
                return;
            }

            RebuildFileTreeIfDirty();
            if (_flattenedFileTree.Count == 0)
            {
                return;
            }

            var activeFile = ActiveCodeFileTab();
            using (var list = ui.Column()
                .Grow()
                .MinHeight(0f)
                .Pad(new Edges(8f, 8f, 8f, 8f))
                .Virtualize(_flattenedFileTree.Count, 26f)
                .Scrollbars(ForgeMetrics.ScrollBarSize, false))
            {
                var window = list.RowsOnScreen;
                for (var i = window.First; i < window.End; i++)
                {
                    var item = _flattenedFileTree[i];
                    var isSelected = activeFile is not null
                        && string.Equals(activeFile.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase);
                    ui.RenderForgeFileTreeRow(
                        item.RelativePath,
                        item,
                        isSelected,
                        ClickFileTreeNodeCommand(i),
                        onContextMenu: OpenPanelContextMenuCommand((int)PanelContextTarget.FileTreeNode, i));
                }
            }
        }
    }

    private void RenderChangedFilesTab(Ui<Command> ui, ForgePalette p)
    {
        // Scope picker + compare branch row (28px band, matches FilesToolView row 1)
        using (ui.Row()
            .FillWidth()
            .Height(ForgeMetrics.BandHeight)
            .Pad(new Edges(6f, 0f, 6f, 0f))
            .Gap(6f)
            .Fill(p.PanelBand)
            .BorderBottom(1f, p.Border)
            .ItemsCenter())
        {
            using (var scopeButton = ui.Row(id: "changes-scope-picker", role: Role.Button, label: _changedScopeLabelCache)
                .Height(24f)
                .MaxWidth(170f)
                .Pad(new Edges(6f, 0f, 6f, 0f))
                .Gap(5f)
                .Radius(ForgeMetrics.RadiusButton)
                .HoverFill(p.IconButtonHover)
                .PressedFill(p.IconButtonPressed)
                .Cursor(PointerCursor.Pointer)
                .ItemsCenter()
                .Tooltip(_changedScopeLabelCache)
                .OnClick(ToggleChangedScopeMenuCommand))
            {
                ui.Icon(ForgeIcons.BranchCompare).Size(14f).TextColor(p.TextPrimary).Decorative();
                ui.Text(_changedScopeLabelCache)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);
                ui.Icon(ForgeIcons.ChevronDown).Size(12f).TextColor(p.TextPrimary).Decorative();

                if (_changedScopeMenuOpen)
                {
                    RenderScopeFlyout(ui, p);
                }
            }

            ui.Spacer();

            using (var branchButton = ui.Row(id: "changes-branch-picker", role: Role.Button, label: _compareBranchLabelCache)
                .Height(24f)
                .MaxWidth(170f)
                .Pad(new Edges(6f, 0f, 6f, 0f))
                .Gap(5f)
                .Radius(ForgeMetrics.RadiusButton)
                .HoverFill(p.IconButtonHover)
                .PressedFill(p.IconButtonPressed)
                .Cursor(PointerCursor.Pointer)
                .ItemsCenter()
                .Tooltip(_compareBranchLabelCache)
                .OnClick(ToggleCompareBranchMenuCommand))
            {
                ui.Icon(ForgeIcons.Branch).Size(14f).TextColor(p.TextPrimary).Decorative();
                ui.Text(_compareBranchLabelCache)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);
                ui.Icon(ForgeIcons.ChevronDown).Size(12f).TextColor(p.TextPrimary).Decorative();

                if (_compareBranchMenuOpen)
                {
                    RenderBranchPickerFlyout(ui, p);
                }
            }
        }

        if (_gitOperation != GitOperationKind.None)
        {
            RenderGitOperationBanner(ui, p);
        }

        RebuildChangedTreeIfDirty();
        if (_changedTreeNodes.Count == 0 && FilesPanelError is { Length: > 0 } error)
        {
            RenderFilesReadFailure(ui, p, error);
        }
        else if (_changedTreeNodes.Count == 0 && (_filesLoading || _changedScopeLoading))
        {
            RenderFilesLoadingState(ui, p);
        }
        else
        {
            using (ui.Column().Grow().MinHeight(0f))
            {
                if (_changedTreeNodes.Count > 0)
                {
                    using (var list = ui.Column(id: ChangedTreeListId)
                        .Grow()
                        .MinHeight(0f)
                        .Pad(new Edges(8f, 8f, 8f, 8f))
                        .Virtualize(_changedTreeNodes.Count, 26f)
                        .Scrollbars(ForgeMetrics.ScrollBarSize, false))
                    {
                        var window = list.RowsOnScreen;
                        for (var i = window.First; i < window.End; i++)
                        {
                            var node = _changedTreeNodes[i];
                            var isCollapsed = node.IsDirectory && node.IsCollapsed;
                            var isSelected = !node.IsDirectory && node.FileIndex == _selectedChangedFileIndex;
                            ui.RenderForgeChangedTreeRow(
                                node.Key,
                                node,
                                isCollapsed,
                                isSelected,
                                ClickChangedTreeNodeCommand(i),
                                onContextMenu: OpenPanelContextMenuCommand((int)PanelContextTarget.ChangedTreeNode, i),
                                onDoubleClick: node.IsDirectory ? null : ChangedNodeOpenCodeCommand(i),
                                onTogglePick: ToggleChangedTreeNodePickCommand(i),
                                onExtendPick: ExtendChangedTreeNodePickCommand(i));
                        }
                    }
                }
            }
        }
    }

    private static string FormatRelativeAge(DateTimeOffset at)
    {
        var elapsed = DateTimeOffset.Now - at;
        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return Loc.Instance["changes.picker.ago.now"];
        }

        if (elapsed < TimeSpan.FromHours(1))
        {
            return ((long)elapsed.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " 分钟前";
        }

        if (elapsed < TimeSpan.FromDays(1))
        {
            return ((long)elapsed.TotalHours).ToString(CultureInfo.InvariantCulture) + " 小时前";
        }

        var days = (long)elapsed.TotalDays;
        if (days < 30)
        {
            return days.ToString(CultureInfo.InvariantCulture) + " 天前";
        }

        return days < 365
            ? (days / 30).ToString(CultureInfo.InvariantCulture) + " 个月前"
            : (days / 365).ToString(CultureInfo.InvariantCulture) + " 年前";
    }

    private static string FormatTurnTitle(int listIndex, DateTimeOffset startedAt) =>
        listIndex == 0
            ? Loc.Instance["changes.picker.latestTurn"]
            : Loc.Instance.Format(
                "changes.picker.turnTitle",
                startedAt.ToLocalTime().ToString(
                    Loc.Instance["automations.settings.editor.timesHint"],
                    CultureInfo.InvariantCulture));

    private static string FormatTurnSubtitle(ForgeGitTurnOption turn)
    {
        var age = FormatRelativeAge(turn.StartedAt);
        return turn.FileCount is { } count
            ? InspectorStrings.ChangesSummaryFiles(count) + " · " + age
            : age;
    }

    private static string FormatCommitSubtitle(ForgeGitCommitOption commit) =>
        commit.ShortSha + " · " + FormatRelativeAge(commit.AuthorDate);

    private static void RenderScopeMenuRow(
        Ui<Command> ui,
        ForgePalette p,
        ElementId id,
        string label,
        string? subtitle,
        bool isSelected,
        bool disabled,
        bool showBotIcon,
        Command onClick)
    {
        var row = ui.Row(id: id, role: Role.MenuItem, label: label)
            .FillWidth()
            .MinHeight(ForgeMetrics.MenuRowMinHeight)
            .Pad(new Edges(8f, 3f, 8f, 3f))
            .Gap(8f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(isSelected ? p.SurfaceSelected : ColorF.Transparent)
            .ItemsCenter();
        if (disabled)
        {
            row.Disabled(true).Opacity(0.45f).Cursor(PointerCursor.Default);
        }
        else
        {
            row.HoverFill(isSelected ? p.SurfaceSelectedStrong : p.SurfaceHover)
                .PressedFill(p.IconButtonHover)
                .Cursor(PointerCursor.Pointer)
                .OnClick(onClick);
        }

        using (row)
        {
            using (ui.Row().Width(18f).KeepSize().ItemsCenter().Justify(Justify.Center))
            {
                if (isSelected)
                {
                    ui.Icon(ForgeIcons.Check).Size(14f).TextColor(p.BrandAction).Decorative();
                }
            }

            if (showBotIcon)
            {
                using (ui.Row().Width(18f).KeepSize().ItemsCenter().Justify(Justify.Start))
                {
                    ui.Icon(ForgeIcons.Bot).Size(14f).TextColor(p.TextMuted).Decorative();
                }
            }

            if (string.IsNullOrEmpty(subtitle))
            {
                ui.Text(label)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(disabled ? p.TextDisabled : p.TextPrimary)
                    .Ellipsis()
                    .Grow();
            }
            else
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(1f))
                {
                    ui.Text(label)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(disabled ? p.TextDisabled : p.TextPrimary)
                        .Ellipsis();
                    ui.Text(subtitle)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Ellipsis();
                }
            }
        }
    }

    private void RenderScopeFlyout(Ui<Command> ui, ForgePalette p)
    {
        using (ui.ForgeFlyout(DismissChangedScopeMenuCommand, placement: PopupPlacement.Below, minWidth: 250f, maxWidth: 340f, id: "changes_scope_flyout", itemGap: 0f))
        {
            RenderScopeMenuRow(
                ui,
                p,
                0,
                Loc.Instance["changes.all"],
                subtitle: null,
                isSelected: _changedScopeMode == ChangedScopeMode.AllChanges,
                disabled: false,
                showBotIcon: false,
                SelectAllChangesScopeCommand);

            var hasUncommitted = !_gitHasRepository || _uncommittedChangedFiles.Count > 0;
            RenderScopeMenuRow(
                ui,
                p,
                1,
                hasUncommitted ? Loc.Instance["changes.uncommitted"] : Loc.Instance["changes.picker.uncommittedNone"],
                subtitle: null,
                isSelected: _changedScopeMode == ChangedScopeMode.Uncommitted,
                disabled: !hasUncommitted,
                showBotIcon: false,
                SelectUncommittedScopeCommand);

            if (_gitTurns.Count > 0)
            {
                var latest = _gitTurns[0];
                RenderScopeMenuRow(
                    ui,
                    p,
                    2,
                    _scopeLatestTurnLabel,
                    subtitle: null,
                    isSelected: _changedScopeMode == ChangedScopeMode.LatestTurn && _selectedTurn == latest.Turn,
                    disabled: false,
                    showBotIcon: true,
                    SelectLatestTurnScopeCommand);
            }

            ui.ForgeMenuDivider();
            ui.ForgeMenuGroupHeader(Loc.Instance["changes.picker.turns"]);
            if (_gitTurns.Count == 0)
            {
                ui.Text(Loc.Instance["changes.turns.none"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Wrap()
                    .Pad(new Edges(8f, 4f, 8f, 4f));
            }
            else
            {
                for (var i = 0; i < _gitTurns.Count; i++)
                {
                    var turn = _gitTurns[i];
                    RenderScopeMenuRow(
                        ui,
                        p,
                        1000 + i,
                        _gitTurnTitles[i],
                        _gitTurnSubtitles[i],
                        _changedScopeMode == ChangedScopeMode.LatestTurn && _selectedTurn == turn.Turn,
                        disabled: false,
                        showBotIcon: true,
                        SelectTurnScopeCommand(i));
                }
            }

            ui.ForgeMenuDivider();
            ui.ForgeMenuGroupHeader(Loc.Instance["changes.picker.commits"]);
            if (_gitCommits.Count == 0)
            {
                ui.Text(Loc.Instance["changes.picker.noCommits"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Wrap()
                    .Pad(new Edges(8f, 4f, 8f, 4f));
            }
            else
            {
                for (var i = 0; i < _gitCommits.Count; i++)
                {
                    var commit = _gitCommits[i];
                    RenderScopeMenuRow(
                        ui,
                        p,
                        2000 + i,
                        commit.Subject,
                        _gitCommitSubtitles[i],
                        _changedScopeMode == ChangedScopeMode.Commit
                            && string.Equals(_selectedCommitSha, commit.Sha, StringComparison.Ordinal),
                        disabled: false,
                        showBotIcon: false,
                        SelectCommitScopeCommand(i));
                }
            }
        }
    }

    private void RenderBranchPickerFlyout(Ui<Command> ui, ForgePalette p)
    {
        if (_branchFlyoutFilterDirty)
        {
            _visibleBranchRemotes.Clear();
            _branchFlyoutHasRemote = false;
            _branchFlyoutHasLocal = false;
            for (var i = 0; i < _gitBranches.Count; i++)
            {
                var branch = _gitBranches[i];
                if (!BranchMatchesSearch(branch))
                {
                    continue;
                }

                if (branch.IsRemote)
                {
                    _branchFlyoutHasRemote = true;
                    var remote = BranchRemoteNameCached(branch);
                    if (!_visibleBranchRemotes.Contains(remote))
                    {
                        _visibleBranchRemotes.Add(remote);
                    }
                }
                else
                {
                    _branchFlyoutHasLocal = true;
                }
            }

            _visibleBranchRemotes.Sort(StringComparer.Ordinal);
            _branchFlyoutFilterDirty = false;
        }

        var hasRemote = _branchFlyoutHasRemote;
        var hasLocal = _branchFlyoutHasLocal;
        var hasAny = _gitBranches.Count > 0;
        using (ui.ForgeFlyout(DismissCompareBranchMenuCommand, placement: PopupPlacement.BelowEnd, minWidth: 260f, maxWidth: 340f, id: "changes_branch_flyout", itemGap: 0f))
        {
            using (ui.Row().FillWidth().MinHeight(28f).ItemsCenter())
            {
                ui.Text(Loc.Instance["changes.compareBranch.placeholder"])
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .UiBold()
                    .TextColor(p.TextPrimary)
                    .Pad(new Edges(8f, 6f, 8f, 2f))
                    .Grow();
                ui.ForgeIconButton(
                    ForgeIcons.Refresh,
                    Loc.Instance["changes.picker.reload"],
                    ReloadBranchesCommand,
                    size: ForgeIconButtonSize.Large,
                    tooltip: Loc.Instance["changes.picker.reload"],
                    id: "changes-branch-reload");
            }

            RenderedTextInputs.Editor<Command>("changes-branch-search", _branchSearchEditor, onChange: BranchSearchChangedCommand);
            ui.TextField(_branchSearchEditor, Loc.Instance["changes.picker.search"], id: "changes-branch-search", label: Loc.Instance["changes.picker.search.name"])
                .FillWidth()
                .Height(26f)
                .FontSize(ForgeMetrics.FontSizeSm)
                .TextColor(p.TextPrimary)
                .OnChange(BranchSearchChangedCommand)
                .OnContextMenuCommand(ForgeTextContextMenu.EditableCommand(
                    _branchSearchEditor,
                    "changes-branch-search",
                    editable: true,
                    onChange: BranchSearchChangedCommand));

            using (ui.Column().FillWidth().MaxHeight(360f).Gap(0f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
            {
                if (hasAny && !hasRemote && !hasLocal)
                {
                    ui.Text(Loc.Instance["changes.picker.noMatch"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Wrap()
                        .Pad(new Edges(8f, 4f, 8f, 4f));
                }
                else if (!hasAny)
                {
                    ui.Text(Loc.Instance["changes.compareBranch.none"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Wrap()
                        .Pad(new Edges(8f, 4f, 8f, 4f));
                }

                if (hasRemote)
                {
                    ui.ForgeMenuGroupHeader(Loc.Instance["changes.picker.remote"]);
                    for (var r = 0; r < _visibleBranchRemotes.Count; r++)
                    {
                        var remote = _visibleBranchRemotes[r];
                        ui.Text(remote)
                            .Id(1000 + r)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextSecondary)
                            .Pad(new Edges(8f, 4f, 8f, 0f));
                        for (var i = 0; i < _gitBranches.Count; i++)
                        {
                            var branch = _gitBranches[i];
                            if (!branch.IsRemote || !BranchMatchesSearch(branch)
                                || !string.Equals(BranchRemoteNameCached(branch), remote, StringComparison.Ordinal))
                            {
                                continue;
                            }

                            RenderBranchMenuRow(ui, p, 3000 + i, branch);
                        }
                    }

                    ui.Box().FillWidth().Height(1f).Fill(p.DividerSubtle);
                }

                if (hasLocal)
                {
                    ui.ForgeMenuGroupHeader(Loc.Instance["changes.picker.local"]);
                    for (var i = 0; i < _gitBranches.Count; i++)
                    {
                        var branch = _gitBranches[i];
                        if (branch.IsRemote || !BranchMatchesSearch(branch))
                        {
                            continue;
                        }

                        RenderBranchMenuRow(ui, p, 3000 + i, branch);
                    }
                }
            }
        }
    }

    private void RenderBranchMenuRow(Ui<Command> ui, ForgePalette p, ElementId id, ForgeGitBranchInfo branch)
    {
        var isSelected = string.Equals(branch.RefName, _compareBranchRef, StringComparison.Ordinal);
        using (ui.Row(id: id, role: Role.MenuItem, label: branch.Name)
            .FillWidth()
            .MinHeight(ForgeMetrics.MenuRowMinHeight)
            .Pad(new Edges(8f, 3f, 8f, 3f))
            .Gap(8f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(isSelected ? p.SurfaceSelected : ColorF.Transparent)
            .HoverFill(isSelected ? p.SurfaceSelectedStrong : p.SurfaceHover)
            .PressedFill(p.IconButtonHover)
            .Cursor(PointerCursor.Pointer)
            .ItemsCenter()
            .OnClick(SelectCompareBranchCommand(branch.RefName)))
        {
            using (ui.Row().Width(18f).KeepSize().ItemsCenter().Justify(Justify.Center))
            {
                if (isSelected)
                {
                    ui.Icon(ForgeIcons.Check).Size(14f).TextColor(p.BrandAction).Decorative();
                }
            }

            using (ui.Row().Width(18f).KeepSize().ItemsCenter().Justify(Justify.Start))
            {
                ui.Icon(ForgeIcons.Branch).Size(14f).TextColor(p.TextMuted).Decorative();
            }

            ui.Text(BranchShortNameCached(branch))
                .FontSize(ForgeMetrics.FontSizeBase)
                .TextColor(p.TextPrimary)
                .Ellipsis()
                .Grow()
                .MinWidth(0f);

            if (branch.IsDefault)
            {
                ui.Text(Loc.Instance["changes.picker.default"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Pad(new Edges(10f, 0f, 0f, 0f));
            }
        }
    }

    private void RenderGitOperationBanner(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Column()
            .FillWidth()
            .Pad(new Edges(6f, 4f, 6f, 6f))
            .Gap(4f)
            .Fill(p.ErrorBubble)
            .BorderStart(2f, p.StatusError))
        {
            using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
            {
                ui.Text(_gitOperationTitle)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .UiBold()
                    .TextColor(p.StatusError)
                    .Grow()
                    .Ellipsis();
                ui.ForgeButton(Loc.Instance["git.button.continue"], ContinueGitOperationCommand, ForgeButtonTier.Flat, size: ForgeButtonSize.Compact);
                ui.ForgeButton(Loc.Instance["git.button.abort"], AbortGitOperationCommand, ForgeButtonTier.Flat, size: ForgeButtonSize.Compact);
            }

            for (var i = 0; i < _gitConflictedPaths.Count; i++)
            {
                var path = _gitConflictedPaths[i];
                using (ui.Row(id: i, role: Role.Button, label: path)
                    .FillWidth()
                    .Height(24f)
                    .PadX(0f)
                    .Cursor(PointerCursor.Pointer)
                    .ItemsCenter()
                    .Tooltip(path)
                    .OnClick(OpenConflictedFileCommand(path)))
                {
                    ui.Text(path)
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextSecondary)
                        .Ellipsis()
                        .Grow()
                        .MinWidth(0f);
                }
            }
        }
    }

    private string _gitFetchTooltipCache = Loc.Instance["git.row.fetchHint"];
    private string _gitPullTooltipCache = "拉取：按仅快进并入 没有上游";
    private string _gitPushTooltipCache = Loc.Instance["git.ship.noRemote"];
    private string _gitBranchTooltipCache = "分支 main";
    private string _gitRowAutomationName = "分支 main，上游 没有上游，领先 0，落后 0";
    private string _gitPullStrategyLabel = Loc.Instance["git.settings.pullStrategy.ffOnly"];
    private string _gitAheadBadgeCache = "0";
    private string _gitBehindBadgeCache = "0";
    private string _gitMergeLocalLabelCache = "在本地合并到 main";
    private string _gitOnBranchReasonCache = "当前就在 main 上";
    private string _gitPartialStashLabelCache = string.Empty;
    private string _gitPartialDiscardLabelCache = string.Empty;
    private int _gitPartialScopeCountCache = -1;

    private void RefreshGitTooltipPreferences()
    {
        if (_backend is null)
        {
            _gitPullStrategyLabel = Loc.Instance["git.settings.pullStrategy.ffOnly"];
            return;
        }

        var prefs = ForgeSettingsStore.LoadPreferencesSnapshot(_backend.Paths.SettingsPath);
        _gitPullStrategyLabel = prefs.GitPullStrategy switch
        {
            "rebase" => Loc.Instance["git.settings.pullStrategy.rebase"],
            "merge" => Loc.Instance["git.settings.pullStrategy.merge"],
            _ => Loc.Instance["git.settings.pullStrategy.ffOnly"],
        };
    }

    private void RefreshGitTextCaches()
    {
        var upstream = _gitHasUpstream && _gitUpstreamText.Length > 0 ? _gitUpstreamText : Loc.Instance["git.state.noUpstream"];
        _gitPullTooltipCache = _gitBehindCount > 0
            ? "拉取：按" + _gitPullStrategyLabel + "并入 " + upstream + "（落后 " + _gitBehindCount.ToString(CultureInfo.InvariantCulture) + " 个提交）"
            : "拉取：按" + _gitPullStrategyLabel + "并入 " + upstream;
        _gitPushTooltipCache = _gitIsDetached
            ? Loc.Instance["git.push.detached"]
            : !_gitHasRemote
                ? Loc.Instance["git.ship.noRemote"]
                : _gitHasUpstream
                    ? "推送：把 " + _gitAheadCount.ToString(CultureInfo.InvariantCulture) + " 个提交推到同名远端分支 " + _activeGitBranch
                    : "推送：首次推送会创建同名远端分支 " + _activeGitBranch + " 并设为上游";
        var head = _gitHeadShort.Length > 0 ? _gitHeadShort : "-";
        _gitBranchTooltipCache = "分支 " + _activeGitBranch + " · 推送到同名远端分支 " + _activeGitBranch
            + " · 上游 " + upstream + " · HEAD " + head;
        _gitRowAutomationName = "分支 " + _activeGitBranch + "，上游 " + upstream
            + "，领先 " + _gitAheadCount.ToString(CultureInfo.InvariantCulture)
            + "，落后 " + _gitBehindCount.ToString(CultureInfo.InvariantCulture);
        _gitAheadBadgeCache = _gitAheadCount > 99 ? "99+" : _gitAheadCount.ToString(CultureInfo.InvariantCulture);
        _gitBehindBadgeCache = _gitBehindCount > 99 ? "99+" : _gitBehindCount.ToString(CultureInfo.InvariantCulture);
        _gitMergeLocalLabelCache = "在本地合并到 " + _gitDefaultBranch;
        _gitOnBranchReasonCache = "当前就在 " + _gitDefaultBranch + " 上";
    }

    internal int GitBranchCountForTest => _gitBranches.Count;

    internal int GitCommitOptionCountForTest => _gitCommits.Count;

    internal void SetChangedScopeMenuOpenForTest(bool open)
    {
        _changedScopeMenuOpen = open;
        if (open)
        {
            _compareBranchMenuOpen = false;
            RefreshScopePickerData();
        }

        Invalidate();
    }

    internal void SetCompareBranchMenuOpenForTest(bool open)
    {
        _compareBranchMenuOpen = open;
        if (open)
        {
            _changedScopeMenuOpen = false;
            _branchSearchText = string.Empty;
            _branchSearchQuery = string.Empty;
            _branchFlyoutFilterDirty = true;
            _branchSearchEditor.SetText(string.Empty);
        }

        Invalidate();
    }

    private string PartialStashLabel(bool partial, int count)
    {
        if (!partial)
        {
            return Loc.Instance["git.dock.stash"];
        }

        if (count != _gitPartialScopeCountCache)
        {
            _gitPartialScopeCountCache = count;
            _gitPartialStashLabelCache = string.Create(CultureInfo.InvariantCulture, $"储藏所选 {count} 个");
            _gitPartialDiscardLabelCache = string.Create(CultureInfo.InvariantCulture, $"丢弃所选 {count} 个…");
        }

        return _gitPartialStashLabelCache;
    }

    private string PartialDiscardLabel(bool partial, int count)
    {
        if (!partial)
        {
            return Loc.Instance["git.dock.discard"];
        }

        if (count != _gitPartialScopeCountCache)
        {
            _gitPartialScopeCountCache = count;
            _gitPartialStashLabelCache = string.Create(CultureInfo.InvariantCulture, $"储藏所选 {count} 个");
            _gitPartialDiscardLabelCache = string.Create(CultureInfo.InvariantCulture, $"丢弃所选 {count} 个…");
        }

        return _gitPartialDiscardLabelCache;
    }

    private void RenderGitFooterRow(Ui<Command> ui, ForgePalette p)
    {
        if (!_gitHasRepository)
        {
            return;
        }

        using (ui.Row(id: "git-status-row", role: Role.Group, label: _gitRowAutomationName)
            .FillWidth()
            .Height(28f)
            .Pad(new Edges(8f, 0f, 4f, 0f))
            .Gap(ForgeMetrics.IconButtonGapMedium)
            .Fill(p.PanelBand)
            .BorderTop(1f, p.Border)
            .ItemsCenter()
            .Tooltip(_gitBranchTooltipCache))
        {
            ui.Icon(ForgeIcons.Branch).Size(14f).TextColor(p.BrandAction).Decorative();
            ui.Box().Width(5f).Height(1f).KeepSize();
            ui.Text(_activeGitBranch)
                .Font(ForgeFonts.Code)
                .FontSize(ForgeMetrics.FontSizeBase)
                .TextColor(p.TextPrimary)
                .Ellipsis()
                .Grow()
                .MinWidth(0f);

            var canFetch = CanGitFetchRow();
            using (var fetchBtn = ui.Row(id: "git-fetch", role: Role.Button, label: _gitFetchTooltipCache)
                .Size(ForgeMetrics.IconButtonBoxMedium)
                .Radius(ForgeMetrics.RadiusSm)
                .ItemsCenter()
                .Justify(Justify.Center)
                .Tooltip(_gitFetchTooltipCache))
            {
                if (canFetch)
                {
                    fetchBtn.HoverFill(p.IconButtonHover).PressedFill(p.IconButtonPressed).Cursor(PointerCursor.Pointer).OnClick(GitFetchActionCommand);
                }
                else
                {
                    fetchBtn.Opacity(0.45f);
                }

                if (_gitDockRunning && _gitRunningVerb == GitRunningVerb.Fetch)
                {
                    ui.Box().Size(6f).Radius(3f).Fill(p.BrandAction);
                }
                else
                {
                    ui.Icon(ForgeIcons.GitFetch).Size(ForgeMetrics.IconButtonGlyphMedium).TextColor(p.TextSecondary).Decorative();
                }
            }

            if (CanWriteGitSession)
            {
            var canPull = CanGitPullRow();
            using (var pullBtn = ui.Row(id: "git-pull", role: Role.Button, label: _gitPullTooltipCache)
                .Size(ForgeMetrics.IconButtonBoxMedium)
                .Radius(ForgeMetrics.RadiusSm)
                .ItemsCenter()
                .Justify(Justify.Center)
                .Tooltip(_gitPullTooltipCache))
            {
                if (canPull)
                {
                    pullBtn.HoverFill(p.IconButtonHover).PressedFill(p.IconButtonPressed).Cursor(PointerCursor.Pointer).OnClick(GitPullActionCommand);
                }
                else
                {
                    pullBtn.Opacity(0.45f);
                }

                if (_gitDockRunning && _gitRunningVerb == GitRunningVerb.Pull)
                {
                    ui.Box().Size(6f).Radius(3f).Fill(p.BrandAction);
                }
                else
                {
                    ui.Icon(ForgeIcons.GitPull).Size(ForgeMetrics.IconButtonGlyphMedium).TextColor(p.TextSecondary).Decorative();
                }
            }

            if (_gitBehindCount > 0)
            {
                ui.Text(_gitBehindBadgeCache)
                    .FontSize(10f)
                    .TextColor(canPull ? p.StatusWarning : p.TextMuted);
            }

            var canPush = CanGitPushRow();
            using (var pushBtn = ui.Row(id: "git-push", role: Role.Button, label: _gitPushTooltipCache)
                .Size(ForgeMetrics.IconButtonBoxMedium)
                .Radius(ForgeMetrics.RadiusSm)
                .ItemsCenter()
                .Justify(Justify.Center)
                .Tooltip(_gitPushTooltipCache))
            {
                if (canPush)
                {
                    pushBtn.HoverFill(p.IconButtonHover).PressedFill(p.IconButtonPressed).Cursor(PointerCursor.Pointer).OnClick(GitPushActionCommand);
                }
                else
                {
                    pushBtn.Opacity(0.45f);
                }

                if (_gitDockRunning && _gitRunningVerb == GitRunningVerb.Push)
                {
                    ui.Box().Size(6f).Radius(3f).Fill(p.BrandAction);
                }
                else
                {
                    ui.Icon(ForgeIcons.GitPush).Size(ForgeMetrics.IconButtonGlyphMedium).TextColor(p.TextSecondary).Decorative();
                }
            }

            if (_gitAheadCount > 0)
            {
                ui.Text(_gitAheadBadgeCache)
                    .FontSize(10f)
                    .TextColor(canPush ? p.BrandAction : p.TextMuted);
            }
            }
        }
    }
}
