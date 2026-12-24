using Forge.Abstractions;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The new-workspace entry must ask for the required environment before it reads the repository: the repository probe needs
/// git itself, so a gate placed after it would never surface the prompt when git is missing.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ProjectTreeEnvironmentGateTests
{
    [Fact]
    public Task New_workspace_checks_the_required_environment_before_reading_the_repository() => SharedUi.RunAsync(async () =>
    {
        var treeRoot = TempDirectories.Create("forge-tree-gate-");
        try
        {
            using var tree = await ProjectTreeHarness.CreateAsync(treeRoot, []);
            var checks = 0;
            tree.EnsureRequiredEnvironment = _ =>
            {
                checks++;
                return Task.FromResult(false);
            };
            var statusBefore = tree.StatusText;

            var project = new ProjectInfo("project", "repo", treeRoot, ProjectKind.Repository, 0, DateTimeOffset.UnixEpoch);
            await tree.NewWorkspaceAsync(project, TestContext.Current.CancellationToken);

            Assert.Equal(1, checks);
            Assert.Equal(statusBefore, tree.StatusText);
            Assert.Empty(tree.Sections[0].Children);
        }
        finally
        {
            TempDirectories.Delete(treeRoot);
        }
    });
}
