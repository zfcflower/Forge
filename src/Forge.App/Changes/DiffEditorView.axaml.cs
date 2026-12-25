using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Forge.App.Changes.Markdown;
using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.Review;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Changes;

/// <summary>
/// The review diff: every changed file in one read-only AvaloniaEdit document (two in split mode). File headers, block bars,
/// fold bars and Markdown previews are placeholder lines that only reserve height; the real controls live in
/// <c>OverlayLayer</c> and exist for the visible rows only.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1001:Types that own disposable fields should be disposable",
    Justification = "Avalonia never disposes a UserControl: it calls Detach, not Dispose, and the app never disposes a DataTemplate-born control either, so no caller for a Dispose exists at all. The overlay and the review controller live exactly as long as the view and are dropped with it; the view unhooks everything it subscribed to in OnDetachedFromVisualTree.")]
internal sealed partial class DiffEditorView : UserControl
{

    private readonly DiffPalette palette = new();
    private readonly Side primary;
    private readonly Side secondary;
    private readonly DiffReviewController reviewController = new();

    /// <summary>
    /// The old side's review surface, drawn on the left editor of a split diff. It reads, draws and sends only the comments stored
    /// with <c>side=base</c>; in the inline and stacked layouts it is bound to no document, because those layouts have no left side
    /// to write a base comment on.
    /// </summary>
    private readonly DiffReviewController baseReviewController = new(ReviewCommentSide.Base);
    private readonly Dictionary<IDiffFileItem, int> indexOf = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<int> dirty = [];
    private readonly HashSet<int> primeFiles = [];
    private readonly Dictionary<IDiffFileItem, HashSet<int>> expanded = [];
    private readonly Dictionary<IDiffFileItem, Control> embeds = [];
    private readonly Dictionary<(DiffRowKind Kind, int File, int Key), Control> active = [];
    private readonly Stack<DiffFileHeader> headerPool = [];

    /// <summary>Embeds whose height this view pinned (rather than one they set themselves), so a re-measure can clear it.</summary>
    private readonly HashSet<Control> pinnedHeights = [];
    private readonly Dictionary<Control, double> measuredEmbedWidths = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<(DiffRowKind Kind, int File, int Key)> needed = [];
    private readonly List<(DiffRowKind Kind, int File, int Key)> stale = [];
    private readonly Stack<DiffBlockBar> barPool = [];
    private readonly Stack<DiffFoldBar> foldPool = [];
    private IReadOnlyList<IDiffFileItem> items = [];
    private double[] embedHeights = [];
    private ReviewOverlay? overlay;
    private TextEditor? overlayEditor;
    private ReviewOverlay? baseOverlay;
    private FileDiff[] diffs = [];
    private bool flushPending;
    private bool fullPending;
    private bool primeAll = true;
    private bool subscribed;
    private bool syncing;
    private bool attached;

    /// <summary>The thread this view was attached on; a language notification from another one is not ours.</summary>
    private int attachedThread;
    private int lastTopFile = -1;
    private int embedPasses;
    private int calibrations;
    private bool building;
    private IDiffFileItem? pendingScroll;
    private Anchor? pendingAnchor;
    private DiffReviewReveal? pendingReviewReveal;
    private bool split;

