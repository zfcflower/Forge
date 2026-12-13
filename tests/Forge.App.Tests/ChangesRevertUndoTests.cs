using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.ViewModels;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Reverting from the changes document, end to end on a real repository: the write offers to be taken back on the toast that
/// reports it, and pressing undo puts the file back — unless it changed again in between, which is reported as a failure rather
/// than written over.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ChangesRevertUndoTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-changes-undo-");
    private readonly GitCli git = new();
    private readonly string file;

    public ChangesRevertUndoTests()
    {
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        file = Path.Combine(repo, "a.txt");
        File.WriteAllText(file, "one\n");
        Run("add", "-A");
        Run("commit", "-q", "-m", "one");
        File.WriteAllText(file, "one\nTWO\n");
    }

    public void Dispose()
    {
        foreach (var candidate in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(candidate, FileAttributes.Normal);
        }

        TempDirectories.Delete(repo);
    }

    private void Run(params string[] args)
    {
        var result = git.RunAsync(repo, args, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private static Task<T> Bounded<T>(Task<T> signal) =>
        signal.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    private static Task Bounded(Task signal) =>
        signal.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    private async Task<(ChangesViewModel Review, RecordingNotifications Notifications)> AttachAsync()
    {
        var notifications = new RecordingNotifications();
        var review = new ChangesViewModel(git, new FakeTurnCheckpointStore(), openFile: null, notifications: notifications);
        review.Attach(new PanelContext("session", repo, null));
        await review.LoadAsync(TestContext.Current.CancellationToken);
        return (review, notifications);
    }

    // forge-app-ui/R9
    [Fact]
    public Task A_revert_offers_an_undo_that_puts_the_file_back() => SharedUi.RunAsync(async () =>
    {
        var (review, notifications) = await AttachAsync();
        using var _ = review;
        var diff = Assert.Single(review.Files);
        Assert.True(diff.CanRevert);

        await review.RevertFileAsync(diff);

        Assert.Equal("one\n", File.ReadAllText(file));
        var shown = Assert.Single(notifications.Items);
        Assert.Equal(NotificationLevel.Success, shown.Level);
        Assert.Equal(Loc.Instance[ChangesReviewStrings.Keys.ChangesReviewRevertedTitle], shown.Title);
        Assert.Equal("a.txt", shown.Body);
        Assert.Equal(Loc.Instance[ChangesReviewStrings.Keys.ChangesReviewUndo], shown.Action!.Label.Resolve());

        // The offer is the receipt: pressing it writes the bytes the file had before the revert, and the document reloads.
        var reloaded = new TaskCompletionSource();
        void OnFiles(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => reloaded.TrySetResult();
        review.Files.CollectionChanged += OnFiles;
        try
        {
            shown.Action.Invoke();
            await Bounded(reloaded.Task);
        }
        finally
        {
            review.Files.CollectionChanged -= OnFiles;
        }

        Assert.Equal("one\nTWO\n", File.ReadAllText(file));
        Assert.Single(notifications.Items);
        Assert.Single(review.Files);
    });

    // forge-app-ui/R9
    [Fact]
    public Task An_undo_whose_file_changed_since_is_refused_and_not_written_over() => SharedUi.RunAsync(async () =>
    {
        var (review, notifications) = await AttachAsync();
        using var _ = review;

        await review.RevertFileAsync(Assert.Single(review.Files));
        var shown = Assert.Single(notifications.Items);

        // Something else wrote the file after the revert: the receipt no longer describes what is there.
        File.WriteAllText(file, "written by someone else\n");
        var next = notifications.Next();
        shown.Action!.Invoke();
        var error = await Bounded(next);

        Assert.Equal(NotificationLevel.Error, error.Level);
        Assert.Equal(Loc.Instance[ChangesReviewStrings.Keys.ChangesReviewUndoTitle], error.Title);
        Assert.Equal(Loc.Instance[ChangesReviewStrings.Keys.ChangesReviewUndoFailed], error.Body);
        Assert.Equal("written by someone else\n", File.ReadAllText(file));
    });

    private sealed class RecordingNotifications : INotifications
    {
        private readonly List<(int After, TaskCompletionSource<Shown> Signal)> waits = [];

        public sealed record Shown(string Title, NotificationLevel Level, string Body, string? Key, NotificationAction? Action);

        public List<Shown> Items { get; } = [];

        /// <summary>A signal for the notification after the ones already recorded.</summary>
        public Task<Shown> Next()
        {
            var signal = new TaskCompletionSource<Shown>(TaskCreationOptions.RunContinuationsAsynchronously);
            waits.Add((Items.Count, signal));
            return signal.Task;
        }

        public Task NotifyAsync(
            NotificationLevel level,
            LocText title,
            LocText body,
            string? key = null,
            NotificationAction? action = null,
            CancellationToken ct = default)
        {
            Items.Add(new Shown(title.Resolve(), level, body.Resolve(), key, action));
            foreach (var (after, signal) in waits.Where(wait => Items.Count > wait.After).ToArray())
            {
                waits.Remove((after, signal));
                signal.TrySetResult(Items[after]);
            }

            return Task.CompletedTask;
        }
    }
}
