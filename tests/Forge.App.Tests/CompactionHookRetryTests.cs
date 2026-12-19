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
        Assert.True(captured.MaxTokens > 0);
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
    public async Task Compaction_hook_can_rewrite_the_request_before_it_is_sent()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "hook edit", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, ct);
        var provider = new ScriptedProvider(request => IsCompactionRequest(request)
            ? new ScriptedResponse("## Objective\n- edited summary")
            : new ScriptedResponse("unused"));
        using var host = CreateHost(
            store,
            provider,
            hook: request =>
            {
                request.SystemPrompt = "hooked system";
                request.Tools = [];
                request.MaxTokens = 1_234;
                request.Messages = [.. request.Messages, ChatMessage.User("hooked context")];
                return null;
            });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        Assert.NotNull(await host.CompactAsync(root, null, ct));

        var request = Assert.Single(provider.Requests, IsCompactionRequest);
        Assert.Equal("hooked system", request.SystemPrompt);
        Assert.Empty(request.Tools);
        Assert.Equal(1_234, request.Model.MaxOutputTokens);
        Assert.Contains(request.Messages, static message => MessageText(message) == "hooked context");
        Assert.Equal(
            CompactionPrompts.Build(false),
            MessageText(request.Messages[^1]));
    }

    [Fact]
    public async Task Compaction_hook_result_can_override_the_kept_tail_and_carry_metadata()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "hook metadata", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("one"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.User("two"), null, ct);
        const string metadata = """{"custom":"hook","subagents":[]}""";
        using var host = CreateHost(
            store,
            new ScriptedProvider(_ => new ScriptedResponse("unused")),
            hook: _ => new CompactionHookResult(
                "## Objective\n- hooked summary",
                MetadataJson: metadata,
                KeepSeq: 1));
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        Assert.NotNull(await host.CompactAsync(root, null, ct));

        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(1, record.KeepSeq);
        Assert.Equal(metadata, record.MetadataJson);
        var checkpoint = Assert.Single(root.History);
        Assert.Contains("[User]: one", MessageText(checkpoint), StringComparison.Ordinal);
        Assert.Contains("[User]: two", MessageText(checkpoint), StringComparison.Ordinal);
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
                new TokenUsage(5, 1),
                MetadataJson: """{"custom":"native-hook"}"""),
            credentialId: static _ => "credential-a");
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var result = await host.CompactAsync(root, null, ct);

        Assert.NotNull(result);
        Assert.Equal(0, provider.CompactCalls);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Completed, record.Status);
        Assert.Equal("""[{"type":"compaction","encrypted_content":"hooked"}]""", record.NativeJson);
        Assert.Equal("""{"custom":"native-hook"}""", record.MetadataJson);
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

    [Fact]
    public async Task Compaction_retry_policy_retries_retryable_failures_ten_times_with_opencode_backoff()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "retry ladder", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("reply"), null, ct);
        var attempts = 0;
        var provider = new ScriptedProvider(request =>
        {
            if (!IsCompactionRequest(request))
            {
                return new ScriptedResponse("unused");
            }

            return Interlocked.Increment(ref attempts) == 11
                ? new ScriptedResponse("## Objective\n- final summary")
                : new ScriptedResponse(
                    string.Empty,
                    Error: new ProviderException("temporarily unavailable", retryable: true, statusCode: 503));
        });
        var retries = new List<CompactionRetryRequest>();
        using var host = CreateHost(
            store,
            provider,
            retry: request =>
            {
                retries.Add(request);
                return new CompactionRetryDecision(Retry: true, Delay: TimeSpan.Zero);
            });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        Assert.NotNull(await host.CompactAsync(root, null, ct));

        Assert.Equal(11, attempts);
        Assert.Equal(10, retries.Count);
        Assert.Equal(Enumerable.Range(2, 10), retries.Select(static request => request.Attempt));
        Assert.All(retries, static request => Assert.True(request.Retryable));
        Assert.InRange(retries[0].ProposedDelay, TimeSpan.FromMilliseconds(1_600), TimeSpan.FromMilliseconds(2_400));
        Assert.InRange(retries[1].ProposedDelay, TimeSpan.FromMilliseconds(3_200), TimeSpan.FromMilliseconds(4_800));
        Assert.InRange(retries[2].ProposedDelay, TimeSpan.FromMilliseconds(6_400), TimeSpan.FromMilliseconds(9_600));
        Assert.All(retries.Skip(3), static request =>
            Assert.InRange(request.ProposedDelay, TimeSpan.FromMilliseconds(8_000), TimeSpan.FromMilliseconds(12_000)));
    }

    [Theory]
    [InlineData(10, 503, 10)]
    [InlineData(3_600, 503, 900)]
    [InlineData(3_600, 429, 2)]
    public async Task Compaction_retry_policy_honours_retry_after_up_to_fifteen_minutes(int retryAfterSeconds, int statusCode, int expectedSeconds)
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, $"retry after {retryAfterSeconds} {statusCode}", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, ct);
        var failure = new ProviderException("slow down", retryable: true, statusCode: statusCode);
        failure.Data[Forge.Core.Providers.ProviderErrors.RetryAfterKey] = TimeSpan.FromSeconds(retryAfterSeconds);
        var provider = new ScriptedProvider(request =>
            IsCompactionRequest(request)
                ? new ScriptedResponse(string.Empty, Error: failure)
                : new ScriptedResponse("unused"));
        CompactionRetryRequest? retry = null;
        using var host = CreateHost(
            store,
            provider,
            retry: request =>
            {
                retry = request;
                return new CompactionRetryDecision(Retry: false);
            });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        await Assert.ThrowsAsync<CompactionFailedException>(() => host.CompactAsync(root, null, ct));

        Assert.NotNull(retry);
        if (expectedSeconds == 2)
        {
            Assert.InRange(retry.ProposedDelay, TimeSpan.FromMilliseconds(1_600), TimeSpan.FromMilliseconds(2_400));
            Assert.False(retry.Retryable);
        }
        else
        {
            Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), retry.ProposedDelay);
            Assert.True(retry.Retryable);
        }
    }

    [Fact]
    public async Task Compaction_retry_policy_bounds_timeout_retries_and_never_retries_certificate_failures()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "timeout retry", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, ct);
        var attempts = 0;
        var provider = new ScriptedProvider(request =>
        {
            if (!IsCompactionRequest(request))
            {
                return new ScriptedResponse("unused");
            }

            Interlocked.Increment(ref attempts);
            return new ScriptedResponse(
                string.Empty,
                Error: new ProviderException("request timed out", retryable: true));
        });
        var retries = new List<CompactionRetryRequest>();
        using var host = CreateHost(
            store,
            provider,
            retry: request =>
            {
                retries.Add(request);
                return request.Retryable
                    ? new CompactionRetryDecision(Retry: true, Delay: TimeSpan.Zero)
                    : new CompactionRetryDecision(Retry: false);
            });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        await Assert.ThrowsAsync<CompactionFailedException>(() => host.CompactAsync(root, null, ct));

        Assert.Equal(4, attempts);
        Assert.Equal([true, true, true, false], retries.Select(static request => request.Retryable));

        var certificateAttempts = 0;
        var certificateRetries = 0;
        var certificateProvider = new ScriptedProvider(request =>
        {
            if (!IsCompactionRequest(request))
            {
                return new ScriptedResponse("unused");
            }

            Interlocked.Increment(ref certificateAttempts);
            return new ScriptedResponse(
                string.Empty,
                Error: new ProviderException(
                    "TLS handshake failed: certificate verify failed",
                    retryable: true,
                    inner: new System.Security.Authentication.AuthenticationException("certificate verify failed")));
        });
        using var certificateHost = CreateHost(
            store,
            certificateProvider,
            retry: _ =>
            {
                Interlocked.Increment(ref certificateRetries);
                return new CompactionRetryDecision(Retry: true, Delay: TimeSpan.Zero);
            });
        var certificateRoot = await certificateHost.ResumeRootAsync(row.Id, directory, ct);

        await Assert.ThrowsAsync<CompactionFailedException>(() => certificateHost.CompactAsync(certificateRoot, null, ct));

        Assert.Equal(1, certificateAttempts);
        Assert.Equal(0, certificateRetries);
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
