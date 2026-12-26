using System.Text;
using Forge.App.Services;

namespace Forge.App.Agents;

/// <summary>
/// What the chat can draw, told to the model: a model that does not know a fenced <c>mermaid</c> block becomes a diagram, or that
/// a local picture path becomes an image, writes ASCII art and bare paths instead. It is appended to the root agent's role text
/// by <c>SessionRuntime.WithOrchestration</c>, so sub-agents do not carry user-facing rendering instructions; it is a pure
/// function of the diagram whitelist, so the same setting always yields the same bytes and the cached prompt prefix stays stable.
/// </summary>
internal static class ChatRenderingPrompt
{
    private const string Intro =
        """
        <chat-rendering>
        Replies render as rich Markdown; prefer these over ASCII art or walls of text when clearer:
        """;

    private const string DiagramHead =
        "- Diagrams: fenced `mermaid` blocks render as vector diagrams (flows, sequences, states, schemas); use one when a diagram explains something to the user more clearly than prose. " +
        "One valid diagram per block, close the fence, keep labels short, quote labels with brackets/parens/punctuation (`A[\"parse (v2)\"]`), " +
        "and avoid HTML, click/href callbacks, or init directives. Enabled types: ";

    private const string Rest =
        """
        - Math: `$…$` renders an inline formula (on one line, no space just inside the dollars, its closing `$` not touching a letter or digit) and `$$…$$` or a fenced `math` block a display one — fractions, roots, scripts, big operators, Greek letters, accents, `\text`, `\left…\right`, matrices and `cases`; anything outside that subset shows its TeX source.
        - Images: `![alt](path)` renders local and remote images inline as thumbnails (PNG/JPEG/GIF/WebP/BMP/SVG, plus fenced `svg` blocks); use plain `[label](https://...)` links for remote images unless embedding them is intended.
        - Files: wrap workspace or absolute paths in backticks (`src/App.cs`) or Markdown links so the user can click to open them; a path opens only while the file exists.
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
        return (any ? builder.Append(".\n") : builder).Append(Rest).ToString();
    }

    /// <summary>
    /// The header a model writes for an allowlist token: the Mermaid keyword that declares the diagram, which for many types
    /// is not the setting's own token (<c>sequence</c> is <c>sequenceDiagram</c>, <c>quadrant</c> is <c>quadrantChart</c>).
    /// Four types are declared with a <c>-beta</c> suffix, and Mermaider's detector knows radar and venn by no other name.
    /// <c>c4</c> is one type behind the five <c>C4…</c> headers; the prompt can name only one, so it names the entry one.
    /// </summary>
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
