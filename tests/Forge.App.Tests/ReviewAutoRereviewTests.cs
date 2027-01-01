using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The host automatically re-reviews a completed step when its last delivered auto-fix round ended in request changes and a
/// fresh commit delta landed; approving, terminal and unchanged histories do not trigger it.
/// </summary>
public sealed class ReviewAutoRereviewTests : IDisposable
{
    private const string Session = "auto-review-session";
    private const string Sha1 = "1111111111111111111111111111111111111111";
    private const string Sha2 = "2222222222222222222222222222222222222222";
    private readonly string directory = TempDirectories.Create("forge-review-auto-rereview-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Marking_a_fixed_step_done_automatically_starts_the_next_review()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var todos = new SqliteTodoStore(Path.Combine(directory, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        step = (await todos.UpdateAsync(step.Id, null, TodoStatus.InProgress, null, null, ct))!.Item;
        step = (await todos.SetStepArtifactsAsync(
            step.Id,
            [new TodoArtifact(TodoArtifactKind.Commit, Sha1), new TodoArtifact(TodoArtifactKind.Commit, Sha2)],
            Sha2,
            null,
            ct))!;

        var seed = new SeedStepReviewStore();
        seed.Entries[step.Id] = new StepReviewEntry(
            step.Id,
            new StepReviewRecord(ReviewVerdict.RequestChanges, Sha1, DateTimeOffset.UtcNow, [Sha1]),
            Rounds: 1);
        var changeSets = new CountingChangeSets(directory);
        var conclusions = new RecordingConclusions();
        var endpoint = new RecordingEndpoint();
        var provider = new ApproveReviewProvider();
        var reviewed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
            Todos = todos,
            SessionMessages = () => endpoint,
            Reviews = changeSets,
            ReviewConclusions = conclusions,
            StepReviewStore = seed,
            ReviewFix = () => new ReviewFixPolicy(AutoFix: true, MaxRounds: 3),
            ReviewCompleted = notice => reviewed.TrySetResult(notice),
            Options = new AgentOptions { DefaultModel = new ModelSettings("model") },
        });
        host.CreateRoot(Session, directory);
        Assert.True(host.Tools.TryGet(TodoUpdateTool.Name, out var updateTool));

        var result = await updateTool.InvokeAsync(
            new ToolCall("done", TodoUpdateTool.Name, "{\"id\":\"" + step.Id + "\",\"status\":\"done\"}"),
            new ToolContext(Session, directory) { AgentId = "root", AgentName = "root" },
            ct);

        Assert.False(result.IsError, result.Content);
        await changeSets.Built.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        var notice = await reviewed.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(ReviewCompletionStatus.Finished, notice.Status);
        Assert.Equal(ReviewVerdict.Approve, notice.Verdict);
        Assert.Equal(step.Id, notice.StepId);
        await endpoint.Delivered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Equal(1, changeSets.Calls);
        Assert.Equal(ReviewConclusionOutcome.Approve, Assert.Single(conclusions.Recorded).Outcome);
        var reviewer = Assert.Single(host.SubAgents.Instances);
        Assert.Equal(BuiltInAgents.Reviewer.Name, reviewer.Definition.Name);
        Assert.Contains("verdict: approve", endpoint.LastText, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_a_live_auto_fix_round_with_a_fresh_delta_is_eligible()
    {
        var ledger = new StepReviewLedger();
        var step = new TodoItem(
            "step-1",
            Session,
            "Fix it",
            TodoStatus.Done,
            Note: null,
            Order: 0,
            UpdatedAt: DateTimeOffset.UtcNow,
            Artifacts: [new TodoArtifact(TodoArtifactKind.Commit, Sha1), new TodoArtifact(TodoArtifactKind.Commit, Sha2)]);

        // A recorded request-changes verdict with no commit past its watermark is not a fresh fix.
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, Sha2, [Sha1, Sha2]);
        Assert.False(ledger.CanAutoRereview(Session, step));

        // The path-list fallback drops the verdict and keeps the rounds: that is a delivered round awaiting its re-review.
        ledger.DropVerdict(Session, step.Id);
        Assert.Null(ledger.Find(Session, step.Id));
        Assert.True(ledger.CanAutoRereview(Session, step));

        // A fresh commit beyond the watermark makes the recorded request-changes eligible again.
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, Sha1, [Sha1]);
        Assert.True(ledger.CanAutoRereview(Session, step));

        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, Sha2, [Sha1, Sha2]);
        Assert.False(ledger.CanAutoRereview(Session, step));

        ledger.Record(Session, step.Id, ReviewVerdict.Approve, Sha2, [Sha1, Sha2]);
        Assert.False(ledger.CanAutoRereview(Session, step));

        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, Sha2, [Sha1, Sha2]);
        ledger.MarkTerminal(Session, step.Id);
        Assert.False(ledger.CanAutoRereview(Session, step));
    }

    [Fact]
    public async Task A_re_review_requested_while_another_review_is_pending_runs_after_it_finishes()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var todos = new SqliteTodoStore(Path.Combine(directory, "todos-queued"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        step = (await todos.UpdateAsync(step.Id, null, TodoStatus.InProgress, null, null, ct))!.Item;
        step = (await todos.SetStepArtifactsAsync(
            step.Id,
            [new TodoArtifact(TodoArtifactKind.Commit, Sha1), new TodoArtifact(TodoArtifactKind.Commit, Sha2)],
            Sha2,
            null,
            ct))!;
        step = (await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct))!.Item;

        var seed = new SeedStepReviewStore();
        seed.Entries[step.Id] = new StepReviewEntry(step.Id, null, Rounds: 1);
        var changeSets = new CountingChangeSets(directory);
        var conclusions = new RecordingConclusions();
        var endpoint = new CollectingEndpoint();
        var provider = new SequencedReviewProvider();
        var writer = new DraftFindingWriter();
        var secondReview = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var noticeCount = 0;
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
            Todos = todos,
            SessionMessages = () => endpoint,
            Reviews = changeSets,
            ReviewConclusions = conclusions,
            ReviewFindingWriter = writer,
            StepReviewStore = seed,
            ReviewFix = () => new ReviewFixPolicy(AutoFix: true, MaxRounds: 3),
            ReviewCompleted = notice =>
            {
                if (Interlocked.Increment(ref noticeCount) == 2)
                {
                    secondReview.TrySetResult(notice);
                }
            },
            Options = new AgentOptions { DefaultModel = new ModelSettings("model") },
        });
        host.CreateRoot(Session, directory);

        host.RequestAutoStepReview(Session, directory, step.Id);
        await provider.FirstEntered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        var updated = await todos.SetStepArtifactsAsync(
            step.Id,
            [
                new TodoArtifact(TodoArtifactKind.Commit, Sha1),
                new TodoArtifact(TodoArtifactKind.Commit, Sha2),
                new TodoArtifact(TodoArtifactKind.Commit, "3333333333333333333333333333333333333333"),
            ],
            "3333333333333333333333333333333333333333",
            null,
            ct);
        Assert.NotNull(updated);

        // The second request arrives while the first reviewer is still reading; it must wait for that report instead of
        // being dropped, then review the fresh commit delta the first report leaves unreviewed.
        var queued = host.RunAutoStepReviewForTestAsync(Session, directory, step.Id);
        Assert.False(queued.IsCompleted);
        provider.FirstReply.SetResult(
            "```json\n{\"verdict\":\"request_changes\",\"summary\":\"Needs a fix.\",\"findings\":[{\"severity\":\"major\",\"body\":\"still wrong\"}]}\n```");

        var notice = await secondReview.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        await queued.WaitAsync(TimeSpan.FromMinutes(1), ct);
        await endpoint.SecondDelivered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Equal(2, changeSets.Calls);
        Assert.Equal(1, writer.RecordCalls);
        Assert.Equal(ReviewCompletionStatus.Finished, notice.Status);
        Assert.Equal(ReviewVerdict.Approve, notice.Verdict);
        Assert.Equal(step.Id, notice.StepId);
        Assert.Equal(ReviewVerdict.Approve, seed.Entries[step.Id].Record?.Verdict);
        Assert.Equal(0, seed.Entries[step.Id].Rounds);
    }

    /// <summary>
    /// The step's own automatic re-review collides with a scope review naming that step, which takes no pending mark of its
    /// own: it waits for that content to be released and then really runs, instead of being dropped as a failure.
    /// </summary>
    [Fact]
    public async Task A_re_review_waits_for_a_scope_review_of_the_same_step_and_still_runs()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var todos = new SqliteTodoStore(Path.Combine(directory, "todos-step-in-scope"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        step = (await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct))!.Item;
        step = (await todos.SetStepArtifactsAsync(
            step.Id,
            [new TodoArtifact(TodoArtifactKind.Commit, Sha1), new TodoArtifact(TodoArtifactKind.Commit, Sha2)],
            Sha2,
            null,
            ct))!;

        var seed = new SeedStepReviewStore();
        // A delivered request-changes round whose commit delta is still unreviewed: the step earned an automatic re-review.
        seed.Entries[step.Id] = new StepReviewEntry(
            step.Id,
            new StepReviewRecord(ReviewVerdict.RequestChanges, Sha1, DateTimeOffset.UtcNow, [Sha1]),
            Rounds: 1);
        var changeSets = new CountingChangeSets(directory);
        var conclusions = new RecordingConclusions();
        var endpoint = new CollectingEndpoint();
        var provider = new SequencedReviewProvider();
        var stepReviewed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
            Todos = todos,
            SessionMessages = () => endpoint,
            Reviews = changeSets,
            ReviewConclusions = conclusions,
            StepReviewStore = seed,
            ReviewFix = () => new ReviewFixPolicy(AutoFix: true, MaxRounds: 3),
            ReviewCompleted = notice =>
            {
                if (string.Equals(notice.StepId, step.Id, StringComparison.Ordinal))
                {
                    stepReviewed.TrySetResult(notice);
                }
            },
            Options = new AgentOptions { DefaultModel = new ModelSettings("model") },
        });
        host.CreateRoot(Session, directory);

        Assert.True(host.Tools.TryGet(SpawnAgentTool.Name, out var spawnAgent));
        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        ToolResult started;
        using (AgentScope.Enter(NoOpAgentEventSink.Instance, "root", permit!))
        {
            started = await spawnAgent.InvokeAsync(
                new ToolCall(
                    "scope",
                    SpawnAgentTool.Name,
                    "{\"kind\":\"Reviewer\",\"task\":\"Review what the step changed\",\"review\":{\"steps\":[\"" + step.Id + "\"]}}"),
                new ToolContext(Session, directory) { AgentId = "root", AgentName = "root" },
                ct);
        }

        Assert.False(started.IsError, started.Content);
        await provider.FirstEntered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        var reReview = host.RunAutoStepReviewForTestAsync(Session, directory, step.Id);
        Assert.False(reReview.IsCompleted);

        provider.FirstReply.SetResult(
            "```json\n{\"verdict\":\"approve\",\"summary\":\"Looks right.\",\"findings\":[]}\n```");
        var notice = await stepReviewed.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        await reReview.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Equal(ReviewCompletionStatus.Finished, notice.Status);
        Assert.Equal(ReviewVerdict.Approve, notice.Verdict);
        Assert.Equal(ReviewVerdict.Approve, seed.Entries[step.Id].Record?.Verdict);
        Assert.Equal(2, changeSets.Calls);
    }

    private sealed class SequencedReviewProvider : IChatProvider
    {
        private int calls;

        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string> FirstReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "sequenced-review";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var call = Interlocked.Increment(ref calls);
            string reply;
            if (call == 1)
            {
                FirstEntered.TrySetResult();
                reply = await FirstReply.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            else
            {
                reply = "```json\n{\"verdict\":\"approve\",\"summary\":\"Looks right.\",\"findings\":[]}\n```";
            }

            await Task.Yield();
            yield return new TextDelta(reply);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(reply)]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class DraftFindingWriter : IReviewFindingWriter
    {
        public int RecordCalls { get; private set; }

        public Task<IReadOnlyList<RecordedReviewFinding>> RecordAsync(
            string sessionId,
            string? stepId,
            string workedDirectory,
            IReadOnlyList<NewReviewFinding> findings,
            string? reviewedSha,
            bool sent,
            CancellationToken ct)
        {
            RecordCalls++;
            IReadOnlyList<RecordedReviewFinding> stored = findings
                .Select((finding, index) => new RecordedReviewFinding(
                    601 + index,
                    finding.Path,
                    finding.StartLine,
                    finding.EndLine,
                    finding.Severity,
                    finding.Body))
                .ToArray();
            return Task.FromResult(stored);
        }

        public Task MarkSentAsync(IReadOnlyList<long> commentIds, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class CollectingEndpoint : ISessionMessageEndpoint
    {
        private readonly Lock gate = new();
        private int count;

        public TaskCompletionSource SecondDelivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsBusy(string sessionId) => false;

        public Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct) =>
            Task.FromResult<SessionTurnOutcome?>(null);

        public Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
        {
            lock (gate)
            {
                count++;
                if (count >= 2)
                {
                    SecondDelivered.TrySetResult();
                }
            }

            return Task.FromResult(true);
        }
    }

    private sealed class SeedStepReviewStore : IStepReviewStore
    {
        public Dictionary<string, StepReviewEntry> Entries { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<StepReviewEntry>> LoadAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StepReviewEntry>>([.. Entries.Values]);

        public Task SaveAsync(string sessionId, StepReviewEntry entry, CancellationToken ct)
        {
            Entries[entry.StepId] = entry;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string sessionId, string stepId, CancellationToken ct)
        {
            Entries.Remove(stepId);
            return Task.CompletedTask;
        }
    }

    private sealed class CountingChangeSets(string workingDirectory) : IReviewChangeSetSource
    {
        public int Calls { get; private set; }

        public TaskCompletionSource Built { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct)
        {
            Calls++;
            Built.TrySetResult();
            return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = workingDirectory,
                Branch = "main",
                HeadCommit = Sha2,
                Base = Sha1,
                Files = ["src/a.cs"],
            }));
        }
    }

    private sealed class RecordingConclusions : IReviewConclusionStore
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

    private sealed class ApproveReviewProvider : IChatProvider
    {
        public string Id => "approve-review";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            const string reply = "```json\n{\"verdict\":\"approve\",\"summary\":\"Looks right.\",\"findings\":[]}\n```";
            yield return new TextDelta(reply);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(reply)]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class RecordingEndpoint : ISessionMessageEndpoint
    {
        private readonly Lock gate = new();
        private string lastText = string.Empty;

        public TaskCompletionSource Delivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string LastText
        {
            get
            {
                lock (gate)
                {
                    return lastText;
                }
            }
        }

        public bool IsBusy(string sessionId) => false;

        public Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct) =>
            Task.FromResult<SessionTurnOutcome?>(null);

        public Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
        {
            lock (gate)
            {
                lastText = string.Concat(message.Content.OfType<TextBlock>().Select(static block => block.Text));
            }

            Delivered.TrySetResult();
            return Task.FromResult(true);
        }
    }
}
