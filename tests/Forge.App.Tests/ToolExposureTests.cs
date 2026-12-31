using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Xunit;

namespace Forge.App.Tests;

public sealed class ToolExposureTests
{
    private sealed class ProbeTool(string name, ToolSideEffect effect = ToolSideEffect.ReadOnly, string schema = "{}", string? description = null) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, description ?? name, schema);

        public ToolSideEffect SideEffect => effect;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    private static ToolRegistry Registry(params string[] names) => new(names.Select(static name => (ITool)new ProbeTool(name)));

    private static AgentHost Host(params (string Name, ToolSideEffect Effect)[] tools) =>
        new(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("no provider is built in this test"),
            Tools = tools.Select(static tool => (ITool)new ProbeTool(tool.Name, tool.Effect)),
            Layers = new PromptLayers("sys", null, null),
        });

    [Fact]
    public void Prompt_profile_uses_the_selected_tools_and_root_session_rules()
    {
        var host = Host(
            ("read", ToolSideEffect.ReadOnly),
            ("edit", ToolSideEffect.Write),
            ("git_commit", ToolSideEffect.Write),
            ("shell", ToolSideEffect.Execute));
        var restricted = new AgentDefinition(
            "Restricted",
            "description",
            "prompt",
            new ModelSettings("m"),
            ToolPermissions.FromAllowList(["read"]));

        // The root session rules grant git_commit whatever the kind's own allow-list says; a child does not get that grant.
        Assert.Equal(PromptProfile.Coding, host.PromptProfileOf(restricted, depth: 0));
        Assert.Equal(PromptProfile.ReadOnly, host.PromptProfileOf(restricted, depth: 1));

        // Reviewer holds shell for evidence but no write tool, so it stays on the read-only prompt.
        Assert.Equal(PromptProfile.ReadOnly, host.PromptProfileOf(BuiltInAgents.Reviewer, depth: 1));
        var worker = new AgentDefinition(
            "Worker",
            "description",
            "prompt",
            new ModelSettings("m"),
            ToolPermissions.FromAllowList(["read", "edit"]));
        Assert.Equal(PromptProfile.Coding, host.PromptProfileOf(worker, depth: 1));

        // cancel and subagent are Write (they steer background work and sub-agents, not the workspace) and never ask by
        // policy; holding them must not move a read-only agent off the read-only prompt. A child keeps cancel through the
        // always-allowed background rule and loses subagent (delegation is the root's), so the child set is read + cancel.
        var controls = Host(
            ("read", ToolSideEffect.ReadOnly),
            (CancelTool.Name, ToolSideEffect.Write),
            (SubAgentControlTool.Name, ToolSideEffect.Write));
        var withControls = new AgentDefinition(
            "Restricted",
            "description",
            "prompt",
            new ModelSettings("m"),
            ToolPermissions.FromAllowList(["read", "cancel", "subagent"]));
        Assert.Equal(PromptProfile.ReadOnly, controls.PromptProfileOf(withControls, depth: 1));
    }

    [Theory]
    [InlineData("git_branch")]
    [InlineData("git_sync")]
    [InlineData("extension")]
    [InlineData("review_comment_resolve")]
    [InlineData("message_session")]
    [InlineData("todo_list")]
    [InlineData("todo_add")]
    [InlineData("todo_update")]
    [InlineData("todo_promote")]
    [InlineData("todo_remove")]
    [InlineData("todo_write")]
    [InlineData("todo_plan_summary")]
    public void The_definition_profile_covers_every_mutating_action(string action)
    {
        var definition = new AgentDefinition(
            "Custom",
            "description",
            "prompt",
            new ModelSettings("m"),
            ToolPermissions.FromAllowList([action]));

        Assert.Equal(PromptProfile.Coding, PromptProfiles.Of(definition));
    }

    [Fact]
    public void Denied_tools_are_neither_offered_nor_resolvable_while_allowed_tools_are_held()
    {
        var registry = Registry("read", "grep", "edit", "write", "shell", "run_code", "copy");
        var selected = registry.Select(
            ToolPermissions.FromAllowList(["read", "edit", "run_code"]),
            new ModelSettings("deepseek-v4.1-flash"),
            canSpawn: true);

        var offered = selected.Definitions.Select(static tool => tool.Name).ToArray();
        Assert.Contains("read", offered);
        Assert.Contains("edit", offered);
        Assert.Contains("run_code", offered);
        Assert.DoesNotContain("grep", offered);
        Assert.DoesNotContain("shell", offered);
        Assert.False(selected.TryGet("grep", out _));
        Assert.False(selected.TryGet("shell", out _));

        // write shares edit's permission action, and copy is script-catalog (hidden direct but held).
        Assert.True(selected.TryGet("write", out _));
        Assert.True(selected.TryGet("copy", out _));
        Assert.True(selected.IsScriptOnly("copy"));
        Assert.DoesNotContain("copy", offered);
    }

    [Fact]
    public void Model_policy_hides_edit_and_write_for_gpt5_and_hides_patch_for_other_models()
    {
        var registry = Registry("edit", "write", "patch", "read");
        var gpt5 = registry.Select(permissions: null, new ModelSettings("gpt-5.2"), canSpawn: true);
        var deepseek = registry.Select(permissions: null, new ModelSettings("deepseek-v4.1-flash"), canSpawn: true);

        Assert.Equal(["patch", "read"], gpt5.Definitions.Select(static tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["edit", "read", "write"], deepseek.Definitions.Select(static tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.False(gpt5.TryGet("edit", out _));
        Assert.False(gpt5.TryGet("write", out _));
        Assert.False(deepseek.TryGet("patch", out _));
    }

    [Fact]
    public void The_built_in_editing_kind_keeps_an_edit_tool_on_gpt5_models()
    {
        var registry = Registry("read", "edit", "write", "patch", "run_code");
        var worker = registry.Select(
            BuiltInAgents.Worker.Permissions,
            new ModelSettings("gpt-5.2"),
            canSpawn: true,
            isRoot: false);
        var offered = worker.Definitions.Select(static tool => tool.Name).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["patch", "read", "run_code"], offered);
        Assert.True(worker.TryGet("patch", out _));
    }

    [Fact]
    public void Subagent_tools_disappear_at_the_depth_limit_and_root_only_tools_stay_off_children()
    {
        var registry = Registry("read", "spawn_agent", "subagent", "ask_user_question", "git_commit", "extension", "message_session");
        var root = registry.Select(permissions: null, new ModelSettings("m"), canSpawn: true, isRoot: true);
        var child = registry.Select(permissions: null, new ModelSettings("m"), canSpawn: false, isRoot: false);

        Assert.Contains("spawn_agent", root.Definitions.Select(static tool => tool.Name));
        Assert.Contains("ask_user_question", root.Definitions.Select(static tool => tool.Name));
        Assert.Contains("git_commit", root.Definitions.Select(static tool => tool.Name));
        Assert.DoesNotContain("spawn_agent", child.Definitions.Select(static tool => tool.Name));
        Assert.False(child.TryGet("subagent", out _));
        Assert.Equal(["read"], child.Definitions.Select(static tool => tool.Name));

        var childWithQuestionAllowed = registry.Select(
            ToolPermissions.FromAllowList(["read", "ask_user_question"]),
            new ModelSettings("m"),
            canSpawn: false,
            isRoot: false);
        Assert.DoesNotContain("ask_user_question", childWithQuestionAllowed.Definitions.Select(static tool => tool.Name));
        Assert.False(childWithQuestionAllowed.TryGet("ask_user_question", out _));
    }

    [Fact]
    public void A_restricted_root_still_gets_delegation_tools_while_children_lose_them()
    {
        var registry = Registry("read", "spawn_agent", "subagent");
        var root = registry.Select(ToolPermissions.FromAllowList(["read"]), new ModelSettings("m"), canSpawn: true, isRoot: true);
        var child = registry.Select(ToolPermissions.FromAllowList(["read"]), new ModelSettings("m"), canSpawn: false, isRoot: false);

        Assert.Equal(["read", "spawn_agent", "subagent"], root.Definitions.Select(static tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["read"], child.Definitions.Select(static tool => tool.Name));
    }

    [Fact]
    public void Script_visible_list_controls_the_catalog_and_keeps_excluded_tools_direct()
    {
        var registry = Registry("run_code", "read", "spec_search", "git_sync");
        var selected = registry.Select(
            permissions: null,
            new ModelSettings("deepseek-v4.1-flash"),
            canSpawn: true,
            scriptVisible: name => name == "spec_search");

        Assert.Equal(["git_sync", "read", "run_code"], selected.Definitions.Select(static tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["spec_search"], selected.Scripted.Select(static tool => tool.Definition.Name));
        var runCode = Assert.Single(selected.Definitions, static tool => tool.Name == "run_code");
        Assert.Contains("- spec_search", runCode.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("- git_sync", runCode.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_code_definition_appends_the_per_agent_script_catalog()
    {
        var registry = Registry("run_code", "read", "spec_get", "repo_map", "spec_search", "mcp__x");
        var selected = registry.Select(
            ToolPermissions.FromAllowList(["run_code", "read", "spec_get", "repo_map", "spec_search", "mcp__x"]),
            new ModelSettings("deepseek-v4.1-flash"),
            canSpawn: true);

        var runCode = Assert.Single(selected.Definitions, static tool => tool.Name == "run_code");
        Assert.DoesNotContain(selected.Definitions, static tool => tool.Name == "spec_get");
        Assert.Contains("Script catalog", runCode.Description, StringComparison.Ordinal);
        Assert.Contains("- mcp__x", runCode.Description, StringComparison.Ordinal);
        Assert.Contains("- spec_get", runCode.Description, StringComparison.Ordinal);
        Assert.Contains("- spec_search", runCode.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("- repo_map", runCode.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("- read", runCode.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void The_script_catalog_states_each_tool_parameter_shape_with_required_arguments_first()
    {
        var registry = new ToolRegistry(
        [
            new ProbeTool("run_code"),
            new ProbeTool(
                "git_sync",
                schema: """{"type":"object","properties":{"onto":{"type":"string"},"operation":{"type":"string","enum":["pull","push","rebase","merge","continue","abort"]}},"required":["operation"]}"""),
        ]);
        var selected = registry.Select(
            ToolPermissions.FromAllowList(["run_code", "git_sync"]),
            new ModelSettings("deepseek-v4.1-flash"),
            canSpawn: true);

        var runCode = Assert.Single(selected.Definitions, static tool => tool.Name == "run_code");
        Assert.Contains("- git_sync(operation: pull|push|rebase|merge|continue|abort, onto?): git_sync", runCode.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Built_in_script_tools_and_mcp_resource_sort_before_external_tools_even_without_double_underscore()
    {
        var outside = new List<ITool> { new ProbeTool("mcp_resource") };
        var names = new List<string> { "run_code", "spec_search", "mcp_resource" };
        for (var index = 0; index < 60; index++)
        {
            var name = $"aa_plugin{index:00}";
            outside.Add(new ProbeTool(name, description: new string('x', 140)));
            names.Add(name);
        }

        var surface = new ToolSurface([new ProbeTool("run_code"), new ProbeTool("spec_search")]);
        surface.ReplaceExternal([], [], outside);
        var selected = surface.Tools.Select(ToolPermissions.FromAllowList(names), new ModelSettings("deepseek-v4.1-flash"), canSpawn: true);

        var description = Assert.Single(selected.Definitions, static tool => tool.Name == "run_code").Description;
        Assert.Contains("- mcp_resource", description, StringComparison.Ordinal);
        Assert.Contains("- spec_search", description, StringComparison.Ordinal);
        Assert.Contains("- Also callable (`Tools.Describe(name)` has the schema): ", description, StringComparison.Ordinal);
        Assert.Contains("aa_plugin", description.Split('\n')[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void A_cut_script_catalog_still_names_the_tools_it_could_not_describe()
    {
        var tools = new List<ITool> { new ProbeTool("run_code"), new ProbeTool("spec_search") };
        var names = new List<string> { "run_code", "spec_search" };
        for (var index = 0; index < 60; index++)
        {
            // Built-in tools alphabetically before spec_search, each with a full-length description: these fill the budget first.
            var name = $"aa_tool{index:00}";
            tools.Add(new ProbeTool(name, description: new string('x', 140)));
            names.Add(name);
        }

        var registry = new ToolRegistry(tools);
        var selected = registry.Select(ToolPermissions.FromAllowList(names), new ModelSettings("deepseek-v4.1-flash"), canSpawn: true);

        var description = Assert.Single(selected.Definitions, static tool => tool.Name == "run_code").Description;
        Assert.DoesNotContain("- spec_search", description, StringComparison.Ordinal);
        Assert.Contains("- Also callable (`Tools.Describe(name)` has the schema): ", description, StringComparison.Ordinal);
        Assert.Contains("spec_search", description.Split('\n')[^1], StringComparison.Ordinal);
    }

}