    public DiffEditorView()
    {
        InitializeComponent();
        primary = new Side(PrimaryEditor, palette, DiffGutterSide.Inline);
        secondary = new Side(SecondaryEditor, palette, DiffGutterSide.New);
        foreach (var side in new[] { primary, secondary })
        {
            side.Editor.AddHandler(InputElement.KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
            side.Editor.TextArea.TextView.ScrollOffsetChanged += OnScrollChanged;
            side.Editor.TextArea.TextView.VisualLinesChanged += OnVisualLinesChanged;
        }

        OverlayLayer.AddHandler(InputElement.PointerWheelChangedEvent, OnOverlayWheel);
        SizeChanged += (_, _) => UpdateOverlay();
        ApplyLayout();
    }

    /// <summary>Raised when the file under the top edge of the viewport changes.</summary>
    public event Action<IDiffFileItem>? TopFileChanged;

    [GeneratedStyledProperty]
    public partial IReadOnlyList<IDiffFileItem>? Files { get; set; }

    [GeneratedStyledProperty]
    public partial DiffViewMode Mode { get; set; }

    [GeneratedStyledProperty]
    public partial bool WordWrap { get; set; }

    [GeneratedStyledProperty]
    public partial DiffReviewContext? Review { get; set; }

    [GeneratedStyledProperty]
    public partial Func<IDiffFileItem, Control>? MarkdownPreviewFactory { get; set; }

    /// <summary>
    /// Builds the side-by-side view of one image change (wave W17a); null shows an image file's change as its binary notice,
    /// exactly like before this factory existed.
    /// </summary>
    [GeneratedStyledProperty]
    public partial Func<IDiffFileItem, Control>? ImageDiffFactory { get; set; }

    /// <summary>Row map of the left (inline: only) document.</summary>
    internal DiffRowMap PrimaryMap => primary.Map;

    /// <summary>Row map of the right (new) document in split mode.</summary>
    internal DiffRowMap SecondaryMap => secondary.Map;

    internal DiffReviewController ReviewController => reviewController;

    internal int ActiveOverlayCount => active.Count;

    internal IReadOnlyCollection<Control> ActiveOverlayControls => active.Values;

    internal bool IsSplit => split;

    /// <summary>How many per-file row sets the builder produced since creation; one increment per file a change touched.</summary>
    internal int FilesBuilt { get; private set; }

    internal TextEditor ReviewEditor => split ? SecondaryEditor : PrimaryEditor;

    /// <summary>
    /// Reveals the line a review panel jump points at (and focuses the stored comment on it when the target names one). A diff
    /// that has not built its documents yet keeps the request and applies it after the next layout pass.
    /// </summary>
    internal void RevealReview(DiffReviewReveal reveal)
    {
        ArgumentNullException.ThrowIfNull(reveal);
        pendingReviewReveal = reveal;
        ApplyPendingReviewReveal();
    }

    private void ApplyPendingReviewReveal()
    {
        if (pendingReviewReveal is not { } reveal || !attached || items.Count == 0)
        {
            return;
        }

        var file = -1;
        for (var index = 0; index < items.Count; index++)
        {
            if (string.Equals(items[index].Path.Replace('\\', '/'), reveal.Path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                file = index;
                break;
            }
        }

        var baseSide = reveal.Side == ReviewCommentSide.Base;
        if (file < 0 || (baseSide && !split))
        {
            pendingReviewReveal = null;
            return;
        }

        var map = baseSide ? primary.Map : split ? secondary.Map : primary.Map;
        var editor = baseSide || !split ? primary.Editor : secondary.Editor;
        if (map.Count == 0)
        {
            return;
        }

        pendingReviewReveal = null;
        var docLine = 0;
        var firstWanted = Math.Max(reveal.StartLine, 1);
        for (var line = firstWanted; line <= Math.Max(firstWanted, reveal.EndLine); line++)
        {
            if (map.TryFindSideLine(file, line, baseSide, out docLine))
            {
                break;
            }
        }

        if (docLine <= 0)
        {
            ScrollToFile(items[file]);
            return;
        }

        ScrollTo(editor.TextArea.TextView.GetVisualTopByDocumentLine(docLine));
        if (reveal.CommentId is { } commentId)
        {
            var overlayForSide = baseSide ? baseOverlay : overlay;
            if (overlayForSide is not null)
            {
                // The scroll event places the overlay against the new viewport; opening the card one tick later keeps its
                // anchor on the line the reader just landed on.
                Dispatcher.UIThread.Post(() => overlayForSide.Reveal(commentId), DispatcherPriority.Background);
            }
        }
    }

    /// <summary>Scrolls so that the header of <paramref name="file"/> is at the top.</summary>
    public void ScrollToFile(IDiffFileItem file)
    {
        var index = IndexOf(file);
        if (index < 0)
        {
            pendingScroll = file;
            return;
        }

        pendingScroll = null;
        var line = primary.Map.HeaderLine(index);
        if (line <= 0)
        {
            return;
        }

        PrimeDirty();
        ScrollTo(primary.Editor.TextArea.TextView.GetVisualTopByDocumentLine(line));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        attachedThread = Environment.CurrentManagedThreadId;
        Subscribe();
        // The review drafts follow the store only while the diff is on screen: the store outlives every view of it, so a
        // subscription held by a detached view would keep the whole tree alive (nothing ever disposes a control).
        reviewController.FollowStore(true);
        baseReviewController.FollowStore(true);
        ActualThemeVariantChanged += OnThemeChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        palette.Refresh(this);
        Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        Unsubscribe();
        reviewController.FollowStore(false);
        baseReviewController.FollowStore(false);
        overlay?.Bind(null);
        baseOverlay?.Bind(null);
        RecycleAll();
        ReleaseEmbeds();
        embeds.Clear();
        pinnedHeights.Clear();
        measuredEmbedWidths.Clear();
        headerPool.Clear();
        barPool.Clear();
        foldPool.Clear();
        ActualThemeVariantChanged -= OnThemeChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FilesProperty)
        {
            OnFilesChanged();
        }
        else if (change.Property == ModeProperty)
        {
            ApplyLayout();
            Rebuild();
        }
        else if (change.Property == WordWrapProperty)
        {
            primary.Editor.WordWrap = WordWrap && !split;
            secondary.Editor.WordWrap = false;
            ScheduleRebuild();
        }
        else if (change.Property == ReviewProperty)
        {
            reviewController.Configure(Review);
            baseReviewController.Configure(Review);
        }
        else if (change.Property == MarkdownPreviewFactoryProperty || change.Property == ImageDiffFactoryProperty)
        {
            ReleaseEmbeds();
            embeds.Clear();
            ScheduleRebuild();
        }
    }

    private void Subscribe()
    {
        if (subscribed)
        {
            return;
        }

        subscribed = true;
        foreach (var item in items)
        {
            item.PropertyChanged += OnItemChanged;
        }
    }

    private void Unsubscribe()
    {
        if (!subscribed)
        {
            return;
        }

        subscribed = false;
        foreach (var item in items)
        {
            item.PropertyChanged -= OnItemChanged;
        }
    }

    private void OnFilesChanged()
    {
        // The new items are new instances for the same paths (reload, refresh after a revert): keep what the user did to the
        // view. Expanded folds are carried by path; the scroll anchor is captured while the old map still matches.
        pendingAnchor ??= CaptureAnchor();
        Dictionary<string, HashSet<int>>? carried = null;
        foreach (var (item, folds) in expanded)
        {
            if (folds.Count > 0)
            {
                (carried ??= new(StringComparer.Ordinal))[item.Path] = folds;
            }
        }

        Unsubscribe();
        expanded.Clear();
        ReleaseEmbeds();
        embeds.Clear();
        indexOf.Clear();
        dirty.Clear();
        items = Files ?? [];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            indexOf[item] = i;
            if (carried is not null && carried.TryGetValue(item.Path, out var folds))
            {
                folds.IntersectWith(DiffDocumentBuilder.FoldKeys(item.Diff));
                if (folds.Count > 0)
                {
                    expanded[item] = folds;

                    // Stretches the user had opened are not loaded in the reread diff: load them again (the Diff change
                    // rebuilds just this file).
                    if (!item.HasFullContext && item.CanLoadContext)
                    {
                        _ = item.LoadFullContextAsync();
                    }
                }
            }
        }

        if (attached)
        {
            Subscribe();
        }

        Rebuild();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        // IsViewed alone changes nothing the document shows: the header binds to it, and ticking it collapses via IsCollapsed.
        if (e.PropertyName is null or nameof(IDiffFileItem.IsCollapsed) or nameof(IDiffFileItem.IsMarkdownPreview)
                or nameof(IDiffFileItem.Blocks) or nameof(IDiffFileItem.Diff)
            && sender is IDiffFileItem item && indexOf.TryGetValue(item, out var index))
        {
            dirty.Add(index);
            PostFlush();
        }
    }

