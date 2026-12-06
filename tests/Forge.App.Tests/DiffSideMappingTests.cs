using Forge.App.Changes;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The two sides of a diff are two coordinate systems over one document, and a review comment names a line in exactly one of
/// them. These cases pin the mapping that decides which lines a selection covers: the new side counts context and added rows,
/// the old side context and removed ones, and a span that crosses a hunk boundary or a file is not one comment.
/// </summary>
public sealed class DiffSideMappingTests
{
    /// <summary>One hunk: a context line, a removed one and an added one, so both sides have something to point at.</summary>
    private static FileDiff OneChange() => new(
        "src/A.cs",
        "src/A.cs",
        FileDiffStatus.Modified,
        IsBinary: false,
        [
            new DiffHunk(
                10,
                2,
                10,
                2,
                [
                    new DiffLine(DiffLineKind.Context, 10, 10, "context"),
                    new DiffLine(DiffLineKind.Removed, 11, 0, "gone"),
                    new DiffLine(DiffLineKind.Added, 0, 11, "new"),
                ]),
        ]);

    private static DiffRowMap Map(bool split)
    {
        var result = DiffDocumentBuilder.Build([new DiffFileSpec(OneChange(), Collapsed: false, Embed: false, FullContext: true)], split);
        return result.Primary.Map;
    }

    /// <summary>The document line of the only row with that kind, which is what a person selects.</summary>
    private static int LineOf(DiffRowMap map, DiffRowKind kind)
    {
        for (var line = 1; line <= map.Count; line++)
        {
            if (map.ForLine(line).Kind == kind)
            {
                return line;
            }
        }

        throw new InvalidOperationException("no row of kind " + kind);
    }

    // forge-app — the new side counts context and added rows: a selection over the added line maps to its new-side number.
    [Fact]
    public void The_new_side_maps_a_selection_to_the_added_lines()
    {
        var map = Map(split: false);

        Assert.True(map.TryMapRange(LineOf(map, DiffRowKind.Added), LineOf(map, DiffRowKind.Added), out var range));
        Assert.Equal(0, range.File);
        Assert.Equal(11, range.NewStart);
        Assert.Equal(11, range.NewEnd);
    }

    // forge-app — the old side is the same rule over the removed and context rows, which is what a base comment names.
    [Fact]
    public void The_old_side_maps_a_selection_to_the_removed_lines()
    {
        var map = Map(split: false);

        Assert.True(map.TryMapBaseRange(LineOf(map, DiffRowKind.Removed), LineOf(map, DiffRowKind.Removed), out var range));
        Assert.Equal(11, range.NewStart);
        Assert.Equal(11, range.NewEnd);

        // The same document line is not a position on the other side: an added line carries no old-side number.
        Assert.False(map.TryMapBaseRange(LineOf(map, DiffRowKind.Added), LineOf(map, DiffRowKind.Added), out _));
        Assert.False(map.TryMapRange(LineOf(map, DiffRowKind.Removed), LineOf(map, DiffRowKind.Removed), out _));
    }

    // forge-app — a selection that spans the change covers both sides: it starts on the removed line and ends on the added one.
    [Fact]
    public void A_selection_over_the_whole_change_maps_on_both_sides()
    {
        var map = Map(split: false);
        var removed = LineOf(map, DiffRowKind.Removed);
        var added = LineOf(map, DiffRowKind.Added);

        Assert.True(map.TryMapBaseRange(removed, added, out var oldSide));
        Assert.Equal(11, oldSide.NewStart);
        Assert.Equal(11, oldSide.NewEnd);

        Assert.True(map.TryMapRange(removed, added, out var newSide));
        Assert.Equal(11, newSide.NewStart);
        Assert.Equal(11, newSide.NewEnd);
    }

    // forge-app — a selection that holds no line of that side is not a comment on it, and one outside the document is refused.
    [Fact]
    public void A_selection_with_nothing_of_that_side_is_refused()
    {
        var map = Map(split: false);
        var header = 1;

        Assert.False(map.TryMapRange(header, header, out _));
        Assert.False(map.TryMapBaseRange(header, header, out _));
        Assert.False(map.TryMapRange(0, 1, out _));
        Assert.False(map.TryMapRange(2, 1, out _));
        Assert.False(map.TryMapRange(1, map.Count + 1, out _));
    }
}
