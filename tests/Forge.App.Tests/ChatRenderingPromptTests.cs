using Forge.App.Agents;
using Forge.App.Services;
using Mermaider;
using Mermaider.Models;
using Xunit;
using MermaidKinds = Mermaider.Models.DiagramTypes;

namespace Forge.App.Tests;

/// <summary>
/// What the chat tells the model it can draw. The regression these tests pin: the “Enabled types” list named
/// <c>quadrant</c> and <c>c4</c> — the setting's own tokens — for two diagram types whose Mermaid header is
/// <c>quadrantChart</c> and <c>C4Context</c>, so a model that followed the prompt wrote a header Mermaider refuses and the
/// diagram stayed a code block every time, with only a render failure and a “fix” hand-off to show for it. The prompt is
/// therefore checked against the renderer itself, not only against a literal: the word the model is handed must make
/// Mermaider answer “this type is not in the allowed set”, which is what proves it parsed as that exact type.
/// <para>The whitelist is one process-wide slot (<see cref="MermaidSettings.DiagramTypes"/>) that a Mermaid block reads
/// while rendering, so this class owns it alone.</para>
/// </summary>
[Collection(ChatRenderingPromptCollection.Name)]
public sealed class ChatRenderingPromptTests
{
    /// <summary>The header the prompt tells the model to write for each whitelist token, spelled out — a duplicate of
    /// ChatRenderingPrompt's own table on purpose: if one drifts, the model is handed a header that draws nothing.</summary>
    private static readonly (string Token, string Header)[] HeaderTable =
    [
        ("flowchart", "flowchart"),
        ("sequence", "sequenceDiagram"),
        ("state", "stateDiagram-v2"),
        ("class", "classDiagram"),
        ("er", "erDiagram"),
        ("pie", "pie"),
        ("quadrant", "quadrantChart"),
        ("timeline", "timeline"),
        ("gitgraph", "gitGraph"),
        ("mindmap", "mindmap"),
        ("gantt", "gantt"),
        ("journey", "journey"),
        ("c4", "C4Context"),
        ("requirement", "requirement"),
        ("kanban", "kanban"),
        ("radar", "radar-beta"),
        ("treemap", "treemap-beta"),
        ("venn", "venn-beta"),
        ("sankey", "sankey"),
        ("xychart", "xychart"),
        ("packet", "packet"),
        ("architecture", "architecture"),
        ("block", "block"),
        ("treeview", "treeView-beta"),
    ];

    public static TheoryData<string, string> Headers
    {
        get
        {
            var rows = new TheoryData<string, string>();
            foreach (var (token, header) in HeaderTable)
            {
                rows.Add(token, header);
            }

            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(Headers))]
    public void The_header_the_prompt_gives_the_model_is_the_one_the_renderer_reads_for_that_type(string token, string header)
    {
        MermaidSettings.DiagramTypes = () => token;
        try
        {
            Assert.Equal(header, EnabledTypesOf(ChatRenderingPrompt.Build()));

            var kind = MermaidDiagramTypes.Parse(token);
            Assert.NotEqual(0, (int)kind);
            // With this type excluded, the header must be refused for being that type. A header Mermaider does not know, or
            // reads as another type, answers something else (a parse error, or a picture) and never this refusal.
            var refusal = Assert.Throws<MermaidParseException>(() => MermaidRenderer.RenderSvg(
                header + "\n  A\n",
                new RenderOptions { AllowedDiagrams = MermaidKinds.All & ~kind }));
            Assert.Contains("is not in the allowed set", refusal.Message);
        }
        finally
        {
            MermaidSettings.Reset();
        }
    }

    /// <summary>The table above has to grow with the whitelist: a type added to <see cref="MermaidDiagramTypes.All"/> with no
    /// row here would have its raw token handed to the model by <c>Keyword</c>'s default arm, and the theory would stay green
    /// because it never asks about the new type.</summary>
    [Fact]
    public void The_header_table_covers_every_type_the_setting_offers()
    {
        var covered = HeaderTable.Select(static row => row.Token).OrderBy(static token => token, StringComparer.Ordinal);
        var offered = MermaidDiagramTypes.All.Select(static diagram => diagram.Token).OrderBy(static token => token, StringComparer.Ordinal);

        Assert.Equal(offered, covered);
    }