    private void ScheduleRebuild()
    {
        fullPending = true;
        PostFlush();
    }

    private void PostFlush()
    {
        if (flushPending)
        {
            return;
        }

        flushPending = true;
        Dispatcher.UIThread.Post(Flush, DispatcherPriority.Normal);
    }

    private void Flush()
    {
        flushPending = false;
        if (fullPending || dirty.Count > Math.Max(8, items.Count / 8))
        {
            Rebuild();
        }
        else if (dirty.Count > 0)
        {
            RebuildFiles();
        }
    }

    private void ApplyLayout()
    {
        split = Mode == DiffViewMode.Split;
        SecondaryEditor.IsVisible = split;
        SplitDivider.IsVisible = split;
        EditorsGrid.ColumnDefinitions[0].Width = GridLength.Star;
        EditorsGrid.ColumnDefinitions[1].Width = GridLength.Auto;
        EditorsGrid.ColumnDefinitions[2].Width = split ? GridLength.Star : new GridLength(0);
        PrimeScrollbars();
        primary.Editor.WordWrap = WordWrap && !split;
        secondary.Editor.WordWrap = false;
    }

    private void PrimeScrollbars()
    {
        var bar = split ? Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        PrimaryEditor.VerticalScrollBarVisibility = bar;
        SecondaryEditor.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
    }

    private int IndexOf(IDiffFileItem file) => indexOf.TryGetValue(file, out var index) ? index : -1;

