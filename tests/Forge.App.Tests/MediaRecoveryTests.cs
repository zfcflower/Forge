using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Provider media refusals retry the same turn with a tighter learned media budget instead of collapsing the context into
/// a compaction checkpoint.
/// </summary>
public sealed class MediaRecoveryTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-media-recovery-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Media_count_limit_retries_with_only_the_newest_image()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "media count", ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(MessageRole.User, [new TextBlock("older"), new ImageBlock("image/png", "AAAA")]),
            null,
            ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(MessageRole.User, [new TextBlock("newer"), new ImageBlock("image/png", "BBBB")]),
            null,
            ct);
        var attempts = 0;
        var provider = new ScriptedProvider(request => Interlocked.Increment(ref attempts) == 1
            ? new ScriptedResponse(
                string.Empty,
                Error: new ProviderException("too many images; max 1", retryable: false, statusCode: 400))
            : new ScriptedResponse("answer", new TokenUsage(10, 2)));
        using var host = CreateHost(store, provider);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var events = await Drain(host.RunAsync(root, "question", ct));

        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(2, ImageCount(provider.Requests[0]));
        Assert.Equal(1, ImageCount(provider.Requests[1]));
        var kept = Assert.Single(provider.Requests[1].Messages.SelectMany(static message => message.Content).OfType<ImageBlock>());
        Assert.Equal("BBBB", kept.Data);
        Assert.Contains(
            provider.Requests[1].Messages.SelectMany(static message => message.Content).OfType<TextBlock>(),
            static block => block.Text.Contains("image was removed", StringComparison.Ordinal));
        Assert.Empty(await store.GetCompactionsAsync(row.Id, ct));
        Assert.DoesNotContain(events, static value => value is AgentCompactionStarted or AgentCompactionEnded);
    }

    [Fact]
    public async Task Payload_too_large_retries_with_bounded_media_before_overflow_compaction()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "media bytes", ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(MessageRole.User, [new TextBlock("older"), new ImageBlock("image/png", new string('A', 400))]),
            null,
            ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(MessageRole.User, [new TextBlock("newer"), new ImageBlock("image/png", new string('B', 20))]),
            null,
            ct);
        var attempts = 0;
        var provider = new ScriptedProvider(request => Interlocked.Increment(ref attempts) == 1
            ? new ScriptedResponse(
                string.Empty,
                Error: new ProviderException("payload too large", retryable: false, statusCode: 413))
            : new ScriptedResponse("answer", new TokenUsage(10, 2)));
        using var host = CreateHost(store, provider);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var events = await Drain(host.RunAsync(root, "question", ct));

        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(2, ImageCount(provider.Requests[0]));
        Assert.Equal(1, ImageCount(provider.Requests[1]));
        var kept = Assert.Single(provider.Requests[1].Messages.SelectMany(static message => message.Content).OfType<ImageBlock>());
        Assert.Equal(new string('B', 20), kept.Data);
        Assert.Contains(
            provider.Requests[1].Messages.SelectMany(static message => message.Content).OfType<TextBlock>(),
            static block => block.Text.Contains("image was removed", StringComparison.Ordinal));
        Assert.Empty(await store.GetCompactionsAsync(row.Id, ct));
        Assert.DoesNotContain(events, static value => value is AgentCompactionStarted or AgentCompactionEnded);
    }

    private static AgentHost CreateHost(ISessionStore store, ScriptedProvider provider) =>
        new(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("model"),
                Compaction = new CompactionPolicy
                {
                    Auto = true,
                    Background = false,
                    KeepTokens = 15_000,
                    ContextWindow = static _ => 200_000,
                },
            },
        });

    private static int ImageCount(ChatRequest request) =>
        request.Messages.SelectMany(static message => message.Content).OfType<ImageBlock>().Count();

    private static async Task<List<AgentEvent>> Drain(IAsyncEnumerable<AgentEvent> events)
    {
        var list = new List<AgentEvent>();
        await foreach (var value in events)
        {
            list.Add(value);
        }

        return list;
    }

    private sealed record ScriptedResponse(string Text, TokenUsage? Usage = null, Exception? Error = null);

    private sealed class ScriptedProvider(Func<ChatRequest, ScriptedResponse> handler) : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> requests = [];

        public string Id => "scripted-media";

        public IReadOnlyList<ChatRequest> Requests
        {
            get
            {
                lock (gate)
                {
                    return [.. requests];
                }
            }
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            lock (gate)
            {
                requests.Add(request);
            }

            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            var response = handler(request);
            if (response.Error is { } error)
            {
                throw error;
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(response.Text)]),
                response.Usage ?? TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
