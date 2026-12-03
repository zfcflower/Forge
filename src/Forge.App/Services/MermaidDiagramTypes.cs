using MermaidKinds = Mermaider.Models.DiagramTypes;

namespace Forge.App.Services;

/// <summary>
/// The Mermaid diagram types the chat and the diff preview may render (wave W11): the picker's rows and the two conversions
/// between the stored comma-separated list and Mermaider's <see cref="MermaidKinds"/> flags.
/// <para>A type's token is its flag's own member name in lower case, which is the vocabulary the setting has always written -
/// one table means a token can never mean one type in the setting and another in the renderer, and a type Mermaider adds needs
/// a row here rather than a second keyword list. A type the setting does not select is rendered as an ordinary code block:
/// the allowlist is a display decision, not a failure, and Mermaider answers "not in the allowed set" for it.</para>
/// </summary>
internal static class MermaidDiagramTypes
{
    /// <summary>One diagram type: the flag it selects and the token the setting uses for it.</summary>
    internal readonly record struct Diagram(MermaidKinds Kind, string Token);

    /// <summary>
    /// Every type, in the order the picker lists them and <see cref="Format"/> writes them: Mermaid's own grouping, the stable
    /// types first, then the <c>-beta</c> ones. The composite flags (<c>Stable</c>, <c>Beta</c>, <c>All</c>) are not types and
    /// are not listed.
    /// </summary>
    internal static IReadOnlyList<Diagram> All { get; } =
    [
        new(MermaidKinds.Flowchart, "flowchart"),
        new(MermaidKinds.Sequence, "sequence"),
        new(MermaidKinds.State, "state"),
        new(MermaidKinds.Class, "class"),
        new(MermaidKinds.Er, "er"),
        new(MermaidKinds.Pie, "pie"),
        new(MermaidKinds.Quadrant, "quadrant"),
        new(MermaidKinds.Timeline, "timeline"),
        new(MermaidKinds.GitGraph, "gitgraph"),
        new(MermaidKinds.Mindmap, "mindmap"),
        new(MermaidKinds.Gantt, "gantt"),
        new(MermaidKinds.Journey, "journey"),
        new(MermaidKinds.C4, "c4"),
        new(MermaidKinds.Requirement, "requirement"),
        new(MermaidKinds.Kanban, "kanban"),
        new(MermaidKinds.Radar, "radar"),
        new(MermaidKinds.Treemap, "treemap"),
        new(MermaidKinds.Venn, "venn"),
        new(MermaidKinds.Sankey, "sankey"),
        new(MermaidKinds.XyChart, "xychart"),
        new(MermaidKinds.Packet, "packet"),
        new(MermaidKinds.Architecture, "architecture"),
        new(MermaidKinds.Block, "block"),
        new(MermaidKinds.TreeView, "treeview"),
    ];

    /// <summary>
    /// The flags of <paramref name="setting"/> (the <c>chat</c> Mermaid allowlist). Tokens are case-insensitive and separated by
    /// commas; unknown tokens are ignored, so a typo narrows the allowlist instead of throwing from a data template. An empty or
    /// whitespace-only setting selects nothing, which is the honest reading of it.
    /// </summary>
    internal static MermaidKinds Parse(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
        {
            return 0;
        }

        var kinds = (MermaidKinds)0;
        foreach (var raw in setting.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var diagram in All)
            {
                if (string.Equals(diagram.Token, raw, StringComparison.OrdinalIgnoreCase))
                {
                    kinds |= diagram.Kind;
                    break;
                }
            }
        }

        return kinds;
    }

    /// <summary>The stored form of <paramref name="kinds"/>: the selected tokens in <see cref="All"/> order, comma-separated.</summary>
    internal static string Format(MermaidKinds kinds)
    {
        var tokens = new List<string>();
        foreach (var diagram in All)
        {
            if ((kinds & diagram.Kind) != 0)
            {
                tokens.Add(diagram.Token);
            }
        }

        return string.Join(',', tokens);
    }
}
