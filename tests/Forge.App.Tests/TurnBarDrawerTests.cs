using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.HostClient;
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

    // forge-app-sessions/R21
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

    // forge-app-sessions/R21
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

    // forge-app-sessions/R21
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

    // forge-app-sessions/R21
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

    /// <summary>
    /// A merged run's list is a state of the drawer, not "the selection is the slot's first step": that test looks right and is
    /// wrong, because the run's first child IS that step. Opening row one therefore only re-showed the list — the first step of
    /// any merged run could not be opened at all. The row is the template's own button, so a broken binding fails here too.
    /// </summary>
    // forge-app-sessions/R21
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
}
