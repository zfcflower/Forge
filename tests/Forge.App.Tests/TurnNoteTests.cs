using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The turn note an app adds for a single turn - the mention directive, when the user pointed at another session. It has to
/// reach the model as the last thing it reads, and it has to be gone by the next turn: a leaked note would make a later,
/// unrelated turn deliver something nobody asked for.
/// </summary>
public sealed class TurnNoteTests
{
    /// <summary>Answers every request at once and keeps the request, so the test reads exactly what the model was sent.</summary>
    private sealed class RecordingProvider : IChatProvider
    {
        private readonly List<ChatRequest> requests = [];

        public IReadOnlyList<ChatRequest> Requests => requests;

        public string Id => "scripted-requests";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            requests.Add(request);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    [Fact]
    public async Task A_turn_note_is_the_last_thing_the_model_reads_and_only_for_that_turn()
    {
        const string note = "The user's message points at the session \"Agent session\". Deliver their words verbatim.";
        var provider = new RecordingProvider();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
        });
        var root = host.CreateRoot("session-turn-note", Directory.GetCurrentDirectory());

        root.TurnNote = note;
        await foreach (var _ in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
        {
        }

        // The loop owns the note's lifetime: the turn that used it clears it, so the next turn cannot inherit it.
        Assert.Null(root.TurnNote);

        await foreach (var _ in host.RunAsync(root, "again", TestContext.Current.CancellationToken))
        {
        }

        // It comes last and it is a USER message: Anthropic folds every system message into the system prompt, the one prefix a
        // provider caches - a per-turn system note rewrote that prefix at both ends of a mention turn.
        var noted = provider.Requests[0].Messages;
        Assert.Equal(MessageRole.User, noted[^1].Role);
        // The marker joins with a plain newline, the same way the context markers do.
        var expected = "<forge-instruction>" + (char)10 + note + (char)10 + "</forge-instruction>";
        Assert.Equal(expected, TextOf(noted[^1]));
        Assert.DoesNotContain(noted, message => message.Role == MessageRole.System);

        // A carrier sits in front of it: providers merge consecutive same-role messages, so without it the note would be folded
        // into the task message's block - and a note cleared mid-turn would then rewrite a block the prefix had already cached.
        Assert.Equal(MessageRole.Assistant, noted[^2].Role);
        Assert.Equal(AgentLoop.ContextCarrier, TextOf(noted[^2]));
        Assert.Equal(MessageRole.User, noted[^3].Role);

        // The second turn carries neither the note nor its markers.
        var plain = provider.Requests[1].Messages;
        Assert.Equal(MessageRole.User, plain[^1].Role);
        Assert.DoesNotContain(plain, message => TextOf(message).Contains("Deliver their words", StringComparison.Ordinal));
    }

    private static string TextOf(ChatMessage message) =>
        string.Concat(message.Content.OfType<TextBlock>().Select(static block => block.Text));
}
