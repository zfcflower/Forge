using Avalonia.Media;
using Forge.App.Localization;

namespace Forge.App.ViewModels;

/// <summary>
/// One row of the 已改动 tree: a (possibly compacted) folder or a changed file. A chain of folders that each hold exactly
/// one folder is one row named <c>a/b/c</c>; the row's <see cref="Path"/> is its deepest folder. Nodes are built eagerly
/// from the (small) change set, so expanding is only splicing rows in or out of the flat list.
/// </summary>
internal sealed class ChangedTreeNodeViewModel : ObservableObject, IFlatTreeNode<ChangedTreeNodeViewModel>
{
    private readonly Action<ChangedTreeNodeViewModel> expansionChanged;
    private readonly Action<FileDiffViewModel> open;
    private readonly ChangedTreeNodeViewModel? parent;
    private List<ChangedTreeNodeViewModel>? children;
    private RelayCommand? toggleCommand;
    private readonly string? key;
    private readonly string addedText;
    private readonly string removedText;
    private string aggregateAddedText = string.Empty;
    private string aggregateRemovedText = string.Empty;
    private int guideMask;
    private bool isExpanded;
    private bool isSelectedFile;
    private bool isPicked;
    private int aggregateAdded;
    private int aggregateRemoved;

    public ChangedTreeNodeViewModel(
        string name,
        string path,
        FileDiffViewModel? file,
        int depth,
        ChangedTreeNodeViewModel? parent,
        bool expanded,
        Action<ChangedTreeNodeViewModel> expansionChanged,
        Action<FileDiffViewModel> open)
    {
        Name = name;
        Path = path;
        File = file;
        Depth = depth;
        this.parent = parent;
        isExpanded = expanded;
        this.expansionChanged = expansionChanged;
        this.open = open;
        guideMask = parent is null ? 0 : parent.guideMask | (parent.isExpanded && parent.Depth < 31 ? 1 << parent.Depth : 0);
        if (file is not null)
        {
            var rawPath = file.Diff.Path;
            key = rawPath.Contains('\\') ? rawPath.Replace('\\', '/') : rawPath;
            if (file.IsBinary)
            {
                addedText = string.Empty;
                removedText = string.Empty;
            }
            else
            {
                addedText = FormatSigned('+', file.Added);
                removedText = FormatSigned('−', file.Removed);
            }

            // The row's own view of the mark, so its name can dim without the template reaching through a null File on a folder
            // row (the warning the eye's binding already had to be reworked for). The tree unhooks these on rebuild.
            file.PropertyChanged += OnFilePropertyChanged;
        }
        else
        {
            addedText = string.Empty;
            removedText = string.Empty;
        }
    }

    private static readonly string[] SmallAddedCache = BuildSmallSignedCache('+');
    private static readonly string[] SmallRemovedCache = BuildSmallSignedCache('−');

