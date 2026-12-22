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

/// <summary>
/// The review panel as the user sees it: one heading per file with its open-findings badge and counts, its rows under the draft /
/// unresolved / resolved subsection labels, the folded file hiding its rows, and the bottom batch strip appearing with the
/// first tick (forge-app-editor「评审面板」).
/// </summary>
[Collection("forge-app-ui")]
public sealed class ReviewToolViewTests : IDisposable
{
    private const string SessionId = "s1";

    private readonly string root = TempDirectories.Create("forge-tests-review-view-");
    private readonly string workspace;

    public ReviewToolViewTests()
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
    public Task The_panel_groups_by_file_and_shows_the_batch_bar_only_for_ticks() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new ReviewStore(Path.Combine(root, "data"));
        var draftA = await store.AddAsync(Comment("src/A.cs", 2, "a draft"), ct);
        var sent = await store.AddAsync(Comment("src/A.cs", 5, "a finding", ReviewSeverity.Blocking, "step-1", ReviewAuthor.Reviewer), ct);
        await store.MarkSentAsync([sent.Id], ct);
        var resolved = await store.AddAsync(Comment("src/A.cs", 8, "a resolved remark"), ct);
        await store.MarkSentAsync([resolved.Id], ct);
        await store.ResolveAsync(resolved.Id, "user", ct);
        await store.AddAsync(Comment("src/B.cs", 1, "other file draft"), ct);

        using var panel = new ReviewPanelViewModel(store, static _ => { }, static () => null);
        panel.Attach(new PanelContext(SessionId, workspace, null));
        await panel.RefreshAsync(ct);

        var view = new ReviewToolView { DataContext = panel };
        var window = new Window { Width = 440, Height = 640, Content = view };
        window.Show();
        SharedUi.Settle(window);

        // One openable heading per file, with the counts line and the open-findings badge on the file that still gates its step.
        var openButtons = FindAll(window, "review-file-open");
        Assert.Equal(2, openButtons.Count);
        Assert.Contains(FindText(window, "src/A.cs"), static text => text.IsEffectivelyVisible);
        Assert.IsType<Border>(FindAll(window, "review-file-blocking").Single(control => control.IsEffectivelyVisible));
        Assert.Single(FindText(window, InspectorStrings.ReviewPanelFileCounts(1, 1, 1)));

        // Rows: a tick only on the two drafts and the resolved row; an ellipsis only where a row has actions.
        Assert.Equal(3, FindAll(window, "review-row-select").Count(static control => control.IsEffectivelyVisible));
        Assert.Equal(3, FindAll(window, "review-row-menu").Count(static control => control.IsEffectivelyVisible));
        Assert.Contains(FindText(window, "1."), static text => text.IsEffectivelyVisible);

        // Before any tick the strip still offers "send all" (two drafts) and hides the selection batches.
        var sendAll = FindAll(window, "review-send-all").Single();
        Assert.True(sendAll.IsEffectivelyVisible);
        Assert.Equal(InspectorStrings.ReviewPanelSendAllCount(2), sendAll is Button button ? button.Content : null);
        Assert.False(FindAll(window, "review-send-selected").Single().IsEffectivelyVisible);

        // A draft's tick turns the strip's batch buttons on and names how many rows it would take.
        var draftRow = panel.Files.Single(group => group.Path == "src/A.cs").Drafts.Single();
        draftRow.IsSelected = true;
        SharedUi.Settle(window);
        var sendSelected = FindAll(window, "review-send-selected").Single();
        Assert.True(sendSelected.IsEffectivelyVisible);
        Assert.Equal(InspectorStrings.ReviewPanelSendSelected(1), sendSelected is Button selected ? selected.Content : null);
        Assert.True(FindAll(window, "review-delete-selected").Single().IsEffectivelyVisible);
        Assert.False(FindAll(window, "review-archive-selected").Single().IsEffectivelyVisible);

        // Folding a file hides its rows while its heading stays; unfolding brings them back.
        var groupA = panel.Files.Single(group => group.Path == "src/A.cs");
        groupA.ToggleCommand.Execute(null);
        SharedUi.Settle(window);
        Assert.False(groupA.IsExpanded);
        Assert.DoesNotContain(FindText(window, "a draft"), static text => text.IsEffectivelyVisible);
        Assert.DoesNotContain(FindText(window, "a finding"), static text => text.IsEffectivelyVisible);
        groupA.ToggleCommand.Execute(null);
        SharedUi.Settle(window);
        Assert.Contains(FindText(window, "a draft"), static text => text.IsEffectivelyVisible);
        Assert.Equal(draftA.Id, groupA.Drafts.Single().Id);

