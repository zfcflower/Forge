using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The two shapes a review message can carry besides a new-side line: a comment about the whole change set (no file, no line)
/// and a base-side one whose numbers belong to the old file. Both must be legible to the agent reading the message.
/// </summary>
public sealed class ReviewDispatcherShapeTests : IDisposable
{
    private const string Workspace = "D:/work/repo";
    private readonly string dir = TempDirectories.Create("forge-dispatch-shape-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private static async Task<ReviewComment> Add(ReviewStore reviews, NewReviewComment comment) =>
        await reviews.AddAsync(comment, TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_review_level_comment_says_whole_change_set_instead_of_a_position()
    {
        var reviews = new ReviewStore(dir);
        var comment = await Add(reviews, new NewReviewComment
        {
            WorkspacePath = Workspace,
            SessionId = "s1",
            FilePath = string.Empty,
            NewLineStart = 0,
            Body = "this batch should be one commit",
            Kind = ReviewCommentKind.Review,
        });

        var dispatch = await new ReviewDispatcher(reviews).BuildSelectedAsync([comment.Id], ct: TestContext.Current.CancellationToken);

        Assert.NotNull(dispatch);
        Assert.Contains("**whole change set**", dispatch!.Text);
        Assert.DoesNotContain(":0", dispatch.Text);
        Assert.Contains("this batch should be one commit", dispatch.Text);
    }

    [Fact]
    public async Task A_base_side_comment_says_so_before_its_line_numbers()
    {
        var reviews = new ReviewStore(dir);
        var comment = await Add(reviews, new NewReviewComment
        {
            WorkspacePath = Workspace,
            SessionId = "s1",
            FilePath = "src/a.cs",
            NewLineStart = 12,
            NewLineEnd = 14,
            Body = "the guard removed here mattered",
            Side = ReviewCommentSide.Base,
            BaseCommit = "a1b2c3d",
        });

        var dispatch = await new ReviewDispatcher(reviews).BuildSelectedAsync([comment.Id], ct: TestContext.Current.CancellationToken);

        Assert.Contains("`src/a.cs:12-14` (old side)", dispatch!.Text);
    }
}
