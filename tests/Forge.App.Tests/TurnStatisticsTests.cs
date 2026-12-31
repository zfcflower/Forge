using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The transcript's per-turn statistics are the provider's numbers, so nothing the harness adds around a request may reach
/// them and no harness-written message joins the history the turn persists.
/// </summary>
public sealed class TurnStatisticsTests
{
    /// <summary>A tool call on the first request, an answer on the second, each reporting a fixed, distinct usage.</summary>
    private sealed class ScriptedProvider : IChatProvider
    {
        private static readonly TokenUsage First = new(1_234, 10, 100, 50);
        private static readonly TokenUsage Second = new(2_345, 20, 200, 60);

        private int calls;

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new ToolCallBlock($"c{call}", "no_such_tool", "{}")]),
                    First,
                    StopReason.ToolUse);
            }
            else
            {
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                    Second,
                    StopReason.EndTurn);
            }
        }
    }

    /// <summary>Both requests report these; a turn card shows their sum, whatever else the harness appends.</summary>
    private static readonly TokenUsage TurnUsage = new(3_579, 30, 300, 110);

    private static AgentHost Subject()
    {
        var provider = new ScriptedProvider();
        return new(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
        });
    }

    private static async Task<AgentTurnCompleted> RunTurnAsync(AgentHost host, AgentInstance root)
    {
        AgentTurnCompleted? completed = null;
        await foreach (var evt in host.RunAsync(root, "go"))
        {
            if (evt is AgentTurnCompleted done)
            {
                completed = done;
            }
        }

        return Assert.IsType<AgentTurnCompleted>(completed);
    }

    [Fact]
    public async Task A_turn_card_reports_the_providers_usage_and_no_harness_message_joins_the_history()
    {
        using var host = Subject();
        var root = host.CreateRoot("session-stats", Directory.GetCurrentDirectory());

        var completed = await RunTurnAsync(host, root);

        // The turn card's numbers are exactly the provider's, summed: harness context adds no tokens of its own.
        Assert.Equal(TurnUsage, completed.Usage);
        Assert.DoesNotContain(root.History, static message => message.Role == MessageRole.System);
        Assert.Equal(
            [MessageRole.User, MessageRole.Assistant, MessageRole.Tool, MessageRole.Assistant],
            root.History.Select(static message => message.Role));
    }
}
