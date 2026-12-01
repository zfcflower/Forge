using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Where a work tool is offered once scripts can run: an agent that holds <c>run_code</c> is shown the published script-only
/// tools only inside scripts, still holds them (a script's inner call is held-checked against the same registry), and is
/// told how to make a direct call it attempts; an agent without <c>run_code</c> keeps every tool it holds as a direct one.
/// </summary>
public sealed class ScriptPlacementTests
{
    private sealed class StubTool(string name, ToolSideEffect sideEffect = ToolSideEffect.ReadOnly) : ITool
    {
        public int Calls { get; private set; }

        public ToolDefinition Definition { get; } = new(name, name, "{}");

        public ToolSideEffect SideEffect { get; } = sideEffect;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromResult(new ToolResult("ran"));
        }
    }

    private sealed class CapturingProvider(Func<int, ChatMessage> script) : IChatProvider
    {
        public List<ChatRequest> Requests { get; } = [];

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            yield return new MessageCompleted(script(Requests.Count), TokenUsage.Empty, StopReason.ToolUse);
        }
    }

    private static ExternalTools ScriptOnly(IReadOnlyList<ITool> tools, params string[] names) =>
        new([], tools, []) { ScriptOnly = new HashSet<string>(names, StringComparer.Ordinal) };

    [Fact]
    public async Task A_direct_call_of_a_script_only_tool_is_not_run_and_says_how_to_make_it()
    {
        var edit = new StubTool("edit", ToolSideEffect.Write);
        var provider = new CapturingProvider(index => index == 1
            ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "edit", """{"path":"a.cs"}""")])
            : new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
        });
        host.ReplaceExternalTools(ScriptOnly([new StubTool("run_code"), edit, new StubTool("read")], "edit"));
        var root = host.CreateRoot("session-placement", Directory.GetCurrentDirectory());

        await foreach (var _ in host.RunAsync(root, "change it", TestContext.Current.CancellationToken))
        {
        }

        var offered = provider.Requests[0].Tools.Select(tool => tool.Name).ToList();
        Assert.Contains("read", offered);
        Assert.Contains("run_code", offered);
        Assert.DoesNotContain("edit", offered);
        Assert.Equal(0, edit.Calls);
        var result = Assert.Single(provider.Requests[1].Messages.Last(message => message.Role == MessageRole.Tool)
            .Content.OfType<ToolResultBlock>());
        Assert.True(result.IsError);
        Assert.Equal(AgentLoop.ScriptOnlyMessage("edit"), Assert.IsType<TextBlock>(Assert.Single(result.Blocks)).Text);
    }

    [Fact]
    public void Only_an_agent_holding_run_code_reaches_its_script_only_tools_through_scripts()
    {
        var surface = new ToolSurface([]);
        surface.ReplaceExternal(ScriptOnly([new StubTool("run_code"), new StubTool("edit", ToolSideEffect.Write), new StubTool("read")], "edit"));

        var scripted = surface.Tools.Select(["run_code", "edit", "read"], canSpawn: false, subAgentTools: []);
        var direct = surface.Tools.Select(["edit", "read"], canSpawn: false, subAgentTools: []);
        var withoutEdit = surface.Tools.Select(["run_code", "read"], canSpawn: false, subAgentTools: []);

        Assert.DoesNotContain(scripted.Definitions, tool => tool.Name == "edit");
        Assert.True(scripted.TryGet("edit", out _));
        Assert.True(scripted.IsScriptOnly("edit"));
        Assert.Contains(direct.Definitions, tool => tool.Name == "edit");
        Assert.False(direct.IsScriptOnly("edit"));
        Assert.False(withoutEdit.TryGet("edit", out _));
    }
}
