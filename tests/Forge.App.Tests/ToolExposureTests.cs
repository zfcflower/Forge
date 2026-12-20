using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// OpenCode's snapshot rules at the registry boundary: permission denial removes a tool from both the offered schema and
/// inner call resolution, model policy swaps edit/write for patch on GPT-5+, and depth removes delegation tools.
/// </summary>
public sealed class ToolExposureTests
{
    private sealed class ProbeTool(string name) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, name, "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    private static ToolRegistry Registry(params string[] names) => new(names.Select(static name => (ITool)new ProbeTool(name)));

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
        var registry = Registry("read", "spawn_agent", "subagent", "ask_user", "git_commit", "extension", "message_session");
        var root = registry.Select(permissions: null, new ModelSettings("m"), canSpawn: true, isRoot: true);
        var child = registry.Select(permissions: null, new ModelSettings("m"), canSpawn: false, isRoot: false);

        Assert.Contains("spawn_agent", root.Definitions.Select(static tool => tool.Name));
        Assert.Contains("ask_user", root.Definitions.Select(static tool => tool.Name));
        Assert.Contains("git_commit", root.Definitions.Select(static tool => tool.Name));
        Assert.DoesNotContain("spawn_agent", child.Definitions.Select(static tool => tool.Name));
        Assert.False(child.TryGet("subagent", out _));
        Assert.Equal(["read"], child.Definitions.Select(static tool => tool.Name));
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
        var registry = Registry("run_code", "read", "spec_get", "repo_map");
        var selected = registry.Select(
            permissions: null,
            new ModelSettings("deepseek-v4.1-flash"),
            canSpawn: true,
            scriptVisible: name => name == "spec_get");

        Assert.Equal(["read", "repo_map", "run_code"], selected.Definitions.Select(static tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["spec_get"], selected.Scripted.Select(static tool => tool.Definition.Name));
        var runCode = Assert.Single(selected.Definitions, static tool => tool.Name == "run_code");
        Assert.Contains("- spec_get", runCode.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("- repo_map", runCode.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_code_definition_appends_the_per_agent_script_catalog()
    {
        var registry = Registry("run_code", "read", "spec_get", "repo_map", "mcp__x");
        var selected = registry.Select(
            ToolPermissions.FromAllowList(["run_code", "read", "spec_get", "repo_map", "mcp__x"]),
            new ModelSettings("deepseek-v4.1-flash"),
            canSpawn: true);

        var runCode = Assert.Single(selected.Definitions, static tool => tool.Name == "run_code");
        Assert.Contains("Script catalog", runCode.Description, StringComparison.Ordinal);
        Assert.Contains("- mcp__x", runCode.Description, StringComparison.Ordinal);
        Assert.Contains("- repo_map", runCode.Description, StringComparison.Ordinal);
        Assert.Contains("- spec_get", runCode.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("- read", runCode.Description, StringComparison.Ordinal);
    }

}
