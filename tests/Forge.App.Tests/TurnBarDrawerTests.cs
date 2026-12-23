using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Forge.App.Views;
using Forge.RunCodeHost;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The one drawer a duration bar opens: what it builds, and what a click keeps. The drawer's body is the difference between a bar
/// that costs its row a header and a bar that costs it seventy controls, and the selection is the user's: closing it, opening the
/// same segment again, or the layout re-cutting its segments must never hand back a different step.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TurnBarDrawerTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A turn of <paramref name="steps"/> finished calls, all in one segment, as a live turn draws them.</summary>
    private static TurnBarViewModel Bar(out TurnCardViewModel card, int steps = 3)
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        card = transcript.BeginTurn(At);
        for (var index = 0; index < steps; index++)
        {
            var call = new ToolCall($"t{index}", "read", """{"path":"a.cs"}""");
            card.AddTool(call, At);
            card.CompleteTool(call, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(1));
        }

        return Assert.IsType<TurnBarViewModel>(card.LastBar);
    }

    [Fact]
    public Task The_drawer_is_built_only_while_a_segment_is_open() => SharedUi.RunAsync(() =>
    {
        var bar = Bar(out _);
        var view = new TurnBarView { DataContext = bar };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window);
            Assert.False(bar.HasDrawer);
            Assert.DoesNotContain(view.GetVisualDescendants(), IsDrawerPart);

            // The body is the content slot's value, so opening is what makes the template build it at all.
            bar.Select(0, 1);
            SharedUi.Settle(window);
            Assert.True(bar.HasDrawer);
            Assert.Contains(view.GetVisualDescendants(), visual => AutomationProperties.GetAutomationId(visual) == "turn-bar-args-label");
            Assert.Contains(view.GetVisualDescendants(), visual => AutomationProperties.GetAutomationId(visual) == "turn-bar-output");

            bar.Close();
            SharedUi.Settle(window);
            Assert.False(bar.HasDrawer);
            Assert.DoesNotContain(view.GetVisualDescendants(), IsDrawerPart);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    /// <summary>True for a control the drawer alone builds: the arguments label and the output block live nowhere else.</summary>
    private static bool IsDrawerPart(Visual visual) =>
        AutomationProperties.GetAutomationId(visual) is "turn-bar-args-label" or "turn-bar-output";

    [Fact]
    public Task A_script_s_drawer_lists_its_calls_while_it_runs_and_its_ledger_once_it_returns() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("run it", At);
        var card = transcript.BeginTurn(At);
        var call = new ToolCall("t1", "run_code", """{"code":"return 1;"}""");
        var row = card.AddTool(call, At);
        row.AttachLive(new LiveToolViewModel(call, At));
        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);
        bar.Select(0, 1);

        var view = new TurnBarView { DataContext = bar };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        try
        {
            // While the script runs its calls appear one by one, under their own label.
            row.Live!.RecordInnerCall(new InnerToolCall("read", """{"path":"src/a.cs"}""", InnerCallOutcome.Ok, "1→x"));
            row.Live.RefreshTail(10);
            SharedUi.Settle(window);
            Assert.Contains(VisibleTexts(view), text => text == Loc.Instance[TurnStrings.Keys.TurnScriptLiveCalls]);
            Assert.DoesNotContain(VisibleTexts(view), text => text == TurnBarText.Ledger);

            // It returned: the parsed ledger takes over, and the live list goes away.
            row.Live.Finish();
            card.CompleteTool(call, new ToolResult("1\n\n" + Ledger().Footer()), At.AddSeconds(2));
            SharedUi.Settle(window);
            Assert.True(row.HasScriptCalls);
            Assert.Contains(VisibleTexts(view), text => text == TurnBarText.Ledger);
            Assert.DoesNotContain(VisibleTexts(view), text => text == Loc.Instance[TurnStrings.Keys.TurnScriptLiveCalls]);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    /// <summary>What the drawer actually shows: text blocks a hidden section does not count, since IsVisible keeps them mounted.</summary>
    private static List<string> VisibleTexts(Visual view) =>
        [.. view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Where(static text => text.IsEffectivelyVisible).Select(static text => text.Text ?? string.Empty)];

    /// <summary>The ledger a finished script's result carries: one read, so the drawer has counts and a group to draw.</summary>
    private static RunLedger Ledger()
    {
        var ledger = new RunLedger();
        ledger.Add(new InnerToolCall("read", """{"path":"src/a.cs"}""", InnerCallOutcome.Ok, "1→x"));
        return ledger;
    }

    [Fact]
    public void Closing_a_segment_and_opening_it_again_keeps_the_same_step_and_so_does_a_re_cut()
    {
        var bar = Bar(out var card);
        bar.Select(1, 1);
        var selected = Assert.IsType<TurnStepViewModel>(bar.Selected);
        Assert.True(bar.IsSingleTool);

        // Closing is not a new selection: the same click opens the same step.
        bar.Close();
        Assert.Null(bar.Selected);
        bar.Select(1, 1);
        Assert.Same(selected, bar.Selected);

        // A step landing re-runs the layout (the widths and the merging are recomputed): the open segment stays the open one.
        var call = new ToolCall("t9", "grep", """{"pattern":"x"}""");
        card.AddTool(call, At);
        card.CompleteTool(call, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(2));
        Assert.Same(selected, bar.Selected);
        Assert.Equal(4, bar.StepCount);
        Assert.Equal(selected.Index, bar.Steps[1].Index);
    }

    /// <summary>
    /// The slot the open drawer belongs to is a fact the bar reads while it paints: the open segment has to come back to full
    /// strength, so the reader can still see which segment the panel below describes. It survives opening one child of a merged
    /// run (the run is still the open slot) and it is gone once the drawer closes.
    /// </summary>
    [Fact]
    public void The_open_slot_is_the_one_the_bar_paints_as_current()
    {
        var bar = Bar(out var card);
        Assert.Equal(-1, bar.SelectionFirst);
        Assert.Equal(0, bar.SelectionCount);
        // The turn is still running, so this last stage is the current one before anything is opened.
        Assert.True(bar.IsCurrent);

        bar.Select(1, 1);
        Assert.Equal(1, bar.SelectionFirst);
        Assert.Equal(1, bar.SelectionCount);
        Assert.True(bar.IsCurrent, "the stage whose drawer is open is the current node on the rail");

        // A merged run keeps the slot even while one of its children is the one on screen: the reader came from the run.
        bar.Select(0, 3);
        Assert.True(bar.IsCluster);
        var child = Assert.IsType<TurnStepViewModel>(bar.ClusterSteps[1]);
        bar.OpenChild(child);
        Assert.Same(child, bar.Selected);
        Assert.Equal(0, bar.SelectionFirst);
        Assert.Equal(3, bar.SelectionCount);

        bar.Close();
        Assert.Equal(-1, bar.SelectionFirst);
        Assert.Equal(0, bar.SelectionCount);

        // The node stops being the current one once nothing is running and no drawer is open: every stage keeps a node,
        // only the live one breathes.
        card.Finish(TimeSpan.FromSeconds(3), null);
        Assert.False(bar.IsCurrent, "a finished stage stops being the current node once its drawer closes");
    }

    /// <summary>
    /// A running turn re-cuts the bar on every landed step and every growing duration, so the open drawer's segment has to be
    /// found by the step it holds: the shape written down at click time stops matching as soon as the step is merged into a run,
    /// and the bar painted no current segment at all while the panel below still described one.
    /// </summary>
    [Fact]
    public void The_open_segment_stays_current_after_the_layout_merges_it_into_a_run()
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        foreach (var (id, elapsed) in new[] { ("t1", 10000), ("t2", 2), ("t3", 2), ("t4", 10000) })
        {
            var call = new ToolCall(id, "read", """{"path":"a.cs"}""");
            card.AddTool(call, At);
            card.CompleteTool(call, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddMilliseconds(elapsed));
        }

        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);
        var durations = new double[bar.Steps.Count];
        for (var index = 0; index < durations.Length; index++)
        {
            durations[index] = bar.Steps[index].Duration.TotalMilliseconds;
        }

        var slots = new TurnBarSlot[bar.Steps.Count];
        var count = TurnBarLayout.Compute(durations, new byte[bar.Steps.Count], 240, slots);
        Assert.Equal(3, count);
        Assert.Equal(1, slots[1].First);
        Assert.Equal(2, slots[1].Count);
        Assert.True(slots[1].IsCluster);

        // The reader opened step 1 while it stood alone: the recorded shape is one step in its own slot.
        bar.Select(1, 1);
        Assert.Same(bar.Steps[1], bar.Selected);
        Assert.Equal(1, bar.SelectionFirst);
        Assert.Equal(1, bar.SelectionCount);
        // Which is not the slot the bar now lays out for that step: matching the recorded shape would paint nothing.
        Assert.NotEqual(slots[1].Count, bar.SelectionCount);

        // The run that now holds that step is the open one; the neighbouring segments are not.
        Assert.True(bar.SelectionCovers(slots[1].First, slots[1].Count));
        Assert.False(bar.SelectionCovers(slots[0].First, slots[0].Count));
        Assert.False(bar.SelectionCovers(slots[2].First, slots[2].Count));
    }

    /// <summary>
    /// The tip of one segment: what ran, how long it took and how it ended on the first line, and what it was asked to do on the
    /// second. A reasoning stretch has no arguments, so its own first line stands in — an empty second line was the row with
    /// "nothing happened here" in the merged list.
    /// </summary>
    [Fact]
    public void A_segment_s_tip_keeps_the_state_and_the_duration_on_one_line()
    {
        var bar = Bar(out var card);
        var tool = Assert.IsType<TurnStepViewModel>(bar.Steps[0]);
        Assert.Equal($"#{tool.Index} read · 1.0s · {SessionStrings.TurnStatusText(TurnEndStatus.Completed)}", tool.Title);
        Assert.Equal(tool.Title, tool.Title.Split('\n')[0]);
        Assert.Contains("a.cs", tool.Detail, StringComparison.Ordinal);

        // A reasoning stretch: no arguments, so its first non-empty line is what the row and the tip show.
        card.AppendThinking("\n  first what \nsecond line", At.AddSeconds(5));
        // The answer seals the reasoning stretch, so the step the list and the tip read is a closed one.
        card.AppendText("answer", At.AddSeconds(6));
        var thinking = Assert.IsType<TurnStepViewModel>(bar.Steps[^1]);
        Assert.Equal(TurnStepKind.Thinking, thinking.Kind);
        Assert.Equal("first what", thinking.Summary);
        Assert.Equal(thinking.Summary, thinking.Detail);
        Assert.StartsWith($"#{thinking.Index} ", thinking.Title, StringComparison.Ordinal);
        Assert.Contains(SessionStrings.TurnStatusText(TurnEndStatus.Completed), thinking.Title, StringComparison.Ordinal);
    }

    /// <summary>
    /// The hover tip is anchored to the segment under the pointer, not to the bar: the anchor rectangle is that segment's own
    /// slot, so the tip opens directly above it. Anchored to the control it would sit at the bar's centre, a whole segment away
    /// from the one the reader is asking about.
    /// </summary>
    [Fact]
    public Task The_hover_tip_is_anchored_to_the_segment_under_the_pointer() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        foreach (var (name, seconds) in new[] { ("read", 2), ("grep", 2) })
        {
            var call = new ToolCall($"t{name}", name, """{"path":"src/a.cs"}""");
            card.AddTool(call, At);
            card.CompleteTool(call, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(seconds));
        }

        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);
        var window = new Window { Width = 900, Height = 240, Content = new TurnBarView { DataContext = bar, Width = 900 } };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var view = window.GetVisualDescendants().OfType<TurnDurationBar>().Single();
            var width = view.Bounds.Width;

            // The right half is the second segment: the tip's anchor starts there, not at the bar's left edge.
            var right = view.TranslatePoint(new Point(width * 0.75, 12), window);
            Assert.NotNull(right);
            window.MouseMove(right!.Value);
            SharedUi.Settle(window);
            var second = Assert.IsType<Rect>(view.TipAnchor);
            Assert.True(second.X > width * 0.4, $"the tip anchored at {second} for a pointer at {width * 0.75}");

            // Moving into the first segment moves the tip with the pointer.
            var left = view.TranslatePoint(new Point(width * 0.25, 12), window);
            Assert.NotNull(left);
            window.MouseMove(left!.Value);
            SharedUi.Settle(window);
            var first = Assert.IsType<Rect>(view.TipAnchor);
            Assert.True(first.X < width * 0.1, $"the tip anchored at {first} for a pointer at {width * 0.25}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    /// <summary>
    /// The hover tip is the same card as every ToolTip: its surface and hairline come from the app-wide sheet, because the card
    /// is added to the window's overlay layer - outside the transcript list's logical tree, where the list's own scoped sheet
    /// cannot reach it.
    /// </summary>
    [Fact]
    public Task The_hover_tip_wears_the_tooltip_card_border_and_background() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        foreach (var (name, seconds) in new[] { ("read", 2), ("grep", 2) })
        {
            var call = new ToolCall($"t{name}", name, """{"path":"src/a.cs"}""");
            card.AddTool(call, At);
            card.CompleteTool(call, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(seconds));
        }

        var list = new TranscriptListView { ItemsSource = transcript.Rows };
        var window = new Window { Width = 900, Height = 600, Content = list };
        window.Show();
        try
        {
            SharedUi.Settle(window);
            var bar = Assert.Single(list.GetVisualDescendants().OfType<TurnDurationBar>());
            var point = bar.TranslatePoint(new Point(bar.Bounds.Width * 0.25, 12), window);
            Assert.NotNull(point);
            window.MouseMove(point!.Value);
            SharedUi.Settle(window);
            Assert.NotNull(bar.TipAnchor);

            var tip = Assert.Single(window.GetVisualDescendants().OfType<Border>(), border => border.Classes.Contains("tip-card"));
            var variant = window.ActualThemeVariant;
            Assert.Equal(ResourceColor("CardBackgroundBrush", variant), (tip.Background as ISolidColorBrush)?.Color);
            Assert.Equal(ResourceColor("BorderBrush", variant), (tip.BorderBrush as ISolidColorBrush)?.Color);
            Assert.Equal(new Thickness(1), tip.BorderThickness);
            Assert.Equal(new Thickness(8, 5), tip.Padding);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static Color? ResourceColor(string key, ThemeVariant variant)
    {
        var app = Application.Current!;
        return app.TryFindResource(key, variant, out var found) ? (found as ISolidColorBrush)?.Color : null;
    }

    /// <summary>
    /// A bar that loses its hovered slot must drop the tip with it without touching the tip inside the render pass: hiding the
    /// card there invalidates layout mid-frame and Avalonia terminates the app. The hide lands after the frame, and the next
    /// slot still opens its own tip.
    /// </summary>
    [Fact]
    public Task A_bar_that_loses_the_hovered_slot_hides_the_tip_after_the_frame() => SharedUi.RunAsync(() =>
    {
        var two = Bar(out _, steps: 2);
        var view = new TurnBarView { DataContext = two, Width = 900 };
        var window = new Window { Width = 900, Height = 240, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window);
            var durationBar = view.GetVisualDescendants().OfType<TurnDurationBar>().Single();
            var right = durationBar.TranslatePoint(new Point(durationBar.Bounds.Width * 0.75, 12), window);
            Assert.NotNull(right);
            window.MouseMove(right!.Value);
            SharedUi.Settle(window);
            Assert.NotNull(durationBar.TipAnchor);

            // Rebind to a bar with one slot while the pointer is still over where the second slot was: the hovered slot is gone.
            var one = Bar(out _, steps: 1);
            view.DataContext = one;
            SharedUi.Settle(window);

            Assert.Same(one, durationBar.Bar);
            Assert.Null(durationBar.TipAnchor);

            // The remaining slot still opens its tip.
            var middle = durationBar.TranslatePoint(new Point(durationBar.Bounds.Width * 0.5, 12), window);
            Assert.NotNull(middle);
            window.MouseMove(middle!.Value);
            SharedUi.Settle(window);
            Assert.NotNull(durationBar.TipAnchor);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    /// <summary>A turn of two stages: a call, a narration, then another call - two bars in one round.</summary>
    private static (TurnBarViewModel First, TurnBarViewModel Second) TwoStages()
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        var first = new ToolCall("t1", "read", """{"path":"a.cs"}""");
        card.AddTool(first, At);
        card.CompleteTool(first, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(1));
        card.AppendText("halfway");
        var second = new ToolCall("t2", "grep", """{"pattern":"x"}""");
        card.AddTool(second, At.AddSeconds(2));
        card.CompleteTool(second, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(3));

        var bars = card.Blocks.OfType<TurnBarViewModel>().ToList();
        Assert.Equal(2, bars.Count);
        return (bars[0], bars[1]);
    }

    [Fact]
    public void Opening_a_segment_closes_the_drawer_another_segment_left_open()
    {
        var (first, second) = TwoStages();

        first.Select(0, 1);
        Assert.True(first.HasDrawer);

        second.Select(0, 1);
        Assert.True(second.HasDrawer);
        Assert.False(first.HasDrawer);

        // Closing the open one leaves nothing open, so the next click opens instead of toggling a closed drawer.
        second.Close();
        Assert.False(second.HasDrawer);
    }

    [Fact]
    public Task The_drawer_takes_forty_percent_of_the_transcript_and_its_grip_resizes_it() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        var call = new ToolCall("t1", "read", """{"path":"a.cs"}""");
        card.AddTool(call, At);
        var longResult = string.Join(Environment.NewLine, Enumerable.Range(0, 200).Select(line => "line " + line));
        card.CompleteTool(call, new ToolResult([new Forge.Abstractions.TextBlock(longResult)]), At.AddSeconds(1));
        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);
        bar.Select(0, 1);

        var view = new TurnBarView { DataContext = bar };
        var list = new ListBox { Height = 600, Items = { view } };
        var window = new Window { Width = 900, Height = 700, Content = list };
        window.Show();
        try
        {
            SharedUi.Settle(window);

            var drawer = Assert.Single(view.GetVisualDescendants().OfType<TurnBarDrawer>());
            var body = drawer.FindControl<ScrollViewer>("DrawerBody");
            Assert.NotNull(body);
            var grip = drawer.FindControl<Border>("DrawerGrip");
            Assert.NotNull(grip);

            // 40% of the 600px transcript, not the old fixed 260: the panel never takes more than the reader can spare.
            Assert.Equal(240, body!.MaxHeight, 1);
            Assert.Equal(240, body.Bounds.Height, 1);

            // Dragging the bottom grip up hands height back to the transcript; the ceiling still caps the other direction.
            var at = grip!.TranslatePoint(new Point(grip.Bounds.Width / 2, grip.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseMove(at - new Vector(0, 100));
            window.MouseUp(at - new Vector(0, 100), MouseButton.Left);
            SharedUi.Settle(window);

            Assert.Equal(140, body.Bounds.Height, 1);
            Assert.True(body.MaxHeight <= 240);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_drawer_opens_at_the_top_of_its_body_and_another_segment_starts_there_too() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        var longText = string.Join(Environment.NewLine, Enumerable.Range(0, 200).Select(line => "line " + line));
        var running = new ToolCall("t0", "read", """{"path":"a.cs"}""");
        var runningRow = card.AddTool(running, At);
        var live = new LiveToolViewModel(running, At);
        runningRow.AttachLive(live);
        live.RecordTail(longText);
        live.RefreshTail(200);
        var other = new ToolCall("t1", "read", """{"path":"b.cs"}""");
        card.AddTool(other, At);
        card.CompleteTool(other, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(2));

        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);
        bar.Select(0, 1);
        var view = new TurnBarView { DataContext = bar };
        var list = new ListBox { Height = 600, Items = { view } };
        var window = new Window { Width = 900, Height = 700, Content = list };
        window.Show();
        try
        {
            SharedUi.Settle(window);
            var drawer = Assert.Single(view.GetVisualDescendants().OfType<TurnBarDrawer>());
            var body = drawer.FindControl<ScrollViewer>("DrawerBody");
            Assert.NotNull(body);
            Assert.True(body!.Extent.Height > body.Viewport.Height, "the body is long enough to scroll");
            Assert.Equal(0, body.Offset.Y, 1);

            var bottom = Math.Max(0, body.Extent.Height - body.Viewport.Height);
            body.Offset = new Vector(0, bottom);
            SharedUi.Settle(window);
            Assert.Equal(bottom, body.Offset.Y, 1);

            // The open tool finishing refreshes the same drawer: the reader's position must survive it.
            card.CompleteTool(running, new ToolResult([new Forge.Abstractions.TextBlock(longText)]), At.AddSeconds(1));
            SharedUi.Settle(window);
            Assert.True(body.Offset.Y > bottom / 2, $"the completion scrolled the drawer to {body.Offset.Y}");

            // Another segment reuses the same drawer surface: it must start at the top of the new body, not stay at the old tail.
            bar.Select(1, 1);
            SharedUi.Settle(window);
            Assert.Same(drawer, Assert.Single(view.GetVisualDescendants().OfType<TurnBarDrawer>()));
            Assert.Equal(0, body.Offset.Y, 1);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    /// <summary>
    /// A merged run's list is a state of the drawer, not "the selection is the slot's first step": that test looks right and is
    /// wrong, because the run's first child IS that step. Opening row one therefore only re-showed the list — the first step of
    /// any merged run could not be opened at all. The row is the template's own button, so a broken binding fails here too.
    /// </summary>
    [Fact]
    public Task The_first_row_of_a_merged_run_opens_its_step() => SharedUi.RunAsync(() =>
    {
        var bar = Bar(out _, steps: 2);
        bar.Select(0, 2);
        Assert.True(bar.IsCluster);

        var view = new TurnBarView { DataContext = bar };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window);

            var rows = view.GetVisualDescendants()
                .OfType<Button>()
                .Where(button => AutomationProperties.GetAutomationId(button) == "turn-bar-cluster-row")
                .ToArray();
            Assert.Equal(2, rows.Length);
            Assert.Same(bar.ClusterSteps[0].OpenCommand, rows[0].Command);

            rows[0].Command!.Execute(rows[0].CommandParameter);
            SharedUi.Settle(window);

            // The row opened that step: the list is gone, and the drawer shows the call itself.
            Assert.False(bar.IsCluster);
            Assert.True(bar.IsSingleTool);
            Assert.Equal("t0", bar.Selected?.CallId);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Duration_bar_handles_incremental_steps_selection_and_theme_switch() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        var read = new ToolCall("t1", "read", """{"path":"a.cs"}""");
        card.AddTool(read, At);
        card.CompleteTool(read, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(2));

        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);
        var view = new TurnBarView { DataContext = bar, Width = 720 };
        var window = new Window { Width = 760, Height = 200, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
        window.Show();
        try
        {
            SharedUi.Settle(window);

            // Add another closed step while already rendered, select a slot, and toggle Light theme:
            // shared brush/label caches must re-render cleanly without throwing or keeping stale state.
            var bash = new ToolCall("t2", "bash", """{"command":"ls"}""");
            card.AddTool(bash, At.AddSeconds(2));
            card.CompleteTool(bash, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(5));
            bar.Select(1, 1);
            SharedUi.Settle(window);

            Assert.Same(bash.Id, bar.Selected?.CallId);
            Assert.Equal(2, bar.StepCount);

            window.RequestedThemeVariant = ThemeVariant.Light;
            SharedUi.Settle(window);

            var durationBar = view.GetVisualDescendants().OfType<TurnDurationBar>().Single();
            Assert.Same(bar, durationBar.Bar);
            Assert.Equal(ThemeVariant.Light, durationBar.ActualThemeVariant);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_active_drawer_indicator_tracks_the_open_segment_and_clears_on_close() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        ReadOnlySpan<string> names = ["read", "grep"];
        foreach (var name in names)
        {
            var call = new ToolCall($"t{name}", name, """{"path":"a.cs"}""");
            card.AddTool(call, At);
            card.CompleteTool(call, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(2));
        }

        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);
        var view = new TurnBarView { DataContext = bar, Width = 900 };
        var window = new Window { Width = 900, Height = 240, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window);
            var durationBar = view.GetVisualDescendants().OfType<TurnDurationBar>().Single();
            Assert.Null(durationBar.ActiveIndicatorX);

            var scale = window.RenderScaling;
            var usableWidth = durationBar.Bounds.Width - 1;
            var slotWidth = (usableWidth - TurnBarLayout.Gap) / 2;
            static double Snap(double value, double s) => Math.Round(value * s) / s;

            // Segments are drawn inside a half-pixel inset on both ends, so no segment's stroke lands on the bar's clip edge.
            const double HalfInset = 0.5;
            var expectedFirst = Snap(HalfInset + (Snap(slotWidth, scale) / 2), scale);
            bar.Select(0, 1);
            SharedUi.Settle(window);
            Assert.Equal(expectedFirst, Assert.IsType<double>(durationBar.ActiveIndicatorX), 3);

            var secondLeft = HalfInset + Snap(slotWidth + TurnBarLayout.Gap, scale);
            var secondRight = HalfInset + Snap(usableWidth, scale);
            var expectedSecond = Snap(secondLeft + ((secondRight - secondLeft) / 2), scale);
            bar.Select(1, 1);
            SharedUi.Settle(window);
            Assert.Equal(expectedSecond, Assert.IsType<double>(durationBar.ActiveIndicatorX), 3);

            bar.Close();
            SharedUi.Settle(window);
            Assert.Null(durationBar.ActiveIndicatorX);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_stationary_pointer_re_resolves_its_hover_tip_when_the_bar_re_cuts() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        var read = new ToolCall("t1", "read", """{"path":"a.cs"}""");
        card.AddTool(read, At);
        card.CompleteTool(read, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(2));

        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);
        var view = new TurnBarView { DataContext = bar, Width = 900 };
        var window = new Window { Width = 900, Height = 240, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window);
            var durationBar = view.GetVisualDescendants().OfType<TurnDurationBar>().Single();
            var usableWidth = durationBar.Bounds.Width - 1;
            var pointer = durationBar.TranslatePoint(new Point(usableWidth * 0.75, 12), window);
            Assert.NotNull(pointer);

            window.MouseMove(pointer!.Value);
            SharedUi.Settle(window);
            var before = Assert.IsType<Rect>(durationBar.TipAnchor);
            // The one segment starts and ends half a pixel inside the bar: flush boxes had their outer stroke cut by the clip.
            Assert.Equal(0.5, before.X, 3);
            Assert.Equal(usableWidth, before.Width, 3);
            Assert.Equal(durationBar.Bounds.Width - 0.5, before.Right, 3);

            // Adding a second equal-length step while the pointer stays at 75% moves that point from "read" onto "grep".
            var grep = new ToolCall("t2", "grep", """{"pattern":"x"}""");
            card.AddTool(grep, At.AddSeconds(2));
            card.CompleteTool(grep, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(4));
            SharedUi.Settle(window);

            var expectedSecondLeft = 0.5 + ((usableWidth - TurnBarLayout.Gap) / 2) + TurnBarLayout.Gap;
            var after = Assert.IsType<Rect>(durationBar.TipAnchor);
            Assert.Equal(expectedSecondLeft, after.X, 3);
            var tip = Assert.Single(window.GetVisualDescendants().OfType<Border>(), border => border.Classes.Contains("tip-card"));
            var text = Assert.IsType<Avalonia.Controls.TextBlock>(tip.Child);
            Assert.Contains("grep", text.Text, StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });
}
