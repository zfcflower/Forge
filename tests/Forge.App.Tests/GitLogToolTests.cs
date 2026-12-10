using System.Diagnostics;
using Forge.Abstractions;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// git_log with patch and paths is how both sides of a conflict are read before it is resolved: the PR syncing guidance and
/// git_sync point at it, and shell refuses <c>git log</c> in favour of this tool, so without it that guidance had no way to run.
/// </summary>
public sealed class GitLogToolTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-gitlog-");
    private readonly GitTools tools;

    public GitLogToolTests()
    {
        tools = new GitTools(new GitCli(), new GitToolSettings(), new GitReviewLedger());
        Directory.CreateDirectory(repo);
        Run("init", "-q", "-b", "main");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        Commit("a.txt", "alpha one\n", "add a");
        Commit("b.txt", "beta one\n", "add b");
        Commit("a.txt", "alpha two\n", "change a");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        TempDirectories.Delete(repo);
    }

    [Fact]
    public async Task Patch_with_paths_shows_only_the_commits_and_diffs_of_that_file()
    {
        var text = await Log("""{"paths":["a.txt"],"patch":true}""");

        Assert.Contains("change a", text, StringComparison.Ordinal);
        Assert.Contains("add a", text, StringComparison.Ordinal);
        Assert.Contains("-alpha one", text, StringComparison.Ordinal);
        Assert.Contains("+alpha two", text, StringComparison.Ordinal);
        Assert.DoesNotContain("add b", text, StringComparison.Ordinal);
        Assert.DoesNotContain("b.txt", text, StringComparison.Ordinal);
        // Newest first, one header per commit.
        Assert.True(
            text.IndexOf("change a", StringComparison.Ordinal) < text.IndexOf("add a", StringComparison.Ordinal),
            text);
    }

    [Fact]
    public async Task Without_patch_paths_still_narrow_the_subject_list()
    {
        var text = await Log("""{"paths":["b.txt"]}""");

        var line = Assert.Single(text.Split('\n'));
        Assert.EndsWith(" add b", line, StringComparison.Ordinal);
    }

    private async Task<string> Log(string json)
    {
        var result = await tools.Log.InvokeAsync(new ToolCall("c", GitTools.LogName, json), new ToolContext("s1", repo), CancellationToken.None);
        Assert.False(result.IsError, result.Content);
        return result.Content;
    }

    private void Commit(string name, string content, string message)
    {
        File.WriteAllText(Path.Combine(repo, name), content);
        Run("add", "-A");
        Run("commit", "-q", "-m", message);
    }

    private void Run(params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in args)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        // stderr is drained on its own task first: a full stderr pipe would block the child while stdout is still being read.
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} exited {process.ExitCode}: {stderr.GetAwaiter().GetResult()}");
    }
}
