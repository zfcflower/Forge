using Forge.App.ViewModels;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What the 已改动 tree lets the user pick as the scope of the dock's commit, stash and discard: a plain click never leaves a
/// pick behind, Ctrl+click toggles, Shift+click takes the rows between the anchor and the row, and a folder stands for its files.
/// </summary>
public sealed class ChangedFilePickTests
{
    private static FileDiffViewModel File(string path, FileDiffStatus status = FileDiffStatus.Modified, int added = 0, int removed = 0) =>
        new(new FileDiff(
            path,
            path,
            status,
            false,
            added + removed == 0
                ? []
                : [new DiffHunk(1, 0, 1, added + removed, [.. Enumerable.Repeat(new DiffLine(DiffLineKind.Added, 0, 1, "x"), added), .. Enumerable.Repeat(new DiffLine(DiffLineKind.Removed, 1, 0, "y"), removed)])]));

    private static ChangedFileTree Tree(params string[] paths)
    {
        var tree = new ChangedFileTree(_ => { });
        tree.Replace([.. paths.Select(path => File(path))]);
        return tree;
    }

    private static ChangedTreeNodeViewModel Row(ChangedFileTree tree, string name) => tree.Rows.Single(row => row.Name == name);

    [Fact]
    public void Ctrl_click_toggles_one_file_and_a_plain_click_on_a_file_ends_the_pick()
    {
        var tree = Tree("src/a.cs", "src/b.cs", "docs/c.md");

        tree.Toggle(Row(tree, "a.cs"));
        tree.Toggle(Row(tree, "c.md"));
        Assert.Equal(["docs/c.md", "src/a.cs"], tree.Picked.Order());
        Assert.True(Row(tree, "a.cs").IsPicked);
        Assert.False(Row(tree, "b.cs").IsPicked);

        tree.Toggle(Row(tree, "a.cs"));
        Assert.Equal(["docs/c.md"], tree.Picked);

        tree.Click(Row(tree, "b.cs"));
        Assert.Empty(tree.Picked);
    }

    [Fact]
    public void Shift_click_picks_every_file_between_the_anchor_and_the_row()
    {
        var tree = Tree("a.cs", "b.cs", "c.cs", "d.cs");

        tree.Click(Row(tree, "b.cs"));
        tree.Extend(Row(tree, "d.cs"));

        Assert.Equal(["b.cs", "c.cs", "d.cs"], tree.Picked.Order());
        tree.Extend(Row(tree, "a.cs"));
        Assert.Equal(["a.cs", "b.cs"], tree.Picked.Order());
    }

    [Fact]
    public void A_folder_stands_for_all_its_files_at_any_depth()
    {
        var tree = Tree("src/x/a.cs", "src/x/b.cs", "src/y.cs", "top.cs");
        var src = Row(tree, "src");

        tree.Toggle(src);
        Assert.Equal(["src/x/a.cs", "src/x/b.cs", "src/y.cs"], tree.Picked.Order());
        Assert.True(src.IsPicked);
        Assert.False(Row(tree, "top.cs").IsPicked);

        tree.Toggle(src);
        Assert.Empty(tree.Picked);
    }

    [Fact]
    public void A_right_click_outside_the_pick_makes_that_row_the_pick_and_inside_it_keeps_it()
    {
        var tree = Tree("a.cs", "b.cs", "c.cs");
        tree.Toggle(Row(tree, "a.cs"));
        tree.Toggle(Row(tree, "b.cs"));

        tree.EnsurePicked(Row(tree, "a.cs"));
        Assert.Equal(["a.cs", "b.cs"], tree.Picked.Order());

        tree.EnsurePicked(Row(tree, "c.cs"));
        Assert.Equal(["c.cs"], tree.Picked);
    }

    [Fact]
    public void A_pick_drops_files_that_left_the_change_set_and_everything_when_picking_is_not_allowed()
    {
        var tree = Tree("a.cs", "b.cs");
        tree.Toggle(Row(tree, "a.cs"));
        tree.Toggle(Row(tree, "b.cs"));

        tree.Replace([File("b.cs")]);
        tree.Prune(allowed: true);
        Assert.Equal(["b.cs"], tree.Picked);

        tree.Prune(allowed: false);
        Assert.Empty(tree.Picked);
    }

    [Fact]
    public void A_new_file_reads_A_even_when_git_does_not_track_it_yet_and_a_deleted_one_D()
    {
        var tree = new ChangedFileTree(_ => { });
        tree.Replace([File("new.txt", FileDiffStatus.Added), File("gone.txt", FileDiffStatus.Deleted), File("edit.txt")]);

        Assert.Equal("A", Row(tree, "new.txt").StatusLetter);
        Assert.True(Row(tree, "new.txt").IsStatusAdded);
        Assert.Equal("D", Row(tree, "gone.txt").StatusLetter);
        Assert.True(Row(tree, "gone.txt").IsStatusDeleted);
        Assert.Equal("M", Row(tree, "edit.txt").StatusLetter);
        Assert.True(Row(tree, "edit.txt").IsStatusModified);
    }

    [Fact]
    public void Picking_viewed_files_takes_exactly_the_files_marked_viewed_and_the_other_way_round()
    {
        var seen = File("seen.cs");
        var fresh = File("fresh.cs");
        var also = File("docs/also.md");
        seen.IsViewed = true;
        also.IsViewed = true;
        var tree = new ChangedFileTree(_ => { });
        tree.Replace([seen, fresh, also]);

        Assert.Equal(2, tree.CountViewed(viewed: true));
        Assert.Equal(1, tree.CountViewed(viewed: false));

        tree.PickViewed(viewed: true);
        Assert.Equal(["docs/also.md", "seen.cs"], tree.Picked.Order());

        tree.PickViewed(viewed: false);
        Assert.Equal(["fresh.cs"], tree.Picked);
    }
}
