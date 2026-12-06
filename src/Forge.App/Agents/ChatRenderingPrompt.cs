using System.Text;
using Forge.App.Services;

namespace Forge.App.Agents;

/// <summary>
/// What the chat can draw, told to the model: a model that does not know a fenced <c>mermaid</c> block becomes a diagram, or that
/// a local picture path becomes an image, writes ASCII art and bare paths instead. Like the orchestration block it is appended to
/// the <b>root</b> agent's role only (sub-agents report to their parent, not to the chat), and it is a pure function of the diagram
/// whitelist, so the same setting always yields the same bytes and the cached prompt prefix stays stable.
/// </summary>
internal static class ChatRenderingPrompt
{
    private const string Intro =
        """
        <chat-rendering>
        Replies render as rich Markdown; prefer these over ASCII art or walls of text when clearer:
        """;

    private const string DiagramHead =
        "- Diagrams: fenced `mermaid` blocks render as vector diagrams (flows, architectures, sequences, states, schemas). " +
        "One valid diagram per block, close the fence, keep labels short, quote labels with brackets/parens/punctuation (`A[\"parse (v2)\"]`), " +
        "and avoid HTML, click/href callbacks, or init directives. Enabled types: ";

    private const string DiagramTail =
        """
        .
        Example:
        ```mermaid
        flowchart TD
          A[User message] --> B{Needs a tool?}
          B -- yes --> C[Run tool] --> D[Reply]
          B -- no --> D
        ```
        """;

    private const string Rest =
        """
        - Images: `![alt](path)` renders local and remote images inline as thumbnails (PNG/JPEG/GIF/WebP/BMP/SVG, plus fenced `svg` blocks); use plain `[label](https://...)` links for remote images unless embedding them is intended.
        - Files: wrap workspace or absolute paths in backticks (`src/App.cs`) or Markdown links so the user can click to open them.
        - Code: fenced blocks with a language tag; show only relevant lines.
        </chat-rendering>
        """;

    /// <summary>The block to append to the session host's system prompt.</summary>
    public static string Build()
    {
        var enabled = MermaidSettings.EnabledTypes();
        var builder = new StringBuilder(1400).Append(Intro).Append('\n');
        var any = false;
        foreach (var diagram in MermaidDiagramTypes.All)
        {
            if ((diagram.Kind & enabled) == 0)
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

            builder.Append(Keyword(diagram.Token));
            any = true;
        }

        // An empty whitelist leaves nothing to draw: say nothing about diagrams rather than promise ones that show as plain code.
        return (any ? builder.Append(DiagramTail).Append('\n') : builder).Append(Rest).ToString();
    }

    /// <summary>The header a model writes for an allowlist token; most differ from their token, and three only exist with the
    /// <c>-beta</c> suffix (Mermaider's detector accepts no bare form for them).</summary>
    private static string Keyword(string token) => token switch
    {
        "sequence" => "sequenceDiagram",
        "state" => "stateDiagram-v2",
        "class" => "classDiagram",
        "er" => "erDiagram",
        "gitgraph" => "gitGraph",
        "radar" => "radar-beta",
        "treemap" => "treemap-beta",
        "venn" => "venn-beta",
        "treeview" => "treeView-beta",
        _ => token,
    };
}
