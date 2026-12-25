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

    public required SpecStatus Status { get; init; }

    /// <summary>A spec that is not in force is named as such beside its title; an active one carries no note.</summary>
    public bool ShowsStatus => Status != SpecStatus.Active;

    public string StatusNote => SpecStatuses.Name(Status);

    public int Depth { get; private set; }

    /// <summary>Bitmask of expanded ancestors, rendered by <see cref="Views.IndentGuideControl"/>.</summary>
    public int GuideMask => guideMask;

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
        OnPropertyChanged(nameof(GuideMask));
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
        OnPropertyChanged(nameof(GuideMask));
        if (children is not null)
        {
            for (var i = 0; i < children.Count; i++)
            {
                children[i].RefreshGuideMask();
            }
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
    private int refreshGeneration;
    private bool disposed;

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
        var generation = Interlocked.Increment(ref refreshGeneration);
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
            if (generation != Volatile.Read(ref refreshGeneration) || disposed)
            {
                // A newer read took over while this one ran; its rows are the ones that belong on screen.
                return;
            }

            tree.Replace(built.Rows);
            SetSummary(InspectorStrings.SpecCountText(built.Count));
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            if (generation != Volatile.Read(ref refreshGeneration) || disposed)
            {
                return;
            }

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
    public void Dispose()
    {
        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    /// <summary>Reads the graph, maps it to node view models and flattens the visible rows, all on one pool thread.</summary>
    private async Task<(List<SpecNodeViewModel> Rows, int Count)> BuildAsync(
        string root,
        HashSet<string> collapsed,
        CancellationToken ct)
    {
        var graph = graphFactory(root);
        var nodes = await graph.ListAllAsync(ct).ConfigureAwait(false);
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
                Status = node.Status,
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
