using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A <c>spawn_agent</c> hands the task to an idle child of the same kind and model instead of starting a new one: the
/// child's conversation and its provider-side prompt cache are the two things a fresh child would have to rebuild. These
/// pin the selection rules — same kind, the model's own, idle, inside the reuse window, most recently finished first —
/// plus the escape hatches that must never reuse (a mismatched model override, an automation child), and the roster a
/// rebuilt host takes over.
/// </summary>
public sealed class SubAgentReuseTests
{
    private const string BadgeTask =
        "Fix the run count in src/Forge.App/UI/Controls/ForgeTranscript.cs so the digit is centred in its badge.";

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
    public async Task An_idle_child_of_the_same_kind_and_model_is_continued()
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
    public async Task An_unrelated_task_continues_the_most_recently_finished_idle_child()
    {
        var clock = new Clock();
        var scheduler = Scheduler(clock, Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);
        Assert.False(first.IsError, first.Text);

        // A second idle child of the same kind and model, started with auto-reuse off, finishes later than the first.
        clock.Now += TimeSpan.FromMinutes(5);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = _ =>
        {
            finished.TrySetResult();
            return ValueTask.CompletedTask;
        };
        var second = await scheduler.StartBackgroundAsync(
            "Worker",
            "Write the release notes for the next version.",
            resumeId: null,
            new ToolContext("session", "wd", 0),
            new Sink(),
            "main",
            allowAutoReuse: false,
            ct: TestContext.Current.CancellationToken);
        Assert.Null(second.Refusal);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Neither topic overlap nor a shared file decides: a plain spawn takes the most recently finished idle child.
        var third = await Spawn(scheduler, "Worker", "List printer queue jobs and summarize failed jobs.");
        Assert.True(third.Resumed);
        Assert.Equal(second.AgentId, third.AgentId);
        Assert.NotEqual(first.AgentId, third.AgentId);
    }