    private int IndexOf(Anchor anchor)
    {
        if (IndexOf(anchor.Item) is var index and >= 0)
        {
            return index;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].Path, anchor.Path, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    // ---------------------------------------------------------------- build

    private void Rebuild()
    {
        fullPending = false;
        dirty.Clear();
        primeFiles.Clear();
        primeAll = true;
        pendingAnchor ??= CaptureAnchor();
        RecycleAll();
        var specs = new List<DiffFileSpec>(items.Count);
        var widths = Math.Max(200, Bounds.Width > 0 ? Bounds.Width : 600);
        embedHeights = new double[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            expanded.TryGetValue(item, out var folds);
            var factory = EmbedOf(item);
            specs.Add(new DiffFileSpec(item.Diff, item.IsCollapsed, factory is not null, item.HasFullContext, folds, item.CanLoadContext));
            embedHeights[i] = factory is not null && !item.IsCollapsed ? MeasureEmbed(item, factory, widths) : 0;
        }

        var built = DiffDocumentBuilder.Build(specs, split);
        FilesBuilt += items.Count;
        var dark = IsDark();
        diffs = new FileDiff[items.Count];
        for (var i = 0; i < diffs.Length; i++)
        {
            diffs[i] = items[i].Diff;
        }

        building = true;
        try
        {
            Apply(primary, built.Primary, diffs, split ? DiffGutterSide.Old : DiffGutterSide.Inline, dark);
            if (built.Secondary is { } right)
            {
                Apply(secondary, right, diffs, DiffGutterSide.New, dark);
            }
            else
            {
                secondary.Map = DiffRowMap.Empty;
                EditorDocumentSwap.Assign(secondary.Editor, new TextDocument());
            }
        }
        finally
        {
            building = false;
        }

        var reviewSide = split ? secondary : primary;
        EnsureOverlay();
        reviewController.Rebind(reviewSide.Editor.Document, reviewSide.Map, items);
        baseReviewController.Rebind(
            split ? primary.Editor.Document : null,
            split ? primary.Map : DiffRowMap.Empty,
            split ? items : []);
        lastTopFile = -1;
        embedPasses = 0;
        calibrations = 0;
        if (attached)
        {
            Dispatcher.UIThread.Post(AfterLayout, DispatcherPriority.Loaded);
        }
    }

    private bool IsDark() => EditorSettings.Current.IsDarkTheme(ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark);

    /// <summary>
    /// The height the preview row must reserve. Measured the way the overlay will place it: inside the overlay layer (so the
    /// view's md-* styles, fonts and resources apply; a detached control measures unstyled and too short, which showed as a
    /// clipped preview on the first frame) and at the overlay's width (the text area span, not the whole view).
    /// </summary>
    private double MeasureEmbed(IDiffFileItem item, Func<IDiffFileItem, Control> factory, double fallbackWidth)
    {
        var embed = EmbedFor(item, factory);
        var width = OverlayWidth() ?? fallbackWidth;
        var borrowed = embed.Parent is null && attached;
        if (borrowed)
        {
            embed.Opacity = 0;
            OverlayLayer.Children.Add(embed);
        }

        try
        {
            embed.Width = width;
            embed.Measure(new Size(width, double.PositiveInfinity));
            return embed.DesiredSize.Height;
        }
        finally
        {
            if (borrowed)
            {
                OverlayLayer.Children.Remove(embed);
                embed.Opacity = 1;
            }
        }
    }

    /// <summary>The width overlay controls get (left edge of the first text view to the right edge of the visible one).</summary>
    private double? OverlayWidth()
    {
        var textView = primary.Editor.TextArea.TextView;
        var visibleView = split ? secondary.Editor.TextArea.TextView : textView;
        if (!attached || visibleView.Bounds.Width <= 0
            || textView.TranslatePoint(default, OverlayLayer) is not { } origin
            || visibleView.TranslatePoint(new Point(visibleView.Bounds.Width, 0), OverlayLayer) is not { } rightEdge)
        {
            return null;
        }

        var width = rightEdge.X - origin.X;
        return width > 0 ? width : null;
    }

    /// <summary>
    /// Rebuilds only the files in <see cref="dirty"/>: their rows are replaced inside the existing documents and row maps,
    /// later rows shift, and every other file keeps its rows, embeds and overlay controls.
    /// </summary>
    private void RebuildFiles()
    {
        if (dirty.Count == 0 || embedHeights.Length != items.Count || diffs.Length != items.Count)
        {
            dirty.Clear();
            Rebuild();
            return;
        }

        var files = new int[dirty.Count];
        dirty.CopyTo(files);
        Array.Sort(files);
        dirty.Clear();

        pendingAnchor ??= CaptureAnchor();
        RecycleFiles(files);
        var width = Math.Max(200, Bounds.Width > 0 ? Bounds.Width : 600);
        var dark = IsDark();
        building = true;
        try
        {
            foreach (var file in files)
            {
                var item = items[file];
                expanded.TryGetValue(item, out var folds);
                var factory = EmbedOf(item);
                embedHeights[file] = factory is not null && !item.IsCollapsed ? MeasureEmbed(item, factory, width) : 0;
                var spec = new DiffFileSpec(item.Diff, item.IsCollapsed, factory is not null, item.HasFullContext, folds, item.CanLoadContext);
                var (left, right) = DiffDocumentBuilder.BuildOne(spec, file, split);
                FilesBuilt++;
                diffs[file] = item.Diff;
                ReplaceFile(primary, left, file, split ? DiffGutterSide.Old : DiffGutterSide.Inline, dark);
                if (right is not null)
                {
                    ReplaceFile(secondary, right, file, DiffGutterSide.New, dark);
                }

                primeFiles.Add(file);
            }
        }
        finally
        {
            building = false;
        }

        var reviewSide = split ? secondary : primary;
        reviewController.Rebind(reviewSide.Editor.Document, reviewSide.Map, items);
        baseReviewController.Rebind(
            split ? primary.Editor.Document : null,
            split ? primary.Map : DiffRowMap.Empty,
            split ? items : []);
        embedPasses = 0;
        if (attached)
        {
            Dispatcher.UIThread.Post(AfterLayout, DispatcherPriority.Loaded);
        }
    }

    private void ReplaceFile(Side side, DiffFileChunk chunk, int file, DiffGutterSide gutter, bool dark)
    {
        var document = side.Editor.Document;
        var old = side.Map;
        var first = old.HeaderLine(file);
        var last = old.FileLastLine(file);
        var map = old.WithFile(file, chunk.Rows);
        side.Map = map;
        side.Generator.Configure(map, embedHeights);
        side.Colorizer.UpdateFile(map, diffs, file);
        side.Margin.UpdateMap(map, chunk.Rows);
        var start = document.GetLineByNumber(first).Offset;
        var end = document.GetLineByNumber(last).EndOffset;
        document.Replace(start, end - start, chunk.Text);
    }

    private void RecycleFiles(int[] files)
    {
        stale.Clear();
        foreach (var key in active.Keys)
        {
            if (Array.IndexOf(files, key.Item2) >= 0)
            {
                stale.Add(key);
            }
        }

        for (var i = 0; i < stale.Count; i++)
        {
            var key = stale[i];
            Recycle(key.Item1, active[key]);
            active.Remove(key);
        }

        stale.Clear();
    }

    private void Apply(Side side, DiffDocumentModel model, FileDiff[] diffs, DiffGutterSide gutter, bool dark)
    {
        side.Map = model.Map;
        side.Generator.Configure(model.Map, embedHeights);
        side.Colorizer.Configure(model.Map, diffs, gutter, dark);
        side.Margin.SetMap(model.Map, gutter);
        var document = new TextDocument(model.Text);
        document.UndoStack.SizeLimit = 0;
        EditorDocumentSwap.Assign(side.Editor, document);
    }

    /// <summary>
    /// The factory for an item's embed row, or null when this item has no embed: a rendered Markdown preview (with the
    /// header's toggle on Preview) or an image change, whose binary patch has no text to draw.
    /// </summary>
    private Func<IDiffFileItem, Control>? EmbedOf(IDiffFileItem item)
    {
        if (item.IsImage)
        {
            return ImageDiffFactory;
        }

        return item.IsMarkdown && item.IsMarkdownPreview ? MarkdownPreviewFactory : null;
    }

    private Control EmbedFor(IDiffFileItem item, Func<IDiffFileItem, Control> factory)
    {
        if (!embeds.TryGetValue(item, out var control))
        {
            control = factory(item);
            AutomationProperties.SetAutomationId(control, item.IsImage ? "diff-image" : "diff-markdown-preview");
            // The preview spans both columns in split mode; an opaque surface keeps the split divider from showing through.
            if (control is Avalonia.Controls.Primitives.TemplatedControl { Background: null } templated)
            {
                templated.Bind(Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty, this.GetResourceObservable("CardBackgroundBrush"));
            }

            if (control is ImageDiffView imageDiff)
            {
                // Pictures arrive after the first layout pass; re-measure then, or the row keeps the empty-box height.
                imageDiff.Decoded += OnEmbedHeightChanged;
            }
            else if (control is MarkdownDiffView markdownDiff)
            {
                markdownDiff.LayoutHeightChanged += OnEmbedHeightChanged;
            }

            embeds[item] = control;
        }

        return control;
    }

    private void OnEmbedHeightChanged(object? sender, EventArgs e)
    {
        // The height measured before async content arrived is an empty-box height; Avalonia answers DesiredSize with the
        // explicit Height, so it would be self-confirming. Clear what this loop pinned and re-measure now that the content
        // has its real size.
        if (sender is Control control)
        {
            measuredEmbedWidths.Remove(control);
            if (pinnedHeights.Remove(control))
            {
                control.Height = double.NaN;
            }
        }

        UpdateOverlay();
    }

    /// <summary>Releases the decoded pictures an embed holds before the cache is thrown away (one native bitmap per side;
    /// the file-preview path releases exactly once when a preview leaves the screen, and an image diff must do the same).</summary>
    private void ReleaseEmbeds()
    {
        foreach (var control in embeds.Values)
        {
            if (control is ImageDiffView imageDiff)
            {
                imageDiff.Decoded -= OnEmbedHeightChanged;
                imageDiff.ViewModel.Release();
            }
            else if (control is MarkdownDiffView markdownDiff)
            {
                markdownDiff.LayoutHeightChanged -= OnEmbedHeightChanged;
            }
        }

        measuredEmbedWidths.Clear();
    }

    /// <summary>
    /// The overlay of the new side (the only document of a stacked diff, the right one of a split diff), and the one of the old
    /// side. The base overlay exists only in split mode: a comment on the old side has to be written on the old side's lines, and
    /// the stacked and inline layouts draw no left editor to click on (they comment on the new side only). The base overlay is
    /// built once and bound to nothing while the layout has no left side, so switching layouts never rebuilds its controls.
    /// </summary>
    private void EnsureOverlay()
    {
        var editor = split ? SecondaryEditor : PrimaryEditor;
        if (overlay is null || !ReferenceEquals(overlayEditor, editor))
        {
            overlay?.Dispose();
            overlayEditor = editor;
            overlay = new ReviewOverlay(editor, new ReviewOverlayParts
            {
                Layer = ReviewLayer,
                Icon = ReviewIconButton,
                Composer = ReviewComposer,
                RangeText = ReviewRangeText,
                BodyBox = ReviewBodyBox,
                ComposerStatus = ReviewComposerStatus,
                SaveButton = ReviewSaveButton,
                SendButton = ReviewSendButton,
                DeleteButton = ReviewDeleteButton,
                CancelButton = ReviewCancelButton,
                SendAllButton = ReviewSendAll,
                StatusText = ReviewStatus,
            });
        }

        overlay.Bind(reviewController);

        if (baseOverlay is null)
        {
            baseOverlay = new ReviewOverlay(PrimaryEditor, new ReviewOverlayParts
            {
                Layer = BaseReviewLayer,
                Icon = BaseReviewIconButton,
                Composer = BaseReviewComposer,
                RangeText = BaseReviewRangeText,
                BodyBox = BaseReviewBodyBox,
                ComposerStatus = BaseReviewComposerStatus,
                SaveButton = BaseReviewSaveButton,
                SendButton = BaseReviewSendButton,
                DeleteButton = BaseReviewDeleteButton,
                CancelButton = BaseReviewCancelButton,
                SendAllButton = BaseReviewSendAll,
                StatusText = BaseReviewStatus,
                Side = ReviewCommentSide.Base,
            });
        }

        baseOverlay.Bind(split ? baseReviewController : null);
    }

    // ----------------------------------------------------- scroll and layout

    private sealed record Anchor(IDiffFileItem Item, string Path, int RelativeLine, double Pixel);

    private Anchor? CaptureAnchor()
    {
        try
        {
            var textView = primary.Editor.TextArea.TextView;
            var y = textView.ScrollOffset.Y;
            if (y <= 0 || primary.Map.Count == 0 || textView.Document is null)
            {
                return null;
            }

            if (textView.GetDocumentLineByVisualTop(y) is not { } line)
            {
                return null;
            }

            var file = primary.Map.FileAt(line.LineNumber);
            if ((uint)file >= (uint)items.Count)
            {
                return null;
            }

            var top = textView.GetVisualTopByDocumentLine(line.LineNumber);
            return new Anchor(items[file], items[file].Path, line.LineNumber - primary.Map.HeaderLine(file), y - top);
        }
        catch (VisualLinesInvalidException)
        {
            return null;
        }
    }

    private void AfterLayout()
    {
        if (calibrations < 3 && Calibrate())
        {
            // The placeholder elements were rebuilt at their corrected height; finish once that layout has run.
            Dispatcher.UIThread.Post(AfterLayout, DispatcherPriority.Loaded);
            return;
        }

        PrimeDirty();
        if (pendingScroll is { } file)
        {
            ScrollToFile(file);
        }
        else if (pendingAnchor is { } anchor)
        {
            var index = IndexOf(anchor);
            if (index >= 0)
            {
                var header = primary.Map.HeaderLine(index);
                var line = Math.Clamp(header + anchor.RelativeLine, header, Math.Max(header, primary.Map.FileLastLine(index)));
                ScrollTo(primary.Editor.TextArea.TextView.GetVisualTopByDocumentLine(line) + anchor.Pixel);
            }
        }

        pendingAnchor = null;
        ApplyPendingReviewReveal();
        UpdateOverlay();
        ReportTopFile();
    }

    /// <summary>Scrolls the editor's viewport to the vertical offset <paramref name="y"/> (clamped by the scroll viewer).</summary>
    internal static void SetOffset(TextEditor editor, double y)
    {
        if (editor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } viewer)
        {
            viewer.Offset = new Vector(viewer.Offset.X, Math.Max(0, y));
        }
        else
        {
            editor.ScrollToVerticalOffset(y);
        }
    }

