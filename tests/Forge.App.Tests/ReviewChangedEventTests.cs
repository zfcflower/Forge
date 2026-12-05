using Forge.Abstractions;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The one signal the review panel, the plan panel and the two overlays refresh from. A write transaction announces itself
/// once, with the scope it wrote, so a batch of comments is one refresh and not one per row.
/// </summary>
public sealed class ReviewChangedEventTests : IDisposable
{
    private const string Workspace = "D:/work/repo";
    private readonly string dir = TempDirectories.Create("forge-changed-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    // forge-workspace/R14
    [Fact]
    public async Task One_write_transaction_raises_one_event_carrying_its_scope()
    {
        var reviews = new ReviewStore(dir);
        var events = new List<ReviewChangedEventArgs>();
        reviews.Changed += (_, e) => events.Add(e);

        var draft = await reviews.AddAsync(new NewReviewComment
        {
            WorkspacePath = Workspace,
            SessionId = "s1",
            FilePath = "a.cs",
            NewLineStart = 1,
            Body = "first",
        }, TestContext.Current.CancellationToken);

        var added = Assert.Single(events);
        Assert.Equal(Workspace, added.WorkspacePath);
        Assert.Equal("s1", added.SessionId);

        events.Clear();
        await reviews.MarkSentAsync([draft.Id], TestContext.Current.CancellationToken);

        var sent = Assert.Single(events);
        Assert.Equal("s1", sent.SessionId);

        events.Clear();
        await reviews.AddFindingsAsync(
            Workspace,
            "s1",
            "step-1",
            [
                new NewReviewFinding { FilePath = "a.cs", NewLineStart = 2, Body = "second", Severity = ReviewSeverity.Blocking },
                new NewReviewFinding { FilePath = "b.cs", NewLineStart = 3, Body = "third", Severity = ReviewSeverity.Major },
            ],
            TestContext.Current.CancellationToken);

        Assert.Single(events);
    }

    // forge-workspace/R14
    [Fact]
    public async Task A_subscriber_that_throws_does_not_break_the_write()
    {
        var reviews = new ReviewStore(dir);
        reviews.Changed += (_, _) => throw new InvalidOperationException("a bad subscriber must not break the write");

        var draft = await reviews.AddAsync(new NewReviewComment
        {
            WorkspacePath = Workspace,
            SessionId = "s1",
            FilePath = "a.cs",
            NewLineStart = 1,
            Body = "first",
        }, TestContext.Current.CancellationToken);

        Assert.True((await reviews.GetAsync(draft.Id, TestContext.Current.CancellationToken)) is not null);
    }
}
