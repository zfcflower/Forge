using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.ViewModels;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What the changes document does when the scope it was showing stopped existing: a commit rebased away, a turn whose
/// checkpoint is gone. It falls back to 「全部改动」 - the one comparison that still lists something - and says why, instead of
/// handing back git's own sentence or an empty list that reads as "no changes".
/// </summary>
[Collection("forge-app-ui")]
public sealed class ChangesScopeFallbackTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-scope-gone-");
    private readonly GitCli git = new();
    private readonly FakeTurnCheckpointStore checkpoints = new();

    public ChangesScopeFallbackTests()
    {
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        Run("add", "-A");
        Run("commit", "-q", "-m", "one");

        // Two branches: the commit list is <base>..HEAD, and the compare base skips the checked-out branch - on a single
        // branch there is no base to list against and the picker is empty by construction.
        Run("branch", "-m", "main");
        Run("checkout", "-q", "-b", "work");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        TempDirectories.Delete(repo);
    }

    private void Run(params string[] args)
    {
        var result = git.RunAsync(repo, args, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private string RevParse(string revision) =>
        git.RevParseAsync(repo, revision, TestContext.Current.CancellationToken).GetAwaiter().GetResult()
        ?? throw new InvalidOperationException($"git could not resolve {revision}.");

    /// <summary>A second commit on top, and the id of the commit it sits on.</summary>
    private (string Parent, string Commit) CreateCommit()
    {
        var parent = RevParse("HEAD");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        Run("add", "-A");
        Run("commit", "-q", "-m", "two");
        return (parent, RevParse("HEAD"));
    }

    /// <summary>Takes the commit out of the store and off the branch: what a rebase-and-gc leaves behind.</summary>
    private void ForgetCommit(string parent, string commit)
    {
        Run("reset", "-q", "--hard", parent);
        var file = Path.Combine(repo, ".git", "objects", commit[..2], commit[2..]);
        // A loose object is written read-only, which is what refuses a plain delete.
        File.SetAttributes(file, FileAttributes.Normal);
        File.Delete(file);
    }

    // forge-app-ui/R6
    [Fact]
    public Task A_commit_that_is_no_longer_on_the_branch_falls_back_to_all_changes_and_says_so() => SharedUi.RunAsync(async () =>
    {
        var notifications = new RecordingNotifications();
        using var review = new ChangesViewModel(git, checkpoints, openFile: null, notifications: notifications);
        review.Attach(new PanelContext("session", repo, null));
        await review.LoadAsync(TestContext.Current.CancellationToken);

        var (parent, commit) = CreateCommit();
        await review.RefreshScopePickerAsync(TestContext.Current.CancellationToken);
        review.Commits.Single(choice => choice.Subject == "two").SelectCommand.Execute(null);
        ForgetCommit(parent, commit);
        await review.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ChangeScope.All, review.SelectedScope);
        var shown = Assert.Single(notifications.Shown);
        Assert.Equal(NotificationLevel.Info, shown.Level);
        Assert.Equal(Loc.Instance[InspectorStrings.Keys.ChangesPanelCommitGone], shown.Title);
        Assert.Equal("changes-scope:" + repo, shown.Key);
    });

    // forge-app-ui/R6
    [Fact]
    public Task A_turn_whose_checkpoint_vanished_falls_back_to_all_changes_and_says_so() => SharedUi.RunAsync(async () =>
    {
        var before = RevParse("HEAD^{tree}");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        Run("add", "-A");
        Run("commit", "-q", "-m", "two");
        var after = RevParse("HEAD^{tree}");
        checkpoints.Rows.Add(new TurnCheckpoint("session", 3, repo, before, after, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));

        var notifications = new RecordingNotifications();
        using var review = new ChangesViewModel(git, checkpoints, openFile: null, notifications: notifications);
        review.Attach(new PanelContext("session", repo, null));
        await review.LoadAsync(TestContext.Current.CancellationToken);

        review.LatestTurnCommand.Execute(null);
        await review.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ChangeScope.ByTurn, review.SelectedScope);
        Assert.Single(review.Files);

        // The store no longer holds that turn: the document must not quietly show another one (or nothing) instead.
        checkpoints.Rows.Clear();
        await review.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ChangeScope.All, review.SelectedScope);
        var shown = Assert.Single(notifications.Shown);
        Assert.Equal(NotificationLevel.Info, shown.Level);
        Assert.Equal(Loc.Instance[InspectorStrings.Keys.ChangesPanelTurnGone], shown.Title);
    });

    private sealed class RecordingNotifications : INotifications
    {
        public List<(string Title, NotificationLevel Level, string Body, string? Key)> Shown { get; } = [];

        public Task NotifyAsync(NotificationLevel level, LocText title, LocText body, string? key = null, NotificationAction? action = null, CancellationToken ct = default)
        {
            Shown.Add((title.Resolve(), level, body.Resolve(), key));
            return Task.CompletedTask;
        }
    }
}