    private static void SetOffset(Side side, double y)
    {
        side.Viewer ??= side.Editor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (side.Viewer is { } viewer)
        {
            viewer.Offset = new Vector(viewer.Offset.X, Math.Max(0, y));
        }
        else
        {
            side.Editor.ScrollToVerticalOffset(y);
        }
    }

    private void ScrollTo(double y)
    {
        syncing = true;
        try
        {
            SetOffset(primary, y);
            if (split)
            {
                SetOffset(secondary, y);
            }
        }
        finally
        {
            syncing = false;
        }

        UpdateOverlay();
        ReportTopFile();
    }

    /// <summary>
    /// A line holding an inline object is taller than the object by what the text below the baseline needs. Reads that surplus
    /// from the first placeholder line on screen and rebuilds the placeholders so that each line is exactly its row height.
    /// </summary>
    private bool Calibrate()
    {
        calibrations++;
        var changed = CalibrateSide(primary);
        if (split)
        {
            changed |= CalibrateSide(secondary);
        }

        return changed;
    }

    private bool CalibrateSide(Side side)
    {
        var textView = side.Editor.TextArea.TextView;
        if (side.Editor.Document is null || !textView.VisualLinesValid)
        {
            return false;
        }

        foreach (var visual in textView.VisualLines)
        {
            var number = visual.FirstDocumentLine.LineNumber;
            if (!side.Map.Contains(number) || !side.Map.ForLine(number).IsPlaceholder)
            {
                continue;
            }

            var row = side.Map.ForLine(number);
            var element = Math.Max(1, Math.Ceiling(DiffPlaceholderGenerator.HeightOf(row, embedHeights) - side.Generator.Compensation));
            var surplus = Math.Max(0, visual.Height - element);
            if (Math.Abs(surplus - side.Generator.Compensation) > 0.25)
            {
                side.Generator.Compensation = surplus;
                textView.Redraw();
                return true;
            }

            break;
        }

        return false;
    }

