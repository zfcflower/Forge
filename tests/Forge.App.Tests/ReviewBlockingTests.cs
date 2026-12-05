using Forge.Abstractions;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a step completion gate may count as a finding: a comment the agent was actually given, heavy enough to block, filed
/// under that step. A draft is not, and a push back does not close one.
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
            },
            TestContext.Current.CancellationToken);

        return sent ? (await reviews.MarkSentAsync([comment.Id], TestContext.Current.CancellationToken)).Single() : comment;
    }

    // forge-workspace/R11
    [Fact]
    public async Task A_draft_never_blocks_and_its_sent_copy_does()
    {
        var reviews = new ReviewStore(dir);
        var draft = await Add(reviews, sent: false);

        Assert.Empty(await reviews.OpenBlockingAsync("s1", Step, TestContext.Current.CancellationToken));

        var sent = (await reviews.MarkSentAsync([draft.Id], TestContext.Current.CancellationToken)).Single();

        var blocking = Assert.Single(await reviews.OpenBlockingAsync("s1", Step, TestContext.Current.CancellationToken));
        Assert.Equal(sent.Id, blocking.Id);
        Assert.Equal("a.cs", blocking.FilePath);
        Assert.Equal(4, blocking.StartLine);
    }

    // forge-workspace/R11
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
    public async Task A_minor_comment_and_another_sessions_comment_block_nothing()
    {
        var reviews = new ReviewStore(dir);
        await Add(reviews, sent: true, severity: ReviewSeverity.Minor);
        await Add(reviews, sent: true, step: "step-2");

        Assert.Empty(await reviews.OpenBlockingAsync("s1", Step, TestContext.Current.CancellationToken));
    }
}
