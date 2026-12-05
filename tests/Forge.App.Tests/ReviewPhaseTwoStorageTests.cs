using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The second wave of the review storage: a comment may be about the review instead of a line, may sit on the old side of
/// the diff, and may be archived (hidden, not deleted) once it is done with. Plus the two batch actions the panel needs —
/// archive what is resolved or dismissed, delete what never left the draft section — and a database written by an earlier
/// build, which has none of these columns and must still open and read back the defaults they declare.
/// </summary>
public sealed class ReviewPhaseTwoStorageTests : IDisposable
{
    private const string Workspace = "D:/work/repo";
    private const string Session = "s1";
    private const string Step = "step-1";
    private readonly string dir = TempDirectories.Create("forge-review-phase-two-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private static NewReviewComment Line(string body, string file = "a.cs", int start = 4) => new()
    {
        WorkspacePath = Workspace,
        SessionId = Session,
        FilePath = file,
        NewLineStart = start,
        Body = body,
        Severity = ReviewSeverity.Blocking,
        StepId = Step,
    };

    /// <summary>A sent comment, which is the only kind that can block anything.</summary>
    private static async Task<ReviewComment> Sent(ReviewStore reviews, NewReviewComment comment)
    {
        var added = await reviews.AddAsync(comment, TestContext.Current.CancellationToken);
        return (await reviews.MarkSentAsync([added.Id], TestContext.Current.CancellationToken)).Single();
    }

    /// <summary>
    /// forge-workspace R15 「评审级意见与行意见同权参与阻塞」: a comment with no file and no lines is a review-level remark —
    /// stored as such, still tied to its step — and the gate counts it exactly like a line comment. It carries no anchor,
    /// because it names no position; asking for one is an error, not a silently dropped write.
    /// </summary>
    // forge-workspace/R15
    [Fact]
    public async Task A_review_level_comment_stores_reads_and_blocks_like_a_line_comment()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);

