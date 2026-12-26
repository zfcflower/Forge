using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TextBlock = Avalonia.Controls.TextBlock;
using Forge.Abstractions;
using Forge.App.Git;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Tools;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

[Collection("forge-app-ui")]
public sealed class PlanReviewStateTests : IDisposable
{
    private const string SessionId = "s1";
    private readonly string dir = TempDirectories.Create("forge-plan-review-state-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    [Fact]
    public Task Plan_panel_shows_reviewing_state_revision_watermarks_adopted_commits_and_next_action() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        const string Sha1 = "1111111111111111111111111111111111111111";
        const string Sha2 = "2222222222222222222222222222222222222222";
        const string Sha3 = "3333333333333333333333333333333333333333";
        const string AdoptedSha = "4444444444444444444444444444444444444444";
        await using var store = TempDirectories.Todos(dir);
        var group = await store.FindOrCreateGroupAsync(SessionId, "Plan", ct);
        var fixing = await store.AddAsync(new TodoAddRequest(SessionId, "Needs fix", GroupId: group.Id), ct);
        await store.UpdateAsync(fixing.Id, null, TodoStatus.Done, null, null, ct);
        await store.SetCommitResultAsync(fixing.Id, Sha1, null, ct);
        await store.SetCommitResultAsync(fixing.Id, Sha2, null, ct);
        var checking = await store.AddAsync(new TodoAddRequest(SessionId, "Being checked", GroupId: group.Id), ct);
        await store.UpdateAsync(checking.Id, null, TodoStatus.Done, null, null, ct);
        await store.SetCommitResultAsync(checking.Id, Sha3, null, ct);

        var entries = new List<StepReviewEntry>
        {
            new(fixing.Id, new StepReviewRecord(ReviewVerdict.RequestChanges, Sha1, DateTimeOffset.UtcNow, [Sha1]), 1),
        };
        var host = new FakeHost
        {
            Reviewing = new HashSet<string>(StringComparer.Ordinal) { checking.Id },
        };
        host.Adopted.Add(new AdoptedCommit(AdoptedSha, "feat: loose work", DateTimeOffset.UtcNow));

        using var panel = new PlanPanelViewModel(store, host, new FakeStepReviews(entries));
        await panel.RefreshAsync(ct);

        var fixingRow = Assert.Single(panel.Rows, row => row.Id == fixing.Id);
        Assert.True(fixingRow.NeedsFix);
        Assert.True(fixingRow.IsChangesRequested);
        Assert.Equal([Sha2], fixingRow.UnreviewedShas);
        Assert.Equal(2, fixingRow.Revisions.Count);
        Assert.False(fixingRow.Revisions[0].IsUnreviewed);
        Assert.True(fixingRow.Revisions[1].IsUnreviewed);
        Assert.True(fixingRow.Revisions[1].IsCurrent);
        Assert.True(fixingRow.HasRevisions);

        var checkingRow = Assert.Single(panel.Rows, row => row.Id == checking.Id);
        Assert.True(checkingRow.IsReviewing);
        Assert.Equal(PlanStrings.PlanItemChecking, checkingRow.ReviewText);

        var adoptedRow = Assert.Single(panel.Rows, row => row.Id == AdoptedCommitItem.IdPrefix + AdoptedSha);
        Assert.True(adoptedRow.IsAdopted);
        Assert.Equal("feat: loose work", adoptedRow.Title);
        Assert.True(adoptedRow.IsReviewable);
        Assert.False(adoptedRow.IsReviewSettled);
        var adoptedHeading = Assert.Single(panel.Rows, row => row.IsGroupRow && row.Title == PlanStrings.PlanAdoptedTitle);
        Assert.Equal(PlanStrings.PlanAdoptedCount(1), adoptedHeading.ProgressText);

        Assert.Equal(PlanStrings.ReviewProgress(0, 3), panel.ReviewProgressText);
        Assert.True(panel.NextActionIsFix);
        Assert.Equal(PlanStrings.PlanNextFix(1), panel.NextActionText);
        Assert.Equal(PlanStrings.PlanNextShowStep, panel.NextActionButtonText);
        Assert.True(panel.NextActionCommand.CanExecute(null));

        fixingRow.Expand();
        var window = new Window { Width = 1120, Height = 760, Content = new PlanPanelView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        Assert.Equal([PlanStrings.PlanNextFix(1)], Texts(window, "plan-next-action-text"));
        Assert.Equal([PlanStrings.ReviewProgress(0, 3)], Texts(window, "plan-review-progress"));
        Assert.Contains(PlanStrings.PlanItemChecking, Texts(window, "plan-item-reviewing"));
        Assert.Equal([PlanStrings.PlanRevisionsUnreviewed], Texts(window, "plan-step-revision-unreviewed"));
        Assert.Contains(
            window.GetVisualDescendants().OfType<TextBlock>().Where(static t => t.IsEffectivelyVisible),
            t => t.Text == PlanStrings.PlanAdoptedTitle);

        window.Close();
    });

