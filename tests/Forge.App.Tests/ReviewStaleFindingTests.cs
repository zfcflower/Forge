using Forge.Abstractions;
using Forge.App.Git;
using Forge.App.Review;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreFinding = Forge.Core.Tools.NewReviewFinding;
using CoreSeverity = Forge.Core.Tools.ReviewFindingSeverity;

namespace Forge.App.Tests;

public sealed class ReviewStaleFindingTests : IDisposable
{
    private const string Session = "s1";
    private readonly string root = TempDirectories.Create("forge-review-stale-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(root);
    }

    [Fact]
    public async Task An_existing_review_database_without_origin_metadata_gains_the_column_and_keeps_writing()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = Path.Combine(root, "old-db");
        Directory.CreateDirectory(data);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(data, ReviewStore.DatabaseFileName)}"))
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
                    step_id TEXT NULL,
                    state INTEGER NOT NULL DEFAULT 0,
                    resolved_by TEXT NULL,
                    kind INTEGER NOT NULL DEFAULT 0,
                    side INTEGER NOT NULL DEFAULT 0,
                    archived_at TEXT NULL,
                    region_json TEXT NULL
                );
                INSERT INTO review_comments (
                    workspace_path, session_id, file_path, new_line_start, new_line_end, body, status,
                    is_resolved, created_at, updated_at, author, severity, step_id, kind, side)
                VALUES ('ws', 's1', 'old.cs', 1, 1, 'legacy row', 'draft', 0,
                    '2026-01-01T00:00:00.0000000+00:00', '2026-01-01T00:00:00.0000000+00:00',
                    'reviewer', 2, 'step-old', 0, 0);
                """;
            await command.ExecuteNonQueryAsync(ct);
        }

        using var reviews = new ReviewStore(data);
        var legacy = Assert.Single(await reviews.QueryAsync(new ReviewQuery { WorkspacePath = "ws", SessionId = Session }, ct));
        Assert.Equal("legacy row", legacy.Body);
        Assert.Null(legacy.Origin);
        Assert.False(legacy.Stale);
        var origin = new ReviewFindingOrigin("step-1", "1111111111111111111111111111111111111111", Session);
        var added = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = root,
                SessionId = Session,
                FilePath = "a.cs",
                NewLineStart = 1,
                Body = "finding",
                Severity = ReviewSeverity.Major,
                StepId = "step-1",
                Author = ReviewAuthor.Reviewer,
                Origin = origin,
            },
            ct);
        Assert.Equal(origin, added.Origin);
        Assert.Equal(origin, (await reviews.GetAsync(added.Id, ct))!.Origin);

        await reviews.CopySessionAsync(root, Session, "s2", ct);
        var copied = Assert.Single(await reviews.QueryAsync(new ReviewQuery { WorkspacePath = root, SessionId = "s2" }, ct));
        Assert.Equal(origin, copied.Origin);
    }

    [Fact]
    public async Task Moved_anchors_regions_other_sessions_and_user_comments_keep_their_stale_ruling()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(root, "ws-cases");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        var textFile = Path.Combine(workspace, "src", "Moved.cs");
        var imageFile = Path.Combine(workspace, "src", "Image.bin");
        await File.WriteAllTextAsync(textFile, "one\ntwo\nthree", ct);
        await File.WriteAllBytesAsync(imageFile, [1, 2, 3, 4], ct);
        var imageHash = ReviewStaleness.HashFile(imageFile)!;

        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-cases"));
        var step = await todos.AddAsync(Session, "Step", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        const string Sha1 = "1111111111111111111111111111111111111111";
        const string Sha2 = "2222222222222222222222222222222222222222";
        await todos.SetCommitResultAsync(step.Id, Sha1, null, ct);
        await todos.SetCommitResultAsync(step.Id, Sha2, null, ct);
        step = Assert.Single(await todos.ListAsync(Session, ct));

        var moved = new ReviewComment(
            1, workspace, Session, "src/Moved.cs", 1, 1, "moved", ReviewCommentStatus.Sent, false,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null,
            ReviewTextAnchors.Create("src/Moved.cs", ["one"], 1), Author: ReviewAuthor.Reviewer, StepId: step.Id)
        {
            Origin = new ReviewFindingOrigin(step.Id, Sha1, Session),
        };
        var region = new ReviewComment(
            2, workspace, Session, "src/Image.bin", 0, 0, "region", ReviewCommentStatus.Sent, false,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null,
            Author: ReviewAuthor.Reviewer, StepId: step.Id, Kind: ReviewCommentKind.Line, Region: ReviewRegionAnchor.Image(0, 0, 1, 1, imageHash))
        {
            Origin = new ReviewFindingOrigin(step.Id, Sha1, Session),
        };
        var otherSession = moved with { Origin = new ReviewFindingOrigin(step.Id, Sha1, "other-session") };
        var userComment = moved with { Author = ReviewAuthor.User, Origin = null };
        var noOrigin = moved with { Origin = null };

        // Only a newline before line 1: the anchor moved but still resolves, so it is not stale.
        await File.WriteAllTextAsync(textFile, "\nhead\none\ntwo\nthree", ct);
        Assert.False(await ReviewStaleness.IsStaleAsync(moved, step, ct));

        // The image bytes changed, and the reviewed sha is superseded: the region is stale.
        await File.WriteAllBytesAsync(imageFile, [4, 3, 2, 1], ct);
        Assert.True(await ReviewStaleness.IsStaleAsync(region, step, ct));

        // The anchor is now gone too; scope/provenance rules still keep these non-stale.
        await File.WriteAllTextAsync(textFile, "ONE\nTWO\nTHREE", ct);
        Assert.True(await ReviewStaleness.IsStaleAsync(moved, step, ct));
        Assert.False(await ReviewStaleness.IsStaleAsync(otherSession, step, ct));
        Assert.False(await ReviewStaleness.IsStaleAsync(userComment, step, ct));
        Assert.False(await ReviewStaleness.IsStaleAsync(noOrigin, step, ct));

        // A deleted file is outdated, while a file too large to inspect cannot prove the anchor outdated.
        File.Delete(textFile);
        Assert.True(await ReviewStaleness.IsStaleAsync(moved, step, ct));
        var largeText = new string('x', (2 * 1024 * 1024) + 1);
        var largeFile = Path.Combine(workspace, "src", "Large.cs");
        await File.WriteAllTextAsync(largeFile, largeText, ct);
        var unreadable = moved with
        {
            Id = 3,
            FilePath = "src/Large.cs",
            Anchor = ReviewTextAnchors.Create("src/Large.cs", [largeText], 1),
        };
        Assert.False(await ReviewStaleness.IsStaleAsync(unreadable, step, ct));
    }

    [Fact]
    public async Task Superseded_findings_with_lost_anchors_stop_gating_while_anchored_and_current_ones_remain()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(root, "ws");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        var file = Path.Combine(workspace, "src", "A.cs");
        await File.WriteAllTextAsync(file, "one\ntwo\nthree", ct);

        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos"));
        var step = await todos.AddAsync(Session, "Step", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        const string Sha1 = "1111111111111111111111111111111111111111";
        const string Sha2 = "2222222222222222222222222222222222222222";
        await todos.SetCommitResultAsync(step.Id, Sha1, null, ct);
        await todos.SetCommitResultAsync(step.Id, Sha2, null, ct);

        using var reviews = new ReviewStore(Path.Combine(root, "reviews"));
        var seam = new ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());
        await seam.RecordAsync(
            Session,
            step.Id,
            workspace,
            [
                new CoreFinding("src/A.cs", 1, null, CoreSeverity.Major, "stays anchored"),
                new CoreFinding("src/A.cs", 2, null, CoreSeverity.Major, "lost anchor"),
                new CoreFinding(null, null, null, CoreSeverity.Major, "review level"),
            ],
            reviewedSha: Sha1,
            sent: true,
            ct);
        await seam.RecordAsync(
            Session,
            step.Id,
            workspace,
            [new CoreFinding("src/A.cs", 3, null, CoreSeverity.Major, "current sha lost anchor")],
            reviewedSha: Sha2,
            sent: true,
            ct);

        // Lines 2 and 3 changed, so their anchors are lost; line 1 still matches.
        await File.WriteAllTextAsync(file, "one\nTWO changed\nTHREE changed", ct);

        var comments = await reviews.GetOpenReviewerFindingsAsync(Session, step.Id, ct);
        var byBody = comments.ToDictionary(static comment => comment.Body, StringComparer.Ordinal);
        Assert.Equal(new ReviewFindingOrigin(step.Id, Sha1, Session), byBody["lost anchor"].Origin);
        Assert.Equal(new ReviewFindingOrigin(step.Id, Sha2, Session), byBody["current sha lost anchor"].Origin);

        var open = await seam.OpenBlockingAsync(Session, step.Id, ct);
        var openIds = open.Select(static finding => finding.Id).ToHashSet();
        Assert.Equal(3, openIds.Count);
        Assert.Contains(byBody["stays anchored"].Id, openIds);
        Assert.Contains(byBody["review level"].Id, openIds);
        Assert.Contains(byBody["current sha lost anchor"].Id, openIds);
        Assert.DoesNotContain(byBody["lost anchor"].Id, openIds);

        var byFile = await ReviewStaleness.OpenBlockingByFileAsync(reviews, todos, workspace, Session, ct);
        Assert.Equal(["", "src/A.cs"], byFile.Select(static item => item.FilePath));
        Assert.Equal([1, 2], byFile.Select(static item => item.Count));

        var tools = ReviewCommentTools.Create(
            new GitCli(),
            reviews,
            (sessionId, comments, token) => ReviewStaleness.MarkStaleAsync(comments, todos, sessionId, token));
        var tool = Assert.Single(tools, static candidate => candidate.Definition.Name == "review_comments");
        var listed = await tool.InvokeAsync(new ToolCall("c1", "review_comments", "{}"), new ToolContext(Session, workspace), ct);
        Assert.False(listed.IsError, listed.Content);
        Assert.Contains("4 open (4 blocking, 1 stale)", listed.Content, StringComparison.Ordinal);
        Assert.Contains(", stale]", listed.Content, StringComparison.Ordinal);
        Assert.Contains("stale findings do not gate", listed.Content, StringComparison.Ordinal);
    }
}
