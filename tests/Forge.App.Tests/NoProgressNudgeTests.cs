using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The loop's no-progress nudge rides the last result of the batch that reached the limit, after that call's card already
/// showed its answer. Driven through a real session: the live card must show the note the stored result - and the model -
/// carries, not only a reopened session.
/// </summary>
[Collection("forge-app-ui")]
public sealed class NoProgressNudgeTests
{
    [Fact]
    public Task The_live_card_shows_the_nudge_on_the_result_that_carries_it() => SharedUi.RunAsync(async () =>
    {
        var provider = new SameReadProvider();
        using var session = await OverloadSession.StartAsync(provider);
        var fixedDirectory = Path.Combine(session.Tab.WorkDir, "fixed-read-source");
        Directory.CreateDirectory(fixedDirectory);
        var fixedSession = await session.Store.CreateSessionAsync(
            fixedDirectory, "fixed read source", TestContext.Current.CancellationToken);
        await session.Store.AppendAsync(
            fixedSession.Id, ChatMessage.User("stable question"), null, TestContext.Current.CancellationToken);
        await session.Store.AppendAsync(
            fixedSession.Id, ChatMessage.Assistant("stable answer"), null, TestContext.Current.CancellationToken);
        provider.SessionId = fixedSession.Id;

        await session.RunTurnAsync("find it", expectRuns: 1);

        // Limit 3: the first call is new, the next three repeat it - the fourth batch reaches the limit and carries the note,
        // the fifth ends the turn. The rows keep no result text of their own: the drawer reads it back from the store on
        // selection, which is the same text the live card shows.
        var rows = ToolRows(session.Tab);
        Assert.Equal(5, rows.Count);
        var bar = Assert.Single(Bars(session.Tab));
        bar.Select(2, 1);
        Assert.NotNull(bar.TextLoad);
        await bar.TextLoad!;
        Assert.DoesNotContain("[harness:", bar.OutputText, StringComparison.Ordinal);
        bar.Select(3, 1);
        Assert.NotNull(bar.TextLoad);
        await bar.TextLoad!;
        Assert.EndsWith(
            "\n<system-reminder>the last 3 steps brought nothing new - searches that matched nothing, or calls repeating earlier ones "
            + "with the same results. Change the approach, or answer with what you have: one more step like these ends the turn.</system-reminder>",
            bar.OutputText,
            StringComparison.Ordinal);
    });

    private static List<TurnBarViewModel> Bars(SessionWorkspaceViewModel session) =>
        session.Transcript.Rounds
            .Select(static round => round.Card)
            .OfType<TurnCardViewModel>()
            .SelectMany(static card => card.Blocks)
            .OfType<TurnBarViewModel>()
            .ToList();

    private static List<ToolRowViewModel> ToolRows(SessionWorkspaceViewModel session)
    {
        var rows = new List<ToolRowViewModel>();
        foreach (var block in session.Transcript.Rounds.Select(static round => round.Card).OfType<TurnCardViewModel>().SelectMany(static card => card.Blocks))
        {
            if (block is TurnBarViewModel bar)
            {
                foreach (var step in bar.Steps)
                {
                    if (step.Tool is { } tool)
                    {
                        rows.Add(tool);
                    }
                }
            }
        }

        return rows;
    }

    /// <summary>Reads the same stored message back on every request; answers after twenty, so a missed stop is a wrong count, not a hang.</summary>
    private sealed class SameReadProvider : IChatProvider
    {
        private int calls;

        public string? SessionId { get; set; }

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var call = Interlocked.Increment(ref calls);
            if (call <= 20)
            {
                yield return new MessageCompleted(
                    new ChatMessage(
                        MessageRole.Assistant,
                        [new ToolCallBlock(
                            $"c{call}",
                            "session_read",
                            "{\"sessionID\":\"" + SessionId + "\",\"messageID\":\"m1\",\"direction\":\"after\",\"limit\":1}")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse);
                yield break;
            }

            yield return new TextDelta("done");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}