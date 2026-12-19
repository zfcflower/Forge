using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Host-level compaction seams: a hook can supply the checkpoint itself, and a retry policy can resend a failed summary
/// request without involving the turn loop's overflow fallback.
/// </summary>
public sealed class CompactionHookRetryTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-compaction-hooks-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Compaction_hook_supplies_the_checkpoint_without_calling_the_provider()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "hook", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, ct);
        CompactionHookRequest? captured = null;
        var provider = new ScriptedProvider(_ => new ScriptedResponse("unused"));
        using var host = CreateHost(
            store,
            provider,
            hook: request =>
            {
                captured = request;
                return new CompactionHookResult("## Objective\n- hooked summary", Usage: new TokenUsage(7, 2));
            });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var result = await host.CompactAsync(root, null, ct);

        Assert.NotNull(result);
        Assert.NotNull(captured);
        Assert.Equal(row.Id, captured.SessionId);
        Assert.Equal(root.Id, captured.AgentId);
        Assert.Equal(CompactionReason.Manual, captured.Reason);
        Assert.Equal("model", captured.Model.Model);
        Assert.Equal(15_000, captured.KeepTokens);
        Assert.Contains("sys", captured.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("hello", string.Join("\n", captured.Messages.Select(MessageText)), StringComparison.Ordinal);
        Assert.Contains("You MUST summarize", captured.Prompt, StringComparison.Ordinal);
        Assert.Empty(provider.Requests);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Completed, record.Status);
        Assert.Equal("## Objective\n- hooked summary", record.Summary);
        Assert.Equal(new TokenUsage(7, 2), record.Usage);
    }

    [Fact]
    public async Task Compaction_retry_policy_resends_a_failed_summary_request()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "retry", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("reply"), null, ct);
        var attempts = 0;
        var provider = new ScriptedProvider(request =>
        {
            if (!IsCompactionRequest(request))
            {
                return new ScriptedResponse("unused");
            }

            return Interlocked.Increment(ref attempts) == 1
                ? new ScriptedResponse(
                    string.Empty,
                    Error: new ProviderException("summary temporarily refused", retryable: false, statusCode: 400))
                : new ScriptedResponse("## Objective\n- retried summary", new TokenUsage(12, 3));
        });
        var retries = new List<CompactionRetryRequest>();
        using var host = CreateHost(
            store,
            provider,
            retry: request =>
            {
                retries.Add(request);
                return new CompactionRetryDecision(Retry: true);
            });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var result = await host.CompactAsync(root, null, ct);

        Assert.NotNull(result);
        Assert.Equal(2, attempts);
        var retry = Assert.Single(retries);
        Assert.Equal(row.Id, retry.SessionId);
        Assert.Equal(root.Id, retry.AgentId);
        Assert.Equal(CompactionReason.Manual, retry.Reason);
        Assert.Equal("model", retry.Model.Model);
        Assert.Equal("summary temporarily refused", retry.Error.Message);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Completed, record.Status);
        Assert.Equal("## Objective\n- retried summary", record.Summary);
    }

    [Fact]
    public async Task Native_compaction_hook_can_supply_the_window_without_calling_the_provider()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native hook", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("reply"), null, ct);
        var provider = new ScriptedNativeProvider(_ => throw new InvalidOperationException("provider must not run"));
        using var host = CreateNativeHost(
            store,
            provider,
            hook: _ => new CompactionHookResult(
                string.Empty,
                """[{"type":"compaction","encrypted_content":"hooked"}]""",
                new TokenUsage(5, 1)),
            credentialId: static _ => "credential-a");
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var result = await host.CompactAsync(root, null, ct);

        Assert.NotNull(result);
        Assert.Equal(0, provider.CompactCalls);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Completed, record.Status);
        Assert.Equal("""[{"type":"compaction","encrypted_content":"hooked"}]""", record.NativeJson);
        Assert.Equal("credential-a", record.CredentialId);
        Assert.Contains(
            root.History,
            static message => message.Content.OfType<NativeCompactionBlock>()
                .Any(static block => block.ItemsJson.Contains("hooked", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Native_compaction_retry_policy_resends_a_failed_window_request()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native retry", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("reply"), null, ct);
        var provider = new ScriptedNativeProvider(call => call == 1
            ? throw new ProviderException("native temporarily refused", retryable: false, statusCode: 400)
            : new NativeCompactionResult(
                """[{"type":"compaction","encrypted_content":"retried"}]""",
                IsReplacement: true,
                new TokenUsage(20, 4),
                "cmp_1"));
        var retries = new List<CompactionRetryRequest>();
        using var host = CreateNativeHost(
            store,
            provider,
            retry: request =>
            {
                retries.Add(request);
                return new CompactionRetryDecision(Retry: true);
            });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var result = await host.CompactAsync(root, null, ct);

        Assert.NotNull(result);
        Assert.Equal(2, provider.CompactCalls);
        var retry = Assert.Single(retries);
        Assert.Equal(row.Id, retry.SessionId);
        Assert.Equal(CompactionReason.Manual, retry.Reason);
        Assert.Equal("native temporarily refused", retry.Error.Message);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Completed, record.Status);
        Assert.Contains("retried", record.NativeJson!, StringComparison.Ordinal);
    }

    private static AgentHost CreateHost(
        ISessionStore store,
        ScriptedProvider provider,
        Func<CompactionHookRequest, CompactionHookResult?>? hook = null,
        Func<CompactionRetryRequest, CompactionRetryDecision?>? retry = null) =>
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
                    OutputLimit = static _ => 32_000,
                },
                CompactionHook = hook,
                CompactionRetry = retry,
            },
        });

    private static AgentHost CreateNativeHost(
        ISessionStore store,
        ScriptedNativeProvider provider,
        Func<CompactionHookRequest, CompactionHookResult?>? hook = null,
        Func<CompactionRetryRequest, CompactionRetryDecision?>? retry = null,
        Func<ModelSettings, string?>? credentialId = null) =>
        new(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("model"),
                NativeCompaction = static _ => true,
                CredentialId = credentialId,
                Compaction = new CompactionPolicy
                {
                    Auto = true,
                    Background = false,
                    KeepTokens = 15_000,
                    ContextWindow = static _ => 200_000,
                    OutputLimit = static _ => 32_000,
                },
                CompactionHook = hook,
                CompactionRetry = retry,
            },
        });

    private static bool IsCompactionRequest(ChatRequest request) =>
        request.Messages.Any(static message => message.Role == MessageRole.User
            && message.Content.OfType<TextBlock>().Any(static block =>
                block.Text.Contains("Summarize only what the user and the assistant said", StringComparison.Ordinal)));

    private static string MessageText(ChatMessage message) =>
        string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private sealed record ScriptedResponse(string Text, TokenUsage? Usage = null, Exception? Error = null);

    private sealed class ScriptedNativeProvider(Func<int, NativeCompactionResult> handler) : IChatProvider, INativeCompactionProvider
    {
        private int calls;

        public string Id => "scripted-native-hooks";

        public int CompactCalls => Volatile.Read(ref calls);

        public bool SupportsNativeCompaction(bool trigger) => !trigger;

        public Task<NativeCompactionResult> CompactNativelyAsync(
            ChatRequest request,
            bool trigger,
            Action<ChatStreamEvent>? onEvent,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(handler(Interlocked.Increment(ref calls)));
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield break;
        }
    }

    private sealed class ScriptedProvider(Func<ChatRequest, ScriptedResponse> handler) : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> requests = [];

        public string Id => "scripted-hooks";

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

            if (response.Text.Length > 0)
            {
                yield return new TextDelta(response.Text);
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(response.Text)]),
                response.Usage ?? TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
