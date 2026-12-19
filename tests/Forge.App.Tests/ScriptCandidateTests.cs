using Forge.Abstractions;
using Forge.App.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The <c>run_code</c> candidate set is the security boundary and lives in one place (<see cref="CodeModeTools"/>). Every file
/// and shell tool the session collected is a candidate — writers and <c>shell</c> included — because a script's inner call goes
/// through the same approval path a direct call does. An agent that does not hold one of them still cannot reach it: the script
/// surface is the intersection with what the caller holds (<c>RunCodeToolSurface.IsHeld</c>), which is a separate rule.
/// <para>
/// This is pinned as a test because the prose around it drifted once: the field's summary claimed the writers and <c>shell</c>
/// "stay out of it entirely" long after they were let in, and an agent reading that doc concluded the script surface was
/// read-only and reported a defect that did not exist.
/// </para>
/// </summary>
public sealed class ScriptCandidateTests
{
    private sealed class StubTool(string name, ToolSideEffect sideEffect) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, name, "{}");

        public ToolSideEffect SideEffect { get; } = sideEffect;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ran"));
    }

    /// <summary>Every file and shell tool is offered to a script, whatever its side effect.</summary>
    [Fact]
    public void Every_file_and_shell_tool_is_a_script_candidate()
    {
        ITool[] fileTools =
        [
            new StubTool("read", ToolSideEffect.ReadOnly),
            new StubTool("ls", ToolSideEffect.ReadOnly),
            new StubTool("find", ToolSideEffect.ReadOnly),
            new StubTool("grep", ToolSideEffect.ReadOnly),
            new StubTool("write", ToolSideEffect.Write),
            new StubTool("edit", ToolSideEffect.Write),
            new StubTool("copy", ToolSideEffect.Write),
            new StubTool("move", ToolSideEffect.Write),
            new StubTool("delete", ToolSideEffect.Write),
            new StubTool("shell", ToolSideEffect.Execute),
        ];

        var candidates = CodeModeTools.Collect(fileTools);

        Assert.Equal(
            ["read", "ls", "find", "grep", "write", "edit", "copy", "move", "delete", "shell"],
            candidates.Select(tool => tool.Definition.Name));
    }

    /// <summary>
    /// The writers are not a privilege the script grants itself: they reach the candidates only through the same collected
    /// list the direct surface is built from, and a name a plugin also claims is reserved to the built-in.
    /// </summary>
    [Fact]
    public void A_plugin_tool_cannot_shadow_a_file_tool_on_the_script_surface()
    {
        var builtInEdit = new StubTool("edit", ToolSideEffect.Write);
        var pluginEdit = new StubTool("edit", ToolSideEffect.Write);

        var candidates = CodeModeTools.Collect(
            [pluginEdit, builtInEdit],
            [pluginEdit],
            new HashSet<string>(["edit"], StringComparer.Ordinal));

        Assert.Same(builtInEdit, Assert.Single(candidates));
    }
}