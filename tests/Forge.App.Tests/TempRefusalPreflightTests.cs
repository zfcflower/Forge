using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.IO;
using Forge.IO.Paths;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A write whose target sits in the OS temp folder is refused whatever the user answers, so the refusal comes before the
/// approval card (forge-io "临时目录一律拒绝"). The card used to appear first and the tool then said no, which spent a click on
/// a call that could not be allowed; these pin that the five file writers answer for themselves before the policy runs.
/// </summary>
public sealed class TempRefusalPreflightTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-temp-refusal-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private static string TempTarget() =>
        Path.Combine(Path.GetTempPath(), "forge-refusal-" + Guid.NewGuid().ToString("n"), "x.txt");

    [Fact]
    public void Every_file_writer_answers_the_same_refusal_before_it_runs()
    {
        var target = TempTarget();
        var shown = FileOps.Display(workspace, target);
        var context = new ToolContext("session", workspace);
        var path = JsonSerializer.Serialize(target);

        (ITool Tool, string Json)[] calls =
        [
            (new WriteTool(), $$"""{"path":{{path}},"content":"x"}"""),
            (new EditTool(), $$"""{"path":{{path}},"old_string":"a","new_string":"b"}"""),
            (new CopyTool(), $$"""{"from":"a.txt","to":{{path}}}"""),
            (new MoveTool(), $$"""{"from":"a.txt","to":{{path}}}"""),
            (new DeleteTool(), $$"""{"path":{{path}}}"""),
        ];

        foreach (var (tool, json) in calls)
        {
            var refusal = Assert.IsAssignableFrom<IToolCallRefusal>(tool)
                .RefusalOf(new ToolCall("c1", tool.Definition.Name, json), context);
            Assert.Equal(TemporaryRefusal.Text(tool.Definition.Name, shown), refusal);
        }
    }

    [Fact]
    public void A_workspace_target_is_not_a_refusal()
    {
        var context = new ToolContext("session", workspace);
        var tool = new WriteTool();

        // The check is the temp rule, not the boundary rule: a path inside the workspace is the tool's ordinary case.
        Assert.Null(tool.RefusalOf(
            new ToolCall("c1", "write", """{"path":"inside.txt","content":"x"}"""),
            context));
        // So is a call whose arguments do not read: that is the tool's own error, reported by the tool.
        Assert.Null(tool.RefusalOf(new ToolCall("c1", "write", """{"content":"x"}"""), context));
    }

    [Fact]
    public async Task The_loop_refuses_a_temp_target_without_asking_the_user()
    {
        var target = TempTarget();
        var handler = new AllowingHandler();
        var arguments = JsonSerializer.Serialize(new { path = target, content = "x" });
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new OneCallProvider(arguments),
            Tools = [new WriteTool()],
            Layers = new PromptLayers("sys", null, null),
            ApprovalHandler = handler,
        });
        var root = host.CreateRoot("session-temp-refusal", workspace);

        await foreach (var _ in host.RunAsync(root, "write it", TestContext.Current.CancellationToken))
        {
        }

        // No card, nothing written, and the directory the call would have created does not exist either.
        Assert.Empty(handler.Requests);
        Assert.False(File.Exists(target));
        Assert.False(Directory.Exists(Path.GetDirectoryName(target)));
    }

    /// <summary>Allows every card it is asked about and remembers the asks, so a missing card is visible as a count of 0.</summary>
    private sealed class AllowingHandler : IApprovalHandler
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return ValueTask.FromResult(ApprovalDecision.Allow);
        }
    }

    /// <summary>Answers the first request with one tool call and every later one with a sentence, the way a provider does.</summary>
    private sealed class OneCallProvider(string arguments) : IChatProvider
    {
        private int calls;

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var index = Interlocked.Increment(ref calls);
            yield return new MessageCompleted(
                index == 1
                    ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "write", arguments)])
                    : new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
