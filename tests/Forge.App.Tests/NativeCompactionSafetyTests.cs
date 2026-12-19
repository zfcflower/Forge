using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Provider-native compaction windows are validated before they are stored or replayed, and stay scoped to the provider,
/// model and credential that produced them.
/// </summary>
public sealed class NativeCompactionSafetyTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-native-safety-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""[{"role":"user","content":"hi"}]""")]
    [InlineData("""[{"type":"message","role":"user"}]""")]
    [InlineData("""[{"type":"message","role":"user","content":[{"text":"hi"}]}]""")]
    [InlineData("""[{"type":"message","role":"user","content":"hi"}]""")]
    [InlineData("""[{"type":"compaction","encrypted_content":"enc"},{"type":"message","role":"","content":"hi"}]""")]
    public void Invalid_native_windows_are_rejected(string nativeJson)
    {
        Assert.False(SessionProjection.IsNativeWindow(nativeJson));
    }

    [Fact]
    public void Native_window_accepts_retained_messages_before_the_checkpoint()
    {
        const string nativeJson =
            """[{"type":"message","role":"user","content":[{"type":"input_text","text":"kept"}]},{"type":"compaction","encrypted_content":"enc"}]""";

        Assert.True(SessionProjection.IsNativeWindow(nativeJson));
    }

    [Fact]
    public async Task Malformed_latest_native_checkpoint_falls_back_to_the_raw_history()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "invalid native", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("before"), null, ct);
        var seq = await store.AppendCompactionAsync(
            row.Id,
            new CompactionRecord(row.Id, 0, CompactionStatus.Running, CompactionReason.Manual, string.Empty),
            ct);
        await store.UpdateCompactionAsync(
            new CompactionRecord(
                row.Id,
                seq,
                CompactionStatus.Completed,
                CompactionReason.Manual,
                string.Empty,
                Model: "model",
                At: DateTimeOffset.UtcNow)
            {
                NativeJson = """[{"type":"message","role":"user","content":"retained only"}]""",
            },
            ct);
        await store.AppendAsync(row.Id, ChatMessage.User("after"), null, ct);

        var history = await SessionHistory.LoadAsync(store, row.Id, new ModelSettings("model"), ct);

        Assert.Equal(["before", "after"], history.Select(static entry => TextOf(entry.Message)));
        Assert.DoesNotContain(history, static entry => entry.Message.Content.OfType<NativeCompactionBlock>().Any());
    }

    [Fact]
    public async Task Native_checkpoint_replays_only_for_its_recorded_credential()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "credential native", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("earlier question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("earlier answer"), null, ct);
        var provider = new NativeProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("gpt-5.4", ProviderId: "native"),
                NativeCompaction = static _ => true,
                CredentialId = static _ => "credential-a",
                Compaction = new CompactionPolicy { Auto = true, Background = false, KeepTokens = 15_000 },
            },
        });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        Assert.NotNull(await host.CompactAsync(root, null, ct));

        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal("credential-a", record.CredentialId);
        Assert.Contains("enc", record.NativeJson!, StringComparison.Ordinal);
        Assert.Contains(
            root.History,
            static entry => entry.Content.OfType<NativeCompactionBlock>()
                .Any(static block => block.ItemsJson.Contains("enc", StringComparison.Ordinal)));
        var model = new ModelSettings("gpt-5.4", ProviderId: "native");
        var matching = await SessionHistory.LoadAsync(store, row.Id, model, ct, "credential-a");
        Assert.Contains(
            matching,
            static entry => entry.Message.Content.OfType<NativeCompactionBlock>()
                .Any(static block => block.ItemsJson.Contains("enc", StringComparison.Ordinal)));
        foreach (var otherCredential in new[] { "credential-b", null })
        {
            var fallback = await SessionHistory.LoadAsync(store, row.Id, model, ct, otherCredential);
            Assert.Equal(["earlier question", "earlier answer"], fallback.Select(static entry => TextOf(entry.Message)));
            Assert.DoesNotContain(fallback, static entry => entry.Message.Content.OfType<NativeCompactionBlock>().Any());
        }
    }

    [Fact]
    public async Task Credential_change_in_a_live_session_reloads_the_raw_history_instead_of_dropping_the_window()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "live credential switch", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("earlier question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("earlier answer"), null, ct);
        var credential = "credential-a";
        var provider = new NativeProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("gpt-5.4", ProviderId: "native"),
                NativeCompaction = static _ => true,
                CredentialId = _ => credential,
                Compaction = new CompactionPolicy { Auto = true, Background = false, KeepTokens = 15_000 },
            },
        });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        Assert.NotNull(await host.CompactAsync(root, null, ct));
        credential = "credential-b";

        await Drain(host.RunAsync(root, "next question", ct));

        var request = Assert.Single(provider.StreamRequests);
        Assert.DoesNotContain(request.Messages, static message => message.Content.OfType<NativeCompactionBlock>().Any());
        Assert.Contains(request.Messages, static message => message.Content.OfType<TextBlock>().Any(static block => block.Text == "earlier question"));
        Assert.Contains(request.Messages, static message => message.Content.OfType<TextBlock>().Any(static block => block.Text == "earlier answer"));
        Assert.Contains(request.Messages, static message => message.Content.OfType<TextBlock>().Any(static block => block.Text == "next question"));
    }

    [Fact]
    public async Task Invalid_provider_native_window_fails_compaction_instead_of_committing_it()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "invalid provider window", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("answer"), null, ct);
        var provider = new NativeProvider(windowJson: "[]");
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("gpt-5.4", ProviderId: "native"),
                NativeCompaction = static _ => true,
                Compaction = new CompactionPolicy { Auto = true, Background = false, KeepTokens = 15_000 },
            },
        });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var error = await Assert.ThrowsAsync<CompactionFailedException>(() => host.CompactAsync(root, null, ct));

        Assert.Equal("Invalid native compaction window", error.Message);
        Assert.DoesNotContain(root.History, static entry => entry.Content.OfType<NativeCompactionBlock>().Any());
        Assert.Contains(root.History, static entry => entry.Content.OfType<TextBlock>().Any(static block => block.Text == "question"));
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Failed, record.Status);
        Assert.Equal("compaction.failed", record.ErrorType);
        Assert.Equal("Invalid native compaction window", record.Error);
    }

    private static string TextOf(ChatMessage message) =>
        string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private static async Task Drain(IAsyncEnumerable<AgentEvent> events)
    {
        await foreach (var _ in events)
        {
        }
    }

    private sealed class NativeProvider(string windowJson = """[{"type":"compaction","encrypted_content":"enc_1"}]""")
        : IChatProvider, INativeCompactionProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> streamRequests = [];

        public string Id => "native";

        public IReadOnlyList<ChatRequest> StreamRequests
        {
            get
            {
                lock (gate)
                {
                    return [.. streamRequests];
                }
            }
        }

        public bool SupportsNativeCompaction(bool trigger) => !trigger;

        public Task<NativeCompactionResult> CompactNativelyAsync(
            ChatRequest request,
            bool trigger,
            Action<ChatStreamEvent>? onEvent,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new NativeCompactionResult(
                windowJson,
                IsReplacement: true,
                new TokenUsage(20, 4),
                "compact_1"));
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            lock (gate)
            {
                streamRequests.Add(request);
            }

            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("answer")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
