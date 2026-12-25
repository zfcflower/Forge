using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A turn's answer is one text block however the last of it arrives. The run's closing deltas ride the frame coalescer's
/// background pass, while the turn's own end reaches the tab as the run's normal-priority continuation: a card closed
/// before those deltas land turns the rest of the sentence into a second answer block (session 89804a0b's 14:20 turn
/// came out as "只给范围和复 | 现参数，那是评审包的行为变更"). These cases drive those two beats in that order.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TurnAnswerContinuityTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-turn-answer-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_chunk_still_queued_when_the_turn_closes_joins_the_answer_block() => SharedUi.RunAsync(async () =>
    {
        using var session = await SessionAsync();
        var card = session.Transcript.BeginTurn(DateTimeOffset.Now);

        // The first half is drawn by a frame pass, as a delta that lands while the UI thread is free is.
        session.OnAgentEvent(new AgentTextDelta("root", "只给范围和复"));
        Dispatcher.UIThread.RunJobs();
        var opened = Assert.Single(card.Blocks.OfType<TurnTextViewModel>());
        Assert.Equal("只给范围和复", opened.CopyText);

        // The rest is still queued for the background pass when the turn's own end runs ahead of it. EndTurn is the call
        // the turn's own finally makes, so the drain reaching the delta is the production wiring, not a test-only seam.
        session.OnAgentEvent(new AgentTextDelta("root", "现参数，那是评审包的行为变更"));
        session.Transcript.EndTurn(TimeSpan.FromSeconds(1), null);
        Dispatcher.UIThread.RunJobs();

        var answer = Assert.Single(card.Blocks.OfType<TurnTextViewModel>());
        Assert.Same(opened, answer);
        Assert.Equal("只给范围和复现参数，那是评审包的行为变更", answer.CopyText);
        Assert.True(answer.IsFinal);
    });

    [Fact]
    public Task A_backlog_bigger_than_one_frame_pass_is_applied_before_the_card_closes() => SharedUi.RunAsync(async () =>
    {
        using var session = await SessionAsync();
        var card = session.Transcript.BeginTurn(DateTimeOffset.Now);
        session.OnAgentEvent(new AgentTextDelta("root", "answer:"));
        Dispatcher.UIThread.RunJobs();

        // The run queued more deltas than a single background pass handles (one pass stops at MaxItemsPerFlush): the turn's
        // own end must still apply every one of them, or the pass left over draws the rest on the sealed card.
        var burst = FrameCoalescer<AgentEvent>.MaxItemsPerFlush + 500;
        for (var i = 0; i < burst; i++)
        {
            session.OnAgentEvent(new AgentTextDelta("root", "x"));
        }

        session.Transcript.EndTurn(TimeSpan.FromSeconds(1), null);
        Dispatcher.UIThread.RunJobs();

        var answer = Assert.Single(card.Blocks.OfType<TurnTextViewModel>());
        Assert.Equal("answer:" + new string('x', burst), answer.CopyText);
    });

    private async Task<SessionWorkspaceViewModel> SessionAsync()
    {
        Directory.CreateDirectory(directory);
        var store = TempDirectories.Sessions(directory);
        var root = await store.CreateSessionAsync(directory, "answer", TestContext.Current.CancellationToken);
        return new SessionWorkspaceViewModel(
            root,
            runtime: null,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
    }
}
