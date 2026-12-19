using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Where a work tool is offered once scripts can run: an agent that holds <c>run_code</c> sees tools outside OpenCode's
/// direct-only set only inside scripts, still holds them (a script's inner call is held-checked against the same
/// registry), and is told how to make a direct call it attempts; an agent without <c>run_code</c> keeps every tool it
/// holds as a direct one.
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

    private static ExternalTools Tools(params ITool[] tools) => new([], tools, []);

    [Fact]
    public async Task A_direct_call_of_a_script_only_tool_is_not_run_and_says_how_to_make_it()
    {
        var copy = new StubTool("copy", ToolSideEffect.Write);
        var provider = new CapturingProvider(index => index == 1
            ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "copy", """{"from":"a.cs","to":"b.cs"}""")])
            : new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
        });
        host.ReplaceExternalTools(Tools(new StubTool("run_code"), copy, new StubTool("read")));
        var root = host.CreateRoot("session-placement", Directory.GetCurrentDirectory());

        await foreach (var _ in host.RunAsync(root, "change it", TestContext.Current.CancellationToken))
        {
        }

        var offered = provider.Requests[0].Tools.Select(tool => tool.Name).ToList();
        Assert.Contains("read", offered);
        Assert.Contains("run_code", offered);
        Assert.DoesNotContain("copy", offered);
        Assert.Equal(0, copy.Calls);
        var result = Assert.Single(provider.Requests[1].Messages.Last(message => message.Role == MessageRole.Tool)
            .Content.OfType<ToolResultBlock>());
        Assert.True(result.IsError);
        Assert.Equal(
            "'copy' is only callable inside `run_code`: for built-ins use `(await Tools.CallAsync(new <PascalCase>Request(...))).ValueOrThrow()` (e.g. `web_search` \u2192 `WebSearchRequest`); for dynamic tools use `(await Tools.CallAsync(\"copy\", new { ... })).ValueOrThrow()` with schema from sync `Tools.Describe(\"copy\")` (no `await`).",
            Assert.IsType<TextBlock>(Assert.Single(result.Blocks)).Text);
    }

    [Fact]
    public async Task A_mid_run_full_code_mode_toggle_invalidates_the_cached_selection()
    {
        AgentHost? host = null;
        var read = new StubTool("read");
        var shell = new StubTool("shell");
        var provider = new CapturingProvider(index =>
        {
            if (index == 1)
            {
                host!.SetFullCodeMode(true);
                return new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "run_code", """{"code":"1"}""")]);
            }

            return new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]);
        });
        host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
        });
        using var hostDisposable = host;
        host.ReplaceExternalTools(Tools(new StubTool("run_code"), read, shell, new StubTool("find")));
        var root = host.CreateRoot("session-full-codemode", Directory.GetCurrentDirectory());

        await foreach (var _ in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
        {
        }

        Assert.Contains(provider.Requests[0].Tools, static tool => tool.Name == "read");
        Assert.Contains(provider.Requests[0].Tools, static tool => tool.Name == "find");
        var after = provider.Requests[1].Tools;
        Assert.DoesNotContain(after, static tool => tool.Name is "read" or "shell" or "find");
        var runCode = Assert.Single(after, static tool => tool.Name == "run_code");
        Assert.Contains("- read", runCode.Description, StringComparison.Ordinal);
        Assert.Contains("- shell", runCode.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_an_agent_holding_run_code_reaches_its_script_only_tools_through_scripts()
    {
        var surface = new ToolSurface([]);
        surface.ReplaceExternal(Tools(
            new StubTool("run_code"),
            new StubTool("copy", ToolSideEffect.Write),
            new StubTool("read")));

        var scripted = surface.Tools.Select(ToolPermissions.FromAllowList(["run_code", "copy", "read"]), model: null, canSpawn: false);
        var direct = surface.Tools.Select(ToolPermissions.FromAllowList(["copy", "read"]), model: null, canSpawn: false);
        var withoutCopy = surface.Tools.Select(ToolPermissions.FromAllowList(["run_code", "read"]), model: null, canSpawn: false);

        Assert.DoesNotContain(scripted.Definitions, tool => tool.Name == "copy");
        Assert.True(scripted.TryGet("copy", out _));
        Assert.True(scripted.IsScriptOnly("copy"));
        Assert.Contains(direct.Definitions, tool => tool.Name == "copy");
        Assert.False(direct.IsScriptOnly("copy"));
        Assert.False(withoutCopy.TryGet("copy", out _));
    }
}
