using Forge.Abstractions;
using Forge.App.Preferences;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The rules that close a review round down to something a person can trust: a comment that names no step cannot claim to hold
/// one back, and a review that ended without a verdict says so instead of looking like one that never happened.
/// </summary>
public sealed class ReviewRoundClosingTests : IDisposable
{
    private const string Workspace = "D:/work/repo";
    private const string Session = "s1";
    private const string Step = "step-1";
    private readonly string dir = TempDirectories.Create("forge-review-round-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private static NewReviewComment Branch(ReviewSeverity severity) => new()
    {
        WorkspacePath = Workspace,
        SessionId = Session,
        FilePath = "a.cs",
        NewLineStart = 4,
        Body = "the branch as a whole reads oddly",
        Severity = severity,
    };

    // forge-workspace/R11 — nothing consumes a branch-level blocking comment (the gate asks per step, and no pull-request gate
    // exists), so storing one as blocking would show a person a row that holds nothing back.
    [Fact]
    public async Task A_comment_that_names_no_step_is_stored_as_a_note_whatever_was_asked_for()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);

        var added = await reviews.AddAsync(Branch(ReviewSeverity.Blocking), ct);

        Assert.Null(added.StepId);
        Assert.Equal(ReviewSeverity.Note, added.Severity);
        Assert.False(added.IsBlocking);
        Assert.Empty(await reviews.OpenBlockingByFileAsync(Workspace, Session, ct));
    }

    // forge-workspace/R11 — the same clamp has to hold on the write that raises a comment, not just on the one that creates it.
    [Fact]
    public async Task Raising_a_step_less_comment_writes_a_note_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        var added = await reviews.AddAsync(Branch(ReviewSeverity.Note), ct);
        await reviews.MarkSentAsync([added.Id], ct);

        Assert.True(await reviews.SetSeverityAsync(added.Id, ReviewSeverity.Blocking, ct));
        Assert.Equal(ReviewSeverity.Note, (await reviews.GetAsync(added.Id, ct))!.Severity);

        // Bound to a step it is a real blocking finding again: the clamp is about the missing step, not about the comment.
        await reviews.SetStepAsync(added.Id, Step, ct);
        Assert.True(await reviews.SetSeverityAsync(added.Id, ReviewSeverity.Blocking, ct));
        Assert.Single(await reviews.OpenBlockingAsync(Session, Step, ct));
    }

    // forge-workspace/R11 — clearing the step has to take the severity with it in the same write: a step-less row that still
    // claims to block is a row nothing reads and a panel that lies about it.
    [Fact]
    public async Task Unbinding_a_comment_from_its_step_drops_it_to_a_note_in_one_write()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        var added = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = Session,
                FilePath = "a.cs",
                NewLineStart = 4,
                Body = "the guard is gone",
                Severity = ReviewSeverity.Blocking,
                StepId = Step,
            },
            ct);
        await reviews.MarkSentAsync([added.Id], ct);
        Assert.Single(await reviews.OpenBlockingAsync(Session, Step, ct));

        Assert.True(await reviews.SetStepAsync(added.Id, null, ct));

        var stored = (await reviews.GetAsync(added.Id, ct))!;
        Assert.Null(stored.StepId);
        Assert.Equal(ReviewSeverity.Note, stored.Severity);
        Assert.Empty(await reviews.OpenBlockingAsync(Session, Step, ct));
    }

    // forge-workspace/R11 — a database written before the rule keeps rows that were blocking without a step; opening it has to
    // lower them once, and opening it again must not write anything further.
    [Fact]
    public async Task Opening_an_older_database_lowers_step_less_blocking_rows_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(dir, "reviews.db");
        Directory.CreateDirectory(dir);
        await using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE review_comments (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    workspace_path TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    new_line_start INTEGER NOT NULL,
                    new_line_end INTEGER NOT NULL,
                    body TEXT NOT NULL,
                    status TEXT NOT NULL,
                    is_resolved INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    sent_at TEXT NULL,
                    base_commit TEXT NULL,
                    anchor_json TEXT NULL,
                    reply_verdict TEXT NULL,
                    reply_text TEXT NULL,
                    author TEXT NOT NULL DEFAULT 'user',
                    severity INTEGER NOT NULL DEFAULT 2,
                    step_id TEXT NULL
                );
                INSERT INTO review_comments
                    (workspace_path, session_id, file_path, new_line_start, new_line_end, body, status, is_resolved,
                     created_at, updated_at, sent_at, severity, step_id)
                VALUES
                    ('D:/work/repo', 's1', 'a.cs', 4, 4, 'legacy branch finding', 'sent', 0, '2025-01-01', '2025-01-01',
                     '2025-01-01', 3, NULL),
                    ('D:/work/repo', 's1', 'a.cs', 8, 8, 'legacy step finding', 'sent', 0, '2025-01-01', '2025-01-01',
                     '2025-01-01', 3, 'step-1');
                """;
            await command.ExecuteNonQueryAsync(ct);
        }

        SqliteConnection.ClearAllPools();
        var reviews = new ReviewStore(dir);
        var all = await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = Workspace, SessionId = Session, Limit = 10 },
            ct);

        var branch = Assert.Single(all, comment => comment.NewLineStart == 4);
        Assert.Equal(ReviewSeverity.Note, branch.Severity);
        var step = Assert.Single(all, comment => comment.NewLineStart == 8);
        Assert.Equal(ReviewSeverity.Blocking, step.Severity);
        Assert.Single(await reviews.OpenBlockingAsync(Session, Step, ct));
    }

    // forge-workspace — the guide (summary and reading order) is a per-review record, keyed by the target it belongs to: a
    // step's or the branch's, whichever the review covered.
    [Fact]
    public async Task A_guide_is_stored_per_review_target_and_an_empty_one_leaves_the_last_in_place()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        var first = new ReviewGuideContent(
            "It moves the badge into its own view.",
            [new Forge.Workspace.ReviewReadingStep("src/Badge.cs", "the state it reads"), new Forge.Workspace.ReviewReadingStep("src/BadgeView.axaml", "where it is drawn")]);

        await reviews.SaveGuideAsync(Workspace, Session, Step, first, "abc1234", ct);

        var read = await reviews.GetGuideAsync(Workspace, Session, Step, ct);
        Assert.NotNull(read);
        Assert.Equal(Step, read.StepId);
        Assert.Equal("It moves the badge into its own view.", read.Guide.Summary);
        Assert.Equal(["src/Badge.cs", "src/BadgeView.axaml"], read.Guide.ReadingOrder.Select(static step => step.Path));
        Assert.Equal("abc1234", read.HeadCommit);

        // The branch's guide is a different record; a step review never overwrites it and vice versa.
        Assert.Null(await reviews.GetGuideAsync(Workspace, Session, null, ct));
        await reviews.SaveGuideAsync(Workspace, Session, null, new ReviewGuideContent("A branch-wide rename.", []), null, ct);
        Assert.Equal("A branch-wide rename.", (await reviews.GetGuideAsync(Workspace, Session, null, ct))!.Guide.Summary);
        Assert.Equal("It moves the badge into its own view.", (await reviews.GetGuideAsync(Workspace, Session, Step, ct))!.Guide.Summary);

        // A reviewer that only reported findings did not withdraw what the last one said.
        await reviews.SaveGuideAsync(Workspace, Session, Step, ReviewGuideContent.Empty, null, ct);
        Assert.Equal("It moves the badge into its own view.", (await reviews.GetGuideAsync(Workspace, Session, Step, ct))!.Guide.Summary);

        // The newest one replaces it, and the branch's record is untouched by that.
        await reviews.SaveGuideAsync(Workspace, Session, Step, new ReviewGuideContent("Second look.", []), "def5678", ct);
        Assert.Equal("Second look.", (await reviews.GetGuideAsync(Workspace, Session, Step, ct))!.Guide.Summary);
        Assert.Equal("A branch-wide rename.", (await reviews.GetGuideAsync(Workspace, Session, null, ct))!.Guide.Summary);
    }

    // forge-workspace — a region comment is about a part of a file that has no lines: stored with its file and no line numbers,
    // positioned by its region, and never carrying a line anchor as well.
    [Fact]
    public async Task A_region_comment_is_stored_without_lines_and_with_its_region()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);

        var added = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = Session,
                FilePath = "docs/diagram.png",
                NewLineStart = 0,
                Body = "this arrow points the wrong way",
                Region = ReviewRegionAnchor.Image(0.25, 0.5, 0.4, 0.2, "hash-1"),
            },
            ct);

        Assert.True(added.IsRegion);
        Assert.Equal(0, added.NewLineStart);
        Assert.Equal(0, added.NewLineEnd);
        Assert.Equal(ReviewRegionKind.Image, added.Region!.Kind);
        Assert.Equal(0.25, added.Region.Left);
        Assert.Equal("hash-1", added.Region.ContentHash);

        var read = (await reviews.GetAsync(added.Id, ct))!;
        Assert.Equal(added.Region, read.Region);
        Assert.Equal("docs/diagram.png", read.FilePath);
    }

    // forge-workspace — a diff anchor is a position among lines, so a region comment carrying one as well is a shape the store
    // refuses rather than stores two contradictory positions for.
    [Fact]
    public async Task A_region_comment_cannot_also_carry_a_line_anchor()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);

        await Assert.ThrowsAsync<ArgumentException>(() => reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = Session,
                FilePath = "docs/diagram.png",
                NewLineStart = 0,
                Body = "positioned twice",
                Region = ReviewRegionAnchor.Image(0, 0, 0.5, 0.5, "hash-1"),
                Anchor = new Forge.Workspace.DiffAnchor("docs/diagram.png", "@@ -1 +1 @@", 0, 1, 1, 1, "hash-1"),
            },
            ct));
    }

    // forge-workspace — the anchor is the file's bytes: a changed file makes the comment outdated, and there is no re-anchoring
    // to guess where a rectangle moved.
    [Fact]
    public void A_region_is_outdated_once_the_files_bytes_change()
    {
        var region = ReviewRegionAnchor.Image(0.1, 0.2, 0.3, 0.4, "bytes-when-written");

        Assert.False(region.IsOutdatedAgainst("bytes-when-written"));
        Assert.True(region.IsOutdatedAgainst("bytes-after-an-edit"));
        // A file that can no longer be read cannot confirm the region either.
        Assert.True(region.IsOutdatedAgainst(null));
    }

    // forge-workspace — each kind says where it points, which is what the panel row and the agent's list both show.
    [Fact]
    public void Every_region_kind_describes_itself()
    {
        Assert.Equal("image region 25%-65%, 50%-70%", ReviewRegionAnchor.Image(0.25, 0.5, 0.4, 0.2, "h").Describe());
        Assert.Equal("table block rows 2-4, columns 1-3", ReviewRegionAnchor.Table(2, 4, 1, 3, "h").Describe());
        Assert.Equal("table cell row 2, column 3", ReviewRegionAnchor.Table(2, 2, 3, 3, "h").Describe());
        Assert.Equal("notebook cell 7", ReviewRegionAnchor.Notebook(7, "h").Describe());
    }

    // forge-workspace — a region outside the picture or with no extents is a coordinate nobody could have drawn, so it is refused
    // rather than clamped into a position the person never selected.
    [Fact]
    public void An_impossible_region_is_refused_at_construction()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ReviewRegionAnchor.Image(0.9, 0, 0.4, 0.1, "h"));
        Assert.Throws<ArgumentOutOfRangeException>(() => ReviewRegionAnchor.Image(0, 0, 0, 0.1, "h"));
        Assert.Throws<ArgumentOutOfRangeException>(() => ReviewRegionAnchor.Table(4, 2, 0, 0, "h"));
        Assert.Throws<ArgumentOutOfRangeException>(() => ReviewRegionAnchor.Notebook(-1, "h"));
    }

    // forge-core-sessions — the auto re-review stands down while a review of the same step is already reading it: two pending
    // marks over one content would give the step two verdicts, and the later would silently replace the earlier.
    [Fact]
    public async Task A_fix_is_not_re_reviewed_while_a_review_of_that_step_is_already_running()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.InProgress, null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = static _ => throw new InvalidOperationException("no model is asked here"),
            Todos = todos,
            Tools = [],
            Agents = [new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ["read"])],
            Layers = new PromptLayers(string.Empty, null, null),
            Composer = new PromptComposer(),
            Reviews = new OneFileChangeSets(),
            StepChanges = new FixedProbe("T1"),
            // The verdict a fix answers is what the store holds from an earlier run: the host loads it, which is the same path a
            // restarted app takes.
            StepReviewStore = new SeededStepReviews(new StepReviewEntry(
                step.Id, new StepReviewRecord(ReviewVerdict.RequestChanges, "aaaaaaa", DateTimeOffset.UtcNow, "T1"), 1)),
            ReviewFix = () => new ReviewFixPolicy(AutoFix: false, MaxRounds: 3),
            ReviewCompleted = notice => settled.TrySetResult(notice),
        });
        host.SubAgents.Runner = async (instance, message, sink, token) =>
        {
            instance.Add(message, 1);
            var text = await reply.Task.WaitAsync(token).ConfigureAwait(false);
            instance.Add(ChatMessage.Assistant(text), 2);
            return new AgentRunResult(text, TokenUsage.Empty, StopReason.EndTurn);
        };

        // A review of the step is started by hand and is still reading: the committed fix does not start a second one.
        Assert.Equal(ReviewStartStatus.Started, (await host.StartReviewAsync(Session, "wd", step.Id, ct)).Status);
        Assert.False(await host.StartAutoRereviewAsync(Session, "wd", step.Id, ct));

        // That review answers request changes, so the fix it reports is still worth its own review - and the claim was not spent
        // by the refusal above.
        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"summary\":\"The badge is still wrong.\",\"findings\":[{\"severity\":\"major\",\"body\":\"The badge is still wrong.\"}]}\n```");
        // The notice is what says the report was shaped, the pending mark dropped and the ledger written; yielding instead
        // would race the scheduler's own thread.
        await settled.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.True(await host.StartAutoRereviewAsync(Session, "wd", step.Id, ct));
    }

    // forge-workspace/R14 — reassigning comments to the active fallback session moves their ownership and notifies each affected scope once.
    [Fact]
    public async Task Reassigning_comments_moves_them_to_the_target_session_and_notifies_both_scopes()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        var added = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = "child-archived",
                FilePath = "src/A.cs",
                NewLineStart = 4,
                Body = "Check null guard",
            },
            ct);

        var notified = new List<(string Workspace, string Session)>();
        reviews.Changed += (_, e) => notified.Add((e.WorkspacePath, e.SessionId));

        var moved = await reviews.ReassignSessionAsync([added.Id], Session, ct);

        Assert.Equal(1, moved);
        Assert.Empty(await reviews.GetDraftsAsync(Workspace, "child-archived", ct));
        var movedDraft = Assert.Single(await reviews.GetDraftsAsync(Workspace, Session, ct));
        Assert.Equal(added.Id, movedDraft.Id);
        // Exactly one notification for the old scope and one for the new scope.
        Assert.Equal(2, notified.Count);
        Assert.Contains((Workspace, "child-archived"), notified);
        Assert.Contains((Workspace, Session), notified);
    }

    // forge-core-sessions — only null (model-spawned) and "user" (user-driven Agent session) are valid child_driver values.
    [Fact]
    public async Task Only_null_and_user_child_driver_are_accepted()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new Forge.Core.Storage.SqliteSessionStore(Path.Combine(dir, "sessions"));
        var root = await store.CreateAsync(
            new SessionCreate(Workspace, "the workspace") { WorktreePath = Workspace },
            ct);

        var modelChild = await store.CreateAsync(
            new SessionCreate(Workspace, "Scout") { ParentSessionId = root.Id, WorktreePath = Workspace, ChildDriver = null },
            ct);
        var userChild = await store.CreateAsync(
            new SessionCreate(Workspace, "Worker")
            {
                ParentSessionId = root.Id,
                WorktreePath = Workspace,
                ChildDriver = Forge.Core.Storage.StorageSchema.ChildDriverUser,
            },
            ct);
        Assert.Null(modelChild.ChildDriver);
        Assert.Equal(Forge.Core.Storage.StorageSchema.ChildDriverUser, userChild.ChildDriver);

        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateAsync(
            new SessionCreate(Workspace, "Legacy review chat")
            {
                ParentSessionId = root.Id,
                WorktreePath = Workspace,
                ChildDriver = "review-file",
            },
            ct));
    }

    // forge-workspace/R14 — saving a guide raises Changed once, GetLatestGuideAsync returns the latest of step/branch guides,
    // empty guides do not overwrite, and copy/delete keep guides & regions intact.
    [Fact]
    public async Task Guide_writes_notify_latest_lookup_copy_and_delete()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        var notified = new List<(string Workspace, string Session)>();
        reviews.Changed += (_, e) => notified.Add((e.WorkspacePath, e.SessionId));

        await reviews.SaveGuideAsync(
            Workspace,
            Session,
            "step-1",
            new ReviewGuideContent("Step 1 summary", [new Forge.Workspace.ReviewReadingStep("src/A.cs", "Entry point")]),
            "abc1234",
            ct);

        var firstNotice = Assert.Single(notified);
        Assert.Equal((Workspace, Session), firstNotice);
        var latest = await reviews.GetLatestGuideAsync(Workspace, Session, ct);
        Assert.NotNull(latest);
        Assert.Equal("step-1", latest!.StepId);
        Assert.Equal("Step 1 summary", latest.Guide.Summary);
        Assert.Equal("abc1234", latest.HeadCommit);

        // An empty guide writes nothing and raises no notification, leaving the previous guide intact.
        notified.Clear();
        await reviews.SaveGuideAsync(Workspace, Session, "step-1", ReviewGuideContent.Empty, "abc1234", ct);
        Assert.Empty(notified);
        Assert.Equal("Step 1 summary", (await reviews.GetLatestGuideAsync(Workspace, Session, ct))!.Guide.Summary);

        // A later branch guide supersedes the earlier step guide in GetLatestGuideAsync while step-1 remains addressable.
        await reviews.SaveGuideAsync(
            Workspace,
            Session,
            stepId: null,
            new ReviewGuideContent("Branch summary", [new Forge.Workspace.ReviewReadingStep("src/B.cs", "Branch change")]),
            "def5678",
            ct);
        Assert.Single(notified);
        var latestAfterBranch = await reviews.GetLatestGuideAsync(Workspace, Session, ct);
        Assert.NotNull(latestAfterBranch);
        Assert.Null(latestAfterBranch!.StepId);
        Assert.Equal("Branch summary", latestAfterBranch.Guide.Summary);
        Assert.Equal("def5678", latestAfterBranch.HeadCommit);
        Assert.Equal("Step 1 summary", (await reviews.GetGuideAsync(Workspace, Session, "step-1", ct))!.Guide.Summary);

        var region = ReviewRegionAnchor.Image(0.1, 0.2, 0.3, 0.4, "deadbeef");
        await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = Session,
                FilePath = "docs/diagram.png",
                NewLineStart = 0,
                Body = "Check label",
                Region = region,
            },
            ct);

        await reviews.CopySessionAsync(Workspace, Session, "s2", ct);
        var copiedGuide = await reviews.GetLatestGuideAsync(Workspace, "s2", ct);
        Assert.NotNull(copiedGuide);
        Assert.Equal("Branch summary", copiedGuide!.Guide.Summary);
        var copiedComments = await reviews.QueryAsync(new ReviewQuery { WorkspacePath = Workspace, SessionId = "s2" }, ct);
        Assert.Equal(region, Assert.Single(copiedComments).Region);

        await reviews.DeleteSessionAsync(Session, ct);
        Assert.Null(await reviews.GetLatestGuideAsync(Workspace, Session, ct));
    }

    // forge-core-sessions/R6 — an approval given by hand is refused while a reviewer is still reading the step: the two write
    // the same ledger row, so the later one would silently replace the earlier.
    [Fact]
    public async Task A_hand_made_approval_is_refused_while_the_step_is_being_reviewed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.InProgress, null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new AgentHost(
            new AgentHostOptions
            {
                Providers = static _ => throw new InvalidOperationException("no model is asked here"),
                Todos = todos,
                Tools = [],
                Agents = [new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ["read"])],
                Layers = new PromptLayers(string.Empty, null, null),
                Composer = new PromptComposer(),
                Reviews = new OneFileChangeSets(),
                StepChanges = new FixedProbe("T1"),
                ReviewFix = () => new ReviewFixPolicy(AutoFix: false, MaxRounds: 3),
                ReviewCompleted = notice => settled.TrySetResult(notice),
            });
        host.SubAgents.Runner = async (instance, message, sink, token) =>
        {
            instance.Add(message, 1);
            var text = await reply.Task.WaitAsync(token).ConfigureAwait(false);
            instance.Add(ChatMessage.Assistant(text), 2);
            return new AgentRunResult(text, TokenUsage.Empty, StopReason.EndTurn);
        };

        var started = await host.StartReviewAsync(Session, "wd", step.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, started.Status);

        // The reviewer is reading: a hand-made approval of the same step would write the row its report is about to overwrite.
        var refused = await host.ApproveStepReviewAsync(Session, "wd", step.Id, ct);
        Assert.False(refused.Ok);
        Assert.Contains("still running", refused.Reason, StringComparison.Ordinal);

        // Once its report lands the pending mark is gone and a hand-made approval is accepted on the same content.
        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"summary\":\"The badge is still wrong.\",\"findings\":[{\"severity\":\"major\",\"body\":\"The badge is still wrong.\"}]}\n```");
        await settled.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        var approved = await host.ApproveStepReviewAsync(Session, "wd", step.Id, ct);
        Assert.True(approved.Ok, approved.Reason);
    }

    // forge-core-sessions/R6 — a review that never started still ends with a notice, and the notice says how it ended rather
    // than looking like a verdict nobody reached.
    [Fact]
    public async Task A_review_with_nothing_to_read_reports_that_as_its_status()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        var notices = new List<ReviewCompletion>();
        var runner = new ReviewRunner(
            Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)),
            new EmptyChangeSets(),
            todos,
            changeProbe: new FixedProbe("T1"),
            reviewCompleted: notice =>
            {
                lock (notices)
                {
                    notices.Add(notice);
                }
            });

        var result = await runner.RunAsync(
            new ReviewRunRequest
            {
                Brief = ReviewRunner.StepBrief(step, null),
                ChangeSet = new ReviewChangeSetRequest { WorkingDirectory = "wd" },
                Step = step,
                BindToTree = true,
                Context = new ToolContext(Session, "wd"),
                ParentAgentId = "main",
                Sink = NoOpAgentEventSink.Instance,
            },
            ct);

        Assert.Equal(ReviewRunStatus.NothingToReview, result.Status);
        var notice = Assert.Single(notices);
        Assert.Equal(Session, notice.SessionId);
        Assert.Equal(step.Id, notice.StepId);
        Assert.Equal(ReviewCompletionStatus.NothingToReview, notice.Status);
        Assert.Equal(ReviewVerdict.Unstructured, notice.Verdict);
        Assert.Contains("Nothing to review", notice.Detail, StringComparison.Ordinal);
    }

    // forge-core-sessions/R6 — the same for a change set that cannot be read at all.
    [Fact]
    public async Task A_review_whose_change_set_cannot_be_read_reports_a_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        var notices = new List<ReviewCompletion>();
        var runner = new ReviewRunner(
            Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)),
            new FailingChangeSets(),
            todos,
            changeProbe: new FixedProbe("T1"),
            reviewCompleted: notice =>
            {
                lock (notices)
                {
                    notices.Add(notice);
                }
            });

        var result = await runner.RunAsync(
            new ReviewRunRequest
            {
                Brief = ReviewRunner.StepBrief(step, null),
                ChangeSet = new ReviewChangeSetRequest { WorkingDirectory = "wd" },
                Step = step,
                BindToTree = true,
                Context = new ToolContext(Session, "wd"),
                ParentAgentId = "main",
                Sink = NoOpAgentEventSink.Instance,
            },
            ct);

        Assert.Equal(ReviewRunStatus.Failed, result.Status);
        var notice = Assert.Single(notices);
        Assert.Equal(ReviewCompletionStatus.Failed, notice.Status);
        Assert.Equal(ReviewVerdict.Unstructured, notice.Verdict);
        Assert.Contains("could not be read", notice.Detail, StringComparison.Ordinal);
    }

    // forge-app — the auto-fix loop is off until someone asks for it: repairing another model's findings without being asked
    // changes code nobody agreed to change.
    [Fact]
    public void Auto_fix_is_off_by_default()
    {
        Assert.False(AppPreferences.DefaultReviewAutoFix);
        Assert.False(new AppPreferences().ReviewAutoFix);
    }

    // forge-core-sessions — a fix that is committed is re-reviewed automatically, but only once per verdict and never for a
    // step whose last review approved.
    [Fact]
    public async Task A_committed_fix_is_re_reviewed_once_per_verdict_and_never_after_an_approve()
    {
        var ct = TestContext.Current.CancellationToken;
        var ledger = new StepReviewLedger();

        // No verdict at all: nothing to re-review, and nothing claimed.
        Assert.False(ledger.TryClaimAutoRereview(Session, Step));

        ledger.Record(Session, Step, ReviewVerdict.RequestChanges, "aaaaaaa", "T1");
        Assert.True(ledger.TryClaimAutoRereview(Session, Step));
        // The same verdict is not worth a second review, however many commits it takes.
        Assert.False(ledger.TryClaimAutoRereview(Session, Step));

        // A new verdict is a new fix request, so it earns its own.
        ledger.Record(Session, Step, ReviewVerdict.RequestChanges, "bbbbbbb", "T2");
        Assert.True(ledger.TryClaimAutoRereview(Session, Step));

        ledger.Record(Session, Step, ReviewVerdict.Approve, "ccccccc", "T3");
        Assert.False(ledger.TryClaimAutoRereview(Session, Step));
    }

    private static SubAgentScheduler Scheduler(TaskCompletionSource<string> reply)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ["read"])]),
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

    private sealed class FixedProbe(string tree) : IStepChangeProbe
    {
        public Task<StepChangeProbe> ProbeAsync(string sessionId, string workingDirectory, CancellationToken ct) =>
            Task.FromResult(new StepChangeProbe(StepChangeState.Dirty, "1 change", tree));
    }

    /// <summary>A change set of nothing at all: no files, no commits, no diff.</summary>
    private sealed class EmptyChangeSets : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Branch = "main",
                HeadCommit = "1111111111111111111111111111111111111111",
                Base = "2222222222222222222222222222222222222222",
                Files = [],
                Commits = [],
                DiffText = string.Empty,
            }));
    }

    /// <summary>A change set source that cannot answer, which is what a broken worktree looks like to the runner.</summary>
    private sealed class FailingChangeSets : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Failed("fatal: not a git repository"));
    }

    /// <summary>A verdict store that answers with one already-recorded entry, as a restarted host would read it.</summary>
    private sealed class SeededStepReviews(StepReviewEntry entry) : IStepReviewStore
    {
        public Task<IReadOnlyList<StepReviewEntry>> LoadAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StepReviewEntry>>([entry]);

        public Task SaveAsync(string sessionId, StepReviewEntry saved, CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(string sessionId, string stepId, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>One changed file, for the cases that need a review to actually reach its reviewer.</summary>
    private sealed class OneFileChangeSets : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Branch = "main",
                HeadCommit = "1111111111111111111111111111111111111111",
                Base = "2222222222222222222222222222222222222222",
                Files = [new ReviewChangedFile("src/Badge.cs", "modified", false)],
                Commits = [],
                DiffText = """
                    --- a/src/Badge.cs
                    +++ b/src/Badge.cs
                    @@ -1 +1 @@
                    -var badge = 7;
                    +var badge = "7";
                    """,
            }));
    }
}
