using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The panel's multi-select sends what was ticked. A message built from a file's whole draft set would deliver drafts nobody
/// chose - either marking them sent without a decision or leaving them to be delivered again later.
/// </summary>
public sealed class ReviewDispatchSelectionTests : IDisposable
{
    private const string Workspace = "D:/work/repo";
    private readonly string dir = TempDirectories.Create("forge-dispatch-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private static async Task<ReviewComment> Draft(ReviewStore reviews, string file, int line, string body) =>
        await reviews.AddAsync(
            new NewReviewComment { WorkspacePath = Workspace, SessionId = "s1", FilePath = file, NewLineStart = line, Body = body },
            TestContext.Current.CancellationToken);

    [Fact]
    public async Task Only_the_selected_drafts_are_quoted_and_marked()
    {
        var reviews = new ReviewStore(dir);
        var alpha = await Draft(reviews, "a.cs", 1, "alpha finding");
        var beta = await Draft(reviews, "a.cs", 9, "beta finding");
        var gamma = await Draft(reviews, "b.cs", 2, "gamma finding");

        var dispatch = await new ReviewDispatcher(reviews).BuildSelectedAsync([gamma.Id, alpha.Id], ct: TestContext.Current.CancellationToken);

        Assert.NotNull(dispatch);
        Assert.Equal([alpha.Id, gamma.Id], dispatch!.CommentIds);
        Assert.Contains("alpha finding", dispatch.Text);
        Assert.Contains("gamma finding", dispatch.Text);
        Assert.DoesNotContain("beta finding", dispatch.Text);
        Assert.Contains("resolve each one with `review_comment_resolve`", dispatch.Text, StringComparison.Ordinal);

        await reviews.MarkSentAsync(dispatch.CommentIds, TestContext.Current.CancellationToken);
        var untouched = (await reviews.GetAsync(beta.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal(ReviewCommentStatus.Draft, untouched.Status);
    }
}
