using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Debug-only prompt-cache diagnosis: each miss names the first differing request segment, ignores small cache-block noise
/// and providers that never reported cache activity, and keeps only a bounded per-session history.
/// </summary>
public sealed class PromptCacheProbeTests
{
    private static ChatRequest Request(
        ChatMessage[]? messages = null,
        ToolDefinition[]? tools = null,
        ModelSettings? model = null,
        CacheHint? cache = null,
        string system = "sys",
        string routingKey = "root-1",
        bool includeToolImages = true) =>
        new(
            system,
            tools ?? [],
            messages ?? [ChatMessage.User("question")],
            model ?? new ModelSettings("model", ProviderId: "provider"),
            cache ?? new CacheHint(CacheSystemAndTools: true, CacheThroughMessageIndex: null, Ttl: "5m"))
        {
            CacheRoutingKey = routingKey,
            IncludeToolImages = includeToolImages,
        };

    private static PromptCacheProbe.Diagnosis? Diagnose(
        ChatRequest previous,
        ChatRequest current,
        long currentAt = 1_000,
        TokenUsage? previousUsage = null,
        TokenUsage? currentUsage = null) =>
        PromptCacheProbe.Diagnose(
            new PromptCacheProbe.Step(PromptCacheProbe.Print(previous, 0), previousUsage ?? new TokenUsage(10_000, 5)),
            new PromptCacheProbe.Step(
                PromptCacheProbe.Print(current, currentAt),
                currentUsage ?? new TokenUsage(10_000, 5)));