    /// <summary>
    /// Constructs the visual line of the placeholder lines that are new since the last priming (every one after a full
    /// rebuild, only the rebuilt files' after a per-file change), so the height tree knows their real heights and the scroll
    /// extent (and every offset computed from it) is right before those lines are first scrolled into view.
    /// </summary>
    private void PrimeDirty()
    {
        if (primeAll)
        {
            var done = PrimeSide(primary, 1, primary.Map.Count);
            if (split)
            {
                done &= PrimeSide(secondary, 1, secondary.Map.Count);
            }

            primeAll = !done;
            primeFiles.Clear();
            return;
        }

        foreach (var file in primeFiles)
        {
            var done = PrimeSide(primary, primary.Map.HeaderLine(file), primary.Map.FileLastLine(file));
            if (split)
            {
                done &= PrimeSide(secondary, secondary.Map.HeaderLine(file), secondary.Map.FileLastLine(file));
            }

            if (!done)
            {
                primeAll = true;
                break;
            }
        }

        primeFiles.Clear();
    }

    private static bool PrimeSide(Side side, int from, int to)
    {
        var textView = side.Editor.TextArea.TextView;
        var document = side.Editor.Document;
        if (document is null || !textView.IsMeasureValid && textView.Bounds.Width <= 0)
        {
            return false;
        }

        try
        {
            to = Math.Min(to, side.Map.Count);
            for (var n = Math.Max(1, from); n <= to; n++)
            {
                if (side.Map[n - 1].IsPlaceholder)
                {
                    textView.GetOrConstructVisualLine(document.GetLineByNumber(n));
                }
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or VisualLinesInvalidException or ArgumentException)
        {
            AppLogs.Diff.ZLogDebug($"height priming skipped: {exception.Message}");
        }

        return true;
    }

    private void OnScrollChanged(object? sender, EventArgs e)
    {
        if (building)
        {
            return;
        }

        if (sender is TextView view)
        {
            if (!syncing && split)
            {
                var from = ReferenceEquals(view, primary.Editor.TextArea.TextView) ? primary : secondary;
                var to = ReferenceEquals(from, primary) ? secondary : primary;
                if (Math.Abs(to.Editor.TextArea.TextView.ScrollOffset.Y - view.ScrollOffset.Y) > 0.5)
                {
                    syncing = true;
                    try
                    {
                        SetOffset(to, view.ScrollOffset.Y);
                    }
                    finally
                    {
                        syncing = false;
                    }
                }
            }
        }

        UpdateOverlay();
        ReportTopFile();
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e)
    {
        if (building)
        {
            return;
        }

        UpdateOverlay();
        ReportTopFile();
    }

    private void ReportTopFile()
    {
        var textView = primary.Editor.TextArea.TextView;
        if (textView.Document is null || primary.Map.Count == 0)
        {
            return;
        }

        var line = textView.GetDocumentLineByVisualTop(textView.ScrollOffset.Y + 1);
        if (line is null)
        {
            return;
        }

        var file = primary.Map.FileAt(line.LineNumber);
        if (file < 0 || file == lastTopFile || file >= items.Count)
        {
            return;
        }

        lastTopFile = file;
        TopFileChanged?.Invoke(items[file]);
    }

    // -------------------------------------------------------------- overlay

    private void RecycleAll()
    {
        foreach (var ((kind, _, _), control) in active)
        {
            Recycle(kind, control);
        }

        active.Clear();
    }

    private void Recycle(DiffRowKind kind, Control control)
    {
        if (kind != DiffRowKind.Embed)
        {
            control.DataContext = null;
            OverlayLayer.Children.Remove(control);
        }
        else
        {
            OverlayLayer.Children.Remove(control);
        }

        switch (control)
        {
            case DiffFileHeader header:
                headerPool.Push(header);
                break;
            case DiffBlockBar bar:
                barPool.Push(bar);
                break;
            case DiffFoldBar fold:
                fold.ExpandRequested -= OnFoldExpand;
                foldPool.Push(fold);
                break;
        }
    }

    private void UpdateOverlay()
    {
        var textView = primary.Editor.TextArea.TextView;
        if (!attached || textView.Document is null || !textView.VisualLinesValid || items.Count == 0)
        {
            return;
        }

        var visibleView = split ? secondary.Editor.TextArea.TextView : textView;
        if (textView.TranslatePoint(default, OverlayLayer) is not { } origin
            || visibleView.TranslatePoint(new Point(visibleView.Bounds.Width, 0), OverlayLayer) is not { } rightEdge)
        {
            return;
        }

        var width = Math.Max(0, rightEdge.X - origin.X);
        var scrollY = textView.ScrollOffset.Y;
        needed.Clear();
        var heightsChanged = false;
        foreach (var visual in textView.VisualLines)
        {
            var number = visual.FirstDocumentLine.LineNumber;
            if (!primary.Map.Contains(number))
            {
                continue;
            }

            var row = primary.Map.ForLine(number);
            if (!row.IsPlaceholder || (uint)row.File >= (uint)items.Count)
            {
                continue;
            }

            var key = (row.Kind, row.File, row.Kind == DiffRowKind.BlockBar ? row.Block : row.Kind == DiffRowKind.Fold ? row.Key : 0);
            needed.Add(key);
            var item = items[row.File];
            if (!active.TryGetValue(key, out var control))
            {
                control = Acquire(row, item);
                if (control is null)
                {
                    continue;
                }

                active[key] = control;
                OverlayLayer.Children.Add(control);
            }

            var top = origin.Y + visual.VisualTop - scrollY;
            control.Width = width;
            if (row.Kind == DiffRowKind.Embed)
            {
                if (!pinnedHeights.Contains(control)
                    || !measuredEmbedWidths.TryGetValue(control, out var measuredWidth)
                    || Math.Abs(measuredWidth - width) > 0.5)
                {
                    control.Measure(new Size(width, double.PositiveInfinity));
                    var measured = control.DesiredSize.Height;
                    measuredEmbedWidths[control] = width;
                    if (Math.Abs(measured - embedHeights[row.File]) > 0.5)
                    {
                        embedHeights[row.File] = measured;
                        primeFiles.Add(row.File);
                        heightsChanged = true;
                    }

                    control.Height = measured;
                    pinnedHeights.Add(control);
                }
            }
            else
            {
                control.Height = visual.Height;
            }

            Canvas.SetLeft(control, origin.X);
            Canvas.SetTop(control, top);
        }

        stale.Clear();
        foreach (var key in active.Keys)
        {
            if (!needed.Contains(key))
            {
                stale.Add(key);
            }
        }

        for (var i = 0; i < stale.Count; i++)
        {
            var key = stale[i];
            Recycle(key.Item1, active[key]);
            active.Remove(key);
        }

        if (heightsChanged && embedPasses++ < 3)
        {
            primary.Editor.TextArea.TextView.Redraw();
            if (split)
            {
                secondary.Editor.TextArea.TextView.Redraw();
            }

            Dispatcher.UIThread.Post(() =>
            {
                PrimeDirty();
                UpdateOverlay();
            }, DispatcherPriority.Loaded);
        }
    }

    private Control? Acquire(in DiffRow row, IDiffFileItem item)
    {
        switch (row.Kind)
        {
            case DiffRowKind.FileHeader:
            {
                var header = headerPool.Count > 0 ? headerPool.Pop() : new DiffFileHeader();
                header.DataContext = item;
                AutomationProperties.SetAutomationId(header, "diff-file-header");
                AutomationProperties.SetName(header, DiffStrings.ChangesDiffFileHeader(item.Path));
                return header;
            }

            case DiffRowKind.BlockBar:
            {
                if ((uint)row.Block >= (uint)item.Blocks.Count)
                {
                    return null;
                }

                var bar = barPool.Count > 0 ? barPool.Pop() : new DiffBlockBar();
                bar.DataContext = item.Blocks[row.Block];
                AutomationProperties.SetAutomationId(bar, "diff-block-bar");
                AutomationProperties.SetName(bar, item.Path + "#" + row.Block.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return bar;
            }

            case DiffRowKind.Fold:
            {
                var fold = foldPool.Count > 0 ? foldPool.Pop() : new DiffFoldBar();
                fold.Bind(row);
                fold.ExpandRequested += OnFoldExpand;
                return fold;
            }

            case DiffRowKind.Embed:
                return EmbedOf(item) is { } factory ? EmbedFor(item, factory) : null;
            default:
                return null;
        }
    }

    private void OnFoldExpand(object? sender, EventArgs e)
    {
        if (sender is not DiffFoldBar fold || (uint)fold.FileIndex >= (uint)items.Count || !fold.CanExpand)
        {
            return;
        }

        var item = items[fold.FileIndex];
        if (!expanded.TryGetValue(item, out var set))
        {
            expanded[item] = set = [];
        }

        set.Add(fold.Key);
        if (!item.HasFullContext)
        {
            // An unloaded stretch: the whole file is read first; its Diff change rebuilds this file with the fold open.
            _ = item.LoadFullContextAsync();
            return;
        }

        dirty.Add(fold.FileIndex);
        RebuildFiles();
    }

    private void OnOverlayWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        var targetSide = split ? secondary : primary;
        var textView = targetSide.Editor.TextArea.TextView;
        var target = Math.Max(0, textView.ScrollOffset.Y - e.Delta.Y * textView.DefaultLineHeight * 3);
        SetOffset(targetSide, target);
        e.Handled = true;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        palette.Refresh(this);
        Rebuild();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A control of a window whose session is gone still sits in the subscriber list of the process-wide
        // table; recycling its editors from another thread would queue a layout pass on the wrong dispatcher.
        if (Environment.CurrentManagedThreadId != attachedThread)
        {
            return;
        }

        RecycleAll();
        UpdateOverlay();
    }

    // ----------------------------------------------------------------- copy

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextEditor editor
            || !(e.KeyModifiers == KeyModifiers.Control && e.Key is Key.C or Key.Insert))
        {
            return;
        }

