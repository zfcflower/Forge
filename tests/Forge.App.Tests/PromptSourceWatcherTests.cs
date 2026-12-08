using Forge.App.Agents;
using Xunit;

namespace Forge.App.Tests;

// Which paths count as a prompt source. The signalling side (a real FileSystemWatcher: a folder created after Arm, one
// signal per Arm, Dispose not waiting on a running handler) has no test host here — it needs an injection point for
// change events, and a test that waits on the OS notifier's own timing is not a test.
public sealed class PromptSourceWatcherTests
{
    private const string Root = "/work/.forge";

    [Theory]
    [InlineData("agents/scout.md", true)]
    [InlineData("commands/x.md", true)]
    [InlineData("prompts/a/b.md", true)]
    [InlineData("skills/s/helper.py", true)]
    [InlineData("agents/scout.bak", false)]
    [InlineData("agents", true)]
    [InlineData("skills", true)]
    [InlineData("AGENTS.md", true)]
    [InlineData("logs/today.md", false)]
    [InlineData("sessions/x.db", false)]
    public void Relevant_accepts_prompt_sources_and_whole_folder_events(string relative, bool expected)
    {
        Assert.Equal(expected, PromptSourceWatcher.Relevant(Root, Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar))));
    }

    [Fact]
    public void Multiple_watchers_for_the_same_directories_share_OS_watchers_and_release_them_on_dispose()
    {
        var temp = TempDirectories.Create("prompt-watcher-share");
        try
        {
            var userDir = Path.Combine(temp, "user");
            var workspaceDir = Path.Combine(temp, "workspace");
            Directory.CreateDirectory(Path.Combine(userDir, "skills"));
            Directory.CreateDirectory(Path.Combine(workspaceDir, ".forge", "skills"));

            Assert.Equal(0, PromptSourceWatcher.ActiveOsWatcherCountFor(temp));
            using (var first = new PromptSourceWatcher(userDir, workspaceDir))
            {
                var afterFirst = PromptSourceWatcher.ActiveOsWatcherCountFor(temp);
                Assert.True(afterFirst > 0);

                // Trailing separators normalize to the same shared OS watcher key.
                using (var second = new PromptSourceWatcher(userDir + Path.DirectorySeparatorChar, workspaceDir + Path.DirectorySeparatorChar))
                using (var third = new PromptSourceWatcher(userDir, workspaceDir))
                {
                    Assert.Equal(afterFirst, PromptSourceWatcher.ActiveOsWatcherCountFor(temp));
                }

                // Disposing two subscribers keeps the shared OS watchers alive while the first remains active.
                Assert.Equal(afterFirst, PromptSourceWatcher.ActiveOsWatcherCountFor(temp));
            }

            Assert.Equal(0, PromptSourceWatcher.ActiveOsWatcherCountFor(temp));
        }
        finally
        {
            TempDirectories.Delete(temp);
        }
    }
}
