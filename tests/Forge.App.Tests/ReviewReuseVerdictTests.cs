using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A review that continues an earlier one still has to earn its own verdict. The review pipeline reads the report block out
/// of the text this run produced, so a continued Reviewer that says nothing about a verdict this time leaves the review
/// unstructured - never the approval its earlier run gave. That is the whole safety argument for letting reviewers into the
/// reuse pool, where the earlier verdict sits in the continued conversation.
/// </summary>
public sealed class ReviewReuseVerdictTests
{
    [Fact]
    public async Task A_continued_reviewer_cannot_carry_its_previous_verdict()
    {
        var ct = TestContext.Current.CancellationToken;
        var replies = new Queue<string>(["```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```", "Read the new diff again; nothing else stands out."]);
        var scheduler = Scheduler(replies);
        var conclusions = new Conclusions();
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: new ReviewRunner(scheduler, new ChangeSets(), conclusions: conclusions), reviewArguments: true);

        // A review runs in the background now, so each one is started and then waited for through its report: a second review
        // while the first is still reading would be a different reviewer and would make this case assert nothing.
        var reports = new Reports();
        scheduler.BackgroundReports = _ =>
        {
            reports.Deliver();
            return ValueTask.CompletedTask;
        };

        // Two permits: the caller keeps its own while the background reviewer takes one of its own.
        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using (AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!))
        {
            var context = new ToolContext("session", "wd") { AgentId = "main", AgentName = "main" };
            var arguments = """{"kind":"Reviewer","task":"Check the badge fix in SubAgentView.axaml."}""";
            Assert.False((await tool.InvokeAsync(new ToolCall("1", SpawnAgentTool.Name, arguments), context, ct)).IsError);
            await reports.NextAsync(ct);
            Assert.False((await tool.InvokeAsync(new ToolCall("2", SpawnAgentTool.Name, arguments), context, ct)).IsError);
            await reports.NextAsync(ct);
        }

        Assert.Equal(2, conclusions.Recorded.Count);
        Assert.Equal(ReviewConclusionOutcome.Approve, conclusions.Recorded[0].Outcome);
        Assert.Equal(ReviewConclusionOutcome.Unstructured, conclusions.Recorded[1].Outcome);

        // The second review was handed to the reviewer the first one used: that continuation is what this test is about.
        Assert.Single(scheduler.Instances);
    }

    // forge-core-loop/「Reviewer」, forge-core-sessions/「流程只有一个实现」
    [Fact]
    public async Task A_reviewer_with_identical_model_override_auto_reuses_and_differing_override_starts_new()
    {
        var ct = TestContext.Current.CancellationToken;
        var replies = new Queue<string>([
            "```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```",
            "Read the new diff again; no verdict emitted.",
            "```json\n{\"verdict\":\"request_changes\",\"findings\":[{\"severity\":\"major\",\"path\":\"src/Forge.App/Views/SubAgentView.axaml\",\"body\":\"Fix this.\"}]}\n```",
        ]);
        var scheduler = Scheduler(replies);
        var conclusions = new Conclusions();
        var deliveredReports = new List<BackgroundChildReport>();
        var reports = new Reports();
        scheduler.BackgroundReports = report =>
        {
            deliveredReports.Add(report);
            reports.Deliver();
            return ValueTask.CompletedTask;
        };

        var tool = new SpawnAgentTool(
            scheduler,
            scheduler.Kinds,
            spawnModels: req => SpawnModelChoice.Resolved(new ModelSettings(
                req.Model ?? "m",
                string.Equals(req.Thinking, "low", StringComparison.OrdinalIgnoreCase) ? ThinkingEffort.Low : ThinkingEffort.High,
                null,
                "probe")),
            reviewRunner: new ReviewRunner(scheduler, new ChangeSets(), conclusions: conclusions),
            reviewArguments: true);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using (AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!))
        {
            var context = new ToolContext("session", "wd") { AgentId = "main", AgentName = "main", MessageSeq = 1 };

            var first = await tool.InvokeAsync(
                new ToolCall("1", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check SubAgentView.axaml.","model":"m-1","thinking":"high"}"""),
                context,
                ct);
            Assert.False(first.IsError, first.Content);
            Assert.StartsWith("Review started: Reviewer 'Reviewer-1'", first.Content, StringComparison.Ordinal);
            await reports.NextAsync(ct);

            var second = await tool.InvokeAsync(
                new ToolCall("2", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Re-check SubAgentView.axaml.","model":"m-1","thinking":"high"}"""),
                context,
                ct);
            Assert.False(second.IsError, second.Content);
            Assert.StartsWith("Review resumed: Reviewer 'Reviewer-1' (session ", second.Content, StringComparison.Ordinal);
            Assert.Contains(", keeping prior context) is reading ", second.Content, StringComparison.Ordinal);
            await reports.NextAsync(ct);

            var third = await tool.InvokeAsync(
                new ToolCall("3", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check SubAgentView.axaml at low effort.","model":"m-1","thinking":"low"}"""),
                context,
                ct);
            Assert.False(third.IsError, third.Content);
            Assert.StartsWith("Review started: Reviewer 'Reviewer-2'", third.Content, StringComparison.Ordinal);
            await reports.NextAsync(ct);
        }

        Assert.Equal(2, scheduler.Instances.Count);
        Assert.Equal([ReviewConclusionOutcome.Approve, ReviewConclusionOutcome.Unstructured, ReviewConclusionOutcome.RequestChanges],
            conclusions.Recorded.Select(r => r.Outcome));
        Assert.All(deliveredReports, report => Assert.True(report.Reusable));
    }

    // forge-core-loop/「Reviewer」, forge-core-sessions/「流程只有一个实现」
    [Fact]
    public async Task A_reviewer_supports_explicit_resumeId_and_fresh_through_the_review_pipeline()
    {
        var ct = TestContext.Current.CancellationToken;
        var replies = new Queue<string>([
            "```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```",
            "```json\n{\"verdict\":\"request_changes\",\"findings\":[{\"severity\":\"major\",\"path\":\"a.cs\",\"startLine\":1,\"body\":\"Fix this.\"}]}\n```",
            "```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```",
        ]);
        var scheduler = Scheduler(replies);
        var conclusions = new Conclusions();
        var changeSets = new ChangeSets();
        var deliveredReports = new List<BackgroundChildReport>();
        var reports = new Reports();
        scheduler.BackgroundReports = report =>
        {
            deliveredReports.Add(report);
            reports.Deliver();
            return ValueTask.CompletedTask;
        };

        var tool = new SpawnAgentTool(
            scheduler,
            scheduler.Kinds,
            spawnModels: _ => SpawnModelChoice.Resolved(new ModelSettings("m-2")),
            reviewRunner: new ReviewRunner(scheduler, changeSets, conclusions: conclusions),
            reviewArguments: true);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using (AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!))
        {
            var context = new ToolContext("session", "wd") { AgentId = "main", AgentName = "main", MessageSeq = 2 };

            var first = await tool.InvokeAsync(
                new ToolCall("1", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check SubAgentView.axaml."}"""),
                context,
                ct);
            Assert.False(first.IsError, first.Content);
            await reports.NextAsync(ct);

            // Combining resumeId with model override or fresh must be refused before spawning.
            var badModel = await tool.InvokeAsync(
                new ToolCall("bad1", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"delta","resumeId":"Reviewer-1","model":"m-2"}"""),
                context,
                ct);
            Assert.True(badModel.IsError);
            var badFresh = await tool.InvokeAsync(
                new ToolCall("bad2", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"delta","resumeId":"Reviewer-1","fresh":true}"""),
                context,
                ct);
            Assert.True(badFresh.IsError);

            // Explicit resumeId still goes through ReviewRunner (recomputes change set and parses fresh verdict).
            var resumed = await tool.InvokeAsync(
                new ToolCall("2", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check updated diff only.","resumeId":"Reviewer-1"}"""),
                context,
                ct);
            Assert.False(resumed.IsError, resumed.Content);
            Assert.StartsWith("Review resumed: Reviewer 'Reviewer-1' (session ", resumed.Content, StringComparison.Ordinal);
            Assert.Contains(", keeping prior context) is reading ", resumed.Content, StringComparison.Ordinal);
            await reports.NextAsync(ct);

            // `fresh: true` starts a new Reviewer instead of auto-reusing Reviewer-1.
            var fresh = await tool.InvokeAsync(
                new ToolCall("3", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check SubAgentView.axaml.","fresh":true}"""),
                context,
                ct);
            Assert.False(fresh.IsError, fresh.Content);
            Assert.StartsWith("Review started: Reviewer 'Reviewer-2'", fresh.Content, StringComparison.Ordinal);
            await reports.NextAsync(ct);
        }

        Assert.Equal(3, changeSets.Calls);
        Assert.Equal(2, scheduler.Instances.Count);
        Assert.Equal([ReviewConclusionOutcome.Approve, ReviewConclusionOutcome.RequestChanges, ReviewConclusionOutcome.Approve],
            conclusions.Recorded.Select(r => r.Outcome));
        Assert.All(deliveredReports, report => Assert.True(report.Reusable));
    }

    /// <summary>
    /// Counts the reviews' background reports and hands out one completion per waiting round - in either order, because a
    /// scripted reviewer can finish before the tool call that started it has even returned.
    /// </summary>
    private sealed class Reports
    {
        private readonly Queue<TaskCompletionSource> waiting = new();
        private int delivered;

        public void Deliver()
        {
            lock (waiting)
            {
                delivered++;
                if (waiting.Count > 0)
                {
                    waiting.Dequeue().TrySetResult();
                }
            }
        }

        public Task NextAsync(CancellationToken ct)
        {
            lock (waiting)
            {
                if (delivered > 0)
                {
                    delivered--;
                    return Task.CompletedTask;
                }

                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Enqueue(done);
                return done.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
            }
        }
    }

    private static SubAgentScheduler Scheduler(Queue<string> replies)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ["read"])]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { MaxSubAgentDepth = 2 });

        // A stand-in for the loop: it records the exchange and answers with the next scripted reply.
        scheduler.Runner = (instance, message, sink, ct) =>
        {
            instance.Add(message, 1);
            var reply = replies.Dequeue();
            instance.Add(ChatMessage.Assistant(reply), 2);
            return Task.FromResult(new AgentRunResult(reply, TokenUsage.Empty, StopReason.EndTurn));
        };
        return scheduler;
    }

    /// <summary>A change set Core would get from the app's git layer; identical for both calls, so the second review reuses.</summary>
    private sealed class ChangeSets : IReviewChangeSetSource
    {
        public int Calls { get; private set; }

        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Branch = "main",
                HeadCommit = "1111111111111111111111111111111111111111",
                Base = "2222222222222222222222222222222222222222",
                Files = [new ReviewChangedFile("src/Forge.App/Views/SubAgentView.axaml", "modified", false)],
                DiffText = """
                    --- a/src/Forge.App/Views/SubAgentView.axaml
                    +++ b/src/Forge.App/Views/SubAgentView.axaml
                    @@ -1 +1 @@
                    -<TextBlock Text="7"/>
                    +<TextBlock Text="7" TextAlignment="Center"/>
                    """,
            }));
        }
    }

    private sealed class Conclusions : IReviewConclusionStore
    {
        public List<NewReviewConclusion> Recorded { get; } = [];

        public Task<ReviewConclusion> AddAsync(NewReviewConclusion conclusion, CancellationToken ct = default)
        {
            Recorded.Add(conclusion);
            return Task.FromResult(new ReviewConclusion(
                Recorded.Count,
                conclusion.WorkspacePath,
                conclusion.SessionId,
                conclusion.StepId,
                conclusion.Base,
                conclusion.HeadCommit,
                conclusion.Outcome,
                conclusion.Text,
                DateTimeOffset.UnixEpoch));
        }

        public Task<IReadOnlyList<ReviewConclusion>> ListAsync(string sessionId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ReviewConclusion>>([]);
    }
}
