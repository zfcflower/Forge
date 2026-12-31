using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Tools;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A step that has both commit artifacts and a path-list delta (the shared/foreign-dirty window fallback) is reviewed as
/// both: its commits and the live working-tree changes in the attached paths, not its commits alone.
/// </summary>
public sealed class ReviewStepChangeSetTests
{
    [Fact]
    public async Task A_step_with_commits_and_changed_paths_reviews_both_the_commits_and_the_working_tree_paths()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempDirectories.Create("forge-step-changeset-");
        try
        {
            var repo = Path.Combine(root, "repo");
            Directory.CreateDirectory(repo);
            var git = new GitCli();
            await RunAsync(git, repo, "init", "-q", "-b", "main");
            await RunAsync(git, repo, "config", "user.email", "t@t");
            await RunAsync(git, repo, "config", "user.name", "t");
            await RunAsync(git, repo, "config", "commit.gpgsign", "false");
            await File.WriteAllTextAsync(Path.Combine(repo, "seed.txt"), "seed\n", ct);
            await RunAsync(git, repo, "add", "-A");
            await RunAsync(git, repo, "commit", "-q", "-m", "seed");
            await File.WriteAllTextAsync(Path.Combine(repo, "committed.txt"), "committed\n", ct);
            await RunAsync(git, repo, "add", "-A");
            await RunAsync(git, repo, "commit", "-q", "-m", "step commit");
            var sha = (await git.RevParseAsync(repo, "HEAD", ct))!;
            await File.WriteAllTextAsync(Path.Combine(repo, "worktree.txt"), "dirty delta\n", ct);
            await File.WriteAllTextAsync(Path.Combine(repo, "unrelated.txt"), "not part of the step\n", ct);

            var step = new TodoItem(
                "s1",
                "session",
                "Implement change",
                TodoStatus.Done,
                null,
                0,
                DateTimeOffset.UtcNow,
                CommitId: sha,
                Artifacts:
                [
                    new TodoArtifact(TodoArtifactKind.Commit, sha),
                    new TodoArtifact(TodoArtifactKind.Change, "worktree.txt"),
                ]);
            var request = ReviewRunner.StepChangeSetRequest(step, repo, "session");
            Assert.Equal(["worktree.txt"], request.WorktreePaths);
            var scope = Assert.IsType<ReviewScope.CommitSet>(request.Scope);
            Assert.Equal([sha], scope.Revisions);

            var source = new ForgeReviewChangeSetSource(git, new FixedCommitScopes(SessionCommitScope.Own(repo, [])));
            var built = await source.BuildAsync(request, ct);

            var changeSet = Assert.IsType<ReviewChangeSet>(built.ChangeSet);
            Assert.True(changeSet.IncludesWorktree);
            Assert.Equal(["worktree.txt"], changeSet.WorktreePaths);
            Assert.Equal(["committed.txt", "worktree.txt"], changeSet.Files.Order(StringComparer.Ordinal));

            var package = ReviewPackageText.Render(ReviewRunner.StepBrief(step, null), changeSet);
            Assert.Contains("plus the working tree changes in worktree.txt", package, StringComparison.Ordinal);
            Assert.Contains("\"base\": \"", package, StringComparison.Ordinal);
            Assert.Contains("git_diff {\"uncommitted\": true, \"paths\": [\"worktree.txt\"]}", package, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    }

    private static async Task RunAsync(GitCli git, string repo, params string[] args)
    {
        var result = await git.RunAsync(repo, args, TestContext.Current.CancellationToken);
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }
}