        var side = ReferenceEquals(editor, secondary.Editor) ? secondary : primary;
        e.Handled = true;
        if (editor.TextArea.Selection.IsEmpty || editor.Document is not { } document)
        {
            return;
        }

        var segment = editor.TextArea.Selection.SurroundingSegment;
        var text = DiffSelectionText.Extract(document, side.Map, segment.Offset, segment.EndOffset);
        if (text.Length > 0 && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            _ = SetClipboardAsync(clipboard, text);
        }
    }

    private static async Task SetClipboardAsync(Avalonia.Input.Platform.IClipboard clipboard, string text)
    {
        try
        {
            await clipboard.SetTextAsync(text).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            AppLogs.Diff.ZLogWarning($"copy failed: {exception.Message}");
        }
    }

    // ----------------------------------------------------------------- side

    private sealed class Side
    {
        public Side(TextEditor editor, DiffPalette palette, DiffGutterSide gutter)
        {
            Editor = editor;
            Margin = new DiffLineNumberMargin(palette, gutter);
            Generator = new DiffPlaceholderGenerator();
            Colorizer = new DiffSyntaxColorizer();
            var area = editor.TextArea;
            area.LeftMargins.Insert(0, Margin);
            area.TextView.ElementGenerators.Add(Generator);
            area.TextView.LineTransformers.Add(Colorizer);
            area.TextView.BackgroundRenderers.Add(new DiffBackgroundRenderer(() => Map, palette));
            editor.Options.EnableHyperlinks = false;
            editor.Options.EnableEmailHyperlinks = false;
            editor.Options.HighlightCurrentLine = false;
            editor.Options.ShowBoxForControlCharacters = false;
        }

        public TextEditor Editor { get; }

        public DiffLineNumberMargin Margin { get; }

        public DiffPlaceholderGenerator Generator { get; }

        public DiffSyntaxColorizer Colorizer { get; }

        public DiffRowMap Map { get; set; } = DiffRowMap.Empty;

        public ScrollViewer? Viewer { get; set; }
    }
}
