using System.Collections.ObjectModel;
using System.ComponentModel;
using Forge.App.Localization;
using Forge.App.ViewModels;

namespace Forge.App.Workbench;

/// <summary>
/// The single owner of the workbench layout state (forge-app spec, "工作台布局"). No Avalonia types: controls render it
/// and call these operations, view models open and close tabs through it, and nothing else edits the collections.
/// UI-thread only. Every state change that the snapshot records raises <see cref="LayoutChanged"/>.
/// <para>The titles of the fixed panels and tabs are <see cref="Loc"/> keys (a session or file title is data, never
/// translated): <see cref="Loc.LanguageChanged"/> re-reads them, so nothing has to rebuild the workbench.</para>
/// </summary>
internal sealed class WorkbenchLayout : ObservableObject, IDisposable
{
    private const int RegionCount = 3;

    private readonly RegionModel project;
    private readonly RegionModel main;
    private readonly RegionModel inspector;

    private readonly PanelModel projectPanel;
    private readonly PanelModel? generalPanel;
    private readonly TabGroupModel fileTabs;
    private readonly TabGroupModel mainTabs;
    private readonly TabGroupModel bottomTabs;
    private readonly TabGroupModel previewTabs;
    private readonly TabGroupModel inspectorTools;
    private readonly TabGroupModel[] groups;

    private readonly double[] dragStartWidths = new double[RegionCount];
    private readonly double[] dragStartMins = new double[RegionCount];
    private readonly double[] dragOutWidths = new double[RegionCount];
    private readonly bool[] dragOutCollapsed = new bool[RegionCount];
    private readonly bool[] dragCollapsed = new bool[RegionCount];
    private readonly RegionModel?[] dragRegions = new RegionModel?[RegionCount];

    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private string? changesTabTitle;
    private double windowWidth;
    private double previewWidth = WorkbenchMetrics.DefaultPreviewWidth;

    /// <summary>True while <see cref="PreviewTabs"/> is docked-visible, so the Inspector's width includes the preview column.</summary>
    private bool inspectorHasPreviewColumn;

    private double inspectorSplitRatio = WorkbenchMetrics.DefaultInspectorSplitRatio;
    private double projectSplitRatio = WorkbenchMetrics.DefaultProjectSplitRatio;

    /// <summary>
    /// Last height (px) of each panel below the files panel in the Inspector column, keyed by panel id. A missing entry is a
    /// slot the user never dragged: it takes its share of the mean of the stored ones, so the lines between the panels of that
    /// column all behave alike instead of one of them being fixed.
    /// </summary>
    private readonly Dictionary<string, double> belowHeights = new(StringComparer.Ordinal);
    private double bottomHeight = WorkbenchMetrics.DefaultBottomHeight;

    /// <summary>Whether the inspector's tools group carries the problems tab; its heading names the tabs it holds.</summary>
    /// <summary>The bottom group's intent to sit at title-bar height; starts minimized and is kept while the group has nothing to show.</summary>
    private bool bottomMinimized = true;


    /// <summary>
    /// Set while the user has opened the bottom group by hand although it holds no tab: the fold rule below would otherwise
    /// shut it again in the same click. A tab docking, the group leaving the layout, or any write of the session's own intent
    /// ends it.
    /// </summary>
    private bool bottomOpenWhileEmpty;
    private bool isDragging;
    private PanelModel? drawerPanel;
    private bool isPreviewCoveringMain;
    private int dragSplitter = -1;
    private int dragMain = -1;
    private int dragCount;

    private event EventHandler<TabModel>? tabClosed;
    private event EventHandler<TabModel>? activeTabChanged;
    private event EventHandler? layoutChanged;

    /// <summary>Builds the default layout: Project | Main | Inspector, all docked, preview closed, bottom group empty.</summary>
    /// <param name="projectContent">View model of the project panel.</param>
    /// <param name="filesContent">View model of the files tab of the inspector's files/artifacts group.</param>
    /// <param name="artifactsContent">View model of the artifacts tab beside it.</param>
    /// <param name="todo">View model of the TODO tab of the inspector tools group.</param>
    /// <param name="review">View model of the review tab.</param>
    /// <param name="specs">View model of the spec tree tab.</param>
    /// <param name="generalContent">View model of the general-chats panel, stacked above the projects panel; null leaves the panel out.</param>
    /// <param name="problems">View model of the problems tab, after the spec tree; null leaves the tab out (hosts without an editor layer).</param>
    /// <param name="home">What the main group shows while it has no tab (the home page); null leaves it blank.</param>
    public WorkbenchLayout(
        object projectContent,
        object filesContent,
        object artifactsContent,
        object todo,
        object review,
        object specs,
        object? generalContent = null,
        object? home = null)
    {
        project = new RegionModel(RegionRole.Project, WorkbenchMetrics.DefaultProjectWidth);
        main = new RegionModel(RegionRole.Main, 0);
        inspector = new RegionModel(RegionRole.Inspector, WorkbenchMetrics.DefaultInspectorWidth);

        projectPanel = new PanelModel(WorkbenchIds.ProjectPanel, RegionRole.Project, ShellStrings.WorkbenchProjects)
        {
            Content = projectContent,
            CanPin = true,
        };

        mainTabs = new TabGroupModel(WorkbenchIds.MainTabs, RegionRole.Main, ShellStrings.WorkbenchDocuments) { Content = home };

        bottomTabs = new TabGroupModel(WorkbenchIds.BottomTabs, RegionRole.Main, ShellStrings.WorkbenchSubAgents);

        previewTabs = new TabGroupModel(WorkbenchIds.PreviewTabs, RegionRole.Inspector, ShellStrings.WorkbenchPreview)
        {
            CanPin = true,
        };

        // The files panel and the artifacts panel are one group, not two panels: the tabs are drawn by the group's own
        // chrome on its title row (the same strip the tools group uses), and pin, auto-hide, splitter heights and the
        // floating window all follow the group as one unit.
        fileTabs = new TabGroupModel(WorkbenchIds.InspectorFiles, RegionRole.Inspector, FilesTabsTitle)
        {
            CanPin = true,
        };
        fileTabs.Tabs.Add(CreateTab(WorkbenchIds.FilesTab, TabKind.Files, filesContent, ShellStrings.WorkbenchFiles, closable: false, fileTabs));
        fileTabs.Tabs.Add(CreateTab(WorkbenchIds.ArtifactsTab, TabKind.Artifacts, artifactsContent, InspectorStrings.ArtifactsTitle, closable: false, fileTabs));
        fileTabs.ActiveTab = fileTabs.Tabs[0];

        inspectorTools = new TabGroupModel(WorkbenchIds.InspectorTools, RegionRole.Inspector, BaseInspectorToolsTitle)
        {
            CanPin = true,
        };

        inspectorTools.Tabs.Add(CreateTab(WorkbenchIds.TodoTab, TabKind.Todo, todo, ShellStrings.WorkbenchTodo, closable: false, inspectorTools));
        inspectorTools.Tabs.Add(CreateTab(WorkbenchIds.ReviewTab, TabKind.Review, review, ShellStrings.WorkbenchReview, closable: false, inspectorTools));
        inspectorTools.Tabs.Add(CreateTab(WorkbenchIds.SpecsTab, TabKind.Specs, specs, ShellStrings.WorkbenchSpecTree, closable: false, inspectorTools));
        inspectorTools.ActiveTab = inspectorTools.Tabs[0];