        window.Close();
    });

    [Fact]
    public Task A_stale_reviewer_finding_shows_stale_and_stops_blocking_its_file() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        var file = Path.Combine(workspace, "src", "Stale.cs");
        await File.WriteAllTextAsync(file, "one\ntwo\nthree", ct);
        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-stale"));
        const string Sha1 = "1111111111111111111111111111111111111111";
        const string Sha2 = "2222222222222222222222222222222222222222";
        var step = await todos.AddAsync(SessionId, "Step", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(step.Id, Sha1, null, ct);
        await todos.SetCommitResultAsync(step.Id, Sha2, null, ct);

        using var store = new ReviewStore(Path.Combine(root, "data-stale"));
        var seam = new ReviewFindingSeam(store, todos);
        await seam.RecordAsync(
            SessionId,
            step.Id,
            workspace,
            [new Forge.Core.Tools.NewReviewFinding("src/Stale.cs", 2, null, Forge.Core.Tools.ReviewFindingSeverity.Major, "stale finding")],
            reviewedSha: Sha1,
            sent: true,
            ct);
        await File.WriteAllTextAsync(file, "one\nTWO changed\nthree", ct);

        var reviewSeam = new StepReviewSeam(
            todos,
            static (_, _) => Task.FromResult(ReviewStartResult.Empty));
        using var panel = new ReviewPanelViewModel(
            store,
            static _ => { },
            static () => null,
            stepReviews: reviewSeam);
        panel.Attach(new PanelContext(SessionId, workspace, null));
        await panel.RefreshAsync(ct);

        var row = Assert.Single(panel.Files.Single(group => group.Path == "src/Stale.cs").Open);
        Assert.True(row.IsStale);
        var view = new ReviewToolView { DataContext = panel };
        var window = new Window { Width = 440, Height = 640, Content = view };
        window.Show();
        SharedUi.Settle(window);

        Assert.Contains(FindAll(window, "review-comment-stale"), static control => control.IsEffectivelyVisible);
        Assert.DoesNotContain(FindAll(window, "review-file-blocking"), static control => control.IsEffectivelyVisible);
        window.Close();
    });

    [Fact]
    public Task A_plan_store_failure_does_not_break_the_review_panel() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new ReviewStore(Path.Combine(root, "data-plan-fail"));
        var added = await store.AddAsync(Comment("src/A.cs", 2, "visible comment"), ct);
        await store.MarkSentAsync([added.Id], ct);
        var todos = TempDirectories.Todos(Path.Combine(root, "todos-plan-fail"));
        await todos.DisposeAsync();
        var seam = new StepReviewSeam(todos, static (_, _) => Task.FromResult(ReviewStartResult.Empty));
        using var panel = new ReviewPanelViewModel(store, static _ => { }, static () => null, seam);
        panel.Attach(new PanelContext(SessionId, workspace, null));

        await panel.RefreshAsync(ct);

        Assert.False(panel.ShowLoadFailure);
        Assert.Equal(string.Empty, panel.LoadFailureText);
        Assert.Single(panel.Files.Single(group => group.Path == "src/A.cs").Open);
    });

    private NewReviewComment Comment(
        string path,
        int line,
        string body,
        ReviewSeverity severity = ReviewSeverity.Note,
        string? stepId = null,
        ReviewAuthor author = ReviewAuthor.User) =>
        new()
        {
            WorkspacePath = workspace,
            SessionId = SessionId,
            FilePath = path,
            NewLineStart = line,
            NewLineEnd = line,
            Body = body,
            Severity = severity,
            StepId = stepId,
            Author = author,
        };

    private static List<Control> FindAll(Window window, string automationId) =>
        window.GetVisualDescendants()
            .OfType<Control>()
            .Where(control => AutomationProperties.GetAutomationId(control) == automationId)
            .ToList();

    private static List<TextBlock> FindText(Window window, string text) =>
        window.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(block => string.Equals(block.Text, text, StringComparison.Ordinal))
            .ToList();
}
