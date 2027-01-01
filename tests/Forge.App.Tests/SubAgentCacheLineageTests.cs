using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A spawned sub-agent continues its parent's prompt-cache routing: its stored lineage root is the parent's root and its
/// model request carries that root as <see cref="ChatRequest.CacheRoutingKey"/>. Its finished report arrives as a typed
/// synthetic <c>&lt;background-result kind="subagent"&gt;</c> message, not a system reminder or a user turn.
/// </summary>
public sealed class SubAgentCacheLineageTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-subagent-cache-lineage-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_spawned_child_shares_its_parents_cache_lineage_and_reports_as_a_synthetic_background_result()
    {
        Directory.CreateDirectory(directory);
        using var store = new SqliteSessionStore(directory);
        var rootRow = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "cache lineage root"), ct);
        var rootLineage = string.IsNullOrEmpty(rootRow.LineageRootId) ? rootRow.Id : rootRow.LineageRootId;
        var provider = new CaptureProvider(rootRow.Id);
        var endpoint = new ReportEndpoint();
        var worker = new AgentDefinition("Worker", "worker kind", "worker prompt", new ModelSettings("model"), ToolPermissions.FromAllowList(["read"]));
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Agents = [worker],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            SessionMessages = () => endpoint,
            Options = new AgentOptions { DefaultModel = new ModelSettings("model") },
        });
        var root = await host.ResumeRootAsync(rootRow.Id, directory, ct);

        var run = Task.Run(async () =>
        {
            await foreach (var _ in host.RunAsync(root, "delegate the check", ct).ConfigureAwait(false))
            {
            }
        }, ct);

        var message = await endpoint.Report.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await run.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(MessageKind.Synthetic, message.Kind);
        Assert.Equal("subagent", message.Source);
        Assert.Equal("Worker", message.Description);
        var text = string.Concat(message.Content.OfType<TextBlock>().Select(static block => block.Text));
        var childRequest = Assert.Single(provider.Requests, static request => request.SessionId != request.CacheRoutingKey);
        var childId = Assert.IsType<string>(childRequest.SessionId);
        Assert.True(!string.IsNullOrEmpty(childId) && childId != rootRow.Id);
        Assert.Contains(
            $"<background-result kind=\"subagent\" sessionID=\"{childId}\" agent=\"Worker-1\" state=\"completed\" description=\"Worker\">",
            text,
            StringComparison.Ordinal);
        var notice = ForgeSyntheticNotice.TryCreate(message);
        Assert.NotNull(notice);
        Assert.Contains("Worker-1", notice.Heading, StringComparison.Ordinal);
        Assert.Contains("child report ready", text, StringComparison.Ordinal);
        Assert.EndsWith("</background-result>", text, StringComparison.Ordinal);

        var childRow = await store.GetSessionAsync(childId, ct);
        Assert.NotNull(childRow);
        Assert.Equal(rootRow.Id, childRow.ParentSessionId);
        Assert.Equal(rootLineage, childRow.LineageRootId);
        Assert.All(provider.Requests, request => Assert.Equal(rootLineage, request.CacheRoutingKey));
        Assert.Equal(2, provider.Requests.Count(static request => request.SessionId == request.CacheRoutingKey));
    }

    private sealed class CaptureProvider(string rootId) : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> requests = [];
        private int rootCalls;

        public string Id => "lineage-capture";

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
            ChatMessage message;
            lock (gate)
            {
                requests.Add(request);
                if (request.SessionId == rootId)
                {
                    message = Interlocked.Increment(ref rootCalls) == 1
                        ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("spawn-1", SpawnAgentTool.Name, """{"kind":"Worker","task":"verify cache lineage"}""")])
                        : ChatMessage.Assistant("root done");
                }
                else
                {
                    message = ChatMessage.Assistant("child report ready");
                }
            }

            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (message.Content.OfType<TextBlock>().FirstOrDefault() is { } text)
            {
                yield return new TextDelta(text.Text);
            }

            yield return new MessageCompleted(message, TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    private sealed class ReportEndpoint : ISessionMessageEndpoint
    {
        private readonly TaskCompletionSource<ChatMessage> report = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ChatMessage> Report => report.Task;

        public bool IsBusy(string sessionId) => false;

        public Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct) =>
            Task.FromResult<SessionTurnOutcome?>(null);

        public Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
        {
            report.TrySetResult(message);
            return Task.FromResult(true);
        }
    }
}
