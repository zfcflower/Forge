using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The transcript's per-turn statistics are the provider's numbers, so nothing the harness adds around a request may reach
/// them. The dynamic context line is a persisted chronological system update: it goes out with every request after the
/// message it followed and must not change the usage a turn card reports.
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

        /// <summary>The text of the dynamic-context system update each request carried, or null when none did.</summary>
        public List<string?> Updates { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var call = Interlocked.Increment(ref calls);
            Updates.Add(
                request.Messages
                    .Where(static message => message.Role == MessageRole.System)
                    .SelectMany(static message => message.Content.OfType<TextBlock>())
                    .Select(static block => block.Text)
                    .LastOrDefault(static text => text.Contains("naming reminder", StringComparison.Ordinal)));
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

    private const string TrailingLine = "naming reminder: name this session before it ends.";

    /// <summary>Both requests report these; a turn card shows their sum, whatever else the harness appends.</summary>
    private static readonly TokenUsage TurnUsage = new(3_579, 30, 300, 110);

    private static (AgentHost Host, ScriptedProvider Provider) Subject(Func<string, string?>? dynamicContext)
    {
        var provider = new ScriptedProvider();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            DynamicContext = dynamicContext,
        });
        return (host, provider);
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
    public async Task The_dynamic_context_is_persisted_as_a_system_update_and_does_not_change_a_turns_usage()
    {
        var (host, provider) = Subject(_ => TrailingLine);
        var root = host.CreateRoot("session-stats", Directory.GetCurrentDirectory());

        var completed = await RunTurnAsync(host, root);

        // The update went out with both requests of the turn as a system-role row after the user input, byte-identical to
        // the stored text: provider lowering, not the loop, decides the wire shape.
        Assert.Equal([TrailingLine, TrailingLine], provider.Updates);

        // It is persisted history, in chronological order between the input and the first assistant message.
        var update = Assert.Single(root.History, static message => message.Role == MessageRole.System);
        Assert.Equal(TrailingLine, Assert.IsType<TextBlock>(Assert.Single(update.Content)).Text);
        Assert.Equal(MessageRole.System, root.History[1].Role);

        // The turn card's numbers are exactly the provider's, summed: harness context adds no tokens of its own.
        Assert.Equal(TurnUsage, completed.Usage);
    }

    [Fact]
    public async Task Without_the_context_no_system_update_is_written_and_the_usage_is_the_same()
    {
        var (host, provider) = Subject(null);
        var root = host.CreateRoot("session-stats-off", Directory.GetCurrentDirectory());

        var completed = await RunTurnAsync(host, root);

        Assert.Equal([null, null], provider.Updates);
        Assert.DoesNotContain(root.History, static message => message.Role == MessageRole.System);
        Assert.Equal(TurnUsage, completed.Usage);
    }
}
