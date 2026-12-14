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
    private readonly ChangedTreeNodeViewModel? parent;
    private readonly List<ChangedTreeNodeViewModel> children = [];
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
        guideMask = parent is null ? 0 : parent.guideMask | (parent.isExpanded && parent.Depth < 31 ? 1 << parent.Depth : 0);
        if (file is not null)
        {
            key = file.Diff.Path.Replace('\\', '/');
            addedText = "+" + file.Added.ToString(System.Globalization.CultureInfo.InvariantCulture);
            removedText = "−" + file.Removed.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // The row's own view of the mark, so its name can dim without the template reaching through a null File on a folder
            // row (the warning the eye's binding already had to be reworked for). The tree unhooks these on rebuild.
            file.PropertyChanged += OnFilePropertyChanged;
        }
        else
        {
            addedText = string.Empty;
            removedText = string.Empty;
        }
        ToggleCommand = new RelayCommand(() =>
        {
            if (file is null)
            {
                IsExpanded = !IsExpanded;
            }
            else
            {
                open(file);
            }
        });
    }

    /// <summary>The folder chain (<c>src/Forge.App/Composition</c>) or the file name.</summary>
    public string Name { get; }

    /// <summary>The repository-relative path: the file, or the deepest folder of the chain.</summary>
    public string Path { get; }

    public FileDiffViewModel? File { get; }

    public bool IsDirectory => File is null;

    public int Depth { get; }

    public IReadOnlyList<ChangedTreeNodeViewModel> Children => children;

    /// <summary>Bitmask of expanded ancestor folders, rendered by <see cref="Views.IndentGuideControl"/>.</summary>
    public int GuideMask => guideMask;

    public RelayCommand ToggleCommand { get; }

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
    /// A folder only states its size while it is folded (<c>forge-app-ui/R7</c>): what a folder holds is then the reader's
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
        aggregateAddedText = "+" + TextFormat.Number(added);
        aggregateRemovedText = "−" + TextFormat.Number(removed);
    }

    /// <summary>The files of this row: itself for a file, every file below it for a folder.</summary>
    public IEnumerable<ChangedTreeNodeViewModel> Files()
    {
        if (File is not null)
        {
            yield return this;
            yield break;
        }

        foreach (var child in children)
        {
            foreach (var file in child.Files())
            {
                yield return file;
            }
        }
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
    public string PickedStatus => isPicked ? Forge.App.Localization.Loc.Instance[Forge.App.Localization.GitStrings.Keys.GitDockRowPicked] : string.Empty;

    public string AddedText => addedText;

    public string RemovedText => removedText;

    public string? ToolTip => File?.Description;

    /// <summary>True for a file the reader marked 已查看: its name goes quiet (<c>forge-app-ui/R13</c>).</summary>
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
            foreach (var child in children)
            {
                child.RefreshGuideMask();
            }

            expansionChanged(this);
        }
    }

    internal void AddChild(ChangedTreeNodeViewModel child) => children.Add(child);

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
        foreach (var child in children)
        {
            child.RefreshGuideMask();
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
            foreach (var folder in Folders())
            {
                if (folder.IsExpanded)
                {
                    return false;
                }

                any = true;
            }

            return any;
        }
    }

    public bool HasFolders => Folders().Any();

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
            foreach (var folder in Folders())
            {
                collapsed.Add(folder.Path);
            }
        }

        Rebuild();
    }

    /// <summary>Marks the row of <paramref name="file"/> as the shown one.</summary>
    public void SetSelected(FileDiffViewModel? file)
    {
        selected = file;
        foreach (var node in All())
        {
            if (!node.IsDirectory)
            {
                node.IsSelectedFile = ReferenceEquals(node.File, file);
            }
        }
    }

    /// <summary>
    /// Opens every folder on the way to <paramref name="file"/> and hands back its row, or null when the change set no longer
    /// holds the file. Only an explicit reveal does this (<c>forge-app-ui/R7</c>): a rebuild runs <see cref="SetSelected"/> for
    /// the same file on every watcher tick, and expanding there would reopen a folder the reader deliberately folded.
    /// </summary>
    public ChangedTreeNodeViewModel? Reveal(FileDiffViewModel? file)
    {
        if (file is null)
        {
            return null;
        }

        var node = All().FirstOrDefault(candidate => !candidate.IsDirectory && ReferenceEquals(candidate.File, file));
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
        var files = node.Files().Select(static file => file.Key!).ToList();
        var next = new HashSet<string>(picked, StringComparer.Ordinal);
        if (files.Count > 0 && files.All(next.Contains))
        {
            next.ExceptWith(files);
        }
        else
        {
            next.UnionWith(files);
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
        for (var index = Math.Min(from, to); index <= Math.Max(from, to); index++)
        {
            next.UnionWith(rows[index].Files().Select(static file => file.Key!));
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
        SetPicked(All().Where(static node => !node.IsDirectory).Where(node => node.File!.IsViewed == viewed).Select(static node => node.Key!));
    }

    /// <summary>How many files are (or are not) marked 已查看.</summary>
    public int CountViewed(bool viewed) => All().Count(node => !node.IsDirectory && node.File!.IsViewed == viewed);

    /// <summary>Right-click on a row outside the pick: the pick becomes that row, so the menu acts on what was clicked.</summary>
    public void EnsurePicked(ChangedTreeNodeViewModel node)
    {
        if (node.Files().Any(file => !picked.Contains(file.Key!)) || !node.Files().Any())
        {
            anchor = node;
            SetPicked(node.Files().Select(static file => file.Key!).ToHashSet(StringComparer.Ordinal));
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

        var present = new HashSet<string>(files.Count, StringComparer.Ordinal);
        for (var i = 0; i < files.Count; i++)
        {
            present.Add(files[i].Diff.Path.Replace('\\', '/'));
        }

        if (picked.Count == 0)
        {
            RefreshPicked();
            return;
        }

        var next = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in picked)
        {
            if (present.Contains(key))
            {
                next.Add(key);
            }
        }

        SetPicked(next);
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
        collapsed.IntersectWith(Folders().Select(static folder => folder.Path));
        tree.Replace(FlatTree<ChangedTreeNodeViewModel>.Flatten(roots));
        anchor = anchor is null ? null : All().FirstOrDefault(node => node.IsDirectory == anchor.IsDirectory && node.Path == anchor.Path);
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
        foreach (var child in row.Children)
        {
            DetachTree(child);
        }
    }

    private IEnumerable<ChangedTreeNodeViewModel> Folders() => All().Where(static node => node.IsDirectory);

    private IEnumerable<ChangedTreeNodeViewModel> All()
    {
        var stack = new Stack<ChangedTreeNodeViewModel>();
        for (var index = roots.Count - 1; index >= 0; index--)
        {
            stack.Push(roots[index]);
        }

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            yield return node;
            for (var index = node.Children.Count - 1; index >= 0; index--)
            {
                stack.Push(node.Children[index]);
            }
        }
    }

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
        foreach (var file in changed)
        {
            var parts = file.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            var current = root;
            for (var index = 0; index < parts.Length - 1; index++)
            {
                current = current.Folder(parts[index]);
            }

            current.Files.Add(file);
        }

        var result = new List<ChangedTreeNodeViewModel>();
        Emit(root, null, 0);
        return result;

        (int Added, int Removed) Emit(Trie container, ChangedTreeNodeViewModel? parent, int depth)
        {
            var totalAdded = 0;
            var totalRemoved = 0;
            var folders = container.Folders.Values.OrderBy(static folder => folder.Name, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var folder in folders)
            {
                // Fold a chain: a folder with no files of its own and exactly one folder inside is joined to that folder.
                var leaf = folder;
                var name = folder.Name;
                while (leaf.Files.Count == 0 && leaf.Folders.Count == 1)
                {
                    leaf = leaf.Folders.Values.First();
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

            foreach (var file in container.Files.OrderBy(static file => LastSegment(file.Path), StringComparer.OrdinalIgnoreCase))
            {
                Add(new ChangedTreeNodeViewModel(LastSegment(file.Path), file.Path, file, depth, parent, true, expansionChanged, open), parent);
                totalAdded += file.Added;
                totalRemoved += file.Removed;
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

    private static string LastSegment(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    private sealed class Trie(string name, string path)
    {
        public string Name { get; } = name;

        public string Path { get; } = path;

        public Dictionary<string, Trie> Folders { get; } = new(StringComparer.Ordinal);

        public List<FileDiffViewModel> Files { get; } = [];

        public Trie Folder(string childName)
        {
            if (!Folders.TryGetValue(childName, out var child))
            {
                child = new Trie(childName, Path.Length == 0 ? childName : Path + "/" + childName);
                Folders.Add(childName, child);
            }

            return child;
        }
    }
}
