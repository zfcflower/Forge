using System.Threading.Channels;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The artifacts panel reads the workspace's `.forge/context` folders and splits them into two views: this session's hand-over
/// (the files its own replies pointed at) and the whole project's tree, which the eye can narrow the same way. Rows are the files
/// panel's own <see cref="FileNodeViewModel"/> rows over a <c>FileIndex</c>, so these cases pin the model behind the shared tree:
/// which rows each view holds, which path a row resolves to, and whether the dot is on.
/// </summary>
public sealed class ArtifactsPanelTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("forge-artifacts-panel-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string Worktree(string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Context(string worktree) =>
        Path.Combine(worktree, ".forge", "context");

    private static void Write(string worktree, string relative)
    {
        var path = Path.Combine(Context(worktree), relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "content");
    }

    private static ArtifactsPanelViewModel Panel(
        IReadOnlyList<string>? replies = null,
        List<string>? opened = null,
        List<string>? revealed = null,
        List<string>? openedInNewTab = null) =>
        new(
            replies is null ? null : (_, _) => Task.FromResult(replies),
            path => opened?.Add(path),
            path =>
            {
                revealed?.Add(path);
                return Task.CompletedTask;
            },
            trash: null,
            new FileClipboard(),
            path => openedInNewTab?.Add(path));

    private static PanelContext ContextOf(string worktree) => new("session", worktree, null);

    [Fact]
    public async Task The_tree_lists_the_context_folders_first_and_nests_what_they_hold()
    {
        var worktree = Worktree("a");
        Write(worktree, "reports/one.md");
        Write(worktree, "reports/two.md");
        Write(worktree, "_work/draft.md");
        Write(worktree, "loose.md");

        using var panel = Panel(
        [
            "报告写进 `.forge/context/reports/one.md` 与 `.forge/context/reports/two.md`。",
            "草稿在 `.forge/context/_work/draft.md`，另附 `.forge/context/loose.md`。",
        ]);
        panel.Attach(ContextOf(worktree));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        // Folders first, then files; a folder's children only appear once it is expanded, which is the shared tree's rule.
        Assert.Equal(["reports", "_work", "loose.md"], panel.Rows.Select(row => row.Name));
        Assert.Equal(["reports", "_work", "loose.md"], panel.Rows.Select(row => row.RelativePath));
        Assert.Equal(4, panel.ThisSessionCount);
        Assert.Equal(4, panel.AllSessionsCount);
        Assert.False(panel.IsEmpty);

        panel.Rows[0].ToggleCommand.Execute(null);
        Assert.Equal(["one.md", "two.md"], panel.Rows.Skip(1).Take(2).Select(row => row.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Path.Combine(Context(worktree), "reports", "one.md"), panel.Rows[1].FullPath);
    }

    [Fact]
    public async Task This_session_lists_only_the_files_its_own_replies_named()
    {
        var worktree = Worktree("a");
        Write(worktree, "reports/handed-over.md");
        Write(worktree, "_work/draft.md");

        using var panel = Panel(["已写到 `.forge/context/reports/handed-over.md`。"]);
        panel.Attach(ContextOf(worktree));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        // The hand-over is what the agent pointed at, not everything it happened to write: the draft stays out of this view
        // and shows up in the all-sessions one.
        var folder = Assert.Single(panel.Rows);
        Assert.Equal("reports", folder.Name);
        folder.ToggleCommand.Execute(null);
        Assert.Equal("handed-over.md", Assert.Single(panel.Rows.Skip(1)).Name);
        Assert.Equal(1, panel.ThisSessionCount);
        Assert.Equal(2, panel.AllSessionsCount);
    }

    [Fact]
    public async Task The_eye_narrows_the_all_sessions_tree_to_what_a_reply_named()
    {
        var worktree = Worktree("a");
        Write(worktree, "reports/pointed-at.md");
        Write(worktree, "_work/draft.md");

        using var panel = Panel(["已写进 `.forge/context/reports/pointed-at.md`，其余在 _work/ 里。"]);
        panel.Attach(ContextOf(worktree));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);
        // This session's own view is already narrowed to what its replies named.
        Assert.Single(panel.Rows);
        Assert.Equal(InspectorStrings.ArtifactsEyeOff, panel.EyeName);

        // The all-sessions tree holds everything until the eye hides the files no reply named.
        panel.AllSessionsCommand.Execute(null);
        await panel.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["reports", "_work"], panel.Rows.Select(row => row.Name));

        panel.HideUnnamed = true;
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        // Only the file a reply pointed at survives, and the folder that held nothing else goes with the rest.
        var folder = Assert.Single(panel.Rows);
        Assert.Equal("reports", folder.Name);
        folder.ToggleCommand.Execute(null);
        // The named dot is the all-sessions marker, and it is on: that is how this session's files are told from another's.
        Assert.True(panel.Rows[1].IsNamed);
        Assert.Equal(InspectorStrings.ArtifactsEyeOn, panel.EyeName);
    }

    [Fact]
    public async Task All_sessions_lists_each_worktree_of_the_project_under_its_own_row()
    {
        var group = Path.Combine(root, "repo.worktrees");
        Directory.CreateDirectory(group);
        var mine = Path.Combine(group, "one");
        var other = Path.Combine(group, "two");
        Directory.CreateDirectory(mine);
        Directory.CreateDirectory(other);
        Write(mine, "reports/mine.md");
        Write(other, "reports/theirs.md");

        using var panel = Panel(["我的报告在 `.forge/context/reports/mine.md`。"]);
        panel.Attach(ContextOf(mine));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);
        // This session alone: its own named files, no worktree header.
        var folder = Assert.Single(panel.Rows);
        Assert.Equal("reports", folder.Name);
        folder.ToggleCommand.Execute(null);
        Assert.Equal("mine.md", Assert.Single(panel.Rows.Skip(1)).Name);

        panel.AllSessionsCommand.Execute(null);
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        // Two worktrees: one header each, so two sessions' reports never read as one list.
        Assert.Equal(["one", "two"], panel.Rows.Select(row => row.Name).Order(StringComparer.Ordinal));
        Assert.Equal(1, panel.ThisSessionCount);
        Assert.Equal(2, panel.AllSessionsCount);

        // A row under a worktree header still resolves against that worktree's own folder, and only this session's file is dotted.
        var theirs = panel.Rows.Single(row => row.Name == "two");
        theirs.ToggleCommand.Execute(null);
        var reports = panel.Rows[panel.Rows.IndexOf(theirs) + 1];
        Assert.Equal("reports", reports.Name);
        reports.ToggleCommand.Execute(null);
        var file = panel.Rows[panel.Rows.IndexOf(reports) + 1];
        Assert.Equal("theirs.md", file.Name);
        Assert.Equal(Path.Combine(Context(other), "reports", "theirs.md"), file.FullPath);
        Assert.False(file.IsNamed);
    }

    [Fact]
    public async Task A_workspace_without_artifacts_says_so()
    {
        var worktree = Worktree("empty");

        using var panel = Panel();
        panel.Attach(ContextOf(worktree));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Empty(panel.Rows);
        Assert.True(panel.IsEmpty);
        Assert.Equal(InspectorStrings.ArtifactsEmpty, panel.EmptyText);
        Assert.Equal(0, panel.ThisSessionCount);
        Assert.Equal(0, panel.AllSessionsCount);
    }

    [Fact]
    public async Task A_file_row_opens_its_absolute_path_and_a_folder_row_does_not()
    {
        var worktree = Worktree("a");
        Write(worktree, "reports/one.md");
        var opened = new List<string>();
        var openedInNewTab = new List<string>();
        using var panel = Panel(["写进 `.forge/context/reports/one.md`。"], opened, null, openedInNewTab);

        panel.Attach(ContextOf(worktree));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        panel.Rows[0].ToggleCommand.Execute(null);
        Assert.Empty(opened);

        panel.Rows[1].ToggleCommand.Execute(null);
        var path = Path.Combine(Context(worktree), "reports", "one.md");
        Assert.Equal(path, Assert.Single(opened));

        // "Open in new tab" is the row's other verb and takes the fixed-tab route, not back into the reusable preview.
        panel.Rows[1].OpenInNewTabCommand.Execute(null);
        Assert.Equal(path, Assert.Single(openedInNewTab));
        Assert.Single(opened);
    }

    [Fact]
    public async Task A_row_reveals_its_absolute_path()
    {
        var worktree = Worktree("a");
        Write(worktree, "reports/one.md");
        var revealed = new List<string>();
        using var panel = Panel(["写进 `.forge/context/reports/one.md`。"], null, revealed);

        panel.Attach(ContextOf(worktree));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.True(panel.Rows[0].CanReveal);
        Assert.False(panel.Rows[0].CanDelete);
        panel.Rows[0].RevealCommand.Execute(null);
        Assert.Equal(Path.Combine(Context(worktree), "reports"), Assert.Single(revealed));
    }

    [Fact]
    public async Task A_write_in_the_context_folder_rebuilds_the_tree_without_a_refresh_button()
    {
        var worktree = Worktree("a");
        Write(worktree, "reports/one.md");

        // The panel captures the UI context it is built on and posts every watcher rebuild back through it. Installing one for
        // the construction only keeps this case's own awaits off it: the test runs the posted rebuild on its own thread, which
        // is exactly what the dispatcher does.
        var context = new QueuedContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        using var panel = Panel(
        [
            "报告在 `.forge/context/reports/one.md`，第二份在 `.forge/context/reports/two.md`。",
        ]);
        SynchronizationContext.SetSynchronizationContext(previous);

        panel.Attach(ContextOf(worktree));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Single(panel.Rows);

        // The watcher coalesces the burst, then posts one rebuild back to the UI context: no polling, no sleep - the test
        // waits on the post and runs it.
        var rebuilt = new TaskCompletionSource();
        panel.Rows.CollectionChanged += (_, _) => rebuilt.TrySetResult();
        Write(worktree, "reports/two.md");
        (await context.Next().WaitAsync(TestContext.Current.CancellationToken))();
        await rebuilt.Task.WaitAsync(TestContext.Current.CancellationToken);

        var folder = Assert.Single(panel.Rows);
        folder.ToggleCommand.Execute(null);
        Assert.Equal(["one.md", "two.md"], panel.Rows.Skip(1).Select(row => row.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A UI context a headless case can drive by hand: every post is queued, the test awaits the next one and runs it on its
    /// own thread, so the tree is never mutated off the thread that reads it.
    /// </summary>
    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly Channel<Action> queue = Channel.CreateUnbounded<Action>();

        public override void Post(SendOrPostCallback d, object? state) =>
            queue.Writer.TryWrite(() => d(state));

        public async Task<Action> Next() => await queue.Reader.ReadAsync(TestContext.Current.CancellationToken);
    }
}
