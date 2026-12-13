using Forge.App.ViewModels;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a row of the 已改动 tree says and when the folders above a file open. Both rules exist to keep the tree from telling the
/// reader something it does not know: a folded folder states the size of what it hides (and stops once it is open), and only an
/// explicit reveal opens the way to a file - a refresh re-marks the same file many times a minute and must leave the folders the
/// reader folded folded.
/// </summary>
public sealed class ChangedFileTreeRowTests
{
    private static FileDiffViewModel File(string path, int added = 0, int removed = 0) =>
        new(new FileDiff(
            path,
            path,
            FileDiffStatus.Modified,
            false,
            added + removed == 0
                ? []
                : [new DiffHunk(1, 0, 1, added + removed, [.. Enumerable.Repeat(new DiffLine(DiffLineKind.Added, 0, 1, "x"), added), .. Enumerable.Repeat(new DiffLine(DiffLineKind.Removed, 1, 0, "y"), removed)])]));

    private static ChangedFileTree Tree(params FileDiffViewModel[] files)
    {
        var tree = new ChangedFileTree(_ => { });
        tree.Replace(files);
        return tree;
    }

    private static ChangedTreeNodeViewModel Row(ChangedFileTree tree, string name) => tree.Rows.Single(row => row.Name == name);

    // forge-app-ui/R7
    [Fact]
    public void A_folded_folder_states_the_totals_of_what_it_hides_and_stops_once_it_is_open()
    {
        var tree = Tree(File("src/x/a.cs", added: 3, removed: 1), File("src/x/b.cs", added: 2), File("src/y.cs", removed: 4));

        // A file row keeps its own counts and never wears the folder's totals.
        Assert.False(Row(tree, "y.cs").ShowsAggregate);
        Assert.False(Row(tree, "y.cs").IsDirectory);

        tree.SetAllExpanded(false);
        var src = Row(tree, "src");

        Assert.True(src.ShowsAggregate);
        Assert.Equal(5, src.AggregateAdded);
        Assert.Equal(5, src.AggregateRemoved);
        Assert.Equal("+5", src.AggregateAddedText);
        Assert.Equal("−5", src.AggregateRemovedText);

        src.IsExpanded = true;
        Assert.False(src.ShowsAggregate);
        src.IsExpanded = false;
        Assert.True(src.ShowsAggregate);
    }

    // forge-app-ui/R7
    [Fact]
    public void A_folder_states_its_totals_at_any_depth_not_just_its_own_files()
    {
        var tree = Tree(File("src/x/a.cs", added: 1), File("src/b.cs", added: 2), File("docs/c.md", added: 40));

        Assert.Equal(3, Row(tree, "src").AggregateAdded);
        Assert.Equal(40, Row(tree, "docs").AggregateAdded);
    }

    // forge-app-ui/R7
    [Fact]
    public void A_reveal_opens_the_folders_on_the_way_to_the_file()
    {
        var files = new[] { File("src/x/a.cs"), File("src/x/b.cs") };
        var tree = Tree(files);
        tree.SetAllExpanded(false);
        Assert.DoesNotContain(tree.Rows, row => !row.IsDirectory);

        var revealed = tree.Reveal(files[1]);

        Assert.Same(files[1], revealed?.File);
        // The whole way down is open, so the row is in the flat list the view scrolls.
        Assert.Contains(tree.Rows, row => ReferenceEquals(row.File, files[1]));
        Assert.All(tree.Rows.Where(row => row.IsDirectory), row => Assert.True(row.IsExpanded));
    }

    // forge-app-ui/R7
    [Fact]
    public void Marking_the_shown_file_again_never_reopens_what_the_reader_folded()
    {
        var files = new[] { File("src/x/a.cs"), File("src/y/b.cs") };
        var tree = Tree(files);
        tree.SetAllExpanded(false);

        // What every rebuild does: the same file is still the shown one, and nothing about it asks for a reveal.
        tree.SetSelected(files[0]);

        Assert.DoesNotContain(tree.Rows, row => !row.IsDirectory);
        Assert.False(Row(tree, "src").IsExpanded);
        Assert.Null(tree.Reveal(File("gone.cs")));
    }
}
