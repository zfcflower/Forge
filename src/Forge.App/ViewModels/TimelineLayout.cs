namespace Forge.App.ViewModels;

/// <summary>
/// Which parts of the axis one transcript row draws: the node itself (if it has one), the line from the row's top to the
/// node, and the line from the node to the row's bottom.
/// </summary>
internal readonly record struct TimelineRowLayout(bool ShowNode, bool ShowTopLine, bool ShowBottomLine);

/// <summary>
/// The pure geometry of the timeline, in one place and independent of the visual tree. A row only has to know its place
/// inside its own round: the axis therefore starts at the round's first node, runs unbroken through every row, and ends on the
/// round's closing node. No other round can move it, and no row has to guess whether a node exists above or below it. The list
/// hosts a long round as several segments, so a row's place is its index in its segment plus whether the round goes on above
/// or below that segment.
/// </summary>
internal static class TimelineLayout
{
    /// <summary>
    /// One row of a round, at <paramref name="index"/> of its segment's <paramref name="count"/> rows; the round goes on
    /// above the segment when <paramref name="continuesAbove"/> and below it when <paramref name="continuesBelow"/>.
    /// </summary>
    public static TimelineRowLayout Row(int index, int count, bool continuesAbove, bool continuesBelow) =>
        new(true, index > 0 || continuesAbove, index < count - 1 || continuesBelow);
}
