using Forge.Abstractions;
using Forge.App.Git;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreFinding = Forge.Core.Tools.NewReviewFinding;
using CoreSeverity = Forge.Core.Tools.ReviewFindingSeverity;

namespace Forge.App.Tests;

/// <summary>
/// forge-core-sessions / forge-workspace — a reviewer finding is stored as the review comment it describes: a line comment
/// with a text anchor when its path and line exist in the worktree, and a review-level comment (empty path, lines 0, no
/// anchor) when it names no location or one the worktree cannot confirm. Neither kind is dropped, and every open reviewer
/// finding gates the step's approval whether draft or sent.
/// </summary>
public sealed class ReviewFindingRecordingTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-tests-review-findings-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(root);
    }

    [Fact]
    public async Task Findings_are_located_in_the_worktree_or_stored_as_review_level_comments()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(root, "ws");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        await File.WriteAllTextAsync(Path.Combine(workspace, "src", "A.cs"), "one\ntwo\nthree", ct);
        var data = Path.Combine(root, "data");
        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-a"));
        using var reviews = new ReviewStore(data);
        var seam = new ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());

        await seam.RecordAsync(
            "s1",
            "step-1",
            workspace,
            [
                new CoreFinding("src/A.cs", 2, 2, CoreSeverity.Blocking, "line finding"),
                new CoreFinding("src/A.cs", 99, null, CoreSeverity.Blocking, "past the end"),
                new CoreFinding("src/missing.cs", 1, null, CoreSeverity.Major, "missing file"),
                new CoreFinding(null, null, null, CoreSeverity.Minor, "no location at all"),
                new CoreFinding("src/A.cs", null, null, CoreSeverity.Note, "file only"),
                new CoreFinding("../../outside.txt", 1, null, CoreSeverity.Major, "escapes"),
                new CoreFinding("src/A.cs", 2, 99, CoreSeverity.Minor, "end clamped"),
            ],
            reviewedSha: null,
            sent: true,
            ct);

        var comments = await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = workspace, SessionId = "s1", Limit = 100 },
            ct);
        var byBody = comments.ToDictionary(static comment => comment.Body, StringComparer.Ordinal);
        Assert.Equal(7, byBody.Count);
        foreach (var comment in comments)
        {
            Assert.Equal(ReviewAuthor.Reviewer, comment.Author);
            Assert.Equal(ReviewCommentStatus.Sent, comment.Status);
            Assert.Equal("step-1", comment.StepId);
        }

        var line = byBody["line finding"];
        Assert.Equal(ReviewCommentKind.Line, line.Kind);
        Assert.Equal("src/A.cs", line.FilePath);
        Assert.Equal(2, line.NewLineStart);
        Assert.Equal(2, line.NewLineEnd);
        Assert.NotNull(line.Anchor);
        Assert.Equal(ReviewSeverity.Blocking, line.Severity);

        var clamped = byBody["end clamped"];
        Assert.Equal(ReviewCommentKind.Line, clamped.Kind);
        Assert.Equal(2, clamped.NewLineStart);
        Assert.Equal(3, clamped.NewLineEnd);

        foreach (var (body, severity) in new[]
                 {
                     ("past the end", ReviewSeverity.Blocking),
                     ("missing file", ReviewSeverity.Major),
                     ("no location at all", ReviewSeverity.Minor),
                     ("file only", ReviewSeverity.Note),
                     ("escapes", ReviewSeverity.Major),
                 })
        {
            var reviewLevel = byBody[body];
            Assert.Equal(ReviewCommentKind.Review, reviewLevel.Kind);
            Assert.Equal(string.Empty, reviewLevel.FilePath);
            Assert.Equal(0, reviewLevel.NewLineStart);
            Assert.Equal(0, reviewLevel.NewLineEnd);
            Assert.Null(reviewLevel.Anchor);
            Assert.Equal(severity, reviewLevel.Severity);
        }

        // Every open reviewer finding gates the step, whatever its severity or whether it is a line or review-level comment.
        var blocking = await reviews.OpenBlockingAsync("s1", "step-1", ct);
        var blockingIds = blocking.Select(static comment => comment.Id).ToHashSet();
        Assert.Equal(
            ["end clamped", "escapes", "file only", "line finding", "missing file", "no location at all", "past the end"],
            comments.Where(comment => blockingIds.Contains(comment.Id)).Select(static comment => comment.Body).Order(StringComparer.Ordinal));
        Assert.Contains(comments, comment => blockingIds.Contains(comment.Id) && comment.Kind == ReviewCommentKind.Review);
    }

    [Fact]
    public async Task Findings_are_filed_under_the_worked_directory_and_scope_findings_keep_their_severity_without_a_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = Path.Combine(root, "original");
        var worked = Path.Combine(root, "worked");
        Directory.CreateDirectory(Path.Combine(worked, "src"));
        await File.WriteAllTextAsync(Path.Combine(worked, "src", "A.cs"), "one\ntwo\nthree", ct);
        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-b"));
        using var reviews = new ReviewStore(Path.Combine(root, "data"));
        var seam = new ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());

        var recorded = await seam.RecordAsync(
            "s1",
            "step-1",
            worked,
            [new CoreFinding("src/A.cs", 2, null, CoreSeverity.Major, "step finding")],
            reviewedSha: null,
            sent: true,
            ct);
        var stepFinding = Assert.Single(recorded);
        Assert.Equal("src/A.cs", stepFinding.Path);
        Assert.Equal(2, stepFinding.StartLine);
        Assert.Equal(2, stepFinding.EndLine);
        Assert.Equal(CoreSeverity.Major, stepFinding.Severity);

        var workedComments = await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = worked, SessionId = "s1", Limit = 100 },
            ct);
        Assert.Equal("step finding", Assert.Single(workedComments).Body);
        Assert.Empty(await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = original, SessionId = "s1", Limit = 100 },
            ct));

        var branch = await seam.RecordAsync(
            "s1",
            null,
            worked,
            [new CoreFinding("src/A.cs", 2, null, CoreSeverity.Blocking, "branch finding")],
            reviewedSha: null,
            sent: true,
            ct);
        var branchRecorded = Assert.Single(branch);
        Assert.Equal(CoreSeverity.Blocking, branchRecorded.Severity);
        var branchComment = (await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = worked, SessionId = "s1", Limit = 100 },
            ct)).Single(static comment => comment.Body == "branch finding");
        Assert.Null(branchComment.StepId);
        Assert.Equal(ReviewSeverity.Blocking, branchComment.Severity);
        Assert.Equal(ReviewAuthor.Reviewer, branchComment.Author);
        Assert.Equal(stepFinding.Id, Assert.Single(await reviews.OpenBlockingAsync("s1", "step-1", ct)).Id);
    }

    [Fact]
    public async Task A_scope_finding_against_an_older_commit_anchors_on_that_commit_or_says_where_it_was()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(root, "older-commit");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        var git = new Forge.Workspace.GitCli();
        foreach (var command in new[]
                 {
                     new[] { "init", "-q", "-b", "main" },
                     ["config", "user.email", "t@t"],
                     ["config", "user.name", "t"],
                     ["config", "commit.gpgsign", "false"],
                 })
        {
            var init = await git.RunAsync(workspace, command, ct);
            Assert.True(init.Success, init.StandardError);
        }

        await File.WriteAllTextAsync(Path.Combine(workspace, "src", "A.cs"), "one\ntwo\nthree\n", ct);
        await File.WriteAllTextAsync(Path.Combine(workspace, "src", "B.cs"), "alpha\n", ct);
        foreach (var command in new[] { new[] { "add", "-A" }, ["commit", "-q", "-m", "init"] })
        {
            var commit = await git.RunAsync(workspace, command, ct);
            Assert.True(commit.Success, commit.StandardError);
        }

        var reviewed = await git.RevParseAsync(workspace, "HEAD", ct);
        Assert.NotNull(reviewed);
        // The branch moves on: A.cs still holds the reviewed lines 1-3, B.cs no longer holds its reviewed line.
        await File.WriteAllTextAsync(Path.Combine(workspace, "src", "A.cs"), "one\ntwo\nthree\nfour\n", ct);
        await File.WriteAllTextAsync(Path.Combine(workspace, "src", "B.cs"), "beta\n", ct);
        foreach (var command in new[] { new[] { "add", "-A" }, ["commit", "-q", "-m", "move on"] })
        {
            var next = await git.RunAsync(workspace, command, ct);
            Assert.True(next.Success, next.StandardError);
        }

        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-historical"));
        using var reviews = new ReviewStore(Path.Combine(root, "historical-data"));
        var seam = new ReviewFindingSeam(reviews, todos, git);
        var recorded = await seam.RecordAsync(
            "s1",
            null,
            workspace,
            [
                new CoreFinding("src/A.cs", 2, null, CoreSeverity.Major, "still at line two"),
                new CoreFinding("src/B.cs", 1, null, CoreSeverity.Major, "moved in the worktree"),
            ],
            reviewedSha: reviewed,
            sent: false,
            ct);

        Assert.Equal(ReviewCommentStatus.Draft, (await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = workspace, SessionId = "s1", Limit = 100 },
            ct))[0].Status);
        var anchored = Assert.Single(recorded, static finding => finding.Body == "still at line two");
        Assert.Equal("src/A.cs", anchored.Path);
        Assert.Equal(2, anchored.StartLine);
        var degraded = Assert.Single(recorded, finding => finding.Body.StartsWith($"[src/B.cs:1 @ {reviewed![..7]}] ", StringComparison.Ordinal));
        Assert.Null(degraded.Path);
        var comments = await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = workspace, SessionId = "s1", Limit = 100 },
            ct);
        Assert.Equal(2, comments.Count);
        Assert.All(comments, static comment => Assert.Null(comment.StepId));
        Assert.All(comments, static comment => Assert.Equal(ReviewSeverity.Major, comment.Severity));
        var reviewLevel = Assert.Single(comments, static comment => comment.Kind == ReviewCommentKind.Review);
        Assert.Equal($"[src/B.cs:1 @ {reviewed![..7]}] moved in the worktree", reviewLevel.Body);
    }

    [Fact]
    public async Task Findings_sent_false_stay_draft_but_still_gate_the_step()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-c"));
        using var reviews = new ReviewStore(Path.Combine(root, "draft-data"));
        var seam = new ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());
        var recorded = await seam.RecordAsync(
            "s1",
            "step-1",
            Path.Combine(root, "ws"),
            [new CoreFinding(null, null, null, CoreSeverity.Minor, "draft finding")],
            reviewedSha: null,
            sent: false,
            ct);

        var comment = (await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = Path.Combine(root, "ws"), SessionId = "s1", Limit = 100 },
            ct)).Single();
        Assert.Equal(recorded[0].Id, comment.Id);
        Assert.Equal(ReviewCommentStatus.Draft, comment.Status);
        Assert.Null(comment.SentAt);
        Assert.Equal(recorded[0].Id, Assert.Single(await reviews.OpenBlockingAsync("s1", "step-1", ct)).Id);
    }

    [Fact]
    public async Task A_scope_finding_is_not_anchored_when_head_cannot_be_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(root, "not-a-repository");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        await File.WriteAllTextAsync(Path.Combine(workspace, "src", "A.cs"), "one\ntwo\nthree\n", ct);
        var reviewedSha = new string('a', 40);
        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-unknown-head"));
        using var reviews = new ReviewStore(Path.Combine(root, "unknown-head-data"));
        var seam = new ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());

        var recorded = await seam.RecordAsync(
            "s1",
            null,
            workspace,
            [new CoreFinding("src/A.cs", 2, null, CoreSeverity.Major, "unconfirmed head")],
            reviewedSha: reviewedSha,
            sent: false,
            ct);

        // HEAD cannot confirm the worktree still holds the reviewed commit, so the finding is stored review-level with
        // the reviewed position in its body rather than anchored to whatever the worktree shows now.
        var finding = Assert.Single(recorded);
        Assert.Null(finding.Path);
        Assert.Null(finding.StartLine);
        var comment = Assert.Single(await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = workspace, SessionId = "s1", Limit = 100 },
            ct));
        Assert.Equal(ReviewCommentKind.Review, comment.Kind);
        Assert.Equal(string.Empty, comment.FilePath);
        Assert.Equal($"[src/A.cs:2 @ {reviewedSha[..7]}] unconfirmed head", comment.Body);
        Assert.Equal(ReviewSeverity.Major, comment.Severity);
        Assert.Equal(ReviewCommentStatus.Draft, comment.Status);
    }
}
