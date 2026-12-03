using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Tools;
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
        var (groups, servers) = ResourceUsageBuilder.Tools(
            descriptors,
            [new FakeTool("read", new string('a', 36), "{}")],
            [new FakeTool("edit", new string('a', 36), "{}"), new FakeTool("gh__pr", new string('b', 90), "{}")]);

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
    public void The_rendering_block_belongs_to_the_roots_prompts_only()
    {
        // It is appended to the root agent's role alone (SessionRuntime.WithOrchestration), so a session the user drives must
        // not be told it pays for it.
        var layers = new PromptLayers("system text", null, "workspace rules");
        var role = new PromptUsageRow(PromptUsageKind.Role, UsageSize.Of("scout text"), Label: "Role · Scout");

        var root = ResourceUsageBuilder.Prompts(layers, null, "render", PromptSourceFiles.Empty, root: true);
        Assert.Equal(
            [PromptUsageKind.System, PromptUsageKind.WorkspaceAgents, PromptUsageKind.Rendering],
            root.Select(row => row.Kind));

        var agent = ResourceUsageBuilder.Prompts(layers, null, "render", PromptSourceFiles.Empty, root: false, role: role);
        Assert.Equal(
            [PromptUsageKind.System, PromptUsageKind.WorkspaceAgents, PromptUsageKind.Role],
            agent.Select(row => row.Kind));
        Assert.Equal("Role · Scout", agent[2].Label);
    }

    [Fact]
    public void An_agent_sessions_skill_index_is_a_row_of_its_own()
    {
        // The kind's index is appended to its role (SkillSnapshot.Decorate), and the role row the window draws is that role
        // without the index - so the skills are listed one by one instead of hiding inside the role's character count.
        var layers = new PromptLayers("system text", null, "workspace rules");
        var index = new OrchestrationBreakdown(
            Text: "lead\n- mine — one\n</skills>\n",
            Lead: "lead\n",
            Tail: "</skills>\n",
            Skills: [new OrchestrationSkillLine("mine", "/ws/.forge/skills/mine/SKILL.md", SkillScope.Project, "- mine — one\n")]);
        var role = new PromptUsageRow(PromptUsageKind.Role, UsageSize.Of("scout text"), Label: "Role · Scout");

        var agent = ResourceUsageBuilder.Prompts(layers, index, "render", PromptSourceFiles.Empty, root: false, role: role);

        Assert.Equal(
            [PromptUsageKind.System, PromptUsageKind.WorkspaceAgents, PromptUsageKind.Role, PromptUsageKind.Skills],
            agent.Select(row => row.Kind));
        Assert.Equal("scout text".Length, agent[2].Size.Chars);
        var skills = agent[3];
        Assert.Equal(index.Text.Length, skills.Size.Chars);
        // A kind's index is the bare block: no routing rule, so the framework part is labelled as the index frame alone.
        Assert.Equal(ResourceInspectorStrings.ResourcesPromptsIndexFrame, skills.Parts![0].Name);
        Assert.Equal("mine", Assert.Single(skills.Parts!, part => part.Kind == PromptPartKind.Skill).Name);
        // A skill the user owns links its file; the two rows are the role and the index, not one lumped count.
        Assert.Equal("/ws/.forge/skills/mine/SKILL.md", skills.Parts![1].File!.DisplayPath);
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
                new OrchestrationSkillLine("mine", Path.Combine(workspace, ".forge", "skills", "mine", "SKILL.md"), SkillScope.Project, "- mine — one\n"),
                new OrchestrationSkillLine("theirs", Path.Combine(home, ".forge", "builtin-skills", "v1", "theirs", "SKILL.md"), SkillScope.BuiltIn, "- theirs — two\n"),
            ],
            Routed: true);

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
        // A root's index carries the routing rule, and its framework part says so.
        Assert.Equal(ResourceInspectorStrings.ResourcesPromptsFramework, skills.Parts[0].Name);

        // Only the skill the user owns has a file; the product's copy is replaced on upgrade and stays unlinked.
        Assert.Equal(".forge/skills/mine/SKILL.md", skills.Parts[1].File!.DisplayPath);
        Assert.Null(skills.Parts[2].File);
    }

    [Fact]
    public void The_tool_rows_describe_one_agents_surface_not_the_hosts()
    {
        // Reading AgentHost.AllTools made every tab of one root show the same table, extension authoring group included, because
        // an agent session runs on its root's host. The rows now come from the selection the next request runs.
        var host = Host(
            new FakeTool("read"),
            new FakeTool("grep"),
            new FakeTool("edit"),
            new FakeTool("bash"),
            new FakeTool(ExtensionToolNames.Create));
        var descriptors = new[]
        {
            new ToolDescriptor("read", ToolOrigin.BuiltIn, ToolGroups.Files),
            new ToolDescriptor("grep", ToolOrigin.BuiltIn, ToolGroups.Retrieval),
            new ToolDescriptor("edit", ToolOrigin.BuiltIn, ToolGroups.Files),
            new ToolDescriptor("bash", ToolOrigin.BuiltIn, ToolGroups.Files),
            new ToolDescriptor(ExtensionToolNames.Create, ToolOrigin.BuiltIn, ToolGroups.Extensions),
        };

        // The root holds every tool its depth allows; a Scout agent session holds what its kind's allow-list names.
        Assert.Equal(["bash", "edit", ExtensionToolNames.Create, "grep", "read"], Names(host, AgentUsageScope.Root(null), descriptors));
        Assert.Equal(["grep", "read"], Names(host, AgentUsageScope.UserSession(BuiltInAgents.Scout), descriptors));
    }

    [Fact]
    public void Only_an_agent_that_holds_run_code_reaches_its_tools_inside_scripts()
    {
        // The host publishes one script-only set, but whether a tool is reached inside a script is a fact about the agent: one
        // whose allow-list leaves run_code out calls that same tool directly, so its definition costs context after all.
        var segments = new ExternalTools([], [new FakeTool("read"), new FakeTool("bash", "probe"), new FakeTool(ToolRegistry.ScriptToolName)], [])
        {
            ScriptOnly = new HashSet<string>(["bash"], StringComparer.Ordinal),
        };
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("no provider is built in this test"),
            Tools = [],
            ToolSegments = segments,
            Layers = new PromptLayers("system", null, null),
        });
        var descriptors = new[]
        {
            new ToolDescriptor("read", ToolOrigin.BuiltIn, ToolGroups.Files),
            new ToolDescriptor("bash", ToolOrigin.BuiltIn, ToolGroups.Files),
            new ToolDescriptor(ToolRegistry.ScriptToolName, ToolOrigin.BuiltIn, ToolGroups.Session),
        };

        var root = Rows(host.SelectTools(null, depth: 0, isUserSession: false), descriptors);
        var bash = Assert.Single(root, entry => entry.Name == "bash");
        Assert.True(bash.InScripts);
        Assert.Equal(0, bash.Size.Chars);

        // Every built-in kind holds run_code; a user-authored kind need not, and then the same tool is called directly.
        var direct = new AgentDefinition("Direct", "calls its tools directly", string.Empty, new ModelSettings("test-model"), ["bash"]);
        var child = Rows(host.SelectTools(direct, depth: 1, isUserSession: false), descriptors);
        var offered = Assert.Single(child, entry => entry.Name == "bash");
        Assert.False(offered.InScripts);
        Assert.Equal("bash".Length + "probe".Length + "{}".Length, offered.Size.Chars);
    }

    [Fact]
    public void A_tool_definition_is_sized_as_if_its_three_parts_were_one_text()
    {
        // The refresh path counts name, description and schema as one text instead of joining them first; if the two ever
        // disagree, the window's ≈token column silently drifts from the estimate compaction uses.
        var definition = new ToolDefinition("工具_read", "读取文件并返回内容（第 1 个工具）。aaaaaaaaaa", """{"type":"object"}""");

        Assert.Equal(
            UsageSize.Of(string.Concat(definition.Name, definition.Description, definition.InputSchemaJson)),
            UsageSize.OfTool(definition));
    }

    /// <summary>A host with no provider and no store: enough to ask which tools an agent of it would be sent.</summary>
    private static AgentHost Host(params ITool[] tools) =>
        new(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("no provider is built in this test"),
            Tools = tools,
            Layers = new PromptLayers("system", null, null),
        });

    private static string[] Names(AgentHost host, AgentUsageScope scope, IReadOnlyList<ToolDescriptor> descriptors) =>
        [.. Rows(host.SelectTools(scope.Definition, scope.Depth, scope.IsUserSession), descriptors)
            .Select(static entry => entry.Name)
            .Order(StringComparer.Ordinal)];

    private static ToolUsageEntry[] Rows(ToolRegistry selected, IReadOnlyList<ToolDescriptor> descriptors)
    {
        var (groups, _) = ResourceUsageBuilder.Tools(descriptors, selected.Tools, selected.Scripted);
        return [.. groups.SelectMany(static group => group.Entries)];
    }
}