    [Fact]
    public async Task Plan_panel_does_not_count_stale_findings_as_open_blocking()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(dir, "ws");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        var file = Path.Combine(workspace, "src", "A.cs");
        await File.WriteAllTextAsync(file, "one\ntwo\nthree", ct);
        await using var store = TempDirectories.Todos(Path.Combine(dir, "todos-stale"));
        var group = await store.FindOrCreateGroupAsync(SessionId, "Plan", ct);
        var step = await store.AddAsync(new TodoAddRequest(SessionId, "Reviewed step", GroupId: group.Id), ct);
        await store.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        var sha1 = new string('1', 40);
        var sha2 = new string('2', 40);
        await store.SetCommitResultAsync(step.Id, sha1, null, ct);
        await store.SetCommitResultAsync(step.Id, sha2, null, ct);
        using var reviews = new ReviewStore(Path.Combine(dir, "reviews-stale"));
        var seam = new ReviewFindingSeam(reviews, store, new Forge.Workspace.GitCli());
        await seam.RecordAsync(
            SessionId,
            step.Id,
            workspace,
            [
                new Forge.Core.Tools.NewReviewFinding("src/A.cs", 1, null, ReviewFindingSeverity.Major, "stays anchored"),
                new Forge.Core.Tools.NewReviewFinding("src/A.cs", 2, null, ReviewFindingSeverity.Major, "stale finding"),
            ],
            reviewedSha: sha1,
            sent: true,
            ct);
        await File.WriteAllTextAsync(file, "one\nTWO changed\nthree", ct);
        var entries = new List<StepReviewEntry>
        {
            new(step.Id, new StepReviewRecord(ReviewVerdict.RequestChanges, sha1, DateTimeOffset.UtcNow, [sha1]), 1),
        };
        using var panel = new PlanPanelViewModel(store, new FakeHost(), new FakeStepReviews(entries), reviews);
        await panel.RefreshAsync(ct);

        var row = Assert.Single(panel.Rows, candidate => candidate.Id == step.Id);
        Assert.True(row.NeedsFix);
        Assert.Equal(PlanStrings.PlanItemNeedsFixCount(1), row.NeedsFixText);
        Assert.Equal(PlanStrings.ReviewLine(ReviewVerdict.RequestChanges, 1, 1), row.ReviewText);
    }

    [Fact]
    public async Task Plan_panel_does_not_offer_or_count_a_step_without_a_change_set()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = TempDirectories.Todos(Path.Combine(dir, "todos-no-change"));
        var group = await store.FindOrCreateGroupAsync(SessionId, "Plan", ct);
        var checksOnly = await store.AddAsync(new TodoAddRequest(SessionId, "Ran checks", GroupId: group.Id), ct);
        await store.UpdateAsync(checksOnly.Id, null, TodoStatus.Done, null, null, ct);
        var committed = await store.AddAsync(new TodoAddRequest(SessionId, "Changed code", GroupId: group.Id), ct);
        await store.UpdateAsync(committed.Id, null, TodoStatus.Done, null, null, ct);
        await store.SetCommitResultAsync(committed.Id, new string('a', 40), null, ct);

        using var panel = new PlanPanelViewModel(store, new FakeHost(), new FakeStepReviews([]));
        await panel.RefreshAsync(ct);

        var checksRow = Assert.Single(panel.Rows, row => row.Id == checksOnly.Id);
        Assert.False(checksRow.IsReviewable);
        Assert.Equal(PlanStrings.ReviewProgress(0, 1), panel.ReviewProgressText);
        Assert.False(panel.HasNextAction);
        Assert.Equal(string.Empty, panel.NextActionText);
    }

    private static List<string> Texts(Visual root, string automationId) =>
        root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible && AutomationProperties.GetAutomationId(text) == automationId)
            .Select(text => text.Text ?? string.Empty)
            .ToList();

    [Fact]
    public Task Plan_panel_shows_no_review_line_for_a_blocked_rounds_placeholder_without_a_verdict() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = TempDirectories.Todos(dir);
        var group = await store.FindOrCreateGroupAsync(SessionId, "Plan", ct);
        var step = await store.AddAsync(new TodoAddRequest(SessionId, "Blocked step", GroupId: group.Id), ct);
        using var reviews = new ReviewStore(Path.Combine(dir, "reviews"));
        var ledgerStore = new StepReviewLedgerStore(reviews);
        await ledgerStore.SaveAsync(SessionId, new StepReviewEntry(step.Id, null, 0, 2), ct);

        using var panel = new PlanPanelViewModel(store, new FakeHost(), ledgerStore);
        await panel.RefreshAsync(ct);

        var row = Assert.Single(panel.Rows, candidate => candidate.Id == step.Id);
        Assert.False(row.HasReview);
        Assert.Equal(string.Empty, row.ReviewText);
    });

    private sealed class FakeHost : IPlanPanelHost
    {
        public IReadOnlySet<string> Reviewing { get; set; } = new HashSet<string>(StringComparer.Ordinal);

        public List<AdoptedCommit> Adopted { get; } = [];

        public PlanPanelSession? PlanSession => new(SessionId, "session", IsReadOnly: false);

        public bool CanOpenPlanPullRequest => false;

        public void OpenPlanPullRequest()
        {
        }

        public AgentHandoff HandoffToAgent(string prompt) => AgentHandoff.Sent;

        public Task<int?> StepCommitFileCountAsync(string commitId, CancellationToken ct) => Task.FromResult<int?>(1);

        public Task<IReadOnlySet<string>> ReviewingStepIdsAsync(CancellationToken ct) => Task.FromResult(Reviewing);

        public Task<IReadOnlyList<AdoptedCommit>> AdoptedCommitsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AdoptedCommit>>(Adopted);

        public void ClosePlan()
        {
        }
    }

    private sealed class FakeStepReviews(IReadOnlyList<StepReviewEntry> entries) : IStepReviewStore
    {
        public Task<IReadOnlyList<StepReviewEntry>> LoadAsync(string sessionId, CancellationToken ct) => Task.FromResult(entries);

        public Task SaveAsync(string sessionId, StepReviewEntry entry, CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(string sessionId, string stepId, CancellationToken ct) => Task.CompletedTask;
    }
}
