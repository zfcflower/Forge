using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using Forge.App.Cushty.Models;

using Forge.App.Localization;

namespace Forge.UI.Cushty;

public sealed class ForgeFileTreeItem
{
    public required string FullPath { get; init; }
    public required string RelativePath { get; init; }
    public required string Name { get; init; }
    public required bool IsDirectory { get; init; }
    public required int Depth { get; init; }
    public bool IsExpanded { get; set; }
    public bool IsLoaded { get; set; }
    public string StatusCode { get; set; } = string.Empty;
    public bool HoldsChanges { get; set; }
    public string? WorkspaceRoot { get; init; }
    public string? ElementId { get; init; }
    public bool IsNamedInSession { get; init; }
    public List<ForgeFileTreeItem> Children { get; } = [];
}

public sealed class ForgeChangedTreeNode
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required bool IsDirectory { get; init; }
    public required int Depth { get; init; }
    public int FileIndex { get; init; } = -1;
    public string StatusCode { get; init; } = string.Empty;
    public string AddedText { get; init; } = string.Empty;
    public string RemovedText { get; init; } = string.Empty;
    public string AggregateAddedText { get; init; } = string.Empty;
    public string AggregateRemovedText { get; init; } = string.Empty;
    public bool IsStaged { get; init; }
    public bool IsViewed { get; init; }
    public bool IsPicked { get; init; }
    public bool IsCollapsed { get; init; }
    public string Tooltip { get; init; } = string.Empty;
}

public sealed class ForgeSpecTreeNode
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string StatusBadge { get; init; }
    public required int Depth { get; set; }
    public required bool IsGroup { get; init; }
    public bool IsExpanded { get; set; } = true;
    public string? FullPath { get; init; }
    public string? RelativePath { get; init; }
}

/// <summary>
/// Reusable, NativeAOT-safe tree builders and zero-allocation row renderers with 1px vertical indent guide lines:
/// 1) Left Sidebar 1:1 Project -> Branch/Worktree -> Session -> SubAgent -> History Tree
/// 2) Right Sidebar All-Files Tree (with 1px indent guide lines &amp; Git status badges)
/// 3) Right Sidebar Changed-Files Tree (with 1px indent guide lines &amp; diff counts)
/// 4) Right Sidebar Spec Tree (规格树 with 1px indent guide lines).
/// </summary>
public static class ForgeTrees
{
    private sealed class DirBuilder
    {
        public required string Name { get; init; }
        public required string Key { get; init; }
        public Dictionary<string, DirBuilder> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(int FileIndex, string FileName, string Path, string StatusCode, int Added, int Removed, bool IsBinary, bool IsStaged, bool IsViewed)> Files { get; } = [];
    }

    /// <summary>
    /// Renders <paramref name="depth"/> crisp 1px vertical indent guide columns matching Avalonia TreeView guide lines
    /// (<c>IndentMarks.Step</c> = 16 px, line inset 11 px).
    /// Zero per-frame heap allocations.
    /// </summary>
    public static void RenderIndentGuides<TMessage>(
        this Ui<TMessage> ui,
        ForgePalette p,
        int depth,
        float stepWidth = 16f) where TMessage : struct
    {
        for (var level = 0; level < depth; level++)
        {
            using (ui.Row(id: level)
                .Width(stepWidth)
                .FillHeight()
                .KeepSize()
                .Pad(new Edges(11f, 0f, 0f, 0f)))
            {
                ui.Box().Width(1f).FillHeight().Fill(p.Border);
            }
        }
    }

    public static void BuildChangedFileTree(
        IReadOnlyList<(string Path, string StatusCode, int Added, int Removed, bool IsBinary, bool IsStaged, bool IsViewed)> files,
        HashSet<string> collapsedDirs,
        HashSet<string> pickedPaths,
        List<ForgeChangedTreeNode> output)
    {
        output.Clear();
        if (files.Count == 0)
        {
            return;
        }

        var root = new DirBuilder { Name = string.Empty, Key = string.Empty };
        for (var i = 0; i < files.Count; i++)
        {
            var f = files[i];
            var normalized = f.Path.Replace('\\', '/');
            var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            var current = root;
            for (var p = 0; p < parts.Length - 1; p++)
            {
                var segment = parts[p];
                if (!current.Dirs.TryGetValue(segment, out var child))
                {
                    var key = current.Key.Length == 0 ? segment : current.Key + "/" + segment;
                    child = new DirBuilder { Name = segment, Key = key };
                    current.Dirs[segment] = child;
                }

                current = child;
            }

            current.Files.Add((i, parts[^1], normalized, f.StatusCode, f.Added, f.Removed, f.IsBinary, f.IsStaged, f.IsViewed));
        }

        EmitDirChildren(root, depth: 0, collapsedDirs, pickedPaths, output);
    }

