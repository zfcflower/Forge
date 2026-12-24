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

    //  — severity is the reviewer's own verdict and is kept as written even without a step: a step gate reads only
    // step-bound findings, so a branch-level blocking comment holds no step back while the panel still shows its severity.
    [Fact]
    public async Task A_comment_that_names_no_step_keeps_its_severity_and_never_gates_a_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);

        var added = await reviews.AddAsync(Branch(ReviewSeverity.Blocking), ct);

        Assert.Null(added.StepId);
        Assert.Equal(ReviewSeverity.Blocking, added.Severity);
        Assert.True(added.IsBlocking);
        Assert.Empty(await reviews.GetOpenReviewerFindingsAsync(Session, Step, ct));
        // The file-level "done" guard still counts every open reviewer finding, whatever its step.
        var blockingFile = Assert.Single(await reviews.OpenBlockingByFileAsync(Workspace, Session, ct));
        Assert.Equal("a.cs", blockingFile.FilePath);
    }

    // forge-workspace — the guide (summary and reading order) is a per-review record, keyed by the target it belongs to: a
    // step's or the branch's, whichever the review covered; an accepted empty guide clears the target's earlier guide.
    [Fact]
    public async Task A_guide_is_stored_per_review_target_and_an_empty_one_clears_it()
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

        // An accepted review with no summary or reading order replaces the guide with an empty one.
        await reviews.SaveGuideAsync(Workspace, Session, Step, ReviewGuideContent.Empty, null, ct);
        var cleared = await reviews.GetGuideAsync(Workspace, Session, Step, ct);
        Assert.NotNull(cleared);
        Assert.Equal(string.Empty, cleared!.Guide.Summary ?? string.Empty);
        Assert.Empty(cleared.Guide.ReadingOrder);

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

    //  — reassigning comments to the active fallback session moves their ownership and notifies each affected scope once.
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

    //  — saving a guide raises Changed once, GetLatestGuideAsync returns the latest of step/branch guides,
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

        // An accepted empty guide replaces the earlier one and announces the change.
        notified.Clear();
        await reviews.SaveGuideAsync(Workspace, Session, "step-1", ReviewGuideContent.Empty, "abc1234", ct);
        Assert.Equal([(Workspace, Session)], notified);
        Assert.Equal(string.Empty, (await reviews.GetLatestGuideAsync(Workspace, Session, ct))!.Guide.Summary ?? string.Empty);
        Assert.Empty((await reviews.GetGuideAsync(Workspace, Session, "step-1", ct))!.Guide.ReadingOrder);

        // A later branch guide supersedes the earlier step guide in GetLatestGuideAsync while step-1 remains addressable.
        notified.Clear();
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
        Assert.Equal(string.Empty, (await reviews.GetGuideAsync(Workspace, Session, "step-1", ct))!.Guide.Summary ?? string.Empty);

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

    // forge-core-sessions — the auto re-review stands down while a review of the same step is already reading it: two pending
    // marks over one content would give the step two verdicts, and the later would silently replace the earlier.
    [Fact]
    public async Task A_fix_is_not_re_reviewed_while_a_review_of_that_step_is_already_running()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.InProgress, null, ct);
        await todos.SetCommitResultAsync(step.Id, "aaaaaaa", null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reviews = new Forge.Workspace.ReviewStore(Path.Combine(dir, "reviews-running"));
        var seam = new Forge.App.Git.ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());
        using var host = new AgentHost(
            new AgentHostOptions
            {
                Providers = static _ => throw new InvalidOperationException("no model is asked here"),
                Todos = todos,
                Tools = [],
                Agents = [new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))],
                Layers = new PromptLayers(string.Empty, null, null),
                Composer = new PromptComposer(),
                Reviews = new OneFileChangeSets(),
                ReviewFindingWriter = seam,
                ReviewFindings = seam,
                // The verdict a fix answers is what the store holds from an earlier run: the host loads it, the same path a
                // restarted app takes.
                StepReviewStore = new SeededStepReviews(new StepReviewEntry(
                    step.Id, new StepReviewRecord(ReviewVerdict.RequestChanges, "aaaaaaa", DateTimeOffset.UtcNow), 1)),
                ReviewFix = () => new ReviewFixPolicy(AutoFix: true, MaxRounds: 3),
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

    //  — a review that never started still ends with a notice, and the notice says how it ended rather
    // than looking like a verdict nobody reached.
    [Fact]
    public async Task A_review_with_nothing_to_read_reports_that_as_its_status()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        step = (await todos.SetCommitResultAsync(step.Id, "1111111111111111111111111111111111111111", null, ct))!;
        var notices = new List<ReviewCompletion>();
        var ledger = new StepReviewLedger();
        var runner = new ReviewRunner(
            Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)),
            new EmptyChangeSets(),
            todos,
            ledger: ledger,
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
        Assert.Contains("has no change set to review", notice.Detail, StringComparison.Ordinal);
        Assert.Null(ledger.Find(Session, step.Id));
    }

    //  — the same for a change set that cannot be read at all.
    [Fact]
    public async Task A_review_whose_change_set_cannot_be_read_reports_a_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        step = (await todos.SetCommitResultAsync(step.Id, "1111111111111111111111111111111111111111", null, ct))!;
        var notices = new List<ReviewCompletion>();
        var runner = new ReviewRunner(
            Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)),
            new FailingChangeSets(),
            todos,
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

    [Fact]
    public void Auto_fix_allows_three_fix_rounds_and_stops_on_the_fourth()
    {
        var policy = new ReviewFixPolicy(AutoFix: true, MaxRounds: 3);

        var first = ReviewReportText.NextStep(ReviewVerdict.RequestChanges, policy, round: 1, blockedByOpenFindings: 0, openFindingsError: null, stepReview: true, adoptedCommit: false);
        Assert.Contains("Fix all reviewer findings", first, StringComparison.Ordinal);
        Assert.DoesNotContain("beyond the limit", first, StringComparison.Ordinal);

        // The third non-approving review still delivers the third fix round; the fourth stops.
        var third = ReviewReportText.NextStep(ReviewVerdict.RequestChanges, policy, round: 3, blockedByOpenFindings: 0, openFindingsError: null, stepReview: true, adoptedCommit: false);
        Assert.Contains("Fix all reviewer findings", third, StringComparison.Ordinal);
        var fourth = ReviewReportText.NextStep(ReviewVerdict.RequestChanges, policy, round: 4, blockedByOpenFindings: 0, openFindingsError: null, stepReview: true, adoptedCommit: false);
        Assert.Contains("beyond the limit", fourth, StringComparison.Ordinal);
        Assert.Contains("Do not report the step as done", fourth, StringComparison.Ordinal);

        var terminal = ReviewReportText.NextStep(ReviewVerdict.RequestChanges, policy, round: StepReviewLedger.TerminalRounds, blockedByOpenFindings: 0, openFindingsError: null, stepReview: true, adoptedCommit: false);
        Assert.Contains("terminal", terminal, StringComparison.Ordinal);

        // Branch review respects the auto-fix setting the same way, and adopted commits never tell the worker to reopen a step.
        var off = new ReviewFixPolicy(AutoFix: false, MaxRounds: 3);
        var branchOff = ReviewReportText.NextStep(ReviewVerdict.RequestChanges, off, round: 0, blockedByOpenFindings: 0, openFindingsError: null, stepReview: false, adoptedCommit: false);
        Assert.Contains("Do not fix these findings on your own", branchOff, StringComparison.Ordinal);
        var branchOn = ReviewReportText.NextStep(ReviewVerdict.RequestChanges, policy, round: 0, blockedByOpenFindings: 0, openFindingsError: null, stepReview: false, adoptedCommit: false);
        Assert.Contains("Scope-review findings do not gate a step; they are the reviewer's findings the user sees in the review panel.", branchOn, StringComparison.Ordinal);
        var adopted = ReviewReportText.NextStep(ReviewVerdict.RequestChanges, policy, round: 1, blockedByOpenFindings: 0, openFindingsError: null, stepReview: true, adoptedCommit: true);
        Assert.Contains("belongs to no plan step", adopted, StringComparison.Ordinal);
        Assert.DoesNotContain("Do not report the step as done", adopted, StringComparison.Ordinal);
    }

    [Fact]
    public void Auto_rereview_accepts_every_delivered_fix_round_and_stops_once_terminal()
    {
        var ledger = new StepReviewLedger();
        ledger.Record(Session, Step, ReviewVerdict.RequestChanges, "aaaaaaa");

        Assert.True(ledger.TryClaimAutoRereview(Session, Step));
        Assert.False(ledger.TryClaimAutoRereview(Session, Step));

        ledger.Record(Session, Step, ReviewVerdict.RequestChanges, "bbbbbbb");
        ledger.Record(Session, Step, ReviewVerdict.RequestChanges, "ccccccc");
        Assert.True(ledger.TryClaimAutoRereview(Session, Step));

        ledger.MarkTerminal(Session, Step);
        Assert.False(ledger.TryClaimAutoRereview(Session, Step));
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

        ledger.Record(Session, Step, ReviewVerdict.RequestChanges, "aaaaaaa");
        Assert.True(ledger.TryClaimAutoRereview(Session, Step));
        // The same verdict is not worth a second review, however many commits it takes.
        Assert.False(ledger.TryClaimAutoRereview(Session, Step));

        // A new verdict is a new fix request, so it earns its own.
        ledger.Record(Session, Step, ReviewVerdict.RequestChanges, "bbbbbbb");
        Assert.True(ledger.TryClaimAutoRereview(Session, Step));

        ledger.Record(Session, Step, ReviewVerdict.Approve, "ccccccc");
        Assert.False(ledger.TryClaimAutoRereview(Session, Step));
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
