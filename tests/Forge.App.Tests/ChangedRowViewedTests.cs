using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A file the reader has already marked 已查看 goes quiet in the 已改动 tree (<c>forge-app-ui/R13</c>): its name dims, and nothing
/// else on the row does - the status letter and the counts still say what changed, because the mark is about the reader's
/// progress and not about whether the row matters.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ChangedRowViewedTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-viewed-row-");
    private readonly GitCli git = new();

    public ChangedRowViewedTests()
    {
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\n");
        Run("add", "-A");
        Run("commit", "-q", "-m", "one");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\ntwo\n");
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

    // forge-app-ui/R13
    [Fact]
    public Task A_viewed_file_name_dims_and_the_rest_of_the_row_does_not() => SharedUi.RunAsync(async () =>
    {
        var review = new ChangesViewModel(git, new FakeTurnCheckpointStore());
        using var _ = review;
        using var panel = new FilesPanelViewModel(
            git,
            _ => { },
            _ => { },
            _ => { },
            lineCountsFactory: null,
            changeReview: review);
        var context = new PanelContext("session", repo, null);
        review.Attach(context);
        panel.Attach(context);
        await review.LoadAsync(TestContext.Current.CancellationToken);

        var window = new Window { Width = 460, Height = 560, Content = new FilesToolView { DataContext = panel } };
        window.Show();
        panel.ChangedTabCommand.Execute(null);
        SharedUi.Settle(window);

        // The changed rows only: the files page's other tab draws the same file name with its own template.
        var changed = window.GetVisualDescendants()
            .OfType<ListBox>()
            .Single(list => AutomationProperties.GetAutomationId(list) == "changed-files");
        var name = changed.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "a.txt");
        Assert.DoesNotContain("viewed", name.Classes);
        Assert.Equal(1d, name.Opacity);

        review.Files.Single().IsViewed = true;
        SharedUi.Settle(window);

        var dimmed = changed.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "a.txt");
        Assert.Contains("viewed", dimmed.Classes);
        Assert.Equal(0.6d, dimmed.Opacity);

        // The row still says what changed: only the name went quiet.
        var status = changed.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Classes.Contains("change-status"));
        Assert.Equal(1d, status.Opacity);
        window.Close();
    });
}