    /// <summary>The whole Diagrams line the shipped preferences produce: the wording a model reads before writing its first
    /// diagram, the "when to draw" clause included — a model told only the syntax draws nothing. "architectures" was dropped
    /// from the shapes list because the architecture and c4 types are off by default, so a model that took the hint drew a
    /// diagram the renderer turns into a plain code block.</summary>
    [Fact]
    public void The_default_whitelist_shows_the_five_shipped_types()
    {
        MermaidSettings.Reset();
        var prompt = ChatRenderingPrompt.Build();

        Assert.Equal(
            "- Diagrams: fenced `mermaid` blocks render as vector diagrams (flows, sequences, states, schemas); use one when a diagram explains something to the user more clearly than prose. One valid diagram per block, close the fence, keep labels short, quote labels with brackets/parens/punctuation (`A[\"parse (v2)\"]`), and avoid HTML, click/href callbacks, or init directives. Enabled types: flowchart, sequenceDiagram, stateDiagram-v2, classDiagram, erDiagram.",
            Line(prompt, "- Diagrams:"));
    }

    /// <summary>The chat draws formulas and a model that is not told writes <c>E = mc^2</c> as plain text. The line also
    /// carries the two rules whose violation fails silently — a space just inside the inline dollars, and a closing dollar
    /// that touches a letter or digit, both leave the TeX on screen as source.</summary>
    [Fact]
    public void The_prompt_tells_the_model_formulas_render()
    {
        MermaidSettings.Reset();

        Assert.Equal(
            """- Math: `$…$` renders an inline formula (on one line, no space just inside the dollars, its closing `$` not touching a letter or digit) and `$$…$$` or a fenced `math` block a display one — fractions, roots, scripts, big operators, Greek letters, accents, `\text`, `\left…\right`, matrices and `cases`; anything outside that subset shows its TeX source.""",
            Line(ChatRenderingPrompt.Build(), "- Math:"));
    }

    /// <summary>Nothing to draw means nothing promised: a disabled whitelist must not tell the model it can draw diagrams.</summary>
    [Fact]
    public void An_empty_whitelist_promises_no_diagrams()
    {
        MermaidSettings.DiagramTypes = static () => "  ";
        try
        {
            var prompt = ChatRenderingPrompt.Build();

            Assert.DoesNotContain("Enabled types", prompt);
            Assert.DoesNotContain("- Diagrams:", prompt);
            Assert.Contains("- Images:", prompt);
        }
        finally
        {
            MermaidSettings.Reset();
        }
    }

    /// <summary>The tokens the prompt lists after “Enabled types: ” — the whole list up to its closing period. No Mermaid
    /// header contains one, so the first period ends it.</summary>
    private static string EnabledTypesOf(string prompt)
    {
        const string Marker = "Enabled types: ";
        var line = Line(prompt, "- Diagrams:");
        var start = line.IndexOf(Marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "the diagram line names no enabled types: " + line);
        var list = line[(start + Marker.Length)..];
        var end = list.IndexOf('.');
        Assert.True(end > 0, "the enabled-type list has no closing period: " + line);
        return list[..end];
    }

    private static string Line(string prompt, string prefix)
    {
        var line = Array.Find(prompt.Split('\n'), candidate => candidate.StartsWith(prefix, StringComparison.Ordinal));
        Assert.True(line is not null, "the prompt has no line starting with '" + prefix + "': " + prompt);
        return line!.TrimEnd('\r');
    }
}

/// <summary>The Mermaid whitelist is one process-wide slot; only one test class may own it at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The xunit collection-definition convention names these classes after the collection they define; the suffix is the framework's vocabulary, not a type hierarchy.")]
public sealed class ChatRenderingPromptCollection
{
    public const string Name = "chat-rendering-prompt";
}