    private static string[] BuildSmallSignedCache(char sign)
    {
        var cache = new string[64];
        for (var i = 0; i < cache.Length; i++)
        {
            cache[i] = sign + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return cache;
    }

    private static string FormatSigned(char sign, int value)
    {
        if ((uint)value < 64u)
        {
            if (sign == '+')
            {
                return SmallAddedCache[value];
            }

            if (sign == '−')
            {
                return SmallRemovedCache[value];
            }
        }

        Span<char> buffer = stackalloc char[16];
        buffer[0] = sign;
        value.TryFormat(buffer[1..], out var written, provider: System.Globalization.CultureInfo.InvariantCulture);
        return new string(buffer[..(written + 1)]);
    }

    /// <summary>The folder chain (<c>src/Forge.App/Composition</c>) or the file name.</summary>
    public string Name { get; }

    /// <summary>The repository-relative path: the file, or the deepest folder of the chain.</summary>
    public string Path { get; }

    public FileDiffViewModel? File { get; }

    public bool IsDirectory => File is null;

    public int Depth { get; }

    public IReadOnlyList<ChangedTreeNodeViewModel> Children => (IReadOnlyList<ChangedTreeNodeViewModel>?)children ?? [];

    /// <summary>Bitmask of expanded ancestor folders, rendered by <see cref="Views.IndentGuideControl"/>.</summary>
    public int GuideMask => guideMask;

    public RelayCommand ToggleCommand => toggleCommand ??= new RelayCommand(() =>
    {
        if (File is null)
        {
            IsExpanded = !IsExpanded;
        }
        else
        {
            open(File);
        }
    });

    public bool ChevronRotated => isExpanded;

    public Geometry Icon => IsDirectory ? (isExpanded ? TreeIcons.FolderOpen : TreeIcons.Folder) : TreeIcons.File;

    /// <summary>The file's repository-relative path (what git status and the dock call it), or null for a folder.</summary>
    public string? Key => key;

    /// <summary>
    /// The status letter at the row's right edge, the diff's own one (A added, M modified, D deleted, R renamed,
    /// C copied). An untracked file is an added one: the diff of it is a synthetic add, so it reads A too. A folder
    /// has none.
    /// </summary>
    public string StatusLetter => File?.Badge ?? string.Empty;

    public bool IsStatusAdded => StatusLetter == "A";

    public bool IsStatusModified => StatusLetter == "M";

    public bool IsStatusDeleted => StatusLetter == "D";

    public bool IsStatusRenamed => StatusLetter is "R" or "C";

    /// <summary>A file that is new to the repository: its name is drawn in the "added" green.</summary>
    public bool IsAdded => StatusLetter == "A";

    /// <summary>"+3" / "−2" are shown for text files; a binary file shows only its status letter.</summary>
    public bool ShowCounts => File is { IsBinary: false };

    /// <summary>
    /// A folder only states its size while it is folded: what a folder holds is then the reader's
    /// only hint about it, and once it is open its own rows say the same thing file by file.
    /// </summary>
    public bool ShowsAggregate => IsDirectory && !isExpanded;

    /// <summary>
    /// What the files below this folder add and remove in total, added lines first. A binary file counts as zero: it has no
    /// line counts to sum, and the row for it says only its status letter.
    /// </summary>
    public int AggregateAdded => aggregateAdded;

    public int AggregateRemoved => aggregateRemoved;

    public string AggregateAddedText => aggregateAddedText;

    public string AggregateRemovedText => aggregateRemovedText;

    /// <summary>
    /// What this folder adds and removes in total, written once while the tree is built: the row is bound per visible folder, so
    /// the sum must not be a walk of the subtree on every read.
    /// </summary>
    internal void SetAggregate(int added, int removed)
    {
        aggregateAdded = added;
        aggregateRemoved = removed;
        aggregateAddedText = (uint)added < 1000u ? FormatSigned('+', added) : "+" + TextFormat.Number(added);
        aggregateRemovedText = (uint)removed < 1000u ? FormatSigned('−', removed) : "−" + TextFormat.Number(removed);
    }

    /// <summary>The files of this row: itself for a file, every file below it for a folder.</summary>
    public IEnumerable<ChangedTreeNodeViewModel> Files()
    {
        var collected = new List<ChangedTreeNodeViewModel>();
        CollectFiles(collected);
        return collected;
    }

    internal void CollectFiles(List<ChangedTreeNodeViewModel> target)
    {
        if (File is not null)
        {
            target.Add(this);
            return;
        }

        if (children is null)
        {
            return;
        }

        for (var i = 0; i < children.Count; i++)
        {
            children[i].CollectFiles(target);
        }
    }

    internal bool HasAnyFile()
    {
        if (File is not null)
        {
            return true;
        }

        if (children is null)
        {
            return false;
        }

        for (var i = 0; i < children.Count; i++)
        {
            if (children[i].HasAnyFile())
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>In the commit scope: a file the user picked, or a folder whose files are all picked.</summary>
    public bool IsPicked
    {
        get => isPicked;
        internal set
        {
            if (Set(ref isPicked, value))
            {
                OnPropertyChanged(nameof(PickedStatus));
            }
        }
    }

    /// <summary>What assistive technology hears about the pick: the colour of a picked row is not read out.</summary>
    public string PickedStatus => isPicked ? Forge.App.Localization.GitStrings.GitDockRowPicked : string.Empty;

    public string AddedText => addedText;

    public string RemovedText => removedText;

    public string? ToolTip => File?.Description;

    /// <summary>True for a file the reader marked 已查看: its name goes quiet.</summary>
    public bool IsViewedFile => File is { IsViewed: true };

    /// <summary>True for the file the changes document currently shows.</summary>
    public bool IsSelectedFile
    {
        get => isSelectedFile;
        internal set => Set(ref isSelectedFile, value);
    }

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (!IsDirectory || !Set(ref isExpanded, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ChevronRotated));
            OnPropertyChanged(nameof(Icon));
            OnPropertyChanged(nameof(ShowsAggregate));
            if (children is not null)
            {
                for (var i = 0; i < children.Count; i++)
                {
                    children[i].RefreshGuideMask();
                }
            }

            expansionChanged(this);
        }
    }

    internal void AddChild(ChangedTreeNodeViewModel child) => (children ??= []).Add(child);

    /// <summary>
    /// Unhooks this row from its file. A rebuild replaces every row, and the file outlives it: without this the file's
    /// notification list would keep every row that ever showed it alive.
    /// </summary>
    internal void Detach()
    {
        if (File is not null)
        {
            File.PropertyChanged -= OnFilePropertyChanged;
        }
    }

    private void OnFilePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(FileDiffViewModel.IsViewed), StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(IsViewedFile));
        }
    }

    /// <summary>The row this one hangs under: null for a top-level row. What a reveal walks to open the way to a file.</summary>
    internal ChangedTreeNodeViewModel? Parent => parent;

    private void RefreshGuideMask()
    {
        var next = parent is null ? 0 : parent.guideMask | (parent.isExpanded && parent.Depth < 31 ? 1 << parent.Depth : 0);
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

/// <summary>
/// The changed files as a tree shown through one flat, virtualized row list. Folders sort before files, both by name;
/// single-folder chains are compacted. The folded set survives a rebuild (a new diff of the same scope keeps what the
/// reader folded), and "collapse all / expand all" rebuilds the rows in one step.
/// </summary>
internal sealed class ChangedFileTree
{
    private readonly FlatTree<ChangedTreeNodeViewModel> tree = new();
    private readonly HashSet<string> collapsed = new(StringComparer.Ordinal);
    private readonly Action<FileDiffViewModel> open;
    private IReadOnlyList<FileDiffViewModel> files = [];
    private List<ChangedTreeNodeViewModel> roots = [];
    private FileDiffViewModel? selected;
    private readonly HashSet<string> picked = new(StringComparer.Ordinal);
    private ChangedTreeNodeViewModel? anchor;

    public ChangedFileTree(Action<FileDiffViewModel> open)
    {
        this.open = open;
    }

    public RangeObservableCollection<ChangedTreeNodeViewModel> Rows => tree.Rows;

    public IReadOnlyList<ChangedTreeNodeViewModel> Roots => roots;

    /// <summary>True when every folder is folded (and there is at least one folder): the toggle then offers "expand all".</summary>
    public bool IsAllCollapsed
    {
        get
        {
            var any = false;
            return CheckAllCollapsed(roots, ref any) && any;
        }
    }

    public bool HasFolders => AnyFolder(roots);

    private static bool CheckAllCollapsed(IReadOnlyList<ChangedTreeNodeViewModel> nodes, ref bool any)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsDirectory)
            {
                if (node.IsExpanded)
                {
                    return false;
                }

                any = true;
                if (!CheckAllCollapsed(node.Children, ref any))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool AnyFolder(IReadOnlyList<ChangedTreeNodeViewModel> nodes)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].IsDirectory)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Replaces the tree with the one of <paramref name="changed"/>, keeping the folded folders.</summary>
    public void Replace(IReadOnlyList<FileDiffViewModel> changed)
    {
        files = changed;
        Rebuild(refreshPicks: true);
    }

    /// <summary>Replaces the tree and prunes stale picks in one pass (avoids running <see cref="RefreshPicked"/> twice).</summary>
    public void ReplaceAndPrune(IReadOnlyList<FileDiffViewModel> changed, bool allowed)
    {
        files = changed;
        Rebuild(refreshPicks: false);
        Prune(allowed);
    }

    /// <summary>Folds or unfolds every folder.</summary>
    public void SetAllExpanded(bool expanded)
    {
        collapsed.Clear();
        if (!expanded)
        {
            CollectFolderPaths(roots, collapsed);
        }

        Rebuild();
    }

    /// <summary>Marks the row of <paramref name="file"/> as the shown one.</summary>
    public void SetSelected(FileDiffViewModel? file)
    {
        selected = file;
        SetSelectedNodes(roots, file);
    }

    private static void CollectFolderPaths(IReadOnlyList<ChangedTreeNodeViewModel> nodes, HashSet<string> target)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsDirectory)
            {
                target.Add(node.Path);
                CollectFolderPaths(node.Children, target);
            }
        }
    }

    private static void SetSelectedNodes(IReadOnlyList<ChangedTreeNodeViewModel> nodes, FileDiffViewModel? file)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (!node.IsDirectory)
            {
                node.IsSelectedFile = ReferenceEquals(node.File, file);
            }
            else
            {
                SetSelectedNodes(node.Children, file);
            }
        }
    }

    private static ChangedTreeNodeViewModel? FindFileNode(IReadOnlyList<ChangedTreeNodeViewModel> nodes, FileDiffViewModel file)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (!node.IsDirectory)
            {
                if (ReferenceEquals(node.File, file))
                {
                    return node;
                }
            }
            else if (FindFileNode(node.Children, file) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static ChangedTreeNodeViewModel? FindSameNode(IReadOnlyList<ChangedTreeNodeViewModel> nodes, ChangedTreeNodeViewModel target)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsDirectory == target.IsDirectory && node.Path == target.Path)
            {
                return node;
            }

            if (node.IsDirectory && FindSameNode(node.Children, target) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    /// <summary>
    /// Opens every folder on the way to <paramref name="file"/> and hands back its row, or null when the change set no longer
    /// holds the file. Only an explicit reveal does this: a rebuild runs <see cref="SetSelected"/> for
    /// the same file on every watcher tick, and expanding there would reopen a folder the reader deliberately folded.
    /// </summary>
    public ChangedTreeNodeViewModel? Reveal(FileDiffViewModel? file)
    {
        if (file is null)
        {
            return null;
        }

        var node = FindFileNode(roots, file);
        if (node is null)
        {
            return null;
        }

        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            parent.IsExpanded = true;
        }

        return node;
    }

    /// <summary>The repository paths of the picked files: the scope of the dock's commit, stash and discard.</summary>
    public IReadOnlyCollection<string> Picked => picked;

    /// <summary>Raised when the picked set changed.</summary>
    public event Action? PicksChanged;

    /// <summary>
    /// A plain click: the row becomes the anchor of a later Shift+click, and a clicked file ends any pick - clicking is how
    /// a file is opened, and what the dock acts on must never be a leftover of an earlier gesture.
    /// </summary>
    public void Click(ChangedTreeNodeViewModel node)
    {
        anchor = node;
        if (!node.IsDirectory)
        {
            SetPicked([]);
        }
    }

    /// <summary>Ctrl+click: puts the row's files in the pick, or takes them out when they are all in already.</summary>
    public void Toggle(ChangedTreeNodeViewModel node)
    {
        var list = new List<ChangedTreeNodeViewModel>();
        node.CollectFiles(list);
        var next = new HashSet<string>(picked, StringComparer.Ordinal);
        var allIn = list.Count > 0;
        for (var i = 0; i < list.Count; i++)
        {
            if (!next.Contains(list[i].Key!))
            {
                allIn = false;
                break;
            }
        }

        if (allIn)
        {
            for (var i = 0; i < list.Count; i++)
            {
                next.Remove(list[i].Key!);
            }
        }
        else
        {
            for (var i = 0; i < list.Count; i++)
            {
                next.Add(list[i].Key!);
            }
        }

        anchor = node;
        SetPicked(next);
    }

    /// <summary>Shift+click: picks every file from the anchor to the row, along the rows as they are listed.</summary>
    public void Extend(ChangedTreeNodeViewModel node)
    {
        var rows = tree.Rows;
        var from = anchor is null ? -1 : rows.IndexOf(anchor);
        var to = rows.IndexOf(node);
        if (to < 0)
        {
            return;
        }

        if (from < 0)
        {
            from = to;
        }

        var next = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new List<ChangedTreeNodeViewModel>();
        for (var index = Math.Min(from, to); index <= Math.Max(from, to); index++)
        {
            buffer.Clear();
            rows[index].CollectFiles(buffer);
            for (var i = 0; i < buffer.Count; i++)
            {
                next.Add(buffer[i].Key!);
            }
        }

        SetPicked(next);
    }

    /// <summary>
    /// Picks every file already marked 已查看 (or every file not marked): the way to separate what the user has looked at from
    /// what they have not. The mark follows the file's content, so a file changed after it was viewed is not in the viewed set.
    /// </summary>
    public void PickViewed(bool viewed)
    {
        anchor = null;
        var next = new HashSet<string>(StringComparer.Ordinal);
        CollectViewed(roots, viewed, next);
        SetPicked(next);
    }

    /// <summary>How many files are (or are not) marked 已查看.</summary>
    public int CountViewed(bool viewed) => CountViewedNodes(roots, viewed);

    private static void CollectViewed(IReadOnlyList<ChangedTreeNodeViewModel> nodes, bool viewed, HashSet<string> target)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (!node.IsDirectory)
            {
                if (node.File!.IsViewed == viewed)
                {
                    target.Add(node.Key!);
                }
            }
            else
            {
                CollectViewed(node.Children, viewed, target);
            }
        }
    }

    private static int CountViewedNodes(IReadOnlyList<ChangedTreeNodeViewModel> nodes, bool viewed)
    {
        var count = 0;
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (!node.IsDirectory)
            {
                if (node.File!.IsViewed == viewed)
                {
                    count++;
                }
            }
            else
            {
                count += CountViewedNodes(node.Children, viewed);
            }
        }

        return count;
    }

    /// <summary>Right-click on a row outside the pick: the pick becomes that row, so the menu acts on what was clicked.</summary>
    public void EnsurePicked(ChangedTreeNodeViewModel node)
    {
        var list = new List<ChangedTreeNodeViewModel>();
        node.CollectFiles(list);
        var needsReplace = list.Count == 0;
        if (!needsReplace)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (!picked.Contains(list[i].Key!))
                {
                    needsReplace = true;
                    break;
                }
            }
        }

        if (needsReplace)
        {
            anchor = node;
            var next = new HashSet<string>(list.Count, StringComparer.Ordinal);
            for (var i = 0; i < list.Count; i++)
            {
                next.Add(list[i].Key!);
            }

            SetPicked(next);
        }
    }

    /// <summary>Drops picks of files that left the change set; with <paramref name="allowed"/> false drops them all.</summary>
    public void Prune(bool allowed)
    {
        if (!allowed)
        {
            SetPicked([]);
            return;
        }

        if (picked.Count == 0)
        {
            RefreshPicked();
            return;
        }

        var present = new HashSet<string>(files.Count, StringComparer.Ordinal);
        for (var i = 0; i < files.Count; i++)
        {
            var rawPath = files[i].Diff.Path;
            present.Add(rawPath.Contains('\\') ? rawPath.Replace('\\', '/') : rawPath);
        }

        var removed = picked.RemoveWhere(key => !present.Contains(key));
        RefreshPicked();
        if (removed > 0)
        {
            PicksChanged?.Invoke();
        }
    }

    private void SetPicked(IEnumerable<string> source)
    {
        var next = source as HashSet<string> ?? source.ToHashSet(StringComparer.Ordinal);
        var changed = !picked.SetEquals(next);
        if (changed)
        {
            picked.Clear();
            picked.UnionWith(next);
        }

        RefreshPicked();
        if (changed)
        {
            PicksChanged?.Invoke();
        }
    }

    private void RefreshPicked()
    {
        for (var i = 0; i < roots.Count; i++)
        {
            RefreshPickedNode(roots[i]);
        }
    }

    private (bool HasFiles, bool AllPicked) RefreshPickedNode(ChangedTreeNodeViewModel node)
    {
        if (!node.IsDirectory)
        {
            var isPicked = picked.Contains(node.Key!);
            node.IsPicked = isPicked;
            return (true, isPicked);
        }

        var hasFiles = false;
        var allPicked = true;
        var nodeChildren = node.Children;
        for (var i = 0; i < nodeChildren.Count; i++)
        {
            var (childHas, childPicked) = RefreshPickedNode(nodeChildren[i]);
            if (childHas)
            {
                hasFiles = true;
                if (!childPicked)
                {
                    allPicked = false;
                }
            }
        }

        var pickedFolder = hasFiles && allPicked;
        node.IsPicked = pickedFolder;
        return (hasFiles, pickedFolder);
    }

    /// <summary>Raised after a folder is folded or unfolded, so the owner can re-read <see cref="IsAllCollapsed"/>.</summary>
    public event Action? FoldingChanged;

    private void Rebuild(bool refreshPicks = true)
    {
        var previous = roots;
        roots = Build(files, collapsed, OnExpansionChanged, open);
        foreach (var row in previous)
        {
            DetachTree(row);
        }

        // Folders that vanished from the change set must not stay in the folded set forever.
        if (collapsed.Count > 0)
        {
            var liveFolders = new HashSet<string>(StringComparer.Ordinal);
            CollectFolderPaths(roots, liveFolders);
            collapsed.IntersectWith(liveFolders);
        }

        tree.Replace(FlatTree<ChangedTreeNodeViewModel>.Flatten(roots));
        anchor = anchor is null ? null : FindSameNode(roots, anchor);
        if (refreshPicks)
        {
            RefreshPicked();
        }

        SetSelected(selected);
        FoldingChanged?.Invoke();
    }

    private void OnExpansionChanged(ChangedTreeNodeViewModel node)
    {
        if (node.IsExpanded)
        {
            collapsed.Remove(node.Path);
        }
        else
        {
            collapsed.Add(node.Path);
        }

        tree.ExpansionChanged(node);
        FoldingChanged?.Invoke();
    }

    private static void DetachTree(ChangedTreeNodeViewModel row)
    {
        row.Detach();
        var children = row.Children;
        for (var i = 0; i < children.Count; i++)
        {
            DetachTree(children[i]);
        }
    }

    private static readonly Comparison<Trie> FolderComparison = static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    private static readonly Comparison<FileDiffViewModel> FileComparison = static (a, b) => LastSegmentSpan(a.Path).CompareTo(LastSegmentSpan(b.Path), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the node tree: split every path on <c>/</c>, then fold one-folder chains into one node and sort each level
    /// folders-first, then by name (ordinal, case-insensitive).
    /// </summary>
    private static List<ChangedTreeNodeViewModel> Build(
        IReadOnlyList<FileDiffViewModel> changed,
        ISet<string> collapsedFolders,
        Action<ChangedTreeNodeViewModel> expansionChanged,
        Action<FileDiffViewModel> open)
    {
        var root = new Trie(string.Empty, string.Empty);
        for (var f = 0; f < changed.Count; f++)
        {
            var file = changed[f];
            var path = file.Path.AsSpan();
            if (path.IsEmpty)
            {
                continue;
            }

            var current = root;
            var segStart = 0;
            var addedAny = false;
            var lastStart = -1;
            var lastLen = 0;
            for (var i = 0; i <= path.Length; i++)
            {
                if (i == path.Length || path[i] == '/')
                {
                    var segLen = i - segStart;
                    if (segLen > 0)
                    {
                        if (lastStart >= 0)
                        {
                            current = current.Folder(path.Slice(lastStart, lastLen));
                        }

                        lastStart = segStart;
                        lastLen = segLen;
                        addedAny = true;
                    }

                    segStart = i + 1;
                }
            }

            if (addedAny)
            {
                current.AddFile(file);
            }
        }

        var result = new List<ChangedTreeNodeViewModel>();
        var folderScratch = new List<Trie>();
        Emit(root, null, 0);
        return result;

        (int Added, int Removed) Emit(Trie container, ChangedTreeNodeViewModel? parent, int depth)
        {
            var totalAdded = 0;
            var totalRemoved = 0;
            var folderCount = container.FolderCount;
            if (folderCount > 0)
            {
                List<Trie> folders;
                if (folderCount == 1)
                {
                    folders = folderScratch;
                    folders.Clear();
                    foreach (var folder in container.Folders!.Values)
                    {
                        folders.Add(folder);
                    }
                }
                else
                {
                    folders = new List<Trie>(folderCount);
                    foreach (var folder in container.Folders!.Values)
                    {
                        folders.Add(folder);
                    }

                    folders.Sort(FolderComparison);
                }

                // Copy single-element scratch before recursing.
                Trie? single = folderCount == 1 ? folders[0] : null;
                var iterateCount = folderCount;
                for (var i = 0; i < iterateCount; i++)
                {
                    var folder = single ?? folders[i];
                    // Fold a chain: a folder with no files of its own and exactly one folder inside is joined to that folder.
                    var leaf = folder;
                    var name = folder.Name;
                    while (leaf.FileCount == 0 && leaf.FolderCount == 1)
                    {
                        foreach (var only in leaf.Folders!.Values)
                        {
                            leaf = only;
                            break;
                        }

                        name += "/" + leaf.Name;
                    }

                    var node = new ChangedTreeNodeViewModel(
                        name, leaf.Path, null, depth, parent, !collapsedFolders.Contains(leaf.Path), expansionChanged, open);
                    Add(node, parent);
                    var (added, removed) = Emit(leaf, node, depth + 1);
                    node.SetAggregate(added, removed);
                    totalAdded += added;
                    totalRemoved += removed;
                }
            }

            if (container.Files is { Count: > 0 } containerFiles)
            {
                if (containerFiles.Count > 1)
                {
                    containerFiles.Sort(FileComparison);
                }

                for (var i = 0; i < containerFiles.Count; i++)
                {
                    var file = containerFiles[i];
                    Add(new ChangedTreeNodeViewModel(LastSegment(file.Path), file.Path, file, depth, parent, true, expansionChanged, open), parent);
                    totalAdded += file.Added;
                    totalRemoved += file.Removed;
                }
            }

            return (totalAdded, totalRemoved);
        }

        void Add(ChangedTreeNodeViewModel node, ChangedTreeNodeViewModel? parent)
        {
            if (parent is null)
            {
                result.Add(node);
            }
            else
            {
                parent.AddChild(node);
            }
        }
    }

    private static ReadOnlySpan<char> LastSegmentSpan(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path.AsSpan() : path.AsSpan(slash + 1);
    }

    private static string LastSegment(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    private sealed class Trie(string name, string path)
    {
        public string Name { get; } = name;

        public string Path { get; } = path;

        public Dictionary<string, Trie>? Folders { get; private set; }

        public List<FileDiffViewModel>? Files { get; private set; }

        public int FolderCount => Folders?.Count ?? 0;

        public int FileCount => Files?.Count ?? 0;

        public void AddFile(FileDiffViewModel file) => (Files ??= []).Add(file);

        public Trie Folder(ReadOnlySpan<char> childName)
        {
            var folders = Folders ??= new Dictionary<string, Trie>(StringComparer.Ordinal);
            var lookup = folders.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(childName, out var child))
            {
                var nameStr = childName.ToString();
                child = new Trie(nameStr, Path.Length == 0 ? nameStr : Path + "/" + nameStr);
                folders.Add(nameStr, child);
            }

            return child;
        }
    }
}
