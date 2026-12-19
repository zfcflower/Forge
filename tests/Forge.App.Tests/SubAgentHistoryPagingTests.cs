using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A finished sub-agent's history replay reads one bounded newest page instead of the whole child session, and the older
/// pages prepend without duplicating or losing any turn.
/// </summary>
public sealed class SubAgentHistoryPagingTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-subagent-paging-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Finished_subagent_replay_is_bounded_and_older_pages_prepend_without_gaps_or_duplicates()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var child = await store.CreateSessionAsync(directory, "child history", ct);
        const int turns = 120;
        for (var turn = 1; turn <= turns; turn++)
        {
            await store.AppendAsync(child.Id, ChatMessage.User($"q{turn}"), null, ct);
            await store.AppendAsync(child.Id, ChatMessage.Assistant($"a{turn}"), null, ct);
        }

        var probe = new ProbeSessionStore(store);
        var agent = new SubAgentViewModel("root", "Worker-1", child.Id, "Worker", "task", "model", stopRequested: null);
        var replay = await agent.ReplayHistoryAsync(probe, null, ct);

        Assert.Equal(TokenUsage.Empty, replay.Usage);
        Assert.Null(replay.ContextTokens);
        Assert.Equal(0, probe.FullMessageReads);
        Assert.True(probe.TailReads > 0);
        var initial = Texts(agent.Transcript);
        Assert.NotEmpty(initial);
        Assert.True(initial.Count < turns * 2);
        Assert.True(agent.HasOlderHistory);
        var initialPages = agent.HasOlderHistory;
        var pages = 1;
        while (agent.HasOlderHistory)
        {
            Assert.Equal(SessionWorkspaceViewModel.OlderPageLoad.Loaded, await agent.LoadOlderHistoryAsync(ct));
            pages++;
            Assert.True(pages <= SessionWorkspaceViewModel.HistoryPageLimit);
        }

        Assert.True(initialPages);
        Assert.Equal(SessionWorkspaceViewModel.OlderPageLoad.Exhausted, await agent.LoadOlderHistoryAsync(ct));
        Assert.Equal(0, probe.FullMessageReads);
        var expected = Enumerable.Range(1, turns)
            .SelectMany(turn => new[] { $"q{turn}", $"a{turn}" })
            .ToList();
        Assert.Equal(expected, Texts(agent.Transcript));
    }

    private static List<string> Texts(TranscriptViewModel transcript)
    {
        var texts = new List<string>();
        foreach (var round in transcript.Rounds)
        {
            if (round.Card is not { } card)
            {
                continue;
            }

            if (card.UserMessage is { } user)
            {
                texts.Add(user.Text);
            }

            foreach (var block in card.Blocks.OfType<TurnTextViewModel>())
            {
                texts.Add(block.CopyText);
            }
        }

        return texts;
    }
}
