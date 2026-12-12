using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The loop's circuit breaker: a turn has no request cap, so a run that keeps asking the same question is told so once and
/// then ends with what it produced instead of running on. Each case drives the real loop through a scripted provider, so the assertions
/// are about turns, tool executions and the text the run hands back — not about the predicate in isolation.
/// </summary>
public sealed class AgentLoopNoEvidenceStopTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-no-evidence-");

    public void Dispose() => TempDirectories.Delete(workspace);

    /// <summary>A stand-in for a read-only search tool: counts executions and answers with the text the real one answers.</summary>
    private sealed class ProbeTool(string name, string answer) : ITool
    {
        public int Calls { get; private set; }

        public ToolDefinition Definition { get; } = new(name, "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromResult(new ToolResult(answer));
        }
    }

    /// <summary>
    /// Answers turn <c>n</c> with the message the script builds, the way a provider does: text first, then the end. Past
    /// <see cref="MaxRequests"/> it answers instead: a turn has no request cap, so a loop the breaker missed shows up as a
    /// wrong count rather than a test that never ends.
    /// </summary>
    private sealed class ScriptedProvider(Func<int, ChatMessage> script, int maxRequests = 20) : IChatProvider
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public List<ChatRequest> Requests { get; } = [];

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            var index = Interlocked.Increment(ref calls);
            var message = index > maxRequests ? Says("ran away") : script(index);
            foreach (var block in message.Content)
            {
                if (block is TextBlock text)
                {
                    yield return new TextDelta(text.Text);
                }
            }

            yield return new MessageCompleted(message, TokenUsage.Empty, StopReason.ToolUse);
        }
    }

    private static ChatMessage CallsTool(params ToolCallBlock[] calls) => new(MessageRole.Assistant, calls);

    private static ChatMessage Says(string text) => new(MessageRole.Assistant, [new TextBlock(text)]);

    private async Task<(ScriptedProvider Provider, List<AgentEvent> Events)> RunAsync(
        ScriptedProvider provider,
        IEnumerable<ITool> tools,
        int noEvidenceTurnLimit,
        TimeProvider? clock = null)
    {
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = tools,
            Layers = new PromptLayers("sys", null, null),
            Options = new AgentOptions { NoEvidenceTurnLimit = noEvidenceTurnLimit, CacheTtlClock = clock ?? TimeProvider.System },
        });
        var root = host.CreateRoot("session-no-evidence", workspace);

        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "find it"))
        {
            events.Add(evt);
        }

        return (provider, events);
    }

    [Fact]
    public async Task Empty_searches_reaching_the_limit_are_flagged_to_the_model_once_and_one_more_ends_the_run()
    {
        var search = new ProbeTool("grep", "no matches\nscanned 1 file(s)");
        var provider = new ScriptedProvider(index =>
            CallsTool(new ToolCallBlock($"c{index}", "grep", $$"""{"pattern":"codemodel{{index}}"}""")));

        var (_, events) = await RunAsync(provider, [search], noEvidenceTurnLimit: 3);

        Assert.Equal(4, provider.Calls);
        Assert.Equal(4, search.Calls);
        // The third empty batch carries the note inside its own result - the model reads it on the next request; the earlier
        // results stay as the tool wrote them.
        Assert.Equal(
            "no matches\nscanned 1 file(s)\n<system-reminder>the last 3 steps brought nothing new - searches that matched nothing, or calls "
            + "repeating earlier ones with the same results. Change the approach, or answer with what you have: one more step like "
            + "these ends the turn.</system-reminder>",
            LastToolResult(provider.Requests[3]));
        Assert.Equal("no matches\nscanned 1 file(s)", LastToolResult(provider.Requests[2]));
        Assert.Single(events.OfType<AgentTurnCompleted>());
        var text = string.Concat(events.OfType<AgentTextDelta>().Select(delta => delta.Text));
        Assert.Contains("stopped: 4 consecutive steps brought no new evidence", text, StringComparison.Ordinal);
        Assert.Empty(events.OfType<AgentFailed>());
    }

    private static readonly DateTimeOffset StartedAt = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_single_turn_is_reminded_after_ten_minutes_whatever_the_agent_kind()
    {
        // A read-only agent (no write tool) is reminded too: the clock, not the tool set, is what this guard watches.
        var clock = new ManualClock(StartedAt);
        var grep = new ProbeTool("grep", "src/a.cs:1: x");
        var provider = new ScriptedProvider(
            index =>
            {
                if (index == 2)
                {
                    clock.Advance(TimeSpan.FromMinutes(10));
                }

                return index <= 3
                    ? CallsTool(new ToolCallBlock($"c{index}", "grep", $$"""{"pattern":"v{{index}}"}"""))
                    : Says("done");
            },
            maxRequests: 40);

        var (_, events) = await RunAsync(provider, [grep], noEvidenceTurnLimit: 0, clock);

        Assert.DoesNotContain("single-turn session", LastToolResult(provider.Requests[1]), StringComparison.Ordinal);
        Assert.Equal(
            "src/a.cs:1: x\n<system-reminder>you have been working in this single-turn session for over 10 minutes. Stay on the task's "
            + "main line; do not drift into unrelated work</system-reminder>",
            LastToolResult(provider.Requests[2]));
        Assert.Empty(events.OfType<AgentFailed>());
    }

    [Fact]
    public async Task Reminders_are_ten_minutes_apart_and_name_the_elapsed_minutes()
    {
        var clock = new ManualClock(StartedAt);
        var grep = new ProbeTool("grep", "src/a.cs:1: x");
        var provider = new ScriptedProvider(
            index =>
            {
                if (index == 2)
                {
                    clock.Advance(TimeSpan.FromMinutes(10));
                }

                if (index == 3)
                {
                    clock.Advance(TimeSpan.FromMinutes(9));
                }

                if (index == 4)
                {
                    clock.Advance(TimeSpan.FromMinutes(11));
                }

                return index <= 4
                    ? CallsTool(new ToolCallBlock($"c{index}", "grep", $$"""{"pattern":"n{{index}}"}"""))
                    : Says("done");
            },
            maxRequests: 40);

        var (_, _) = await RunAsync(provider, [grep], noEvidenceTurnLimit: 0, clock);

        // Request 3 carries batch 2 (10 min), request 4 batch 3 (19 min, too soon), request 5 batch 4 (30 min).
        Assert.Contains("over 10 minutes", LastToolResult(provider.Requests[2]), StringComparison.Ordinal);
        Assert.DoesNotContain("single-turn session", LastToolResult(provider.Requests[3]), StringComparison.Ordinal);
        Assert.Contains("over 30 minutes", LastToolResult(provider.Requests[4]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_turn_under_ten_minutes_is_never_reminded()
    {
        var clock = new ManualClock(StartedAt);
        var grep = new ProbeTool("grep", "src/a.cs:1: x");
        var provider = new ScriptedProvider(
            index =>
            {
                if (index == 2)
                {
                    clock.Advance(TimeSpan.FromMinutes(9));
                }

                return index <= 3
                    ? CallsTool(new ToolCallBlock($"c{index}", "grep", $$"""{"pattern":"s{{index}}"}"""))
                    : Says("done");
            },
            maxRequests: 40);

        var (_, _) = await RunAsync(provider, [grep], noEvidenceTurnLimit: 0, clock);

        foreach (var request in provider.Requests.Skip(1))
        {
            Assert.DoesNotContain("single-turn session", LastToolResult(request), StringComparison.Ordinal);
        }
    }

    /// <summary>A clock the test moves by hand: the turn's elapsed time is the only thing this guard reads.</summary>
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private static string LastToolResult(ChatRequest request) =>
        Assert.IsType<ToolResultBlock>(Assert.Single(request.Messages.Last(static message => message.Role == MessageRole.Tool).Content)).Content;

    /// <summary>A stand-in for <c>run_code</c>: each script reports the inner calls it made, the way the host client does; a
    /// script whose code says "compute" makes none.</summary>
    private sealed class ScriptTool(params InnerToolCall[] inner) : ITool
    {
        public ToolDefinition Definition { get; } = new("run_code", "script", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            foreach (var each in call.ArgumentsJson.Contains("compute", StringComparison.Ordinal) ? [] : inner)
            {
                context.InnerCalls?.Invoke(each);
            }

            return ValueTask.FromResult(new ToolResult("computed"));
        }
    }

    [Fact]
    public async Task Scripts_whose_searches_all_come_back_empty_end_the_run_like_direct_searches()
    {
        var script = new ScriptTool(
            new InnerToolCall("grep", """{"pattern":"x"}""", InnerCallOutcome.Ok, "no matches\nscanned 1 file(s)"),
            new InnerToolCall("find", """{"pattern":"y"}""", InnerCallOutcome.Ok, "no matches\nscanned 4 file(s)"));
        // Every script differs, so the repeated-batch rule cannot be what stops the run.
        var provider = new ScriptedProvider(index => index < 6
            ? CallsTool(new ToolCallBlock($"c{index}", "run_code", $$"""{"code":"v{{index}}"}"""))
            : Says("done"));

        var (_, events) = await RunAsync(provider, [script], noEvidenceTurnLimit: 3);

        Assert.Equal(4, provider.Calls);
        var text = string.Concat(events.OfType<AgentTextDelta>().Select(delta => delta.Text));
        Assert.Contains("stopped: 4 consecutive steps brought no new evidence", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_script_that_only_computed_keeps_its_batch_from_counting_as_an_empty_search()
    {
        var script = new ScriptTool(
            new InnerToolCall("grep", """{"pattern":"x"}""", InnerCallOutcome.Ok, "no matches\nscanned 1 file(s)"));
        var provider = new ScriptedProvider(index => index < 5
            ? CallsTool(
                new ToolCallBlock($"s{index}", "run_code", $$"""{"code":"search {{index}}"}"""),
                new ToolCallBlock($"c{index}", "run_code", $$"""{"code":"compute {{index}}"}"""))
            : Says("done"));

        var (_, events) = await RunAsync(provider, [script], noEvidenceTurnLimit: 3);

        Assert.Equal(5, provider.Calls);
        var text = string.Concat(events.OfType<AgentTextDelta>().Select(delta => delta.Text));
        Assert.DoesNotContain("no new evidence", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_that_finds_something_clears_the_streak()
    {
        var empty = new ProbeTool("grep", "no matches\nscanned 1 file(s)");
        var hit = new ProbeTool("find", "src/hit.cs");
        var provider = new ScriptedProvider(index => index switch
        {
            1 => CallsTool(new ToolCallBlock("c1", "grep", """{"pattern":"x"}""")),
            2 => CallsTool(new ToolCallBlock("c2", "grep", """{"pattern":"x"}""")),
            3 => CallsTool(new ToolCallBlock("c3", "find", """{"pattern":"x"}""")),
            4 => CallsTool(new ToolCallBlock("c4", "grep", """{"pattern":"x"}""")),
            5 => CallsTool(new ToolCallBlock("c5", "grep", """{"pattern":"x"}""")),
            _ => Says("done"),
        });

        var (_, events) = await RunAsync(provider, [empty, hit], noEvidenceTurnLimit: 3);

        Assert.Equal(6, provider.Calls);
        Assert.Equal(4, empty.Calls);
        var text = string.Concat(events.OfType<AgentTextDelta>().Select(delta => delta.Text));
        Assert.DoesNotContain("no new evidence", text, StringComparison.Ordinal);
        Assert.Contains("done", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_batch_repeated_call_for_call_counts_as_no_evidence_whatever_the_tool_is()
    {
        var shell = new ProbeTool("probe", "ok");
        var provider = new ScriptedProvider(index =>
            CallsTool(new ToolCallBlock($"c{index}", "probe", """{"command":"ls"}""")));

        var (_, events) = await RunAsync(provider, [shell], noEvidenceTurnLimit: 3);

        Assert.Equal(5, provider.Calls);
        Assert.Equal(5, shell.Calls);
        var text = string.Concat(events.OfType<AgentTextDelta>().Select(delta => delta.Text));
        Assert.Contains("stopped: 4 consecutive steps brought no new evidence", text, StringComparison.Ordinal);
        Assert.Contains("No result was produced.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_calls_taking_turns_with_the_same_answers_are_a_loop_too()
    {
        // A, B, A, B...: no batch repeats the one right before it, yet nothing new ever comes back.
        var shell = new ProbeTool("probe", "ok");
        var provider = new ScriptedProvider(index =>
            CallsTool(new ToolCallBlock($"c{index}", "probe", index % 2 == 0 ? """{"command":"b"}""" : """{"command":"a"}""")));

        var (_, events) = await RunAsync(provider, [shell], noEvidenceTurnLimit: 3);

        Assert.Equal(6, provider.Calls);
        var text = string.Concat(events.OfType<AgentTextDelta>().Select(delta => delta.Text));
        Assert.Contains("stopped: 4 consecutive steps brought no new evidence", text, StringComparison.Ordinal);
    }

    /// <summary>Answers the same call differently every time, the way a build after an edit or a poll that moved on does.</summary>
    private sealed class ChangingTool : ITool
    {
        private int calls;

        public ToolDefinition Definition { get; } = new("probe", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult($"run {++calls}"));
    }

    /// <summary>Answers every call with a picture of the same size but different content, the way a screenshot of each new page does.</summary>
    private sealed class ScreenshotTool : ITool
    {
        private int calls;

        public ToolDefinition Definition { get; } = new("screenshot", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult([new ImageBlock("image/png", new string((char)('A' + ++calls), 4_000))]));
    }

    [Fact]
    public async Task Pictures_of_the_same_size_with_different_content_are_new_evidence()
    {
        // The flattened text of an image is only its type and size, so a repeat check on text would call these the same.
        var provider = new ScriptedProvider(index => index < 7
            ? CallsTool(new ToolCallBlock($"c{index}", "screenshot", "{}"))
            : Says("done"));

        var (_, events) = await RunAsync(provider, [new ScreenshotTool()], noEvidenceTurnLimit: 3);

        Assert.Equal(7, provider.Calls);
        Assert.Equal("done", string.Concat(events.OfType<AgentTextDelta>().Select(delta => delta.Text)));
    }

    [Fact]
    public async Task The_same_call_whose_answer_changed_is_new_evidence()
    {
        var provider = new ScriptedProvider(index => index < 7
            ? CallsTool(new ToolCallBlock($"c{index}", "probe", """{"command":"dotnet build"}"""))
            : Says("done"));

        var (_, events) = await RunAsync(provider, [new ChangingTool()], noEvidenceTurnLimit: 3);

        Assert.Equal(7, provider.Calls);
        var text = string.Concat(events.OfType<AgentTextDelta>().Select(delta => delta.Text));
        Assert.Equal("done", text);
    }

    [Fact]
    public async Task A_limit_of_zero_leaves_the_streak_alone()
    {
        var search = new ProbeTool("grep", "no matches\nscanned 1 file(s)");
        var provider = new ScriptedProvider(index =>
            index == 5
                ? Says("done")
                : CallsTool(new ToolCallBlock($"c{index}", "grep", """{"pattern":"x"}""")));

        var (_, events) = await RunAsync(provider, [search], noEvidenceTurnLimit: 0);

        Assert.Equal(5, provider.Calls);
        Assert.Equal(4, search.Calls);
        Assert.DoesNotContain(events.OfType<AgentTextDelta>(), delta => delta.Text.Contains("no new evidence", StringComparison.Ordinal));
    }
}
