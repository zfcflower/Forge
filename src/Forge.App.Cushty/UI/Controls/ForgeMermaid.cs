using System.Buffers;
using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using Forge.App.Cushty.Models;

using Forge.App.Localization;

namespace Forge.UI.Cushty;

/// <summary>
/// All 24 official Mermaid diagram types matching legacy <c>Forge.App/Services/MermaidDiagramTypes.cs</c>
/// (stable types first, followed by <c>-beta</c> types).
/// Strictly validated and rendered natively in CushtyUI with 2D vector geometry (dot-grid canvas,
/// layered nodes/arrows, sequence lifelines, and circular RingSlice pie charts).
/// Invalid or unrecognized Mermaid blocks return <see langword="false"/> so Markdown falls back to a code block.
/// </summary>
public enum ForgeMermaidDiagramKind
{
    Unknown = 0,
    Flowchart,
    Sequence,
    State,
    Class,
    Er,
    Pie,
    Quadrant,
    Timeline,
    GitGraph,
    Mindmap,
    Gantt,
    Journey,
    C4,
    Requirement,
    Kanban,
    Radar,
    Treemap,
    Venn,
    Sankey,
    XyChart,
    Packet,
    Architecture,
    Block,
    TreeView,
}

/// <summary>
/// Strict Mermaid parser and native 2D CushtyUI renderer.
/// </summary>
public static class ForgeMermaid
{
    private const int MaxCachedLayouts = 32;

    private static readonly SearchValues<char> EdgeScanChars = SearchValues.Create("\"'[](){}->=<");

