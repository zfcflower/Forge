using Forge.Abstractions;
using Forge.App.Git;
using Forge.Core.Storage;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreFinding = Forge.Core.Tools.NewReviewFinding;
using CoreSeverity = Forge.Core.Tools.ReviewFindingSeverity;

namespace Forge.App.Tests;

/// <summary>
/// forge-core-sessions / forge-workspace — a reviewer finding is stored as the review comment it describes: a line comment
/// with a text anchor when its path and line exist in the worktree, and a review-level comment (empty path, lines 0, no
/// anchor) when it names no location or one the worktree cannot confirm. Neither kind is dropped, and both gate the step when
/// their severity blocks.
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
        await using var sessions = new SqliteSessionStore(data);
        var session = await sessions.CreateAsync(new SessionCreate(workspace, "root") { ProjectId = "p1" }, ct);
        using var reviews = new ReviewStore(data);
        var seam = new ReviewFindingSeam(reviews, sessions);

        await seam.RecordAsync(
            session.Id,
            "step-1",
            [
                new CoreFinding("src/A.cs", 2, 2, CoreSeverity.Blocking, "line finding"),
                new CoreFinding("src/A.cs", 99, null, CoreSeverity.Blocking, "past the end"),
                new CoreFinding("src/missing.cs", 1, null, CoreSeverity.Major, "missing file"),
                new CoreFinding(null, null, null, CoreSeverity.Minor, "no location at all"),
                new CoreFinding("src/A.cs", null, null, CoreSeverity.Note, "file only"),
                new CoreFinding("../../outside.txt", 1, null, CoreSeverity.Major, "escapes"),
                new CoreFinding("src/A.cs", 2, 99, CoreSeverity.Minor, "end clamped"),
            ],
            ct);

        var comments = await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = workspace, SessionId = session.Id, Limit = 100 },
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

        // Blocking and major findings gate the step whichever kind they were stored as; review-level ones included.
        var blocking = await reviews.OpenBlockingAsync(session.Id, "step-1", ct);
        var blockingIds = blocking.Select(static comment => comment.Id).ToHashSet();
        Assert.Equal(
            ["escapes", "line finding", "missing file", "past the end"],
            comments.Where(comment => blockingIds.Contains(comment.Id)).Select(static comment => comment.Body).Order(StringComparer.Ordinal));
        Assert.Contains(comments, comment => blockingIds.Contains(comment.Id) && comment.Kind == ReviewCommentKind.Review);
    }
}
