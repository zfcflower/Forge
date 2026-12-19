using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// OpenCode's snapshot rules at the registry boundary: permission denial removes a tool from both the offered schema and
/// inner call resolution, model policy swaps edit/write for patch on GPT-5+, full Code Mode hides glob/grep/webfetch,
/// and depth removes delegation tools.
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

    [Fact]
    public void Full_code_mode_hides_glob_grep_webfetch_and_moves_core_tools_into_scripts()
    {
        var registry = Registry("read", "shell", "find", "grep", "web_fetch", "run_code", "repo_map");
        var selected = registry.Select(permissions: null, new ModelSettings("deepseek-v4.1-flash"), canSpawn: true, fullCodeMode: true);
        var offered = selected.Definitions.Select(static tool => tool.Name).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["run_code"], offered);
        Assert.False(selected.TryGet("find", out _));
        Assert.False(selected.TryGet("grep", out _));
        Assert.False(selected.TryGet("web_fetch", out _));
        foreach (var name in new[] { "read", "shell", "repo_map" })
        {
            Assert.True(selected.TryGet(name, out _));
            Assert.True(selected.IsScriptOnly(name));
        }
    }

    [Fact]
    public void Full_code_mode_without_run_code_keeps_search_tools_direct()
    {
        var registry = Registry("read", "find", "grep", "web_fetch", "shell");
        var selected = registry.Select(permissions: null, new ModelSettings("deepseek-v4.1-flash"), canSpawn: true, fullCodeMode: true);
        var offered = selected.Definitions.Select(static tool => tool.Name).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["find", "grep", "read", "shell", "web_fetch"], offered);
        Assert.Empty(selected.Scripted);

        var denied = Registry("read", "find", "run_code").Select(
            ToolPermissions.FromAllowList(["read", "find"]),
            new ModelSettings("deepseek-v4.1-flash"),
            canSpawn: true,
            fullCodeMode: true);
        Assert.Equal(["find", "read"], denied.Definitions.Select(static tool => tool.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_live_host_can_toggle_full_code_mode_between_selections()
    {
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("no provider is built in this test"),
            Tools = [],
            ToolSegments = new ExternalTools(
                [],
                [new ProbeTool("run_code"), new ProbeTool("read"), new ProbeTool("shell")],
                []),
            Layers = new PromptLayers("sys", null, null),
            Options = new AgentOptions { DefaultModel = new ModelSettings("bench-model", ThinkingEffort.Off) },
        });

        var before = host.SelectTools(null, depth: 0);
        Assert.Contains(before.Definitions, static tool => tool.Name == "read");
        Assert.Contains(before.Definitions, static tool => tool.Name == "shell");
        Assert.Contains(before.Definitions, static tool => tool.Name == "run_code");
        Assert.DoesNotContain(before.Scripted, static tool => tool.Definition.Name is "read" or "shell");

        host.SetFullCodeMode(true);
        var after = host.SelectTools(null, depth: 0);
        Assert.DoesNotContain(after.Definitions, static tool => tool.Name is "read" or "shell");
        Assert.Contains(after.Definitions, static tool => tool.Name == "run_code");
        Assert.Contains(after.Scripted, static tool => tool.Definition.Name == "read");
        Assert.Contains(after.Scripted, static tool => tool.Definition.Name == "shell");

        host.SetFullCodeMode(false);
        Assert.DoesNotContain(host.SelectTools(null, depth: 0).Scripted, static tool => tool.Definition.Name == "read");
    }
}
