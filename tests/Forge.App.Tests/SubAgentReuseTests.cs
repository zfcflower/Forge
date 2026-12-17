using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A <c>spawn_agent</c> hands the task to a child that just did the same work instead of starting a new one: the child's
/// conversation and its provider-side prompt cache are the two things a fresh child would have to rebuild, and they only
/// pay off when the task really is the same work. These pin the selection rules — same kind, the model's own, idle, inside
/// the reuse window, and above the affinity threshold — plus the escape hatches that must never reuse (a mismatched
/// model override, an automation child, empty assistant context), and the roster a rebuilt host takes over.
/// </summary>
public sealed class SubAgentReuseTests
{
    private const string BadgeTask =
        "Fix the run count in src/Forge.App/Views/SubAgentView.axaml so the digit is centred in its badge.";

    private sealed class Sink : IAgentEventSink
    {
        public List<AgentEvent> Events { get; } = [];

        public void Emit(AgentEvent value) => Events.Add(value);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task A_child_that_just_did_the_same_work_is_continued()
    {
        var clock = new Clock();
        var scheduler = Scheduler(clock, Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);

        clock.Now += TimeSpan.FromMinutes(10);
        var second = await Spawn(scheduler, "Worker", BadgeTask);

        Assert.False(first.IsError, first.Text);
        Assert.True(second.Resumed);
        Assert.Equal(first.AgentId, second.AgentId);
    }

    [Fact]
    public async Task An_unrelated_task_gets_a_fresh_child()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);

        var second = await Spawn(scheduler, "Worker", "Write the release notes for the next version.");

