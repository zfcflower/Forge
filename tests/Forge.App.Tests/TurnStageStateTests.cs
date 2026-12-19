using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a stage header prints once the turn has moved on. The live line - "正在处理下一步…" while the model is thinking - and
/// the current node belong to the stage the turn is on, so the stage it left behind must drop both the moment the next one
/// opens: a finished stage that keeps them reads as if the turn were still working there.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TurnStageStateTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public Task A_stage_the_turn_moved_past_drops_the_live_line_and_the_current_node() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        var first = new ToolCall("t1", "read", """{"path":"a.cs"}""");
        card.AddTool(first, At);
        card.CompleteTool(first, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), At.AddSeconds(1));

        var stage1 = Assert.IsType<TurnBarViewModel>(card.LastBar);
        var view = new TurnBarView { DataContext = stage1 };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window);

            // Nothing is in flight and the model is thinking: the live line is on the only stage the turn has.
            Assert.True(stage1.IsCurrent);
            Assert.Contains(VisibleTexts(view), text => text == SessionStrings.TurnWorking);

            // A narration block and the next call open a second stage, which takes the live line over. Both of the stage's
            // bindings move because it says so, not by luck: the node class and the live line are only re-read on a change.
            var moved = new List<string>();
            stage1.PropertyChanged += (_, e) => moved.Add(e.PropertyName ?? string.Empty);
            card.AppendText("下一阶段", At.AddSeconds(2));
            card.AddTool(new ToolCall("t2", "read", """{"path":"b.cs"}"""), At.AddSeconds(3));
            SharedUi.Settle(window);

            var stage2 = Assert.IsType<TurnBarViewModel>(card.LastBar);
            Assert.NotSame(stage1, stage2);
            Assert.True(stage2.IsCurrent);
            Assert.Contains(nameof(TurnBarViewModel.IsCurrent), moved);
            Assert.Contains(nameof(TurnBarViewModel.LiveText), moved);
            Assert.False(stage1.IsCurrent);
            Assert.False(stage1.HasLiveText);
            Assert.Equal(string.Empty, stage1.LiveText);
            Assert.DoesNotContain(VisibleTexts(view), text => text == SessionStrings.TurnWorking);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    /// <summary>What the bar actually shows: text blocks a hidden section does not count, since IsVisible keeps them mounted.</summary>
    private static List<string> VisibleTexts(Visual view) =>
        [.. view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Where(static text => text.IsEffectivelyVisible).Select(static text => text.Text ?? string.Empty)];
}
