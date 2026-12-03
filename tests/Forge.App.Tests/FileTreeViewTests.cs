using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The files page and the artifacts page are two lists of the same rows: one shared row template and one shared row menu. These
/// cases pin that both really draw that shared list - a derived list that silently loses the ListBox theme renders no rows at all
/// - and that the menu is built from the row, so a folder gets no "open in new tab" and a panel without a trash gets no delete.
/// </summary>
[Collection("forge-app-ui")]
public sealed class FileTreeViewTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("forge-file-tree-").FullName;

    /// <summary>The one tree built over a real repository: git objects are read-only, so <see cref="TempDirectories"/> owns
    /// that directory's removal (it clears the attribute and retries, which <see cref="Directory.Delete(string, bool)"/> does not).</summary>
    private readonly string statusRepo = TempDirectories.Create("forge-file-tree-status-");

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }

        TempDirectories.Delete(statusRepo);
    }

    [Fact]
    public Task The_files_page_draws_the_shared_tree() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "README.md"), "content");
        File.WriteAllText(Path.Combine(root, "src", "a.cs"), "content");

        using var panel = new FilesPanelViewModel(new GitCli(), _ => { }, _ => { }, _ => { });
        panel.Attach(new PanelContext("session", root, null));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.NotEmpty(panel.Rows);

        var view = new FilesToolView { DataContext = panel };
        var window = new Window { Width = 460, Height = 560, Content = view };
        window.Show();
        SharedUi.Settle(window);

        // The list is the shared one and its rows are on screen; its items carry the shared row template (the trees' own
        // automation id lives on the row's hit button).
        var list = window.GetVisualDescendants().OfType<FileTreeList>().Single();
        Assert.Equal(panel.Rows.Count, window.GetVisualDescendants().OfType<ListBoxItem>().Count(item => item.IsVisible));
        Assert.Contains(
            window.GetVisualDescendants().OfType<Button>(),
            button => AutomationProperties.GetAutomationId(button) == "file-row");
        Assert.NotNull(list.ItemTemplate);

        window.Close();
    });

    /// <summary>
    /// A rebuild reopens the folders the user left open on a pool thread; reopening through the user's own toggle told the
    /// panel, whose notifications reach the drawn collapse-all button, so every refresh with a folder open threw and the tree
    /// never took a change again.
    /// </summary>
    [Fact]
    public Task A_drawn_tree_with_an_open_folder_takes_a_new_file_on_refresh() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "a.cs"), "content");
        using var panel = new FilesPanelViewModel(new GitCli(), _ => { }, _ => { }, _ => { });
        panel.Attach(new PanelContext("session", root, null));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);
        var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);
        panel.Rows.Single(row => row.RelativePath == "src").IsExpanded = true;

        File.WriteAllText(Path.Combine(root, "src", "b.cs"), "content");
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Null(panel.Error);
        Assert.Equal(
            [("src", true), ("src/a.cs", false), ("src/b.cs", false)],
            panel.Rows.Select(static row => (row.RelativePath.Replace('\\', '/'), row.IsExpanded)));
        window.Close();
    });

    [Fact]
    public Task Both_pages_draw_the_same_rows_through_the_same_template() => SharedUi.RunAsync(async () =>
    {
        var context = Path.Combine(root, ".forge", "context", "reports");
        Directory.CreateDirectory(context);
        File.WriteAllText(Path.Combine(context, "report.md"), "content");
        File.WriteAllText(Path.Combine(root, "README.md"), "content");

        using var files = new FilesPanelViewModel(new GitCli(), _ => { }, _ => { }, _ => { });
        files.Attach(new PanelContext("session", root, null));
        await files.RefreshAsync(TestContext.Current.CancellationToken);

        using var artifacts = new ArtifactsPanelViewModel(
            (_, _) => Task.FromResult<IReadOnlyList<string>>(["报告在 `.forge/context/reports/report.md`。"]),
            _ => { },
            _ => Task.CompletedTask,
            trash: null,
            new FileClipboard(),
            _ => { });
        artifacts.Attach(new PanelContext("session", root, null));
        await artifacts.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.NotEmpty(artifacts.Rows);

        var filesWindow = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = files } };
        var artifactsWindow = new Window { Width = 460, Height = 560, Content = new ArtifactsToolView { DataContext = artifacts } };
        filesWindow.Show();
        artifactsWindow.Show();
        SharedUi.Settle(filesWindow);
        SharedUi.Settle(artifactsWindow);

        var filesList = filesWindow.GetVisualDescendants().OfType<FileTreeList>().Single();
        var artifactsList = artifactsWindow.GetVisualDescendants().OfType<FileTreeList>().Single();
        Assert.Same(filesList.ItemTemplate, artifactsList.ItemTemplate);
        Assert.NotEmpty(artifactsWindow.GetVisualDescendants().OfType<ListBoxItem>());

        filesWindow.Close();
        artifactsWindow.Close();
    });

    [Fact]
    public async Task The_row_menu_offers_the_row_s_own_verbs_and_the_file_clipboard()
    {
        using var panel = new ArtifactsPanelViewModel(
            (_, _) => Task.FromResult<IReadOnlyList<string>>(["写进 `.forge/context/reports/report.md`。"]),
            _ => { },
            _ => Task.CompletedTask,
            trash: null,
            new FileClipboard(),
            _ => { });
        var worktree = Path.Combine(root, "a");
        Directory.CreateDirectory(Path.Combine(worktree, ".forge", "context", "reports"));
        File.WriteAllText(Path.Combine(worktree, ".forge", "context", "reports", "report.md"), "content");
        panel.Attach(new PanelContext("session", worktree, null));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        var copied = new List<string>();
        var folder = panel.Rows[0];
        var file = ChildOf(folder);

        // One fixed order for both trees: the row verbs, the path items, the file clipboard, then the destructive one.
        Assert.Equal(
            [
                FileRowMenu.OpenId, FileRowMenu.OpenInNewTabId, FileRowMenu.RevealId, "-",
                FileRowMenu.CopyPathId, FileRowMenu.CopyRelativePathId, "-",
                FileRowMenu.CopyId, FileRowMenu.PasteId, "-",
                FileRowMenu.DeleteId,
            ],
            Ids(FileRowMenu.Build(file, key => key, copied.Add, null)));

        // Nothing was copied yet: paste is offered but cannot run, instead of a menu that lies about it.
        var menu = FileRowMenu.Build(file, key => key, copied.Add, null);
        Assert.False(menu.OfType<MenuItem>()
            .Single(item => AutomationProperties.GetAutomationId(item) == FileRowMenu.PasteId)
            .IsEnabled);

        // With no trash handed in the destructive item is offered but cannot run, rather than a menu that lies about it.
        var delete = menu.OfType<MenuItem>().Single(item => AutomationProperties.GetAutomationId(item) == FileRowMenu.DeleteId);
        Assert.False(delete.IsEnabled);
        Assert.IsType<string>(delete.Header);

        // A folder has nothing to open in a tab.
        var folderMenu = FileRowMenu.Build(folder, key => key, copied.Add, null);
        Assert.False(folderMenu.OfType<MenuItem>()
            .Single(item => AutomationProperties.GetAutomationId(item) == FileRowMenu.OpenInNewTabId)
            .IsVisible);

        // The path items copy the row's own paths, which is what makes the two panels agree without sharing state.
        var copyPath = folderMenu.OfType<MenuItem>().Single(item => AutomationProperties.GetAutomationId(item) == FileRowMenu.CopyPathId);
        copyPath.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(Path.Combine(worktree, ".forge", "context", "reports"), Assert.Single(copied));
    }

    [Fact]
    public Task A_rebuild_under_an_open_menu_leaves_the_menu_alone() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(root, "README.md"), "content");
        using var panel = new FilesPanelViewModel(new GitCli(), _ => { }, _ => { }, _ => { });
        panel.Attach(new PanelContext("session", root, null));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        var button = window.GetVisualDescendants().OfType<Button>()
            .First(candidate => AutomationProperties.GetAutomationId(candidate) == "file-row");
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        SharedUi.Settle(window);
        var open = window.GetVisualDescendants().OfType<MenuItem>().Select(item => AutomationProperties.GetAutomationId(item)).ToList();
        Assert.Contains(FileRowMenu.CopyPathId, open);

        // The files tree rebuilds whenever anything in the worktree changes. That rebuild used to tear the menu down a moment
        // after it opened: the menu lives in the window's overlay, so the rows underneath it may come and go.
        await panel.RefreshAsync(TestContext.Current.CancellationToken);
        SharedUi.Settle(window);
        Assert.Equal(
            open,
            window.GetVisualDescendants().OfType<MenuItem>().Select(item => AutomationProperties.GetAutomationId(item)).ToList());

        window.Close();
    });

    [Fact]
    public Task The_delete_row_renders_its_label_in_the_warning_token() => SharedUi.RunAsync(async () =>
    {
        var worktree = Path.Combine(root, "d");
        Directory.CreateDirectory(Path.Combine(worktree, ".forge", "context"));
        File.WriteAllText(Path.Combine(worktree, ".forge", "context", "a.md"), "content");

        using var panel = new ArtifactsPanelViewModel(
            (_, _) => Task.FromResult<IReadOnlyList<string>>(["写进 `.forge/context/a.md`。"]),
            _ => { },
            _ => Task.CompletedTask,
            (_, _) => Task.CompletedTask,
            new FileClipboard(),
            _ => { });
        panel.Attach(new PanelContext("session", worktree, null));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        var label = InspectorStrings.FilesDelete;
        var items = FileRowMenu.Build(
            panel.Rows[0],
            key => Loc.Instance[key],
            _ => { },
            Avalonia.Application.Current!.FindResource("IconTrash") as Avalonia.Media.Geometry);
        var delete = items.OfType<MenuItem>().Single(item => AutomationProperties.GetAutomationId(item) == FileRowMenu.DeleteId);
        // A plain header: a Control header plus a null foreground is what painted this row blank before.
        Assert.Equal(label, delete.Header);
        Assert.True(delete.IsEnabled);

        // Hosted, the row paints its label and takes the warning token from the theme (never an unset brush).
        var menu = new Menu();
        foreach (var item in items)
        {
            menu.Items.Add(item);
        }

        var window = new Window { Width = 420, Height = 600, Content = menu };
        window.Show();
        SharedUi.Settle(window);
        var painted = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == label);
        Assert.True(painted.Bounds.Width > 0, "the delete label has to occupy space");
        Assert.True(window.TryFindResource("StatusWarningBrush", window.ActualThemeVariant, out var expected));
        Assert.Same(expected, delete.Foreground);
        Assert.NotNull(delete.Icon);

        window.Close();
    });

    [Fact]
    public async Task Copying_a_row_makes_paste_available_on_the_next_menu()
    {
        var clipboard = new FileClipboard();
        using var panel = new ArtifactsPanelViewModel(
            (_, _) => Task.FromResult<IReadOnlyList<string>>(["写进 `.forge/context/report.md`。"]),
            _ => { },
            _ => Task.CompletedTask,
            trash: null,
            clipboard,
            _ => { });
        var worktree = Path.Combine(root, "c");
        Directory.CreateDirectory(Path.Combine(worktree, ".forge", "context"));
        File.WriteAllText(Path.Combine(worktree, ".forge", "context", "report.md"), "content");
        panel.Attach(new PanelContext("session", worktree, null));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        var row = panel.Rows[0];
        Assert.NotNull(row.CopyCommand);
        row.CopyCommand!.Execute(null);
        Assert.True(clipboard.HasFile);

        // The menu is rebuilt on every open, so the pair reads the clipboard's current state rather than a stale snapshot.
        var paste = FileRowMenu.Build(row, key => key, _ => { }, null)
            .OfType<MenuItem>()
            .Single(item => AutomationProperties.GetAutomationId(item) == FileRowMenu.PasteId);
        Assert.True(paste.IsEnabled);

        Assert.NotNull(row.PasteCommand);
        await row.PasteAsync(TestContext.Current.CancellationToken);
        var copied = Path.Combine(worktree, ".forge", "context", "report - copy2.md");
        Assert.True(File.Exists(copied), "the paste has to land beside the row it was invoked on");
    }

    [Fact]
    public Task The_all_tree_marks_each_changed_file_with_its_letter_and_a_folder_holding_one_with_its_own_colour() => SharedUi.RunAsync(async () =>
    {
        var repo = statusRepo;
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        File.WriteAllText(Path.Combine(repo, "README.md"), "one");
        File.WriteAllText(Path.Combine(repo, "src", "kept.cs"), "one");
        Git(repo, "init", "-q");
        Git(repo, "config", "user.email", "t@t");
        Git(repo, "config", "user.name", "t");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", "init");

        // One modified file, one untracked (so added) file, one deleted file: the three letters the tree distinguishes.
        File.WriteAllText(Path.Combine(repo, "src", "kept.cs"), "two");
        File.WriteAllText(Path.Combine(repo, "src", "new.cs"), "new");
        File.Delete(Path.Combine(repo, "README.md"));

        using var panel = new FilesPanelViewModel(new GitCli(), _ => { }, _ => { }, _ => { });
        panel.Attach(new PanelContext("session", repo, null));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        var folder = panel.Rows.Single(row => row.Name == "src");
        Assert.True(folder.HoldsChanges, "a folder holding a changed file has to say so");
        Assert.Equal(string.Empty, folder.StatusLetter);
        folder.IsExpanded = true;
        Assert.Equal("M", panel.Rows.Single(row => row.Name == "kept.cs").StatusLetter);
        Assert.Equal("A", panel.Rows.Single(row => row.Name == "new.cs").StatusLetter);
        Assert.Equal("D", panel.Rows.Single(row => row.Name == "README.md").StatusLetter);

        var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        // The letter is the column at the row's right edge (the slot the 已改动 tree uses), never a suffix on the name,
        // and it wears its own status colour.
        var letter = window.GetVisualDescendants().OfType<TextBlock>()
            .Single(text => AutomationProperties.GetAutomationId(text) == "file-row-status" && text.Text == "M");
        var right = letter.TranslatePoint(new Point(letter.Bounds.Width, 0), window)!.Value.X;
        Assert.True(right > window.Width - 30, $"the status letter ends at {right}, far from the row's right edge ({window.Width})");
        Assert.True(window.TryFindResource("StatusWarningBrush", window.ActualThemeVariant, out var modified));
        Assert.Same(modified, letter.Foreground);

        // The folder takes the one "something below here changed" colour, not a status colour of its own.
        var folderName = window.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "src");
        Assert.True(window.TryFindResource("StatusInfoBrush", window.ActualThemeVariant, out var info));
        Assert.Same(info, folderName.Foreground);

        window.Close();
    });

    private static void Git(string directory, params string[] arguments)
    {
        var result = new GitCli().RunAsync(directory, arguments, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', arguments)} failed: {result.StandardError}");
    }

    private static FileNodeViewModel ChildOf(FileNodeViewModel folder)
    {
        folder.ToggleCommand.Execute(null);
        return folder.Children[0];
    }

    private static List<string> Ids(List<Control> items) =>
        [.. items.Select(item => item is Separator ? "-" : AutomationProperties.GetAutomationId((MenuItem)item) ?? "?")];
}
