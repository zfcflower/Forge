using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The review panel groups every comment of one file under that file's heading (drafts, unresolved and closed subsections),
/// remembers which files the reader unfolded, sizes its bottom batch strip from the ticks, and opens the code through an
/// anchor-aware target (forge-app-editor「评审面板」).
/// </summary>
public sealed class ReviewPanelGroupingTests : IDisposable
{
    private const string SessionId = "s1";

    private readonly string root = TempDirectories.Create("forge-tests-review-panel-");
    private readonly string workspace;

    public ReviewPanelGroupingTests()
    {
        workspace = Path.Combine(root, "ws");
        Directory.CreateDirectory(workspace);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(root);
    }

    [Fact]
    public async Task Comments_group_by_file_with_subsections_counts_and_anchor_aware_open_targets()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new ReviewStore(Path.Combine(root, "data"));

        async Task<ReviewComment> Add(string path, int line, string body, ReviewCommentKind kind = ReviewCommentKind.Line)
        {
            var added = await store.AddAsync(
                new NewReviewComment
                {
                    WorkspacePath = workspace,
                    SessionId = SessionId,
                    FilePath = path,
                    NewLineStart = kind == ReviewCommentKind.Review ? 0 : line,
                    NewLineEnd = kind == ReviewCommentKind.Review ? null : line,
                    Body = body,
                    Kind = kind,
                },
                ct);
            return added;
        }

        var draft = await Add("src/A.cs", 2, "a draft");
        var sent = await Add("src/A.cs", 5, "a sent finding");
        await store.MarkSentAsync([sent.Id], ct);
        var resolved = await Add("src/A.cs", 8, "a resolved remark");
        await store.MarkSentAsync([resolved.Id], ct);
        await store.ResolveAsync(resolved.Id, "user", ct);
        var otherDraft = await Add("src/B.cs", 1, "other file draft");
        var overall = await Add(string.Empty, 0, "overall draft", ReviewCommentKind.Review);

        var opened = new List<ReviewOpenTarget>();
        using var panel = new ReviewPanelViewModel(store, opened.Add, static () => null);
        panel.Attach(new PanelContext(SessionId, workspace, null));
        await panel.RefreshAsync(ct);

        Assert.Equal(3, panel.Files.Count);
        var overallGroup = panel.Files[0];
        Assert.Equal(string.Empty, overallGroup.Path);
        Assert.False(overallGroup.CanOpen);
        Assert.Equal("overall draft", Assert.Single(overallGroup.Drafts).Body);

        // Files are ordered by their newest comment, not by path: src/B.cs (#4) sits before src/A.cs (newest #3).
        var groupB = panel.Files[1];
        Assert.Equal("src/B.cs", groupB.Path);
        Assert.Equal(otherDraft.Id, Assert.Single(groupB.Drafts).Id);

        var groupA = panel.Files[2];
        Assert.Equal("src/A.cs", groupA.Path);
        Assert.Equal(1, groupA.DraftCount);
        Assert.Equal(1, groupA.OpenCount);
        Assert.Equal(1, groupA.ResolvedCount);
        Assert.Equal(InspectorStrings.ReviewPanelFileCounts(1, 1, 1), groupA.CountsText);
        Assert.Equal("1.", Assert.Single(groupA.Drafts).OrdinalText);
        Assert.Equal(draft.Id, Assert.Single(groupA.Drafts).Id);
        Assert.Equal(sent.Id, Assert.Single(groupA.Open).Id);
        Assert.Equal(resolved.Id, Assert.Single(groupA.Resolved).Id);
        Assert.True(Assert.Single(groupA.Resolved).IsClosed);

        // Every file group starts collapsed; the reader unfolds the ones to read.
        Assert.False(overallGroup.IsExpanded);
        Assert.False(groupA.IsExpanded);
        Assert.False(groupB.IsExpanded);

