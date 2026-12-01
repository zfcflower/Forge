using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Services;
using Xunit;

namespace Forge.App.Tests;

public sealed class ResourceUsageTests
{
    private sealed class FakeTool(string name, string description = "", string schema = "{}") : ITool
    {
        public ToolDefinition Definition { get; } = new(name, description, schema);

        public ToolSideEffect SideEffect => default;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void Tools_are_sized_by_their_definition_text_and_grouped_by_where_they_belong()
    {
        var descriptors = new[]
        {
            new ToolDescriptor("read", ToolOrigin.BuiltIn, ToolGroups.Files),
            new ToolDescriptor("edit", ToolOrigin.BuiltIn, ToolGroups.Files),
            new ToolDescriptor("grep", ToolOrigin.BuiltIn, ToolGroups.Retrieval),
            new ToolDescriptor("gh__pr", ToolOrigin.Mcp, "github", "github", CanDisable: false),
            new ToolDescriptor("gh__ci", ToolOrigin.Mcp, "github", "github", CanDisable: false),
            new ToolDescriptor("plug", ToolOrigin.Extension, "some-plugin", CanDisable: false),
        };
        ITool[] registered =
        [
            new FakeTool("read", new string('a', 36), "{}"),
            new FakeTool("edit", new string('a', 36), "{}"),
            new FakeTool("grep", "", ""),
            new FakeTool("gh__pr", new string('b', 90), "{}"),
            new FakeTool("gh__ci", new string('b', 10), "{}"),
            new FakeTool("plug", "", "{}"),
            new FakeTool("unknown", new string('c', 400), "{}"),
        ];

        var (groups, servers) = ResourceUsageBuilder.Tools(descriptors, registered);

        // "read" + 36 + "{}" = 4 + 36 + 2 = 42 characters each, and a tool nobody described is not counted at all.
        var files = Assert.Single(groups, row => row.Group == ToolGroups.Files);
        Assert.Equal(["edit", "read"], files.Entries.Select(entry => entry.Name));
        Assert.Equal(2, files.Count);
        Assert.Equal(42 + 42, files.Size.Chars);
        Assert.Equal(11 + 11, files.Size.Tokens);
        Assert.Equal(42, files.Entries[1].Size.Chars);
        Assert.DoesNotContain(groups, row => row.Group == "unknown");

        // A plugin tool lands in the extensions group whatever name its group carries; MCP tools never reach the group table.
        Assert.Contains(groups, row => row.Group == ToolGroups.Extensions && row.Count == 1);
        Assert.DoesNotContain(groups, row => row.Group == "github");

        var github = Assert.Single(servers);
        Assert.Equal("github", github.Server);
        Assert.Equal(2, github.Tools);
        Assert.Equal(6 + 90 + 2 + 6 + 10 + 2, github.Size.Chars);
    }

    [Fact]
    public void A_tool_reached_only_through_run_code_is_listed_but_costs_no_context()
    {
        var descriptors = new[]
        {
            new ToolDescriptor("read", ToolOrigin.BuiltIn, ToolGroups.Files),
            new ToolDescriptor("edit", ToolOrigin.BuiltIn, ToolGroups.Files),
            new ToolDescriptor("gh__pr", ToolOrigin.Mcp, "github", "github", CanDisable: false),
        };
        ITool[] registered =
        [
            new FakeTool("read", new string('a', 36), "{}"),
            new FakeTool("edit", new string('a', 36), "{}"),
            new FakeTool("gh__pr", new string('b', 90), "{}"),
        ];

        var (groups, servers) = ResourceUsageBuilder.Tools(
            descriptors, registered, new HashSet<string>(["edit", "gh__pr"], StringComparer.Ordinal));

        var files = Assert.Single(groups, row => row.Group == ToolGroups.Files);
        Assert.Equal(
            [("edit", 0, true), ("read", 42, false)],
            files.Entries.Select(entry => (entry.Name, entry.Size.Chars, entry.InScripts)));
        Assert.Equal(42, files.Size.Chars);
        var github = Assert.Single(servers);
        Assert.Equal(1, github.Tools);
        Assert.Equal(0, github.Size.Chars);
    }

    [Fact]
    public void Prompts_leave_out_the_sources_that_are_empty()
    {
        var layers = new PromptLayers("system text", null, "workspace rules");

        var rows = ResourceUsageBuilder.Prompts(layers, null, "render", PromptSourceFiles.Empty);

        Assert.Equal(
            [PromptUsageKind.System, PromptUsageKind.WorkspaceAgents, PromptUsageKind.Rendering],
            rows.Select(row => row.Kind));
        Assert.Equal("system text".Length, rows[0].Size.Chars);
        Assert.Empty(ResourceUsageBuilder.Prompts(null, null, " ", PromptSourceFiles.Empty));
    }

    [Fact]
    public void Prompts_name_the_file_each_source_came_from_and_expand_the_skill_index()
    {
        var workspace = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "forge-resource-ws"));
        var home = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "forge-resource-home"));
        var layers = new PromptLayers(
            "system text",
            "user rules",
            "workspace rules");
        var files = new PromptSourceFiles(
            System: null,
            UserAgents: Path.Combine(home, ".forge", "AGENTS.md"),
            WorkspaceAgents: Path.Combine(workspace, ".forge", "AGENTS.md"),
            WorkspaceDirectory: workspace,
            UserHome: home);
        var orchestration = new OrchestrationBreakdown(
            Text: "lead\n- mine — one\n- theirs — two\ntail\n",
            Lead: "lead\n",
            Tail: "tail\n",
            Skills:
            [
                new OrchestrationSkillLine("mine", Path.Combine(workspace, ".github", "skills", "mine", "SKILL.md"), SkillScope.BuiltIn, "- mine — one\n"),
                new OrchestrationSkillLine("theirs", Path.Combine(home, ".forge", "builtin-skills", "v1", "theirs", "SKILL.md"), SkillScope.Product, "- theirs — two\n"),
            ]);

        var rows = ResourceUsageBuilder.Prompts(layers, orchestration, "render", files);

        Assert.Equal(PromptUsageKind.System, rows[0].Kind);
        Assert.Null(rows[0].File);

        // The user-level file keeps the home spelling; the workspace's fallback layer is shown relative to it.
        Assert.Equal("~/.forge/AGENTS.md", rows[1].File!.DisplayPath);
        Assert.Equal(files.UserAgents, rows[1].File!.Path);
        Assert.Equal(".forge/AGENTS.md", rows[2].File!.DisplayPath);

        var skills = Assert.Single(rows, row => row.Kind == PromptUsageKind.Skills);
        Assert.Null(skills.File);
        Assert.Equal(3, skills.Parts!.Count);
        // The framework text plus its two line breaks is 10 characters; the two index lines are 13 and 15.
        Assert.Equal(10 + 13 + 15, skills.Size.Chars);
        Assert.Equal(PromptPartKind.Framework, skills.Parts[0].Kind);

        // Only the skill the user owns has a file; the product's copy is replaced on upgrade and stays unlinked.
        Assert.Equal(".github/skills/mine/SKILL.md", skills.Parts[1].File!.DisplayPath);
        Assert.Null(skills.Parts[2].File);
    }
}
