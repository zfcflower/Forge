using Avalonia.Automation;
using Avalonia.Controls;
using Forge.App.Git;
using Forge.App.Localization;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The context menu of a row of the 已改动 tree, in one place and built on every open: the row it was opened on decides which
/// verbs exist (a folder cannot be opened in an editor), and the dock's writes appear only where they would act on something -
/// the uncommitted scope of a session that may write.
/// </summary>
/// <remarks>
/// The first group is the row's own: <c>forge-app-ui/R8</c>. 「评审」 is not one of them - a plain click already opens the
/// changes document on the row, so a menu item with the same outcome would be a second name for the same gesture. What a click
/// cannot do is open the file itself, or hand its path to something outside Forge.
/// </remarks>
internal static class ChangedRowMenu
{
    /// <summary>Ids the items carry; they are the automation handles of the menu and the tests' way in.</summary>
    public const string OpenInNewTabId = "changed-menu-open-new-tab";

    public const string CopyRelativePathId = "changed-menu-copy-relative-path";

    public const string PickViewedId = "changed-menu-pick-viewed";

    public const string PickUnviewedId = "changed-menu-pick-unviewed";

    public const string CommitId = "changed-menu-commit";

    public const string StashId = "changed-menu-stash";

    public const string DiscardId = "changed-menu-discard";

    public static List<Control> Build(
        ChangedTreeNodeViewModel row,
        bool canPick,
        bool canPickByViewed,
        GitSyncViewModel? git,
        ChangedFileTree tree,
        Func<string, string> text,
        Action<string> copyText,
        Action<ChangedTreeNodeViewModel> openInNewTab)
    {
        ArgumentNullException.ThrowIfNull(row);

        var items = new List<Control>
        {
            Item(OpenInNewTabId, text(InspectorStrings.Keys.FilesOpenInNewTab), isVisible: row.File is not null, click: () => openInNewTab(row)),
            Item(CopyRelativePathId, text(InspectorStrings.Keys.FilesCopyRelativePath), click: () => copyText(row.Path)),
        };

        if (git is null || !canPick)
        {
            return items;
        }

        items.Add(new Separator());
        items.Add(Item(
            PickViewedId,
            text(GitStrings.Keys.GitDockPickViewed),
            isEnabled: canPickByViewed && tree.CountViewed(viewed: true) > 0,
            click: () => tree.PickViewed(viewed: true)));
        items.Add(Item(
            PickUnviewedId,
            text(GitStrings.Keys.GitDockPickUnviewed),
            isEnabled: canPickByViewed && tree.CountViewed(viewed: false) > 0,
            click: () => tree.PickViewed(viewed: false)));
        items.Add(new Separator());

        // The write verbs name their scope while it is partial: the menu acts on the pick, which may be one row of many.
        var partial = git.IsPartial;
        items.Add(Item(
            CommitId,
            partial ? GitStrings.GitDockCommitSelected(git.ScopeCount) : GitStrings.GitDockCommit,
            command: git.BeginCommitCommand));
        items.Add(Item(
            StashId,
            partial ? GitStrings.GitDockStashSelected(git.ScopeCount) : GitStrings.GitDockStash,
            command: git.StashCommand));
        items.Add(Item(
            DiscardId,
            partial ? GitStrings.GitDockDiscardSelected(git.ScopeCount) : GitStrings.GitDockDiscard,
            command: git.BeginDiscardCommand));
        return items;
    }

    private static MenuItem Item(
        string id,
        string header,
        System.Windows.Input.ICommand? command = null,
        Action? click = null,
        bool isVisible = true,
        bool isEnabled = true)
    {
        var item = new MenuItem { Header = header, Command = command, IsVisible = isVisible, IsEnabled = isEnabled };
        AutomationProperties.SetAutomationId(item, id);
        if (click is not null)
        {
            item.Click += (_, _) => click();
        }

        return item;
    }
}
