using Forge.Abstractions;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a step review's approval gate counts as an open finding: a reviewer-authored finding filed under that step, whether
/// draft or sent and whatever its severity. A push back does not close one, user comments never gate, and another step's
/// finding does not leak into it.
/// </summary>
public sealed class ReviewBlockingTests : IDisposable
{
    private const string Workspace = "D:/work/repo";
    private const string Step = "step-1";
    private readonly string dir = TempDirectories.Create("forge-blocking-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private static async Task<ReviewComment> Add(ReviewStore reviews, bool sent, ReviewSeverity severity = ReviewSeverity.Blocking, string step = Step)
    {
        var comment = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = "s1",
                FilePath = "a.cs",
                NewLineStart = 4,
                Body = "the guard is gone",
                Severity = severity,
                StepId = step,
                Author = ReviewAuthor.Reviewer,
            },
            TestContext.Current.CancellationToken);

        return sent ? (await reviews.MarkSentAsync([comment.Id], TestContext.Current.CancellationToken)).Single() : comment;
    }

    [Fact]
    public async Task A_draft_reviewer_finding_blocks_like_a_sent_one()
    {
        var reviews = new ReviewStore(dir);
        var draft = await Add(reviews, sent: false);

        var blocking = Assert.Single(await reviews.OpenBlockingAsync("s1", Step, TestContext.Current.CancellationToken));
        Assert.Equal(draft.Id, blocking.Id);
        Assert.Equal("a.cs", blocking.FilePath);
        Assert.Equal(4, blocking.StartLine);

        var sent = (await reviews.MarkSentAsync([draft.Id], TestContext.Current.CancellationToken)).Single();
        Assert.Equal(sent.Id, Assert.Single(await reviews.OpenBlockingAsync("s1", Step, TestContext.Current.CancellationToken)).Id);
    }

    [Fact]
    public async Task A_user_comment_never_blocks_the_review_gate()
    {
        var reviews = new ReviewStore(dir);
        var comment = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = Workspace,
                SessionId = "s1",
                FilePath = "a.cs",
                NewLineStart = 4,
                Body = "user remark",
                Severity = ReviewSeverity.Blocking,
                StepId = Step,
            },
            TestContext.Current.CancellationToken);
        await reviews.MarkSentAsync([comment.Id], TestContext.Current.CancellationToken);

        Assert.Empty(await reviews.OpenBlockingAsync("s1", Step, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_push_back_stays_open_and_blocking_until_the_user_resolves_it()
    {
        var reviews = new ReviewStore(dir);
        var comment = await Add(reviews, sent: true);

        await reviews.SetReplyAsync(comment.Id, "push_back", "the caller still checks it", resolve: false, TestContext.Current.CancellationToken);

        var stored = (await reviews.GetAsync(comment.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal(ReviewCommentState.Disputed, stored.State);
        Assert.True(stored.IsOpen);
        Assert.Single(await reviews.OpenBlockingAsync("s1", Step, TestContext.Current.CancellationToken));

        Assert.True(await reviews.AdjudicateAsync(comment.Id, accept: true, TestContext.Current.CancellationToken));
        Assert.Empty(await reviews.OpenBlockingAsync("s1", Step, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_minor_reviewer_finding_blocks_and_another_steps_finding_blocks_nothing()
    {
        var reviews = new ReviewStore(dir);
        var minor = await Add(reviews, sent: true, severity: ReviewSeverity.Minor);
        await Add(reviews, sent: true, step: "step-2");

        Assert.Equal(minor.Id, Assert.Single(await reviews.OpenBlockingAsync("s1", Step, TestContext.Current.CancellationToken)).Id);
    }
}
