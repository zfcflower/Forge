using System.Globalization;
using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Long-turn context controls (forge-core-loop R9–R11): turn-scoped <c>pin_context</c> notes and elision exemptions,
/// lightweight dynamic-tail Meter, stale-first in-turn elision, and enriched <c>shell</c>/<c>grep</c> elision notes.
/// </summary>
public sealed class LongTurnContextTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-long-turn-");

    public void Dispose() => TempDirectories.Delete(workspace);

    // forge-core-loop/R9
    [Fact]
    public async Task Pinned_notes_ride_behind_the_carrier_within_budget_and_clear_when_the_turn_ends()
    {
        var store = new NumberedStore();
        var provider = new ScriptedProvider(step => step switch
        {
            1 => Call("c1", PinContextTool.Name, """{"key":"contract","content":"keep wire v2"}"""),
            2 => Call("c2", PinContextTool.Name, $$"""{"key":"too-big","content":"{{new string('x', TurnPins.MaxNoteChars)}}"}"""),
            3 => Call("c3", PinContextTool.Name, """{"key":"contract","content":"keep wire v2 + strict auth"}"""),
            4 => Says("turn one done"),
            _ => Says("turn two done"),
        });

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            TurnLedger = new InMemoryLedger(),
        });
        var root = host.CreateRoot("s1", workspace);

        await RunTurnAsync(host, root, "first turn");
        await RunTurnAsync(host, root, "second turn");

        // Step 1 had no pins yet -> no dynamic tail or carrier.
        Assert.DoesNotContain(provider.Requests[0].Messages, static m => Flat(m) == AgentLoop.ContextCarrier);

        // Step 2 carries the pinned note behind ContextCarrier in <forge-context>.
        var req2 = provider.Requests[1].Messages;
        Assert.Equal(AgentLoop.ContextCarrier, Flat(req2[^2]));
        Assert.Equal(
            "<forge-context>\n[--- pinned for this turn ---]\n- contract: keep wire v2\n</forge-context>",
            Flat(req2[^1]));

        // Oversized pin returned an error and did not overwrite the valid pin.
        var c2Result = provider.Requests[2].Messages
            .SelectMany(static m => m.Content.OfType<ToolResultBlock>())
            .Single(static r => r.CallId == "c2");
        Assert.True(c2Result.IsError);
        Assert.Contains("8,000-character turn budget", c2Result.Content, StringComparison.Ordinal);

        // Step 4 reflects the in-place replacement of 'contract'.
        var req4 = provider.Requests[3].Messages;
        Assert.Equal(
            "<forge-context>\n[--- pinned for this turn ---]\n- contract: keep wire v2 + strict auth\n</forge-context>",
            Flat(req4[^1]));

        // Next turn starts completely clean: no pinned notes carried over and none persisted to the store.
        var turn2Req = provider.Requests[4].Messages;
        Assert.DoesNotContain(turn2Req, static m => Flat(m).Contains("[--- pinned for this turn ---]", StringComparison.Ordinal));
        Assert.DoesNotContain(
            store.All.Select(static entry => Flat(entry.Message)),
            static text => text.Contains("[--- pinned for this turn ---]", StringComparison.Ordinal));
    }

    // forge-core-loop/R9
    [Fact]
    public async Task Pinned_tool_result_survives_in_turn_elision_and_collapse_but_yields_on_hard_overflow()
    {
        var store = new NumberedStore();
        var dump = new SizedTool("dump", 10_000);
        var provider = new ScriptedProvider(step => step switch
        {
            1 => Call("call_1", "dump", """{"tag":"critical-table"}"""),
            2 => Call("pin_1", PinContextTool.Name, """{"callId":"call_1"}"""),
            3 => Call("call_2", "dump", """{"tag":"noise-2"}"""),
            4 => Call("call_3", "dump", """{"tag":"noise-3"}"""),
            5 => Call("call_4", "dump", """{"tag":"noise-4"}"""),
            6 => Call("call_5", "dump", """{"tag":"noise-5"}"""),
            7 => Call("call_6", "dump", """{"tag":"noise-6"}"""),
            8 => throw new ProviderException("prompt is too long", retryable: false, statusCode: 413),
            _ => Says("recovered"),
        }, promptTokens: 0);

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [dump],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            TurnLedger = new InMemoryLedger(),
            // Fits ~2-3 batches of 10k chars; forces Apply + Collapse on steps 6-7 while keeping call_1 pinned.
            Options = new AgentOptions { Compaction = new CompactionPolicy { ContextWindow = _ => 14_000 } },
        });

        await RunTurnAsync(host, host.CreateRoot("s1", workspace), "analyze logs");

        // Request before the 413 refusal (step 8's first attempt, index 7): call_1 is pinned and stayed verbatim alongside its call!
        var beforeOverflow = provider.Requests[7].Messages;
        var pinnedBefore = beforeOverflow
            .SelectMany(static m => m.Content.OfType<ToolResultBlock>())
            .Single(static r => r.CallId == "call_1");
        Assert.Equal(SizedTool.Body("critical-table", 10_000), pinnedBefore.Content);
        Assert.Contains(
            beforeOverflow.SelectMany(static m => m.Content.OfType<ToolCallBlock>()),
            static c => c.Id == "call_1");
        // Earlier unpinned exchanges were collapsed.
        Assert.Contains(
            beforeOverflow.Select(Flat),
            static text => text.StartsWith("[--- earlier part of this turn moved out of context · ", StringComparison.Ordinal));

        // On the hard-overflow resend (index 8), pin exemption yielded so the resend could shrink down to the newest batch.
        var afterOverflow = provider.Requests[8].Messages;
        Assert.DoesNotContain(
            afterOverflow.SelectMany(static m => m.Content.OfType<ToolResultBlock>()),
            static r => r.CallId == "call_1" && r.Content == SizedTool.Body("critical-table", 10_000));
        var newestAfter = Assert.Single(afterOverflow.SelectMany(static m => m.Content.OfType<ToolResultBlock>()));
        Assert.Equal("call_6", newestAfter.CallId);
    }

    // forge-core-loop/R9
    [Fact]
    public async Task Pin_context_validates_seq_prevents_partial_mutation_and_clears_on_failed_turn()
    {
        var store = new NumberedStore();
        var provider = new ScriptedProvider(step => step switch
        {
            1 => Call("c1", PinContextTool.Name, """{"seq":1.5}"""),
            2 => Call("c2", PinContextTool.Name, """{"key":"k","content":"v","seq":"102"}"""),
            3 => Call("c3", PinContextTool.Name, """{"key":"partial","content":"must not persist","callId":"missing_call"}"""),
            4 => Call("c4", PinContextTool.Name, """{"key":"live","content":"cleared on throw"}"""),
            5 => throw new InvalidOperationException("provider down"),
            _ => Says("recovered next turn"),
        });

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            TurnLedger = new InMemoryLedger(),
        });
        var root = host.CreateRoot("s-pin-err", workspace);

        await RunTurnAsync(host, root, "turn that fails");
        await RunTurnAsync(host, root, "next turn after failure");

        var results = provider.Requests[3].Messages
            .SelectMany(static m => m.Content.OfType<ToolResultBlock>())
            .ToDictionary(static r => r.CallId, StringComparer.Ordinal);
        Assert.True(results["c1"].IsError);
        Assert.Contains("must be an integer", results["c1"].Content, StringComparison.Ordinal);
        Assert.True(results["c2"].IsError);
        Assert.Contains("must be an integer", results["c2"].Content, StringComparison.Ordinal);
        Assert.True(results["c3"].IsError);
        Assert.Contains("No tool result with callId 'missing_call'", results["c3"].Content, StringComparison.Ordinal);

        // c3 failed -> "partial" must NOT have been committed to the dynamic tail.
        Assert.DoesNotContain(provider.Requests[3].Messages, static m => Flat(m).Contains("must not persist", StringComparison.Ordinal));
        // c4 succeeded before step 5 failed -> "live" was in step 5's request, then cleared in finally before the next turn.
        Assert.Contains(provider.Requests[4].Messages, static m => Flat(m).Contains("cleared on throw", StringComparison.Ordinal));
        Assert.DoesNotContain(provider.Requests[5].Messages, static m => Flat(m).Contains("cleared on throw", StringComparison.Ordinal));
    }

    // forge-core-loop/R10
    [Fact]
    public async Task Meter_stays_silent_with_no_carrier_on_short_low_water_turns()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var ping = new SizedTool("ping", 100);
        var provider = new ScriptedProvider(step => step == 1 ? Call("p1", "ping", "{}") : Says("ok"), promptTokens: 1_000);
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [ping],
            Layers = new PromptLayers("sys", null, null),
            Options = new AgentOptions
            {
                CacheTtlClock = clock,
                Compaction = new CompactionPolicy { ContextWindow = _ => 100_000 },
            },
        });

        await RunTurnAsync(host, host.CreateRoot("s-short", workspace), "quick check");

        Assert.All(provider.Requests, static req =>
        {
            Assert.DoesNotContain(req.Messages, static m => Flat(m).Contains("[--- meter:", StringComparison.Ordinal));
            Assert.DoesNotContain(req.Messages, static m => Flat(m) == AgentLoop.ContextCarrier);
        });
    }

    // forge-core-loop/R10
    [Fact]
    public async Task Meter_appears_on_high_water_turns_and_omits_shrink_line_when_compaction_disabled()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var ping = new SizedTool("ping", 100);
        var provider = new ScriptedProvider(step =>
        {
            clock.Advance(TimeSpan.FromSeconds(45));
            return step == 1 ? Call("p1", "ping", "{}") : Says("done");
        }, promptTokens: 60_000);

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [ping],
            Layers = new PromptLayers("sys", null, null),
            Options = new AgentOptions
            {
                CacheTtlClock = clock,
                Compaction = new CompactionPolicy
                {
                    ContextWindow = _ => 100_000,
                    EmergencyRatio = 0.85,
                },
            },
        });
        var root = host.CreateRoot("s-high", workspace);
        await RunTurnAsync(host, root, "heavy check");

        // ContextWindow 100k reserves 20% for output (CompactionPolicy.MaxReserveShare), so usable budget is 80k -> 60k/80k = 75%.
        var secondReq = provider.Requests[1].Messages;
        Assert.Equal(AgentLoop.ContextCarrier, Flat(secondReq[^2]));
        Assert.Contains("[--- meter: ctx 75% (60k/80k · shrink at 85%) · step 2 · elapsed 45s ---]", Flat(secondReq[^1]), StringComparison.Ordinal);
        Assert.DoesNotContain(root.History.Select(Flat), static text => text.Contains("[--- meter:", StringComparison.Ordinal));

        // When automatic compaction is disabled, the meter omits "shrink at ...".
        host.SetCompactionPolicy(new CompactionPolicy { Enabled = false, ContextWindow = _ => 100_000 });
        await RunTurnAsync(host, root, "second heavy check");
        var disabledTail = Flat(provider.Requests[^1].Messages[^1]);
        Assert.Contains("[--- meter: ctx 75% (60k/80k) · step 1 · elapsed 0s ---]", disabledTail, StringComparison.Ordinal);
        Assert.DoesNotContain("shrink at", disabledTail, StringComparison.Ordinal);
    }

    // forge-core-loop/R10
    [Fact]
    public async Task Meter_appears_from_step_ten_even_without_a_known_context_window()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var ping = new SizedTool("ping", 100);
        var provider = new ScriptedProvider(step =>
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            return step <= 10 ? Call($"p{step}", "ping", $"{{\"i\":{step}}}") : Says("finished");
        }, promptTokens: 4_000);

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [ping],
            Layers = new PromptLayers("sys", null, null),
            Options = new AgentOptions { CacheTtlClock = clock },
        });

        await RunTurnAsync(host, host.CreateRoot("s-long", workspace), "long run");

        Assert.DoesNotContain(provider.Requests[8].Messages, static m => Flat(m).Contains("[--- meter:", StringComparison.Ordinal));
        Assert.Contains("[--- meter: ctx 4k · step 10 · elapsed 2m15s ---]", Flat(provider.Requests[9].Messages[^1]), StringComparison.Ordinal);
    }

    // forge-core-loop/R11
    [Fact]
    public async Task Stale_read_and_failed_bash_elide_before_fresh_results_and_keep_rich_summary_headers()
    {
        var store = new NumberedStore();
        var staleReadText = "src/Stale.cs: 400 lines\n" + new string('a', 12_000);
        var freshReadText = "src/Fresh.cs: 400 lines\n" + new string('b', 12_000);
        var failedBashText =
            "[--- command: dotnet test tests/Core.Tests ---]\n"
            + "[--- mode: direct ---]\n"
            + "[--- exit: 1 · duration: 1840ms ---]\n"
            + "[--- stdout · 12000 bytes ---]\n"
            + new string('x', 11_800) + "\n"
            + "Failed! - Failed: 2, Passed: 10\n"
            + "[--- stderr · 0 bytes ---]\n"
            + "[--- changed 1 file ---]\n"
            + "- src/Generated.cs\n";
        var passedBashText = "[--- command: dotnet test tests/Core.Tests ---]\n[--- mode: direct ---]\n[--- exit: 0 · duration: 900ms ---]\n[--- stdout · 10 bytes ---]\nPassed!\n";

        var tools = new ITool[]
        {
            new ScriptedTool("read", call => call.ArgumentsJson.Contains("Stale.cs", StringComparison.Ordinal) ? staleReadText : freshReadText),
            new ScriptedTool("edit", _ => "edited"),
            new ScriptedTool("shell", new Queue<string>([failedBashText, passedBashText]).Dequeue),
            new ScriptedTool("noop", call => call.ArgumentsJson.Contains("push", StringComparison.Ordinal) ? new string('p', 12_000) : "ok"),
        };

        var provider = new ScriptedProvider(step => step switch
        {
            1 => Call("c1", "read", """{"path":"src/Stale.cs"}"""),
            2 => Call("c2", "read", """{"path":"src/Fresh.cs"}"""),
            3 => Call("c3", "shell", """{"command":"dotnet test tests/Core.Tests"}"""),
            4 => Call("c4", "edit", """{"path":"src/Stale.cs","oldString":"a","newString":"c"}"""),
            5 => Call("c5", "shell", """{"command":"dotnet test tests/Core.Tests"}"""),
            6 => Call("c6", "noop", """{"n":6}"""),
            7 => Call("c7", "noop", """{"push":true}"""),
            _ => Says("all green"),
        }, promptTokens: 0);

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = tools,
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            TurnLedger = new InMemoryLedger(),
            // ContextWindow 17.5k -> usable 13,404, emergency line 11,393. Two stale-first elision passes run as the turn
            // crosses the line (first moving superseded c1, then superseded c3), each dropping under the line while leaving
            // non-stale c2 (src/Fresh.cs) verbatim.
            Options = new AgentOptions
            {
                Compaction = new CompactionPolicy
                {
                    ContextWindow = _ => 17_500,
                    TriggerRatio = 0.85,
                    EmergencyRatio = 0.85,
                },
            },
        });

        await RunTurnAsync(host, host.CreateRoot("s-stale", workspace), "fix and test");

        var finalReq = provider.Requests[^1].Messages;
        var results = finalReq
            .SelectMany(static m => m.Content.OfType<ToolResultBlock>())
            .ToDictionary(static r => r.CallId, StringComparer.Ordinal);

        // Stale read (c1) was elided.
        Assert.StartsWith("src/Stale.cs\n[--- result moved out of context · ", results["c1"].Content, StringComparison.Ordinal);

        // Fresh read (c2) stayed completely verbatim because stale-first elision already brought context under the line!
        Assert.Equal(freshReadText, results["c2"].Content);

        // Superseded failed shell (c3) was elided with command, exit line, and last diagnostic line (not the [changed] path).
        var bashNote = results["c3"].Content;
        Assert.Contains("[--- command: dotnet test tests/Core.Tests ---]", bashNote, StringComparison.Ordinal);
        Assert.Contains("[--- exit: 1 · duration: 1840ms ---]", bashNote, StringComparison.Ordinal);
        Assert.Contains("Failed! - Failed: 2, Passed: 10", bashNote, StringComparison.Ordinal);
        Assert.DoesNotContain("src/Generated.cs", bashNote, StringComparison.Ordinal);
        Assert.Contains("[--- result moved out of context · ", bashNote, StringComparison.Ordinal);

        // Meter reports both stale-first elision passes (first for superseded c1, then for superseded c3).
        Assert.Contains("· elisions 2 ---]", Flat(finalReq[^1]), StringComparison.Ordinal);
    }

    // forge-core-loop/R11
    [Fact]
    public void Grep_elision_note_keeps_first_hit_pattern_line_count_and_truncation_tail()
    {
        var lines = Enumerable.Range(1, 150)
            .Select(static i => $"src/File{i}.cs:{i}: TurnResultElision.Apply(...) // padding {new string('z', 20)}")
            .Append("[--- truncated · showing 150 of 420 matching lines · raise limit or narrow with glob ---]");
        var grepText = string.Join('\n', lines);

        var history = new List<AgentMessage>
        {
            new(ChatMessage.User("search"), 1),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("g1", "grep", """{"pattern":"TurnResultElision"}""")]), 2),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("g1", grepText)]), 3),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("k1", "noop", "{}")]), 4),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("k1", "ok")]), 5),
        };

        var elided = TurnResultElision.Apply(history, firstInFlight: 0, keep: 1, out _);

        Assert.NotNull(elided);
        var note = Assert.IsType<ToolResultBlock>(Assert.Single(elided[2].Message.Content)).Content;
        Assert.StartsWith("src/File1.cs:1: TurnResultElision.Apply", note, StringComparison.Ordinal);
        Assert.Contains("grep \"TurnResultElision\" · 151 lines · truncated · showing 150 of 420 matching lines", note, StringComparison.Ordinal);
        Assert.Contains("read_session {\"scope\":\"messages\",\"fromSeq\":3,\"toSeq\":3}", note, StringComparison.Ordinal);
    }

    // forge-core-loop/R11
    [Fact]
    public void Stale_elision_ignores_failed_edits_truncated_reads_and_cross_workdir_bash()
    {
        var readA = "src/A.cs: 200 lines\n" + new string('a', 5_000);
        var readBigTail = "src/Big.cs: 500-700\n" + new string('b', 5_000);
        var truncatedReadBig = new string('t', 5_000) + "\n\n[--- next: read {\"path\":\"src/Big.cs\",\"offset\":1} ---]\n";
        var failedBashA = "[--- command: npm test ---]\n[--- mode: direct ---]\n[--- exit: 1 · duration: 200ms ---]\n[--- stdout · 5000 bytes ---]\n" + new string('e', 5_000);
        var passedBashB = "[--- command: npm test ---]\n[--- mode: direct ---]\n[--- exit: 0 · duration: 150ms ---]\n[--- stdout · 10 bytes ---]\nPassed";

        var history = new List<AgentMessage>
        {
            new(ChatMessage.User("investigate"), 1),
            new(Call("r1", "read", """{"path":"src/A.cs"}"""), 2),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("r1", readA)]), 3),
            new(Call("r2", "read", """{"path":"src/Big.cs","offset":500,"limit":200}"""), 4),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("r2", readBigTail)]), 5),
            new(Call("b1", "shell", """{"command":"npm test","workdir":"packages/a"}"""), 6),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("b1", failedBashA)]), 7),
            // Failed edit of src/A.cs must NOT supersede r1.
            new(Call("e1", "edit", """{"path":"src/A.cs","oldString":"missing","newString":"x"}"""), 8),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("e1", "no match for oldString", IsError: true)]), 9),
            // Truncated read of src/Big.cs must NOT supersede r2 (lines 500-700).
            new(Call("r3", "read", """{"path":"src/Big.cs"}"""), 10),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("r3", truncatedReadBig)]), 11),
            // Same command in a different workdir must NOT supersede b1.
            new(Call("b2", "shell", """{"command":"npm test","workdir":"packages/b"}"""), 12),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("b2", passedBashB)]), 13),
        };

        // None of r1, r2, or b1 are deterministically superseded, so ApplyStale returns null.
        Assert.Null(TurnResultElision.ApplyStale(history, firstInFlight: 0, keep: 3, out _));
    }

    // forge-core-loop/R11
    [Fact]
    public void Bash_summary_header_finds_exit_past_line_ten_and_ignores_spill_receipt()
    {
        var multilineCommand = string.Join('\n', Enumerable.Range(1, 12).Select(static i => $"echo step {i}"));
        var spilledBash =
            "$ " + multilineCommand + "\n"
            + "[--- mode: shell ---]\n"
            + "[--- exit: 2 · duration: 3100ms ---]\n"
            + "[--- stdout · 20000 bytes ---]\n"
            + new string('o', 4_500) + "\n"
            + "fatal: database migration failed on step 12\n"
            + "[--- stderr · 0 bytes ---]\n\n"
            + "[--- truncated · kept 2,000 + 2,000 of 20,000 characters · 400 lines · full text: artifact 'art-1' · next: read_artifact {\"artifactId\":\"art-1\",\"offset\":-400} ---]";

        var history = new List<AgentMessage>
        {
            new(ChatMessage.User("run migration"), 1),
            new(Call("b1", "shell", """{"command":"migrate"}"""), 2),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("b1", spilledBash)]), 3),
            new(Call("k1", "noop", "{}"), 4),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("k1", "ok")]), 5),
        };

        var elided = TurnResultElision.Apply(history, firstInFlight: 0, keep: 1, out _);

        Assert.NotNull(elided);
        var note = Assert.IsType<ToolResultBlock>(Assert.Single(elided[2].Message.Content)).Content;
        Assert.Contains("[--- exit: 2 · duration: 3100ms ---]", note, StringComparison.Ordinal);
        Assert.Contains("fatal: database migration failed on step 12", note, StringComparison.Ordinal);
        Assert.DoesNotContain("truncated", note, StringComparison.Ordinal);
    }

    [Fact]
    public void Ask_user_exchanges_and_plain_assistant_replies_survive_elision_and_collapse_unless_forced()
    {
        var bigAskArgs = $$"""{"questions":[{"id":"q1","header":"Auth","question":"{{new string('q', 4_500)}}"}]}""";
        var bigAskAnswer = "Auth: Custom; note: " + new string('a', 4_500);
        var history = new List<AgentMessage>
        {
            new(ChatMessage.User("plan the auth refactor"), 1),
            new(Call("r1", "read", """{"path":"src/Auth.cs"}"""), 2),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("r1", new string('r', 4_500))]), 3),
            new(Call("q1", AskUserTool.Name, bigAskArgs), 4),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("q1", bigAskAnswer)]), 5),
            new(Says("Can you confirm RS256 vs HS256?"), 6),
            new(ChatMessage.User("Use RS256"), 7),
            new(Call("r2", "read", """{"path":"src/Token.cs"}"""), 8),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("r2", new string('t', 4_500))]), 9),
            new(Call("k1", "noop", "{}"), 10),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("k1", "ok")]), 11),
        };

        // Normal Apply elides r1 and r2 while protecting oversized ask_user arguments and answers.
        var applied = TurnResultElision.Apply(history, firstInFlight: 0, keep: 1, out var applyCount);
        Assert.NotNull(applied);
        Assert.Equal(2, applyCount);
        Assert.Contains("result moved out of context", ((ToolResultBlock)applied[2].Message.Content[0]).Content, StringComparison.Ordinal);
        Assert.Contains("result moved out of context", ((ToolResultBlock)applied[8].Message.Content[0]).Content, StringComparison.Ordinal);
        Assert.Equal(bigAskArgs, ((ToolCallBlock)applied[3].Message.Content[0]).ArgumentsJson);
        Assert.Equal(bigAskAnswer, ((ToolResultBlock)applied[4].Message.Content[0]).Content);

        // Normal Collapse spans seq 2..9 across ask_user and plain-text reply, moving r1+r2 (4 messages) while keeping protected messages.
        var collapsed = TurnResultElision.Collapse(applied, firstInFlight: 0, keep: 1, previous: null, out var range, out var collapseCount);
        Assert.NotNull(collapsed);
        Assert.Equal(4, collapseCount);
        Assert.Equal(2, range.From);
        Assert.Equal(9, range.To);
        Assert.Equal(0, range.DroppedProtectionThroughSeq);
        Assert.Contains(collapsed.Select(static m => m.Message), m => m.Content.OfType<ToolCallBlock>().Any(c => c.Name == AskUserTool.Name));
        Assert.Contains(collapsed.Select(static m => m.Message), m => m.Content.OfType<ToolResultBlock>().Any(r => r.Content == bigAskAnswer));
        Assert.Contains(collapsed.Select(static m => m.Message), m => Flat(m) == "Can you confirm RS256 vs HS256?");

        // Reload restoration spans 2..9 too: re-collapses r1+r2 while preserving ask_user (seq 4-5) and plain reply (seq 6).
        var restored = TurnResultElision.Restore(history, range, out var reconciled);
        Assert.Equal(new CollapsedRange(2, 9, 4, 0), reconciled);
        Assert.DoesNotContain(restored.Select(static m => m.Message), m => m.Content.OfType<ToolCallBlock>().Any(c => c.Id is "r1" or "r2"));
        Assert.Contains(restored.Select(static m => m.Message), m => m.Content.OfType<ToolCallBlock>().Any(c => c.Name == AskUserTool.Name));
        Assert.Contains(restored.Select(static m => m.Message), m => Flat(m) == "Can you confirm RS256 vs HS256?");

        // Explicit protectAskUser=false Apply elides both oversized ask_user arguments and result.
        var unguardedApplied = TurnResultElision.Apply(history, firstInFlight: 0, keep: 1, out var unguardedCount, protectAskUser: false);
        Assert.NotNull(unguardedApplied);
        Assert.Equal(4, unguardedCount);
        Assert.Contains("moved_out_of_context", ((ToolCallBlock)unguardedApplied[3].Message.Content[0]).ArgumentsJson, StringComparison.Ordinal);
        Assert.Contains("result moved out of context", ((ToolResultBlock)unguardedApplied[4].Message.Content[0]).Content, StringComparison.Ordinal);

        // Forced Collapse drops protection through seq 9, and Restore with that watermark still protects newer exchanges > seq 9.
        var forced = TurnResultElision.Collapse(restored, firstInFlight: 0, keep: 1, previous: reconciled, out var forcedRange, out _, protectAskUser: false);
        Assert.NotNull(forced);
        Assert.Equal(9, forcedRange.DroppedProtectionThroughSeq);
        Assert.DoesNotContain(forced.Select(static m => m.Message), m => m.Content.OfType<ToolCallBlock>().Any(c => c.Name == AskUserTool.Name));
        Assert.DoesNotContain(forced.Select(static m => m.Message), m => Flat(m) == "Can you confirm RS256 vs HS256?");

        var extended = new List<AgentMessage>(history)
        {
            new(Call("q2", AskUserTool.Name, """{"questions":[{"id":"q2"}]}"""), 12),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("q2", "Scope: All")]), 13),
            new(Call("r3", "read", """{"path":"src/Extra.cs"}"""), 14),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("r3", new string('e', 4_500))]), 15),
            new(Call("k2", "noop", "{}"), 16),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("k2", "done")]), 17),
        };
        var expandedRange = forcedRange with { To = 15, Messages = forcedRange.Messages + 2 };
        var restoredExtended = TurnResultElision.Restore(extended, expandedRange, out var reconciledExtended);
        Assert.NotNull(reconciledExtended);
        Assert.Equal(9, reconciledExtended.Value.DroppedProtectionThroughSeq);
        Assert.DoesNotContain(restoredExtended.Select(static m => m.Message), m => m.Content.OfType<ToolCallBlock>().Any(c => c.Id == "q1"));
        Assert.Contains(restoredExtended.Select(static m => m.Message), m => m.Content.OfType<ToolCallBlock>().Any(c => c.Id == "q2"));
        Assert.Contains(restoredExtended.Select(static m => m.Message), m => m.Content.OfType<ToolResultBlock>().Any(r => r.Content == "Scope: All"));
    }

    [Fact]
    public async Task Ask_user_and_plain_reply_survive_normal_compaction_and_yield_cleanly_on_413_with_watermark_reload()
    {
        var store = new NumberedStore();
        var dump = new SizedTool("dump", 10_000);
        const string ask1 = """
            {"questions":[{"id":"id1","header":"Auth","question":"RS256 or HS256?","about":"Signing","options":[{"label":"RS256"},{"label":"HS256"}]}]}
            """;
        const string ask2 = """
            {"questions":[{"id":"id1","header":"Refresh","question":"Rotate tokens?","about":"Refresh policy","options":[{"label":"Yes"},{"label":"No"}]}]}
            """;
        var questionHandler = new StubQuestionHandler(new UserQuestionResponse(
            UserQuestionOutcome.Answered,
            [new UserQuestionAnswer("id1", [], null, false, Discussion: new UserQuestionDiscussion(UserQuestionDiscussReason.NeedsContext, "Need context"))]));

        var provider = new ScriptedProvider(step => step switch
        {
            1 => Call("d1", "dump", "{}"),
            2 => Call("q1", AskUserTool.Name, ask1),
            3 => Says("RS256 uses asymmetric keys."),
            4 => Call("d2", "dump", "{}"),
            5 => Call("d3", "dump", "{}"),
            6 => Call("d4", "dump", "{}"),
            7 => throw new ProviderException("prompt is too long", retryable: false, statusCode: 413),
            8 => Call("q2", AskUserTool.Name, ask2),
            9 => Says("Token rotation avoids long-lived secrets; proceed with rotation."),
            _ => Says("Completed."),
        }, promptTokens: 0);

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [dump],
            QuestionHandler = questionHandler,
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            TurnLedger = new InMemoryLedger(),
            Options = new AgentOptions { Compaction = new CompactionPolicy { ContextWindow = _ => 14_000 } },
        });
        var root = host.CreateRoot("s-e2e-413", workspace);

        await RunTurnAsync(host, root, "start auth");
        await RunTurnAsync(host, root, "keep going");
        await RunTurnAsync(host, root, "yes rotate");

        // Before 413 (step 7 attempt, index 6): d1 collapsed/elided, while Turn 1's ask_user (q1) and plain reply stayed verbatim.
        var before413 = provider.Requests[6].Messages;
        Assert.Contains(before413.SelectMany(static m => m.Content.OfType<ToolCallBlock>()), static c => c.Id == "q1");
        Assert.Contains(before413.Select(Flat), static text => text == "RS256 uses asymmetric keys.");

        // 413 resend (index 7): hard overflow dropped q1 and its plain reply so the resend could shrink.
        var resend413 = provider.Requests[7].Messages;
        Assert.DoesNotContain(resend413.SelectMany(static m => m.Content.OfType<ToolCallBlock>()), static c => c.Id == "q1");
        Assert.DoesNotContain(resend413.Select(Flat), static text => text == "RS256 uses asymmetric keys.");

        // Turn 3 reload (index 9): q1 remains dropped via watermark, while newer q2 and Turn 2's reply stay protected!
        var turn3 = provider.Requests[9].Messages;
        Assert.DoesNotContain(turn3.SelectMany(static m => m.Content.OfType<ToolCallBlock>()), static c => c.Id == "q1");
        Assert.Contains(turn3.SelectMany(static m => m.Content.OfType<ToolCallBlock>()), static c => c.Id == "q2");
        Assert.Contains(turn3.Select(Flat), static text => text == "Token rotation avoids long-lived secrets; proceed with rotation.");
    }

    private sealed class StubQuestionHandler(UserQuestionResponse response) : IUserQuestionHandler
    {
        public ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct) =>
            ValueTask.FromResult(response);
    }

    private static ChatMessage Says(string text) => new(MessageRole.Assistant, [new TextBlock(text)]);

    private static ChatMessage Call(string id, string name, string argsJson) =>
        new(MessageRole.Assistant, [new ToolCallBlock(id, name, argsJson)]);

    private static string Flat(ChatMessage message) =>
        string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private static async Task RunTurnAsync(AgentHost host, AgentInstance root, string task)
    {
        await foreach (var _ in host.RunAsync(root, task, TestContext.Current.CancellationToken))
        {
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public void Advance(TimeSpan delta) => now += delta;

        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class SizedTool(string name, int chars) : ITool
    {
        public static string Body(string tag, int chars) => $"{tag}: ".PadRight(chars, 'x');

        public ToolDefinition Definition { get; } = new(name, "returns a fixed-size body", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            var tag = call.ArgumentsJson.Contains("critical-table", StringComparison.Ordinal) ? "critical-table" : call.Id;
            return ValueTask.FromResult(new ToolResult(Body(tag, chars)));
        }
    }

    private sealed class ScriptedTool(string name, Func<ToolCall, string> answer) : ITool
    {
        public ScriptedTool(string name, Func<string> answer)
            : this(name, _ => answer())
        {
        }

        public ToolDefinition Definition { get; } = new(name, "scripted test tool", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult(answer(call)));
    }

    private sealed class ScriptedProvider(Func<int, ChatMessage> script, int promptTokens = 10) : IChatProvider
    {
        private int calls;

        public List<ChatRequest> Requests { get; } = [];

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            var message = script(Interlocked.Increment(ref calls));
            foreach (var block in message.Content)
            {
                if (block is TextBlock text)
                {
                    yield return new TextDelta(text.Text);
                }
            }

            yield return new MessageCompleted(message, new TokenUsage(promptTokens, 5), StopReason.EndTurn);
        }
    }

    private sealed class NumberedStore : ISessionStore
    {
        private readonly List<(long Seq, ChatMessage Message)> messages = [];
        private long next = 100;

        public IReadOnlyList<(long Seq, ChatMessage Message)> All => messages;

        public Task<long> AppendAsync(string sessionId, ChatMessage message, TokenUsage? usage, CancellationToken ct)
        {
            var seq = next++;
            messages.Add((seq, message));
            return Task.FromResult(seq);
        }

        public async IAsyncEnumerable<StoredMessage> ReadAsync(
            string sessionId,
            long fromSeq,
            long? toSeq,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            foreach (var (seq, message) in messages.ToArray())
            {
                if (seq >= fromSeq && (toSeq is not { } end || seq <= end))
                {
                    yield return new StoredMessage(seq, message, null, DateTimeOffset.UnixEpoch);
                }
            }
        }

        public Task<long> LastSeqAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(messages.Count == 0 ? 0 : messages[^1].Seq);

        public Task<SessionInfo> CreateSessionAsync(string workspacePath, string title, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct) => Task.FromResult<SessionInfo?>(null);

        public Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string? workspacePath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionInfo>>([]);

        public Task PutSummaryAsync(SummaryRecord summary, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<SummaryRecord>> GetSummariesAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SummaryRecord>>([]);

        public Task<IReadOnlyList<SearchHit>> SearchAsync(string sessionId, string query, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SearchHit>>([]);
    }

    private sealed class InMemoryLedger : ITurnLedgerStore
    {
        private readonly List<TurnLedgerEntry> rows = [];

        public Task<long> BeginAsync(TurnLedgerBegin begin, CancellationToken ct)
        {
            var turn = begin.TurnSequence ?? (rows.Count == 0 ? 1 : rows.Max(r => r.TurnSequence) + 1);
            rows.Add(new TurnLedgerEntry(
                begin.SessionId, turn, TurnLedgerStatus.Pending, begin.TaskText, string.Empty,
                [], [], [], [], begin.FromSeq, 0, 0, begin.ProviderId, begin.Model, begin.AgentKind, begin.AgentDepth,
                false, begin.StartedAt, begin.StartedAt));
            return Task.FromResult(turn);
        }

        public Task CompleteAsync(TurnLedgerCompletion completion, CancellationToken ct)
        {
            var turn = completion.TurnSequence ?? (rows.Count == 0 ? 1 : rows.Max(r => r.TurnSequence) + 1);
            var index = rows.FindIndex(r => r.TurnSequence == turn);
            var opened = completion.Opened;
            var entry = new TurnLedgerEntry(
                completion.SessionId, turn, completion.Status,
                index >= 0 ? rows[index].TaskText : opened?.TaskText ?? string.Empty,
                completion.ConclusionText,
                completion.Evidence.ReadFiles, completion.Evidence.ChangedFiles, completion.Evidence.Specs, completion.Evidence.Messages,
                completion.Evidence.FromSeq, completion.Evidence.ToSeq, completion.AnswerSeq,
                opened?.ProviderId, opened?.Model, opened?.AgentKind, opened?.AgentDepth ?? 0,
                index >= 0 && rows[index].Folded, completion.EndedAt, completion.EndedAt);
            if (index >= 0)
            {
                rows[index] = entry;
            }
            else
            {
                rows.Add(entry);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TurnLedgerEntry>> ListLiveAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnLedgerEntry>>([.. rows.Where(r => r.SessionId == sessionId).OrderBy(r => r.TurnSequence)]);

        public Task<IReadOnlyList<TurnLedgerEntry>> ListRangeAsync(string sessionId, long fromTurn, long? toTurn, int maxTurns, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnLedgerEntry>>([.. rows.Where(r => r.SessionId == sessionId && r.TurnSequence >= fromTurn && r.TurnSequence <= (toTurn ?? long.MaxValue)).Take(maxTurns)]);

        public Task<TurnLedgerEntry?> GetAsync(string sessionId, long turnSequence, CancellationToken ct) =>
            Task.FromResult(rows.FirstOrDefault(r => r.SessionId == sessionId && r.TurnSequence == turnSequence));

        public Task<TurnLedgerPage> ListPageAsync(string sessionId, long beforeTurnSequence, int maxTurns, CancellationToken ct) =>
            Task.FromResult(new TurnLedgerPage([], false, rows.Count));

        public Task<IReadOnlyList<TurnLedgerHit>> SearchAsync(string sessionId, string query, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnLedgerHit>>([]);

        public Task<IReadOnlyList<TurnRange>> ListRangesAsync(string sessionId, long fromSeq, long toSeq, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnRange>>([]);

        public Task MarkFoldedAsync(string sessionId, long throughTurn, CancellationToken ct)
        {
            for (var index = 0; index < rows.Count; index++)
            {
                if (rows[index].SessionId == sessionId && rows[index].TurnSequence <= throughTurn)
                {
                    rows[index] = rows[index] with { Folded = true };
                }
            }

            return Task.CompletedTask;
        }
    }
}