        // Clicking a row opens its own anchor, the comment id included so the destination can focus it.
        var openRow = Assert.Single(groupA.Open);
        openRow.OpenCommand.Execute(null);
        var target = Assert.Single(opened);
        Assert.Equal("src/A.cs", target.Path);
        Assert.Equal(5, target.StartLine);
        Assert.Equal(5, target.EndLine);
        Assert.Equal(ReviewCommentSide.Worktree, target.Side);
        Assert.False(target.IsRegion);
        Assert.Equal(sent.Id, target.CommentId);

        // The file head opens its first anchored row (the unresolved one before the draft); the review-level head opens nothing.
        opened.Clear();
        groupA.OpenCommand.Execute(null);
        Assert.Equal(sent.Id, Assert.Single(opened).CommentId);
        opened.Clear();
        overallGroup.OpenCommand.Execute(null);
        Assert.Empty(opened);

        // Ticking moves the bottom strip's labels and visibility.
        Assert.True(panel.ShowActionBar);
        Assert.False(panel.HasSelection);
        Assert.Equal(InspectorStrings.ReviewPanelSelectedCount(0), panel.SelectionLabel);
        Assert.Equal(InspectorStrings.ReviewPanelSendAllCount(3), panel.SendAllLabel);
        Assert.True(panel.HasDrafts);

        var draftRow = Assert.Single(groupA.Drafts);
        draftRow.IsSelected = true;
        Assert.True(panel.HasSelectedDrafts);
        Assert.False(panel.HasSelectedClosed);
        Assert.True(panel.HasSelection);
        Assert.Equal(InspectorStrings.ReviewPanelSelectedCount(1), panel.SelectionLabel);
        Assert.Equal(InspectorStrings.ReviewPanelSendSelected(1), panel.SendSelectedLabel);
        Assert.Equal(InspectorStrings.ReviewPanelDeleteSelected(1), panel.DeleteSelectedLabel);

        Assert.Single(groupA.Resolved).IsSelected = true;
        Assert.True(panel.HasSelectedClosed);
        Assert.Equal(InspectorStrings.ReviewPanelSelectedCount(2), panel.SelectionLabel);
        Assert.Equal(InspectorStrings.ReviewPanelArchiveSelected(1), panel.ArchiveSelectedLabel);

        // An unfolded file stays unfolded when the store changes and the panel re-reads; an untouched file stays collapsed.
        groupA.IsExpanded = true;
        var later = await Add("src/A.cs", 20, "another draft");
        await store.MarkSentAsync([later.Id], ct);
        await panel.RefreshAsync(ct);
        var refreshedA = panel.Files[0];
        Assert.Equal("src/A.cs", refreshedA.Path);
        Assert.True(refreshedA.IsExpanded);
        Assert.Equal(2, refreshedA.OpenCount);
        Assert.Equal("src/B.cs", panel.Files[2].Path);
        Assert.False(panel.Files[2].IsExpanded);

