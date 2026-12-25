using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// With reviewAutoFix off a step review's findings stay reviewer-authored drafts, and those drafts still gate the step's
/// approval: the root session answers its own reviewer's draft with review_comment_resolve (apply closes it and lifts the
/// gate), while a draft the user wrote in the panel stays refused — only the user can send or dismiss that one.
/// </summary>
public sealed class ReviewDraftResolveTests : IDisposable
{
    private const string Session = "root-session";

    private readonly string dir = TempDirectories.Create("forge-review-draft-resolve-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    [Fact]
    public async Task A_reviewer_draft_finding_is_resolved_by_apply_while_a_user_draft_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(dir, "ws");
        Directory.CreateDirectory(workspace);
        using var reviews = new ReviewStore(Path.Combine(dir, "data"));
        var finding = Assert.Single(await reviews.AddFindingsAsync(
            workspace,
            Session,
            "step-1",
            [
                new NewReviewFinding
                {
                    FilePath = "src/A.cs",
                    NewLineStart = 2,
                    Body = "the guard is gone",
                    Severity = ReviewSeverity.Blocking,
                },
            ],
            sent: false,
            ct));
        Assert.Equal(ReviewCommentStatus.Draft, finding.Status);
        Assert.Equal(ReviewAuthor.Reviewer, finding.Author);
        Assert.Equal(finding.Id, Assert.Single(await reviews.OpenBlockingAsync(Session, "step-1", ct)).Id);

        var userDraft = await reviews.AddAsync(
            new NewReviewComment
            {
                WorkspacePath = workspace,
                SessionId = Session,
                FilePath = "src/A.cs",
                NewLineStart = 2,
                Body = "rename this",
            },
            ct);

        var resolve = Assert.Single(
            ReviewCommentTools.Create(new GitCli(), reviews, markStale: null),
            static tool => tool.Definition.Name == "review_comment_resolve");
        var context = new ToolContext(Session, workspace);

        var applied = await resolve.InvokeAsync(
            new ToolCall("c1", "review_comment_resolve", $$"""{"commentId":{{finding.Id}},"verdict":"apply"}"""),
            context,
            ct);

        Assert.False(applied.IsError, applied.Content);
        Assert.Contains($"Resolved review comment {finding.Id}", applied.Content, StringComparison.Ordinal);
        var closed = (await reviews.GetAsync(finding.Id, ct))!;
        Assert.True(closed.IsResolved);
        Assert.Equal("apply", closed.ReplyVerdict);
        Assert.Equal(ReviewStore.AgentResolver, closed.ResolvedBy);
        Assert.Empty(await reviews.OpenBlockingAsync(Session, "step-1", ct));

        var refused = await resolve.InvokeAsync(
            new ToolCall("c2", "review_comment_resolve", $$"""{"commentId":{{userDraft.Id}},"verdict":"apply"}"""),
            context,
            ct);

        Assert.True(refused.IsError, refused.Content);
        Assert.Contains($"Review comment {userDraft.Id} is still a draft", refused.Content, StringComparison.Ordinal);
        var untouched = (await reviews.GetAsync(userDraft.Id, ct))!;
        Assert.False(untouched.IsResolved);
        Assert.Null(untouched.ReplyVerdict);

        // A resolved draft is closed history: it is not a draft row (no list, no delete, no "draft" state word) and the panel
        // files it under resolved.
        Assert.False(closed.IsDraft);
        Assert.DoesNotContain(
            await reviews.GetDraftsAsync(workspace, Session, ct),
            draft => draft.Id == finding.Id);
        Assert.Equal(0, await reviews.DeleteDraftsAsync([finding.Id], ct));
        Assert.NotNull(await reviews.GetAsync(finding.Id, ct));

        using var panel = new ReviewPanelViewModel(reviews, static _ => { }, static () => null);
        panel.Attach(new PanelContext(Session, workspace, null));
        await panel.RefreshAsync(ct);
        var group = Assert.Single(panel.Files, static file => file.Path == "src/A.cs");
        Assert.Equal(userDraft.Id, Assert.Single(group.Drafts).Id);
        var resolvedRow = Assert.Single(group.Resolved);
        Assert.Equal(finding.Id, resolvedRow.Id);
        Assert.True(resolvedRow.IsClosed);
        Assert.False(resolvedRow.IsDraft);
        Assert.Equal(InspectorStrings.ReviewPanelRowStatus(false, true, ReviewCommentState.None), resolvedRow.Status);
        Assert.Equal(1, panel.DraftCount);
        Assert.Equal(1, panel.ResolvedCount);

        var listing = Assert.Single(
            ReviewCommentTools.Create(new GitCli(), reviews, markStale: null),
            static tool => tool.Definition.Name == "review_comments");
        var listed = await listing.InvokeAsync(
            new ToolCall("c3", "review_comments", """{"all":true}"""),
            context,
            ct);
        Assert.False(listed.IsError, listed.Content);
        Assert.Contains($"Comment {finding.Id} [resolved, reviewer, blocking]", listed.Content, StringComparison.Ordinal);
        Assert.Contains($"Comment {userDraft.Id} [open, draft, user, note]", listed.Content, StringComparison.Ordinal);
    }
}
