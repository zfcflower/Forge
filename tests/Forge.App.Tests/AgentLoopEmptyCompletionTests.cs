using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A provider turn that arrives with nothing in it — no text, no tool call — is a layer defect, not the model finishing. The
/// loop used to hand it back as a completed run with an empty answer, which reads to the caller exactly like a finished turn:
/// one real review spent 18,905 output tokens on an assistant message whose content array was empty and still reported
/// "completed". These cases drive the real loop so the assertion is about the run's events and text, not about a guard.
/// </summary>
public sealed class AgentLoopEmptyCompletionTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-empty-completion-");

    public void Dispose() => TempDirectories.Delete(workspace);

    /// <summary>Answers with the message the script builds; past <see cref="maxRequests"/> it says "ran away" instead, so a loop that missed the guard fails on the count rather than never ending.</summary>
    private sealed class ScriptedProvider(Func<int, ChatMessage> script, int maxRequests = 20) : IChatProvider
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var index = Interlocked.Increment(ref calls);
            var message = index > maxRequests ? new ChatMessage(MessageRole.Assistant, [new TextBlock("ran away")]) : script(index);
            foreach (var block in message.Content)
            {
                if (block is TextBlock text)
                {
                    yield return new TextDelta(text.Text);
                }
            }

            yield return new MessageCompleted(message, new TokenUsage(120, 18_905), StopReason.EndTurn);
        }
    }

    private async Task<List<AgentEvent>> RunAsync(IChatProvider provider)
    {
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Options = new AgentOptions(),
        });
        var root = host.CreateRoot("session-empty-completion", workspace);

        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "do the work"))
        {
            events.Add(evt);
        }

        return events;
    }

    // forge-core-loop/R14
    [Fact]
    public async Task An_answer_with_no_text_and_no_tool_call_fails_the_turn_instead_of_completing_it()
    {
        // An assistant message with an empty content array is what a provider sends when its reasoning ate the whole output
        // budget: valid on the wire, and nothing a caller can act on.
        var provider = new ScriptedProvider(_ => new ChatMessage(MessageRole.Assistant, []));

        var events = await RunAsync(provider);

        Assert.Empty(events.OfType<AgentTurnCompleted>());
        var failed = Assert.Single(events.OfType<AgentFailed>());
        Assert.Equal(
            "Provider 'scripted' completed the turn with no text and no tool call, so nothing was produced.",
            failed.Error);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task A_whitespace_only_answer_is_the_same_empty_turn()
    {
        var provider = new ScriptedProvider(_ => new ChatMessage(MessageRole.Assistant, [new TextBlock("   \n\t ")]));

        var events = await RunAsync(provider);

        Assert.Empty(events.OfType<AgentTurnCompleted>());
        Assert.Single(events.OfType<AgentFailed>());
        Assert.Equal(1, provider.Calls);
    }
}