    [Fact]
    public void A_model_or_thinking_change_is_named_with_both_model_labels()
    {
        var previous = Request(model: new ModelSettings("model", ProviderId: "provider"));
        var current = Request(model: new ModelSettings("other", ThinkingEffort.High, ProviderId: "provider"));

        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "model-switch", "provider/model#Off→provider/other#High", null),
            Diagnose(previous, current));
    }

    [Fact]
    public void Cache_options_changes_name_every_differing_option_in_order()
    {
        var history = new[] { ChatMessage.User("one"), ChatMessage.User("two") };
        var previous = Request(
            messages: history,
            cache: new CacheHint(CacheSystemAndTools: true, CacheThroughMessageIndex: 1, Ttl: "5m"),
            routingKey: "root-1");
        var current = Request(
            messages: history,
            cache: new CacheHint(CacheSystemAndTools: false, CacheThroughMessageIndex: 0, Ttl: "1h"),
            routingKey: "root-2",
            includeToolImages: false);

        Assert.Equal(
            new PromptCacheProbe.Diagnosis(
                10_000,
                "options-changed",
                "cacheRoutingKey,cacheSystemAndTools,cacheThrough,cacheTtl,includeToolImages",
                null),
            Diagnose(previous, current));
    }

    [Fact]
    public void Tool_changes_name_added_removed_changed_and_reordered_tools()
    {
        var read = new ToolDefinition("read", "read files", "{}");
        var edit = new ToolDefinition("edit", "edit files", "{}");
        var linear = new ToolDefinition("linear", "linear issues", "{}");
        var previous = Request(tools: [read, edit]);

        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "tools-changed", "+linear -edit", null),
            Diagnose(previous, Request(tools: [read, linear])));
        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "tools-changed", "~edit", null),
            Diagnose(previous, Request(tools: [read, new ToolDefinition("edit", "edit files differently", "{}")])));
        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "tools-changed", "reordered", null),
            Diagnose(previous, Request(tools: [edit, read])));
    }

    [Fact]
    public void A_system_prompt_change_is_named_as_instructions_changed()
    {
        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "instructions-changed", "system", null),
            Diagnose(Request(system: "old system"), Request(system: "new system")));
    }

    [Fact]
    public void A_compaction_checkpoint_is_named_as_compaction()
    {
        var previous = Request(messages: [ChatMessage.User("one"), ChatMessage.Assistant("two")]);
        var textCheckpoint = Request(
            messages:
            [
                new ChatMessage(
                    MessageRole.User,
                    [new TextBlock("<conversation-checkpoint>\n<summary>done</summary>\n</conversation-checkpoint>")])
                {
                    Source = "compaction",
                },
                ChatMessage.User("three"),
            ]);

        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "compaction", "messages 2→2", null),
            Diagnose(previous, textCheckpoint));

        var nativeCheckpoint = Request(
            messages:
            [
                new ChatMessage(MessageRole.User, [new NativeCompactionBlock("openai-responses", "[]")]),
            ]);
        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "compaction", "messages 2→1", null),
            Diagnose(previous, nativeCheckpoint));

        var spoofed = Request(
            messages:
            [
                ChatMessage.User("<conversation-checkpoint>\n<summary>not a checkpoint</summary>\n</conversation-checkpoint>"),
            ]);
        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "history-rewritten", "messages[0] user edited", null),
            Diagnose(previous, spoofed));
    }

    [Fact]
    public void History_rewrites_name_the_first_changed_message_role_and_why()
    {
        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "history-rewritten", "messages[1] user truncated", null),
            Diagnose(
                Request(messages: [ChatMessage.User("one"), ChatMessage.User("two")]),
                Request(messages: [ChatMessage.User("one")])));

        var withImage = new ChatMessage(MessageRole.User, [new TextBlock("look"), new ImageBlock("image/png", "AAAA")]);
        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "history-rewritten", "messages[0] user media-removed", null),
            Diagnose(Request(messages: [withImage]), Request(messages: [ChatMessage.User("look")])));

        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "history-rewritten", "messages[0] tool replaced", null),
            Diagnose(
                Request(messages: [new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "ok")])]),
                Request(messages: [new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c2", "ok")])])));

        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "history-rewritten", "messages[0] user edited", null),
            Diagnose(Request(messages: [ChatMessage.User("old")]), Request(messages: [ChatMessage.User("new")])));
    }

    [Fact]
    public void Misses_at_or_below_1024_tokens_are_ignored_and_misses_above_are_reported()
    {
        var request = Request();
        Assert.Null(Diagnose(
            request,
            request,
            previousUsage: new TokenUsage(2_048, 1),
            currentUsage: new TokenUsage(2_048, 1, CacheReadTokens: 1_024)));
        Assert.Equal(
            new PromptCacheProbe.Diagnosis(1_025, "provider-eviction", null, null),
            Diagnose(
                request,
                request,
                previousUsage: new TokenUsage(2_048, 1),
                currentUsage: new TokenUsage(2_048, 1, CacheReadTokens: 1_023)));
    }

    [Fact]
    public void An_idle_gap_uses_the_previous_requests_ttl()
    {
        var fiveMinutes = new CacheHint(CacheSystemAndTools: true, Ttl: "5m");
        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "idle-ttl", null, "7m12s"),
            Diagnose(Request(cache: fiveMinutes), Request(cache: fiveMinutes), currentAt: 432_000));

        var oneHour = new CacheHint(CacheSystemAndTools: true, Ttl: "1h");
        Assert.Equal(
            new PromptCacheProbe.Diagnosis(10_000, "provider-eviction", null, null),
            Diagnose(Request(cache: oneHour), Request(cache: oneHour), currentAt: 432_000));
    }

    [Fact]
    public void Tracker_idle_diagnosis_uses_the_provider_reported_ttl()
    {
        var clock = new ManualClock();
        var tracker = new PromptCacheProbe.Tracker(clock);
        var request = Request(cache: new CacheHint(CacheSystemAndTools: true, Ttl: "1h"));

        var first = tracker.Observe("session-ttl", request);
        Assert.Null(tracker.Settle(first, new TokenUsage(10_000, 1, 0, 10_000), cacheTtl: "5m"));

        clock.Advance(TimeSpan.FromMinutes(7).Add(TimeSpan.FromSeconds(12)));
        var second = tracker.Observe("session-ttl", request);
        Assert.Equal(
            new PromptCacheProbe.Miss(
                "session-ttl",
                2,
                "provider/model#Off",
                10_000,
                0,
                0,
                "idle-ttl",
                null,
                "7m12s"),
            Assert.IsType<PromptCacheProbe.Miss>(tracker.Settle(second, new TokenUsage(10_000, 1))));
    }

    [Fact]
    public void Appending_history_is_not_a_change_and_a_full_cache_read_is_quiet()
    {
        var previous = Request(
            messages: [ChatMessage.User("one"), ChatMessage.Assistant("two")],
            cache: new CacheHint(CacheSystemAndTools: true, CacheThroughMessageIndex: 1, Ttl: "5m"));
        var appended = Request(
            messages: [ChatMessage.User("one"), ChatMessage.Assistant("two"), ChatMessage.User("three")],
            cache: new CacheHint(CacheSystemAndTools: true, CacheThroughMessageIndex: 2, Ttl: "5m"));

        Assert.Null(PromptCacheProbe.FirstChange(PromptCacheProbe.Print(previous, 0), PromptCacheProbe.Print(appended, 1_000)));
        Assert.Null(Diagnose(
            previous,
            appended,
            previousUsage: new TokenUsage(10_000, 5),
            currentUsage: new TokenUsage(10_000, 5, CacheReadTokens: 10_000)));
        Assert.Null(Diagnose(
            previous,
            appended,
            previousUsage: new TokenUsage(10_000, 5),
            currentUsage: new TokenUsage(10_000, 5, CacheReadTokens: 10_001)));
    }

    [Fact]
    public void Inline_media_is_hashed_by_type_and_size_not_by_its_base64_content()
    {
        static ChatRequest WithImage(string data, string mediaType = "image/png") =>
            Request(messages:
            [
                new ChatMessage(
                    MessageRole.User,
                    [new TextBlock("look"), new ImageBlock(mediaType, data)]),
            ]);

        static ChatRequest WithFile(string data, string mediaType = "application/pdf") =>
            Request(messages:
            [
                new ChatMessage(
                    MessageRole.User,
                    [new TextBlock("doc"), new FileBlock(mediaType, data)]),
            ]);

        var first = PromptCacheProbe.Print(WithImage(new string('A', 16)), 0);
        var sameShape = PromptCacheProbe.Print(WithImage(new string('B', 16)), 0);
        var longer = PromptCacheProbe.Print(WithImage(new string('A', 17)), 0);
        var otherType = PromptCacheProbe.Print(WithImage(new string('A', 16), "image/jpeg"), 0);

        Assert.Equal(1, first.Messages[0].Media);
        Assert.Equal(first.Messages[0].Hash, sameShape.Messages[0].Hash);
        Assert.NotEqual(first.Messages[0].Hash, longer.Messages[0].Hash);
        Assert.NotEqual(first.Messages[0].Hash, otherType.Messages[0].Hash);

        var file = PromptCacheProbe.Print(WithFile(new string('A', 16)), 0);
        var sameFile = PromptCacheProbe.Print(WithFile(new string('B', 16)), 0);
        var largerFile = PromptCacheProbe.Print(WithFile(new string('A', 17)), 0);
        Assert.Equal(1, file.Messages[0].Media);
        Assert.Equal(file.Messages[0].Hash, sameFile.Messages[0].Hash);
        Assert.NotEqual(file.Messages[0].Hash, largerFile.Messages[0].Hash);

        var nested = PromptCacheProbe.Print(
            Request(messages:
            [
                new ChatMessage(
                    MessageRole.Tool,
                    [new ToolResultBlock("c1", [new TextBlock("out"), new ImageBlock("image/png", "AAAA"), new FileBlock("application/pdf", "AAAA")])]),
            ]),
            0);
        Assert.Equal(2, nested.Messages[0].Media);
    }

    [Fact]
    public void An_implicit_cache_first_hit_is_not_reported_until_a_step_showed_cache_activity()
    {
        var tracker = new PromptCacheProbe.Tracker();
        var request = Request();

        var first = tracker.Observe("session-implicit", request);
        Assert.Null(tracker.Settle(first, new TokenUsage(10_000, 2)));

        var second = tracker.Observe("session-implicit", request);
        Assert.Null(tracker.Settle(second, new TokenUsage(10_000, 2, CacheReadTokens: 4_000)));

        var third = tracker.Observe("session-implicit", request);
        Assert.Equal(
            new PromptCacheProbe.Miss(
                "session-implicit",
                3,
                "provider/model#Off",
                10_000,
                0,
                0,
                "provider-eviction",
                null,
                null),
            Assert.IsType<PromptCacheProbe.Miss>(tracker.Settle(third, new TokenUsage(10_000, 2))));

        // A step with no cache activity of its own is not a baseline for reporting the next step's miss.
        var fourth = tracker.Observe("session-implicit", request);
        Assert.Null(tracker.Settle(fourth, new TokenUsage(10_000, 2)));
    }

    [Fact]
    public void A_step_without_reported_usage_is_not_a_miss_and_ends_the_cached_baseline()
    {
        var tracker = new PromptCacheProbe.Tracker();
        var request = Request();
        var first = tracker.Observe("session-usage", request);
        Assert.Null(tracker.Settle(first, new TokenUsage(10_000, 1, 0, 10_000)));

        var missing = tracker.Observe("session-usage", request);
        Assert.Null(tracker.Settle(missing, TokenUsage.Empty));

        var after = tracker.Observe("session-usage", request);
        Assert.Null(tracker.Settle(after, new TokenUsage(10_000, 1)));
    }

    [Fact]
    public void The_tracker_keeps_only_the_most_recently_used_sessions()
    {
        var tracker = new PromptCacheProbe.Tracker();
        var request = Request();
        var cachedUsage = new TokenUsage(10_000, 1, 0, 10_000);
        for (var index = 0; index < PromptCacheProbe.MaxSessions; index++)
        {
            var pending = tracker.Observe("s" + index, request);
            Assert.Null(tracker.Settle(pending, cachedUsage));
        }

        // Touching s0 makes s1 the least recently used session; the next new session must evict s1, not s0.
        _ = tracker.Observe("s0", request);
        var extra = tracker.Observe("s" + PromptCacheProbe.MaxSessions, request);
        Assert.Null(tracker.Settle(extra, cachedUsage));
        Assert.Equal(PromptCacheProbe.MaxSessions, tracker.Count);

        var retained = tracker.Observe("s0", request);
        Assert.Equal(
            2,
            Assert.IsType<PromptCacheProbe.Miss>(tracker.Settle(retained, new TokenUsage(10_000, 1))).Step);

        var evicted = tracker.Observe("s1", request);
        Assert.Null(tracker.Settle(evicted, cachedUsage));
        Assert.Equal(PromptCacheProbe.MaxSessions, tracker.Count);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
