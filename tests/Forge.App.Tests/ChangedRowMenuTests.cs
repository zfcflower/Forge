using Avalonia.Automation;
using Avalonia.Controls;
using Forge.App.Git;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The 已改动 tree's row menu and its double click: what a row offers besides being clicked. A file row can be opened as a file
/// (in a tab of its own) and have its path copied; a folder row cannot be opened as a file. The dock's writes appear only where
/// they would act on something, which is the uncommitted scope of a session that may write.
/// </summary>
public sealed class ChangedRowMenuTests
{
    private static FileDiffViewModel File(string path) =>
        new(new FileDiff(path, path, FileDiffStatus.Modified, false, []));

    private static ChangedFileTree Tree(params string[] paths)
    {
        var tree = new ChangedFileTree(_ => { });
        tree.Replace([.. paths.Select(path => File(path))]);
        return tree;
    }

    private static ChangedTreeNodeViewModel Row(ChangedFileTree tree, string name) => tree.Rows.Single(row => row.Name == name);

    private static List<Control> Build(ChangedTreeNodeViewModel row, ChangedFileTree tree, GitSyncViewModel? git = null, bool canPick = true) =>
        ChangedRowMenu.Build(
            row,
            canPick,
            canPickByViewed: true,
            git,
            tree,
            key => Loc.Instance[key],
            copyText: _ => { },
            openInNewTab: _ => { });

    private static GitSyncViewModel NewSync() => new(
        new GitCli(),
        new GitPanelSettings(() => GitPullStrategy.FastForwardOnly, () => TimeSpan.FromSeconds(30)));

    private static string[] Ids(IEnumerable<Control> items) =>
        [.. items.OfType<MenuItem>().Select(item => AutomationProperties.GetAutomationId(item)).OfType<string>()];

    // forge-app-ui/R8
    [Fact]
    public void A_file_row_can_be_opened_as_a_file_or_have_its_path_copied()
    {
        var tree = Tree("src/a.cs");
        var items = Build(Row(tree, "a.cs"), tree);

        Assert.Equal([ChangedRowMenu.OpenInNewTabId, ChangedRowMenu.CopyRelativePathId], Ids(items));
        Assert.All(items.OfType<MenuItem>(), item => Assert.True(item.IsVisible));
        Assert.All(items.OfType<MenuItem>(), item => Assert.Equal(Loc.Instance[AutomationProperties.GetAutomationId(item) == ChangedRowMenu.OpenInNewTabId
            ? InspectorStrings.Keys.FilesOpenInNewTab
            : InspectorStrings.Keys.FilesCopyRelativePath], item.Header));
    }

    // forge-app-ui/R8
    [Fact]
    public void A_folder_row_cannot_be_opened_as_a_file()
    {
        var tree = Tree("src/a.cs");
        var items = Build(Row(tree, "src"), tree);

        Assert.Equal([ChangedRowMenu.OpenInNewTabId, ChangedRowMenu.CopyRelativePathId], Ids(items));
        Assert.False(items.OfType<MenuItem>().Single(item => AutomationProperties.GetAutomationId(item) == ChangedRowMenu.OpenInNewTabId).IsVisible);
    }

    // forge-app-ui/R8
    [Fact]
    public void The_dock_writes_are_only_in_the_menu_where_they_can_act()
    {
        var tree = Tree("src/a.cs");
        var row = Row(tree, "a.cs");
        using var sync = NewSync();

        // No dock at all (an agent session's page hides it): the row keeps its own two verbs and gains nothing else.
        Assert.Equal([ChangedRowMenu.OpenInNewTabId, ChangedRowMenu.CopyRelativePathId], Ids(Build(row, tree)));

        // A dock that cannot act on a pick - another scope, or a session that may not write: same two verbs, and the writes
        // are absent rather than present-and-disabled, because there is nothing they could ever act on here.
        Assert.Equal([ChangedRowMenu.OpenInNewTabId, ChangedRowMenu.CopyRelativePathId], Ids(Build(row, tree, sync, canPick: false)));

        // Where the writes can act they are all there, after the row's own verbs.
        Assert.Equal(
            [
                ChangedRowMenu.OpenInNewTabId, ChangedRowMenu.CopyRelativePathId,
                ChangedRowMenu.PickViewedId, ChangedRowMenu.PickUnviewedId,
                ChangedRowMenu.CommitId, ChangedRowMenu.StashId, ChangedRowMenu.DiscardId,
            ],
            Ids(Build(row, tree, sync)));
    }

    // forge-app-ui/R8
    [Fact]
    public void Opening_a_file_row_as_a_file_hands_over_its_path_and_a_folder_does_nothing()
    {
        var opened = new List<string>();
        using var panel = new FilesPanelViewModel(
            new GitCli(),
            _ => { },
            opened.Add,
            _ => { },
            lineCountsFactory: null);
        var tree = Tree("src/a.cs");

        panel.OpenChangedInNewTab(Row(tree, "a.cs"));
        panel.OpenChangedInNewTab(Row(tree, "src"));

        Assert.Equal(["src/a.cs"], opened);
    }
}