        Assert.Equal((3, 2, 1), (panel.DraftCount, panel.OpenCount, panel.ResolvedCount));
    }

    [Fact]
    public async Task File_cards_and_their_rows_are_ordered_newest_first()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new ReviewStore(Path.Combine(root, "data-order"));

        async Task<ReviewComment> Add(string path, int line, string body) =>
            await store.AddAsync(
                new NewReviewComment
                {
                    WorkspacePath = workspace,
                    SessionId = SessionId,
                    FilePath = path,
                    NewLineStart = line,
                    NewLineEnd = line,
                    Body = body,
                },
                ct);

        var aOld = await Add("src/a.cs", 1, "a old");
        var aNew = await Add("src/a.cs", 2, "a new");
        var z = await Add("src/z.cs", 1, "z");
        var b = await Add("src/b.cs", 1, "b");

        using var panel = new ReviewPanelViewModel(store, static _ => { }, static () => null);
        panel.Attach(new PanelContext(SessionId, workspace, null));
        await panel.RefreshAsync(ct);

        // Newest comment first across cards (path order would read a, b, z), and newest row first inside a card.
        Assert.Equal(["src/b.cs", "src/z.cs", "src/a.cs"], panel.Files.Select(static group => group.Path));
        Assert.Equal(b.Id, panel.Files[0].Drafts[0].Id);
        Assert.Equal(z.Id, panel.Files[1].Drafts[0].Id);
        Assert.Equal([aNew.Id, aOld.Id], panel.Files[2].Drafts.Select(static row => row.Id));
        Assert.Equal(["1.", "2."], panel.Files[2].Drafts.Select(static row => row.OrdinalText));

        // A comment on src/a.cs moves its card to the top; the card's rows stay newest first.
        var aLatest = await Add("src/a.cs", 3, "a latest");
        await panel.RefreshAsync(ct);

        Assert.Equal(["src/a.cs", "src/b.cs", "src/z.cs"], panel.Files.Select(static group => group.Path));
        var drafts = panel.Files[0].Drafts;
        Assert.Equal([aLatest.Id, aNew.Id, aOld.Id], drafts.Select(static row => row.Id));
        Assert.Equal(["1.", "2.", "3."], drafts.Select(static row => row.OrdinalText));
    }

    [Fact]
    public async Task A_base_side_or_region_comment_opens_its_own_surface()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new ReviewStore(Path.Combine(root, "data"));
        var baseComment = await store.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = workspace,
                SessionId = SessionId,
                FilePath = "src/C.cs",
                NewLineStart = 4,
                BaseCommit = "deadbeef",
                Side = ReviewCommentSide.Base,
                Body = "old side",
            },
            ct);
        await store.MarkSentAsync([baseComment.Id], ct);
        var region = await store.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = workspace,
                SessionId = SessionId,
                FilePath = "assets/pic.png",
                NewLineStart = 0,
                Region = ReviewRegionAnchor.Image(0.1, 0.1, 0.2, 0.2, "abc123"),
                Body = "a region",
            },
            ct);

        var opened = new List<ReviewOpenTarget>();
        using var panel = new ReviewPanelViewModel(store, opened.Add, static () => null);
        panel.Attach(new PanelContext(SessionId, workspace, null));
        await panel.RefreshAsync(ct);

        var baseRow = panel.Files.Single(group => group.Path == "src/C.cs").Open.Single();
        baseRow.OpenCommand.Execute(null);
        var baseTarget = Assert.Single(opened);
        Assert.Equal("src/C.cs", baseTarget.Path);
        Assert.Equal(4, baseTarget.StartLine);
        Assert.Equal(ReviewCommentSide.Base, baseTarget.Side);
        Assert.False(baseTarget.IsRegion);
        Assert.Equal(baseComment.Id, baseTarget.CommentId);

        opened.Clear();
        var regionRow = panel.Files.Single(group => group.Path == "assets/pic.png").Drafts.Single();
        regionRow.OpenCommand.Execute(null);
        var regionTarget = Assert.Single(opened);
        Assert.Equal("assets/pic.png", regionTarget.Path);
        Assert.True(regionTarget.IsRegion);
        Assert.Equal(0, regionTarget.StartLine);
        Assert.Equal(region.Id, regionTarget.CommentId);
    }

    [Fact]
    public async Task An_empty_session_shows_the_empty_state_not_loading_or_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new ReviewStore(Path.Combine(root, "data"));
        using var panel = new ReviewPanelViewModel(store, static _ => { }, static () => null);
        panel.Attach(new PanelContext(SessionId, workspace, null));
        await panel.RefreshAsync(ct);

        Assert.True(panel.IsEmpty);
        Assert.False(panel.ShowsLoading);
        Assert.False(panel.ShowLoadFailure);
        Assert.False(panel.ShowActionBar);
        Assert.Empty(panel.Files);
    }
}
