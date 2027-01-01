using System.Text;

namespace Forge.App.Backend;

/// <summary>
/// What the chat can draw, told to the model: appended to the root agent's role text so sub-agents never carry it.
/// The list is fixed rather than a setting, because the transcript draws every Mermaid type it knows — a setting could
/// only make the prompt and the renderer disagree.
/// </summary>
internal static class ForgeChatRenderingPrompt
{
    private const string Intro =
        """
        <chat-rendering>
        Replies render as rich Markdown; prefer these over ASCII art or walls of text when clearer:
        """;

    private const string Diagrams =
        "- Diagrams: a fenced `mermaid` block is drawn as a vector diagram, so reach for one when a picture explains "
        + "something to the user better than prose. One diagram per block, close the fence, keep labels short, quote any "
        + "label carrying brackets, parentheses or punctuation (`A[\"parse (v2)\"]`), and use no HTML, no click/href "
        + "callbacks and no init directives. Types the chat draws: flowchart, sequenceDiagram, stateDiagram-v2, "
        + "classDiagram, erDiagram, pie, quadrantChart, timeline, gitGraph, mindmap, gantt, journey, C4Context, "
        + "requirementDiagram, kanban, radar-beta, treemap-beta, venn-beta, sankey-beta, xychart-beta, packet-beta, "
        + "architecture-beta, block-beta, treeview-beta.";

    private const string Rest =
        """
        - Math: `$…$` renders an inline formula (on one line, no space just inside the dollars, its closing `$` not touching a letter or digit) and `$$…$$` or a fenced `math` block a display one — fractions, roots, scripts, big operators, Greek letters, accents, `\text`, `\left…\right`, matrices and `cases`; anything outside that subset shows its TeX source.
        - Images: `![alt](path)` renders local and remote images inline as thumbnails (PNG/JPEG/GIF/WebP/BMP/SVG, plus fenced `svg` blocks); use plain `[label](https://...)` links for remote images unless embedding them is intended.
        - Files: wrap workspace or absolute paths in backticks (`src/App.cs`) or Markdown links so the user can click to open them; a path opens only while the file exists.
        - Code: fenced blocks with a language tag; show only relevant lines.
        </chat-rendering>
        """;

    public static string Build() =>
        new StringBuilder(1400).Append(Intro).Append('\n').Append(Diagrams).Append('\n').Append(Rest).ToString();
}
