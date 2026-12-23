using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A streaming compaction row batches every delta produced in one UI frame into one summary notification, so a binding
/// reading the summary does not copy the whole accumulated text for every chunk.
/// </summary>
[Collection("forge-app-ui")]
public sealed class CompactionBatchUiTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-compaction-batch-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task Live_compaction_deltas_notify_the_summary_once_per_frame() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var info = await store.CreateSessionAsync(directory, "batch", CancellationToken.None);
        using var session = new SessionWorkspaceViewModel(
            info,
            runtime: null,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
        session.OnAgentEvent(new AgentCompactionStarted("root", CompactionReason.Auto));
        Pump();
        var row = Assert.Single(session.Transcript.FlatRows().OfType<CompactionItemViewModel>());
        var changed = new List<string?>();
        row.Content.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        var chunks = Enumerable.Range(0, 400).Select(static index => $"line-{index};").ToArray();
        foreach (var chunk in chunks)
        {
            session.OnAgentEvent(new AgentCompactionDelta("root", chunk));
        }

        Pump();

        Assert.Equal(string.Concat(chunks), row.Content.Summary);
        Assert.True(row.Content.ShowInlineSummary);
        Assert.Equal(1, changed.Count(static property => property == nameof(CompactionViewModel.Summary)));
        Assert.Equal(1, changed.Count(static property => property == nameof(CompactionViewModel.ShowInlineSummary)));

        session.OnAgentEvent(new AgentCompactionEnded("root", CompactionReason.Auto, "final summary", Usage: new TokenUsage(10, 2)));
        Pump();
        Assert.Equal("final summary", row.Content.Summary);
        Assert.True(row.Content.IsDivider);
    });

    private static void Pump()
    {
        for (var pass = 0; pass < 4; pass++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }
}
