using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Threading;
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

        // Each file is one card and starts collapsed: its rows stay hidden until the reader unfolds it.
        var groupA = panel.Files.Single(group => group.Path == "src/A.cs");
        var groupB = panel.Files.Single(group => group.Path == "src/B.cs");
        Assert.False(groupA.IsExpanded);
        Assert.False(groupB.IsExpanded);
        Assert.Equal(
            2,
            window.GetVisualDescendants().OfType<Border>().Count(border => border.Classes.Contains("card") && border.IsEffectivelyVisible));
        Assert.DoesNotContain(FindText(window, "a draft"), static text => text.IsEffectivelyVisible);

        groupA.ToggleCommand.Execute(null);
        groupB.ToggleCommand.Execute(null);
        SharedUi.Settle(window);
        Assert.True(groupA.IsExpanded);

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
        var draftRow = groupA.Drafts.Single();
        draftRow.IsSelected = true;
        SharedUi.Settle(window);
        var sendSelected = FindAll(window, "review-send-selected").Single();
        Assert.True(sendSelected.IsEffectivelyVisible);
        Assert.Equal(InspectorStrings.ReviewPanelSendSelected(1), sendSelected is Button selected ? selected.Content : null);
        Assert.True(FindAll(window, "review-delete-selected").Single().IsEffectivelyVisible);
        Assert.False(FindAll(window, "review-archive-selected").Single().IsEffectivelyVisible);

        // The strip wears the files panel's git row: 28 px tall, flush to the panel's left, right and bottom edges, with
        // its label and buttons centred vertically and 8 px of side padding. Its actions are the borderless tier at 24 px -
        // no fill, no edge, 2 px above and below inside the band.
        var bar = FindAll(window, "review-action-bar").Single();
        Assert.True(bar.IsEffectivelyVisible);
        Assert.Equal(28, bar.Bounds.Height);
        var barOrigin = bar.TranslatePoint(new Point(0, 0), view)!.Value;
        Assert.Equal(0d, barOrigin.X, 2);
        Assert.Equal(view.Bounds.Width, barOrigin.X + bar.Bounds.Width, 2);
        Assert.Equal(view.Bounds.Height, barOrigin.Y + bar.Bounds.Height, 2);
        var divider = FindAll(window, "review-action-bar-divider").Single();
        Assert.Equal(0d, divider.TranslatePoint(new Point(0, 0), bar)!.Value.X, 2);
        Assert.Equal(bar.Bounds.Width, divider.Bounds.Width, 2);
        // With no status line shown the list still starts at the 8 px panel inset plus its own 6 px gap.
        var firstCard = window.GetVisualDescendants()
            .OfType<Border>()
            .First(border => border.Classes.Contains("card") && border.IsEffectivelyVisible);
        Assert.Equal(14d, firstCard.TranslatePoint(new Point(0, 0), view)!.Value.Y, 2);
        var selection = FindText(window, panel.SelectionLabel).Single(static text => text.IsEffectivelyVisible);
        var selectionOrigin = selection.TranslatePoint(new Point(0, 0), bar)!.Value;
        Assert.Equal(8d, selectionOrigin.X, 2);
        Assert.Equal(bar.Bounds.Height / 2, selectionOrigin.Y + selection.Bounds.Height / 2, 2);
        var barButtons = bar.GetVisualDescendants()
            .OfType<Button>()
            .Where(static button => button is not CheckBox && button.IsEffectivelyVisible)
            .ToList();
        Assert.NotEmpty(barButtons);
        Assert.All(barButtons, button =>
        {
            var top = button.TranslatePoint(new Point(0, 0), bar)!.Value.Y;
            Assert.Equal(bar.Bounds.Height / 2, top + button.Bounds.Height / 2, 2);
            AssertQuietAction(button);
        });

        // A closed row's tick brings the archive batch in: it wears the same borderless 24 px look. All four actions no
        // longer fit on the one line at this width, so the strip wraps them and only the button's own look is held here.
        groupA.Resolved.Single().IsSelected = true;
        SharedUi.Settle(window);
        var archive = Assert.IsType<Button>(FindAll(window, "review-archive-selected").Single());
        Assert.True(archive.IsEffectivelyVisible);
        AssertQuietAction(archive);

        // Folding a file hides its rows while its heading stays; unfolding brings them back.
        groupA.ToggleCommand.Execute(null);
        SharedUi.Settle(window);
        Assert.False(groupA.IsExpanded);
        Assert.DoesNotContain(FindText(window, "a draft"), static text => text.IsEffectivelyVisible);
        Assert.DoesNotContain(FindText(window, "a finding"), static text => text.IsEffectivelyVisible);
        groupA.ToggleCommand.Execute(null);
        SharedUi.Settle(window);
        Assert.True(groupA.IsExpanded);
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
        var seam = new ReviewFindingSeam(store, todos, new Forge.Workspace.GitCli());
        await seam.RecordAsync(
            SessionId,
            step.Id,
            workspace,
            [new Forge.Core.Tools.NewReviewFinding("src/Stale.cs", 2, null, Forge.Core.Tools.ReviewFindingSeverity.Major, "stale finding")],
            reviewedSha: Sha1,
            sent: true,
            ct);
        await File.WriteAllTextAsync(file, "one\nTWO changed\nthree", ct);

        using var panel = new ReviewPanelViewModel(
            store,
            static _ => { },
            static () => null,
            todos: todos);
        panel.Attach(new PanelContext(SessionId, workspace, null));
        await panel.RefreshAsync(ct);

        var group = panel.Files.Single(group => group.Path == "src/Stale.cs");
        var row = Assert.Single(group.Open);
        Assert.True(row.IsStale);
        var view = new ReviewToolView { DataContext = panel };
        var window = new Window { Width = 440, Height = 640, Content = view };
        window.Show();
        SharedUi.Settle(window);

        // The file starts collapsed; unfolding it reveals the stale row.
        Assert.False(group.IsExpanded);
        group.ToggleCommand.Execute(null);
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
        using var panel = new ReviewPanelViewModel(store, static _ => { }, static () => null, todos);
        panel.Attach(new PanelContext(SessionId, workspace, null));

        await panel.RefreshAsync(ct);

        Assert.False(panel.ShowLoadFailure);
        Assert.Equal(string.Empty, panel.LoadFailureText);
        Assert.Single(panel.Files.Single(group => group.Path == "src/A.cs").Open);
    });

    /// <summary>
    /// The panel is the comments list and nothing else: an empty session draws the blank state with no buttons at all, and a
    /// session with comments (and even a saved review guide) shows only the file cards and the batch bar - no guide block,
    /// no "Review all" and no overall-comment composer. Those live in Changes and the plan panel.
    /// </summary>
    [Fact]
    public Task The_review_panel_shows_only_comments_without_guide_review_all_or_overall_controls() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new ReviewStore(Path.Combine(root, "data-controls"));

        using (var empty = new ReviewPanelViewModel(store, static _ => { }, static () => null))
        {
            empty.Attach(new PanelContext(SessionId, workspace, null));
            await empty.RefreshAsync(ct);
            var emptyWindow = new Window { Width = 480, Height = 720, Content = new ReviewToolView { DataContext = empty } };
            emptyWindow.Show();
            SharedUi.Settle(emptyWindow);

            Assert.True(FindAll(emptyWindow, "review-empty").Single().IsEffectivelyVisible);
            Assert.Empty(VisibleButtons(emptyWindow));
            Assert.Empty(FindAll(emptyWindow, "review-guide-header"));
            Assert.Empty(FindAll(emptyWindow, "review-all-steps"));
            Assert.Empty(FindAll(emptyWindow, "review-overall-comment"));
            Assert.Empty(FindAll(emptyWindow, "review-overall-editor"));
            emptyWindow.Close();
        }

        var draft = await store.AddAsync(Comment("src/A.cs", 2, "a draft"), ct);
        var finding = await store.AddAsync(Comment("src/A.cs", 5, "a finding", ReviewSeverity.Blocking, "step-1", ReviewAuthor.Reviewer), ct);
        await store.MarkSentAsync([finding.Id], ct);
        await store.SaveGuideAsync(
            workspace,
            SessionId,
            null,
            new ReviewGuideContent("Guide summary.", [new Forge.Workspace.ReviewReadingStep("src/A.cs", "start here")]),
            null,
            ct);
        using var panel = new ReviewPanelViewModel(store, static _ => { }, static () => null);
        panel.Attach(new PanelContext(SessionId, workspace, null));
        await panel.RefreshAsync(ct);

        var window = new Window { Width = 480, Height = 720, Content = new ReviewToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        var group = panel.Files.Single(entry => entry.Path == "src/A.cs");
        group.IsExpanded = true;
        group.Drafts.Single().IsSelected = true;
        SharedUi.Settle(window);

        Assert.Equal(draft.Id, group.Drafts.Single().Id);
        var fileOpen = FindAll(window, "review-file-open").Single();
        Assert.True(fileOpen.IsEffectivelyVisible);
        Assert.Contains(fileOpen.GetVisualAncestors().OfType<Border>(), static border => border.Classes.Contains("card"));
        // Every button of the panel is 28 px high except the bottom strip's quiet actions, which sit at 24 px.
        var bar = FindAll(window, "review-action-bar").Single();
        var buttons = VisibleButtons(window);
        Assert.NotEmpty(buttons);
        Assert.All(
            buttons,
            button => Assert.Equal(button.GetVisualAncestors().Contains(bar) ? 24 : 28, button.Bounds.Height));
        Assert.Empty(FindAll(window, "review-guide-header"));
        Assert.Empty(FindAll(window, "review-guide-toggle"));
        Assert.Empty(FindAll(window, "review-all-steps"));
        Assert.Empty(FindAll(window, "review-overall-comment"));
        Assert.Empty(FindAll(window, "review-overall-editor"));
        Assert.DoesNotContain(FindText(window, "Guide summary."), static text => text.IsEffectivelyVisible);

        window.Close();
    });

    /// <summary>
    /// A comment's body stays one line however long it is and however many paragraphs it was written in - a body far wider
    /// than the panel and one with an explicit line break render at the very same height as a three-character one - and the
    /// body's own tooltip opens as the whole text on as many lines as it needs. A closed row and the agent's answer (arrowed,
    /// without the verdict word the row's state already carries) keep their own one line the same way, and the answer's tip
    /// is still its whole text. The row answers the pointer elsewhere with the open-in-code hint.
    /// </summary>
    [Fact]
    public Task Each_comment_body_keeps_one_line_and_its_tooltip_carries_the_whole_text() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new ReviewStore(Path.Combine(root, "data-one-line"));
        const string LongBody = "把这条很长的评审意见写满到远超面板一行的宽度：先说清正文换行为什么会把展开后的文件卡片撑高，再说清单行截断加悬停提示要保住什么，最后把窄面板这类边界也写进来。";
        const string ShortBody = "短正文";
        const string TwoParagraphsBody = "第一段写完换行。\n第二段也写在同一格里。";
        const string ClosedBody = "已解决的一条意见也写了两段。\n第二段在这里。";
        const string OneLineReply = "同意";
        const string TwoParagraphsReply = "这里不该改。\n第二条理由写在下一段。";
        var longComment = await store.AddAsync(Comment("src/A.cs", 2, LongBody), ct);
        var shortComment = await store.AddAsync(Comment("src/A.cs", 4, ShortBody), ct);
        var paragraphsComment = await store.AddAsync(Comment("src/A.cs", 6, TwoParagraphsBody), ct);
        var closedComment = await store.AddAsync(Comment("src/A.cs", 8, ClosedBody), ct);
        await store.MarkSentAsync([longComment.Id, shortComment.Id, paragraphsComment.Id, closedComment.Id], ct);
        await store.ResolveAsync(closedComment.Id, "user", ct);
        Assert.True(await store.SetReplyAsync(longComment.Id, "push_back", TwoParagraphsReply, resolve: false, ct));
        Assert.True(await store.SetReplyAsync(shortComment.Id, "clarify", OneLineReply, resolve: false, ct));

        using var panel = new ReviewPanelViewModel(store, static _ => { }, static () => null);
        panel.Attach(new PanelContext(SessionId, workspace, null));
        await panel.RefreshAsync(ct);
        var view = new ReviewToolView { DataContext = panel };
        var window = new Window { Width = 440, Height = 640, Content = view };
        window.Show();
        SharedUi.Settle(window);
        panel.Files.Single(group => group.Path == "src/A.cs").ToggleCommand.Execute(null);
        SharedUi.Settle(window);

        var bodies = FindAll(window, "review-row-body")
            .OfType<TextBlock>()
            .Where(static block => block.IsEffectivelyVisible)
            .ToDictionary(static block => block.Text ?? string.Empty);
        var longBlock = bodies[LongBody];
        var shortBlock = bodies[ShortBody];
        Assert.True(shortBlock.Bounds.Height > 0, "正文没有完成排版，高度比较无从谈起");
        Assert.Equal(shortBlock.Bounds.Height, longBlock.Bounds.Height, 1);
        Assert.Equal(shortBlock.Bounds.Height, bodies[TwoParagraphsBody].Bounds.Height, 1);

        // A resolved row is one line too, and its tip is still the whole of what it says.
        var closedBlock = FindText(window, ClosedBody).Single(static block => block.IsEffectivelyVisible);
        Assert.Equal(shortBlock.Bounds.Height, closedBlock.Bounds.Height, 1);
        Assert.Equal(ClosedBody, ToolTip.GetTip(closedBlock));

        // The body's own tip: the whole text, laid out on every line it needs rather than through a one-line owner's trim.
        Assert.Equal(LongBody, ToolTip.GetTip(longBlock));
        ToolTip.SetIsOpen(longBlock, true);
        Dispatcher.UIThread.RunJobs();
        SharedUi.Settle(window);
        var tipText = Assert.Single(
            window.GetVisualDescendants().OfType<ToolTip>().Single(static tip => tip.IsVisible)
                .GetVisualDescendants().OfType<TextBlock>());
        Assert.Equal(LongBody, tipText.Text);
        Assert.True(tipText.TextLayout.TextLines.Count > 1, "正文提示只排了一行");
        Assert.True(tipText.Bounds.Height > 30, $"正文提示只有一行高：{tipText.Bounds}");
        ToolTip.SetIsOpen(longBlock, false);

        // The rest of the row keeps the open-in-code hint the body's own tip takes over while the pointer is on the body.
        var rowPanel = longBlock.GetVisualAncestors().OfType<StackPanel>().First();
        Assert.Equal(Loc.Instance["review.panel.openInCode"], ToolTip.GetTip(rowPanel));

        var replies = FindAll(window, "review-row-reply")
            .OfType<TextBlock>()
            .Where(static block => block.IsEffectivelyVisible)
            .ToDictionary(static block => block.Text ?? string.Empty);
        var paragraphsReply = replies["↳ " + TwoParagraphsReply];
        Assert.Equal(replies["↳ " + OneLineReply].Bounds.Height, paragraphsReply.Bounds.Height, 1);
        Assert.Equal("↳ " + TwoParagraphsReply, ToolTip.GetTip(paragraphsReply));
        window.Close();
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

    private static List<Button> VisibleButtons(Window window) =>
        [.. window.GetVisualDescendants().OfType<Button>().Where(static button => button is not CheckBox && button.IsEffectivelyVisible)];

    /// <summary>A bottom-strip action: 24 px high and drawn by the borderless tier - no fill and no edge of its own.</summary>
    private static void AssertQuietAction(Button button)
    {
        Assert.Equal(24, button.Bounds.Height);
        var face = button.GetVisualDescendants().OfType<ContentPresenter>().First(presenter => presenter.Name == "PART_Face");
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(face.Background).Color);
        Assert.Equal(new Thickness(0), face.BorderThickness);
    }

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
