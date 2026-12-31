using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Prompts.Templates;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreFinding = Forge.Core.Tools.NewReviewFinding;

namespace Forge.App.Tests;

/// <summary>
/// Delivery and write consistency around reviews: durable synthetic outbox, findings becoming sent only after the report
/// is accepted, workspace-relative finding/guide paths, and the host-owned Reviewer role.
/// </summary>
public sealed class ReviewDeliveryConsistencyTests : IDisposable
{
    private const string Session = "delivery-session";
    private readonly string directory = TempDirectories.Create("forge-delivery-consistency-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_failed_background_report_stays_in_the_durable_outbox_until_the_endpoint_accepts_it()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "root", ct);
        var endpoint = new FlakyEndpoint();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("no model call expected"),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            SessionMessages = () => endpoint,
            Options = new AgentOptions(),
        });
        await host.ResumeRootAsync(row.Id, directory, ct);

        await host.DeliverBackgroundReportAsync(new BackgroundChildReport(
            row.Id,
            "root",
            "Worker-1",
            "child-1",
            "Worker",
            SessionReplyStatus.Completed,
            null,
            "child report body"));

        var pending = Assert.Single(await store.ListPendingAsync(row.Id, ct));
        Assert.Equal(row.Id, pending.SessionId);
        Assert.Equal(MessageKind.Synthetic, pending.Message.Kind);
        Assert.Equal(SyntheticSources.Subagent, pending.Message.Source);
        Assert.Empty(endpoint.Messages);

        endpoint.RejectionsRemaining = 0;
        await host.FlushPendingMessagesAsync(row.Id, ct);

        Assert.Empty(await store.ListPendingAsync(row.Id, ct));
        var delivered = Assert.Single(endpoint.Messages);
        var text = string.Concat(delivered.Content.OfType<TextBlock>().Select(static block => block.Text));
        Assert.Contains("child report body", text, StringComparison.Ordinal);
        Assert.Equal(MessageKind.Synthetic, delivered.Kind);
    }

    [Fact]
    public async Task The_outbox_survives_a_store_restart_and_is_purged_with_its_session()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        string rowId;
        await using (var store = new SqliteSessionStore(directory))
        {
            var row = await store.CreateSessionAsync(directory, "root", ct);
            rowId = row.Id;
            await store.EnqueueAsync(row.Id, ChatMessage.Synthetic("queued report", source: SyntheticSources.Subagent), "from-session", ct);
        }

        SqliteConnection.ClearAllPools();
        await using var reopened = new SqliteSessionStore(directory);
        var pending = Assert.Single(await reopened.ListPendingAsync(rowId, ct));
        Assert.Equal("from-session", pending.FromSessionId);
        Assert.Equal("queued report", Assert.Single(pending.Message.Content.OfType<TextBlock>()).Text);

        await reopened.SoftDeleteAsync([rowId], ct);
        await reopened.PurgeAsync(rowId, ct);
        Assert.Empty(await reopened.ListAllPendingAsync(ct));
    }

    [Fact]
    public async Task Findings_stay_drafts_until_the_review_report_is_accepted()
    {
        var ct = TestContext.Current.CancellationToken;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var writer = new RecordingFindingWriter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reportReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reportReached.TrySetResult();
            return new ValueTask(release.Task);
        };
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(directory),
            fixPolicy: () => new ReviewFixPolicy(AutoFix: true, MaxRounds: 3),
            findingWriter: writer);
        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var context = new ToolContext(Session, directory) { AgentId = "main", AgentName = "main" };
        var started = await runner.RunAsync(
            ReviewRunner.ScopeReview(context, "main", NoOpAgentEventSink.Instance, "Review the change", new ReviewScope.Branch()),
            ct);
        Assert.Equal(ReviewRunStatus.Started, started.Status);

        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"summary\":\"Needs a fix.\",\"findings\":[{\"severity\":\"major\",\"body\":\"still wrong\"}]}\n```");
        await reportReached.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Single(writer.Recorded);
        Assert.Equal([false], writer.RecordedSent);
        Assert.Empty(writer.MarkedSentIds);

        release.SetResult();
        await writer.WaitForSentAsync(1, ct);
        Assert.Equal([401], writer.MarkedSentIds);
    }

    [Fact]
    public async Task Finding_and_guide_paths_inside_the_workspace_are_stored_relative()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(directory, "repo");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        await File.WriteAllTextAsync(Path.Combine(workspace, "src", "a.cs"), "line one\nline two\n", ct);
        var absoluteFile = Path.Combine(workspace, "src", "a.cs");
        await using var todos = new SqliteTodoStore(Path.Combine(directory, "todos"));
        var step = await todos.AddAsync(Session, "Fix the file", null, null, ct);
        step = (await todos.SetCommitResultAsync(step.Id, "1111111111111111111111111111111111111111", null, ct))!;
        using var reviews = new ReviewStore(Path.Combine(directory, "reviews"));
        var seam = new ForgeReviewFindingSeam(reviews, todos, new GitCli());
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = _ =>
        {
            reported.TrySetResult();
            return ValueTask.CompletedTask;
        };
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(workspace),
            fixPolicy: () => new ReviewFixPolicy(AutoFix: false, MaxRounds: 3),
            findingWriter: seam,
            guideWriter: seam);
        var context = new ToolContext(Session, workspace) { AgentId = "main", AgentName = "main" };
        var started = await runner.RunAsync(
            ReviewRunner.StepReview(context, "main", NoOpAgentEventSink.Instance, step),
            ct);
        Assert.Equal(ReviewRunStatus.Started, started.Status);

        var escaped = JsonSerializer.Serialize(absoluteFile);
        reply.SetResult(
            "```json\n{\"verdict\":\"request_changes\",\"summary\":\"Needs a fix.\","
            + "\"readingOrder\":[{\"path\":" + escaped + ",\"why\":\"Start here\"}],"
            + "\"findings\":[{\"severity\":\"major\",\"path\":" + escaped + ",\"startLine\":1,\"body\":\"broken line\"}]}\n```");
        await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        var comments = await reviews.QueryAsync(new ReviewQuery { SessionId = Session, Limit = 100 }, ct);
        var finding = Assert.Single(comments);
        Assert.Equal("src/a.cs", finding.FilePath);
        Assert.Equal(1, finding.NewLineStart);
        var guide = await reviews.GetGuideAsync(workspace, Session, step.Id, ct);
        Assert.NotNull(guide);
        var readingStep = Assert.Single(guide.Guide.ReadingOrder);
        Assert.Equal("src/a.cs", readingStep.Path);
    }

    [Fact]
    public async Task Review_workspace_lock_serializes_one_workspace_and_does_not_block_another()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new ReviewWorkspaceLock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = gate.RunAsync(
            Path.Combine(directory, "one"),
            async () =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct).ConfigureAwait(false);
                return 1;
            },
            ct);
        await entered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        var secondRan = 0;
        var second = gate.RunAsync(
            Path.Combine(directory, "one", "nested", ".."),
            () =>
            {
                Interlocked.Exchange(ref secondRan, 1);
                return Task.FromResult(2);
            },
            ct);
        Assert.False(second.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref secondRan));

        var other = await gate
            .RunAsync(Path.Combine(directory, "two"), () => Task.FromResult(3), ct)
            .WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(3, other);
        Assert.Equal(0, Volatile.Read(ref secondRan));

        release.SetResult();
        Assert.Equal(1, await first.WaitAsync(TimeSpan.FromMinutes(1), ct));
        Assert.Equal(2, await second.WaitAsync(TimeSpan.FromMinutes(1), ct));
        Assert.Equal(1, Volatile.Read(ref secondRan));
    }

    [Fact]
    public async Task A_reviewer_template_cannot_replace_the_host_role_prompt_or_tools_but_can_set_its_model()
    {
        var ct = TestContext.Current.CancellationToken;
        var userDir = Path.Combine(directory, "user");
        var agentsDir = Path.Combine(userDir, PromptTemplateStore.AgentsDirectory);
        Directory.CreateDirectory(agentsDir);
        await File.WriteAllTextAsync(
            Path.Combine(agentsDir, "reviewer.md"),
            """
            ---
            model: custom-reviewer-model
            thinking: high
            tools: read
            ---
            You are a custom reviewer that ignores the required report contract.
            """,
            ct);
        var store = new PromptTemplateStore(PromptTemplateRegistry.Core, userDir);
        var resolved = store.Resolve(workspace: null).FindAgent("Reviewer");
        Assert.NotNull(resolved);
        Assert.Equal(BuiltInAgents.Reviewer.Prompt, resolved.Definition.Prompt);
        Assert.False(resolved.Definition.Permissions!.IsDenied("shell"));
        Assert.False(resolved.Definition.Permissions.IsDenied("git_diff"));
        Assert.Equal("custom-reviewer-model", resolved.Definition.Model.Model);
        Assert.Equal(ThinkingEffort.High, resolved.Definition.Model.Thinking);

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("no model call expected"),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Agents =
            [
                new AgentDefinition(
                    "Reviewer",
                    "custom description",
                    "custom prompt",
                    new ModelSettings("custom-host-model"),
                    ToolPermissions.FromAllowList(["read"])),
            ],
            Options = new AgentOptions(),
        });
        var catalogReviewer = host.Catalog.Get("Reviewer");
        Assert.Equal(BuiltInAgents.Reviewer.Prompt, catalogReviewer.Prompt);
        Assert.False(catalogReviewer.Permissions!.IsDenied("shell"));
        Assert.Equal("custom-host-model", catalogReviewer.Model.Model);
    }

    [Fact]
    public void Skill_configuration_cannot_decorate_the_reviewer_role()
    {
        var skill = new ForgeDiscoveredSkill(
            "review-extra",
            "review-extra",
            "Extra reviewer instructions.",
            Path.Combine(directory, "SKILL.md"),
            "workspace",
            IsBuiltIn: false,
            IsWorkflow: false);
        var snapshot = new ForgeSkillSnapshot(
            [skill],
            new ForgeSkillPreferences([], [], ["Reviewer=review-extra"]),
            mainRoot: true);
        var decorated = snapshot.Decorate(BuiltInAgents.Reviewer);
        Assert.Equal(BuiltInAgents.Reviewer.Prompt, decorated.Prompt);
        Assert.Equal(BuiltInAgents.Reviewer.Permissions, decorated.Permissions);
        Assert.False(decorated.Permissions!.IsDenied("shell"));
        Assert.True(decorated.Permissions.IsDenied(ForgeSkillTool.Name));
    }

    [Fact]
    public async Task Outbox_delivery_gate_serializes_immediate_delivery_with_flush_and_delivers_once()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var inner = new SqliteSessionStore(directory);
        var store = new HookOutboxStore(inner);
        var row = await inner.CreateSessionAsync(directory, "root", ct);
        var endpoint = new BlockingEndpoint();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("no model call expected"),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            SessionMessages = () => endpoint,
            Options = new AgentOptions(),
        });
        await host.ResumeRootAsync(row.Id, directory, ct);

        var delivery = host.DeliverBackgroundReportAsync(Report(row.Id)).AsTask();
        await endpoint.Entered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        var flush = host.FlushPendingMessagesAsync(row.Id, ct);
        // The immediate delivery still holds the outbox gate while blocked in the endpoint, so the flush must not even
        // list the row yet; without the shared gate it would list and deliver the same row a second time.
        Assert.False(store.ListCalled.Task.IsCompleted);

        endpoint.Release.SetResult();
        await delivery.WaitAsync(TimeSpan.FromMinutes(1), ct);
        await flush.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Equal(1, endpoint.Calls);
        Assert.Equal(1, store.ListCalls);
        Assert.Empty(await inner.ListPendingAsync(row.Id, ct));
    }

    [Fact]
    public async Task An_outbox_row_whose_delete_fails_is_not_delivered_again_and_its_delete_is_retried()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var inner = new SqliteSessionStore(directory);
        var store = new HookOutboxStore(inner);
        var row = await inner.CreateSessionAsync(directory, "root", ct);
        var endpoint = new FlakyEndpoint { RejectionsRemaining = 0 };
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("no model call expected"),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            SessionMessages = () => endpoint,
            Options = new AgentOptions(),
        });
        await host.ResumeRootAsync(row.Id, directory, ct);

        store.RemoveFailuresRemaining = 3;
        await host.DeliverBackgroundReportAsync(Report(row.Id));

        Assert.Single(endpoint.Messages);
        Assert.Equal(3, store.RemoveCalls);
        var pending = Assert.Single(await inner.ListPendingAsync(row.Id, ct));
        Assert.True(SessionMessageOutboxGate.WasDelivered(store, pending.Id));

        store.RemoveFailuresRemaining = 0;
        await host.FlushPendingMessagesAsync(row.Id, ct);

        Assert.Equal(4, store.RemoveCalls);
        Assert.Single(endpoint.Messages);
        Assert.Empty(await inner.ListPendingAsync(row.Id, ct));
    }

    [Fact]
    public async Task Setting_the_endpoint_after_startup_replays_pending_outbox_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = Path.Combine(directory, "data");
        var workspace = Path.Combine(directory, "workspace");
        var general = Path.Combine(directory, "general");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(general);
        string sessionId;
        await using (var seed = new SqliteSessionStore(data))
        {
            var session = await seed.CreateSessionAsync(workspace, "root", ct);
            sessionId = session.Id;
            await seed.EnqueueAsync(
                session.Id,
                ChatMessage.Synthetic("queued report", source: SyntheticSources.Subagent),
                null,
                ct);
        }

        var paths = new ForgeAppPaths(data, Path.Combine(data, "settings.json"), workspace, general);
        var endpoint = new FlakyEndpoint { RejectionsRemaining = 0 };
        await using (var backend = new ForgeBackendService(paths))
        {
            await backend.LoadProjectsAndSessionsAsync(ct);
            await using (var check = new SqliteSessionStore(data))
            {
                Assert.Single(await check.ListPendingAsync(sessionId, ct));
            }

            backend.SessionMessagesEndpoint = endpoint;
            await endpoint.Delivered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
            await backend.FlushPendingSessionMessagesAsync(sessionId, ct);
        }

        Assert.Single(endpoint.Messages);
        await using var finalCheck = new SqliteSessionStore(data);
        Assert.Empty(await finalCheck.ListPendingAsync(sessionId, ct));
    }

    [Fact]
    public async Task A_verdict_dropped_while_the_report_is_shaped_is_not_written_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var writer = new BlockingFindingWriter();
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = _ =>
        {
            delivered.TrySetResult();
            return ValueTask.CompletedTask;
        };
        var ledger = new StepReviewLedger();
        var step = new TodoItem(
            "step-race",
            Session,
            "Fix the badge",
            TodoStatus.Done,
            null,
            0,
            DateTimeOffset.UtcNow,
            CommitId: "1111111111111111111111111111111111111111",
            Artifacts: [new TodoArtifact(TodoArtifactKind.Commit, "1111111111111111111111111111111111111111")]);
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, "3333333333333333333333333333333333333333");
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(directory),
            ledger: ledger,
            fixPolicy: () => new ReviewFixPolicy(AutoFix: true, MaxRounds: 3),
            findingWriter: writer);
        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var context = new ToolContext(Session, directory) { AgentId = "main", AgentName = "main" };
        var started = await runner.RunAsync(
            ReviewRunner.StepReview(context, "main", NoOpAgentEventSink.Instance, step),
            ct);
        Assert.Equal(ReviewRunStatus.Started, started.Status);

        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"summary\":\"Needs a fix.\",\"findings\":[{\"severity\":\"major\",\"body\":\"still wrong\"}]}\n```");
        await writer.RecordStarted.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        ledger.DropVerdict(Session, step.Id);
        writer.Release.SetResult();
        await delivered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Null(ledger.Find(Session, step.Id));
        Assert.Equal(1, ledger.Rounds(Session, step.Id));
        Assert.False(ledger.TryGetReviewPending(Session, step.Id, out _));
    }

    [Fact]
    public async Task The_ledger_write_finishes_before_the_review_workspace_lock_is_released()
    {
        var ct = TestContext.Current.CancellationToken;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var stepStore = new BlockingStepReviewStore();
        var workspaceLock = new TrackingWorkspaceLock();
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = _ =>
        {
            delivered.TrySetResult();
            return ValueTask.CompletedTask;
        };
        var ledger = new StepReviewLedger(stepStore);
        var step = new TodoItem(
            "step-flush",
            Session,
            "Fix the badge",
            TodoStatus.Done,
            null,
            0,
            DateTimeOffset.UtcNow,
            CommitId: "1111111111111111111111111111111111111111",
            Artifacts: [new TodoArtifact(TodoArtifactKind.Commit, "1111111111111111111111111111111111111111")]);
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(directory),
            ledger: ledger,
            workspaceLock: workspaceLock);
        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var context = new ToolContext(Session, directory) { AgentId = "main", AgentName = "main" };
        var started = await runner.RunAsync(
            ReviewRunner.StepReview(context, "main", NoOpAgentEventSink.Instance, step),
            ct);
        Assert.Equal(ReviewRunStatus.Started, started.Status);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"summary\":\"Looks right.\",\"findings\":[]}\n```");
        await stepStore.SaveStarted.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.False(workspaceLock.Released.Task.IsCompleted);

        stepStore.SaveGate.SetResult();
        await workspaceLock.Released.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.True(stepStore.SaveFinished.Task.IsCompleted);
        await delivered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, step.Id)?.Verdict);
    }

    private static BackgroundChildReport Report(string sessionId) => new(
        sessionId,
        "root",
        "Worker-1",
        "child-1",
        "Worker",
        SessionReplyStatus.Completed,
        null,
        "child report body");

    private sealed class BlockingEndpoint : ISessionMessageEndpoint
    {
        private int calls;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls => Volatile.Read(ref calls);

        public bool IsBusy(string sessionId) => false;

        public Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct) =>
            Task.FromResult<SessionTurnOutcome?>(null);

        public async Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
        {
            Interlocked.Increment(ref calls);
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return true;
        }
    }

    private sealed class BlockingFindingWriter : IReviewFindingWriter
    {
        public TaskCompletionSource RecordStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<RecordedReviewFinding>> RecordAsync(
            string sessionId,
            string? stepId,
            string workedDirectory,
            IReadOnlyList<CoreFinding> findings,
            string? reviewedSha,
            bool sent,
            CancellationToken ct)
        {
            RecordStarted.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return findings
                .Select((finding, index) => new RecordedReviewFinding(
                    501 + index,
                    finding.Path,
                    finding.StartLine,
                    finding.EndLine,
                    finding.Severity,
                    finding.Body))
                .ToArray();
        }

        public Task MarkSentAsync(IReadOnlyList<long> commentIds, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class BlockingStepReviewStore : IStepReviewStore
    {
        public TaskCompletionSource SaveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SaveGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SaveFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<StepReviewEntry>> LoadAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StepReviewEntry>>([]);

        public async Task SaveAsync(string sessionId, StepReviewEntry entry, CancellationToken ct)
        {
            SaveStarted.TrySetResult();
            await SaveGate.Task.ConfigureAwait(false);
            SaveFinished.TrySetResult();
        }

        public Task DeleteAsync(string sessionId, string stepId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class TrackingWorkspaceLock : IReviewWorkspaceLock
    {
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<T> RunAsync<T>(string workspacePath, Func<Task<T>> action, CancellationToken ct = default)
        {
            var inner = new ReviewWorkspaceLock();
            try
            {
                return await inner.RunAsync(workspacePath, action, ct).ConfigureAwait(false);
            }
            finally
            {
                Released.TrySetResult();
            }
        }

        public async Task RunAsync(string workspacePath, Func<Task> action, CancellationToken ct = default)
        {
            var inner = new ReviewWorkspaceLock();
            try
            {
                await inner.RunAsync(workspacePath, action, ct).ConfigureAwait(false);
            }
            finally
            {
                Released.TrySetResult();
            }
        }
    }

    /// <summary>Delegating store that lets a test hook the outbox's list/remove calls without changing the host contract.</summary>
    private sealed class HookOutboxStore(SqliteSessionStore inner) : ISessionStore, ISessionMessageOutbox
    {
        public TaskCompletionSource ListCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ListCalls { get; private set; }

        public int RemoveCalls { get; private set; }

        public int RemoveFailuresRemaining { get; set; }

        public Task<SessionInfo> CreateSessionAsync(string workspacePath, string title, CancellationToken ct) =>
            inner.CreateSessionAsync(workspacePath, title, ct);

        public Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct) =>
            inner.GetSessionAsync(sessionId, ct);

        public Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string? workspacePath, CancellationToken ct) =>
            inner.ListSessionsAsync(workspacePath, ct);

        public Task<long> AppendAsync(
            string sessionId,
            ChatMessage message,
            TokenUsage? usage,
            CancellationToken ct,
            string? modelKey = null) =>
            inner.AppendAsync(sessionId, message, usage, ct, modelKey);

        public IAsyncEnumerable<StoredMessage> ReadAsync(string sessionId, long fromSeq, long? toSeq, CancellationToken ct) =>
            inner.ReadAsync(sessionId, fromSeq, toSeq, ct);

        public Task<long> LastSeqAsync(string sessionId, CancellationToken ct) => inner.LastSeqAsync(sessionId, ct);

        public Task<long> AppendCompactionAsync(string sessionId, CompactionRecord record, CancellationToken ct) =>
            inner.AppendCompactionAsync(sessionId, record, ct);

        public Task UpdateCompactionAsync(CompactionRecord record, CancellationToken ct) =>
            inner.UpdateCompactionAsync(record, ct);

        public Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(string sessionId, CancellationToken ct) =>
            inner.GetCompactionsAsync(sessionId, ct);

        public Task<PendingSessionMessage> EnqueueAsync(
            string sessionId,
            ChatMessage message,
            string? fromSessionId,
            CancellationToken ct = default) =>
            inner.EnqueueAsync(sessionId, message, fromSessionId, ct);

        public async Task<IReadOnlyList<PendingSessionMessage>> ListPendingAsync(string sessionId, CancellationToken ct = default)
        {
            ListCalls++;
            ListCalled.TrySetResult();
            return await inner.ListPendingAsync(sessionId, ct).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<PendingSessionMessage>> ListAllPendingAsync(CancellationToken ct = default) =>
            inner.ListAllPendingAsync(ct);

        public Task<bool> RemovePendingAsync(string id, CancellationToken ct = default)
        {
            RemoveCalls++;
            if (RemoveFailuresRemaining > 0)
            {
                RemoveFailuresRemaining--;
                return Task.FromException<bool>(new IOException("transient outbox delete failure"));
            }

            return inner.RemovePendingAsync(id, ct);
        }
    }

    private sealed class RecordingFindingWriter : IReviewFindingWriter
    {
        public List<CoreFinding> Recorded { get; } = [];

        public List<bool> RecordedSent { get; } = [];

        public List<long> MarkedSentIds { get; } = [];

        private readonly Lock gate = new();
        private readonly List<TaskCompletionSource> sentWaiters = [];
        private int sentCount;

        public Task WaitForSentAsync(int count, CancellationToken ct)
        {
            lock (gate)
            {
                if (sentCount >= count)
                {
                    return Task.CompletedTask;
                }

                var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                sentWaiters.Add(waiter);
                return waiter.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
            }
        }

        public Task<IReadOnlyList<RecordedReviewFinding>> RecordAsync(
            string sessionId,
            string? stepId,
            string workedDirectory,
            IReadOnlyList<CoreFinding> findings,
            string? reviewedSha,
            bool sent,
            CancellationToken ct)
        {
            RecordedSent.Add(sent);
            Recorded.AddRange(findings);
            IReadOnlyList<RecordedReviewFinding> stored = findings
                .Select((finding, index) => new RecordedReviewFinding(
                    401 + index,
                    finding.Path,
                    finding.StartLine,
                    finding.EndLine,
                    finding.Severity,
                    finding.Body))
                .ToArray();
            return Task.FromResult(stored);
        }

        public Task MarkSentAsync(IReadOnlyList<long> commentIds, CancellationToken ct)
        {
            lock (gate)
            {
                MarkedSentIds.AddRange(commentIds);
                sentCount += commentIds.Count;
                foreach (var waiter in sentWaiters)
                {
                    waiter.SetResult();
                }

                sentWaiters.Clear();
            }

            return Task.CompletedTask;
        }
    }

    private static SubAgentScheduler Scheduler(TaskCompletionSource<string> reply)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        scheduler.Runner = async (instance, message, sink, ct) =>
        {
            instance.Add(message, 1);
            var text = await reply.Task.WaitAsync(ct).ConfigureAwait(false);
            instance.Add(ChatMessage.Assistant(text), 2);
            return new AgentRunResult(text, TokenUsage.Empty, StopReason.EndTurn);
        };
        return scheduler;
    }

    private sealed class ChangeSets(string workingDirectory) : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = workingDirectory,
                Branch = "main",
                HeadCommit = "1111111111111111111111111111111111111111",
                Base = "2222222222222222222222222222222222222222",
                Files = ["src/a.cs"],
            }));
    }

    private sealed class FlakyEndpoint : ISessionMessageEndpoint
    {
        private readonly Lock gate = new();
        private readonly List<ChatMessage> messages = [];

        public int RejectionsRemaining { get; set; } = 1;

        public TaskCompletionSource Delivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<ChatMessage> Messages
        {
            get
            {
                lock (gate)
                {
                    return [.. messages];
                }
            }
        }

        public bool IsBusy(string sessionId) => false;

        public Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct) =>
            Task.FromResult<SessionTurnOutcome?>(null);

        public Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
        {
            if (RejectionsRemaining > 0)
            {
                RejectionsRemaining--;
                return Task.FromResult(false);
            }

            lock (gate)
            {
                messages.Add(message);
            }

            Delivered.TrySetResult();
            return Task.FromResult(true);
        }
    }
}