        project.Panels.Add(projectPanel);
        if (generalContent is not null)
        {
            // General chats are their own panel above the projects: one title, one toolbar and one scope per area, instead of
            // one list that a hairline had to split.
            generalPanel = new PanelModel(WorkbenchIds.GeneralPanel, RegionRole.Project, ShellStrings.WorkbenchGeneralChats)
            {
                Content = generalContent,
                CanPin = true,
            };
            project.Panels.Add(generalPanel);
        }

        main.Panels.Add(mainTabs);
        main.Panels.Add(bottomTabs);
        inspector.Panels.Add(previewTabs);
        inspector.Panels.Add(fileTabs);

        inspector.Panels.Add(inspectorTools);

        Order.Add(project);
        Order.Add(main);
        Order.Add(inspector);

        groups = [mainTabs, bottomTabs, previewTabs, fileTabs, inspectorTools];
        foreach (var group in groups)
        {
            group.PropertyChanged += OnGroupPropertyChanged;
        }

        Loc.Instance.LanguageChanged += OnLanguageChanged;

        RecomposeVisibility();
    }

    /// <summary>Drops the language subscription; the layout outlives every tab it holds, so it owns it.</summary>
    public void Dispose() => Loc.Instance.LanguageChanged -= OnLanguageChanged;

    /// <summary>
    /// Re-reads the titles of the fixed panels and tabs after a language switch. A session, sub-agent or file tab is
    /// data (its title was built from the content) and keeps its title.
    /// </summary>
    private void RefreshTitles()
    {
        projectPanel.Title = ShellStrings.WorkbenchProjects;
        if (generalPanel is not null)
        {
            generalPanel.Title = ShellStrings.WorkbenchGeneralChats;
        }
        mainTabs.Title = ShellStrings.WorkbenchDocuments;
        bottomTabs.Title = ShellStrings.WorkbenchSubAgents;
        previewTabs.Title = ShellStrings.WorkbenchPreview;
        inspectorTools.Title = BaseInspectorToolsTitle;
        fileTabs.Title = FilesTabsTitle;

        RefreshFixedTabTitle(WorkbenchIds.FilesTab, ShellStrings.WorkbenchFiles);
        RefreshFixedTabTitle(WorkbenchIds.ArtifactsTab, InspectorStrings.ArtifactsTitle);
        RefreshFixedTabTitle(WorkbenchIds.TodoTab, ShellStrings.WorkbenchTodo);
        RefreshFixedTabTitle(WorkbenchIds.ReviewTab, ShellStrings.WorkbenchReview);
        RefreshFixedTabTitle(WorkbenchIds.SpecsTab, ShellStrings.WorkbenchSpecTree);
        RefreshFixedTabTitle(WorkbenchIds.ChangesTab, changesTabTitle ?? ShellStrings.WorkbenchChanges);
    }

    /// <summary>
    /// What the fixed changes tab is called right now, scope included: the document names the range it
    /// lists, so the tab says which one the reader is looking at. Kept here rather than on the tab, because a language switch
    /// rebuilds every fixed title from this file and would otherwise put the plain name back.
    /// </summary>
    public string? ChangesTabTitle
    {
        get => changesTabTitle;
        set
        {
            if (string.Equals(changesTabTitle, value, StringComparison.Ordinal))
            {
                return;
            }

            changesTabTitle = value;
            RefreshFixedTabTitle(WorkbenchIds.ChangesTab, value ?? ShellStrings.WorkbenchChanges);
        }
    }

    /// <summary>The tabs the inspector's files/artifacts group holds, in order: its title bar is the strip, the window's name this.</summary>
    private static string FilesTabsTitle => ShellStrings.WorkbenchFiles + " | " + InspectorStrings.ArtifactsTitle;

    /// <summary>The tabs the inspector tools group holds, in order: it has no single heading to name it.</summary>
    private static string BaseInspectorToolsTitle =>
        ShellStrings.WorkbenchTodo + " | " + ShellStrings.WorkbenchReview + " | " + ShellStrings.WorkbenchSpecTree;

    private void RefreshFixedTabTitle(string id, string title)
    {
        if (FindTab(id) is { } tab)
        {
            tab.Title = title;
        }
    }

