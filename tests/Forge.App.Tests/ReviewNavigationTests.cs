using Forge.App.Changes;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Review navigation's one mapping rule (forge-app-editor「评审面板」): a review line is a number on one side of the diff, and
/// the diff's row map turns it into the document line showing that row - context and added rows on the worktree side, context
/// and removed rows on the base side. A line the diff does not show or an unknown file maps to nothing, so the caller falls
/// back to the file header.
/// </summary>
public sealed class ReviewNavigationTests
{
    /// <summary>One hunk: a context line, a removed line and an added line, so both sides point at line 11.</summary>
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

    private static DiffRowMap Map() =>
        DiffDocumentBuilder.Build([new DiffFileSpec(OneChange(), Collapsed: false, Embed: false, FullContext: true)], split: false).Primary.Map;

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

    [Fact]
    public void A_worktree_line_maps_to_the_added_row_and_a_base_line_to_the_removed_row()
    {
        var map = Map();

        Assert.True(map.TryFindSideLine(0, 11, baseSide: false, out var newSide));
        Assert.Equal(LineOf(map, DiffRowKind.Added), newSide);
        Assert.True(map.TryFindSideLine(0, 11, baseSide: true, out var baseSide));
        Assert.Equal(LineOf(map, DiffRowKind.Removed), baseSide);
    }

    [Fact]
    public void A_context_line_maps_on_both_sides_and_a_missing_line_or_file_maps_to_nothing()
    {
        var map = Map();

        Assert.True(map.TryFindSideLine(0, 10, baseSide: false, out var newContext));
        Assert.Equal(LineOf(map, DiffRowKind.Context), newContext);
        Assert.True(map.TryFindSideLine(0, 10, baseSide: true, out var baseContext));
        Assert.Equal(LineOf(map, DiffRowKind.Context), baseContext);

        Assert.False(map.TryFindSideLine(0, 99, baseSide: false, out _));
        Assert.False(map.TryFindSideLine(3, 11, baseSide: false, out _));
    }
}
