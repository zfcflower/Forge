using System.ComponentModel;
using System.Text.Json;
using Forge.App.Git;
using Forge.App.ViewModels;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// forge-app 「已改动徽标」: what one debounced file-system change costs. It wakes the file tree, the change review and the Git
/// dock, which share one read of the working tree (each git process costs tens of milliseconds, and an agent at work edits
/// files all the time), and it leaves the drawn tree alone when nothing the tree shows changed.
/// </summary>
[Collection("forge-app-ui")]
public sealed class WatcherTickTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-tick-");
    private readonly string trace = Path.Combine(Path.GetTempPath(), "forge-tick-" + Guid.NewGuid().ToString("N") + ".jsonl");
    private readonly GitCli git = new();

    public WatcherTickTests()
    {
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        File.WriteAllText(Path.Combine(repo, "c.txt"), "one");
        Run("add", "-A");
        Run("commit", "-q", "-m", "init");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GIT_TRACE2_EVENT", null);
        File.Delete(trace);
        TempDirectories.Delete(repo);
    }

    private void Run(params string[] args)
    {
        var result = git.RunAsync(repo, args, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private static async Task UntilAsync(INotifyPropertyChanged source, Func<bool> done)
    {
        var reached = new TaskCompletionSource();
        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (done())
            {
                reached.TrySetResult();
            }
        }

        source.PropertyChanged += OnChanged;
        try
        {
            if (!done())
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            source.PropertyChanged -= OnChanged;
        }
    }

    /// <summary>The git commands started in <see cref="repo"/> while tracing, as "subcommand" or "rev-parse ARG", sorted.</summary>
    private List<string> TracedCommands()
    {
        var argvBySession = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var inRepo = new HashSet<string>(StringComparer.Ordinal);
        var root = WorkspacePaths.Normalize(repo);
        foreach (var line in File.ReadLines(trace))
        {
            using var document = JsonDocument.Parse(line);
            var e = document.RootElement;
            var sid = e.GetProperty("sid").GetString()!;
            switch (e.GetProperty("event").GetString())
            {
                case "start":
                    argvBySession[sid] = [.. e.GetProperty("argv").EnumerateArray().Select(static a => a.GetString()!)];
                    break;
                case "def_repo" when e.TryGetProperty("worktree", out var worktree)
                    && string.Equals(WorkspacePaths.Normalize(worktree.GetString()!), root, StringComparison.OrdinalIgnoreCase):
                    inRepo.Add(sid);
                    break;
            }
        }

        var commands = new List<string>();
        foreach (var (sid, argv) in argvBySession)
        {
            if (!inRepo.Contains(sid))
            {
                continue;
            }

            var rest = argv.Skip(1).ToList();
            while (rest.Count > 0 && rest[0].StartsWith('-'))
            {
                rest.RemoveRange(0, rest[0] == "-c" ? 2 : 1);
            }

            commands.Add(rest[0] == "rev-parse" ? "rev-parse " + rest[1] : rest[0]);
        }

        commands.Sort(StringComparer.Ordinal);
        return commands;
    }

    /// <summary>
    /// Every git process the tick starts is counted through git's own trace (<c>GIT_TRACE2_EVENT</c>), so a panel that goes
    /// back to reading the status for itself shows up here.
    /// </summary>
    [Fact]
    public Task An_edited_file_is_read_from_git_once_for_the_tree_the_review_and_the_dock() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        var context = new PanelContext("session", repo, null);
        using var sync = new GitSyncViewModel(git, new GitPanelSettings(() => GitPullStrategy.FastForwardOnly, () => TimeSpan.FromSeconds(30)));
        var review = new ChangesViewModel(git, new FakeTurnCheckpointStore());
        using var panel = new FilesPanelViewModel(git, _ => { }, _ => { }, _ => { }, lineCountsFactory: null, changeReview: review, gitSync: sync);
        sync.Attach(context);
        review.Attach(context);
        panel.Attach(context);
        await review.LoadAsync(TestContext.Current.CancellationToken);
        await UntilAsync(panel, () => !panel.IsLoading);
        await UntilAsync(sync, () => sync.ChangedCount == 1 && !sync.IsBusy);

        // A content edit of a tracked file: the listing is unchanged, the status and the review's diff are not. The tick holds
        // the panel's loading flag from its first step to its last, so the watcher's own debounced tick for the same write
        // waits behind it and starts nothing while the trace is on.
        File.WriteAllText(Path.Combine(repo, "c.txt"), "two");
        Environment.SetEnvironmentVariable("GIT_TRACE2_EVENT", trace);
        await panel.RefreshFromWatcherAsync(listingChanged: false);
        Environment.SetEnvironmentVariable("GIT_TRACE2_EVENT", null);

        // The dock took the tree's read as it came, so it is current the moment the tick ends, with no read of its own pending.
        Assert.Equal(2, sync.ChangedCount);
        Assert.Equal(["a.txt", "c.txt"], review.Files.Select(static file => file.Path).Order(StringComparer.Ordinal));

        // One status for all three panels, no separate repository check, and no more processes than the tick needs: the tree's
        // root and status, HEAD for the review's fingerprint (reused by its diff), the diff and its untracked files with the
        // root GitCli looks up for them.
        var commands = TracedCommands();
        Assert.Single(commands, static command => command == "status");
        Assert.DoesNotContain("rev-parse --git-dir", commands);
        Assert.True(commands.Count <= 6, "git processes in one tick: " + string.Join(", ", commands));
    });

    /// <summary>
    /// Writing a file that is already modified again - the common tick while an agent works - leaves the tree's rows as they
    /// are: replacing them re-lays and re-draws the whole list. A tick that does change a mark still redraws it.
    /// </summary>
    [Fact]
    public Task A_write_that_changes_no_mark_leaves_the_drawn_tree_alone() => SharedUi.RunAsync(async () =>
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        using var panel = new FilesPanelViewModel(git, _ => { }, _ => { }, _ => { });
        panel.Attach(new PanelContext("session", repo, null));
        await UntilAsync(panel, () => !panel.IsLoading && panel.Rows.Count == 2);
        var replaced = 0;
        panel.Rows.CollectionChanged += (_, _) => replaced++;

        File.WriteAllText(Path.Combine(repo, "a.txt"), "three");
        await panel.RefreshFromWatcherAsync(listingChanged: false);
        Assert.Equal(0, replaced);

        File.WriteAllText(Path.Combine(repo, "c.txt"), "two");
        await panel.RefreshFromWatcherAsync(listingChanged: false);
        Assert.Equal([("a.txt", "M"), ("c.txt", "M")], panel.Rows.Select(static row => (row.Name, row.StatusLetter)));
    });
}