    /// <summary>
    /// Re-reads the fixed titles after a language switch. A notification from another thread belongs to a layout whose
    /// window is gone; applying it would touch bound controls off their thread, so it is ignored - this
    /// layout lives on the thread that built it.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        RefreshTitles();
    }

    // ---------------------------------------------------------------- regions

    /// <summary>The regions in visual order, left to right. Swapping reorders this collection (Move, never Reset).</summary>
    public ObservableCollection<RegionModel> Order { get; } = [];

    public RegionModel Project => project;

    public RegionModel Main => main;

    public RegionModel Inspector => inspector;

    public RegionModel GetRegion(RegionRole role) => role switch
    {
        RegionRole.Project => project,
        RegionRole.Main => main,
        _ => inspector,
    };

    public int IndexOf(RegionRole role)
    {
        var order = Order;
        for (int i = 0; i < order.Count; i++)
        {
            if (order[i].Role == role)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The edge a side region's auto-hide strip and drawer use: the side of Main it currently sits on.</summary>
    public RegionEdge EdgeOf(RegionRole role) => role == RegionRole.Main
        ? throw new ArgumentException("Main has no auto-hide edge.", nameof(role))
        : IndexOf(role) < IndexOf(RegionRole.Main) ? RegionEdge.Left : RegionEdge.Right;

    /// <summary>Swaps two regions; widths travel with the regions. Then refits. A swap involving an auto-hidden region is refused (returns false).</summary>
    public bool SwapRegions(RegionRole a, RegionRole b)
    {
        if (a == b)
        {
            return false;
        }

        RegionModel first = GetRegion(a);
        RegionModel second = GetRegion(b);
        if (first.IsAutoHidden || second.IsAutoHidden)
        {
            return false;
        }

        int from = IndexOf(a);
        int to = IndexOf(b);
        if (from < 0 || to < 0)
        {
            return false;
        }

        Order.Move(from, to);
        Order.Move(from < to ? to - 1 : to + 1, from);

        OnPropertyChanged(nameof(IsPreviewLeftOfFiles));
        RecomposeVisibility();
        Fit();
        OnLayoutChanged();
        return true;
    }

    // ---------------------------------------------------------------- widths

    /// <summary>The width the workbench host was last arranged at.</summary>
    public double WindowWidth => windowWidth;

    /// <summary>Called by the host on every arrange with a new width; runs <see cref="RegionWidthSolver.Fit"/> (hide order Inspector, then Project).</summary>
    public void SetWindowWidth(double width)
    {
        if (!double.IsFinite(width) || width <= 0)
        {
            return;
        }

        if (Set(ref windowWidth, width, nameof(WindowWidth)))
        {
            Fit();
        }
    }

    /// <summary>Captures the start widths for a drag of the splitter between docked regions <paramref name="splitterIndex"/> and +1.</summary>
    public void BeginSplitterDrag(int splitterIndex)
    {
        dragCount = 0;
        dragMain = -1;
        dragSplitter = -1;
        isDragging = false;

        var order = Order;
        for (int i = 0; i < order.Count && dragCount < RegionCount; i++)
        {
            RegionModel region = order[i];
            if (region.IsAutoHidden)
            {
                continue;
            }

            dragRegions[dragCount] = region;
            dragStartWidths[dragCount] = region.Width;
            dragStartMins[dragCount] = MinWidthOf(region.Role);
            dragCollapsed[dragCount] = false;
            if (region.Role == RegionRole.Main)
            {
                dragMain = dragCount;
            }

            dragCount++;
        }

        dragSplitter = ResolveSplitterIndex(splitterIndex);
        isDragging = dragMain >= 0 && dragSplitter >= 0 && dragSplitter < dragCount - 1;
    }

    /// <summary>Applies <see cref="RegionWidthSolver.Drag"/> for the pointer offset since drag start; a collapse auto-hides the region.</summary>
    public void UpdateSplitterDrag(double delta)
    {
        if (!isDragging)
        {
            return;
        }

        int count = dragCount;
        RegionWidthSolver.Drag(
            dragStartWidths.AsSpan(0, count),
            dragStartMins.AsSpan(0, count),
            dragMain,
            dragSplitter,
            delta,
            dragOutWidths.AsSpan(0, count),
            dragOutCollapsed.AsSpan(0, count));

        bool anyCollapsed = false;
        for (int k = 0; k < count; k++)
        {
            RegionModel region = dragRegions[k]!;
            region.Width = dragOutWidths[k];

            bool collapse = dragOutCollapsed[k];
            if (collapse != dragCollapsed[k])
            {
                dragCollapsed[k] = collapse;
                region.IsAutoHidden = collapse;
            }

            anyCollapsed |= collapse;
        }

        if (anyCollapsed)
        {
            Fit();
        }
    }

    /// <summary>Ends the drag and raises <see cref="LayoutChanged"/> once (not on every move).</summary>
    public void EndSplitterDrag()
    {
        if (!isDragging)
        {
            return;
        }

        isDragging = false;
        dragSplitter = -1;
        Fit();
        OnLayoutChanged();
    }

    /// <summary>
    /// Ends a panel splitter drag. The splitter writes through the <see cref="PreviewWidth"/>, <see cref="BottomHeight"/>
    /// and <see cref="InspectorSplitRatio"/> setters while it moves, so the value already raised <see cref="LayoutChanged"/>
    /// on the last change; this final raise makes the snapshot trigger independent of that, mirroring
    /// <see cref="EndSplitterDrag"/> (a drag whose last moves were all clamped still gets its final state saved).
    /// </summary>
    public void EndPanelSplitterDrag() => OnLayoutChanged();

    /// <summary>Effective minimum width of a region; the Inspector's grows by the preview column while the preview group is open in it.</summary>
    public double MinWidthOf(RegionRole role) => role switch
    {
        RegionRole.Project => WorkbenchMetrics.SideMinWidth,
        RegionRole.Main => WorkbenchMetrics.MainMinWidth,
        _ => WorkbenchMetrics.SideMinWidth
            + (previewTabs.IsVisible ? WorkbenchMetrics.PreviewMinWidth + WorkbenchMetrics.PanelSplitterWidth : 0),
    };

    // ---------------------------------------------------------------- auto-hide and drawers

    /// <summary>Pins (false) or auto-hides (true) a side region. Pinning refits with that region protected.</summary>
    public void SetAutoHidden(RegionRole role, bool autoHidden)
    {
        if (role == RegionRole.Main)
        {
            return;
        }

        RegionModel region = GetRegion(role);
        if (region.IsAutoHidden == autoHidden)
        {
            return;
        }

        region.IsAutoHidden = autoHidden;
        if (DrawerPanel?.Region == role)
        {
            DrawerPanel = null;
        }

        if (autoHidden)
        {
            Fit();
        }
        else
        {
            Fit(IndexOf(role));
        }

        OnLayoutChanged();
    }

    /// <summary>
    /// The panel the open drawer shows over Main, or null. A drawer holds one panel, not the whole region: the strip tab
    /// names the panel the user asked for.
    /// </summary>
    public PanelModel? DrawerPanel
    {
        get => drawerPanel;
        private set => Set(ref drawerPanel, value);
    }

    /// <summary>
    /// Opens the drawer on this panel, switches it when another panel of an auto-hidden region is asked for, and closes it
    /// when the panel is already the one on show. A minimized panel is restored first: the drawer has no splitter to drag,
    /// so a panel folded to its title bar would leave the drawer almost empty.
    /// </summary>
    public void ToggleDrawer(PanelModel panel)
    {
        ArgumentNullException.ThrowIfNull(panel);
        if (panel.Region == RegionRole.Main || !GetRegion(panel.Region).IsAutoHidden)
        {
            return;
        }

        if (ReferenceEquals(DrawerPanel, panel))
        {
            DrawerPanel = null;
            return;
        }

        if (panel.IsMinimized)
        {
            ToggleMinimize(panel);
        }

        DrawerPanel = panel;
    }

    public void CloseDrawer() => DrawerPanel = null;

    // ---------------------------------------------------------------- panels

    public PanelModel ProjectPanel => projectPanel;

    /// <summary>The general-chats panel above the projects; null when the layout was built without one.</summary>
    public PanelModel? GeneralPanel => generalPanel;

    /// <summary>The files/artifacts group of the inspector column: two fixed tabs on one title row.</summary>
    public TabGroupModel InspectorFiles => fileTabs;

    /// <summary>The group's files tab (the 文件 page).</summary>
    public TabModel FilesTab => fileTabs.Tabs[0];

    /// <summary>The group's artifacts tab (the 产物 page).</summary>
    public TabModel ArtifactsTab => fileTabs.Tabs[1];

    /// <summary>Session tabs.</summary>
    public TabGroupModel MainTabs => mainTabs;

    /// <summary>Sub-agent tabs (later also terminals); hidden while it has neither a docked tab nor a kept-visible tool.</summary>
    public TabGroupModel BottomTabs => bottomTabs;

    /// <summary>File previews and the fixed changes tab; open only while it has a tab.</summary>
    public TabGroupModel PreviewTabs => previewTabs;

    /// <summary>TODO | review | spec tree.</summary>
    public TabGroupModel InspectorTools => inspectorTools;

    public void ToggleMinimize(PanelModel panel)
    {
        if (panel is null)
        {
            return;
        }

        if (panel.IsMinimized)
        {
            // The bottom group's own button always acts: opening it records the wish, and a group with nothing docked
            // keeps its empty body up until a tab arrives.
            if (ReferenceEquals(panel, bottomTabs))
            {
                IsBottomMinimized = false;
                bottomOpenWhileEmpty = !bottomTabs.HasDockedTab;
            }

            panel.IsMinimized = false;
            RefreshMinimizeStates();
            return;
        }

        if (!panel.CanMinimize || !panel.IsVisible)
        {
            return;
        }

        if (ReferenceEquals(panel, bottomTabs))
        {
            bottomOpenWhileEmpty = false;
        }

        panel.IsMinimized = true;
        RefreshMinimizeStates();
    }

    /// <summary>
    /// Sets the preview column width from a splitter drag. The splitter has already clamped it to the space it can give the
    /// column (its track: the inspector's own rect when pinned, the drawer's content when the drawer holds it), so this only
    /// keeps the column from falling below its minimum - clamping against the docked region here would freeze the drag in a
    /// drawer whose region is narrower than the drawer.
    /// </summary>
    public void ResizePreviewColumn(double width)
    {
        if (!double.IsFinite(width))
        {
            return;
        }

        var clamped = Math.Max(WorkbenchMetrics.PreviewMinWidth, width);
        if (clamped == previewWidth)
        {
            return;
        }

        previewWidth = clamped;
        OnPropertyChanged(nameof(PreviewWidth));
        OnLayoutChanged();
    }

    /// <summary>True when the preview group sits left of the files column (Inspector right of Main), false when right of it.</summary>
    public bool IsPreviewLeftOfFiles => IndexOf(RegionRole.Inspector) > IndexOf(RegionRole.Main);

    /// <summary>Width of the preview column; opening the preview borrows it from Main (Main's minimum still holds).</summary>
    public double PreviewWidth
    {
        get => previewWidth;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            bool docked = inspectorHasPreviewColumn;
            double maximum = docked
                ? inspector.Width - WorkbenchMetrics.SideMinWidth - WorkbenchMetrics.PanelSplitterWidth
                : double.PositiveInfinity;
            double clamped = Math.Clamp(value, WorkbenchMetrics.PreviewMinWidth, Math.Max(WorkbenchMetrics.PreviewMinWidth, maximum));
            if (clamped == previewWidth)
            {
                return;
            }

            double delta = clamped - previewWidth;
            previewWidth = clamped;
            if (docked)
            {
                inspector.Width += delta;
                Fit(IndexOf(RegionRole.Inspector));
            }

            OnPropertyChanged();
            OnLayoutChanged();
        }
    }

    /// <summary>Share of the files panel in the Inspector's right column (files above, tools below), clamped by <see cref="WorkbenchMetrics.PanelMinHeight"/> in the view.</summary>
    public double InspectorSplitRatio
    {
        get => inspectorSplitRatio;
        set
        {
            if (!double.IsFinite(value) || value <= 0 || value >= 1)
            {
                return;
            }

            if (Set(ref inspectorSplitRatio, value))
            {
                OnLayoutChanged();
            }
        }
    }

    /// <summary>Share of the Project region's first panel (the projects) above the general chats; the line between them is draggable.</summary>
    public double ProjectSplitRatio
    {
        get => projectSplitRatio;
        set
        {
            if (!double.IsFinite(value) || value <= 0 || value >= 1)
            {
                return;
            }

            if (Set(ref projectSplitRatio, value))
            {
                OnLayoutChanged();
            }
        }
    }

    /// <summary>
    /// Height the Inspector column last gave one of the panels below the files panel, or 0 for a panel the user never dragged;
    /// the presenter turns these into weights (<see cref="PanelStackSolver"/>), so they only have to keep their proportions.
    /// </summary>
    public double BelowPanelHeight(string panelId) =>
        belowHeights.TryGetValue(panelId, out var height) ? height : 0;

    /// <summary>
    /// Writes back the pair either side of a dragged line in the Inspector column's stack. The two heights keep the sum they
    /// had before the drag (the splitter already clamped them), and the change raises <see cref="LayoutChanged"/> so the
    /// snapshot debounce picks it up like any other panel splitter drag.
    /// </summary>
    public void SetBelowPanelHeights(string upperId, double upperHeight, string lowerId, double lowerHeight)
    {
        if (!IsLength(upperHeight) || !IsLength(lowerHeight) || upperHeight <= 0 || lowerHeight <= 0)
        {
            return;
        }

        if (belowHeights.TryGetValue(upperId, out var currentUpper)
            && belowHeights.TryGetValue(lowerId, out var currentLower)
            && Math.Abs(currentUpper - upperHeight) < 0.01
            && Math.Abs(currentLower - lowerHeight) < 0.01)
        {
            return;
        }

        belowHeights[upperId] = upperHeight;
        belowHeights[lowerId] = lowerHeight;
        // The PropertyChanged is what re-arranges the column while the pointer is down; LayoutChanged is the snapshot trigger.
        OnPropertyChanged();
        OnLayoutChanged();
    }

    /// <summary>"铺满主区": the preview group spreads over the whole Main region. Not persisted.</summary>
    public bool IsPreviewCoveringMain
    {
        get => isPreviewCoveringMain;
        private set => Set(ref isPreviewCoveringMain, value);
    }

    public void TogglePreviewCoverMain()
    {
        if (!previewTabs.IsVisible)
        {
            return;
        }

        IsPreviewCoveringMain = !IsPreviewCoveringMain;
    }

    // ---------------------------------------------------------------- bottom group

    /// <summary>Height of the bottom group when shown; kept while it is folded or empty so it pops up at the same height.</summary>
    public double BottomHeight
    {
        get => bottomHeight;
        set
        {
            if (!double.IsFinite(value) || value <= 0)
            {
                return;
            }

            if (Set(ref bottomHeight, value))
            {
                OnLayoutChanged();
            }
        }
    }

    /// <summary>
    /// The session's own wish to keep the bottom group at title-bar height: its title bar, tab strip and tools stay, its body
    /// gives the space back to Main. This is the same shrink the panel's own restore button drives (<see cref="ToggleMinimize"/>) -
    /// there is no second, strip-shaped collapsed form, so the composer's background-task toggle and that button are two
    /// entries to one state. The group starts minimized, and a group with no docked tab is minimized regardless
    /// (see <see cref="ApplyBottomMinimize"/>).
    /// </summary>
    public bool IsBottomMinimized
    {
        get => bottomMinimized;
        set
        {
            // An unchanged write is the shell's idempotent sync, not a session's choice: it must not end the hand-opened
            // empty state. A changed write IS the shell pointing the group at a wish, so that state is a moment and
            // does not travel along - the switch itself ends it (<see cref="DropBottomHandOpen"/>).
            if (bottomMinimized == value)
            {
                return;
            }

            bottomOpenWhileEmpty = false;
            Set(ref bottomMinimized, value);
            ApplyBottomMinimize();
            OnLayoutChanged();
        }
    }

    /// <summary>
    /// Ends a hand-opened empty body without touching the wish: the group is being pointed at another session's sub-agent
    /// world, and the empty state the session before had opened by hand is not that session's to inherit.
    /// </summary>
    public void DropBottomHandOpen()
    {
        if (!bottomOpenWhileEmpty)
        {
            return;
        }

        bottomOpenWhileEmpty = false;
        ApplyBottomMinimize();
        OnLayoutChanged();
    }

    /// <summary>
    /// True while the bottom group shows its body: a tab is docked and nobody collapsed it. It follows the group's own state,
    /// so a group with nothing docked reads closed - that is what the composer's sub-agent chip paints.
    /// </summary>
    public bool IsBottomBodyOpen => bottomTabs.IsVisible && !bottomTabs.IsMinimized;

    /// <summary>
    /// Opens the bottom group's body from outside its own title bar - the composer's sub-agent chip. The session's wish
    /// is recorded the way the shell records every reveal, and a group with nothing docked opens onto its empty state
    /// (what its own restore button does) instead of folding straight back: the chip is drawn whenever the session has
    /// sub-agent activity, so a click that could not reach the body would be a dead button.
    /// </summary>
    public void RevealBottomBody()
    {
        if (!bottomTabs.IsVisible)
        {
            return;
        }

        // The wish first, exactly as the shell records it - the setter clears any earlier hand-open, so the mark that
        // keeps an empty body up has to land after it.
        IsBottomMinimized = false;
        bottomOpenWhileEmpty = !bottomTabs.HasDockedTab;
        ApplyBottomMinimize();
        OnLayoutChanged();
    }

    /// <summary>
    /// The bottom group's minimize state, and its only writer. The body shows while a tab is docked in the group and the
    /// session has restored it; the intent starts minimized, so a tab docking into a session nobody expanded stays folded.
    /// A group living on its title-bar tools alone (the finished sub-agent dropdown, the new-terminal tool) has nothing to
    /// expand, so it folds to its title bar - unless the user just opened it from its own button, which then shows the
    /// group's empty state. Nothing here asks for an expanded peer: the title bar's restore button is drawn and clickable
    /// in every one of these states, so a Main holding only title bars is never a dead end.
    /// </summary>
    private void ApplyBottomMinimize()
    {
        if (!bottomTabs.IsVisible)
        {
            // Out of the layout, the group has no body and no title bar to carry: a hand-opened empty state cannot survive it.
            bottomOpenWhileEmpty = false;
            bottomTabs.IsMinimized = false;
            bottomTabs.CanMinimize = false;
            return;
        }

        bool hasTab = bottomTabs.HasDockedTab;
        // A tab docking ends the hand-opened state of an empty group: from here the fold follows the intent and the tabs again.
        if (hasTab)
        {
            bottomOpenWhileEmpty = false;
        }

        bottomTabs.IsMinimized = bottomMinimized || (!hasTab && !bottomOpenWhileEmpty);
        bottomTabs.CanMinimize = true;
    }

    // ---------------------------------------------------------------- tabs

    /// <summary>
    /// Opens (or, for an id already present, re-binds content/title and activates) a tab in <paramref name="group"/>.
    /// Opening the first preview tab opens the preview group and borrows its width from Main; <paramref name="index"/> null appends.
    /// </summary>
    public TabModel OpenTab(TabGroupModel group, string id, TabKind kind, object content, string title, bool activate = true, bool closable = true, int? index = null)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(id);

        TabModel? existing = FindTabIn(group, id);
        if (existing is not null)
        {
            existing.Content = content;
            existing.Title = title;
            if (activate)
            {
                ActivateTab(existing);
            }

            OnLayoutChanged();
            return existing;
        }

        var tab = CreateTab(id, kind, content, title, closable, group);
        if (index is int position)
        {
            group.Tabs.Insert(Math.Clamp(position, 0, group.Tabs.Count), tab);
        }
        else
        {
            group.Tabs.Add(tab);
        }

        RecomposeVisibility();

        if (activate || group.ActiveTab is null)
        {
            ActivateTab(tab);
        }

        OnLayoutChanged();
        return tab;
    }

    public TabModel? FindTab(string id)
    {
        var all = groups;
        for (int g = 0; g < all.Length; g++)
        {
            TabModel? found = FindTabIn(all[g], id);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Gives a tab a new id in place: the preview file tab the user started editing becomes a pinned tab without its
    /// content, editor and language session being torn down and rebuilt. The next snapshot records it as pinned.
    /// </summary>
    public void RekeyTab(TabModel tab, string id)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (string.Equals(tab.Id, id, StringComparison.Ordinal))
        {
            return;
        }

        tab.Id = id;
        for (int i = 0; i < Floating.Count; i++)
        {
            if (ReferenceEquals(Floating[i].Tab, tab))
            {
                Floating[i].Id = id;
            }
        }

        OnLayoutChanged();
    }

    /// <summary>
    /// A click on a tab header: activates the tab and, when it sits in a minimized bottom group, restores that group's body
    /// (also for the already-active tab). Programmatic activation stays <see cref="ActivateTab"/>, which never changes the
    /// minimized state - the sub-agent sync re-opens its tabs all the time.
    /// </summary>
    public void ActivateTabByUser(TabModel tab)
    {
        ActivateTab(tab);
        if (tab is { IsFloating: false } && ReferenceEquals(tab.Group, BottomTabs) && IsBottomMinimized)
        {
            IsBottomMinimized = false;
        }
    }

    public static void ActivateTab(TabModel tab)
    {
        if (tab is null || tab.IsFloating || tab.Group is not { } group || group.ActiveTab == tab)
        {
            return;
        }

        if (group.Tabs.IndexOf(tab) < 0)
        {
            return;
        }

        group.ActiveTab = tab;
    }

    /// <summary>
    /// Removes the tab (closing its floating window if any) and raises <see cref="TabClosed"/>. Closing the last preview tab
    /// closes the preview group; its borrowed width returns to Main once the preview group stops being docked-visible.
    /// </summary>
    public void CloseTab(TabModel tab)
    {
        if (tab is null || tab.Group is not { } group)
        {
            return;
        }

        int index = group.Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        bool wasActive = group.ActiveTab == tab;
        group.Tabs.RemoveAt(index);
        RemoveFloating(tab);

        if (wasActive)
        {
            group.ActiveTab = NeighbourTab(group, index);
        }

        tab.Group = null;

        RecomposeVisibility();

        tabClosed?.Invoke(this, tab);
        OnLayoutChanged();
    }

    /// <summary>Reorders within one group only; tabs never change group.</summary>
    public void MoveTab(TabGroupModel group, int fromIndex, int toIndex)
    {
        if (group is null)
        {
            return;
        }

        var tabs = group.Tabs;
        if (tabs.Count == 0)
        {
            return;
        }

        int from = Math.Clamp(fromIndex, 0, tabs.Count - 1);
        int to = Math.Clamp(toIndex, 0, tabs.Count - 1);
        if (from == to)
        {
            return;
        }

        tabs.Move(from, to);
        OnLayoutChanged();
    }

    // ---------------------------------------------------------------- floating

    public ObservableCollection<FloatingItem> Floating { get; } = [];

    /// <summary>
    /// Moves a tab to a window of its own; the group activates its neighbour. A page of the files/artifacts group takes the
    /// preview column with it - that is the column beside it, and the window it opens in is sized for both. <paramref name="geometry"/>
    /// null uses the default size for the kind of window this is.
    /// </summary>
    public FloatingItem FloatTab(TabModel tab, FloatGeometry? geometry = null)
    {
        ArgumentNullException.ThrowIfNull(tab);

        for (int i = 0; i < Floating.Count; i++)
        {
            if (Floating[i].Tab == tab)
            {
                return Floating[i];
            }
        }

        // Only one window can hold the preview group: the first page to float takes it, the other page floats alone.
        bool ridesPreview = RidesPreview(tab);
        var (width, height) = PageWindowSize(ridesPreview);
        var item = new FloatingItem(
            tab,
            ridesPreview ? previewTabs : null,
            geometry ?? FloatGeometry.Default(width, height));
        Subscribe(item);
        Floating.Add(item);
        tab.IsFloating = true;
        previewTabs.IsFloating |= ridesPreview;

        if (tab.Group is { } group && group.ActiveTab == tab)
        {
            group.ActiveTab = NeighbourTab(group, group.Tabs.IndexOf(tab));
        }

        RecomposeVisibility();
        OnLayoutChanged();
        return item;
    }

    /// <summary>Returns a floating item to its slot ("停靠" button or the window closing). During shutdown it is kept floating so the snapshot records it.</summary>
    public void Dock(FloatingItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (IsShuttingDown || Floating.IndexOf(item) < 0)
        {
            return;
        }

        Unsubscribe(item);
        Floating.Remove(item);

        item.Tab.IsFloating = false;
        if (item.Tab.Group is { } group && group.Tabs.IndexOf(item.Tab) >= 0)
        {
            group.ActiveTab = item.Tab;
        }

        if (item.PreviewTabs is { } preview)
        {
            preview.IsFloating = false;
        }

        RecomposeVisibility();
        GrowInspectorToMinimum();
        OnLayoutChanged();
    }

    /// <summary>
    /// The size a window is opened at when the caller only knows where it goes (the tab drag-out): the default for the kind of
    /// window this is, i.e. wide enough for the preview column when the tab takes it.
    /// </summary>
    public (double Width, double Height) FloatingSizeFor(TabModel tab) => PageWindowSize(RidesPreview(tab));

    private bool RidesPreview(TabModel tab) => ReferenceEquals(tab.Group, fileTabs) && !previewTabs.IsFloating;

    private static (double Width, double Height) PageWindowSize(bool ridesPreview) => ridesPreview
        ? (WorkbenchMetrics.FloatingFilesWidth, WorkbenchMetrics.FloatingFilesHeight)
        : (WorkbenchMetrics.FloatingTabWidth, WorkbenchMetrics.FloatingTabHeight);

    /// <summary>Set by the window before it closes; from then on closing floating windows does not dock them.</summary>
    public bool IsShuttingDown { get; set; }

    /// <summary>
    /// Asked before a tab is closed by its strip: returning false vetoes the close, so a feature can put a question to the
    /// user first (the terminal asks whether to end a running program). Null means every close is allowed. The strip is the
    /// only caller; <see cref="CloseTab"/> itself stays unconditional because the view models close their own tabs.
    /// </summary>
    public Func<TabModel, Task<bool>>? TabCloseRequested { get; set; }
    public Func<TabModel, Task<bool>>? ContentCloseGuard { get; set; }
    private readonly SemaphoreSlim closeGate = new(1, 1);

    public async Task<bool> TryCloseTabAsync(TabModel tab)
    {
        await closeGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (tab.Group is null)
            {
                return true;
            }

            if (!await RequestCloseAsync(tab).ConfigureAwait(true))
            {
                return false;
            }

            CloseTab(tab);
            return true;
        }
        finally
        {
            closeGate.Release();
        }
    }

    public async Task<bool> RequestCloseAsync(TabModel tab)
    {
        if (TabCloseRequested is { } terminal && !await terminal(tab).ConfigureAwait(true))
        {
            return false;
        }

        return ContentCloseGuard is not { } guard || await guard(tab).ConfigureAwait(true);
    }

    // ---------------------------------------------------------------- persistence and events

    public LayoutSnapshot Capture()
    {
        var snapshot = new LayoutSnapshot { Version = LayoutSnapshot.CurrentVersion };

        var order = Order;
        for (int i = 0; i < order.Count; i++)
        {
            RegionModel region = order[i];
            string role = RoleName(region.Role);
            snapshot.Order.Add(role);
            snapshot.Regions.Add(new RegionSnapshot
            {
                Role = role,
                Width = region.Role == RegionRole.Inspector && previewTabs.IsVisible
                    ? Math.Max(WorkbenchMetrics.SideMinWidth, region.Width - previewWidth)
                    : region.Width,
                AutoHidden = region.IsAutoHidden,
            });
        }

        snapshot.PreviewWidth = previewWidth;
        snapshot.InspectorSplitRatio = inspectorSplitRatio;
        snapshot.ProjectSplitRatio = projectSplitRatio;
        foreach (var pair in belowHeights)
        {
            snapshot.BelowHeights[pair.Key] = pair.Value;
        }
        snapshot.BottomHeight = bottomHeight;
        snapshot.BottomMinimized = bottomMinimized;

        var tools = inspectorTools.Tabs;
        for (int i = 0; i < tools.Count; i++)
        {
            snapshot.ToolsOrder.Add(tools[i].Id);
        }

        snapshot.ToolsActive = inspectorTools.ActiveTab?.Id;

        for (int i = 0; i < Floating.Count; i++)
        {
            FloatingItem item = Floating[i];
            FloatGeometry geometry = item.Geometry;
            snapshot.Floating.Add(new FloatingSnapshot
            {
                Id = item.Id,
                X = Placed(geometry.X),
                Y = Placed(geometry.Y),
                Width = geometry.Width,
                Height = geometry.Height,
                IsMaximized = geometry.IsMaximized,
            });
        }

        return snapshot;
    }

    /// <summary>Applies the region part of a v3 snapshot; unknown ids are dropped and missing parts keep their default.</summary>
    public void Apply(LayoutSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        ApplyOrder(snapshot.Order);

        if (IsLength(snapshot.PreviewWidth))
        {
            previewWidth = Math.Max(WorkbenchMetrics.PreviewMinWidth, snapshot.PreviewWidth);
        }

        if (IsLength(snapshot.InspectorSplitRatio) && snapshot.InspectorSplitRatio < 1)
        {
            inspectorSplitRatio = snapshot.InspectorSplitRatio;
        }

        if (IsLength(snapshot.ProjectSplitRatio) && snapshot.ProjectSplitRatio < 1)
        {
            projectSplitRatio = snapshot.ProjectSplitRatio;
        }

        // Ids are the panels' own, so a stored height only applies while that panel still exists in that column; anything else
        // is dropped and the panel takes a default share.
        belowHeights.Clear();
        var inspectorPanels = GetRegion(RegionRole.Inspector).Panels;
        for (var i = 0; i < inspectorPanels.Count; i++)
        {
            if (snapshot.BelowHeights.TryGetValue(inspectorPanels[i].Id, out var height) && IsLength(height) && height > 0)
            {
                belowHeights[inspectorPanels[i].Id] = height;
            }
        }

        if (IsLength(snapshot.BottomHeight))
        {
            bottomHeight = snapshot.BottomHeight;
        }

        bottomMinimized = snapshot.BottomMinimized;

        ApplyRegions(snapshot.Regions);
        ApplyTools(snapshot.ToolsOrder, snapshot.ToolsActive);

        OnPropertyChanged(nameof(PreviewWidth));
        OnPropertyChanged(nameof(InspectorSplitRatio));
        OnPropertyChanged(nameof(ProjectSplitRatio));
        OnPropertyChanged(nameof(BottomHeight));
        OnPropertyChanged(nameof(IsBottomMinimized));
        OnPropertyChanged(nameof(IsPreviewLeftOfFiles));

        RecomposeVisibility();
        if (windowWidth > 0)
        {
            Fit();
        }

        OnLayoutChanged();
    }

    /// <summary>Re-floats the windows of the snapshot whose tabs exist by now (call after the open tabs are restored).</summary>
    public void ApplyFloating(LayoutSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Floating is null)
        {
            return;
        }

        for (int i = 0; i < snapshot.Floating.Count; i++)
        {
            FloatingSnapshot entry = snapshot.Floating[i];
            if (entry is null || string.IsNullOrEmpty(entry.Id))
            {
                continue;
            }

            // The files page used to be keyed on the panel it lived in; a snapshot from before the group restores onto the page.
            TabModel? tab = entry.Id == WorkbenchIds.InspectorFiles ? fileTabs.Tabs[0] : FindTab(entry.Id);
            if (tab is null || tab.IsFloating)
            {
                continue;
            }

            var (width, height) = FloatingSizeFor(tab);
            FloatTab(tab, GeometryOf(entry, width, height));
        }
    }

    public event EventHandler<TabModel>? TabClosed
    {
        add => tabClosed += value;
        remove => tabClosed -= value;
    }

    /// <summary>Raised when any group's active tab changes; the view model follows the main group to switch sessions.</summary>
    public event EventHandler<TabModel>? ActiveTabChanged
    {
        add => activeTabChanged += value;
        remove => activeTabChanged -= value;
    }

    /// <summary>Raised after a change the snapshot records (debounced by the caller).</summary>
    public event EventHandler? LayoutChanged
    {
        add => layoutChanged += value;
        remove => layoutChanged -= value;
    }

    // ---------------------------------------------------------------- helpers

    private static TabModel CreateTab(string id, TabKind kind, object content, string title, bool closable, TabGroupModel group) =>
        new(id, kind, content, title)
        {
            IsClosable = closable,
            Group = group,
        };

    private static TabModel? FindTabIn(TabGroupModel group, string id)
    {
        var tabs = group.Tabs;
        for (int i = 0; i < tabs.Count; i++)
        {
            if (string.Equals(tabs[i].Id, id, StringComparison.Ordinal))
            {
                return tabs[i];
            }
        }

        return null;
    }

    private static TabModel? NeighbourTab(TabGroupModel group, int index)
    {
        var tabs = group.Tabs;
        for (int i = Math.Max(0, index); i < tabs.Count; i++)
        {
            if (!tabs[i].IsFloating)
            {
                return tabs[i];
            }
        }

        for (int i = Math.Min(index - 1, tabs.Count - 1); i >= 0; i--)
        {
            if (!tabs[i].IsFloating)
            {
                return tabs[i];
            }
        }

        return null;
    }

    private static bool IsLength(double value) => double.IsFinite(value) && value > 0;

    private static double? Placed(double value) => double.IsFinite(value) ? value : null;

    private static string RoleName(RegionRole role) => role switch
    {
        RegionRole.Project => nameof(RegionRole.Project),
        RegionRole.Main => nameof(RegionRole.Main),
        _ => nameof(RegionRole.Inspector),
    };

    private static bool TryParseRole(string? name, out RegionRole role)
    {
        if (string.Equals(name, nameof(RegionRole.Project), StringComparison.Ordinal))
        {
            role = RegionRole.Project;
            return true;
        }

        if (string.Equals(name, nameof(RegionRole.Main), StringComparison.Ordinal))
        {
            role = RegionRole.Main;
            return true;
        }

        if (string.Equals(name, nameof(RegionRole.Inspector), StringComparison.Ordinal))
        {
            role = RegionRole.Inspector;
            return true;
        }

        role = default;
        return false;
    }

    private static FloatGeometry GeometryOf(FloatingSnapshot entry, double defaultWidth, double defaultHeight) =>
        new(
            entry.X is { } x && double.IsFinite(x) ? x : double.NaN,
            entry.Y is { } y && double.IsFinite(y) ? y : double.NaN,
            IsLength(entry.Width) ? entry.Width : defaultWidth,
            IsLength(entry.Height) ? entry.Height : defaultHeight,
            entry.IsMaximized);

    private int ResolveSplitterIndex(int index)
    {
        if (dragCount < 2)
        {
            return -1;
        }

        int dockedUpTo = 0;
        var order = Order;
        for (int i = 0; i <= index && i < order.Count; i++)
        {
            if (!order[i].IsAutoHidden)
            {
                dockedUpTo++;
            }
        }

        int fromVisual = dockedUpTo - 1;
        if (fromVisual >= 0 && fromVisual < dragCount - 1)
        {
            return fromVisual;
        }

        return index >= 0 && index < dragCount - 1 ? index : -1;
    }

    private void Fit(int protectedIndex = -1)
    {
        if (!(windowWidth > 0) || !double.IsFinite(windowWidth))
        {
            return;
        }

        Span<double> widths = stackalloc double[RegionCount];
        Span<double> minWidths = stackalloc double[RegionCount];
        Span<bool> hidden = stackalloc bool[RegionCount];
        Span<RegionEdge> edges = stackalloc RegionEdge[RegionCount];
        Span<int> shrinkOrder = stackalloc int[2];
        Span<double> outWidths = stackalloc double[RegionCount];
        Span<bool> outHidden = stackalloc bool[RegionCount];

        var order = Order;
        for (int i = 0; i < order.Count && i < RegionCount; i++)
        {
            RegionModel region = order[i];
            widths[i] = region.Width;
            minWidths[i] = MinWidthOf(region.Role);
            hidden[i] = region.IsAutoHidden;
            edges[i] = region.Role == RegionRole.Main ? RegionEdge.Left : EdgeOf(region.Role);
        }

        shrinkOrder[0] = IndexOf(RegionRole.Inspector);
        shrinkOrder[1] = IndexOf(RegionRole.Project);

        RegionWidthSolver.Fit(
            widths,
            minWidths,
            hidden,
            edges,
            IndexOf(RegionRole.Main),
            shrinkOrder,
            protectedIndex,
            windowWidth,
            outWidths,
            outHidden);

        for (int i = 0; i < order.Count && i < RegionCount; i++)
        {
            order[i].Width = outWidths[i];
            order[i].IsAutoHidden = outHidden[i];
        }

        RecomposeVisibility();
    }

    private void GrowInspectorToMinimum()
    {
        double minimum = MinWidthOf(RegionRole.Inspector);
        if (inspector.Width >= minimum)
        {
            return;
        }

        inspector.Width = minimum;
        Fit(IndexOf(RegionRole.Inspector));
    }

    /// <summary>
    /// Adds the preview column to the Inspector's width when the preview group becomes docked-visible, or gives it back
    /// to Main when it stops being docked-visible. The single place the borrowed width is added or removed, so floating
    /// the files panel, floating the last preview tab, or closing it all return the same width.
    /// </summary>
    private void AdjustInspectorForPreview(bool include)
    {
        if (include == inspectorHasPreviewColumn)
        {
            return;
        }

        inspectorHasPreviewColumn = include;
        if (include)
        {
            inspector.Width += previewWidth;
            Fit(IndexOf(RegionRole.Inspector));
        }
        else
        {
            inspector.Width = Math.Max(WorkbenchMetrics.SideMinWidth, inspector.Width - previewWidth);
            Fit();
        }
    }

    private void RecomposeVisibility()
    {
        // A group with every page in a window of its own has nothing left to show: its title row would be an empty strip.
        fileTabs.IsVisible = fileTabs.HasDockedTab;

        bool previewVisible = !previewTabs.IsFloating && previewTabs.HasDockedTab;
        bool wasPreviewVisible = previewTabs.IsVisible;
        previewTabs.IsVisible = previewVisible;
        if (previewVisible != wasPreviewVisible)
        {
            AdjustInspectorForPreview(previewVisible);
        }

        bool hasContent = bottomTabs.HasDockedTab || bottomTabs.KeepsVisibleWhenEmpty;
        bottomTabs.IsVisible = hasContent;

        RefreshMinimizeStates();

        if (!previewTabs.IsVisible)
        {
            IsPreviewCoveringMain = false;
        }

        // The one place a drawer loses its panel: the panel stopped being visible (a closed preview group, floated files),
        // or its region got pinned again. A drawer without a panel it can show is a drawer that may not stay open.
        if (DrawerPanel is { } open && (!open.IsVisible || !GetRegion(open.Region).IsAutoHidden))
        {
            DrawerPanel = null;
        }
    }

    /// <summary>Recomputes which panels may shrink and which do, across all three regions.</summary>
    private void RefreshMinimizeStates()
    {
        UpdateCanMinimize(project);
        UpdateCanMinimize(main);
        UpdateCanMinimize(inspector);
        ApplyBottomMinimize();
    }

    private void UpdateCanMinimize(RegionModel region)
    {
        var panels = region.Panels;
        int visible = 0;
        for (int i = 0; i < panels.Count; i++)
        {
            if (panels[i].IsVisible)
            {
                visible++;
            }
        }

        for (int i = 0; i < panels.Count; i++)
        {
            PanelModel panel = panels[i];
            // The bottom group answers to its tabs, so ApplyBottomMinimize is its only writer.
            if (ReferenceEquals(panel, bottomTabs))
            {
                continue;
            }

            // Main is allowed to sit on nothing but its title bars: both of its panels fold on request and both restore
            // buttons are drawn and clickable in every state, so a folded Main costs no way back. The side regions still keep
            // one panel expanded - their panels share one column, and folding the last one would leave nothing to drag a
            // splitter from. Both of Main's panels must still be on screen: with one of them gone, a fold would leave a
            // full-size empty card under a title bar, since the region places the only panel over the whole body.
            if (ReferenceEquals(region, main))
            {
                panel.CanMinimize = panel.IsVisible && visible > 1;
                if (!panel.CanMinimize)
                {
                    panel.IsMinimized = false;
                }

                continue;
            }

            if (!panel.IsVisible || visible < 2)
            {
                panel.IsMinimized = false;
                panel.CanMinimize = false;
                continue;
            }

            bool hasPeer = HasExpandedPeer(region, panel);
            if (panel.IsMinimized && !hasPeer)
            {
                panel.IsMinimized = false;
            }

            panel.CanMinimize = panel.IsMinimized || hasPeer;
        }
    }

    private bool HasExpandedPeer(RegionModel region, PanelModel panel)
    {
        var panels = region.Panels;
        for (int i = 0; i < panels.Count; i++)
        {
            PanelModel other = panels[i];
            if (ReferenceEquals(other, panel) || !other.IsVisible || other.IsMinimized)
            {
                continue;
            }

            if (ReferenceEquals(region, inspector) && ReferenceEquals(other, previewTabs) && !ReferenceEquals(panel, previewTabs))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private void Subscribe(FloatingItem item) => item.PropertyChanged += OnFloatingItemChanged;

    private void Unsubscribe(FloatingItem item) => item.PropertyChanged -= OnFloatingItemChanged;

    private void RemoveFloating(TabModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        for (int i = Floating.Count - 1; i >= 0; i--)
        {
            if (Floating[i].Tab != tab)
            {
                continue;
            }

            Unsubscribe(Floating[i]);
            Floating.RemoveAt(i);
            return;
        }
    }

    private void ApplyOrder(List<string> order)
    {
        if (order is null || order.Count != RegionCount)
        {
            return;
        }

        Span<bool> seen = stackalloc bool[RegionCount];
        for (int i = 0; i < order.Count; i++)
        {
            if (!TryParseRole(order[i], out RegionRole role) || seen[(int)role])
            {
                return;
            }

            seen[(int)role] = true;
        }

        for (int target = 0; target < order.Count; target++)
        {
            // An entry that does not parse keeps the default role and is ordered like any other, exactly as before
            // this line was made explicit.
            _ = TryParseRole(order[target], out RegionRole role);
            int current = IndexOf(role);
            if (current >= 0 && current != target)
            {
                Order.Move(current, target);
            }
        }

        OnPropertyChanged(nameof(IsPreviewLeftOfFiles));
    }

    private void ApplyRegions(List<RegionSnapshot> regions)
    {
        if (regions is null)
        {
            return;
        }

        for (int i = 0; i < regions.Count; i++)
        {
            RegionSnapshot entry = regions[i];
            if (entry is null || !TryParseRole(entry.Role, out RegionRole role))
            {
                continue;
            }

            RegionModel region = GetRegion(role);
            if (IsLength(entry.Width))
            {
                region.Width = role == RegionRole.Inspector && previewTabs.IsVisible
                    ? entry.Width + previewWidth
                    : entry.Width;
            }

            if (role != RegionRole.Main)
            {
                region.IsAutoHidden = entry.AutoHidden;
            }
        }
    }

    private void ApplyTools(List<string> order, string? active)
    {
        var tabs = inspectorTools.Tabs;
        if (order is { Count: > 0 })
        {
            var ordered = new List<TabModel>(tabs.Count);
            for (int i = 0; i < order.Count; i++)
            {
                TabModel? tab = FindTabIn(inspectorTools, order[i]);
                if (tab is not null && !ordered.Contains(tab))
                {
                    ordered.Add(tab);
                }
            }

            for (int i = 0; i < tabs.Count; i++)
            {
                if (!ordered.Contains(tabs[i]))
                {
                    ordered.Add(tabs[i]);
                }
            }

            for (int target = 0; target < ordered.Count; target++)
            {
                int current = tabs.IndexOf(ordered[target]);
                if (current >= 0 && current != target)
                {
                    tabs.Move(current, target);
                }
            }
        }

        if (active is not null && FindTabIn(inspectorTools, active) is { } activeTab)
        {
            inspectorTools.ActiveTab = activeTab;
        }
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TabGroupModel group)
        {
            return;
        }

        if (e.PropertyName == nameof(TabGroupModel.KeepsVisibleWhenEmpty))
        {
            RecomposeVisibility();
            return;
        }

        // The chip reads whether the group's body is on screen, which moves with either flag.
        if (ReferenceEquals(group, bottomTabs) &&
            e.PropertyName is nameof(TabGroupModel.IsMinimized) or nameof(TabGroupModel.IsVisible))
        {
            OnPropertyChanged(nameof(IsBottomBodyOpen));
        }

        // The group's own restore button (or the layout clearing a stale minimize) moves the intent with it, so the
        // composer toggle and the title bar never disagree. The fold the layout forces on a group with nothing docked
        // is not the user's choice - the composer's chip reaches the body through RevealBottomBody, not through this -
        // so it must stay out of the intent.
        if (e.PropertyName == nameof(TabGroupModel.IsMinimized) && ReferenceEquals(group, bottomTabs) &&
            bottomMinimized != bottomTabs.IsMinimized)
        {
            if (!bottomTabs.HasDockedTab)
            {
                return;
            }

            bottomMinimized = bottomTabs.IsMinimized;
            OnPropertyChanged(nameof(IsBottomMinimized));
            OnLayoutChanged();
        }

        if (e.PropertyName != nameof(TabGroupModel.ActiveTab))
        {
            return;
        }

        if (group.ActiveTab is { IsFloating: false } tab)
        {
            activeTabChanged?.Invoke(this, tab);
        }

        OnLayoutChanged();
    }

    private void OnFloatingItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FloatingItem.Geometry))
        {
            OnLayoutChanged();
        }
    }

    private void OnLayoutChanged() => layoutChanged?.Invoke(this, EventArgs.Empty);
}
