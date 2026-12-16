using System.Diagnostics;
using Forge.Abstractions;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

public sealed class GitDiffToolTests : IDisposable
{
    private const string Session = "s1";
    // The one budget the diff read shares with every other tool answer.
    private const int MaxChars = OutputBudget.DefaultInlineChars;
    private readonly string repo = TempDirectories.Create("forge-diffcap-");
    private readonly GitTools tools;

    public GitDiffToolTests()
    {
        tools = new GitTools(new GitCli(), new GitToolSettings());
        Directory.CreateDirectory(repo);
        Run("init", "-q", "-b", "main");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "base.txt"), "base\n");
        Run("add", "-A");
        Run("commit", "-q", "-m", "init");
        Run("checkout", "-q", "-b", "feature");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        TempDirectories.Delete(repo);
    }

    private string Run(params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        using var p = Process.Start(info)!;
        // stderr is drained on its own task first: a full stderr pipe would block the child while stdout is still being read.
        var stderr = p.StandardError.ReadToEndAsync();
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)} exited {p.ExitCode}: {stderr.GetAwaiter().GetResult()}");
        return stdout;
    }

    private void Commit(string name, int lines)
    {
        File.WriteAllText(Path.Combine(repo, name), string.Concat(Enumerable.Range(0, lines).Select(i => $"line {i} of {name} xxxxxxxxxxxxxxxxxxxxxxxx\n")));
        Run("add", "-A");
        Run("commit", "-q", "-m", name);
    }

    private async Task<string> Diff(string json = "{}")
    {
        var result = await tools.Diff.InvokeAsync(new ToolCall("c", GitTools.DiffName, json), new ToolContext(Session, repo), CancellationToken.None);
        Assert.False(result.IsError, result.Content);
        return result.Content;
    }

    [Fact]
    public async Task A_small_diff_is_shown_whole()
    {
        Commit("a.txt", 5);
        Commit("b.txt", 5);

        var text = await Diff();

        Assert.Contains("line 0 of a.txt", text);
        Assert.Contains("line 0 of b.txt", text);
        Assert.DoesNotContain("not shown yet", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_oversized_diff_names_the_files_it_left_out_and_a_paths_read_shows_them()
    {
        Commit("a.txt", 300);
        Commit("b.txt", 300);
        Commit("c.txt", 300);

        var text = await Diff();

        Assert.True(text.Length <= MaxChars, $"length {text.Length}");
        Assert.Contains("files shown", text);
        var footer = text[text.IndexOf("files shown", StringComparison.Ordinal)..];
        var leftOut = new List<string>();
        foreach (var file in (string[])["a.txt", "b.txt", "c.txt"])
        {
            if (footer.Contains(file, StringComparison.Ordinal))
            {
                leftOut.Add(file);
            }
        }

        Assert.NotEmpty(leftOut);
        Assert.Contains($"{3 - leftOut.Count} of 3 files shown", text);

        foreach (var file in leftOut)
        {
            var narrowed = await Diff($$"""{"paths":["{{file}}"]}""");
            Assert.Contains($"line 299 of {file}", narrowed);
            Assert.DoesNotContain("files shown", narrowed);
        }
    }

    [Fact]
    public async Task A_single_file_larger_than_the_cap_is_still_shown_whole()
    {
        Commit("big.txt", 2_000);

        var text = await Diff();

        Assert.True(text.Length > MaxChars);
        Assert.Contains("line 1999 of big.txt", text);
        // Longer than the spill threshold: the model may only get a preview, so the note points at the artifact.
        Assert.Contains("read_artifact", text);
    }

    [Fact]
    public async Task A_paths_read_narrows_the_diff_and_statOnly_gives_line_counts()
    {
        Commit("a.txt", 5);
        Commit("b.txt", 5);

        var narrowed = await Diff("""{"paths":["a.txt"]}""");
        Assert.Contains("line 0 of a.txt", narrowed);
        Assert.DoesNotContain("b.txt", narrowed);

        var stat = await Diff("""{"statOnly":true}""");
        Assert.Contains("a.txt | +5 -0", stat);
        Assert.Contains("b.txt | +5 -0", stat);
        Assert.DoesNotContain("@@", stat);
    }

    [Fact]
    public async Task A_file_changed_in_a_commit_and_in_the_worktree_is_one_unit()
    {
        Commit("a.txt", 5);
        File.AppendAllText(Path.Combine(repo, "a.txt"), "extra\n");

        var text = await Diff();

        Assert.Contains("# committed", text);
        Assert.Contains("# uncommitted", text);
        Assert.Contains("extra", text);
    }

    [Fact]
    public async Task A_rename_shows_its_old_and_new_path()
    {
        Run("checkout", "-q", "main");
        Commit("old.txt", 30);
        Run("checkout", "-q", "feature");
        Run("merge", "-q", "main");
        Run("mv", "old.txt", "new.txt");
        Run("commit", "-q", "-m", "rename");

        var text = await Diff();

        Assert.Contains("rename from old.txt", text);
        Assert.Contains("rename to new.txt", text);
    }
}