    [Fact]
    public async Task A_changed_default_model_is_not_continued_by_an_old_child()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);
        Assert.False(first.IsError);

        // The settings page moved the Worker to another model: the next spawn must run that one, and a child that ran the old
        // model must not be continued - a continued instance keeps the model it started with.
        scheduler.SetCatalog(new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m2"), ToolPermissions.FromAllowList(["read"]))]));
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

        // The replaced scheduler no longer answers for that child, and a fresh child gets an id the old one never handed out.
        Assert.False(previous.TryGetInstance(first.AgentId, out _));
        var next = await Spawn(rebuilt, "Worker", "Write the release notes for the next version.", model: new ModelSettings("other-model"));
        Assert.False(next.Resumed);
        Assert.Equal("Worker-2", next.AgentId);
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
        Assert.False(scheduler.TryGetInstance(automation.AgentId, out _));
        Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.Stop(automation.AgentId, null));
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
        Assert.False(rebuilt.TryGetInstance(automation.AgentId, out _));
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

        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: null, stepReviews: false);
        Assert.Contains("\"fresh\"", tool.Definition.InputSchemaJson, StringComparison.Ordinal);
        Assert.Contains("reuse", tool.Definition.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("action: \"list\"", tool.Definition.Description, StringComparison.Ordinal);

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
        Assert.True(scheduler.IsSubAgentResumable(reports[0].AgentId));

        // A plain second spawn auto-reuses the idle child and announces Resumed in the opening sentence, with no trailing agentId fact.
        var start2 = await tool.InvokeAsync(
            new ToolCall("c2", SpawnAgentTool.Name, """{"kind":"Worker","task":"Verify src/Forge.App/UI/Controls/ForgeTranscript.cs alignment."}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.False(start2.IsError, start2.Content);
        Assert.Contains("Resumed Worker 'Worker-1'", start2.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("[--- agentId:", start2.Content, StringComparison.Ordinal);
        await secondDone.Task;

        // `fresh: true` bypasses auto-reuse and allocates a fresh child.
        var start3 = await tool.InvokeAsync(
            new ToolCall("c3", SpawnAgentTool.Name, """{"kind":"Worker","task":"Fresh check of ForgeTranscript.cs.","fresh":true}"""),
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

    [Fact]
    public async Task Background_worker_and_reviewer_reports_carry_a_short_subagent_header()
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
        var workerHeader = SessionReplies.BuildChildReport(
            reports[0].ChildSessionId,
            reports[0].Kind,
            reports[0].Status,
            reports[0].Reason,
            reports[0].Report,
            agentId: reports[0].AgentId).Split('\n')[0];
        Assert.StartsWith("<background-result kind=\"subagent\" sessionID=\"", workerHeader, StringComparison.Ordinal);
        Assert.EndsWith("\" agent=\"Worker-1\" state=\"completed\" description=\"Worker\">", workerHeader, StringComparison.Ordinal);
        Assert.DoesNotContain("claude-opus-4-6", workerHeader, StringComparison.Ordinal);

        var reviewerHeader = SessionReplies.BuildChildReport(
            reports[1].ChildSessionId,
            reports[1].Kind,
            reports[1].Status,
            reports[1].Reason,
            reports[1].Report,
            agentId: reports[1].AgentId).Split('\n')[0];
        Assert.StartsWith("<background-result kind=\"subagent\" sessionID=\"", reviewerHeader, StringComparison.Ordinal);
        Assert.EndsWith("\" agent=\"Reviewer-1\" state=\"completed\" description=\"Reviewer\">", reviewerHeader, StringComparison.Ordinal);

        var freshHeader = SessionReplies.BuildChildReport(
            reports[2].ChildSessionId,
            reports[2].Kind,
            reports[2].Status,
            reports[2].Reason,
            reports[2].Report,
            agentId: reports[2].AgentId).Split('\n')[0];
        Assert.StartsWith("<background-result kind=\"subagent\" ", freshHeader, StringComparison.Ordinal);
        Assert.EndsWith("\" agent=\"Worker-2\" state=\"completed\" description=\"Worker\">", freshHeader, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_finished_child_can_be_resumed_by_its_session_id_from_the_report()
    {
        var scheduler = Scheduler(new Clock(), Kind("Worker"));
        var first = await Spawn(scheduler, "Worker", BadgeTask);
        Assert.False(first.IsError, first.Text);
        Assert.True(scheduler.TryGetInstance(first.AgentId, out var child));

        var second = await Spawn(scheduler, "Worker", BadgeTask + " Keep the badge centred.", resumeId: child.SessionId);

        Assert.False(second.IsError, second.Text);
        Assert.Equal(first.AgentId, second.AgentId);
        Assert.True(scheduler.TryGetInstance(child.SessionId, out var resolved));
        Assert.Same(child, resolved);
        Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.Stop(child.SessionId, null));
    }

    [Fact]
    public async Task Reuse_identity_is_provider_model_and_thinking_without_the_output_cap()
    {
        var clock = new Clock();
        var scheduler = ConfiguredScheduler(clock, static o => o with { DefaultProviderId = static () => "p1" }, Kind("Worker"));

        var first = await Spawn(scheduler, "Worker", BadgeTask, model: new ModelSettings("m", ThinkingEffort.High, 4096, "p1"));
        Assert.False(first.IsError, first.Text);

        // Same provider/model/thinking with another output cap is still the same child; a null provider names the default provider.
        var otherCap = await Spawn(scheduler, "Worker", BadgeTask, model: new ModelSettings("m", ThinkingEffort.High, null, "p1"));
        Assert.True(otherCap.Resumed);
        Assert.Equal(first.AgentId, otherCap.AgentId);
        var defaultProvider = await Spawn(scheduler, "Worker", BadgeTask, model: new ModelSettings("m", ThinkingEffort.High, 1024, null));
        Assert.True(defaultProvider.Resumed);
        Assert.Equal(first.AgentId, defaultProvider.AgentId);

        // A different thinking step or provider is a different identity: a new child instead of the continued one.
        var otherThinking = await Spawn(scheduler, "Worker", BadgeTask, model: new ModelSettings("m", ThinkingEffort.Low, 4096, "p1"));
        Assert.False(otherThinking.Resumed);
        Assert.NotEqual(first.AgentId, otherThinking.AgentId);
        var otherProvider = await Spawn(scheduler, "Worker", BadgeTask, model: new ModelSettings("m", ThinkingEffort.High, 4096, "p2"));
        Assert.False(otherProvider.Resumed);
        Assert.NotEqual(first.AgentId, otherProvider.AgentId);
    }

    private static SubAgentScheduler ConfiguredScheduler(
        TimeProvider clock,
        Func<AgentOptions, AgentOptions> configure,
        params AgentDefinition[] kinds)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog(kinds),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            configure(new AgentOptions { SubAgentReuseClock = clock, MaxSubAgentDepth = 2 }));
        scheduler.Runner = (instance, message, sink, ct) =>
        {
            instance.Add(message, 1);
            instance.Add(ChatMessage.Assistant("done."), 2);
            return Task.FromResult(new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn));
        };
        return scheduler;
    }

    private static SubAgentScheduler Scheduler(TimeProvider clock, params AgentDefinition[] kinds)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog(kinds),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { SubAgentReuseClock = clock, MaxSubAgentDepth = 2 });

        // A stand-in for the loop: it appends the exchange as the real loop does, and answers at once.
        scheduler.Runner = (instance, message, sink, ct) =>
        {
            instance.Add(message, 1);
            instance.Add(ChatMessage.Assistant("done."), 2);
            return Task.FromResult(new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn));
        };
        return scheduler;
    }

    private static AgentDefinition Kind(string name) =>
        new(name, "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]));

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
