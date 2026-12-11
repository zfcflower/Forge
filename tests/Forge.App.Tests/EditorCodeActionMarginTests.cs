using Avalonia;
using AvaloniaEdit;
using Forge.App.Editing;
using Xunit;
using EditorDocument = AvaloniaEdit.Document.TextDocument;

namespace Forge.App.Tests;

/// <summary>
/// The code-action bulb is an 18 px strip in the left margin (forge-app-editor, 关键决策「文件预览与编辑器」). It keeps that
/// width while the bulb appears and disappears — a strip that re-measured itself shifted the whole text sideways whenever
/// the caret moved onto a line with actions — and carries the hand cue, because the strip itself is the click target.
/// </summary>
[Collection("forge-app-ui")]
public sealed class EditorCodeActionMarginTests
{
    [Fact]
    public Task Bulb_keeps_the_text_still_and_shows_a_hand_cursor_only_while_it_has_actions() => SharedUi.RunAsync(() =>
    {
        var margin = new EditorCodeActionMargin(new TextEditor { Document = new EditorDocument("line1\nline2\n") });
        var available = new Size(double.PositiveInfinity, double.PositiveInfinity);

        margin.SetActions(false);
        margin.Measure(available);
        Assert.Equal(18d, margin.DesiredSize.Width);
        Assert.Same(EditorCodeActionMargin.ArrowCursor, margin.Cursor);

        // The bulb appearing may not re-measure the strip: that is what shifted the text sideways.
        margin.SetActions(true);
        margin.Measure(available);
        Assert.Equal(18d, margin.DesiredSize.Width);
        Assert.Same(EditorCodeActionMargin.HandCursor, margin.Cursor);

        return Task.CompletedTask;
    });
}