        var review = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = Session,
                FilePath = "",
                NewLineStart = 0,
                Body = "the step changes more than its description says",
                Severity = ReviewSeverity.Blocking,
                StepId = Step,
                Kind = ReviewCommentKind.Review,
            },
            ct);

        Assert.Equal(ReviewCommentKind.Review, review.Kind);
        Assert.Equal(ReviewCommentSide.Worktree, review.Side);
        Assert.True(review.IsReviewLevel);
        Assert.Equal("", review.FilePath);
        Assert.Equal(0, review.NewLineStart);
        Assert.Equal(0, review.NewLineEnd);
        Assert.Null(review.ArchivedAt);

        await Assert.ThrowsAsync<ArgumentException>(() => reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = Session,
                FilePath = "",
                NewLineStart = 0,
                Body = "about the review, but pinned to a line",
                StepId = Step,
                Kind = ReviewCommentKind.Review,
                Anchor = new DiffAnchor("a.cs", "@@ -1,2 +1,2 @@", 0, 1, 1, 2, "0123456789abcdef"),
            },
            ct));

        // A review-level comment has no position, so a file and lines a caller hands it anyway are not stored: it would
        // otherwise turn up in that file's group of the panel as if it were about a line.
        var stray = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = Session,
                FilePath = "b.cs",
                NewLineStart = 3,
                Body = "also about the review",
                StepId = Step,
                Kind = ReviewCommentKind.Review,
            },
            ct);
        Assert.Equal("", stray.FilePath);
        Assert.Equal(0, stray.NewLineStart);

        await reviews.MarkSentAsync([review.Id], ct);
        var line = await Sent(reviews, Line("the guard is gone"));
        Assert.Equal(ReviewCommentKind.Line, line.Kind);

        var blocking = await reviews.OpenBlockingAsync(Session, Step, ct);
        Assert.Equal([review.Id, line.Id], blocking.Select(static finding => finding.Id));
        var reviewLevel = Assert.Single(blocking, static finding => finding.FilePath.Length == 0);
        Assert.Equal(review.Id, reviewLevel.Id);
        Assert.Equal(0, reviewLevel.StartLine);

        var byFile = await reviews.OpenBlockingByFileAsync(Workspace, Session, ct);
        Assert.Equal(["", "a.cs"], byFile.Select(static file => file.FilePath));
        Assert.Equal([1, 1], byFile.Select(static file => file.Count));
    }

    /// <summary>
    /// forge-workspace R15: a comment on the old side is about code that only exists relative to the commit that was
    /// reviewed, so it is refused without one and stored with it.
    /// </summary>
    // forge-workspace/R15
    [Fact]
    public async Task A_base_side_comment_needs_the_base_commit_it_was_written_against()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = Session,
                FilePath = "a.cs",
                NewLineStart = 3,
                Body = "this line used to check it",
                Side = ReviewCommentSide.Base,
            },
            ct));
        Assert.Contains("base commit", refused.Message, StringComparison.OrdinalIgnoreCase);

        var added = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = Session,
                FilePath = "a.cs",
                NewLineStart = 3,
                NewLineEnd = 9,
                Body = "this line used to check it",
                Side = ReviewCommentSide.Base,
                BaseCommit = "0123456789abcdef0123456789abcdef01234567",
            },
            ct);

        var stored = (await reviews.GetAsync(added.Id, ct))!;
        Assert.Equal(ReviewCommentSide.Base, stored.Side);
        Assert.Equal(ReviewCommentKind.Line, stored.Kind);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", stored.BaseCommit);
        Assert.Equal(3, stored.NewLineStart);
        Assert.Equal(9, stored.NewLineEnd);
    }

    /// <summary>
    /// forge-workspace R15: archiving is filing away, not deleting — only a resolved or a dismissed comment is stamped, an
    /// open one is skipped, the row stays in the database, and the default query hides it until a caller asks for the history
    /// of the round. The batch is one write and therefore one <see cref="ReviewStore.Changed"/> (R14); a second archive of
    /// the same rows changes nothing and announces nothing.
    /// </summary>
    // forge-workspace/R15
    [Fact]
    public async Task Archive_hides_resolved_and_dismissed_rows_instead_of_deleting_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        var events = new List<ReviewChangedEventArgs>();
        reviews.Changed += (_, e) => events.Add(e);

        var open = await Sent(reviews, Line("still to do"));
        var resolved = await Sent(reviews, Line("fixed"));
        var dismissed = await Sent(reviews, Line("not wanted"));
        await reviews.ResolveAsync(resolved.Id, "user", ct);
        await reviews.DismissAsync(dismissed.Id, ct);
        events.Clear();

        var archived = await reviews.ArchiveAsync([open.Id, resolved.Id, dismissed.Id], ct);

        Assert.Equal(2, archived);
        Assert.Equal(Session, Assert.Single(events).SessionId);
        var hidden = (await reviews.GetAsync(resolved.Id, ct))!;
        Assert.True(hidden.IsArchived);
        Assert.NotNull(hidden.ArchivedAt);
        Assert.Null((await reviews.GetAsync(open.Id, ct))!.ArchivedAt);

        var visible = await reviews.QueryAsync(new ReviewQuery { WorkspacePath = Workspace, SessionId = Session }, ct);
        Assert.Equal([open.Id], visible.Select(static comment => comment.Id));

        var withHistory = await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = Workspace, SessionId = Session, IncludeArchived = true },
            ct);
        Assert.Equal(
            [dismissed.Id, resolved.Id, open.Id],
            withHistory.Select(static comment => comment.Id).OrderDescending());

        events.Clear();
        Assert.Equal(0, await reviews.ArchiveAsync([resolved.Id], ct));
        Assert.Empty(events);
        Assert.Single(await reviews.QueryAsync(
            new ReviewQuery { WorkspacePath = Workspace, SessionId = Session, IncludeArchived = true },
            ct),
            comment => comment.Id == resolved.Id);
    }

    /// <summary>
    /// forge-workspace R15: a comment the agent was given is a record of what was asked and answered, so a batch delete
    /// removes the drafts of the batch and leaves every sent one behind.
    /// </summary>
    // forge-workspace/R15
    [Fact]
    public async Task Delete_drafts_takes_the_drafts_and_leaves_the_sent_ones()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        var events = new List<ReviewChangedEventArgs>();
        reviews.Changed += (_, e) => events.Add(e);

        var draft = await reviews.AddAsync(Line("still mine to edit"), ct);
        var sent = await Sent(reviews, Line("handed over"));
        var bothDrafts = await reviews.AddAsync(Line("also a draft", file: "b.cs"), ct);
        events.Clear();

        Assert.Equal(2, await reviews.DeleteDraftsAsync([draft.Id, sent.Id, bothDrafts.Id], ct));

        Assert.Null(await reviews.GetAsync(draft.Id, ct));
        Assert.Null(await reviews.GetAsync(bothDrafts.Id, ct));
        var kept = (await reviews.GetAsync(sent.Id, ct))!;
        Assert.Equal(ReviewCommentStatus.Sent, kept.Status);
        Assert.Equal(Session, Assert.Single(events).SessionId);
        Assert.Empty(await reviews.GetDraftsAsync(Workspace, Session, ct));
    }

    /// <summary>
    /// A database written before these three columns existed still opens: the schema script creates only what is missing and
    /// the columns are appended with the defaults their old rows read back as — a line comment on the worktree side that is
    /// nothing special and is not archived. Opening twice changes nothing.
    /// </summary>
    [Fact]
    public async Task A_database_written_before_the_new_columns_reads_back_their_defaults()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(dir, ReviewStore.DatabaseFileName);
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
                    step_id TEXT NULL,
                    state INTEGER NOT NULL DEFAULT 0,
                    resolved_by TEXT NULL
                );
                INSERT INTO review_comments
                    (workspace_path, session_id, file_path, new_line_start, new_line_end, body, status, is_resolved,
                     created_at, updated_at, sent_at, base_commit, anchor_json, reply_verdict, reply_text,
                     author, severity, step_id, state, resolved_by)
                VALUES ('D:/work/repo', 's1', 'a.cs', 4, 6, 'written by an older build', 'sent', 0,
                        '2026-01-02T03:04:05.0000000+00:00', '2026-01-02T03:04:05.0000000+00:00',
                        '2026-01-02T03:04:05.0000000+00:00', NULL, NULL, NULL, NULL,
                        'user', 2, 'step-1', 0, NULL);
                """;
            await command.ExecuteNonQueryAsync(ct);
        }

        SqliteConnection.ClearAllPools();

        var reviews = new ReviewStore(dir);
        var old = (await reviews.GetAsync(1, ct))!;

        Assert.Equal(ReviewCommentKind.Line, old.Kind);
        Assert.Equal(ReviewCommentSide.Worktree, old.Side);
        Assert.Null(old.ArchivedAt);
        Assert.False(old.IsArchived);
        Assert.Equal("written by an older build", old.Body);
        Assert.Equal(4, old.NewLineStart);
        Assert.Equal(6, old.NewLineEnd);
        Assert.Equal(ReviewAuthor.User, old.Author);
        Assert.Equal(ReviewSeverity.Major, old.Severity);
        Assert.Equal(ReviewCommentState.None, old.State);
        Assert.Equal(Step, old.StepId);
        Assert.Single(await reviews.QueryAsync(new ReviewQuery { WorkspacePath = Workspace, SessionId = Session }, ct));

        // A second open runs the same script and the same column probe again: nothing is appended twice.
        var reopened = new ReviewStore(dir);
        Assert.Equal(old.Id, (await reopened.GetAsync(1, ct))!.Id);

        await using var raw = new SqliteConnection($"Data Source={path}");
        await raw.OpenAsync(ct);
        await using var info = raw.CreateCommand();
        info.CommandText = "PRAGMA table_info(review_comments)";
        var names = new List<string>();
        await using (var reader = await info.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                names.Add(reader.GetString(1));
            }
        }

        Assert.Equal(1, names.Count(static name => name == "kind"));
        Assert.Equal(1, names.Count(static name => name == "side"));
        Assert.Equal(1, names.Count(static name => name == "archived_at"));
    }

    // forge-workspace/R15
    [Fact]
    public async Task An_archived_comment_is_hidden_and_stops_blocking()
    {
        var reviews = new ReviewStore(dir);
        var sent = await Sent(reviews, Line("the guard is gone"));
        Assert.Single(await reviews.OpenBlockingAsync(Session, Step, TestContext.Current.CancellationToken));

        // Resolve, then archive: the row leaves the default query and the gate's two questions.
        Assert.True(await reviews.ResolveAsync(sent.Id, "user", TestContext.Current.CancellationToken));
        Assert.Equal(1, await reviews.ArchiveAsync([sent.Id], TestContext.Current.CancellationToken));

        var ct = TestContext.Current.CancellationToken;
        Assert.Empty(await reviews.QueryAsync(new ReviewQuery { WorkspacePath = Workspace, SessionId = Session }, ct));
        Assert.Single(await reviews.QueryAsync(new ReviewQuery { WorkspacePath = Workspace, SessionId = Session, IncludeArchived = true }, ct));
        Assert.Empty(await reviews.OpenBlockingAsync(Session, Step, ct));
        Assert.Empty(await reviews.OpenBlockingByFileAsync(Workspace, Session, ct));
    }
}
