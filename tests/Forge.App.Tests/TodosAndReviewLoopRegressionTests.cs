using System.ComponentModel;
using System.Text.Json;
using AvaloniaEdit.Document;
using Forge.Abstractions;
using Forge.App.Changes;
using Forge.App.Git;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.App.Review;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Regression tests for the todos and review closed-loop fixes:
/// unified review comment routing and tool permissions, multi-file diff send with fallback reassignment (B1),
/// concurrent step review TOCTOU guard (B2), ReviewGuide persistence and ChangesViewModel live sync (M1),
/// multi-group next-step review ordering (M2), overall comment step stamping and blocking,
/// real PR plan-approval hard gate (M4), TodoTool gate ordering and whitespace parity (M3),
/// uncommitted delta re-review, TodoList workItemId cleanup, and PromoteAsync group deduplication.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TodosAndReviewLoopRegressionTests : IDisposable
{
    private const string Workspace = "D:/work/repo";
    private const string Session = "s1";
    private readonly string dir = TempDirectories.Create("forge-review-loop-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    // forge-core-loop �� the root agent receives review_comments and review_comment_resolve; model-spawned sub-agents do not.
    [Fact]
    public void Root_agent_gets_review_comment_tools_while_model_child_does_not()
    {
        var reviews = new ReviewStore(dir);
        var reviewTools = ReviewCommentTools.Create(new GitCli(), reviews);
        var registry = new ToolRegistry(
        [
            new StubTool("read"),
            new StubTool(AskUserTool.Name),
            new StubTool(TodoTool.Name),
            new StubTool(SetTitleTool.Name),
            new StubTool(GitToolNames.Commit),
            .. reviewTools,
        ]);

        var root = registry.Select(permissions: null, model: null, canSpawn: true, isRoot: true);
        var modelChild = registry.Select(ToolPermissions.FromAllowList(["read"]), model: null, canSpawn: false, isRoot: false);

        Assert.Contains("review_comments", root.Tools.Select(static t => t.Definition.Name));
        Assert.Contains("review_comment_resolve", root.Tools.Select(static t => t.Definition.Name));
        Assert.DoesNotContain("review_comments", modelChild.Tools.Select(static t => t.Definition.Name));
        Assert.DoesNotContain("review_comment_resolve", modelChild.Tools.Select(static t => t.Definition.Name));
    }
    // forge-app-sessions �� review routing sends a main session -> itself, a model sub-agent -> its ancestor main
    // session, and an archived/removed main session -> an active main session of the same workspace.
    [Fact]
    public async Task Review_target_router_routes_main_subagent_and_archived_targets()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var root = new SessionInfo("root", Workspace, "Root", now) { Status = SessionStatus.Active };
        var main = new SessionInfo("main-2", Workspace, "Main 2", now) { Status = SessionStatus.Active };
        var subMain = new SessionInfo("sub-1", Workspace, "Scout", now) { Status = SessionStatus.Active, ParentSessionId = main.Id };
        var subRoot = new SessionInfo("sub-2", Workspace, "Scout", now) { Status = SessionStatus.Active, ParentSessionId = root.Id };
        var archived = new SessionInfo("old-main", Workspace, "Old", now) { Status = SessionStatus.Archived };
        var sessions = new Dictionary<string, SessionInfo>(StringComparer.Ordinal)
        {
            [root.Id] = root,
            [main.Id] = main,
            [subMain.Id] = subMain,
            [subRoot.Id] = subRoot,
            [archived.Id] = archived,
        };

        Task<SessionInfo?> Get(string id, CancellationToken _) => Task.FromResult(sessions.GetValueOrDefault(id));
        Task<SessionInfo?> ActiveRoot(string ws, CancellationToken _) => Task.FromResult<SessionInfo?>(root);
        Task<bool> Writable(SessionInfo info, CancellationToken _) =>
            Task.FromResult(info.Status == SessionStatus.Active);

        Assert.Equal("root", await ReviewTargetRouter.ResolveAsync("root", Get, ActiveRoot, Writable, ct));
        Assert.Equal("main-2", await ReviewTargetRouter.ResolveAsync("main-2", Get, ActiveRoot, Writable, ct));
        Assert.Equal("main-2", await ReviewTargetRouter.ResolveAsync("sub-1", Get, ActiveRoot, Writable, ct));
        Assert.Equal("root", await ReviewTargetRouter.ResolveAsync("sub-2", Get, ActiveRoot, Writable, ct));
        Assert.Equal("root", await ReviewTargetRouter.ResolveAsync("old-main", Get, ActiveRoot, Writable, ct));
        Assert.Null(await ReviewTargetRouter.ResolveAsync("missing", Get, ActiveRoot, Writable, ct));
    }
    // forge-app-editor — ReviewSender resolves target session, reassigns ownership on fallback, includes [rc/<id>],
    // quotes code lines, and rolls back ownership if delivery is refused.
    [Fact]
    public async Task ReviewSender_reassigns_fallback_quotes_code_includes_id_and_rolls_back_on_refusal()
    {
        var ct = TestContext.Current.CancellationToken;
        var ws = Path.Combine(dir, "worktree");
        Directory.CreateDirectory(Path.Combine(ws, "src"));
        await File.WriteAllLinesAsync(Path.Combine(ws, "src", "Demo.cs"), ["line 1", "line 2", "var buggy = null;", "line 4", "line 5"], ct);

        var reviews = new ReviewStore(dir);
        var draft = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = ws,
                SessionId = "archived-child",
                FilePath = "src/Demo.cs",
                NewLineStart = 3,
                Body = "Null reference here.",
            },
            ct);

        // First attempt: target queue refuses -> ownership must roll back to original session and draft stays unsent.
        var refusingServices = new ReviewServices(reviews, static (_, _, _) => false, static () => { })
        {
            ResolveTargetSession = static (_, _) => Task.FromResult<string?>("active-root"),
        };
        var refused = await new ReviewSender(reviews, new ReviewOwner(ws, "archived-child"), refusingServices)
            .SendAsync([draft.Id], ct);
        Assert.Equal(0, refused.SentFiles);
        Assert.Equal(1, refused.FailedFiles);
        var stillOwnedByOld = Assert.Single(await reviews.GetDraftsAsync(ws, "archived-child", ct));
        Assert.Equal(draft.Id, stillOwnedByOld.Id);
        Assert.Empty(await reviews.GetDraftsAsync(ws, "active-root", ct));

        // Second attempt: queue accepts -> reassigned to active-root, quoted, carries [rc/<id>], and marked sent.
        var delivered = new List<(string TargetSession, string Text)>();
        var acceptingServices = new ReviewServices(
            reviews,
            (target, text, _) =>
            {
                delivered.Add((target, text));
                return true;
            },
            static () => { })
        {
            ResolveTargetSession = static (_, _) => Task.FromResult<string?>("active-root"),
        };

        var result = await new ReviewSender(reviews, new ReviewOwner(ws, "archived-child"), acceptingServices)
            .SendAsync([draft.Id], ct);

        Assert.Equal(1, result.SentFiles);
        Assert.Equal(0, result.FailedFiles);
        var message = Assert.Single(delivered);
        Assert.Equal("active-root", message.TargetSession);
        Assert.Contains($"[rc/{draft.Id}]", message.Text, StringComparison.Ordinal);
        Assert.Contains("var buggy = null;", message.Text, StringComparison.Ordinal);

        var rootTool = ReviewCommentTools.Create(new GitCli(), reviews).Single(static t => t.Definition.Name == "review_comments");
        var listed = await rootTool.InvokeAsync(new ToolCall("c1", "review_comments", "{}"), new ToolContext("active-root", ws), ct);
        Assert.False(listed.IsError);
        Assert.Contains("Null reference here.", listed.Content, StringComparison.Ordinal);
    }

    // B1 regression — multi-file DiffReviewController.SendFileAsync with fallback session reassignment must send every file
    // without an intermediate ReviewStore.Changed reload wiping remaining drafts or failing with Busy.
    [Fact]
    public Task DiffReviewController_multi_file_send_with_session_reassignment_sends_all_files() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        var diffA = MakeOneLineDiff("src/A.cs", "alpha");
        var diffB = MakeOneLineDiff("src/B.cs", "beta");
        var built = DiffDocumentBuilder.Build(
            [
                new DiffFileSpec(diffA, Collapsed: false, Embed: false, FullContext: true),
                new DiffFileSpec(diffB, Collapsed: false, Embed: false, FullContext: true),
            ],
            split: false);
        var doc = new TextDocument(built.Primary.Text);
        var items = new IDiffFileItem[] { new StubDiffFileItem(diffA), new StubDiffFileItem(diffB) };

        await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = "archived-child",
                FilePath = "src/A.cs",
                NewLineStart = 11,
                Body = "Fix A",
                Anchor = DiffAnchor.Create(diffA, 11, 1),
            },
            ct);
        await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = "archived-child",
                FilePath = "src/B.cs",
                NewLineStart = 11,
                Body = "Fix B",
                Anchor = DiffAnchor.Create(diffB, 11, 1),
            },
            ct);

        var delivered = new List<(string Target, string Text)>();
        var services = new ReviewServices(
            reviews,
            (target, text, _) =>
            {
                delivered.Add((target, text));
                return true;
            },
            static () => { })
        {
            ResolveTargetSession = static (_, _) => Task.FromResult<string?>("active-root"),
        };

        using var controller = new DiffReviewController();
        controller.FollowStore(true);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += (_, _) =>
        {
            if (controller.Drafts.Count == 2 && !controller.IsBusy)
            {
                loaded.TrySetResult();
            }
        };
        controller.Configure(new DiffReviewContext(services, new ReviewOwner(Workspace, "archived-child"), "base123"));
        controller.Rebind(doc, built.Primary.Map, items);
        if (controller.Drafts.Count < 2 || controller.IsBusy)
        {
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        var sentAll = await controller.SendFileAsync();

        Assert.True(sentAll);
        Assert.Equal(2, delivered.Count);
        Assert.All(delivered, entry => Assert.Equal("active-root", entry.Target));
        Assert.Contains(delivered, entry => entry.Text.Contains("Fix A", StringComparison.Ordinal));
        Assert.Contains(delivered, entry => entry.Text.Contains("Fix B", StringComparison.Ordinal));
        var sentComments = await reviews.QueryAsync(new ReviewQuery { WorkspacePath = Workspace, SessionId = "active-root" }, ct);
        Assert.Equal(2, sentComments.Count);
        Assert.All(sentComments, c => Assert.Equal(ReviewCommentStatus.Sent, c.Status));
    });

    // forge-core-sessions — branch reviews (step == null) also persist ReviewGuide with HeadCommit.
    [Fact]
    public async Task Branch_review_persists_review_guide_with_head_commit()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        var seam = new ReviewFindingSeam(reviews);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ReviewRunner(
            Scheduler(reply),
            new FixedChangeSets("deadbeef1234", "src/App.cs"),
            todos: null,
            guideWriter: seam);

        var run = await runner.RunAsync(
            new ReviewRunRequest
            {
                Brief = new ReviewBrief("Review branch changes", null, null, null, null, null),
                ChangeSet = new ReviewChangeSetRequest { WorkingDirectory = Workspace, SessionId = Session },
                Step = null,
                BindToTree = false,
                Context = new ToolContext(Session, Workspace),
                ParentAgentId = "main",
                Sink = NoOpAgentEventSink.Instance,
                OnEnded = () => ended.TrySetResult(),
            },
            ct);

        Assert.Equal(ReviewRunStatus.Started, run.Status);
        reply.SetResult(
            """
            ```json
            {"verdict":"approve","summary":"Adds unified review routing.","readingOrder":[{"path":"src/App.cs","why":"Core entry point"}],"findings":[]}
            ```
            """);

        await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var guide = await reviews.GetGuideAsync(Workspace, Session, stepId: null, ct);
        Assert.NotNull(guide);
        Assert.Equal("Adds unified review routing.", guide!.Guide.Summary);
        Assert.Equal("deadbeef1234", guide.HeadCommit);
        Assert.Equal("src/App.cs", Assert.Single(guide.Guide.ReadingOrder).Path);
    }

    [Fact]
    public async Task Branch_review_records_findings_as_panel_notes_and_does_not_word_the_report_as_a_step()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        await File.WriteAllTextAsync(Path.Combine(dir, "src", "App.cs"), "class App {}", ct);
        var reviews = new ReviewStore(dir);
        var seam = new ReviewFindingSeam(reviews);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };
        var runner = new ReviewRunner(
            scheduler,
            new FixedChangeSets("deadbeef1234", "src/App.cs"),
            todos: null,
            findingWriter: seam,
            guideWriter: seam);

        var run = await runner.RunAsync(
            new ReviewRunRequest
            {
                Brief = new ReviewBrief("Review branch changes"),
                ChangeSet = new ReviewChangeSetRequest { WorkingDirectory = dir, SessionId = Session },
                Step = null,
                BindToTree = false,
                Context = new ToolContext(Session, dir),
                ParentAgentId = "main",
                Sink = NoOpAgentEventSink.Instance,
            },
            ct);

        Assert.Equal(ReviewRunStatus.Started, run.Status);
        reply.SetResult(
            """
            ```json
            {"verdict":"request_changes","summary":"Branch has a defect.","findings":[{"severity":"major","path":"src/App.cs","startLine":1,"body":"Fix the branch defect."}]}
            ```
            """);
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var comment = Assert.Single(await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = dir, SessionId = Session, Limit = 100 },
            ct));
        Assert.Null(comment.StepId);
        Assert.Equal(ReviewSeverity.Note, comment.Severity);
        Assert.Equal(ReviewAuthor.Reviewer, comment.Author);
        Assert.Contains($"findings:\n- [#{comment.Id}] note src/App.cs:1 — Fix the branch defect.", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("Branch-review findings are recorded as notes and do not gate a step.", delivery.Report, StringComparison.Ordinal);
        Assert.DoesNotContain("Do not report the step", delivery.Report, StringComparison.Ordinal);
    }

    // M1 regression — ChangesViewModel subscribes to ReviewStore.Changed, loads guide on session attach, and clears on switch.
    [Fact]
    public Task ChangesViewModel_loads_updates_and_clears_review_guide_across_sessions() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "checkpoints"));
        using var changes = new ChangesViewModel(new GitCli(), checkpoints);
        var services = new ReviewServices(reviews, static (_, _, _) => true, static () => { });
        changes.ConfigureReview(services, confirmAsync: null);

        var guideLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changes.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChangesViewModel.ReviewGuideSummary) && changes.ReviewGuideSummary == "Step guide summary")
            {
                guideLoaded.TrySetResult();
            }
        };

        changes.Attach(new PanelContext("s-a", Workspace, null));
        await reviews.SaveGuideAsync(
            Workspace,
            "s-a",
            "step-1",
            new ReviewGuideContent("Step guide summary", [new Forge.Workspace.ReviewReadingStep("src/A.cs", "Start here")]),
            "abc1234",
            ct);

        await guideLoaded.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(changes.HasReviewGuide);
        Assert.Equal("Step guide summary", changes.ReviewGuideSummary);
        Assert.Equal("src/A.cs", Assert.Single(changes.ReviewGuideSteps).Path);

        // Switching to another session without a guide clears the previous session's guide immediately.
        changes.Attach(new PanelContext("s-b", Workspace, null));
        Assert.False(changes.HasReviewGuide);
        Assert.Equal(string.Empty, changes.ReviewGuideSummary);
        Assert.Empty(changes.ReviewGuideSteps);
    });

    // forge-app-editor + M2 — "Review next step" respects group order (never interleaving per-group order_index),
    // skips already-approved steps, and starts only the single next unapproved step.
    [Fact]
    public Task Review_next_step_respects_group_order_skips_approved_and_starts_only_one_step() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var reviews = new ReviewStore(dir);
        var group1 = await todos.FindOrCreateGroupAsync(Session, "Group 1", ct);
        var group2 = await todos.FindOrCreateGroupAsync(Session, "Group 2", ct);
        var step1A = await todos.AddAsync(new TodoAddRequest(Session, "G1 Step A", GroupId: group1.Id), ct);
        var step1B = await todos.AddAsync(new TodoAddRequest(Session, "G1 Step B", GroupId: group1.Id), ct);
        var step2C = await todos.AddAsync(new TodoAddRequest(Session, "G2 Step C", GroupId: group2.Id), ct);
        await todos.UpdateAsync(step1A.Id, null, TodoStatus.Done, null, ct);
        await todos.UpdateAsync(step1B.Id, null, TodoStatus.Done, null, ct);
        await todos.UpdateAsync(step2C.Id, null, TodoStatus.Done, null, ct);

        // Step 1A (Group 1, order 0) is already approved. Even though Step 2C has order 0 in Group 2,
        // Group 1's Step 1B (order 1) MUST be selected before Group 2's Step 2C.
        await reviews.SaveStepVerdictAsync(new StepVerdictRow(Session, step1A.Id, (int)ReviewVerdict.Approve, "aaa111", DateTimeOffset.UtcNow, "T1", 0), ct);

        var startedSteps = new List<string>();
        var seam = new StepReviewSeam(
            todos,
            (_, stepId, _) =>
            {
                startedSteps.Add(stepId);
                return Task.FromResult(startedSteps.Count == 1 ? ReviewStartResult.Started("rev-1", "child-1") : ReviewStartResult.Busy);
            },
            static (_, _, _) => Task.FromResult(new StepReviewApproval(true)));

        using var panel = new ReviewPanelViewModel(reviews, static _ => { }, static () => null, seam);
        panel.Attach(new PanelContext(Session, Workspace, null));
        await panel.ReviewAllAsync(ct);

        Assert.Equal([step1B.Id], startedSteps);
        Assert.Equal(InspectorStrings.ReviewPanelReviewAllDone(1), panel.Summary);
    });

    // forge-app-editor — overall comments written from the panel stamp CurrentStepId automatically, and unbound comments
    // can also be raised to blocking once a step is in progress.
    [Fact]
    public Task Overall_comment_stamps_current_step_and_unbound_comments_can_be_marked_blocking() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var reviews = new ReviewStore(dir);
        var step = await todos.AddAsync(Session, "Active step", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.InProgress, null, ct);

        var services = new ReviewServices(
            reviews,
            static (_, _, _) => true,
            static () => { },
            CurrentStepId: (_, _) => Task.FromResult<string?>(step.Id));
        var seam = new StepReviewSeam(
            todos,
            static (_, _, _) => Task.FromResult(ReviewStartResult.Empty),
            static (_, _, _) => Task.FromResult(new StepReviewApproval(true)));

        using var panel = new ReviewPanelViewModel(reviews, static _ => { }, () => services, seam);
        panel.Attach(new PanelContext(Session, Workspace, null));

        // Write an overall comment through the panel's own composer command: it must inherit CurrentStepId.
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ReviewPanelViewModel.IsOverallCommentOpen) && !panel.IsOverallCommentOpen)
            {
                closed.TrySetResult();
            }
        };
        panel.OpenOverallCommentCommand.Execute(null);
        panel.OverallCommentText = "Overall architectural concern";
        panel.SaveOverallCommentCommand.Execute(null);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var createdOverall = Assert.Single(await reviews.GetDraftsAsync(Workspace, Session, ct));
        Assert.Equal(ReviewCommentKind.Review, createdOverall.Kind);
        Assert.Equal(step.Id, createdOverall.StepId);

        // An unbound sent comment (created before any step started) must still allow CanBlock and block the active step.
        var openLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ReviewPanelViewModel.OpenCount) && panel.OpenCount == 1)
            {
                openLoaded.TrySetResult();
            }
        };
        var unbound = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = Session,
                FilePath = string.Empty,
                NewLineStart = 0,
                Body = "Missing integration check",
                Kind = ReviewCommentKind.Review,
                Severity = ReviewSeverity.Note,
                StepId = null,
            },
            ct);
        await reviews.MarkSentAsync([unbound.Id], ct);
        if (panel.OpenCount < 1)
        {
            await openLoaded.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        var row = Assert.Single(panel.Files.SelectMany(static g => g.Open));
        Assert.True(row.CanBlock);

        await panel.BlockAsync(row.Id, ct);
        var blocking = await reviews.OpenBlockingAsync(Session, step.Id, ct);
        Assert.Equal(unbound.Id, Assert.Single(blocking).Id);
    });

    // forge-core-storage + M4 — opening a PR from GitSyncViewModel wired to the real product EvaluatePullRequestPlanApprovalAsync
    // hard-refuses on NoSummary and Pending, and succeeds only once PlanApproval is Approved.
    [Fact]
    public Task Pull_request_compose_hard_refuses_until_real_plan_approval_is_approved() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var repo = Path.Combine(dir, "repo");
        var remote = Path.Combine(dir, "remote.git");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(remote);
        var git = new GitCli();
        async Task RunGit(string wd, params string[] args)
        {
            var r = await git.RunAsync(wd, args, ct);
            Assert.True(r.Success, $"git {string.Join(' ', args)} failed: {r.StandardError}");
        }

        await RunGit(repo, "init", "-b", "main", "-q");
        await RunGit(repo, "config", "user.email", "t@t");
        await RunGit(repo, "config", "user.name", "t");
        await RunGit(repo, "config", "commit.gpgsign", "false");
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "init", ct);
        await RunGit(repo, "add", "-A");
        await RunGit(repo, "commit", "-q", "-m", "init");
        await RunGit(repo, "remote", "add", "origin", remote);
        await RunGit(repo, "update-ref", "refs/remotes/origin/main", "HEAD");
        await RunGit(repo, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main");
        await RunGit(repo, "checkout", "-b", "feat/gate", "-q");
        await File.WriteAllTextAsync(Path.Combine(repo, "b.txt"), "work", ct);
        await RunGit(repo, "add", "-A");
        await RunGit(repo, "commit", "-q", "-m", "feat");
        await RunGit(repo, "update-ref", "refs/remotes/origin/feat/gate", "HEAD");
        await RunGit(repo, "branch", "--set-upstream-to=origin/feat/gate", "feat/gate");

        var preferences = new AppPreferences { PlanApprovalRequired = true };
        var todos = TempDirectories.Todos(dir);

        var refusedCount = 0;
        var refusedNotified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = new RecordingNotifications(() =>
        {
            refusedCount++;
            refusedNotified.TrySetResult();
        });
        var dialogCalls = 0;
        var configuredGh = new ConfiguredGh(() => null, git, () => TimeSpan.FromSeconds(5));
        using var sync = new GitSyncViewModel(
            git,
            new GitPanelSettings(() => GitPullStrategy.FastForwardOnly, () => TimeSpan.FromSeconds(30)),
            notifications: notifications,
            pullRequests: configuredGh.PullRequests,
            composePullRequest: _ =>
            {
                dialogCalls++;
                dialogOpened.TrySetResult();
                return Task.FromResult<PullRequestDraft?>(null);
            },
            checkPullRequestGate: (sid, token) =>
                MainWindowViewModel.EvaluatePullRequestPlanApprovalAsync(preferences, todos, sid, token));

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.PropertyChanged += (_, _) =>
        {
            if (sync.CanComposePullRequest)
            {
                ready.TrySetResult();
            }
        };
        sync.Attach(new PanelContext(Session, repo, repo));
        if (!sync.CanComposePullRequest)
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        // 1. NoSummary -> hard refused.
        sync.ComposePullRequestCommand.Execute(null);
        await refusedNotified.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(0, dialogCalls);
        Assert.Contains(notifications.Bodies, body => body == GitStrings.GitShipPlanApprovalRequired);

        // 2. Plan summary + step written, not yet approved (Pending) -> still hard refused.
        var group = await todos.FindOrCreateGroupAsync(Session, "Feature", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Implement gate", GroupId: group.Id), ct);
        var summaryText = "## Summary\nPR gate\n## Changes\n- Gate\n## Testing\n- Tests";
        await todos.SetPlanSummaryAsync(Session, summaryText, ct);

        refusedNotified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.ComposePullRequestCommand.Execute(null);
        await refusedNotified.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(0, dialogCalls);
        Assert.Equal(2, refusedCount);

        // 3. Plan approved -> gate allows opening the compose dialog.
        var items = await todos.ListAsync(Session, ct);
        Assert.True(await todos.SetPlanApprovalAsync(
            Session,
            PlanApproval.TextHash(summaryText),
            PlanApproval.StepsFingerprint(items),
            ct));

        sync.ComposePullRequestCommand.Execute(null);
        await dialogOpened.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(1, dialogCalls);
    });

    // forge-core-sessions + M3 — TodoTool.UpdateAsync checks both PlanApproval (matching exact persisted bytes without
    // asymmetric trimming) and StepGate before persisting plan summary text.
    [Fact]
    public async Task TodoTool_update_leaves_planSummary_unchanged_on_gate_refusal_and_preserves_whitespace_parity()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Implement feature", GroupId: group.Id), ct);
        const string originalSummary = "## Summary\nOriginal summary";
        await todos.SetPlanSummaryAsync(Session, originalSummary, ct);
        var items = await todos.ListAsync(Session, ct);
        Assert.True(await todos.SetPlanApprovalAsync(
            Session,
            PlanApproval.TextHash(originalSummary),
            PlanApproval.StepsFingerprint(items),
            ct));

        var gate = new StepGate(
            new StepReviewLedger(),
            new FixedProbe(StepChangeState.Dirty, "T1"),
            enabled: () => true);
        var tool = new TodoTool(todos, gate: gate, planApprovalRequired: () => true);

        // 1. Passing text with trailing newline differs from approved hash -> PlanApproval refuses on first attempt and
        //    must NOT mutate the stored summary in forge.db.
        var trailingArgs =
            $$"""{"operation":"update","id":"{{step.Id}}","status":"in_progress","planSummary":"## Summary\nOriginal summary\n"}""";
        var trailingRefusal = await tool.InvokeAsync(new ToolCall("c1", TodoTool.Name, trailingArgs), new ToolContext(Session, Workspace), ct);
        Assert.True(trailingRefusal.IsError);
        Assert.Equal(originalSummary, (await todos.GetPlanSummaryAsync(Session, ct))!.Text);
        Assert.Equal(TodoStatus.Pending, Assert.Single(await todos.ListAsync(Session, ct)).Status);

        // 2. Starting the step with the exact approved text passes PlanApproval without invalidating approval.
        var exactArgs =
            $$"""{"operation":"update","id":"{{step.Id}}","status":"in_progress","planSummary":"## Summary\nOriginal summary"}""";
        var started = await tool.InvokeAsync(new ToolCall("c2", TodoTool.Name, exactArgs), new ToolContext(Session, Workspace), ct);
        Assert.False(started.IsError);

        // 3. Finishing while StepGate refuses must NOT persist mutated summary text.
        var doneArgs =
            $$"""{"operation":"update","id":"{{step.Id}}","status":"done","verification":"dotnet test ok","planSummary":"## Summary\nMutated summary"}""";
        var stepGateRefusal = await tool.InvokeAsync(new ToolCall("c3", TodoTool.Name, doneArgs), new ToolContext(Session, Workspace), ct);
        Assert.True(stepGateRefusal.IsError);
        Assert.Equal(originalSummary, (await todos.GetPlanSummaryAsync(Session, ct))!.Text);
        Assert.Equal(TodoStatus.InProgress, Assert.Single(await todos.ListAsync(Session, ct)).Status);
    }

    // forge-core-sessions — uncommitted step re-review with both prior and current tree snapshots uses a tree-to-tree delta.
    [Fact]
    public async Task Uncommitted_step_rereview_at_same_head_uses_tree_delta()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var step = await todos.AddAsync(Session, "Work in progress", null, null, ct);
        var ledger = new StepReviewLedger();
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, "samehead1234", "T1");

        var requests = new List<ReviewChangeSetRequest>();
        var capturedPrompt = string.Empty;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply, prompt => capturedPrompt = prompt);
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets("samehead1234", requests),
            todos,
            ledger: ledger,
            changeProbe: new FixedProbe(StepChangeState.Dirty, "T2"),
            reviewCompleted: notice => settled.TrySetResult(notice));

        var run = await runner.RunAsync(
            new ReviewRunRequest
            {
                Brief = ReviewRunner.StepBrief(step, null),
                ChangeSet = new ReviewChangeSetRequest { WorkingDirectory = Workspace, SessionId = Session, Commit = null },
                Step = step,
                BindToTree = true,
                Context = new ToolContext(Session, Workspace),
                ParentAgentId = "main",
                Sink = NoOpAgentEventSink.Instance,
            },
            ct);

        Assert.Equal(ReviewRunStatus.Started, run.Status);
        var sent = Assert.Single(requests);
        Assert.Equal("T1", sent.FromTree);
        Assert.Equal("T2", sent.ToTree);
        Assert.Null(sent.Base);
        Assert.Null(sent.Commit);
        Assert.Contains("only what changed since reviewed snapshot T1", capturedPrompt, StringComparison.Ordinal);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    // forge-core-sessions — when the previously reviewed snapshot tree no longer resolves, runner falls back to the full change set.
    [Fact]
    public async Task Uncommitted_step_rereview_falls_back_to_full_change_set_when_previous_tree_is_lost()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var step = await todos.AddAsync(Session, "Work in progress", null, null, ct);
        var ledger = new StepReviewLedger();
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, "samehead1234", "deadtree1234");

        var requests = new List<ReviewChangeSetRequest>();
        var capturedPrompt = string.Empty;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply, prompt => capturedPrompt = prompt);
        var runner = new ReviewRunner(
            scheduler,
            new FailingTreeDeltaChangeSets("samehead1234", requests),
            todos,
            ledger: ledger,
            changeProbe: new FixedProbe(StepChangeState.Dirty, "T2"),
            reviewCompleted: notice => settled.TrySetResult(notice));

        var run = await runner.RunAsync(
            new ReviewRunRequest
            {
                Brief = ReviewRunner.StepBrief(step, null),
                ChangeSet = new ReviewChangeSetRequest { WorkingDirectory = Workspace, SessionId = Session, Commit = null },
                Step = step,
                BindToTree = true,
                Context = new ToolContext(Session, Workspace),
                ParentAgentId = "main",
                Sink = NoOpAgentEventSink.Instance,
            },
            ct);

        Assert.Equal(ReviewRunStatus.Started, run.Status);
        Assert.Equal(2, requests.Count);
        Assert.Equal("deadtree1234", requests[0].FromTree);
        Assert.Null(requests[1].FromTree);
        Assert.Null(requests[1].Base);
        Assert.Contains("RE-REVIEW BASE LOST", capturedPrompt, StringComparison.Ordinal);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    // forge-core-sessions — when a delta build fails without base loss (e.g. git capture limit), runner does not fall back to full diff.
    [Fact]
    public async Task Uncommitted_step_rereview_does_not_fall_back_to_full_change_set_when_delta_cannot_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var step = await todos.AddAsync(Session, "Work in progress", null, null, ct);
        var ledger = new StepReviewLedger();
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, "samehead1234", "T1");

        var requests = new List<ReviewChangeSetRequest>();
        var notices = new List<ReviewCompletion>();
        var scheduler = Scheduler(new TaskCompletionSource<string>(), _ => { });
        var runner = new ReviewRunner(
            scheduler,
            new FailingTreeDeltaChangeSets("samehead1234", requests, canFallbackToFull: false),
            todos,
            ledger: ledger,
            changeProbe: new FixedProbe(StepChangeState.Dirty, "T2"),
            reviewCompleted: notices.Add);

        var run = await runner.RunAsync(
            new ReviewRunRequest
            {
                Brief = ReviewRunner.StepBrief(step, null),
                ChangeSet = new ReviewChangeSetRequest { WorkingDirectory = Workspace, SessionId = Session, Commit = null },
                Step = step,
                BindToTree = true,
                Context = new ToolContext(Session, Workspace),
                ParentAgentId = "main",
                Sink = NoOpAgentEventSink.Instance,
            },
            ct);

        Assert.Equal(ReviewRunStatus.Failed, run.Status);
        var single = Assert.Single(requests);
        Assert.Equal("T1", single.FromTree);
        Assert.Contains("capture limit", run.Text, StringComparison.OrdinalIgnoreCase);
    }

    // B2 regression — truly concurrent step reviews (entering while the first is paused inside async ProbeAsync before spawn)
    // must reserve the pending slot atomically so only one Reviewer starts and the second is immediately refused.
    [Fact]
    public async Task Concurrent_step_reviews_race_in_probe_and_only_one_starts()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var step = await todos.AddAsync(Session, "Step under review", null, null, ct);
        var ledger = new StepReviewLedger();
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ReviewRunner(
            Scheduler(reply),
            new FixedChangeSets("head1234", "src/A.cs"),
            todos,
            ledger: ledger,
            changeProbe: new GatedProbe(probeEntered, releaseProbe, "T1"),
            reviewCompleted: notice => settled.TrySetResult(notice));

        ReviewRunRequest MakeRequest() => new()
        {
            Brief = ReviewRunner.StepBrief(step, null),
            ChangeSet = new ReviewChangeSetRequest { WorkingDirectory = Workspace, SessionId = Session },
            Step = step,
            BindToTree = true,
            Context = new ToolContext(Session, Workspace),
            ParentAgentId = "main",
            Sink = NoOpAgentEventSink.Instance,
        };

        var firstTask = runner.RunAsync(MakeRequest(), ct).AsTask();
        // Wait until call #1 is inside async ProbeAsync (before git diff and before spawning Reviewer).
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Call #2 enters concurrently while call #1 is mid-probe: atomic reservation rejects call #2 immediately.
        var second = await runner.RunAsync(MakeRequest(), ct);
        Assert.Equal(ReviewRunStatus.Failed, second.Status);
        Assert.Contains("already has a review in flight", second.Text, StringComparison.Ordinal);

        releaseProbe.SetResult();
        var first = await firstTask;
        Assert.Equal(ReviewRunStatus.Started, first.Status);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    // forge-app-editor — deleting an old handed-off loose item after its turn ended does not stop a later unrelated turn;
    // PromoteAsync reuses an existing group with the same trimmed title.
    [Fact]
    public Task Todo_work_item_clears_on_turn_end_and_promote_deduplicates_group_title() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Todos(dir);
        var host = new FakeTodoHost();
        using var panel = new TodoListViewModel(store, committer: null, host);
        panel.Attach(Session);
        await panel.RefreshAsync(ct);

        panel.NewTitle = "Old loose item";
        await panel.AddAsync(ct);
        await panel.RefreshAsync(ct);
        var oldItem = Assert.Single(panel.Loose);

        panel.NotifyTurnCompleted(Session);
        host.IsRunning = true;

        await panel.RemoveAsync(oldItem, ct);
        Assert.Equal(0, host.Stops);

        var existingGroup = await store.FindOrCreateGroupAsync(Session, "Auth refactor", ct);
        var loose = await store.AddAsync(new TodoAddRequest(Session, "  Auth refactor  "), ct);
        var promoted = await store.PromoteAsync(loose.Id, null, ct);

        Assert.NotNull(promoted);
        Assert.Equal(existingGroup.Id, promoted!.Id);
        Assert.Single(await store.ListGroupsAsync(Session, ct));
    });

    private static FileDiff MakeOneLineDiff(string path, string text) => new(
        path,
        path,
        FileDiffStatus.Modified,
        IsBinary: false,
        [
            new DiffHunk(
                10,
                2,
                10,
                2,
                [
                    new DiffLine(DiffLineKind.Context, 10, 10, "context"),
                    new DiffLine(DiffLineKind.Removed, 11, 0, "old " + text),
                    new DiffLine(DiffLineKind.Added, 0, 11, "new " + text),
                ]),
        ]);

    private static SubAgentScheduler Scheduler(TaskCompletionSource<string> reply, Action<string>? onPrompt = null)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        scheduler.Runner = async (instance, message, sink, ct) =>
        {
            onPrompt?.Invoke(string.Join("\n", message.Content.OfType<TextBlock>().Select(static b => b.Text)));
            instance.Add(message, 1);
            var text = await reply.Task.WaitAsync(ct).ConfigureAwait(false);
            instance.Add(ChatMessage.Assistant(text), 2);
            return new AgentRunResult(text, TokenUsage.Empty, StopReason.EndTurn);
        };
        return scheduler;
    }

    private sealed class StubDiffFileItem(FileDiff diff) : IDiffFileItem
    {
        private static readonly System.Windows.Input.ICommand NoOp = new RelayCommand(static () => { });

        public event PropertyChangedEventHandler? PropertyChanged
        {
            add { }
            remove { }
        }

        public FileDiff Diff { get; } = diff;
        public string Path => Diff.Path;
        public string Badge => "M";
        public int Added => 1;
        public int Removed => 1;
        public IReadOnlyList<IDiffBlockItem> Blocks { get; } = [];
        public int KeptCount => 0;
        public string KeptSummary => string.Empty;
        public bool IsViewed { get; set; }
        public bool IsCollapsed { get; set; }
        public bool IsMarkdown => false;
        public bool IsMarkdownPreview { get; set; }
        public bool IsImage => false;
        public Task<ImageDiffSides> ReadImageSidesAsync(CancellationToken ct = default) =>
            Task.FromResult(ImageDiffSides.None);
        public bool HasFullContext => true;
        public bool CanLoadContext => false;
        public Task<bool> LoadFullContextAsync() => Task.FromResult(false);
        public bool CanRevert => false;
        public System.Windows.Input.ICommand RevertFileCommand => NoOp;
        public System.Windows.Input.ICommand OpenInEditorCommand => NoOp;
        public System.Windows.Input.ICommand CopyPathCommand => NoOp;
        public System.Windows.Input.ICommand ToggleCollapsedCommand => NoOp;
    }

    private sealed class StubTool(string name) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, "stub", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    private sealed class FixedProbe(StepChangeState state, string? tree) : IStepChangeProbe
    {
        public Task<StepChangeProbe> ProbeAsync(string sessionId, string workingDirectory, CancellationToken ct) =>
            Task.FromResult(new StepChangeProbe(state, "changed", tree));
    }

    private sealed class GatedProbe(TaskCompletionSource entered, TaskCompletionSource release, string tree) : IStepChangeProbe
    {
        public async Task<StepChangeProbe> ProbeAsync(string sessionId, string workingDirectory, CancellationToken ct)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return new StepChangeProbe(StepChangeState.Dirty, "changed", tree);
        }
    }

    private sealed class FixedChangeSets(string headCommit, string filePath) : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Branch = "feat/test",
                HeadCommit = headCommit,
                Base = request.Base ?? "base0000",
                Files = [new ReviewChangedFile(filePath, "modified", IsBinary: false)],
                Commits = [new ReviewCommit(headCommit, "test commit")],
                DiffText = $"diff --git a/{filePath} b/{filePath}\n+changed\n",
            }));
    }

    private sealed class RecordingChangeSets(string headCommit, List<ReviewChangeSetRequest> recorded) : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct)
        {
            recorded.Add(request);
            return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Branch = "feat/test",
                HeadCommit = headCommit,
                Base = request.FromTree ?? request.Base ?? "main0000",
                TreeDelta = !string.IsNullOrWhiteSpace(request.FromTree),
                Files = [new ReviewChangedFile("src/A.cs", "modified", IsBinary: false)],
                Commits = string.IsNullOrWhiteSpace(request.FromTree) ? [new ReviewCommit(headCommit, "commit")] : [],
                DiffText = "diff --git a/src/A.cs b/src/A.cs\n+fix\n",
            }));
        }
    }

    private sealed class FailingTreeDeltaChangeSets(string headCommit, List<ReviewChangeSetRequest> recorded, bool canFallbackToFull = true)
        : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct)
        {
            recorded.Add(request);
            if (!string.IsNullOrWhiteSpace(request.FromTree))
            {
                return Task.FromResult(
                    ReviewChangeSetResult.Failed(
                        canFallbackToFull
                            ? $"Tree '{request.FromTree}' does not exist."
                            : "The diff is larger than git's capture limit.",
                        canFallbackToFull));
            }

            return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Branch = "feat/test",
                HeadCommit = headCommit,
                Base = request.Base ?? "main0000",
                Files = [new ReviewChangedFile("src/A.cs", "modified", IsBinary: false)],
                Commits = [new ReviewCommit(headCommit, "commit")],
                DiffText = "diff --git a/src/A.cs b/src/A.cs\n+fix\n",
            }));
        }
    }

    private sealed class RecordingNotifications(Action? onNotified = null) : INotifications
    {
        public List<string> Bodies { get; } = [];

        public Task NotifyAsync(NotificationLevel level, LocText title, LocText body, string? key = null, NotificationAction? action = null, CancellationToken ct = default)
        {
            Bodies.Add(body.Resolve());
            onNotified?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class FakeTodoHost : ITodoPanelHost
    {
        public bool IsRunning { get; set; }

        public bool HasQueuedWork { get; set; }

        public bool PlanAwaitsApproval { get; set; }

        public int Stops { get; private set; }

        public void OpenPlan()
        {
        }

        public AgentHandoff HandoffToAgent(string prompt) => AgentHandoff.Sent;

        public void StopTurn() => Stops++;
    }
}
