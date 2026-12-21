using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Providers;

namespace Forge.Bench;

/// <summary>
/// The OpenCode-shaped compaction paths a turn pays for: the ceiling arithmetic before every request, the token
/// estimate behind the context reading, and the recent-text rendering and transcript flattening run by a compaction.
/// Run with <c>--filter compaction</c>.
/// </summary>
internal static class CompactionScenarios
{
    private const int HistoryMessages = 400;
    private const int MessageChars = 10_000;

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        _ = fixtures;
        yield return Ceiling();
        yield return Wire();
        yield return Estimate("compaction.estimate.history", HistoryMessages, warmup: 20, iterations: 200, "the whole history on the cold path");
        yield return Estimate("compaction.estimate.appended", 20, warmup: 500, iterations: 20_000, "the appended tail on the steady-state path");
        yield return ShapedEstimate();
        yield return RecentText();
        yield return Flatten();
        yield return CacheProbeOff();
        yield return CacheProbeOn();
    }

    /// <summary>The per-request gate when debug logging is off: one IsEnabled check, no fingerprinting or allocation.</summary>
    private static BenchScenario CacheProbeOff()
    {
        var disabled = Task.FromResult(new OpResult(Items: 1, Signature: 0, Observation: "debug off"));
        return new BenchScenario(
            "compaction.cache-probe.off",
            "compaction",
            Heavy: false,
            token => Task.FromResult(new BenchCase
            {
                Warmup = 10_000,
                Iterations = 1_000_000,
                Note = "one cache-probe logger IsEnabled(Debug) gate per request; no fingerprint is computed",
                Run = _ => PromptCacheProbe.IsEnabled
                    ? Task.FromResult(new OpResult(Items: 1, Signature: 1, Observation: "debug on"))
                    : disabled,
                Check = comparison => comparison.Implementation.Signature == 0
                    && comparison.Implementation.AllocatedBytesPerOp == 0
                        ? new Verdict("the disabled cache probe allocates nothing", "0 B/op", true)
                        : new Verdict(
                            "the disabled cache probe allocates nothing",
                            $"signature={comparison.Implementation.Signature} alloc={comparison.Implementation.AllocatedBytesPerOp} B/op",
                            false),
            }));
    }

    /// <summary>Fingerprinting a realistic old session on the debug-enabled path: 200 messages, 400 KB text, 512 KB image, 20 tools.</summary>
    private static BenchScenario CacheProbeOn()
    {
        var text = new string('x', 2_000);
        var tools = new ToolDefinition[20];
        for (var index = 0; index < tools.Length; index++)
        {
            tools[index] = new ToolDefinition(
                "tool_" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "description " + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}}}");
        }

        var messages = new List<ChatMessage>(200);
        for (var index = 0; index < 200; index++)
        {
            if (index == 0)
            {
                messages.Add(new ChatMessage(
                    MessageRole.User,
                    [new TextBlock(text), new ImageBlock("image/png", new string('A', 512 * 1024))]));
            }
            else
            {
                messages.Add(index % 2 == 0 ? ChatMessage.User(text) : ChatMessage.Assistant(text));
            }
        }

        var request = new ChatRequest(
            new string('s', 8_000),
            tools,
            messages,
            new ModelSettings("claude-sonnet-5", ThinkingEffort.High),
            new CacheHint(CacheSystemAndTools: true, CacheThroughMessageIndex: messages.Count - 1, Ttl: "1h"))
        {
            CacheRoutingKey = "root-session",
            SessionId = "bench-session",
        };
        const int expected = 220;

        return new BenchScenario(
            "compaction.cache-probe.on",
            "compaction",
            Heavy: false,
            token => Task.FromResult(new BenchCase
            {
                Warmup = 5,
                Iterations = 40,
                Note = "only PromptCacheProbe.Print fingerprint computation (200 messages x 2000 chars + 512 KiB image + 8 KiB system + 20 tools); excludes Tracker.Observe lock/LRU update and log write",
                Run = _ =>
                {
                    var print = PromptCacheProbe.Print(request, 1_000);
                    return Task.FromResult(new OpResult(
                        Items: messages.Count,
                        Signature: print.Messages.Length + print.Tools.Length,
                        Observation: $"messages={print.Messages.Length} tools={print.Tools.Length}"));
                },
                Check = comparison => comparison.Implementation.Signature == expected
                    ? new Verdict("the cache probe fingerprints every message and tool", $"{expected} items", true)
                    : new Verdict(
                        "the cache probe fingerprints every message and tool",
                        $"signature={comparison.Implementation.Signature}",
                        false),
            }));
    }

    /// <summary>The ceiling arithmetic: window and buffer in, no allocation, called before every model request.</summary>
    private static BenchScenario Ceiling()
    {
        var answers = new[]
        {
            CompactionPolicy.Ceiling(200_000, buffer: null),
            CompactionPolicy.Ceiling(1_000_000, new CompactionBuffer { Percent = 20 }),
            CompactionPolicy.Ceiling(1_000_000, new CompactionBuffer { Tokens = 24_000 }),
            CompactionPolicy.Ceiling(null, buffer: null),
        };
        var results = new Task<OpResult>[answers.Length];
        for (var index = 0; index < answers.Length; index++)
        {
            results[index] = Task.FromResult(new OpResult(Items: 1, Signature: (int)Math.Min(int.MaxValue, answers[index])));
        }

        var step = 0L;
        return new BenchScenario(
            "compaction.ceiling",
            "compaction",
            Heavy: false,
            token => Task.FromResult(new BenchCase
            {
                Warmup = 10_000,
                Iterations = 1_000_000,
                Note = "one calculateCeiling per model request; four window/buffer shapes cycled",
                Run = token =>
                {
                    var shape = (int)(step++ % 4);
                    _ = shape switch
                    {
                        0 => CompactionPolicy.Ceiling(200_000, buffer: null),
                        1 => CompactionPolicy.Ceiling(1_000_000, new CompactionBuffer { Percent = 20 }),
                        2 => CompactionPolicy.Ceiling(1_000_000, new CompactionBuffer { Tokens = 24_000 }),
                        _ => CompactionPolicy.Ceiling(null, buffer: null),
                    };
                    return results[shape];
                },
                Check = comparison => comparison.Implementation.AllocatedBytesPerOp == 0
                    ? new Verdict("Ceiling() allocates nothing", "0 B/op", true)
                    : new Verdict("Ceiling() allocates nothing", $"{comparison.Implementation.AllocatedBytesPerOp} B/op", false),
            }));
    }

    /// <summary>The wire output cap used by the compaction request's provider adapter.</summary>
    private static BenchScenario Wire()
    {
        var heavy = new ModelSettings("claude", ThinkingEffort.High, null);
        var done = Task.FromResult(new OpResult(Items: 1, Signature: OutputCeiling.Wire(heavy)));
        return new BenchScenario(
            "compaction.wire",
            "compaction",
            Heavy: false,
            token => Task.FromResult(new BenchCase
            {
                Warmup = 10_000,
                Iterations = 1_000_000,
                Note = "one OutputCeiling.Wire() per request (policy resolver and Anthropic body); 24 576-token thinking budget",
                Run = token =>
                {
                    _ = OutputCeiling.Wire(heavy);
                    return done;
                },
                Check = comparison => comparison.Implementation.AllocatedBytesPerOp == 0
                    ? new Verdict("Wire() allocates nothing", "0 B/op", true)
                    : new Verdict("Wire() allocates nothing", $"{comparison.Implementation.AllocatedBytesPerOp} B/op", false),
            }));
    }

    /// <summary>One block-by-block token estimate over <paramref name="messages"/> messages.</summary>
    private static BenchScenario Estimate(string name, int messages, int warmup, int iterations, string note)
    {
        var history = Messages(messages);
        return new BenchScenario(
            name,
            "compaction",
            Heavy: false,
            token => Task.FromResult(new BenchCase
            {
                Warmup = warmup,
                Iterations = iterations,
                Note = $"{messages} messages \u00d7 {MessageChars} chars = {messages * (MessageChars / 4)} tokens; {note}",
                Run = token =>
                {
                    var estimate = CompactionTokens.EstimateRequest("You are Forge.", [], history);
                    return Task.FromResult(new OpResult(Items: messages, Signature: estimate));
                },
                Check = comparison => comparison.Implementation.Signature > 0
                    ? new Verdict("the estimate is computed", $"{comparison.Implementation.Signature} tokens", true)
                    : new Verdict("the estimate is computed", "0 tokens", false),
            }));
    }

    /// <summary>
    /// The per-request prompt estimate as the loop now computes it: while summing the history it checks each message for
    /// media that needs shaping, falling back to one shaping pass only when present. The baseline is the previous path that
    /// summed without the check. Text-only messages make the two signatures identical.
    /// </summary>
    private static BenchScenario ShapedEstimate()
    {
        var messages = Messages(HistoryMessages);
        const string system = "You are Forge.";
        return new BenchScenario(
            "compaction.estimate.shaped",
            "compaction",
            Heavy: false,
            token => Task.FromResult(new BenchCase
            {
                Warmup = 20,
                Iterations = 200,
                Note = $"{HistoryMessages} text messages: one pass summing the estimate with the media-presence check, vs the same pass without it",
                Run = token =>
                {
                    long total = CompactionTokens.Count(system);
                    foreach (var message in messages)
                    {
                        total += CompactionTokens.EstimateMessage(message, out var needsShaping);
                        if (needsShaping)
                        {
                            var shaped = ProviderRequestShaper.Shape([message], ModelInputs.Text, wireCarries: null, includeToolImages: true);
                            foreach (var item in shaped)
                            {
                                total += CompactionTokens.EstimateMessage(item);
                            }
                        }
                    }

                    return Task.FromResult(new OpResult(
                        Items: messages.Count,
                        Signature: (int)Math.Min(int.MaxValue, total)));
                },
                Baseline = token =>
                {
                    long total = CompactionTokens.Count(system);
                    foreach (var message in messages)
                    {
                        total += CompactionTokens.EstimateMessage(message);
                    }

                    return Task.FromResult(new OpResult(
                        Items: messages.Count,
                        Signature: (int)Math.Min(int.MaxValue, total)));
                },
                BaselineName = "per-message estimate without the media-presence check",
                Check = comparison => comparison.Baseline is { } baseline
                    && comparison.Implementation.Signature == baseline.Signature
                    && baseline.Signature > 0
                        ? new Verdict("shaped and unshaped estimates agree", $"{comparison.Implementation.Signature} tokens", true)
                        : new Verdict("shaped and unshaped estimates agree", "signature mismatch", false),
            }));
    }

    /// <summary>Rendering the recent tail of a conversation into its serialized text form.</summary>
    private static BenchScenario RecentText()
    {
        var messages = Messages(HistoryMessages);
        return new BenchScenario(
            "compaction.recent-text",
            "compaction",
            Heavy: true,
            token => Task.FromResult(new BenchCase
            {
                Warmup = 5,
                Iterations = 50,
                Note = "400 messages rendered to recent-context text (tool outputs truncated to 1250 chars)",
                Run = token =>
                {
                    long chars = 0;
                    foreach (var message in messages)
                    {
                        chars += SessionRecentText.MessageToText(message).Length;
                    }

                    return Task.FromResult(new OpResult(Items: messages.Count, Signature: (int)Math.Min(int.MaxValue, chars)));
                },
                Check = comparison => comparison.Implementation.Signature > 0
                    ? new Verdict("recent text rendered", $"{comparison.Implementation.Signature} chars", true)
                    : new Verdict("recent text rendered", "0 chars", false),
            }));
    }

    /// <summary>Flattening a large assistant/tool exchange at each transcript shortening level.</summary>
    private static BenchScenario Flatten()
    {
        var toolText = new string('x', 8_000);
        var call = new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "read", "{\"path\":\"a\"}")]);
        var result = new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", toolText)]);
        return new BenchScenario(
            "compaction.flatten",
            "compaction",
            Heavy: false,
            token => Task.FromResult(new BenchCase
            {
                Warmup = 50,
                Iterations = 2_000,
                Note = "one 8k-character tool exchange flattened at whole/clipped/removed/user-only levels",
                Run = token =>
                {
                    long length = 0;
                    foreach (var level in CompactionTokens.Transcript.Levels)
                    {
                        length += CompactionTokens.FlattenMessage(call, level).Length;
                        length += CompactionTokens.FlattenMessage(result, level).Length;
                    }

                    return Task.FromResult(new OpResult(Items: 2, Signature: (int)Math.Min(int.MaxValue, length)));
                },
                Check = comparison => comparison.Implementation.Signature > 0
                    ? new Verdict("flattened output shortened", $"{comparison.Implementation.Signature} chars", true)
                    : new Verdict("flattened output shortened", "0 chars", false),
            }));
    }

    /// <summary>Messages of roughly <see cref="MessageChars"/> characters each, alternating user and assistant.</summary>
    private static List<ChatMessage> Messages(int count)
    {
        var text = new string('x', MessageChars);
        var messages = new List<ChatMessage>(count);
        for (var index = 0; index < count; index++)
        {
            messages.Add(index % 2 == 0 ? ChatMessage.User(text) : ChatMessage.Assistant(text));
        }

        return messages;
    }
}
