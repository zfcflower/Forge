using System.Text;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// What the chat can draw, told to the model: appended to the root agent's role text so sub-agents never carry it.
/// Mirrors Forge.App's ChatRenderingPrompt, reading the same comma-separated token list.
/// </summary>
internal static class ForgeChatRenderingPrompt
{
    private const string Intro =
        """
        <chat-rendering>
        Replies render as rich Markdown; prefer these over ASCII art or walls of text when clearer:
        """;

    private const string DiagramHead =
        "- Diagrams: fenced `mermaid` blocks render as vector diagrams (flows, sequences, states, schemas); use one when a diagram explains something to the user more clearly than prose. "
        + "One valid diagram per block, close the fence, keep labels short, quote labels with brackets/parens/punctuation (`A[\"parse (v2)\"]`), "
        + "and avoid HTML, click/href callbacks, or init directives. Enabled types: ";

    private const string Rest =
        """
        - Math: `$…$` renders an inline formula (on one line, no space just inside the dollars, its closing `$` not touching a letter or digit) and `$$…$$` or a fenced `math` block a display one — fractions, roots, scripts, big operators, Greek letters, accents, `\text`, `\left…\right`, matrices and `cases`; anything outside that subset shows its TeX source.
        - Images: `![alt](path)` renders local and remote images inline as thumbnails (PNG/JPEG/GIF/WebP/BMP/SVG, plus fenced `svg` blocks); use plain `[label](https://...)` links for remote images unless embedding them is intended.
        - Files: wrap workspace or absolute paths in backticks (`src/App.cs`) or Markdown links so the user can click to open them; a path opens only while the file exists.
        - Code: fenced blocks with a language tag; show only relevant lines.
        </chat-rendering>
        """;

    private static readonly string[] Tokens =
    [
        "flowchart", "sequence", "state", "class", "er", "pie", "quadrant", "timeline", "gitgraph",
        "mindmap", "gantt", "journey", "c4", "requirement", "kanban", "radar", "treemap", "venn",
        "sankey", "xychart", "packet", "architecture", "block", "treeview",
    ];

    public static string Build(string? setting)
    {
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(setting))
        {
            foreach (var raw in setting.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                enabled.Add(raw);
            }
        }

        var builder = new StringBuilder(1400).Append(Intro).Append('\n');
        var any = false;
        foreach (var token in Tokens)
        {
            if (!enabled.Contains(token))
            {
                continue;
            }

            if (!any)
            {
                builder.Append(DiagramHead);
            }
            else
            {
                builder.Append(", ");
            }

            builder.Append(Keyword(token));
            any = true;
        }

        return (any ? builder.Append(".\n") : builder).Append(Rest).ToString();
    }

    private static string Keyword(string token) => token switch
    {
        "sequence" => "sequenceDiagram",
        "state" => "stateDiagram-v2",
        "class" => "classDiagram",
        "er" => "erDiagram",
        "quadrant" => "quadrantChart",
        "gitgraph" => "gitGraph",
        "c4" => "C4Context",
        "radar" => "radar-beta",
        "treemap" => "treemap-beta",
        "venn" => "venn-beta",
        "treeview" => "treeView-beta",
        _ => token,
    };
}
