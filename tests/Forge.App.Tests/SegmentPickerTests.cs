using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The capsule the appearance page's theme switch and the add-project dialog's mode choice share. Its clicks are covered
/// through the appearance page (a click there has to reach the preference); what only this control can get wrong is a new
/// label list: the labels are rebuilt in the current language, and the chosen segment has to stay chosen, or a language
/// switch would leave the theme switch looking like nothing is selected.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SegmentPickerTests
{
    private static readonly string[] SegmentContents = ["System", "Light", "Dark"];
    private static readonly int[] FirstSelected = [1];
    private static readonly int[] ThirdSelected = [2];

    [Fact]
    public Task The_choice_survives_a_new_label_list() => SharedUi.RunAsync(() =>
    {
        var picker = new SegmentPicker { Labels = ["系统", "浅色", "深色"] };
        var window = new Window { Width = 400, Height = 120, Content = picker };
        window.Show();
        SharedUi.Settle(window);

        var segments = Segments(picker);
        segments[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        SharedUi.Settle(window);
        Assert.Equal(1, picker.SelectedIndex);

        // The same three segments in another language: new labels, same choice, and the fill still on the middle one.
        picker.Labels = ["System", "Light", "Dark"];
        SharedUi.Settle(window);

        var rebuilt = Segments(picker);
        Assert.Equal(SegmentContents, rebuilt.Select(segment => segment.Content));
        Assert.Equal(1, picker.SelectedIndex);
        Assert.Equal(FirstSelected, Enumerable.Range(0, rebuilt.Length).Where(index => rebuilt[index].Classes.Contains("selected")).ToArray());

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>
    /// The filled capsule shares the caller's width: the model picker holds two to seven reasoning steps in a panel narrower
    /// than seven label-width segments, so equal star columns are what keeps every segment hit-target-sized. A rebuild that fell
    /// back to label widths would still draw every step, just unnavigable, which no click test would catch.
    /// </summary>
    [Fact]
    public Task The_filled_capsule_gives_every_segment_the_same_width() => SharedUi.RunAsync(() =>
    {
        var picker = new SegmentPicker { Labels = ["Off", "Low", "Medium", "High"], Stretch = true, SelectedIndex = 2 };
        var window = new Window { Width = 400, Height = 120, Content = picker };
        window.Show();
        SharedUi.Settle(window);

        var segments = Segments(picker);
        Assert.Equal(4, segments.Length);
        // One pixel of the 396 is left over after the three 1 px gaps, so the star columns land within a pixel of each other.
        Assert.All(segments, segment => Assert.True(
            Math.Abs(segment.Bounds.Width - segments[0].Bounds.Width) <= 1.5,
            $"segment '{segment.Content}' is {segment.Bounds.Width} wide, the first is {segments[0].Bounds.Width}"));
        // Wider than the label alone: "Off" at 13 px is about 22 px, so a label-sized segment would be far under this.
        Assert.True(segments[0].Bounds.Width > 80, $"a filled segment is {segments[0].Bounds.Width} wide");
        Assert.Equal(ThirdSelected, Enumerable.Range(0, segments.Length).Where(index => segments[index].Classes.Contains("selected")).ToArray());

        segments[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        SharedUi.Settle(window);
        Assert.Equal(3, picker.SelectedIndex);

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>The segments the capsule drew, left to right.</summary>
    private static Button[] Segments(SegmentPicker picker) =>
        picker.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("capsule-segment")).ToArray();
}