    private static (int Added, int Removed, bool HasFiles, bool AllPicked) EmitDirChildren(
        DirBuilder dir,
        int depth,
        HashSet<string> collapsedDirs,
        HashSet<string> pickedPaths,
        List<ForgeChangedTreeNode> output)
    {
        var totalAdded = 0;
        var totalRemoved = 0;
        var hasFiles = false;
        var allPicked = true;

        var sortedDirs = new List<DirBuilder>(dir.Dirs.Values);
        sortedDirs.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

        for (var i = 0; i < sortedDirs.Count; i++)
        {
            var node = sortedDirs[i];
            var compactName = node.Name;
            while (node.Files.Count == 0 && node.Dirs.Count == 1)
            {
                foreach (var only in node.Dirs.Values)
                {
                    node = only;
                    compactName = compactName + "/" + node.Name;
                }
            }

            var isCollapsed = collapsedDirs.Contains(node.Key);
            var insertIndex = output.Count;
            output.Add(new ForgeChangedTreeNode
            {
                Key = node.Key,
                Label = compactName,
                IsDirectory = true,
                Depth = depth,
                IsCollapsed = isCollapsed,
            });

            if (!isCollapsed)
            {
                var sub = EmitDirChildren(node, depth + 1, collapsedDirs, pickedPaths, output);
                totalAdded += sub.Added;
                totalRemoved += sub.Removed;
                hasFiles |= sub.HasFiles;
                allPicked &= sub.HasFiles ? sub.AllPicked : true;
                output[insertIndex] = new ForgeChangedTreeNode
                {
                    Key = node.Key,
                    Label = compactName,
                    IsDirectory = true,
                    Depth = depth,
                    IsCollapsed = false,
                    AggregateAddedText = FormatSigned('+', sub.Added),
                    AggregateRemovedText = FormatSigned('−', sub.Removed),
                    IsPicked = sub.HasFiles && sub.AllPicked,
                };
            }
            else
            {
                // A folded folder still sums what it hides so its row states the size of the subtree.
                var hidden = SumSubtree(node, pickedPaths);
                totalAdded += hidden.Added;
                totalRemoved += hidden.Removed;
                hasFiles |= hidden.HasFiles;
                allPicked &= hidden.HasFiles ? hidden.AllPicked : true;
                output[insertIndex] = new ForgeChangedTreeNode
                {
                    Key = node.Key,
                    Label = compactName,
                    IsDirectory = true,
                    Depth = depth,
                    IsCollapsed = true,
                    AggregateAddedText = FormatSigned('+', hidden.Added),
                    AggregateRemovedText = FormatSigned('−', hidden.Removed),
                    IsPicked = hidden.HasFiles && hidden.AllPicked,
                };
            }
        }

        dir.Files.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FileName, b.FileName));
        for (var i = 0; i < dir.Files.Count; i++)
        {
            var f = dir.Files[i];
            hasFiles = true;
            var picked = pickedPaths.Contains(f.Path);
            allPicked &= picked;
            if (!f.IsBinary)
            {
                totalAdded += f.Added;
                totalRemoved += f.Removed;
            }

            output.Add(new ForgeChangedTreeNode
            {
                Key = "file_" + f.FileIndex.ToString(CultureInfo.InvariantCulture),
                Label = f.FileName,
                IsDirectory = false,
                Depth = depth,
                FileIndex = f.FileIndex,
                StatusCode = f.StatusCode,
                AddedText = f.IsBinary ? string.Empty : FormatSigned('+', f.Added),
                RemovedText = f.IsBinary ? string.Empty : FormatSigned('−', f.Removed),
                IsStaged = f.IsStaged,
                IsViewed = f.IsViewed,
                IsPicked = picked,
                Tooltip = f.Path + "  +" + f.Added.ToString("N0", CultureInfo.CurrentCulture) + " −"
                    + f.Removed.ToString("N0", CultureInfo.CurrentCulture),
            });
        }

        return (totalAdded, totalRemoved, hasFiles, hasFiles && allPicked);
    }

    private static (int Added, int Removed, bool HasFiles, bool AllPicked) SumSubtree(DirBuilder dir, HashSet<string> pickedPaths)
    {
        var added = 0;
        var removed = 0;
        var hasFiles = false;
        var allPicked = true;
        foreach (var child in dir.Dirs.Values)
        {
            var sub = SumSubtree(child, pickedPaths);
            added += sub.Added;
            removed += sub.Removed;
            hasFiles |= sub.HasFiles;
            allPicked &= sub.HasFiles ? sub.AllPicked : true;
        }

        for (var i = 0; i < dir.Files.Count; i++)
        {
            var f = dir.Files[i];
            hasFiles = true;
            allPicked &= pickedPaths.Contains(f.Path);
            if (!f.IsBinary)
            {
                added += f.Added;
                removed += f.Removed;
            }
        }

        return (added, removed, hasFiles, hasFiles && allPicked);
    }

    private static string FormatSigned(char sign, int value)
    {
        Span<char> buffer = stackalloc char[16];
        buffer[0] = sign;
        if (value.TryFormat(buffer[1..], out var written, default, CultureInfo.InvariantCulture))
        {
            return new string(buffer[..(written + 1)]);
        }

        return sign + value.ToString(CultureInfo.InvariantCulture);
    }

    public static void FlattenFileTree(
        IReadOnlyList<ForgeFileTreeItem> roots,
        ReadOnlySpan<char> filter,
        List<ForgeFileTreeItem> output)
    {
        output.Clear();
        for (var i = 0; i < roots.Count; i++)
        {
            FlattenFileNode(roots[i], filter, output);
        }
    }

    private static void FlattenFileNode(
        ForgeFileTreeItem node,
        ReadOnlySpan<char> filter,
        List<ForgeFileTreeItem> output)
    {
        var matchesFilter = filter.IsEmpty ||
            node.Name.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            node.RelativePath.AsSpan().Contains(filter, StringComparison.OrdinalIgnoreCase);

        if (node.IsDirectory)
        {
            var startCount = output.Count;
            if (matchesFilter || !filter.IsEmpty)
            {
                output.Add(node);
            }

            if (node.IsExpanded || !filter.IsEmpty)
            {
                for (var i = 0; i < node.Children.Count; i++)
                {
                    FlattenFileNode(node.Children[i], filter, output);
                }
            }

            if (!filter.IsEmpty && !matchesFilter && output.Count == startCount + 1)
            {
                output.RemoveAt(startCount);
            }
        }
        else if (matchesFilter)
        {
            output.Add(node);
        }
    }

    // ─── Left Sidebar Project Tree Rows (no indent guide lines; parent-child corner arrows) ───
    public enum ForgeTreeConnector
    {
        None = 0,
        ParentStem = 1,
        ChildContinue = 2,
        ChildLast = 3,
    }

    private const float ProjectTreeRowInset = 6f;
    private const float ProjectTreeChevronSlot = 10f;
    private const float ProjectTreeIconGap = 6f;
    private const float ProjectTreeIndentStep = ProjectTreeChevronSlot + ProjectTreeIconGap;
    private const float ProjectTreeTextGap = 4f;
    private const float ProjectTreeSessionRowHeight = 26f;

    private static void RenderSessionConnector<TMessage>(
        this Ui<TMessage> ui,
        ForgePalette p,
        ForgeTreeConnector connector,
        int depth,
        float rowHeight) where TMessage : struct
    {
        if (connector == ForgeTreeConnector.None || depth <= 0)
        {
            return;
        }

        var ink = new ColorF(p.TextMuted.R, p.TextMuted.G, p.TextMuted.B, 0.55f);
        var midY = MathF.Floor(rowHeight * 0.5f);
        const float iconHalf = 6.5f;
        const float stemGap = 2f;
        const float arrowGap = 4f;

        if (connector == ForgeTreeConnector.ParentStem)
        {
            // Stem drops from a 2px gap under the center of this parent session's 13px icon to the bottom edge.
            var stemX = ProjectTreeRowInset + (depth * ProjectTreeIndentStep) + ProjectTreeChevronSlot + ProjectTreeIconGap + iconHalf;
            var startY = (rowHeight * 0.5f) + iconHalf + stemGap;
            var stemHeight = MathF.Max(1f, rowHeight - startY);
            ui.Box()
                .Width(1f)
                .Height(stemHeight)
                .Fill(ink)
                .Pin(Align.Start, Align.Start, stemX, startY);
            return;
        }

        // Child row: vertical stem aligned with parent's icon center, turning right with arrowhead stopping 4px before child icon.
        var parentStemX = ProjectTreeRowInset + ((depth - 1) * ProjectTreeIndentStep) + ProjectTreeChevronSlot + ProjectTreeIconGap + iconHalf;
        var childIconLeft = ProjectTreeRowInset + (depth * ProjectTreeIndentStep) + ProjectTreeChevronSlot + ProjectTreeIconGap;
        var tipX = childIconLeft - arrowGap;
        var isLast = connector == ForgeTreeConnector.ChildLast;

        ui.Box()
            .Width(1f)
            .Height(isLast ? midY + 0.5f : rowHeight)
            .Fill(ink)
            .Pin(Align.Start, Align.Start, parentStemX, 0f);

        var armWidth = MathF.Max(2f, tipX - parentStemX - 1f);
        ui.Box()
            .Width(armWidth)
            .Height(1f)
            .Fill(ink)
            .Pin(Align.Start, Align.Start, parentStemX, midY - 0.5f);

        ui.Icon(ForgeIcons.ConnectorArrowRight)
            .Size(6f)
            .TextColor(ink)
            .Decorative()
            .Pin(Align.Start, Align.Start, tipX - 4.5f, midY - 3f);
    }

    public static void RenderForgeProjectGroupHeader<TMessage>(
        this Ui<TMessage> ui,
        ElementId id,
        string projectName,
        bool isExpanded,
        bool isActiveProject,
        TMessage onToggleExpand,
        TMessage onNewWorktreeOrSession,
        TMessage? onContextMenu = default,
        string? tooltip = null) where TMessage : struct
    {
        var p = ui.Palette();
        var row = ui.Row(id: id)
            .FillWidth()
            .Height(26f)
            .Pad(new Edges(0f, 0f, 4f, 0f))
            .Gap(0f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(ColorF.Transparent)
            .HoverFill(p.SurfaceHover)
            .ItemsCenter();
        if (onContextMenu is { } ctx)
        {
            row.OnContextMenu(ctx);
        }

        if (!string.IsNullOrEmpty(tooltip))
        {
            row.Tooltip(tooltip);
        }

        using (row)
        {
            ui.Box().Width(ProjectTreeRowInset).Height(1f).KeepSize();

            using (ui.Row(role: Role.Button, label: projectName)
                .Grow()
                .MinWidth(0f)
                .FillHeight()
                .Gap(0f)
                .Cursor(PointerCursor.Pointer)
                .ItemsCenter()
                .OnClick(onToggleExpand))
            {
                using (ui.Row().Width(ProjectTreeChevronSlot).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                {
                    ui.Icon(isExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                        .Size(12f)
                        .TextColor(p.TextMuted)
                        .Decorative();
                }

                ui.Box().Width(ProjectTreeIconGap).Height(1f).KeepSize();

                ui.Icon(ForgeIcons.ProjectCube)
                    .Size(14f)
                    .TextColor(p.BrandAction)
                    .Decorative();

                ui.Box().Width(ProjectTreeTextGap).Height(1f).KeepSize();

                ui.Text(projectName)
                    .FontSize(ForgeMetrics.FontSizeMd)
                    .UiBold()
                    .TextColor(isActiveProject ? p.TextPrimary : p.TextPrimary)
                    .Ellipsis()
                    .Grow();
            }

            ui.ForgeIconButton(
                ForgeIcons.OrganizationAdd,
                Loc.Instance["tree.projectNewSession"],
                onNewWorktreeOrSession,
                size: ForgeIconButtonSize.Medium,
                usePrimaryInk: true,
                tooltip: Loc.Instance["tree.projectNewSessionTooltip"]);
        }
    }

    public static void RenderForgeWorktreeBranchRow<TMessage>(
        this Ui<TMessage> ui,
        ElementId id,
        string branchName,
        bool isExpanded,
        TMessage onToggleExpand,
        TMessage onNewSession,
        TMessage? onContextMenu = default,
        string? tooltip = null,
        bool isMainCheckout = true) where TMessage : struct
    {
        var p = ui.Palette();
        var row = ui.Row(id: id)
            .FillWidth()
            .Height(26f)
            .Pad(new Edges(0f, 0f, 4f, 0f))
            .Gap(0f)
            .Radius(ForgeMetrics.RadiusSm)
            .HoverFill(p.SurfaceHover)
            .ItemsCenter();
        if (onContextMenu is { } ctx)
        {
            row.OnContextMenu(ctx);
        }

        if (!string.IsNullOrEmpty(tooltip))
        {
            row.Tooltip(tooltip);
        }

        using (row)
        {
            ui.Box().Width(ProjectTreeRowInset + ProjectTreeIndentStep).Height(1f).KeepSize();

            using (ui.Row(role: Role.Button, label: branchName)
                .Grow()
                .MinWidth(0f)
                .FillHeight()
                .Gap(0f)
                .Cursor(PointerCursor.Pointer)
                .ItemsCenter()
                .OnClick(onToggleExpand))
            {
                using (ui.Row().Width(ProjectTreeChevronSlot).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                {
                    ui.Icon(isExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                        .Size(12f)
                        .TextColor(p.TextMuted)
                        .Decorative();
                }

                ui.Box().Width(ProjectTreeIconGap).Height(1f).KeepSize();

                ui.Icon(isMainCheckout ? ForgeIcons.HomeGarage : ForgeIcons.Worktree)
                    .Size(13f)
                    .TextColor(p.TextMuted)
                    .Decorative();

                ui.Box().Width(ProjectTreeTextGap).Height(1f).KeepSize();

                ui.Text(branchName)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .Grow();
            }

            ui.ForgeIconButton(
                ForgeIcons.ChatAdd,
                Loc.Instance["tree.branchNewSession"],
                onNewSession,
                size: ForgeIconButtonSize.Medium,
                usePrimaryInk: true,
                tooltip: Loc.Instance["tree.branchNewSession"]);
        }
    }

    public static void RenderForgeProjectSessionRow<TMessage>(
        this Ui<TMessage> ui,
        ElementId id,
        string title,
        bool isSelected,
        bool isRunning,
        bool hasUnread,
        bool hasSubAgents,
        bool isSubAgentsExpanded,
        TMessage onClick,
        TMessage? onContextMenu = default,
        TMessage? onToggleSubAgents = default,
        bool isArchived = false,
        int depth = 2,
        ForgeTreeConnector connector = ForgeTreeConnector.None,
        bool reserveChevronSlot = true) where TMessage : struct
    {
        var p = ui.Palette();
        var row = ui.Row(id: id)
            .FillWidth()
            .Height(ProjectTreeSessionRowHeight)
            .Pad(new Edges(0f, 0f, 4f, 0f))
            .Gap(0f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(isSelected ? p.SurfaceSelected : ColorF.Transparent)
            .HoverFill(isSelected ? p.SurfaceSelectedStrong : p.SurfaceHover)
            .ItemsCenter();
        if (onContextMenu is { } ctx)
        {
            row.OnContextMenu(ctx);
        }

        using (row)
        {
            ui.RenderSessionConnector(p, connector, depth, ProjectTreeSessionRowHeight);

            var leadingWidth = ProjectTreeRowInset + (depth * ProjectTreeIndentStep);
            ui.Box().Width(leadingWidth).Height(1f).KeepSize();

            if (hasSubAgents)
            {
                if (onToggleSubAgents is { } toggleMsg)
                {
                    using (ui.Row().Width(ProjectTreeChevronSlot).FillHeight().KeepSize())
                    {
                        using (ui.Row(role: Role.Button, label: Loc.Instance[isSubAgentsExpanded ? "tree.collapseSubSessions" : "tree.expandSubSessions"])
                            .Absolute((ProjectTreeChevronSlot - ForgeMetrics.IconButtonBoxSmall) * 0.5f, (ProjectTreeSessionRowHeight - ForgeMetrics.IconButtonBoxSmall) * 0.5f)
                            .Size(ForgeMetrics.IconButtonBoxSmall)
                            .Radius(ForgeMetrics.RadiusSm)
                            .HoverFill(p.IconButtonHover)
                            .KeepSize()
                            .Cursor(PointerCursor.Pointer)
                            .ItemsCenter()
                            .Justify(Justify.Center)
                            .OnClick(toggleMsg))
                        {
                            ui.Icon(isSubAgentsExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                                .Size(ForgeMetrics.IconButtonGlyphSmall)
                                .TextColor(p.TextMuted)
                                .Decorative();
                        }
                    }
                }
                else
                {
                    using (ui.Row().Width(ProjectTreeChevronSlot).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                    {
                        ui.Icon(isSubAgentsExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                            .Size(12f)
                            .TextColor(p.TextMuted)
                            .Decorative();
                    }
                }

                ui.Box().Width(ProjectTreeIconGap).Height(1f).KeepSize();
            }
            else if (reserveChevronSlot)
            {
                ui.Box().Width(ProjectTreeChevronSlot + ProjectTreeIconGap).Height(1f).KeepSize();
            }

            using (ui.Row(role: Role.Button, label: title)
                .Grow()
                .MinWidth(0f)
                .FillHeight()
                .Gap(ProjectTreeTextGap)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .ItemsCenter()
                .OnClick(onClick)
                .Tooltip(title))
            {
                ui.Icon(isSelected ? ForgeIcons.ChatFilled : ForgeIcons.Chat)
                    .Size(13f)
                    .TextColor(isSelected ? p.TextPrimary : p.TextMuted)
                    .Decorative();

                if (hasUnread)
                {
                    ui.Box().Size(7f).Radius(3.5f).KeepSize().Fill(p.StatusUnread);
                }

                ui.Text(title)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .UiBold(isSelected)
                    .TextColor(isSelected ? p.TextPrimary : (isArchived ? p.TextMuted : p.TextPrimary))
                    .Ellipsis()
                    .Grow();
            }

            if (isRunning)
            {
                using (ui.Row().Width(22f).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                {
                    ui.Box().Size(7f).Radius(3.5f).Fill(p.BrandAction);
                }
            }
        }
    }

    public static void RenderForgeProjectSubAgentRow<TMessage>(
        this Ui<TMessage> ui,
        ElementId id,
        string title,
        bool isCompleted,
        TMessage onClick,
        bool isSelected = false,
        bool isRunning = false,
        bool isFailed = false,
        int depth = 3,
        ForgeTreeConnector connector = ForgeTreeConnector.ChildLast,
        TMessage? onContextMenu = default) where TMessage : struct
    {
        var p = ui.Palette();
        var iconColor = isSelected
            ? p.BrandAction
            : isRunning
                ? p.BrandAction
                : isFailed
                    ? p.StatusError
                    : p.TextMuted;

        var row = ui.Row(id: id, role: Role.Button, label: title)
            .FillWidth()
            .Height(ProjectTreeSessionRowHeight)
            .Pad(new Edges(0f, 0f, 4f, 0f))
            .Gap(0f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(isSelected ? p.SurfaceSelected : ColorF.Transparent)
            .HoverFill(isSelected ? p.SurfaceSelectedStrong : p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .ItemsCenter()
            .OnClick(onClick);
        if (onContextMenu is { } ctx)
        {
            row.OnContextMenu(ctx);
        }

        using (row)
        {
            ui.RenderSessionConnector(p, connector, depth, ProjectTreeSessionRowHeight);

            // Aligns child icon to depth * Step + ChevronSlot + IconGap (right in front of the connector arrowhead)
            var leadingWidth = ProjectTreeRowInset + (depth * ProjectTreeIndentStep) + ProjectTreeChevronSlot + ProjectTreeIconGap;
            ui.Box().Width(leadingWidth).Height(1f).KeepSize();

            using (ui.Row().Grow().MinWidth(0f).Gap(ProjectTreeTextGap).ItemsCenter())
            {
                ui.Icon(isSelected ? ForgeIcons.ChatLockFilled : ForgeIcons.ChatLock)
                    .Size(13f)
                    .TextColor(iconColor)
                    .Decorative();
                ui.Text(title)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .UiBold(isSelected)
                    .TextColor(isSelected ? p.TextPrimary : p.TextSecondary)
                    .Ellipsis()
                    .Grow();
            }

            if (isRunning)
            {
                using (ui.Row().Width(22f).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                {
                    ui.Box().Size(7f).Radius(3.5f).Fill(p.BrandAction);
                }
            }
            else if (isFailed)
            {
                using (ui.Row().Width(22f).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                {
                    ui.Box().Size(7f).Radius(3.5f).Fill(p.StatusError);
                }
            }
        }
    }

    public static void RenderForgeProjectHistoryToggleRow<TMessage>(
        this Ui<TMessage> ui,
        ElementId id,
        int historyCount,
        bool isExpanded,
        TMessage onToggle) where TMessage : struct
    {
        var p = ui.Palette();
        using (ui.Row(id: id, role: Role.Button, label: Loc.Instance["tree.historySessions"])
            .FillWidth()
            .Height(ProjectTreeSessionRowHeight)
            .Pad(new Edges(0f, 0f, 4f, 0f))
            .Gap(0f)
            .Radius(ForgeMetrics.RadiusSm)
            .HoverFill(p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .ItemsCenter()
            .OnClick(onToggle))
        {
            ui.Box().Width(ProjectTreeRowInset + (2 * ProjectTreeIndentStep)).Height(1f).KeepSize();

            using (ui.Row().Grow().MinWidth(0f).Gap(0f).ItemsCenter())
            {
                using (ui.Row().Width(ProjectTreeChevronSlot).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                {
                    ui.Icon(isExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                        .Size(12f)
                        .TextColor(p.TextMuted)
                        .Decorative();
                }

                ui.Box().Width(ProjectTreeIconGap).Height(1f).KeepSize();
                ui.Icon(ForgeIcons.History).Size(13f).TextColor(p.TextMuted).Decorative();
                ui.Box().Width(ProjectTreeTextGap).Height(1f).KeepSize();
                ui.Text(Loc.Instance.Format("project.history", historyCount))
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Ellipsis()
                    .Grow();
            }
        }
    }

    // ─── Right Sidebar All-Files Tree (with 1px vertical indent guide lines) ───
    public static void RenderForgeFileTreeRow<TMessage>(
        this Ui<TMessage> ui,
        ElementId id,
        ForgeFileTreeItem item,
        bool isSelected,
        TMessage onClick,
        TMessage? onContextMenu = default) where TMessage : struct
    {
        var p = ui.Palette();
        var nameColor = FileStatusColor(p, item.StatusCode);
        if (nameColor is null)
        {
            nameColor = item.HoldsChanges ? p.StatusInfo : p.TextPrimary;
        }

        var outerRow = ui.Row(id: id, role: Role.Button, label: item.RelativePath)
            .FillWidth()
            .Height(26f)
            .Gap(0f)
            .ItemsCenter();
        if (onContextMenu is { } ctx)
        {
            outerRow.OnContextMenu(ctx);
        }

        using (outerRow)
        {
            ui.RenderIndentGuides(p, item.Depth, stepWidth: 16f);

            var content = ui.Row()
                .Grow()
                .MinWidth(0f)
                .Height(24f)
                .Pad(new Edges(6f, 0f, 0f, 0f))
                .Gap(0f)
                .Radius(6f)
                .Fill(isSelected ? p.SurfaceSelected : ColorF.Transparent)
                .HoverFill(isSelected ? p.SurfaceSelected : p.SurfaceHover)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .ItemsCenter()
                .OnClick(onClick)
                .Tooltip(item.RelativePath);

            using (content)
            {
                using (ui.Row().Width(10f).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                {
                    if (item.IsDirectory)
                    {
                        ui.Icon(item.IsExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                            .Size(12f)
                            .TextColor(p.TextMuted)
                            .Decorative();
                    }
                }

                ui.Box().Width(6f).Height(1f).KeepSize();
                ui.Icon(item.IsDirectory
                        ? (item.IsExpanded ? ForgeIcons.FolderOpen : ForgeIcons.Folder)
                        : ForgeIcons.Document)
                    .Size(13f)
                    .TextColor(p.TextMuted)
                    .Decorative();
                ui.Box().Width(4f).Height(1f).KeepSize();
                ui.Text(item.Name)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(nameColor.Value)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);

                if (!string.IsNullOrEmpty(item.StatusCode))
                {
                    ui.Box().Width(6f).Height(1f).KeepSize();
                    ui.Text(item.StatusCode)
                        .Font(ForgeFonts.CodeBold)
                        .FontSize(11f)
                        .TextColor(FileStatusColor(p, item.StatusCode) ?? p.TextMuted)
                        .Width(12f)
                        .TextAlign(TextAlign.Center);
                }
            }

            if (item.IsNamedInSession && !item.IsDirectory)
            {
                ui.Box().Width(6f).Height(6f).Radius(3f).Fill(p.BrandAction);
                ui.Box().Width(8f).Height(1f).KeepSize();
            }
        }
    }

    // ─── Right Sidebar Changed-Files Tree (with 1px vertical indent guide lines) ───
    public static void RenderForgeChangedTreeRow<TMessage>(
        this Ui<TMessage> ui,
        ElementId id,
        ForgeChangedTreeNode node,
        bool isCollapsed,
        bool isSelected,
        TMessage onClick,
        TMessage? onContextMenu = default,
        TMessage? onDoubleClick = default,
        TMessage? onTogglePick = default,
        TMessage? onExtendPick = default) where TMessage : struct
    {
        var p = ui.Palette();
        var statusColor = FileStatusColor(p, node.StatusCode) ?? p.TextMuted;

        var outerRow = ui.Row(id: id, role: Role.Button, label: node.Label)
            .FillWidth()
            .Height(26f)
            .Gap(0f)
            .ItemsCenter();
        if (onContextMenu is { } ctx)
        {
            outerRow.OnContextMenu(ctx);
        }

        using (outerRow)
        {
            ui.RenderIndentGuides(p, node.Depth, stepWidth: 16f);

            var content = ui.Row()
                .Grow()
                .MinWidth(0f)
                .Height(24f)
                .Pad(new Edges(6f, 0f, 6f, 0f))
                .Gap(0f)
                .Radius(6f)
                .Fill(node.IsPicked ? p.SurfaceSelectedStrong : isSelected ? p.SurfaceSelected : ColorF.Transparent)
                .HoverFill(node.IsPicked ? p.SurfaceSelectedStrong : isSelected ? p.SurfaceSelected : p.SurfaceHover)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .ItemsCenter()
                .OnClick(onClick);

            if (onDoubleClick is { } doubleClick)
            {
                content.OnDoubleClick(doubleClick);
            }

            if (onTogglePick is { } togglePick)
            {
                content.OnKey(Keys.Space, KeyModifiers.Ctrl, togglePick);
            }

            if (onExtendPick is { } extendPick)
            {
                content.OnKey(Keys.Space, KeyModifiers.Shift, extendPick);
            }

            if (node.Tooltip.Length > 0)
            {
                content.Tooltip(node.Tooltip);
            }

            using (content)
            {
                using (ui.Row().Width(10f).FillHeight().KeepSize().ItemsCenter().Justify(Justify.Center))
                {
                    if (node.IsDirectory)
                    {
                        ui.Icon(isCollapsed ? ForgeIcons.ChevronRight : ForgeIcons.ChevronDown)
                            .Size(12f)
                            .TextColor(p.TextMuted)
                            .Decorative();
                    }
                    else if (node.IsViewed)
                    {
                        ui.Icon(ForgeIcons.Eye)
                            .Size(12f)
                            .TextColor(p.BrandAction)
                            .Decorative();
                    }
                }

                ui.Box().Width(6f).Height(1f).KeepSize();
                ui.Icon(node.IsDirectory
                        ? (isCollapsed ? ForgeIcons.Folder : ForgeIcons.FolderOpen)
                        : ForgeIcons.Document)
                    .Size(13f)
                    .TextColor(p.TextMuted)
                    .Decorative();
                ui.Box().Width(4f).Height(1f).KeepSize();
                var nameColor = node.StatusCode == "A" && !node.IsDirectory ? p.StatusSuccess : p.TextPrimary;
                var name = ui.Text(node.Label)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(nameColor)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);
                if (!node.IsDirectory && node.IsViewed)
                {
                    name.Opacity(0.6f);
                }

                if (!node.IsDirectory && !string.IsNullOrEmpty(node.StatusCode))
                {
                    ui.Box().Width(8f).Height(1f).KeepSize();
                    if (!string.IsNullOrEmpty(node.AddedText))
                    {
                        ui.Text(node.AddedText)
                            .Font(ForgeFonts.Code)
                            .FontSize(11f)
                            .TextColor(p.StatusSuccess);
                        ui.Box().Width(6f).Height(1f).KeepSize();
                    }

                    if (!string.IsNullOrEmpty(node.RemovedText))
                    {
                        ui.Text(node.RemovedText)
                            .Font(ForgeFonts.Code)
                            .FontSize(11f)
                            .TextColor(p.StatusError);
                        ui.Box().Width(6f).Height(1f).KeepSize();
                    }

                    ui.Text(node.StatusCode)
                        .Font(ForgeFonts.CodeBold)
                        .FontSize(11f)
                        .TextColor(statusColor)
                        .Width(12f)
                        .TextAlign(TextAlign.Center);
                }
                else if (node.IsDirectory && node.IsCollapsed)
                {
                    ui.Box().Width(8f).Height(1f).KeepSize();
                    if (!string.IsNullOrEmpty(node.AggregateAddedText))
                    {
                        ui.Text(node.AggregateAddedText)
                            .Font(ForgeFonts.Code)
                            .FontSize(11f)
                            .TextColor(p.StatusSuccess);
                        ui.Box().Width(6f).Height(1f).KeepSize();
                    }

                    if (!string.IsNullOrEmpty(node.AggregateRemovedText))
                    {
                        ui.Text(node.AggregateRemovedText)
                            .Font(ForgeFonts.Code)
                            .FontSize(11f)
                            .TextColor(p.StatusError);
                    }
                }
            }
        }
    }

    // ─── Right Sidebar Spec Tree (规格树 with 1px vertical indent guide lines) ───
    public static void RenderForgeSpecTreeRow<TMessage>(
        this Ui<TMessage> ui,
        ElementId id,
        ForgeSpecTreeNode node,
        TMessage onOpen,
        TMessage onToggle) where TMessage : struct
    {
        var p = ui.Palette();
        using (ui.Row(id: id, role: Role.Button, label: node.Title)
            .FillWidth()
            .Height(26f)
            .Gap(0f)
            .ItemsCenter())
        {
            ui.RenderIndentGuides(p, node.Depth, stepWidth: 16f);

            using (ui.Row()
                .Grow()
                .MinWidth(0f)
                .Height(24f)
                .Pad(new Edges(6f, 0f, 6f, 0f))
                .Gap(0f)
                .Radius(6f)
                .Fill(ColorF.Transparent)
                .HoverFill(p.SurfaceHover)
                .ItemsCenter())
            {
                if (node.IsGroup)
                {
                    using (ui.Row().Width(10f).Height(24f).KeepSize())
                    {
                        using (ui.Row(role: Role.Button, label: node.IsExpanded ? Loc.Instance["editor.menu.folding"] : Loc.Instance["extensions.queue.expand"])
                            .Absolute((10f - ForgeMetrics.IconButtonBoxSmall) * 0.5f, 0f)
                            .Size(ForgeMetrics.IconButtonBoxSmall)
                            .Radius(ForgeMetrics.RadiusSm)
                            .HoverFill(p.IconButtonHover)
                            .KeepSize()
                            .Cursor(PointerCursor.Pointer)
                            .ItemsCenter()
                            .Justify(Justify.Center)
                            .OnClick(onToggle))
                        {
                            ui.Icon(node.IsExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                                .Size(ForgeMetrics.IconButtonGlyphSmall)
                                .TextColor(p.TextMuted)
                                .Decorative();
                        }
                    }
                }
                else
                {
                    ui.Box().Width(10f).Height(1f).KeepSize();
                }

                ui.Box().Width(6f).Height(1f).KeepSize();
                ui.Icon(node.IsGroup
                        ? (node.IsExpanded ? ForgeIcons.FolderOpen : ForgeIcons.Folder)
                        : ForgeIcons.Document)
                    .Size(13f)
                    .TextColor(p.TextMuted)
                    .Decorative();
                ui.Box().Width(4f).Height(1f).KeepSize();
                using (ui.Row(role: Role.Button, label: node.Title)
                    .Grow()
                    .MinWidth(0f)
                    .FillHeight()
                    .Gap(0f)
                    .Cursor(PointerCursor.Pointer)
                    .ItemsCenter()
                    .OnClick(onOpen)
                    .Tooltip(node.Title))
                {
                    ui.Text(node.Title)
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .TextColor(p.BrandAction)
                        .Ellipsis()
                        .Grow()
                        .MinWidth(0f);
                    if (!string.IsNullOrEmpty(node.StatusBadge))
                    {
                        ui.Box().Width(8f).Height(1f).KeepSize();
                        ui.Text(node.StatusBadge)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextMuted);
                    }
                }
            }
        }
    }

    private static ColorF? FileStatusColor(ForgePalette p, string code) => code switch
    {
        "A" => p.StatusSuccess,
        "M" => p.StatusWarning,
        "D" => p.StatusError,
        "R" or "C" => p.StatusInfo,
        "U" => p.BrandAction,
        _ => null,
    };

}