        Assert.False(second.Resumed);
        Assert.NotEqual(first.AgentId, second.AgentId);
    }

    [Fact]
    public async Task A_changed_default_model_is_not_continued_by_an_old_child()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);
        Assert.False(first.IsError);

        // The settings page moved the Worker to another model: the next spawn must run that one, and a child that ran the old
        // model must not be continued - a continued instance keeps the model it started with.
        scheduler.SetCatalog(new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m2"), ["read"])]));
        var second = await Spawn(scheduler, "Worker", BadgeTask);

        Assert.False(second.Resumed);
        Assert.NotEqual(first.AgentId, second.AgentId);
        Assert.True(scheduler.TryGetInstance(second.AgentId, out var fresh));
        Assert.Equal(new ModelSettings("m2"), fresh.Definition.Model);
        Assert.True(scheduler.TryGetInstance(first.AgentId, out var old));
        Assert.Equal(new ModelSettings("m"), old.Definition.Model);
    }

    [Fact]
    public async Task A_child_whose_window_closed_is_history()
    {
        var clock = new Clock();
        var scheduler = Scheduler(clock, Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);

        // The window is one hour from the end of the run; a minute past it the context is stale and a fresh child is right.
        clock.Now += TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1);
        var second = await Spawn(scheduler, "Worker", BadgeTask);

        Assert.False(second.Resumed);
        Assert.NotEqual(first.AgentId, second.AgentId);
    }

    [Fact]
    public async Task A_child_that_is_still_running_is_left_alone()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var release = new TaskCompletionSource<AgentRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Runner = (instance, message, sink, ct) =>
        {
            instance.Add(message, 1);
            if (entered.TrySetResult())
            {
                // Only the first run is held open; the second spawn must be able to finish while it runs.
                return release.Task;
            }

            return Task.FromResult(new AgentRunResult("done", TokenUsage.Empty, StopReason.EndTurn));
        };

        var running = Spawn(scheduler, "Worker", BadgeTask);
        await entered.Task;

        // The same task, while the first child still holds its run: it cannot be continued, so this spawn starts a new one.
        var second = await Spawn(scheduler, "Worker", BadgeTask);
        Assert.False(second.Resumed);

        release.SetResult(new AgentRunResult("done", TokenUsage.Empty, StopReason.EndTurn));
        var first = await running;
        Assert.False(first.IsError);
        Assert.NotEqual(first.AgentId, second.AgentId);
    }

    [Fact]
    public async Task An_automation_child_is_never_picked_by_a_later_spawn()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);

        // `reuse: false` is how the automation host calls the scheduler: its child is nobody's next task.
        var second = await Spawn(scheduler, "Worker", BadgeTask, reuse: false);

        Assert.False(second.Resumed);
        Assert.NotEqual(first.AgentId, second.AgentId);
    }

    [Fact]
    public async Task A_chinese_task_on_the_same_topic_continues_the_idle_child()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", "把运行计数放进标签里，数字要居中");

        // A Chinese task arrives without word separators, so it matches through the terms of its adjacent characters: the
        // same topic worded differently shares several, and the child is continued instead of rebuilt.
        var second = await Spawn(scheduler, "Worker", "继续修标签里数字居中的问题，顺便看运行计数");

        Assert.True(second.Resumed);
        Assert.Equal(first.AgentId, second.AgentId);
    }

    [Fact]
    public async Task A_chinese_task_about_something_else_starts_a_fresh_child()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", "把运行计数放进标签里，数字要居中");

        var second = await Spawn(scheduler, "Worker", "重写工作区树的行高与缩进");

        Assert.False(second.Resumed);
        Assert.NotEqual(first.AgentId, second.AgentId);
    }

    [Fact]
    public async Task A_file_named_in_an_earlier_turn_still_counts()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);

        // A later run on the same child says nothing about the badge, so the newest exchange is unrelated - but the file it
        // already worked on is still in its history, and that is what a task about that file must find.
        await Spawn(scheduler, "Worker", "Write the release notes for the next version.", resumeId: first.AgentId);

        var third = await Spawn(scheduler, "Worker", "Look at SubAgentView.axaml again");

        Assert.True(third.Resumed);
        Assert.Equal(first.AgentId, third.AgentId);
    }

    [Fact]
    public async Task A_path_that_ends_in_a_separator_is_evidence_not_a_crash()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", "I updated src/Forge.App/Views/SubAgentView.axaml and tests/ as well.");

        // The run that ends in a separator used to index past the trimmed run and throw, which failed the whole spawn.
        var second = await Spawn(scheduler, "Worker", "Look at SubAgentView.axaml again");

        Assert.False(first.IsError, first.Text);
        Assert.False(second.IsError, second.Text);
        Assert.True(second.Resumed);
        Assert.Equal(first.AgentId, second.AgentId);
    }

    [Fact]
    public async Task A_rebuilt_host_keeps_the_children_it_can_still_continue()
    {
        var clock = new Clock();
        var kinds = Kind("Worker");
        var previous = Scheduler(clock, kinds);
        var first = await Spawn(previous, "Worker", BadgeTask);

        // A prompt reload builds a new host for the same session: its scheduler starts from an empty roster, so it takes the
        // living children over rather than handing out a fresh child of a kind that is sitting idle.
        var rebuilt = Scheduler(clock, kinds);
        rebuilt.TakeOverFrom(previous);

        var second = await Spawn(rebuilt, "Worker", BadgeTask);
        Assert.True(second.Resumed);
        Assert.Equal(first.AgentId, second.AgentId);

        // The replaced scheduler no longer answers for that child, and the id it handed out is not handed out again.
        Assert.False(previous.TryGetInstance(first.AgentId, out _));
        var next = await Spawn(rebuilt, "Worker", "Write the release notes for the next version.");
        Assert.NotEqual(first.AgentId, next.AgentId);
    }

    [Fact]
    public async Task A_model_override_spawn_never_reuses()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);

        // A resumed child keeps the model it started with, so an override can only mean a new child.
        var second = await Spawn(scheduler, "Worker", BadgeTask, model: new ModelSettings("other-model"));

        Assert.False(second.Resumed);
        Assert.NotEqual(first.AgentId, second.AgentId);
    }

    [Fact]
    public async Task Another_kind_is_never_picked()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"), Kind("Scout"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);

        var second = await Spawn(scheduler, "Scout", BadgeTask);

        Assert.False(second.Resumed);
        Assert.NotEqual(first.AgentId, second.AgentId);
    }

    [Fact]
    public void One_shared_file_is_enough_and_one_shared_term_is_not()
    {
        // The threshold is 2: a file counts 3, a bare identifier 1.
        Assert.Equal(3, SubAgentAffinity.Score(
            "centre the count in SubAgentView.axaml", SubAgentAffinity.Read("SubAgentView.axaml")));
        Assert.Equal(1, SubAgentAffinity.Score("refactor the composer", SubAgentAffinity.Read("the composer split")));
        Assert.Equal(2, SubAgentAffinity.Score("refactor composer split", SubAgentAffinity.Read("composer split")));
        // A file named in the candidate's answer counts like one named in its task: the report is where a child says what it
        // touched.
        Assert.Equal(3, SubAgentAffinity.Score("fix the badge in SubAgentView.axaml", SubAgentAffinity.Read("I changed SubAgentView.axaml.")));
        // A Chinese sentence has no spaces, so its terms are the adjacent character pairs: two tasks on one topic share
        // several and clear the threshold, one shared pair does not.
        Assert.Equal(2, SubAgentAffinity.Score("把徽标居中", SubAgentAffinity.Read("徽标要居中显示")));
        Assert.Equal(1, SubAgentAffinity.Score("修复徽标", SubAgentAffinity.Read("徽标旁边加个提示")));
        // One CJK character alone names nothing.
        Assert.Equal(0, SubAgentAffinity.Score("字", SubAgentAffinity.Read("字")));
        // A fenced json report says how a review ended, not what it was about: it never counts as topic evidence.
        Assert.True(SubAgentAffinity.Read("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```").IsEmpty);
        Assert.Equal(1, SubAgentAffinity.Score("fix the badge", SubAgentAffinity.Read("```json\n{\"verdict\":\"approve\"}\n```\nThe badge was fixed in SubAgentView.axaml.")));
    }

    [Fact]
    public async Task Harness_wrapper_blocks_in_candidate_history_do_not_trigger_unrelated_reuse()
    {
        var clock = new Clock();
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([Kind("Scout")]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { SubAgentReuseClock = clock, MaxSubAgentDepth = 2 });

        scheduler.Runner = (instance, message, _, _) =>
        {
            // Simulate a dynamic <forge-context> title nudge and <system-reminder> carried on the child's history.
            instance.Add(
                ChatMessage.User(
                    "Read package.json and report its name.\n\n"
                    + "<forge-context>\nSession title: this chat is still unnamed. Call `set_title`.\n</forge-context>\n"
                    + "<system-reminder>spec notice</system-reminder>"),
                1);
            instance.Add(ChatMessage.Assistant("Lines: 16; specs directory also exists at root."), 2);
            return Task.FromResult(new AgentRunResult("Lines: 16.", TokenUsage.Empty, StopReason.EndTurn));
        };

        var first = await Spawn(scheduler, "Scout", "Read package.json and report its name.");
        var second = await Spawn(scheduler, "Scout", "Summarize each file's frontmatter id and title in specs/.");

        // "specs" alone scores 1 (< threshold 2); "title" inside <forge-context> must be stripped and not contribute +1.
        Assert.False(second.Resumed);
        Assert.NotEqual(first.AgentId, second.AgentId);
    }

    [Fact]
    public async Task FollowUp_preserves_prior_completed_answer_segments_while_steer_replaces_active_segment()
    {
        var followUpStep = 0;
        AgentHost? host = null;
        string? childId = null;
        using var followHost = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new ScriptedLoopProvider(request =>
            {
                var step = Interlocked.Increment(ref followUpStep);
                if (step == 1)
                {
                    Assert.Equal(SubAgentControlResult.Accepted, host!.SubAgentControl.FollowUp(childId!, "Now list root entries."));
                    return new ChatMessage(MessageRole.Assistant, [new TextBlock("Lines: 16; name: js-nodelete")]);
                }

                return new ChatMessage(MessageRole.Assistant, [new TextBlock("28 entries at workspace root.")]);
            }),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
        });
        host = followHost;

        var sink = new Sink();
        var followOutcome = await SpawnWithHostAsync(followHost, sink, id => childId = id);
        Assert.False(followOutcome.IsError);
        Assert.Equal("Lines: 16; name: js-nodelete\n\n28 entries at workspace root.", followOutcome.Text);

        var steerStep = 0;
        using var steerHost = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new ScriptedLoopProvider(request =>
            {
                var step = Interlocked.Increment(ref steerStep);
                if (step == 1)
                {
                    Assert.Equal(SubAgentControlResult.Accepted, host!.SubAgentControl.Steer(childId!, "Use the updated file."));
                    return new ChatMessage(MessageRole.Assistant, [new TextBlock("Stale draft answer.")]);
                }

                return new ChatMessage(MessageRole.Assistant, [new TextBlock("Updated final answer.")]);
            }),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
        });
        host = steerHost;
        var steerOutcome = await SpawnWithHostAsync(steerHost, new Sink(), id => childId = id);
        Assert.False(steerOutcome.IsError);
        Assert.Equal("Updated final answer.", steerOutcome.Text);

        // Phase-1 text survives when a follow-up phase calls a tool silently and is stopped mid-flight.
        var stopStep = 0;
        AgentHost? stopHost = null;
        string? stopChildId = null;
        stopHost = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new ScriptedLoopProvider(request =>
            {
                var step = Interlocked.Increment(ref stopStep);
                if (step == 1)
                {
                    Assert.Equal(SubAgentControlResult.Accepted, stopHost!.SubAgentControl.FollowUp(stopChildId!, "Do silent check."));
                    return new ChatMessage(MessageRole.Assistant, [new TextBlock("Phase-1 core finding.")]);
                }

                return new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("t1", "read", "{}")]);
            }),
            Tools = [new StubStopReadTool(() => Assert.Equal(SubAgentControlResult.Accepted, stopHost!.SubAgentControl.Stop(stopChildId!, "stop now")))],
            Layers = new PromptLayers("sys", null, null),
        });
        using (stopHost)
        {
            var stoppedOutcome = await SpawnWithHostAsync(stopHost, new Sink(), id => stopChildId = id);
            Assert.Contains("Phase-1 core finding.", stoppedOutcome.Text, StringComparison.Ordinal);
        }
    }

    // forge-core/R12
    [Fact]
    public async Task Failed_subagent_preserves_streamed_output_and_resumed_zero_output_failure_does_not_leak_previous_run()
    {
        var call = 0;
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new StreamingOutcomeProvider((request, ct) =>
            {
                var step = Interlocked.Increment(ref call);
                return step switch
                {
                    1 => PartialThenFail("first chunk ", "second chunk", "stream broke"),
                    2 => CompleteAnswer("previous turn answer"),
                    _ => FailImmediately("upstream down"),
                };
            }),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
        });

        var root = host.CreateRoot("root", "wd");
        var context = new ToolContext(root.SessionId, root.WorkingDirectory, root.Depth);

        // 1. Mid-stream failure keeps the text streamed during this run.
        var failed = await host.SubAgents.SpawnAsync(
            "Scout",
            "Inspect streaming failure",
            resumeId: null,
            context,
            new Sink(),
            root.Id,
            TestContext.Current.CancellationToken);
        Assert.True(failed.IsError);
        Assert.Equal(
            $"Sub-agent '{failed.AgentId}' failed: stream broke\nPartial output before failure:\nfirst chunk second chunk",
            failed.Text);

        // 2. Resumed child that fails before streaming any text never leaks the previous run's answer.
        var succeeded = await host.SubAgents.SpawnAsync(
            "Scout",
            "Read src/App.cs",
            resumeId: null,
            context,
            new Sink(),
            root.Id,
            TestContext.Current.CancellationToken);
        Assert.False(succeeded.IsError);
        Assert.Equal("previous turn answer", succeeded.Text);

        var resumedFailure = await host.SubAgents.SpawnAsync(
            "Scout",
            "Follow up on src/App.cs",
            resumeId: succeeded.AgentId,
            context,
            new Sink(),
            root.Id,
            TestContext.Current.CancellationToken);
        Assert.True(resumedFailure.IsError);
        Assert.Equal($"Sub-agent '{succeeded.AgentId}' failed: upstream down", resumedFailure.Text);
        Assert.DoesNotContain("previous turn answer", resumedFailure.Text, StringComparison.Ordinal);

        static async IAsyncEnumerable<ChatStreamEvent> PartialThenFail(string first, string second, string error)
        {
            await Task.CompletedTask;
            yield return new TextDelta(first);
            yield return new TextDelta(second);
            throw new ProviderException(error, retryable: false);
        }

        static async IAsyncEnumerable<ChatStreamEvent> CompleteAnswer(string text)
        {
            await Task.CompletedTask;
            yield return new TextDelta(text);
            yield return new MessageCompleted(ChatMessage.Assistant(text), TokenUsage.Empty, StopReason.EndTurn);
        }

        static IAsyncEnumerable<ChatStreamEvent> FailImmediately(string error) =>
            new ThrowingStream(new ProviderException(error, retryable: false));
    }

    private sealed class ThrowingStream(Exception error) : IAsyncEnumerable<ChatStreamEvent>
    {
        public IAsyncEnumerator<ChatStreamEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new ThrowingEnumerator(error);

        private sealed class ThrowingEnumerator(Exception error) : IAsyncEnumerator<ChatStreamEvent>
        {
            public ChatStreamEvent Current => throw error;

            public ValueTask<bool> MoveNextAsync() => ValueTask.FromException<bool>(error);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class StreamingOutcomeProvider(Func<ChatRequest, CancellationToken, IAsyncEnumerable<ChatStreamEvent>> stream) : IChatProvider
    {
        public string Id => "streaming-outcome";

        public IAsyncEnumerable<ChatStreamEvent> StreamAsync(ChatRequest request, CancellationToken ct) => stream(request, ct);
    }

    private sealed class StubStopReadTool(Action onInvoke) : ITool
    {
        public ToolDefinition Definition { get; } = new("read", "read", """{"type":"object","properties":{}}""");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            onInvoke();
            return ValueTask.FromResult(new ToolResult("partial read"));
        }
    }

    private static async Task<ChildAgentResult> SpawnWithHostAsync(AgentHost host, Sink sink, Action<string> captureId)
    {
        var scheduler = new TrackingSink(sink, evt =>
        {
            if (evt is AgentSubAgentStarted started)
            {
                captureId(started.ChildId);
            }
        });
        var root = host.CreateRoot("root", "wd");
        return await host.SpawnChildAsync(root, "Scout", "Read package.json", scheduler, CancellationToken.None);
    }

    private sealed class TrackingSink(IAgentEventSink inner, Action<AgentEvent> onEvent) : IAgentEventSink
    {
        public void Emit(AgentEvent value)
        {
            onEvent(value);
            inner.Emit(value);
        }
    }

    private sealed class ScriptedLoopProvider(Func<ChatRequest, ChatMessage> respond) : IChatProvider
    {
        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var message = respond(request);
            foreach (var block in message.Content.OfType<TextBlock>())
            {
                yield return new TextDelta(block.Text);
            }

            yield return new MessageCompleted(message, TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    [Fact]
    public async Task Expired_idle_model_subagents_are_evicted_without_reusing_ids_and_are_not_carried_on_TakeOverFrom()
    {
        var clock = new Clock();
        var kinds = new[] { Kind("Worker") };
        var scheduler = Scheduler(clock, kinds);

        var first = await Spawn(scheduler, "Worker", BadgeTask);
        var automation = await Spawn(scheduler, "Worker", "Nightly automation check.", reuse: false);
        Assert.True(scheduler.TryGetInstance(first.AgentId, out _));
        Assert.True(scheduler.TryGetInstance(automation.AgentId, out _));

        clock.Now += new AgentOptions().SubAgentReuseWindow + TimeSpan.FromMinutes(1);

        var second = await Spawn(scheduler, "Worker", "Write the release notes for the next version.");
        Assert.False(second.Resumed);
        Assert.NotEqual(first.AgentId, second.AgentId);
        Assert.False(scheduler.TryGetInstance(first.AgentId, out _));
        Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.Stop(first.AgentId, null));
        Assert.True(scheduler.TryGetInstance(automation.AgentId, out _));
        Assert.True(scheduler.TryGetInstance(second.AgentId, out _));

        // Explicit resumeId on an expired reusable child deterministically fails once its window has closed.
        var resumeExpired = await Spawn(scheduler, "Worker", "Try to resume expired child.", resumeId: first.AgentId);
        Assert.True(resumeExpired.IsError);

        // Advance past the reuse window for the second child too and verify TakeOverFrom drops its instance while
        // preserving AlreadyFinished semantics.
        clock.Now += new AgentOptions().SubAgentReuseWindow + TimeSpan.FromMinutes(1);
        var rebuilt = Scheduler(clock, kinds);
        rebuilt.TakeOverFrom(scheduler);
        Assert.False(rebuilt.TryGetInstance(second.AgentId, out _));
        Assert.Equal(SubAgentControlResult.AlreadyFinished, rebuilt.Stop(second.AgentId, null));
        Assert.Equal(SubAgentControlResult.AlreadyFinished, rebuilt.Stop(first.AgentId, null));
        Assert.True(rebuilt.TryGetInstance(automation.AgentId, out _));
    }

    [Fact]
    public async Task Spawn_agent_tool_advertises_resumed_background_reuse_and_honors_fresh()
    {
        var clock = new Clock();
        var scheduler = Scheduler(clock, Kind("Worker"));
        var reports = new List<BackgroundChildReport>();
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        scheduler.BackgroundReports = report =>
        {
            reports.Add(report);
            var n = Interlocked.Increment(ref count);
            if (n == 1) firstDone.TrySetResult();
            else if (n == 2) secondDone.TrySetResult();
            else if (n == 3) thirdDone.TrySetResult();
            return ValueTask.CompletedTask;
        };

        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: null, reviewArguments: false);
        Assert.Contains("\"fresh\"", tool.Definition.InputSchemaJson, StringComparison.Ordinal);
        Assert.Contains("reuse", tool.Definition.Description, StringComparison.OrdinalIgnoreCase);

        var pool = new AgentSlotPool(4);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var context = new ToolContext("session", "wd") { AgentId = "main", AgentName = "main", MessageSeq = 4 };

        var start1 = await tool.InvokeAsync(
            new ToolCall("c1", SpawnAgentTool.Name, $$"""{"kind":"Worker","task":"{{BadgeTask}}"}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.False(start1.IsError, start1.Content);
        Assert.Contains("Started Worker 'Worker-1'", start1.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("· resumed", start1.Content, StringComparison.Ordinal);
        await firstDone.Task;
        Assert.True(reports[0].Reusable);

        // Same file -> background auto-reuse announces Resumed in the opening sentence, with no trailing agentId fact.
        var start2 = await tool.InvokeAsync(
            new ToolCall("c2", SpawnAgentTool.Name, """{"kind":"Worker","task":"Verify src/Forge.App/Views/SubAgentView.axaml alignment."}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.False(start2.IsError, start2.Content);
        Assert.Contains("Resumed Worker 'Worker-1'", start2.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("[--- agentId:", start2.Content, StringComparison.Ordinal);
        await secondDone.Task;

        // `fresh: true` bypasses auto-reuse and allocates a fresh child despite overlapping files.
        var start3 = await tool.InvokeAsync(
            new ToolCall("c3", SpawnAgentTool.Name, """{"kind":"Worker","task":"Fresh check of SubAgentView.axaml.","fresh":true}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.False(start3.IsError, start3.Content);
        Assert.Contains("Started Worker 'Worker-2'", start3.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("· resumed", start3.Content, StringComparison.Ordinal);
        await thirdDone.Task;

        // `fresh: true` cannot be combined with `resumeId`.
        var invalid = await tool.InvokeAsync(
            new ToolCall("c4", SpawnAgentTool.Name, """{"kind":"Worker","task":"x","resumeId":"Worker-1","fresh":true}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.True(invalid.IsError);
        Assert.Contains("cannot combine 'fresh' with 'resumeId'", invalid.Content, StringComparison.Ordinal);
    }

    // forge-core-loop/「没给 resumeId 时自动复用」
    [Fact]
    public async Task An_identical_effective_model_and_thinking_override_auto_reuses_and_differing_thinking_starts_new()
    {
        var clock = new Clock();
        var scheduler = Scheduler(clock, Kind("Worker"));
        var overrideHigh = new ModelSettings("override-model", ThinkingEffort.High, 4096, "p1");
        var overrideLow = new ModelSettings("override-model", ThinkingEffort.Low, 4096, "p1");

        var first = await Spawn(scheduler, "Worker", BadgeTask, model: overrideHigh);
        clock.Now += TimeSpan.FromMinutes(5);
        var second = await Spawn(scheduler, "Worker", BadgeTask, model: overrideHigh);
        var third = await Spawn(scheduler, "Worker", BadgeTask, model: overrideLow);

        Assert.False(first.IsError, first.Text);
        Assert.False(first.Resumed);
        Assert.True(second.Resumed);
        Assert.Equal(first.AgentId, second.AgentId);
        Assert.False(third.Resumed);
        Assert.NotEqual(first.AgentId, third.AgentId);
    }

    // forge-core-loop/「没给 resumeId 时自动复用」, forge-core-loop/「回执消息」
    [Fact]
    public async Task An_empty_assistant_context_child_is_excluded_from_auto_reuse_and_reusable_report()
    {
        var clock = new Clock();
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([Kind("Worker")]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { SubAgentReuseClock = clock, MaxSubAgentDepth = 2 });

        var run = 0;
        scheduler.Runner = (instance, message, sink, ct) =>
        {
            run++;
            instance.Add(message, 1);
            if (run == 1)
            {
                // First child ends with zero assistant output/tool calls (failed empty shell).
                return Task.FromResult(new AgentRunResult(string.Empty, TokenUsage.Empty, StopReason.EndTurn));
            }

            instance.Add(ChatMessage.Assistant("done."), 2);
            return Task.FromResult(new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn));
        };

        var reports = new List<BackgroundChildReport>();
        var firstReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reports.Add(report);
            firstReport.TrySetResult();
            return ValueTask.CompletedTask;
        };

        var pool = new AgentSlotPool(4);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var context = new ToolContext("session", "wd") { AgentId = "main", AgentName = "main", MessageSeq = 4 };
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: null, reviewArguments: false);

        var start1 = await tool.InvokeAsync(
            new ToolCall("c1", SpawnAgentTool.Name, $$"""{"kind":"Worker","task":"{{BadgeTask}}"}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.False(start1.IsError, start1.Content);
        await firstReport.Task;

        Assert.False(reports[0].Reusable);
        var formatted = SessionReplies.BuildChildReport(
            reports[0].Kind,
            reports[0].AgentId,
            reports[0].Status,
            reports[0].Reason,
            reports[0].PromptSeq,
            reports[0].Report,
            reusable: reports[0].Reusable);
        Assert.DoesNotContain("可复用", formatted, StringComparison.Ordinal);

        // Next spawn with overlapping files must NOT reuse the empty-context child.
        var next = await Spawn(scheduler, "Worker", BadgeTask);
        Assert.False(next.Resumed);
        Assert.Equal("Worker-2", next.AgentId);
    }

    // forge-core-loop/「回执消息」, forge-core-sessions/R8
    [Fact]
    public async Task Eligible_background_worker_and_reviewer_emit_shortest_reusable_header_and_respect_ineligible_cases()
    {
        var clock = new Clock();
        var scheduler = Scheduler(clock, Kind("Worker"), Kind("Reviewer"));
        var reports = new List<BackgroundChildReport>();
        var waiters = new Queue<TaskCompletionSource>();
        var delivered = 0;
        scheduler.BackgroundReports = report =>
        {
            lock (reports)
            {
                reports.Add(report);
                delivered++;
                if (waiters.Count > 0)
                {
                    delivered--;
                    waiters.Dequeue().TrySetResult();
                }
            }

            return ValueTask.CompletedTask;
        };

        Task WaitNextAsync()
        {
            lock (reports)
            {
                if (delivered > 0)
                {
                    delivered--;
                    return Task.CompletedTask;
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Enqueue(tcs);
                return tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }
        }

        var ct = TestContext.Current.CancellationToken;
        var context = new ToolContext("session", "wd") { AgentId = "main", AgentName = "main", MessageSeq = 7 };
        await scheduler.StartBackgroundAsync("Worker", BadgeTask, resumeId: null, context, new Sink(), "main", model: new ModelSettings("claude-opus-4-6"), ct: ct);
        await WaitNextAsync();
        await scheduler.StartBackgroundAsync("Reviewer", BadgeTask, resumeId: null, context, new Sink(), "main", ct: ct);
        await WaitNextAsync();
        await scheduler.StartBackgroundAsync("Worker", BadgeTask, resumeId: null, context, new Sink(), "main", reuse: false, ct: ct);
        await WaitNextAsync();

        Assert.Equal(3, reports.Count);
        Assert.True(reports[0].Reusable);
        Assert.True(reports[1].Reusable);
        Assert.False(reports[2].Reusable);

        var workerHeader = SessionReplies.BuildChildReport(
            reports[0].Kind,
            reports[0].AgentId,
            reports[0].Status,
            reports[0].Reason,
            reports[0].PromptSeq,
            reports[0].Report,
            reusable: reports[0].Reusable).Split('\n')[0];
        Assert.StartsWith("<system-reminder>会话回复 · 子 Agent Worker-1 (Worker) · 状态:完成", workerHeader, StringComparison.Ordinal);
        Assert.EndsWith(" · 可复用</system-reminder>", workerHeader, StringComparison.Ordinal);
        Assert.Equal(workerHeader.IndexOf("Worker-1", StringComparison.Ordinal), workerHeader.LastIndexOf("Worker-1", StringComparison.Ordinal));
        Assert.DoesNotContain("resumeId:", workerHeader, StringComparison.Ordinal);
        Assert.DoesNotContain("claude-opus-4-6", workerHeader, StringComparison.Ordinal);

        var reviewerHeader = SessionReplies.BuildChildReport(
            reports[1].Kind,
            reports[1].AgentId,
            reports[1].Status,
            reports[1].Reason,
            reports[1].PromptSeq,
            reports[1].Report,
            reusable: reports[1].Reusable).Split('\n')[0];
        Assert.StartsWith("<system-reminder>会话回复 · 子 Agent Reviewer-1 (Reviewer) · 状态:完成", reviewerHeader, StringComparison.Ordinal);
        Assert.EndsWith(" · 可复用</system-reminder>", reviewerHeader, StringComparison.Ordinal);
        Assert.Equal(reviewerHeader.IndexOf("Reviewer-1", StringComparison.Ordinal), reviewerHeader.LastIndexOf("Reviewer-1", StringComparison.Ordinal));

        var freshHeader = SessionReplies.BuildChildReport(
            reports[2].Kind,
            reports[2].AgentId,
            reports[2].Status,
            reports[2].Reason,
            reports[2].PromptSeq,
            reports[2].Report,
            reusable: reports[2].Reusable).Split('\n')[0];
        Assert.DoesNotContain("可复用", freshHeader, StringComparison.Ordinal);
    }

    private static SubAgentScheduler Scheduler(TimeProvider clock, params AgentDefinition[] kinds)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog(kinds),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { SubAgentReuseClock = clock, MaxSubAgentDepth = 2 });

        // A stand-in for the loop: it records the exchange the affinity reader looks at, and answers at once.
        scheduler.Runner = (instance, message, sink, ct) =>
        {
            instance.Add(message, 1);
            instance.Add(ChatMessage.Assistant("done."), 2);
            return Task.FromResult(new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn));
        };
        return scheduler;
    }

    private static AgentDefinition Kind(string name) =>
        new(name, "d", "p", new ModelSettings("m"), ["read"]);

    private static Task<SubAgentOutcome> Spawn(
        SubAgentScheduler scheduler,
        string kind,
        string task,
        bool reuse = true,
        ModelSettings? model = null,
        string? resumeId = null) =>
        scheduler.SpawnAsync(
            kind,
            task,
            resumeId: resumeId,
            new ToolContext("session", "wd", 0),
            new Sink(),
            "main",
            CancellationToken.None,
            model: model,
            reuse: reuse);
}
