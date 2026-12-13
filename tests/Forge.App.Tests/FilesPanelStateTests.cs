using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The files panel's state layer: what stands where the list is while it has nothing to show. The rule these cases pin is the
/// one that keeps the panel honest without making it flicker — an empty panel says why it is empty (and offers the retry),
/// while a panel that already has rows keeps them and reports the failed read beside itself.
/// </summary>
[Collection("forge-app-ui")]
public sealed class FilesPanelStateTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-files-state-");
    private readonly GitCli git = new();

    public FilesPanelStateTests()
    {
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        Run("add", "-A");
        Run("commit", "-q", "-m", "init");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        TempDirectories.Delete(repo);
    }

    /// <summary>
    /// A repository git refuses to describe is the failure every user can hit (a corrupt index, a half-finished write): the
    /// read throws, which is the path the state layer exists for.
    /// </summary>
    private void BreakTheRepository() => File.WriteAllText(Path.Combine(repo, ".git", "index"), "not an index");

    private void Run(params string[] args)
    {
        var result = git.RunAsync(repo, args, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private FilesPanelViewModel NewPanel(INotifications? notifications) => new(
        git,
        _ => { },
        _ => { },
        _ => { },
        lineCountsFactory: null,
        notifications: notifications);

    // forge-app-ui/R5
    [Fact]
    public Task An_empty_panel_offers_the_retry_instead_of_an_empty_list() => SharedUi.RunAsync(async () =>
    {
        BreakTheRepository();
        var notifications = new RecordingNotifications();
        using var panel = NewPanel(notifications);
        panel.Attach(new PanelContext("session", repo, null));

        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(panel.Error);
        Assert.Empty(panel.Rows);
        Assert.Equal(0, panel.AllCount);
        Assert.True(panel.ShowsReadFailure);
        Assert.False(panel.ShowsLoadingState);
        Assert.Equal(panel.Error, panel.ReadFailureText);

        // Nothing to keep, so the reason belongs in the panel itself and no notification is raised beside it.
        Assert.Empty(notifications.Shown);

        // The drawn panel says the same thing: the retry is on screen where the list would be, and it is the only way out.
        var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);
        var retry = window.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "files-read-failed");
        Assert.True(retry.IsVisible);
        Assert.Equal(Loc.Instance[InspectorStrings.Keys.FilesReadFailedRetry], retry.Content as string);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<ListBoxItem>(), item => item.IsVisible);
        window.Close();
    });

    // forge-app-ui/R5
    [Fact]
    public Task A_panel_that_has_rows_keeps_them_and_reports_the_failed_read_under_the_worktree_key() => SharedUi.RunAsync(async () =>
    {
        var notifications = new RecordingNotifications();
        using var panel = NewPanel(notifications);
        panel.Attach(new PanelContext("session", repo, null));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);
        var rows = panel.Rows.Count;
        Assert.True(rows > 0);
        Assert.Null(panel.Error);

        BreakTheRepository();
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        // The list the reader is looking at is not thrown away for a failed read of its replacement.
        Assert.NotNull(panel.Error);
        Assert.False(panel.ShowsReadFailure);
        Assert.False(panel.ShowsLoadingState);
        Assert.Equal(rows, panel.Rows.Count);

        // The failure is reported beside the list, under the worktree's own key so a watcher tick cannot stack copies.
        var shown = Assert.Single(notifications.Shown);
        Assert.Equal(NotificationLevel.Warning, shown.Level);
        Assert.Equal(Loc.Instance[InspectorStrings.Keys.FilesReadFailed], shown.Title);
        Assert.Equal("files-read:" + repo, shown.Key);
        Assert.Equal(panel.Error, shown.Body);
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