    internal static void ClearCache()
    {
        lock (LayoutCacheLock)
        {
            LayoutCache.Clear();
            LayoutLru.Clear();
        }
    }
    private const int MaxCacheKeyLength = 65_536;
    private static readonly Lock LayoutCacheLock = new();
    private static readonly CachedDiagram EmptyInvalidDiagram = new(ForgeMermaidDiagramKind.Unknown, false, null, null, null);
    private static readonly Dictionary<string, LinkedListNode<(string Key, CachedDiagram Value)>> LayoutCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, CachedDiagram Value)> LayoutLru = new();

    private enum NodeShape
    {
        Rect,
        Rounded,
        Stadium,
        Diamond,
        Circle,
        StartEnd,
    }

    private enum EdgeStyle
    {
        SolidArrow,
        DashedArrow,
        ThickArrow,
        Undirected,
        DashedLine,
        ThickLine,
    }

    private enum GraphDirection
    {
        TopDown,
        BottomUp,
        LeftRight,
        RightLeft,
    }

    private readonly record struct GraphNode(
        string Id,
        string Label,
        NodeShape Shape,
        int Layer,
        int OrderInLayer,
        float X,
        float Y,
        float Width,
        float Height);

    private readonly record struct GraphEdge(
        int FromIndex,
        int ToIndex,
        string Label,
        EdgeStyle Style,
        float LabelWidth,
        VectorPath? RoutePath,
        float RouteX,
        float RouteY,
        float RouteWidth,
        float RouteHeight,
        float StartX,
        float StartY,
        float EndX,
        float EndY,
        float LabelX,
        float LabelY);

    private sealed record GraphLayout(
        GraphDirection Direction,
        GraphNode[] Nodes,
        GraphEdge[] Edges,
        float CanvasWidth,
        float CanvasHeight);

    private readonly record struct FlowPoint(float Main, float Cross);

    private readonly record struct FlowRect(float MainStart, float MainEnd, float CrossStart, float CrossEnd)
    {
        public float MainCenter => (MainStart + MainEnd) * 0.5f;

        public float CrossCenter => (CrossStart + CrossEnd) * 0.5f;
    }

    private readonly record struct ScreenPoint(float X, float Y);

    private enum RouteKind : byte
    {
        Straight,
        SameLayer,
        ForwardGap,
        BackGap,
        OuterForward,
        OuterBack,
        BackSide,
        SelfLoop,
    }

    private struct RoutePlan
    {
        public RouteKind Kind;
        public sbyte Side;
        public int GapA;
        public int GapB;
        public int OrdA;
        public int OrdB;
        public int SideOrd;
    }

    private struct NodeDraft
    {
        public string Id;
        public string Label;
        public NodeShape Shape;

        public NodeDraft(string id, string label, NodeShape shape)
        {
            Id = id;
            Label = label;
            Shape = shape;
        }
    }

    private readonly record struct EdgeDraft(int FromIndex, int ToIndex, string Label, EdgeStyle Style);

    private sealed record SequenceParticipant(
        string Id,
        string Label,
        float CenterX,
        float BoxWidth);

    private sealed record SequenceMessage(
        int FromIndex,
        int ToIndex,
        string Text,
        bool IsDashed,
        float Y);

    private sealed record SequenceLayout(
        SequenceParticipant[] Participants,
        SequenceMessage[] Messages,
        float TopBoxY,
        float BottomBoxY,
        float BoxHeight,
        float CanvasWidth,
        float CanvasHeight);

    private sealed record PieSlice(string Label, double Value, float Percentage);

    private sealed record PieLayout(string Title, PieSlice[] Slices, double Total);

    private sealed record CachedDiagram(
        ForgeMermaidDiagramKind Kind,
        bool IsValid,
        GraphLayout? Graph,
        SequenceLayout? Sequence,
        PieLayout? Pie)
    {
        public string Source { get; init; } = string.Empty;
    }

    public static ForgeMermaidDiagramKind DetectKind(ReadOnlySpan<char> code)
    {
        var rem = code;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;

            if (line.IsEmpty || line.StartsWith("%%") || line.StartsWith("---"))
            {
                continue;
            }

            if (StartsWithToken(line, "flowchart") || StartsWithToken(line, "graph")) return ForgeMermaidDiagramKind.Flowchart;
            if (StartsWithToken(line, "sequenceDiagram")) return ForgeMermaidDiagramKind.Sequence;
            if (StartsWithToken(line, "stateDiagram-v2") || StartsWithToken(line, "stateDiagram")) return ForgeMermaidDiagramKind.State;
            if (StartsWithToken(line, "classDiagram")) return ForgeMermaidDiagramKind.Class;
            if (StartsWithToken(line, "erDiagram")) return ForgeMermaidDiagramKind.Er;
            if (StartsWithToken(line, "pie")) return ForgeMermaidDiagramKind.Pie;
            if (StartsWithToken(line, "quadrantChart")) return ForgeMermaidDiagramKind.Quadrant;
            if (StartsWithToken(line, "timeline")) return ForgeMermaidDiagramKind.Timeline;
            if (StartsWithToken(line, "gitGraph")) return ForgeMermaidDiagramKind.GitGraph;
            if (StartsWithToken(line, "mindmap")) return ForgeMermaidDiagramKind.Mindmap;
            if (StartsWithToken(line, "gantt")) return ForgeMermaidDiagramKind.Gantt;
            if (StartsWithToken(line, "journey")) return ForgeMermaidDiagramKind.Journey;
            if (StartsWithToken(line, "C4Context") || StartsWithToken(line, "C4Container") || StartsWithToken(line, "C4Component") || StartsWithToken(line, "C4Dynamic") || StartsWithToken(line, "C4Deployment")) return ForgeMermaidDiagramKind.C4;
            if (StartsWithToken(line, "requirementDiagram")) return ForgeMermaidDiagramKind.Requirement;
            if (StartsWithToken(line, "kanban")) return ForgeMermaidDiagramKind.Kanban;
            if (StartsWithToken(line, "radar-beta") || StartsWithToken(line, "radar")) return ForgeMermaidDiagramKind.Radar;
            if (StartsWithToken(line, "treemap-beta") || StartsWithToken(line, "treemap")) return ForgeMermaidDiagramKind.Treemap;
            if (StartsWithToken(line, "venn-beta") || StartsWithToken(line, "venn")) return ForgeMermaidDiagramKind.Venn;
            if (StartsWithToken(line, "sankey-beta") || StartsWithToken(line, "sankey")) return ForgeMermaidDiagramKind.Sankey;
            if (StartsWithToken(line, "xychart-beta") || StartsWithToken(line, "xychart")) return ForgeMermaidDiagramKind.XyChart;
            if (StartsWithToken(line, "packet-beta") || StartsWithToken(line, "packet")) return ForgeMermaidDiagramKind.Packet;
            if (StartsWithToken(line, "architecture-beta") || StartsWithToken(line, "architecture")) return ForgeMermaidDiagramKind.Architecture;
            if (StartsWithToken(line, "block-beta") || StartsWithToken(line, "block")) return ForgeMermaidDiagramKind.Block;
            if (StartsWithToken(line, "treeview-beta") || StartsWithToken(line, "treeview")) return ForgeMermaidDiagramKind.TreeView;

            break;
        }

        return ForgeMermaidDiagramKind.Unknown;
    }

    public static string GetDisplayLabel(ForgeMermaidDiagramKind kind) => kind switch
    {
        ForgeMermaidDiagramKind.Flowchart => "Flowchart",
        ForgeMermaidDiagramKind.Sequence => "Sequence",
        ForgeMermaidDiagramKind.State => "State",
        ForgeMermaidDiagramKind.Class => "Class",
        ForgeMermaidDiagramKind.Er => "ER Diagram",
        ForgeMermaidDiagramKind.Pie => "Pie Chart",
        ForgeMermaidDiagramKind.Quadrant => "Quadrant",
        ForgeMermaidDiagramKind.Timeline => "Timeline",
        ForgeMermaidDiagramKind.GitGraph => "Git Graph",
        ForgeMermaidDiagramKind.Mindmap => "Mindmap",
        ForgeMermaidDiagramKind.Gantt => "Gantt",
        ForgeMermaidDiagramKind.Journey => "User Journey",
        ForgeMermaidDiagramKind.C4 => "C4 Model",
        ForgeMermaidDiagramKind.Requirement => "Requirement",
        ForgeMermaidDiagramKind.Kanban => "Kanban",
        ForgeMermaidDiagramKind.Radar => "Radar",
        ForgeMermaidDiagramKind.Treemap => "Treemap",
        ForgeMermaidDiagramKind.Venn => "Venn",
        ForgeMermaidDiagramKind.Sankey => "Sankey",
        ForgeMermaidDiagramKind.XyChart => "XY Chart",
        ForgeMermaidDiagramKind.Packet => "Packet",
        ForgeMermaidDiagramKind.Architecture => "Architecture",
        ForgeMermaidDiagramKind.Block => "Block",
        ForgeMermaidDiagramKind.TreeView => "TreeView",
        _ => "Mermaid",
    };

    /// <summary>Short reason shown on a failed Mermaid block and handed to the model with the fix request.</summary>
    public static string DescribeFailure(ReadOnlySpan<char> code)
    {
        var kind = DetectKind(code);
        return kind == ForgeMermaidDiagramKind.Unknown
            ? Loc.Instance["mermaid.failure.unknownType"]
            : Loc.Instance["mermaid.failure.syntax"];
    }

    /// <summary>Fixed-English model instruction matching legacy <c>MermaidFixMessage.Build</c>.</summary>
    public static string BuildFixMessage(string source, string error)
    {
        const int MaxSourceCharacters = 16 * 1024;
        var text = source.Length > MaxSourceCharacters
            ? source[..MaxSourceCharacters] + "\n[--- the source was truncated ---]"
            : source;
        var longest = 0;
        var run = 0;
        foreach (var c in text)
        {
            run = c == '`' ? run + 1 : 0;
            if (run > longest)
            {
                longest = run;
            }
        }

        var fence = new string('`', Math.Max(3, longest + 1));
        return "This Mermaid diagram failed to render locally; please fix it.\n\nError: " + error +
               "\n\nSource:\n" + fence + "mermaid\n" + text + "\n" + fence +
               "\n\nReply with the corrected, complete Mermaid code block only.";
    }

    /// <summary>
    /// Failed Mermaid block matching legacy <c>MermaidBlockView</c>: status line, source code, and a Fix hand-off
    /// button that sends the error and source back to the owning session.
    /// </summary>
    public static void RenderMermaidFailure<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        string source,
        long baseId,
        TMessage? fix,
        bool showSource)
        where TMessage : struct
    {
        var reason = DescribeFailure(source.AsSpan());
        using (ui.Column(id: baseId)
            .FillWidth()
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(p.SurfaceInput)
            .Border(1f, p.Border)
            .Clip())
        {
            using (ui.Row()
                .FillWidth()
                .Height(26f)
                .PadX(10f)
                .Gap(6f)
                .Fill(p.PanelTitleBar)
                .BorderBottom(1f, p.DividerSubtle)
                .ItemsCenter())
            {
                ui.Icon(ForgeIcons.Branch).Size(12f).TextColor(p.StatusError).Decorative();
                ui.Text("Mermaid").Font(ForgeFonts.CodeBold).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
                ui.Spacer();
                ui.ForgeStatusPill(Loc.Instance["mermaid.failedPill"], ForgeTone.Error);
            }

            using (ui.Column()
                .FillWidth()
                .MaxHeight(360f)
                .Pad(12f)
                .Gap(8f)
                .Scroll()
                .Scrollbars(ForgeMetrics.ScrollBarSize, false))
            {
                using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                {
                    ui.Icon(ForgeIcons.Warning).Size(13f).TextColor(p.StatusError).Decorative();
                    ui.Text(Loc.Instance.Format("mermaid.failedDetail", reason))
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextSecondary)
                        .Wrap()
                        .Grow()
                        .MinWidth(0f);
                }

                if (showSource)
                {
                    ui.CodeBlock(source, "mermaid", ForgeTranscript.GetRichTextStyle(p));
                }

                if (fix.HasValue)
                {
                    using (ui.Row().FillWidth().Justify(Justify.End))
                    {
                        ui.ForgeButton(
                            Loc.Instance["mermaid.fix"],
                            fix.Value,
                            tier: ForgeButtonTier.Outlined,
                            size: ForgeButtonSize.Compact,
                            tooltip: Loc.Instance["mermaid.fixTooltip"]);
                    }
                }
            }
        }
    }

    public static bool TryRenderMermaidDiagram<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ReadOnlySpan<char> code,
        long baseId,
        bool showSource = false,
        TMessage? toggleSource = null,
        TMessage? openViewer = null)
        where TMessage : struct
    {
        var cached = GetOrParse(code);
        if (!cached.IsValid || cached.Kind == ForgeMermaidDiagramKind.Unknown)
        {
            return false;
        }

        var kindLabel = GetDisplayLabel(cached.Kind);

        using (ui.Column(id: baseId)
            .FillWidth()
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(p.SurfaceInput)
            .Border(1f, p.Border)
            .Clip())
        {
            using (ui.Row()
                .FillWidth()
                .Height(26f)
                .PadX(10f)
                .Gap(6f)
                .Fill(p.PanelTitleBar)
                .BorderBottom(1f, p.DividerSubtle)
                .ItemsCenter())
            {
                ui.Icon(ForgeIcons.Branch).Size(12f).TextColor(p.BrandAction).Decorative();
                ui.Text("Mermaid").Font(ForgeFonts.CodeBold).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
                ui.Spacer();
                if (openViewer.HasValue)
                {
                    ui.ForgeIconButton(
                        ForgeIcons.FullScreen,
                        Loc.Instance["mermaid.openLargeName"],
                        openViewer.Value,
                        size: ForgeIconButtonSize.Small,
                        tooltip: Loc.Instance["mermaid.openLargeTooltip"]);
                }

                if (toggleSource.HasValue)
                {
                    ui.ForgeButton(
                        showSource ? Loc.Instance["mermaid.showDiagram"] : Loc.Instance["mermaid.showSource"],
                        toggleSource.Value,
                        tier: ForgeButtonTier.Flat,
                        size: ForgeButtonSize.Compact,
                        tooltip: showSource ? Loc.Instance["mermaid.showDiagram"] : Loc.Instance["mermaid.showSource"]);
                }

                ui.ForgeStatusPill(kindLabel, ForgeTone.Brand);
            }

            var body = ui.Column()
                .FillWidth()
                .MaxHeight(360f)
                .Pad(12f)
                .Gap(8f)
                .Scroll()
                .Scrollbars(ForgeMetrics.ScrollBarSize, false);
            if (openViewer.HasValue && !showSource)
            {
                body.OnClick(openViewer.Value);
            }

            using (body)
            {
                if (showSource)
                {
                    ui.CodeBlock(cached.Source, "mermaid", ForgeTranscript.GetRichTextStyle(p));
                }
                else
                {
                    RenderDiagramBody(ui, p, cached, baseId);
                }
            }
        }

        return true;
    }

    /// <summary>Renders the diagram itself (no card/header/scroll), used by the large zoomable viewer.</summary>
    public static bool RenderViewerDiagram<TMessage>(Ui<TMessage> ui, ForgePalette p, string source, long baseId)
        where TMessage : struct
    {
        var cached = GetOrParse(source.AsSpan());
        if (!cached.IsValid || cached.Kind == ForgeMermaidDiagramKind.Unknown)
        {
            return false;
        }

        RenderDiagramBody(ui, p, cached, baseId);
        return true;
    }

    private static void RenderDiagramBody<TMessage>(Ui<TMessage> ui, ForgePalette p, CachedDiagram cached, long baseId)
        where TMessage : struct
    {
        if (cached.Graph is not null)
        {
            RenderLayeredGraph2D(ui, p, cached.Graph, baseId + 10L);
        }
        else if (cached.Sequence is not null)
        {
            RenderSequence2D(ui, p, cached.Sequence, baseId + 10L);
        }
        else if (cached.Pie is not null)
        {
            RenderPie2D(ui, p, cached.Pie, baseId + 10L);
        }
        else
        {
            var code = cached.Source.AsSpan();
            switch (cached.Kind)
            {
                case ForgeMermaidDiagramKind.XyChart:
                case ForgeMermaidDiagramKind.Radar:
                case ForgeMermaidDiagramKind.Treemap:
                case ForgeMermaidDiagramKind.Sankey:
                case ForgeMermaidDiagramKind.Quadrant:
                case ForgeMermaidDiagramKind.Venn:
                    RenderMetricBars(ui, p, code, baseId);
                    break;
                case ForgeMermaidDiagramKind.Gantt:
                case ForgeMermaidDiagramKind.Timeline:
                case ForgeMermaidDiagramKind.Journey:
                    RenderTimelineOrGantt(ui, p, code, baseId);
                    break;
                case ForgeMermaidDiagramKind.Mindmap:
                case ForgeMermaidDiagramKind.TreeView:
                case ForgeMermaidDiagramKind.Kanban:
                    RenderHierarchyOrBoard(ui, p, code, baseId);
                    break;
                case ForgeMermaidDiagramKind.Packet:
                    RenderPacketGrid(ui, p, code, baseId);
                    break;
                case ForgeMermaidDiagramKind.GitGraph:
                    RenderGitGraph(ui, p, code, baseId);
                    break;
            }
        }
    }

    private static CachedDiagram GetOrParse(ReadOnlySpan<char> code)
    {
        var trimmed = code.Trim();
        if (trimmed.IsEmpty || trimmed.Length > MaxCacheKeyLength)
        {
            return EmptyInvalidDiagram;
        }

        lock (LayoutCacheLock)
        {
            var lookup = LayoutCache.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(trimmed, out var node))
            {
                if (node != LayoutLru.First)
                {
                    LayoutLru.Remove(node);
                    LayoutLru.AddFirst(node);
                }

                return node.Value.Value;
            }
        }

        var parsed = ParseStrict(trimmed);
        if (parsed.IsValid)
        {
            parsed = parsed with { Source = trimmed.ToString() };
        }

        var key = parsed.IsValid ? parsed.Source : trimmed.ToString();
        lock (LayoutCacheLock)
        {
            if (LayoutCache.TryGetValue(key, out var existingNode))
            {
                if (existingNode != LayoutLru.First)
                {
                    LayoutLru.Remove(existingNode);
                    LayoutLru.AddFirst(existingNode);
                }

                return existingNode.Value.Value;
            }

            if (LayoutCache.Count >= MaxCachedLayouts && LayoutLru.Last is { } oldest)
            {
                LayoutLru.RemoveLast();
                LayoutCache.Remove(oldest.Value.Key);
            }

            var newNode = new LinkedListNode<(string Key, CachedDiagram Value)>((key, parsed));
            LayoutLru.AddFirst(newNode);
            LayoutCache[key] = newNode;
        }

        return parsed;
    }

    private static CachedDiagram ParseStrict(ReadOnlySpan<char> code)
    {
        var kind = DetectKind(code);
        if (kind == ForgeMermaidDiagramKind.Unknown)
        {
            return EmptyInvalidDiagram;
        }

        return kind switch
        {
            ForgeMermaidDiagramKind.Flowchart or
            ForgeMermaidDiagramKind.State or
            ForgeMermaidDiagramKind.Class or
            ForgeMermaidDiagramKind.Er or
            ForgeMermaidDiagramKind.C4 or
            ForgeMermaidDiagramKind.Requirement or
            ForgeMermaidDiagramKind.Architecture or
            ForgeMermaidDiagramKind.Block => ParseGraph(kind, code),
            ForgeMermaidDiagramKind.Sequence => ParseSequence(code),
            ForgeMermaidDiagramKind.Pie => ParsePie(code),
            ForgeMermaidDiagramKind.XyChart or
            ForgeMermaidDiagramKind.Radar or
            ForgeMermaidDiagramKind.Treemap or
            ForgeMermaidDiagramKind.Sankey or
            ForgeMermaidDiagramKind.Quadrant or
            ForgeMermaidDiagramKind.Venn => new CachedDiagram(kind, HasMetricRows(code), null, null, null),
            ForgeMermaidDiagramKind.Gantt or
            ForgeMermaidDiagramKind.Timeline or
            ForgeMermaidDiagramKind.Journey => new CachedDiagram(kind, HasTimelineRows(code), null, null, null),
            ForgeMermaidDiagramKind.Mindmap or
            ForgeMermaidDiagramKind.TreeView or
            ForgeMermaidDiagramKind.Kanban => new CachedDiagram(kind, HasHierarchyRows(code), null, null, null),
            ForgeMermaidDiagramKind.Packet => new CachedDiagram(kind, HasPacketRows(code), null, null, null),
            ForgeMermaidDiagramKind.GitGraph => new CachedDiagram(kind, HasGitGraphRows(code), null, null, null),
            _ => new CachedDiagram(kind, false, null, null, null),
        };
    }

    // -------------------------------------------------------------------------
    // 1. Strict 2D Layered Graph Parser & Renderer (Flowchart / State / Class / ER)
    // -------------------------------------------------------------------------

    private static CachedDiagram ParseGraph(ForgeMermaidDiagramKind kind, ReadOnlySpan<char> code)
    {
        var direction = GraphDirection.TopDown;
        var estimatedNodes = Math.Clamp(code.Length / 24, 8, 64);
        var nodes = new List<NodeDraft>(estimatedNodes);
        var nodeIndex = new Dictionary<string, int>(estimatedNodes, StringComparer.Ordinal);
        var edges = new List<EdgeDraft>(estimatedNodes);
        var lhsNodes = new List<int>(4);
        var rhsNodes = new List<int>(4);
        var sawHeader = false;
        var invalidHeader = false;

        var rem = code;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;

            if (line.IsEmpty || line.StartsWith("%%") || line.StartsWith("---"))
            {
                continue;
            }

            if (!sawHeader && IsHeaderLine(line))
            {
                sawHeader = true;
                if (StartsWithToken(line, "flowchart") || StartsWithToken(line, "graph"))
                {
                    var tokenEnd = line.IndexOfAny(' ', '\t');
                    if (tokenEnd >= 0)
                    {
                        var dirTok = line[(tokenEnd + 1)..].Trim();
                        if (dirTok.EndsWith(";"))
                        {
                            dirTok = dirTok[..^1].TrimEnd();
                        }

                        if (!dirTok.IsEmpty && !TryParseDirection(dirTok, out direction))
                        {
                            invalidHeader = true;
                            break;
                        }
                    }
                }

                continue;
            }

            if (StartsWithToken(line, "direction"))
            {
                var dirTok = line[9..].Trim();
                if (TryParseDirection(dirTok, out var overrideDir))
                {
                    direction = overrideDir;
                }

                continue;
            }

            if (StartsWithToken(line, "subgraph") ||
                StartsWithToken(line, "end") ||
                StartsWithToken(line, "classDef") ||
                StartsWithToken(line, "class") ||
                StartsWithToken(line, "style") ||
                StartsWithToken(line, "linkStyle") ||
                StartsWithToken(line, "click") ||
                StartsWithToken(line, "accTitle") ||
                StartsWithToken(line, "accDescr"))
            {
                continue;
            }

            var remaining = line;
            while (TakeStatement(ref remaining, out var statement))
            {
                statement = statement.Trim();
                if (statement.IsEmpty)
                {
                    continue;
                }

                if (!ParseStatement(statement, nodes, nodeIndex, edges, lhsNodes, rhsNodes))
                {
                    return new CachedDiagram(kind, false, null, null, null);
                }
            }
        }

        if (invalidHeader || nodes.Count == 0)
        {
            return new CachedDiagram(kind, false, null, null, null);
        }

        return LayoutGraph(kind, direction, nodes, edges);
    }

    private static bool ParseStatement(
        ReadOnlySpan<char> statement,
        List<NodeDraft> nodes,
        Dictionary<string, int> nodeIndex,
        List<EdgeDraft> edges,
        List<int> lhsNodes,
        List<int> rhsNodes)
    {
        var rest = statement;
        var edgeFound = false;
        while (true)
        {
            if (!TryFindEdge(rest, out var edgeStart, out var edgeLength, out var style, out var inlineLabel))
            {
                if (!edgeFound)
                {
                    if (IsMetadataStatement(rest))
                    {
                        return true;
                    }

                    if (!ParseNodeGroup(rest, lhsNodes, nodes, nodeIndex))
                    {
                        return false;
                    }
                }

                return true;
            }

            var lhs = rest[..edgeStart].Trim();
            var after = rest[(edgeStart + edgeLength)..].TrimStart();
            var labelSpan = StripQuotes(inlineLabel);
            var hasLabel = !inlineLabel.IsEmpty;
            if (!hasLabel && !after.IsEmpty && after[0] == '|')
            {
                var endBar = after[1..].IndexOf('|');
                if (endBar < 0)
                {
                    return false;
                }

                labelSpan = StripQuotes(after.Slice(1, endBar));
                hasLabel = true;
                after = after[(endBar + 2)..].TrimStart();
            }

            ReadOnlySpan<char> rhs;
            if (TryFindEdge(after, out var nextEdgeStart, out _, out _, out _))
            {
                rhs = after[..nextEdgeStart].Trim();
                rest = after;
            }
            else
            {
                var colon = after.IndexOf(':') >= 0 ? FindTopLevelChar(after, ':') : -1;
                if (colon >= 0)
                {
                    rhs = after[..colon].Trim();
                    if (!hasLabel)
                    {
                        labelSpan = StripQuotes(after[(colon + 1)..]);
                        hasLabel = true;
                    }
                }
                else
                {
                    rhs = after.Trim();
                }

                rest = default;
            }

            if (lhs.IsEmpty || rhs.IsEmpty)
            {
                return false;
            }

            if (!ParseNodeGroup(lhs, lhsNodes, nodes, nodeIndex) ||
                !ParseNodeGroup(rhs, rhsNodes, nodes, nodeIndex))
            {
                return false;
            }

            var label = hasLabel ? labelSpan.ToString() : string.Empty;
            for (var l = 0; l < lhsNodes.Count; l++)
            {
                for (var r = 0; r < rhsNodes.Count; r++)
                {
                    edges.Add(new EdgeDraft(lhsNodes[l], rhsNodes[r], label, style));
                }
            }

            edgeFound = true;
            if (rest.IsEmpty)
            {
                return true;
            }
        }
    }

    private static bool ParseNodeGroup(
        ReadOnlySpan<char> group,
        List<int> into,
        List<NodeDraft> nodes,
        Dictionary<string, int> nodeIndex)
    {
        into.Clear();
        var rest = group.Trim();
        if (rest.IsEmpty)
        {
            return false;
        }

        while (!rest.IsEmpty)
        {
            var ampersand = rest.IndexOf('&') >= 0 ? FindTopLevelChar(rest, '&') : -1;
            var token = (ampersand >= 0 ? rest[..ampersand] : rest).Trim();
            if (!RegisterNode(token, nodes, nodeIndex, out var index))
            {
                return false;
            }

            into.Add(index);
            if (ampersand < 0)
            {
                break;
            }

            rest = rest[(ampersand + 1)..].TrimStart();
            if (rest.IsEmpty)
            {
                return false;
            }
        }

        return into.Count > 0;
    }

    private static bool IsMetadataStatement(ReadOnlySpan<char> statement) =>
        StartsWithToken(statement, "title") ||
        StartsWithToken(statement, "note") ||
        StartsWithToken(statement, "state") ||
        StartsWithToken(statement, "class") ||
        statement.SequenceEqual("}") ||
        statement.EndsWith("{");

    private static bool TakeStatement(ref ReadOnlySpan<char> remaining, out ReadOnlySpan<char> statement)
    {
        if (remaining.IsEmpty)
        {
            statement = default;
            return false;
        }

        if (remaining.IndexOf(';') < 0)
        {
            statement = remaining;
            remaining = default;
            return true;
        }

        var split = FindTopLevelChar(remaining, ';');
        if (split < 0)
        {
            statement = remaining;
            remaining = default;
            return true;
        }

        statement = remaining[..split];
        remaining = remaining[(split + 1)..];
        return true;
    }

    private static CachedDiagram LayoutGraph(
        ForgeMermaidDiagramKind kind,
        GraphDirection direction,
        List<NodeDraft> nodes,
        List<EdgeDraft> drafts)
    {
        var n = nodes.Count;
        var m = drafts.Count;

        // Compact outgoing edge CSR for the iterative DFS that finds cycle-closing edges.
        var outStart = new int[n + 1];
        for (var e = 0; e < m; e++)
        {
            var edge = drafts[e];
            if (edge.FromIndex != edge.ToIndex)
            {
                outStart[edge.FromIndex + 1]++;
            }
        }

        for (var i = 0; i < n; i++)
        {
            outStart[i + 1] += outStart[i];
        }

        var outEdges = new int[outStart[n]];
        var cursor = new int[n];
        for (var i = 0; i < n; i++)
        {
            cursor[i] = outStart[i];
        }

        for (var e = 0; e < m; e++)
        {
            var edge = drafts[e];
            if (edge.FromIndex != edge.ToIndex)
            {
                outEdges[cursor[edge.FromIndex]++] = e;
            }
        }

        // Classify cycle-closing edges. A back edge still draws as a loop in the graph's outer lane, but is
        // left out of layering so a loop never pushes the stages after it out of order.
        var isBackEdge = new bool[m];
        var state = new byte[n];
        var stackNodes = new int[n];
        var stackPositions = new int[n];
        for (var root = 0; root < n; root++)
        {
            if (state[root] != 0)
            {
                continue;
            }

            var top = 0;
            stackNodes[0] = root;
            stackPositions[0] = outStart[root];
            state[root] = 1;
            while (top >= 0)
            {
                var u = stackNodes[top];
                var position = stackPositions[top];
                if (position < outStart[u + 1])
                {
                    var edgeIndex = outEdges[position];
                    stackPositions[top] = position + 1;
                    var v = drafts[edgeIndex].ToIndex;
                    if (state[v] == 0)
                    {
                        state[v] = 1;
                        top++;
                        stackNodes[top] = v;
                        stackPositions[top] = outStart[v];
                    }
                    else if (state[v] == 1)
                    {
                        isBackEdge[edgeIndex] = true;
                    }
                }
                else
                {
                    state[u] = 2;
                    top--;
                }
            }
        }

        // The acyclic edges in CSR form: predecessors per node and successors per node. Reuses the DFS arrays
        // once the back edges are known.
        Array.Clear(outStart, 0, outStart.Length);
        var predStart = new int[n + 1];
        var forwardCount = 0;
        for (var e = 0; e < m; e++)
        {
            var edge = drafts[e];
            if (edge.FromIndex == edge.ToIndex || isBackEdge[e])
            {
                continue;
            }

            outStart[edge.FromIndex + 1]++;
            predStart[edge.ToIndex + 1]++;
            forwardCount++;
        }

        for (var i = 0; i < n; i++)
        {
            outStart[i + 1] += outStart[i];
            predStart[i + 1] += predStart[i];
        }

        var outNodes = outEdges;
        var predNodes = new int[forwardCount];
        for (var i = 0; i < n; i++)
        {
            cursor[i] = outStart[i];
            stackNodes[i] = predStart[i];
        }

        var predCursor = stackNodes;

        for (var e = 0; e < m; e++)
        {
            var edge = drafts[e];
            if (edge.FromIndex == edge.ToIndex || isBackEdge[e])
            {
                continue;
            }

            outNodes[cursor[edge.FromIndex]++] = edge.ToIndex;
            predNodes[predCursor[edge.ToIndex]++] = edge.FromIndex;
        }

        // Longest-path layering on the acyclic edges. Duplicate edges keep their in-degree contribution so the
        // queue timing stays right; layers only take the maximum.
        for (var i = 0; i < n; i++)
        {
            cursor[i] = predStart[i + 1] - predStart[i];
        }

        var layers = new int[n];
        var head = 0;
        var tail = 0;
        for (var i = 0; i < n; i++)
        {
            if (cursor[i] == 0)
            {
                stackNodes[tail++] = i;
            }
        }

        while (head < tail)
        {
            var u = stackNodes[head++];
            var nextLayer = layers[u] + 1;
            for (var p = outStart[u]; p < outStart[u + 1]; p++)
            {
                var v = outNodes[p];
                if (layers[v] < nextLayer)
                {
                    layers[v] = nextLayer;
                }

                if (--cursor[v] == 0)
                {
                    stackNodes[tail++] = v;
                }
            }
        }

        var maxLayer = 0;
        for (var i = 0; i < n; i++)
        {
            if (layers[i] > maxLayer)
            {
                maxLayer = layers[i];
            }
        }

        // Count-sorted layer buckets, as slices of one flat array.
        var layerStarts = new int[maxLayer + 2];
        for (var i = 0; i < n; i++)
        {
            layerStarts[layers[i] + 1]++;
        }

        for (var layer = 0; layer <= maxLayer; layer++)
        {
            layerStarts[layer + 1] += layerStarts[layer];
        }

        var layerNodes = new int[n];
        for (var layer = 0; layer <= maxLayer; layer++)
        {
            stackPositions[layer] = layerStarts[layer];
        }

        for (var i = 0; i < n; i++)
        {
            layerNodes[stackPositions[layers[i]]++] = i;
        }

        var isHorizontal = direction is GraphDirection.LeftRight or GraphDirection.RightLeft;
        var widths = new float[n];
        var heights = new float[n];
        for (var i = 0; i < n; i++)
        {
            var node = nodes[i];
            if (node.Shape == NodeShape.StartEnd)
            {
                widths[i] = 22f;
                heights[i] = 22f;
                continue;
            }

            var (textWidth, lineCount) = MeasureLabel(node.Label);
            if (node.Shape == NodeShape.Diamond)
            {
                widths[i] = Math.Clamp(textWidth + 56f, 88f, 240f);
                heights[i] = MathF.Max(56f, (lineCount * 15f) + 26f);
            }
            else if (node.Shape == NodeShape.Circle)
            {
                var size = Math.Clamp(
                    MathF.Max((textWidth * 1.35f) + 24f, (lineCount * 15f) + 26f),
                    48f,
                    180f);
                widths[i] = size;
                heights[i] = size;
            }
            else
            {
                widths[i] = Math.Clamp(textWidth + (node.Shape == NodeShape.Rounded ? 28f : 24f), 72f, 210f);
                heights[i] = MathF.Max(32f, (lineCount * 15f) + 14f);
            }
        }

        const float PadCross = 24f;
        const float PadMain = 20f;
        var maxEdgeLabelWidth = 0f;
        for (var e = 0; e < m; e++)
        {
            var label = drafts[e].Label;
            if (label.Length > 0)
            {
                var width = EstimateEdgeLabelWidth(label);
                if (width > maxEdgeLabelWidth)
                {
                    maxEdgeLabelWidth = width;
                }
            }
        }

        var layerGap = isHorizontal
            ? MathF.Min(160f, MathF.Max(88f, maxEdgeLabelWidth + 56f))
            : 46f;
        var siblingGap = isHorizontal ? 28f : 36f;

        var crossCenter = new float[n];
        var desiredCross = new float[n];
        for (var layer = 0; layer <= maxLayer; layer++)
        {
            var start = layerStarts[layer];
            var end = layerStarts[layer + 1];
            if (layer == 0)
            {
                var position = 0f;
                for (var k = start; k < end; k++)
                {
                    var index = layerNodes[k];
                    var size = isHorizontal ? heights[index] : widths[index];
                    crossCenter[index] = position + (size * 0.5f);
                    position += size + siblingGap;
                }

                var shift = -((position - siblingGap) * 0.5f);
                for (var k = start; k < end; k++)
                {
                    crossCenter[layerNodes[k]] += shift;
                }
            }
            else
            {
                for (var k = start; k < end; k++)
                {
                    var index = layerNodes[k];
                    var predFrom = predStart[index];
                    var predTo = predStart[index + 1];
                    if (predFrom == predTo)
                    {
                        desiredCross[index] = crossCenter[index];
                        continue;
                    }

                    var sum = 0f;
                    for (var p = predFrom; p < predTo; p++)
                    {
                        sum += crossCenter[predNodes[p]];
                    }

                    desiredCross[index] = sum / (predTo - predFrom);
                }

                for (var j = start + 1; j < end; j++)
                {
                    var index = layerNodes[j];
                    var desired = desiredCross[index];
                    var k = j - 1;
                    while (k >= start && desiredCross[layerNodes[k]] > desired)
                    {
                        layerNodes[k + 1] = layerNodes[k];
                        k--;
                    }

                    layerNodes[k + 1] = index;
                }

                var cursorRight = float.NegativeInfinity;
                var firstLeft = 0f;
                var desiredSum = 0f;
                for (var k = start; k < end; k++)
                {
                    var index = layerNodes[k];
                    var size = isHorizontal ? heights[index] : widths[index];
                    var left = desiredCross[index] - (size * 0.5f);
                    if (k > start && left < cursorRight + siblingGap)
                    {
                        left = cursorRight + siblingGap;
                    }

                    if (k == start)
                    {
                        firstLeft = left;
                    }

                    crossCenter[index] = left + (size * 0.5f);
                    cursorRight = left + size;
                    desiredSum += desiredCross[index];
                }

                var boundsCenter = (firstLeft + cursorRight) * 0.5f;
                var shift = (desiredSum / (end - start)) - boundsCenter;
                for (var k = start; k < end; k++)
                {
                    crossCenter[layerNodes[k]] += shift;
                }
            }
        }

        var layerMainStart = new float[maxLayer + 1];
        var layerMainEnd = new float[maxLayer + 1];
        var cursorMain = PadMain;
        for (var layer = 0; layer <= maxLayer; layer++)
        {
            var start = layerStarts[layer];
            var end = layerStarts[layer + 1];
            var layerMain = 0f;
            for (var k = start; k < end; k++)
            {
                var index = layerNodes[k];
                var size = isHorizontal ? widths[index] : heights[index];
                if (size > layerMain)
                {
                    layerMain = size;
                }
            }

            for (var k = start; k < end; k++)
            {
                var index = layerNodes[k];
                var size = isHorizontal ? widths[index] : heights[index];
                desiredCross[index] = cursorMain + ((layerMain - size) * 0.5f);
            }

            layerMainStart[layer] = cursorMain;
            layerMainEnd[layer] = cursorMain + layerMain;
            cursorMain += layerMain + layerGap;
        }

        // Route in flow space: Main runs downstream through the layers, Cross is the perpendicular axis.
        // Every route stays in the gaps between layer bands or outside the node bounds, so no line crosses a node.
        var rects = new FlowRect[n];
        var nodeMinCross = float.PositiveInfinity;
        var nodeMaxCross = float.NegativeInfinity;
        for (var i = 0; i < n; i++)
        {
            var mainSize = isHorizontal ? widths[i] : heights[i];
            var crossSize = isHorizontal ? heights[i] : widths[i];
            var mainStart = desiredCross[i];
            var crossStart = crossCenter[i] - (crossSize * 0.5f);
            rects[i] = new FlowRect(mainStart, mainStart + mainSize, crossStart, crossStart + crossSize);
            if (crossStart < nodeMinCross)
            {
                nodeMinCross = crossStart;
            }

            if (crossStart + crossSize > nodeMaxCross)
            {
                nodeMaxCross = crossStart + crossSize;
            }
        }

        var gapCenters = new float[maxLayer];
        for (var g = 0; g < maxLayer; g++)
        {
            gapCenters[g] = (layerMainEnd[g] + layerMainStart[g + 1]) * 0.5f;
        }

        var plans = new RoutePlan[m];
        var labelWidths = new float[m];
        for (var e = 0; e < m; e++)
        {
            var edge = drafts[e];
            var labelWidth = edge.Label.Length == 0 ? 0f : EstimateEdgeLabelWidth(edge.Label);
            labelWidths[e] = labelWidth;
            var plan = new RoutePlan { GapA = -1, GapB = -1 };
            if (edge.FromIndex == edge.ToIndex)
            {
                plan.Kind = RouteKind.SelfLoop;
            }
            else
            {
                var fromRect = rects[edge.FromIndex];
                var toRect = rects[edge.ToIndex];
                var fromLayer = layers[edge.FromIndex];
                var toLayer = layers[edge.ToIndex];
                if (fromLayer == toLayer)
                {
                    plan.Kind = RouteKind.SameLayer;
                }
                else if (fromLayer < toLayer)
                {
                    var fromCross = fromRect.CrossCenter;
                    var toCross = toRect.CrossCenter;
                    if (MathF.Abs(fromCross - toCross) < 0.5f &&
                        IsVerticalClear(rects, edge.FromIndex, edge.ToIndex, fromCross, fromRect.MainEnd, toRect.MainStart))
                    {
                        plan.Kind = RouteKind.Straight;
                    }
                    else if (toLayer == fromLayer + 1)
                    {
                        plan.Kind = RouteKind.ForwardGap;
                        plan.GapA = fromLayer;
                    }
                    else
                    {
                        if (IsVerticalClear(rects, edge.FromIndex, edge.ToIndex, toCross, gapCenters[fromLayer], toRect.MainStart))
                        {
                            plan.Kind = RouteKind.ForwardGap;
                            plan.GapA = fromLayer;
                        }
                        else if (IsVerticalClear(rects, edge.FromIndex, edge.ToIndex, fromCross, fromRect.MainEnd, gapCenters[toLayer - 1]))
                        {
                            plan.Kind = RouteKind.ForwardGap;
                            plan.GapA = toLayer - 1;
                        }
                        else
                        {
                            plan.Kind = RouteKind.OuterForward;
                            plan.GapA = fromLayer;
                            plan.GapB = toLayer - 1;
                            plan.Side = ChooseOuterSide(fromCross, toCross, nodeMinCross, nodeMaxCross, e);
                        }
                    }
                }
                else
                {
                    var fromCross = fromRect.CrossCenter;
                    var toCross = toRect.CrossCenter;
                    var fromMain = fromRect.MainCenter;
                    var toMain = toRect.MainCenter;
                    var positiveClear =
                        IsCrossSegmentClear(rects, edge.FromIndex, edge.ToIndex, fromMain, fromRect.CrossEnd, nodeMaxCross + 1f) &&
                        IsCrossSegmentClear(rects, edge.FromIndex, edge.ToIndex, toMain, toRect.CrossEnd, nodeMaxCross + 1f);
                    var negativeClear =
                        IsCrossSegmentClear(rects, edge.FromIndex, edge.ToIndex, fromMain, nodeMinCross - 1f, fromRect.CrossStart) &&
                        IsCrossSegmentClear(rects, edge.FromIndex, edge.ToIndex, toMain, nodeMinCross - 1f, toRect.CrossStart);
                    if (positiveClear || negativeClear)
                    {
                        var preferred = ChooseOuterSide(fromCross, toCross, nodeMinCross, nodeMaxCross, e);
                        plan.Kind = RouteKind.BackSide;
                        plan.Side = preferred > 0
                            ? (positiveClear ? (sbyte)1 : (sbyte)-1)
                            : (negativeClear ? (sbyte)-1 : (sbyte)1);
                    }
                    else if (toLayer == fromLayer - 1)
                    {
                        plan.Kind = RouteKind.BackGap;
                        plan.GapA = toLayer;
                    }
                    else
                    {
                        plan.Kind = RouteKind.OuterBack;
                        plan.GapA = fromLayer - 1;
                        plan.GapB = toLayer;
                        plan.Side = ChooseOuterSide(fromCross, toCross, nodeMinCross, nodeMaxCross, e);
                    }
                }
            }

            plans[e] = plan;
        }

        var gapCounts = new int[maxLayer];
        for (var e = 0; e < m; e++)
        {
            var plan = plans[e];
            if (plan.GapA >= 0)
            {
                gapCounts[plan.GapA]++;
            }

            if (plan.GapB >= 0)
            {
                gapCounts[plan.GapB]++;
            }
        }

        var gapCursors = new int[maxLayer];
        var positiveSideCount = 0;
        var negativeSideCount = 0;
        for (var e = 0; e < m; e++)
        {
            var plan = plans[e];
            if (plan.GapA >= 0)
            {
                plan.OrdA = gapCursors[plan.GapA]++;
            }

            if (plan.GapB >= 0)
            {
                plan.OrdB = gapCursors[plan.GapB]++;
            }

            if (plan.Side > 0)
            {
                plan.SideOrd = positiveSideCount++;
            }
            else if (plan.Side < 0)
            {
                plan.SideOrd = negativeSideCount++;
            }

            plans[e] = plan;
        }

        Span<FlowPoint> flowPoints = stackalloc FlowPoint[8];
        var labelCenters = new FlowPoint[m];
        var sceneMinMain = float.PositiveInfinity;
        var sceneMaxMain = float.NegativeInfinity;
        var sceneMinCross = float.PositiveInfinity;
        var sceneMaxCross = float.NegativeInfinity;
        for (var i = 0; i < n; i++)
        {
            var rect = rects[i];
            if (rect.MainStart < sceneMinMain)
            {
                sceneMinMain = rect.MainStart;
            }

            if (rect.MainEnd > sceneMaxMain)
            {
                sceneMaxMain = rect.MainEnd;
            }

            if (rect.CrossStart < sceneMinCross)
            {
                sceneMinCross = rect.CrossStart;
            }

            if (rect.CrossEnd > sceneMaxCross)
            {
                sceneMaxCross = rect.CrossEnd;
            }
        }

        for (var e = 0; e < m; e++)
        {
            var edge = drafts[e];
            var pointCount = BuildRoutePoints(
                plans[e],
                rects[edge.FromIndex],
                rects[edge.ToIndex],
                gapCenters,
                gapCounts,
                layerGap,
                nodeMinCross,
                nodeMaxCross,
                flowPoints);
            for (var k = 0; k < pointCount; k++)
            {
                var point = flowPoints[k];
                if (point.Main - 2f < sceneMinMain)
                {
                    sceneMinMain = point.Main - 2f;
                }

                if (point.Main + 2f > sceneMaxMain)
                {
                    sceneMaxMain = point.Main + 2f;
                }

                if (point.Cross - 2f < sceneMinCross)
                {
                    sceneMinCross = point.Cross - 2f;
                }

                if (point.Cross + 2f > sceneMaxCross)
                {
                    sceneMaxCross = point.Cross + 2f;
                }
            }

            var labelWidth = labelWidths[e];
            if (labelWidth > 0f)
            {
                FlowPoint center;
                if (plans[e].Kind == RouteKind.SelfLoop)
                {
                    var fromRect = rects[edge.FromIndex];
                    var offset = isHorizontal ? 18f : labelWidth * 0.5f + 18f;
                    center = new FlowPoint(fromRect.MainCenter, fromRect.CrossEnd + offset);
                }
                else
                {
                    center = ChooseLabelCenter(
                        flowPoints[..pointCount],
                        labelWidth,
                        isHorizontal,
                        rects,
                        labelCenters,
                        labelWidths,
                        e);
                }

                labelCenters[e] = center;
                var halfMain = isHorizontal ? labelWidth * 0.5f : 9f;
                var halfCross = isHorizontal ? 9f : labelWidth * 0.5f;
                if (center.Main - halfMain < sceneMinMain)
                {
                    sceneMinMain = center.Main - halfMain;
                }

                if (center.Main + halfMain > sceneMaxMain)
                {
                    sceneMaxMain = center.Main + halfMain;
                }

                if (center.Cross - halfCross < sceneMinCross)
                {
                    sceneMinCross = center.Cross - halfCross;
                }

                if (center.Cross + halfCross > sceneMaxCross)
                {
                    sceneMaxCross = center.Cross + halfCross;
                }
            }
        }

        var flowCanvasMain = (sceneMaxMain - sceneMinMain) + (PadMain * 2f);
        var flowCanvasCross = (sceneMaxCross - sceneMinCross) + (PadCross * 2f);
        var shiftMain = PadMain - sceneMinMain;
        var shiftCross = PadCross - sceneMinCross;
        var canvasWidth = MathF.Max(220f, isHorizontal ? flowCanvasMain : flowCanvasCross);
        var canvasHeight = MathF.Max(110f, isHorizontal ? flowCanvasCross : flowCanvasMain);

        for (var layer = 0; layer <= maxLayer; layer++)
        {
            var start = layerStarts[layer];
            var end = layerStarts[layer + 1];
            for (var k = start; k < end; k++)
            {
                cursor[layerNodes[k]] = k - start;
            }
        }

        var layoutNodes = new GraphNode[n];
        for (var i = 0; i < n; i++)
        {
            var rect = rects[i];
            var mainLeft = rect.MainStart + shiftMain;
            var crossLeft = rect.CrossStart + shiftCross;
            float x;
            float y;
            if (isHorizontal)
            {
                x = mainLeft;
                y = crossLeft;
                if (direction == GraphDirection.RightLeft)
                {
                    x = flowCanvasMain - (x + widths[i]);
                }
            }
            else
            {
                x = crossLeft;
                y = mainLeft;
                if (direction == GraphDirection.BottomUp)
                {
                    y = flowCanvasMain - (y + heights[i]);
                }
            }

            layoutNodes[i] = new GraphNode(
                nodes[i].Id,
                nodes[i].Label,
                nodes[i].Shape,
                layers[i],
                cursor[i],
                x,
                y,
                widths[i],
                heights[i]);
        }

        var layoutEdges = new GraphEdge[m];
        Span<ScreenPoint> screenPoints = stackalloc ScreenPoint[8];
        for (var e = 0; e < m; e++)
        {
            var edge = drafts[e];
            var pointCount = BuildRoutePoints(
                plans[e],
                rects[edge.FromIndex],
                rects[edge.ToIndex],
                gapCenters,
                gapCounts,
                layerGap,
                nodeMinCross,
                nodeMaxCross,
                flowPoints);
            var screenCount = 0;
            for (var k = 0; k < pointCount; k++)
            {
                var point = MapFlowPoint(flowPoints[k], isHorizontal, direction, shiftMain, shiftCross, flowCanvasMain);
                if (screenCount > 0)
                {
                    var previous = screenPoints[screenCount - 1];
                    if (MathF.Abs(point.X - previous.X) < 0.01f && MathF.Abs(point.Y - previous.Y) < 0.01f)
                    {
                        continue;
                    }
                }

                screenPoints[screenCount++] = point;
            }

            if (screenCount == 1)
            {
                screenPoints[1] = screenPoints[0];
                screenCount = 2;
            }

            const float strokeWidth = 1f;
            VectorPath? routePath = null;
            var routeX = 0f;
            var routeY = 0f;
            var routeWidth = 0f;
            var routeHeight = 0f;
            if (screenCount > 2)
            {
                routePath = BuildRoutePath(screenPoints[..screenCount], strokeWidth, out routeX, out routeY, out routeWidth, out routeHeight);
            }

            float startX;
            float startY;
            float endX;
            float endY;
            if (screenCount <= 2)
            {
                startX = screenPoints[0].X;
                startY = screenPoints[0].Y;
                endX = screenPoints[1].X;
                endY = screenPoints[1].Y;
            }
            else
            {
                var previous = screenPoints[screenCount - 2];
                var last = screenPoints[screenCount - 1];
                endX = last.X;
                endY = last.Y;
                var dx = last.X - previous.X;
                var dy = last.Y - previous.Y;
                var length = MathF.Abs(dx) + MathF.Abs(dy);
                if (length > 0.01f)
                {
                    var arrowTail = MathF.Min(7f, length);
                    startX = last.X - (dx / length * arrowTail);
                    startY = last.Y - (dy / length * arrowTail);
                }
                else
                {
                    startX = previous.X;
                    startY = previous.Y;
                }
            }

            var labelX = 0f;
            var labelY = 0f;
            var labelWidth = labelWidths[e];
            if (labelWidth > 0f)
            {
                var labelCenter = MapFlowPoint(
                    labelCenters[e],
                    isHorizontal,
                    direction,
                    shiftMain,
                    shiftCross,
                    flowCanvasMain);
                labelX = labelCenter.X - (labelWidth * 0.5f);
                labelY = labelCenter.Y - 9f;
            }

            layoutEdges[e] = new GraphEdge(
                edge.FromIndex,
                edge.ToIndex,
                edge.Label,
                edge.Style,
                labelWidth,
                routePath,
                routeX,
                routeY,
                routeWidth,
                routeHeight,
                startX,
                startY,
                endX,
                endY,
                labelX,
                labelY);
        }

        return new CachedDiagram(
            kind,
            true,
            new GraphLayout(direction, layoutNodes, layoutEdges, canvasWidth, canvasHeight),
            null,
            null);
    }

    private static float EstimateEdgeLabelWidth(string label) =>
        Math.Clamp(EstimateTextWidth(label) + 12f, 28f, 130f);

    private static bool IsVerticalClear(FlowRect[] rects, int ignoreA, int ignoreB, float cross, float mainFrom, float mainTo)
    {
        if (mainTo < mainFrom)
        {
            (mainFrom, mainTo) = (mainTo, mainFrom);
        }

        for (var i = 0; i < rects.Length; i++)
        {
            if (i == ignoreA || i == ignoreB)
            {
                continue;
            }

            var rect = rects[i];
            if (cross < rect.CrossStart - 1f || cross > rect.CrossEnd + 1f)
            {
                continue;
            }

            if (mainTo > rect.MainStart + 1f && mainFrom < rect.MainEnd - 1f)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsCrossSegmentClear(FlowRect[] rects, int ignoreA, int ignoreB, float main, float crossFrom, float crossTo)
    {
        if (crossTo < crossFrom)
        {
            (crossFrom, crossTo) = (crossTo, crossFrom);
        }

        for (var i = 0; i < rects.Length; i++)
        {
            if (i == ignoreA || i == ignoreB)
            {
                continue;
            }

            var rect = rects[i];
            if (main < rect.MainStart - 1f || main > rect.MainEnd + 1f)
            {
                continue;
            }

            if (crossTo > rect.CrossStart - 1f && crossFrom < rect.CrossEnd + 1f)
            {
                return false;
            }
        }

        return true;
    }

    private static float GapLane(int gap, int ordinal, int count, ReadOnlySpan<float> gapCenters, float layerGap)
    {
        if (count <= 1)
        {
            return gapCenters[gap];
        }

        var step = MathF.Min(8f, layerGap * 0.45f / (count - 1));
        return gapCenters[gap] + ((ordinal - ((count - 1) * 0.5f)) * step);
    }

    private static float SideLane(sbyte side, int ordinal, float minCross, float maxCross) =>
        side > 0 ? maxCross + 14f + (ordinal * 10f) : minCross - 14f - (ordinal * 10f);

    private static sbyte ChooseOuterSide(float fromCross, float toCross, float minCross, float maxCross, int edgeIndex)
    {
        var laneNegative = minCross - 14f;
        var lanePositive = maxCross + 14f;
        var costNegative = MathF.Abs(fromCross - laneNegative) + MathF.Abs(toCross - laneNegative);
        var costPositive = MathF.Abs(fromCross - lanePositive) + MathF.Abs(toCross - lanePositive);
        if (MathF.Abs(costNegative - costPositive) < 4f)
        {
            return (sbyte)((edgeIndex & 1) == 0 ? 1 : -1);
        }

        return (sbyte)(costPositive < costNegative ? 1 : -1);
    }

    private static int BuildRoutePoints(
        RoutePlan plan,
        FlowRect from,
        FlowRect to,
        ReadOnlySpan<float> gapCenters,
        ReadOnlySpan<int> gapCounts,
        float layerGap,
        float minCross,
        float maxCross,
        Span<FlowPoint> points)
    {
        var fromMain = from.MainCenter;
        var toMain = to.MainCenter;
        var fromCross = from.CrossCenter;
        var toCross = to.CrossCenter;
        switch (plan.Kind)
        {
            case RouteKind.Straight:
                points[0] = new FlowPoint(from.MainEnd, fromCross);
                points[1] = new FlowPoint(to.MainStart, toCross);
                return 2;

            case RouteKind.SameLayer:
                if (fromCross <= toCross)
                {
                    points[0] = new FlowPoint(fromMain, from.CrossEnd);
                    points[1] = new FlowPoint(toMain, to.CrossStart);
                }
                else
                {
                    points[0] = new FlowPoint(fromMain, from.CrossStart);
                    points[1] = new FlowPoint(toMain, to.CrossEnd);
                }

                return 2;

            case RouteKind.ForwardGap:
            {
                var channel = GapLane(plan.GapA, plan.OrdA, gapCounts[plan.GapA], gapCenters, layerGap);
                points[0] = new FlowPoint(from.MainEnd, fromCross);
                points[1] = new FlowPoint(channel, fromCross);
                points[2] = new FlowPoint(channel, toCross);
                points[3] = new FlowPoint(to.MainStart, toCross);
                return 4;
            }

            case RouteKind.BackGap:
            {
                var channel = GapLane(plan.GapA, plan.OrdA, gapCounts[plan.GapA], gapCenters, layerGap);
                points[0] = new FlowPoint(from.MainStart, fromCross);
                points[1] = new FlowPoint(channel, fromCross);
                points[2] = new FlowPoint(channel, toCross);
                points[3] = new FlowPoint(to.MainEnd, toCross);
                return 4;
            }

            case RouteKind.OuterForward:
            {
                var gapA = GapLane(plan.GapA, plan.OrdA, gapCounts[plan.GapA], gapCenters, layerGap);
                var gapB = GapLane(plan.GapB, plan.OrdB, gapCounts[plan.GapB], gapCenters, layerGap);
                var lane = SideLane(plan.Side, plan.SideOrd, minCross, maxCross);
                points[0] = new FlowPoint(from.MainEnd, fromCross);
                points[1] = new FlowPoint(gapA, fromCross);
                points[2] = new FlowPoint(gapA, lane);
                points[3] = new FlowPoint(gapB, lane);
                points[4] = new FlowPoint(gapB, toCross);
                points[5] = new FlowPoint(to.MainStart, toCross);
                return 6;
            }

            case RouteKind.OuterBack:
            {
                var gapA = GapLane(plan.GapA, plan.OrdA, gapCounts[plan.GapA], gapCenters, layerGap);
                var gapB = GapLane(plan.GapB, plan.OrdB, gapCounts[plan.GapB], gapCenters, layerGap);
                var lane = SideLane(plan.Side, plan.SideOrd, minCross, maxCross);
                points[0] = new FlowPoint(from.MainStart, fromCross);
                points[1] = new FlowPoint(gapA, fromCross);
                points[2] = new FlowPoint(gapA, lane);
                points[3] = new FlowPoint(gapB, lane);
                points[4] = new FlowPoint(gapB, toCross);
                points[5] = new FlowPoint(to.MainEnd, toCross);
                return 6;
            }

            case RouteKind.BackSide:
            {
                var lane = SideLane(plan.Side, plan.SideOrd, minCross, maxCross);
                var fromEdge = plan.Side > 0 ? from.CrossEnd : from.CrossStart;
                var toEdge = plan.Side > 0 ? to.CrossEnd : to.CrossStart;
                points[0] = new FlowPoint(fromMain, fromEdge);
                points[1] = new FlowPoint(fromMain, lane);
                points[2] = new FlowPoint(toMain, lane);
                points[3] = new FlowPoint(toMain, toEdge);
                return 4;
            }

            default:
                points[0] = new FlowPoint(fromMain - 8f, from.CrossEnd);
                points[1] = new FlowPoint(fromMain - 8f, from.CrossEnd + 16f);
                points[2] = new FlowPoint(fromMain + 8f, from.CrossEnd + 16f);
                points[3] = new FlowPoint(fromMain + 8f, from.CrossEnd);
                return 4;
        }
    }

    private static FlowPoint FindLabelCenter(ReadOnlySpan<FlowPoint> points)
    {
        var best = -1f;
        var center = points[0];
        for (var i = 0; i < points.Length - 1; i++)
        {
            var current = points[i];
            var next = points[i + 1];
            var length = MathF.Abs(next.Main - current.Main) + MathF.Abs(next.Cross - current.Cross);
            if (length > best)
            {
                best = length;
                center = new FlowPoint((current.Main + next.Main) * 0.5f, (current.Cross + next.Cross) * 0.5f);
            }
        }

        return center;
    }

    private static FlowPoint ChooseLabelCenter(
        ReadOnlySpan<FlowPoint> points,
        float labelWidth,
        bool isHorizontal,
        FlowRect[] rects,
        FlowPoint[] placedCenters,
        float[] labelWidths,
        int edgeIndex)
    {
        var bestScore = float.NegativeInfinity;
        var best = FindLabelCenter(points);
        for (var i = 0; i < points.Length - 1; i++)
        {
            var current = points[i];
            var next = points[i + 1];
            var deltaMain = next.Main - current.Main;
            var deltaCross = next.Cross - current.Cross;
            var length = MathF.Abs(deltaMain) + MathF.Abs(deltaCross);
            if (length < 0.5f)
            {
                continue;
            }

            var center = new FlowPoint((current.Main + next.Main) * 0.5f, (current.Cross + next.Cross) * 0.5f);
            if (!IsLabelBoxFree(center, labelWidth, isHorizontal, rects, placedCenters, labelWidths, edgeIndex))
            {
                continue;
            }

            var extent = MathF.Abs(deltaMain) >= MathF.Abs(deltaCross)
                ? (isHorizontal ? labelWidth : 18f)
                : (isHorizontal ? 18f : labelWidth);
            var score = (length >= extent + 2f ? 100_000f : 0f) + length;
            if (isHorizontal && i == points.Length - 2)
            {
                score += 40_000f;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = center;
            }
        }

        return best;
    }

    private static bool IsLabelBoxFree(
        FlowPoint center,
        float labelWidth,
        bool isHorizontal,
        FlowRect[] rects,
        FlowPoint[] placedCenters,
        float[] labelWidths,
        int edgeIndex)
    {
        var halfMain = isHorizontal ? labelWidth * 0.5f : 9f;
        var halfCross = isHorizontal ? 9f : labelWidth * 0.5f;
        var minMain = center.Main - halfMain;
        var maxMain = center.Main + halfMain;
        var minCross = center.Cross - halfCross;
        var maxCross = center.Cross + halfCross;
        const float Margin = 1f;
        for (var i = 0; i < rects.Length; i++)
        {
            var rect = rects[i];
            if (maxMain > rect.MainStart - Margin &&
                minMain < rect.MainEnd + Margin &&
                maxCross > rect.CrossStart - Margin &&
                minCross < rect.CrossEnd + Margin)
            {
                return false;
            }
        }

        for (var i = 0; i < edgeIndex; i++)
        {
            var width = labelWidths[i];
            if (width <= 0f)
            {
                continue;
            }

            var other = placedCenters[i];
            var otherHalfMain = isHorizontal ? width * 0.5f : 9f;
            var otherHalfCross = isHorizontal ? 9f : width * 0.5f;
            if (maxMain > other.Main - otherHalfMain - 1f &&
                minMain < other.Main + otherHalfMain + 1f &&
                maxCross > other.Cross - otherHalfCross - 1f &&
                minCross < other.Cross + otherHalfCross + 1f)
            {
                return false;
            }
        }

        return true;
    }

    private static ScreenPoint MapFlowPoint(
        FlowPoint point,
        bool isHorizontal,
        GraphDirection direction,
        float shiftMain,
        float shiftCross,
        float flowCanvasMain)
    {
        var main = point.Main + shiftMain;
        var cross = point.Cross + shiftCross;
        float x;
        float y;
        if (isHorizontal)
        {
            x = main;
            y = cross;
        }
        else
        {
            x = cross;
            y = main;
        }

        if (direction == GraphDirection.BottomUp)
        {
            y = flowCanvasMain - y;
        }
        else if (direction == GraphDirection.RightLeft)
        {
            x = flowCanvasMain - x;
        }

        return new ScreenPoint(x, y);
    }

    private static VectorPath BuildRoutePath(
        ReadOnlySpan<ScreenPoint> points,
        float strokeWidth,
        out float x,
        out float y,
        out float width,
        out float height)
    {
        const float Pad = 4f;
        var minX = float.PositiveInfinity;
        var minY = float.PositiveInfinity;
        var maxX = float.NegativeInfinity;
        var maxY = float.NegativeInfinity;
        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            if (point.X < minX)
            {
                minX = point.X;
            }

            if (point.Y < minY)
            {
                minY = point.Y;
            }

            if (point.X > maxX)
            {
                maxX = point.X;
            }

            if (point.Y > maxY)
            {
                maxY = point.Y;
            }
        }

        x = minX - Pad;
        y = minY - Pad;
        width = (maxX - minX) + (Pad * 2f);
        height = (maxY - minY) + (Pad * 2f);

        var builder = new PathBuilder();
        var first = points[0];
        builder.MoveTo(first.X - x, first.Y - y);
        for (var i = 1; i < points.Length - 1; i++)
        {
            var previous = points[i - 1];
            var current = points[i];
            var next = points[i + 1];
            var inX = current.X - previous.X;
            var inY = current.Y - previous.Y;
            var outX = next.X - current.X;
            var outY = next.Y - current.Y;
            var inLength = MathF.Abs(inX) + MathF.Abs(inY);
            var outLength = MathF.Abs(outX) + MathF.Abs(outY);
            if (inLength < 0.01f || outLength < 0.01f)
            {
                continue;
            }

            var radius = MathF.Min(8f, MathF.Min(inLength, outLength) * 0.5f);
            var entryX = current.X - (inX / inLength * radius);
            var entryY = current.Y - (inY / inLength * radius);
            var exitX = current.X + (outX / outLength * radius);
            var exitY = current.Y + (outY / outLength * radius);
            builder.LineTo(entryX - x, entryY - y);
            builder.QuadTo(current.X - x, current.Y - y, exitX - x, exitY - y);
        }

        var last = points[^1];
        builder.LineTo(last.X - x, last.Y - y);
        return builder.Build(
            new RectF(0f, 0f, width, height),
            FillRule.NonZero,
            new PathStroke(strokeWidth, LineCap.Round, LineJoin.Round, 4f));
    }

    private static void RenderLayeredGraph2D<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        GraphLayout layout,
        long baseId)
        where TMessage : struct
    {
        using (ui.Column(id: baseId)
            .Width(layout.CanvasWidth)
            .Height(layout.CanvasHeight)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(p.SurfaceInput))
        {
            // 1. Draw all vector edges first so nodes sit cleanly on top.
            for (var eIdx = 0; eIdx < layout.Edges.Length; eIdx++)
            {
                var edge = layout.Edges[eIdx];
                var isThick = edge.Style is EdgeStyle.ThickArrow or EdgeStyle.ThickLine;
                var strokeColor = isThick ? p.BrandAction : p.TextMuted;
                const float strokeWidth = 1f;
                var drawHead = edge.Style is EdgeStyle.SolidArrow or EdgeStyle.DashedArrow or EdgeStyle.ThickArrow;
                if (edge.RoutePath is { } path)
                {
                    ui.Icon(path, id: baseId + 1_000 + (eIdx * 4))
                        .Absolute(edge.RouteX, edge.RouteY)
                        .Size(edge.RouteWidth, edge.RouteHeight)
                        .TextColor(strokeColor)
                        .Decorative();
                    if (drawHead)
                    {
                        ui.Arrow(
                            edge.StartX,
                            edge.StartY,
                            edge.EndX,
                            edge.EndY,
                            color: strokeColor,
                            width: strokeWidth,
                            id: baseId + 1_001 + (eIdx * 4));
                    }
                }
                else if (drawHead)
                {
                    ui.Arrow(
                        edge.StartX,
                        edge.StartY,
                        edge.EndX,
                        edge.EndY,
                        color: strokeColor,
                        width: strokeWidth,
                        id: baseId + 1_000 + (eIdx * 4));
                }
                else
                {
                    ui.Line(
                        edge.StartX,
                        edge.StartY,
                        edge.EndX,
                        edge.EndY,
                        color: strokeColor,
                        width: strokeWidth,
                        id: baseId + 1_000 + (eIdx * 4));
                }
            }

            // 2. Draw all nodes at their exact 2D positions.
            for (var nIdx = 0; nIdx < layout.Nodes.Length; nIdx++)
            {
                var node = layout.Nodes[nIdx];
                if (node.Shape == NodeShape.StartEnd)
                {
                    ui.Box(id: baseId + 20_000 + nIdx)
                        .Absolute(node.X, node.Y)
                        .Size(node.Width)
                        .Radius(node.Width * 0.5f)
                        .Fill(p.BrandAction)
                        .Border(2f, p.CardBg);
                    continue;
                }

                var isDiamond = node.Shape == NodeShape.Diamond;
                var fill = node.Shape switch
                {
                    NodeShape.Diamond => p.BrandTint,
                    NodeShape.Stadium => p.SurfaceSubtle,
                    _ => p.CardBg,
                };
                var border = node.Shape switch
                {
                    NodeShape.Diamond => p.BrandTintBorder,
                    NodeShape.Stadium => p.BorderStrong,
                    _ => p.Border,
                };
                var multiline = node.Label.Contains('\n');

                if (isDiamond)
                {
                    var cx = node.X + (node.Width * 0.5f);
                    var cy = node.Y + (node.Height * 0.5f);
                    var side = MathF.Sqrt(node.Width * node.Height * 0.5f);
                    var diagonal = side * MathF.Sqrt(2f);
                    var scaleX = node.Width / diagonal;
                    var scaleY = node.Height / diagonal;
                    using (ui.Column(id: baseId + 20_000 + nIdx)
                        .Absolute(cx - (side * 0.5f), cy - (side * 0.5f))
                        .Size(side)
                        .Scale(scaleX, scaleY))
                    {
                        ui.Box()
                            .Size(side)
                            .Rotate(45f)
                            .Radius(1.5f)
                            .Fill(fill)
                            .Border(1f, border);
                    }

                    using (ui.Row(id: baseId + 30_000 + nIdx)
                        .Absolute(node.X, node.Y)
                        .Width(node.Width)
                        .Height(node.Height)
                        .PadX(10f)
                        .ItemsCenter()
                        .Justify(Justify.Center))
                    {
                        if (multiline)
                        {
                            ui.Text(node.Label)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .UiBold(true)
                                .TextColor(p.TextPrimary)
                                .Wrap()
                                .TextAlign(TextAlign.Center);
                        }
                        else
                        {
                            ui.Text(node.Label)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .UiBold(true)
                                .TextColor(p.TextPrimary)
                                .Ellipsis();
                        }
                    }

                    continue;
                }

                var radius = node.Shape switch
                {
                    NodeShape.Stadium or NodeShape.Circle => node.Height * 0.5f,
                    NodeShape.Rounded => ForgeMetrics.RadiusMd,
                    _ => 4f,
                };

                using (ui.Row(id: baseId + 20_000 + nIdx)
                    .Absolute(node.X, node.Y)
                    .Width(node.Width)
                    .Height(node.Height)
                    .PadX(8f)
                    .Radius(radius)
                    .Fill(fill)
                    .Border(1f, border)
                    .ItemsCenter()
                    .Justify(Justify.Center))
                {
                    if (multiline)
                    {
                        ui.Text(node.Label)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextPrimary)
                            .Wrap()
                            .TextAlign(TextAlign.Center);
                    }
                    else
                    {
                        ui.Text(node.Label)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextPrimary)
                            .Ellipsis();
                    }
                }
            }

            // 3. Edge labels sit above the lines and nodes as compact pills.
            for (var eIdx = 0; eIdx < layout.Edges.Length; eIdx++)
            {
                var edge = layout.Edges[eIdx];
                if (edge.Label.Length > 0)
                {
                    RenderEdgeLabel(ui, p, edge, edge.LabelX, edge.LabelY, baseId + 10_000 + eIdx);
                }
            }
        }
    }

    private static void RenderEdgeLabel<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        in GraphEdge edge,
        float x,
        float y,
        long id)
        where TMessage : struct
    {
        if (edge.Label.Length == 0)
        {
            return;
        }

        using (ui.Row(id: id)
            .Absolute(x, y)
            .Width(edge.LabelWidth)
            .Height(18f)
            .Radius(ForgeMetrics.RadiusPill)
            .Fill(p.CardBg)
            .Border(1f, p.Border)
            .ItemsCenter()
            .Justify(Justify.Center))
        {
            ui.Text(edge.Label)
                .FontSize(ForgeMetrics.FontSize2xs)
                .TextColor(p.TextPrimary)
                .Ellipsis();
        }
    }

    // -------------------------------------------------------------------------
    // 2. Strict 2D Vertical-Lifeline Sequence Diagram Parser & Renderer
    // -------------------------------------------------------------------------

    private static CachedDiagram ParseSequence(ReadOnlySpan<char> code)
    {
        var participants = new List<(string Id, string Label)>();
        var participantIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var messages = new List<(int From, int To, string Text, bool IsDashed)>();

        int EnsureParticipant(ReadOnlySpan<char> idSpan, ReadOnlySpan<char> labelSpan)
        {
            var id = idSpan.Trim().ToString();
            if (id.Length == 0)
            {
                return -1;
            }

            if (participantIndex.TryGetValue(id, out var existing))
            {
                return existing;
            }

            var label = labelSpan.IsEmpty ? id : labelSpan.Trim().ToString();
            var idx = participants.Count;
            participants.Add((id, label));
            participantIndex[id] = idx;
            return idx;
        }

        var rem = code;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;

            if (line.IsEmpty || line.StartsWith("%%") || StartsWithToken(line, "sequenceDiagram"))
            {
                continue;
            }

            if (StartsWithToken(line, "participant") || StartsWithToken(line, "actor"))
            {
                var body = line[(line.IndexOfAny(' ', '\t') + 1)..].Trim();
                var asIdx = body.IndexOf(" as ", StringComparison.OrdinalIgnoreCase);
                if (asIdx > 0)
                {
                    EnsureParticipant(body[..asIdx], body[(asIdx + 4)..]);
                }
                else
                {
                    EnsureParticipant(body, body);
                }

                continue;
            }

            var (arrowIdx, arrowLen, isDashed) = FindSequenceArrow(line);
            if (arrowIdx <= 0)
            {
                if (StartsWithToken(line, "autonumber") ||
                    StartsWithToken(line, "activate") ||
                    StartsWithToken(line, "deactivate") ||
                    StartsWithToken(line, "Note") ||
                    StartsWithToken(line, "loop") ||
                    StartsWithToken(line, "alt") ||
                    StartsWithToken(line, "else") ||
                    StartsWithToken(line, "opt") ||
                    StartsWithToken(line, "par") ||
                    StartsWithToken(line, "and") ||
                    StartsWithToken(line, "end") ||
                    StartsWithToken(line, "rect"))
                {
                    continue;
                }

                return new CachedDiagram(ForgeMermaidDiagramKind.Sequence, false, null, null, null);
            }

            var fromSpan = line[..arrowIdx].Trim();
            var rest = line[(arrowIdx + arrowLen)..].Trim();
            var colon = rest.IndexOf(':');
            var toSpan = (colon >= 0 ? rest[..colon] : rest).Trim().TrimStart("+-");
            var msgSpan = colon >= 0 ? rest[(colon + 1)..].Trim() : default;

            var fromIdx = EnsureParticipant(fromSpan, fromSpan);
            var toIdx = EnsureParticipant(toSpan, toSpan);
            if (fromIdx >= 0 && toIdx >= 0)
            {
                messages.Add((fromIdx, toIdx, msgSpan.ToString(), isDashed));
            }
        }

        if (participants.Count == 0 || messages.Count == 0)
        {
            return new CachedDiagram(ForgeMermaidDiagramKind.Sequence, false, null, null, null);
        }

        const float PadX = 20f;
        const float PadY = 16f;
        const float BoxHeight = 28f;
        const float ColGap = 48f;
        const float RowStep = 34f;

        var layoutParticipants = new SequenceParticipant[participants.Count];
        var curX = PadX;
        for (var i = 0; i < participants.Count; i++)
        {
            var boxW = Math.Clamp(EstimateTextWidth(participants[i].Label) + 22f, 76f, 150f);
            layoutParticipants[i] = new SequenceParticipant(participants[i].Id, participants[i].Label, curX + (boxW * 0.5f), boxW);
            curX += boxW + ColGap;
        }

        var topBoxY = PadY;
        var firstMsgY = topBoxY + BoxHeight + 28f;
        var layoutMessages = new SequenceMessage[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            layoutMessages[i] = new SequenceMessage(m.From, m.To, m.Text, m.IsDashed, firstMsgY + (i * RowStep));
        }

        var bottomBoxY = firstMsgY + (messages.Count * RowStep) + 12f;
        var canvasW = MathF.Max(260f, curX - ColGap + PadX + 24f);
        var canvasH = bottomBoxY + BoxHeight + PadY;

        return new CachedDiagram(
            ForgeMermaidDiagramKind.Sequence,
            true,
            null,
            new SequenceLayout(layoutParticipants, layoutMessages, topBoxY, bottomBoxY, BoxHeight, canvasW, canvasH),
            null);
    }

    private static void RenderSequence2D<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        SequenceLayout layout,
        long baseId)
        where TMessage : struct
    {
        using (ui.Column(id: baseId)
            .Width(layout.CanvasWidth)
            .Height(layout.CanvasHeight)
            .Radius(ForgeMetrics.RadiusSm)
            .Dots(p.DividerSubtle, 1.2f, 14f, p.SurfaceInput))
        {
            // 1. Vertical lifelines
            var lifelineTop = layout.TopBoxY + layout.BoxHeight;
            var lifelineBottom = layout.BottomBoxY;
            for (var i = 0; i < layout.Participants.Length; i++)
            {
                var cx = layout.Participants[i].CenterX;
                ui.Line(cx, lifelineTop, cx, lifelineBottom, color: p.BorderStrong, width: 1f, id: baseId + 100 + i);
            }

            // 2. Top & bottom participant boxes
            for (var i = 0; i < layout.Participants.Length; i++)
            {
                var part = layout.Participants[i];
                var bx = part.CenterX - (part.BoxWidth * 0.5f);
                using (ui.Row(id: baseId + 200 + i)
                    .Absolute(bx, layout.TopBoxY)
                    .Width(part.BoxWidth)
                    .Height(layout.BoxHeight)
                    .PadX(8f)
                    .Radius(ForgeMetrics.RadiusSm)
                    .Fill(p.BrandTint)
                    .Border(1f, p.BrandTintBorder)
                    .ItemsCenter()
                    .Justify(Justify.Center))
                {
                    ui.Text(part.Label).Font(ForgeFonts.CodeBold).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.BrandAction).Ellipsis();
                }

                using (ui.Row(id: baseId + 300 + i)
                    .Absolute(bx, layout.BottomBoxY)
                    .Width(part.BoxWidth)
                    .Height(layout.BoxHeight)
                    .PadX(8f)
                    .Radius(ForgeMetrics.RadiusSm)
                    .Fill(p.CardBg)
                    .Border(1f, p.Border)
                    .ItemsCenter()
                    .Justify(Justify.Center))
                {
                    ui.Text(part.Label).Font(ForgeFonts.CodeBold).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Ellipsis();
                }
            }

            // 3. Message arrows and self-call loops
            for (var i = 0; i < layout.Messages.Length; i++)
            {
                var msg = layout.Messages[i];
                var x0 = layout.Participants[msg.FromIndex].CenterX;
                var x1 = layout.Participants[msg.ToIndex].CenterX;
                var color = msg.IsDashed ? p.TextSecondary : p.BrandAction;
                var strokeW = msg.IsDashed ? 1.2f : 1.6f;

                if (msg.FromIndex == msg.ToIndex)
                {
                    // Self-call loop
                    const float loopW = 30f;
                    const float loopH = 14f;
                    ui.Line(x0, msg.Y - 4f, x0 + loopW, msg.Y - 4f, color: color, width: strokeW, id: baseId + 400 + (i * 4));
                    ui.Line(x0 + loopW, msg.Y - 4f, x0 + loopW, msg.Y + loopH - 4f, color: color, width: strokeW, id: baseId + 401 + (i * 4));
                    ui.Arrow(x0 + loopW, msg.Y + loopH - 4f, x0, msg.Y + loopH - 4f, color: color, width: strokeW, id: baseId + 402 + (i * 4));
                    if (!string.IsNullOrEmpty(msg.Text))
                    {
                        ui.Text(msg.Text, id: baseId + 403 + (i * 4))
                            .Absolute(x0 + loopW + 6f, msg.Y - 6f)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextPrimary);
                    }
                }
                else
                {
                    ui.Arrow(x0, msg.Y, x1, msg.Y, color: color, width: strokeW, id: baseId + 400 + (i * 4));
                    if (!string.IsNullOrEmpty(msg.Text))
                    {
                        var spanW = MathF.Abs(x1 - x0);
                        var labelX = MathF.Min(x0, x1) + 6f;
                        using (ui.Row(id: baseId + 401 + (i * 4))
                            .Absolute(labelX, msg.Y - 17f)
                            .Width(MathF.Max(40f, spanW - 12f))
                            .Justify(Justify.Center))
                        {
                            ui.Text(msg.Text)
                                .FontSize(ForgeMetrics.FontSize2xs)
                                .TextColor(p.TextPrimary)
                                .Ellipsis();
                        }
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 3. Strict 2D Circular Pie Chart Parser & Renderer (RingSlice)
    // -------------------------------------------------------------------------

    private static CachedDiagram ParsePie(ReadOnlySpan<char> code)
    {
        var title = string.Empty;
        var slices = new List<(string Label, double Value)>();
        var total = 0d;

        var rem = code;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;

            if (line.IsEmpty || line.StartsWith("%%") || StartsWithToken(line, "pie"))
            {
                continue;
            }

            if (StartsWithToken(line, "title"))
            {
                title = line[5..].Trim().ToString();
                continue;
            }

            var sep = line.LastIndexOf(':');
            if (sep > 0 && sep + 1 < line.Length &&
                double.TryParse(line[(sep + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) &&
                val > 0d)
            {
                var label = line[..sep].Trim().Trim('"').ToString();
                if (label.Length > 0)
                {
                    slices.Add((label, val));
                    total += val;
                    continue;
                }
            }

            return new CachedDiagram(ForgeMermaidDiagramKind.Pie, false, null, null, null);
        }

        if (slices.Count == 0 || total <= 0d)
        {
            return new CachedDiagram(ForgeMermaidDiagramKind.Pie, false, null, null, null);
        }

        var result = new PieSlice[slices.Count];
        for (var i = 0; i < slices.Count; i++)
        {
            result[i] = new PieSlice(slices[i].Label, slices[i].Value, (float)(slices[i].Value / total * 100d));
        }

        return new CachedDiagram(ForgeMermaidDiagramKind.Pie, true, null, null, new PieLayout(title, result, total));
    }

    private static void RenderPie2D<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        PieLayout layout,
        long baseId)
        where TMessage : struct
    {
        if (!string.IsNullOrEmpty(layout.Title))
        {
            ui.Text(layout.Title, id: baseId)
                .FontSize(ForgeMetrics.FontSizeSm)
                .UiBold()
                .TextColor(p.TextPrimary);
        }

        const float PieSize = 136f;
        using (ui.Row(id: baseId + 1).FillWidth().Gap(18f).ItemsCenter().Wrap())
        {
            // Stacked circular RingSlice sectors (0° at 12 o'clock clockwise, thickness >= radius fills full pie)
            using (ui.Column(id: baseId + 2).Size(PieSize))
            {
                var startDeg = 0f;
                for (var i = 0; i < layout.Slices.Length; i++)
                {
                    var sweepDeg = i == layout.Slices.Length - 1
                        ? MathF.Max(0.5f, 360f - startDeg)
                        : (float)(layout.Slices[i].Value / layout.Total * 360d);
                    var family = (ForgeStepFamily)(i % 13);
                    var (_, sliceColor, _) = p.GetSegmentColorsForTheme(family);

                    ui.Box(id: baseId + 10 + i)
                        .Absolute(0f, 0f)
                        .Size(PieSize)
                        .RingSlice(sliceColor, startDeg, sweepDeg, PieSize * 0.5f);

                    startDeg += sweepDeg;
                }
            }

            // Color-coded legend
            using (ui.Column(id: baseId + 200).Grow().MinWidth(140f).Gap(5f))
            {
                for (var i = 0; i < layout.Slices.Length; i++)
                {
                    var slice = layout.Slices[i];
                    var family = (ForgeStepFamily)(i % 13);
                    var (_, sliceColor, _) = p.GetSegmentColorsForTheme(family);

                    using (ui.Row(id: baseId + 210 + i).FillWidth().Gap(8f).ItemsCenter())
                    {
                        ui.Box().Size(10f).Radius(2f).Fill(sliceColor);
                        ui.Text(slice.Label).Grow().FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Ellipsis();
                        ui.Text(CultureInfo.InvariantCulture, $"{slice.Value:0.##} ({slice.Percentage:0.#}%)")
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextSecondary);
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 4. Validated Native Renderers for Remaining Official Mermaid Types
    // -------------------------------------------------------------------------

    private static bool HasMetricRows(ReadOnlySpan<char> code)
    {
        var rem = code;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;
            if (line.IsEmpty || line.StartsWith("%%") || IsHeaderLine(line) || StartsWithToken(line, "title")) continue;
            var sep = line.LastIndexOf(':');
            if (sep < 0) sep = line.LastIndexOf(',');
            if (sep > 0 && sep + 1 < line.Length && double.TryParse(line[(sep + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && num >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTimelineRows(ReadOnlySpan<char> code)
    {
        var rem = code;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;
            if (line.IsEmpty || line.StartsWith("%%") || IsHeaderLine(line) || StartsWithToken(line, "dateFormat") || StartsWithToken(line, "title")) continue;
            if (StartsWithToken(line, "section") || line.IndexOf(':') > 0) return true;
        }

        return false;
    }

    private static bool HasHierarchyRows(ReadOnlySpan<char> code)
    {
        var rem = code;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;
            if (!line.IsEmpty && !line.StartsWith("%%") && !IsHeaderLine(line)) return true;
        }

        return false;
    }

    private static bool HasPacketRows(ReadOnlySpan<char> code)
    {
        var rem = code;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;
            if (line.IsEmpty || line.StartsWith("%%") || IsHeaderLine(line)) continue;
            if (line.IndexOf(':') > 0) return true;
        }

        return false;
    }

    private static bool HasGitGraphRows(ReadOnlySpan<char> code)
    {
        var rem = code;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;
            if (line.IsEmpty || line.StartsWith("%%") || IsHeaderLine(line)) continue;
            if (StartsWithToken(line, "commit") || StartsWithToken(line, "branch") ||
                StartsWithToken(line, "checkout") || StartsWithToken(line, "switch") ||
                StartsWithToken(line, "merge") || StartsWithToken(line, "cherry-pick"))
            {
                return true;
            }
        }

        return false;
    }

    private static void RenderMetricBars<TMessage>(Ui<TMessage> ui, ForgePalette p, ReadOnlySpan<char> code, long baseId)
        where TMessage : struct
    {
        Span<double> vals = stackalloc double[16];
        Span<int> lineStarts = stackalloc int[16];
        Span<int> lineLengths = stackalloc int[16];
        var count = 0;
        var maxVal = 0d;

        var pos = 0;
        while (pos < code.Length && count < 16)
        {
            var nl = code[pos..].IndexOf('\n');
            var len = nl >= 0 ? nl : code.Length - pos;
            var line = code.Slice(pos, len).Trim();
            var curStart = pos;
            pos = nl >= 0 ? pos + nl + 1 : code.Length;

            if (line.IsEmpty || line.StartsWith("%%") || IsHeaderLine(line) || StartsWithToken(line, "title")) continue;

            var sep = line.LastIndexOf(':');
            if (sep < 0) sep = line.LastIndexOf(',');
            if (sep > 0 && sep + 1 < line.Length &&
                double.TryParse(line[(sep + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
                num >= 0)
            {
                vals[count] = num;
                lineStarts[count] = curStart;
                lineLengths[count] = len;
                if (num > maxVal) maxVal = num;
                count++;
            }
        }

        for (var i = 0; i < count; i++)
        {
            var rawLine = code.Slice(lineStarts[i], lineLengths[i]).Trim();
            var sep = rawLine.LastIndexOf(':');
            if (sep < 0) sep = rawLine.LastIndexOf(',');
            var label = rawLine[..sep].Trim().Trim('"');
            var ratio = maxVal > 0 ? (float)(vals[i] / maxVal) : 0f;
            var family = (ForgeStepFamily)(i % 13);
            var (barFill, barEdge, _) = p.GetSegmentColorsForTheme(family);

            using (ui.Row(id: baseId + 100 + i).FillWidth().Gap(8f).ItemsCenter())
            {
                ui.Text(label).Width(120f).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Ellipsis();
                using (ui.Row().Grow().Height(14f).Radius(3f).Fill(p.SurfaceSubtle).Border(1f, p.DividerSubtle).Clip())
                {
                    var pct = Math.Clamp(ratio, 0.03f, 1f);
                    ui.Box().Grow(pct).FillHeight().Fill(barFill).Border(1f, barEdge);
                    if (pct < 0.99f)
                    {
                        ui.Box().Grow(1f - pct).FillHeight();
                    }
                }

                ui.Text(CultureInfo.InvariantCulture, $"{vals[i]:0.##}")
                    .Width(48f)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextSecondary);
            }
        }
    }

    private static void RenderTimelineOrGantt<TMessage>(Ui<TMessage> ui, ForgePalette p, ReadOnlySpan<char> code, long baseId)
        where TMessage : struct
    {
        var rendered = 0;
        var rem = code;
        var lineIdx = 0;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;
            lineIdx++;

            if (line.IsEmpty || line.StartsWith("%%") || IsHeaderLine(line) || StartsWithToken(line, "dateFormat") || StartsWithToken(line, "title")) continue;

            if (StartsWithToken(line, "section"))
            {
                rendered++;
                ui.Text(line[7..].Trim(), id: baseId + lineIdx).FontSize(ForgeMetrics.FontSizeXs).UiBold().TextColor(p.BrandAction);
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                rendered++;
                var task = line[..colon].Trim();
                var meta = line[(colon + 1)..].Trim();
                var family = (ForgeStepFamily)(rendered % 13);
                var (fill, edge, ink) = p.GetSegmentColorsForTheme(family);

                using (ui.Row(id: baseId + lineIdx).FillWidth().Gap(8f).ItemsCenter())
                {
                    ui.Text(task).Width(130f).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Ellipsis();
                    using (ui.Row().Grow().Height(20f).PadX(8f).Radius(3f).Fill(fill).Border(1f, edge).ItemsCenter())
                    {
                        ui.Text(meta).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSize2xs).TextColor(ink).Ellipsis();
                    }
                }
            }
        }
    }

    private static void RenderHierarchyOrBoard<TMessage>(Ui<TMessage> ui, ForgePalette p, ReadOnlySpan<char> code, long baseId)
        where TMessage : struct
    {
        var rem = code;
        var lineIdx = 0;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var raw = nl >= 0 ? rem[..nl] : rem;
            rem = nl >= 0 ? rem[(nl + 1)..] : default;
            lineIdx++;

            var trimmed = raw.Trim();
            if (trimmed.IsEmpty || trimmed.StartsWith("%%") || IsHeaderLine(trimmed)) continue;

            var leadingSpaces = 0;
            while (leadingSpaces < raw.Length && (raw[leadingSpaces] == ' ' || raw[leadingSpaces] == '\t'))
            {
                leadingSpaces += raw[leadingSpaces] == '\t' ? 2 : 1;
            }

            var depth = Math.Clamp(leadingSpaces / 2, 0, 6);
            using (ui.Row(id: baseId + lineIdx).FillWidth().Height(22f).Gap(4f).ItemsCenter())
            {
                ui.RenderIndentGuides(p, depth, 14f);
                ui.Box().Size(6f).Radius(3f).Fill(depth == 0 ? p.BrandAction : p.BorderStrong);
                ui.Text(ExtractNodeLabel(trimmed)).FontSize(ForgeMetrics.FontSizeXs).UiBold(depth == 0).TextColor(p.TextPrimary).Ellipsis();
            }
        }
    }

    private static void RenderPacketGrid<TMessage>(Ui<TMessage> ui, ForgePalette p, ReadOnlySpan<char> code, long baseId)
        where TMessage : struct
    {
        var rem = code;
        var lineIdx = 0;
        using (ui.Row().FillWidth().Gap(4f).Wrap())
        {
            while (!rem.IsEmpty)
            {
                var nl = rem.IndexOf('\n');
                var line = (nl >= 0 ? rem[..nl] : rem).Trim();
                rem = nl >= 0 ? rem[(nl + 1)..] : default;
                lineIdx++;

                if (line.IsEmpty || line.StartsWith("%%") || IsHeaderLine(line)) continue;

                var colon = line.IndexOf(':');
                if (colon > 0)
                {
                    var bits = line[..colon].Trim();
                    var field = line[(colon + 1)..].Trim().Trim('"');
                    using (ui.Column(id: baseId + lineIdx).MinWidth(76f).Pad(new Edges(8f, 4f, 8f, 4f)).Radius(3f).Fill(p.CardBg).Border(1f, p.Border).Gap(1f))
                    {
                        ui.Text(bits).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
                        ui.Text(field).FontSize(ForgeMetrics.FontSizeXs).UiBold().TextColor(p.TextPrimary);
                    }
                }
            }
        }
    }

    private static void RenderGitGraph<TMessage>(Ui<TMessage> ui, ForgePalette p, ReadOnlySpan<char> code, long baseId)
        where TMessage : struct
    {
        var rem = code;
        var lineIdx = 0;
        while (!rem.IsEmpty)
        {
            var nl = rem.IndexOf('\n');
            var line = (nl >= 0 ? rem[..nl] : rem).Trim();
            rem = nl >= 0 ? rem[(nl + 1)..] : default;
            lineIdx++;

            if (line.IsEmpty || line.StartsWith("%%") || IsHeaderLine(line)) continue;

            var isBranch = StartsWithToken(line, "branch") || StartsWithToken(line, "checkout") || StartsWithToken(line, "merge");
            using (ui.Row(id: baseId + lineIdx).FillWidth().Gap(8f).ItemsCenter())
            {
                ui.Box().Size(8f).Radius(4f).Fill(isBranch ? p.StatusSuccess : p.BrandAction);
                ui.Text(line).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Ellipsis();
            }
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static bool RegisterNode(
        ReadOnlySpan<char> token,
        List<NodeDraft> nodes,
        Dictionary<string, int> nodeIndex,
        out int index)
    {
        index = -1;
        var t = token.Trim();
        if (t.IsEmpty)
        {
            return false;
        }

        if (t.SequenceEqual("[*]"))
        {
            var syntheticId = "__state_end_" + nodes.Count.ToString(CultureInfo.InvariantCulture);
            index = nodes.Count;
            nodes.Add(new NodeDraft(syntheticId, string.Empty, NodeShape.StartEnd));
            nodeIndex[syntheticId] = index;
            return true;
        }

        if (!TryParseNodeToken(t, out var idSpan, out var labelSpan, out var shape))
        {
            return false;
        }

        var lookup = nodeIndex.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(idSpan, out var existing))
        {
            if (nodes[existing].Label == nodes[existing].Id && !labelSpan.SequenceEqual(idSpan))
            {
                nodes[existing] = new NodeDraft(nodes[existing].Id, NormalizeNodeLabel(labelSpan), shape);
            }

            index = existing;
            return true;
        }

        var id = idSpan.ToString();
        var label = labelSpan.SequenceEqual(idSpan) ? id : NormalizeNodeLabel(labelSpan);
        index = nodes.Count;
        nodes.Add(new NodeDraft(id, label, shape));
        nodeIndex[id] = index;
        return true;
    }

    private static bool TryParseNodeToken(
        ReadOnlySpan<char> token,
        out ReadOnlySpan<char> id,
        out ReadOnlySpan<char> label,
        out NodeShape shape)
    {
        id = default;
        label = default;
        shape = NodeShape.Rect;
        var openIdx = -1;
        for (var i = 0; i < token.Length; i++)
        {
            if (token[i] is '[' or '(' or '{' or '>')
            {
                openIdx = i;
                break;
            }
        }

        if (openIdx <= 0)
        {
            if (HasWhitespace(token))
            {
                return false;
            }

            id = token.Trim('"');
            label = id;
            return id.Length > 0;
        }

        id = token[..openIdx].Trim();
        if (id.IsEmpty || HasWhitespace(id))
        {
            return false;
        }

        var rest = token[openIdx..].Trim();
        ReadOnlySpan<char> inner;
        if (rest.StartsWith("([") && rest.EndsWith("])") && rest.Length > 4)
        {
            shape = NodeShape.Stadium;
            inner = rest[2..^2];
        }
        else if (rest.StartsWith("(((") && rest.EndsWith(")))") && rest.Length > 6)
        {
            shape = NodeShape.Circle;
            inner = rest[3..^3];
        }
        else if (rest.StartsWith("((") && rest.EndsWith("))") && rest.Length > 4)
        {
            shape = NodeShape.Circle;
            inner = rest[2..^2];
        }
        else if (rest.StartsWith("[[") && rest.EndsWith("]]") && rest.Length > 4)
        {
            shape = NodeShape.Rect;
            inner = rest[2..^2];
        }
        else if (rest.StartsWith("[(") && rest.EndsWith(")]") && rest.Length > 4)
        {
            shape = NodeShape.Rounded;
            inner = rest[2..^2];
        }
        else if ((rest.StartsWith("[/") && rest.EndsWith("/]") && rest.Length > 4) ||
                 (rest.StartsWith("[\\") && rest.EndsWith("\\]") && rest.Length > 4) ||
                 (rest.StartsWith("[/") && rest.EndsWith("\\]") && rest.Length > 4) ||
                 (rest.StartsWith("[\\") && rest.EndsWith("/]") && rest.Length > 4))
        {
            shape = NodeShape.Rect;
            inner = rest[2..^2];
        }
        else if (rest.StartsWith("{{") && rest.EndsWith("}}") && rest.Length > 4)
        {
            shape = NodeShape.Diamond;
            inner = rest[2..^2];
        }
        else if (rest.StartsWith("[") && rest.EndsWith("]") && rest.Length > 2)
        {
            shape = NodeShape.Rect;
            inner = rest[1..^1];
        }
        else if (rest.StartsWith("(") && rest.EndsWith(")") && rest.Length > 2)
        {
            shape = NodeShape.Rounded;
            inner = rest[1..^1];
        }
        else if (rest.StartsWith("{") && rest.EndsWith("}") && rest.Length > 2)
        {
            shape = NodeShape.Diamond;
            inner = rest[1..^1];
        }
        else if (rest.StartsWith(">") && rest.EndsWith("]") && rest.Length > 2)
        {
            shape = NodeShape.Rect;
            inner = rest[1..^1];
        }
        else
        {
            return false;
        }

        label = StripQuotes(inner);
        if (label.IsEmpty)
        {
            label = id;
        }

        return true;
    }

    private static bool HasWhitespace(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> StripQuotes(ReadOnlySpan<char> value)
    {
        value = value.Trim();
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Trim();
        }

        return value;
    }

    private static int FindTopLevelChar(ReadOnlySpan<char> text, char target)
    {
        var depth = 0;
        var quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
                continue;
            }

            if (c is '[' or '(' or '{')
            {
                depth++;
                continue;
            }

            if (c is ']' or ')' or '}')
            {
                if (depth > 0)
                {
                    depth--;
                }

                continue;
            }

            if (c == target && depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryParseDirection(ReadOnlySpan<char> tok, out GraphDirection dir)
    {
        if (tok.Equals("TD", StringComparison.OrdinalIgnoreCase) || tok.Equals("TB", StringComparison.OrdinalIgnoreCase))
        {
            dir = GraphDirection.TopDown;
            return true;
        }

        if (tok.Equals("BT", StringComparison.OrdinalIgnoreCase))
        {
            dir = GraphDirection.BottomUp;
            return true;
        }

        if (tok.Equals("LR", StringComparison.OrdinalIgnoreCase))
        {
            dir = GraphDirection.LeftRight;
            return true;
        }

        if (tok.Equals("RL", StringComparison.OrdinalIgnoreCase))
        {
            dir = GraphDirection.RightLeft;
            return true;
        }

        dir = GraphDirection.TopDown;
        return false;
    }

    private static float EstimateTextWidth(ReadOnlySpan<char> text)
    {
        var w = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            w += text[i] > 0x7F ? 12.5f : 7.2f;
        }

        return w;
    }

    private static (float Width, int Lines) MeasureLabel(string label)
    {
        var maxWidth = 0f;
        var lines = 1;
        var lineStart = 0;
        for (var i = 0; i <= label.Length; i++)
        {
            if (i != label.Length && label[i] != '\n')
            {
                continue;
            }

            var width = EstimateTextWidth(label.AsSpan(lineStart, i - lineStart));
            if (width > maxWidth)
            {
                maxWidth = width;
            }

            if (i < label.Length)
            {
                lines++;
                lineStart = i + 1;
            }
        }

        return (maxWidth, lines);
    }

    private static string NormalizeNodeLabel(ReadOnlySpan<char> label)
    {
        if (label.IndexOf('<') < 0)
        {
            return label.ToString();
        }

        var value = label.ToString();
        if (value.Contains("<br/>", StringComparison.OrdinalIgnoreCase))
        {
            value = value.Replace("<br/>", "\n", StringComparison.OrdinalIgnoreCase);
        }

        if (value.Contains("<br />", StringComparison.OrdinalIgnoreCase))
        {
            value = value.Replace("<br />", "\n", StringComparison.OrdinalIgnoreCase);
        }

        if (value.Contains("<br>", StringComparison.OrdinalIgnoreCase))
        {
            value = value.Replace("<br>", "\n", StringComparison.OrdinalIgnoreCase);
        }

        return value;
    }

    private static bool StartsWithToken(ReadOnlySpan<char> line, string token)
    {
        if (!line.StartsWith(token, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return line.Length == token.Length || char.IsWhiteSpace(line[token.Length]) || line[token.Length] == ':';
    }

    private static bool IsHeaderLine(ReadOnlySpan<char> line) =>
        StartsWithToken(line, "flowchart") || StartsWithToken(line, "graph") ||
        StartsWithToken(line, "stateDiagram") || StartsWithToken(line, "stateDiagram-v2") ||
        StartsWithToken(line, "classDiagram") || StartsWithToken(line, "erDiagram") ||
        StartsWithToken(line, "pie") || StartsWithToken(line, "gantt") ||
        StartsWithToken(line, "timeline") || StartsWithToken(line, "mindmap") ||
        StartsWithToken(line, "gitGraph") || StartsWithToken(line, "journey") ||
        StartsWithToken(line, "kanban") || StartsWithToken(line, "packet") ||
        StartsWithToken(line, "packet-beta") || StartsWithToken(line, "xychart") ||
        StartsWithToken(line, "xychart-beta") || StartsWithToken(line, "quadrantChart") ||
        StartsWithToken(line, "architecture-beta") || StartsWithToken(line, "architecture") ||
        StartsWithToken(line, "block-beta") || StartsWithToken(line, "block") ||
        StartsWithToken(line, "treeview-beta") || StartsWithToken(line, "treeview") ||
        StartsWithToken(line, "sankey-beta") || StartsWithToken(line, "sankey") ||
        StartsWithToken(line, "radar-beta") || StartsWithToken(line, "radar") ||
        StartsWithToken(line, "treemap-beta") || StartsWithToken(line, "treemap") ||
        StartsWithToken(line, "venn-beta") || StartsWithToken(line, "venn") ||
        StartsWithToken(line, "requirementDiagram") ||
        StartsWithToken(line, "C4Context") || StartsWithToken(line, "C4Container") ||
        StartsWithToken(line, "C4Component") || StartsWithToken(line, "C4Dynamic") ||
        StartsWithToken(line, "C4Deployment");

    private static bool TryFindEdge(
        ReadOnlySpan<char> text,
        out int index,
        out int length,
        out EdgeStyle style,
        out ReadOnlySpan<char> label)
    {
        var depth = 0;
        var quote = '\0';
        var position = 0;
        while (position < text.Length)
        {
            var offset = text[position..].IndexOfAny(EdgeScanChars);
            if (offset < 0)
            {
                break;
            }

            var i = position + offset;
            var c = text[i];
            position = i + 1;
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
                continue;
            }

            if (c is '[' or '(' or '{')
            {
                depth++;
                continue;
            }

            if (c is ']' or ')' or '}')
            {
                if (depth > 0)
                {
                    depth--;
                }

                continue;
            }

            if (i == 0 || depth != 0 || c is not ('-' or '=' or '<'))
            {
                continue;
            }

            if (TryMatchEdge(text[i..], out length, out style, out var inlineLabel))
            {
                index = i;
                label = inlineLabel;
                return true;
            }
        }

        index = -1;
        length = 0;
        style = EdgeStyle.SolidArrow;
        label = default;
        return false;
    }

    private static bool TryMatchEdge(
        ReadOnlySpan<char> text,
        out int length,
        out EdgeStyle style,
        out ReadOnlySpan<char> label)
    {
        length = 0;
        style = EdgeStyle.SolidArrow;
        label = default;
        if (text.Length == 0)
        {
            return false;
        }

        switch (text[0])
        {
            case '<':
                if (text.Length >= 4 && text[0] == '<' && text[1] == '-' && text[2] == '-' && text[3] == '>')
                {
                    length = 4;
                    return true;
                }

                if (text.Length >= 4 && text[0] == '<' && text[1] == '=' && text[2] == '=' && text[3] == '>')
                {
                    length = 4;
                    style = EdgeStyle.ThickArrow;
                    return true;
                }

                if (text.Length >= 5 && text[1] == '-' && text[2] == '.' && text[3] == '-' && text[4] == '>')
                {
                    length = 5;
                    style = EdgeStyle.DashedArrow;
                    return true;
                }

                return false;

            case '=':
                if (text.Length < 2 || text[1] != '=')
                {
                    return false;
                }

                if (text.Length >= 3 && text[2] == '>')
                {
                    length = 3;
                    style = EdgeStyle.ThickArrow;
                    return true;
                }

                if (text.Length >= 3 && text[2] == '=')
                {
                    length = 3;
                    style = EdgeStyle.ThickLine;
                    return true;
                }

                return TryMatchThickLabel(text, out length, out style, out label);

            case '-':
                if (text.Length < 2)
                {
                    return false;
                }

                if (text[1] == '.')
                {
                    if (text.Length >= 4 && text[2] == '-' && text[3] == '>')
                    {
                        length = 4;
                        style = EdgeStyle.DashedArrow;
                        return true;
                    }

                    if (text.Length >= 3 && text[2] == '-')
                    {
                        length = 3;
                        style = EdgeStyle.DashedLine;
                        return true;
                    }

                    return TryMatchDottedLabel(text, out length, out style, out label);
                }

                if (text[1] != '-')
                {
                    return false;
                }

                if (text.Length >= 3 && text[2] is '>' or 'x' or 'o')
                {
                    length = 3;
                    style = EdgeStyle.SolidArrow;
                    return true;
                }

                if (text.Length >= 3 && text[2] == '-')
                {
                    var run = 2;
                    while (run < text.Length && text[run] == '-')
                    {
                        run++;
                    }

                    if (run < text.Length && text[run] == '>')
                    {
                        length = run + 1;
                        style = EdgeStyle.SolidArrow;
                        return true;
                    }

                    if (run >= 3)
                    {
                        length = run;
                        style = EdgeStyle.Undirected;
                        return true;
                    }
                }

                return TryMatchDashLabel(text, out length, out style, out label);

            default:
                return false;
        }
    }

    private static bool TryMatchThickLabel(
        ReadOnlySpan<char> text,
        out int length,
        out EdgeStyle style,
        out ReadOnlySpan<char> label)
    {
        length = 0;
        style = EdgeStyle.ThickArrow;
        label = default;
        var rest = text[2..];
        var close = rest.IndexOf("==>", StringComparison.Ordinal);
        if (close < 0)
        {
            close = rest.IndexOf("===", StringComparison.Ordinal);
            style = EdgeStyle.ThickLine;
        }

        if (close <= 0)
        {
            return false;
        }

        var candidate = StripQuotes(rest[..close]);
        if (candidate.IsEmpty)
        {
            return false;
        }

        length = 2 + close + 3;
        label = candidate;
        return true;
    }

    private static bool TryMatchDottedLabel(
        ReadOnlySpan<char> text,
        out int length,
        out EdgeStyle style,
        out ReadOnlySpan<char> label)
    {
        length = 0;
        style = EdgeStyle.DashedArrow;
        label = default;
        var rest = text[2..];
        var close = rest.IndexOf(".->", StringComparison.Ordinal);
        if (close > 0)
        {
            var candidate = StripQuotes(rest[..close]);
            if (!candidate.IsEmpty)
            {
                length = 2 + close + 3;
                label = candidate;
                return true;
            }
        }

        close = rest.IndexOf(".-", StringComparison.Ordinal);
        if (close > 0)
        {
            var candidate = StripQuotes(rest[..close]);
            if (!candidate.IsEmpty && (close + 2 >= rest.Length || rest[close + 2] != '>'))
            {
                length = 2 + close + 2;
                style = EdgeStyle.DashedLine;
                label = candidate;
                return true;
            }
        }

        return false;
    }

    private static bool TryMatchDashLabel(
        ReadOnlySpan<char> text,
        out int length,
        out EdgeStyle style,
        out ReadOnlySpan<char> label)
    {
        length = 0;
        style = EdgeStyle.SolidArrow;
        label = default;
        var rest = text[2..];
        if (!TryFindClosingDashArrow(rest, out var close, out var closeLength, out var closeStyle) || close <= 0)
        {
            return false;
        }

        var candidate = StripQuotes(rest[..close]);
        if (candidate.IsEmpty)
        {
            return false;
        }

        length = 2 + close + closeLength;
        style = closeStyle;
        label = candidate;
        return true;
    }

    private static bool TryFindClosingDashArrow(
        ReadOnlySpan<char> rest,
        out int index,
        out int length,
        out EdgeStyle style)
    {
        for (var i = 0; i < rest.Length; i++)
        {
            if (rest[i] != '-')
            {
                continue;
            }

            var run = i;
            while (run < rest.Length && rest[run] == '-')
            {
                run++;
            }

            var count = run - i;
            if (count >= 2 && run < rest.Length && rest[run] == '>')
            {
                index = i;
                length = count + 1;
                style = EdgeStyle.SolidArrow;
                return true;
            }

            if (count >= 3)
            {
                index = i;
                length = count;
                style = EdgeStyle.Undirected;
                return true;
            }

            i = run - 1;
        }

        index = 0;
        length = 0;
        style = EdgeStyle.SolidArrow;
        return false;
    }

    private static (int Index, int Length, bool IsDashed) FindSequenceArrow(ReadOnlySpan<char> line)
    {
        var idx = line.IndexOf("-->>", StringComparison.Ordinal);
        if (idx > 0) return (idx, 4, true);
        idx = line.IndexOf("->>", StringComparison.Ordinal);
        if (idx > 0) return (idx, 3, false);
        idx = line.IndexOf("--x", StringComparison.Ordinal);
        if (idx > 0) return (idx, 3, true);
        idx = line.IndexOf("-x", StringComparison.Ordinal);
        if (idx > 0) return (idx, 2, false);
        idx = line.IndexOf("-->", StringComparison.Ordinal);
        if (idx > 0) return (idx, 3, true);
        idx = line.IndexOf("->", StringComparison.Ordinal);
        if (idx > 0) return (idx, 2, false);
        return (-1, 0, false);
    }

    private static ReadOnlySpan<char> ExtractNodeLabel(ReadOnlySpan<char> token)
    {
        var openBracket = token.IndexOf('[');
        if (openBracket >= 0)
        {
            var closeBracket = token.LastIndexOf(']');
            if (closeBracket > openBracket + 1)
            {
                return token.Slice(openBracket + 1, closeBracket - openBracket - 1).Trim('"');
            }
        }

        var openParen = token.IndexOf('(');
        if (openParen >= 0)
        {
            var closeParen = token.LastIndexOf(')');
            if (closeParen > openParen + 1)
            {
                return token.Slice(openParen + 1, closeParen - openParen - 1).Trim('"');
            }
        }

        var openBrace = token.IndexOf('{');
        if (openBrace >= 0)
        {
            var closeBrace = token.LastIndexOf('}');
            if (closeBrace > openBrace + 1)
            {
                return token.Slice(openBrace + 1, closeBrace - openBrace - 1).Trim('"');
            }
        }

        return token.Trim('"');
    }
}
