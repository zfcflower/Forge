using System.Diagnostics;
using Forge.Abstractions;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

public sealed class GitDiffToolTests : IDisposable
{
    private const string Session = "s1";
    // The one UTF-8 byte budget the diff read shares with every other tool answer.
    private const int MaxBytes = OutputBudget.DefaultInlineBytes;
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

    private string Run(params string[] args) => RunIn(repo, args);

    private static string RunIn(string directory, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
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
    public async Task Scope_arguments_read_one_commit_a_range_and_only_the_worktree()
    {
        var first = Run("rev-parse", "HEAD").Trim();
        Commit("a.txt", 3);
        var second = Run("rev-parse", "HEAD").Trim();
        Commit("b.txt", 3);
        File.WriteAllText(Path.Combine(repo, "b.txt"), "worktree change\n");

        var commit = await Diff($$"""{"commit":"{{second}}"}""");
        Assert.Contains("line 0 of a.txt", commit);
        Assert.DoesNotContain("line 0 of b.txt", commit);
        Assert.DoesNotContain("worktree change", commit);
        Assert.Contains($"# committed, commit {second}", commit);

        var range = await Diff($$"""{"base":"{{first}}","to":"{{second}}"}""");
        Assert.Contains("line 0 of a.txt", range);
        Assert.DoesNotContain("line 0 of b.txt", range);
        Assert.DoesNotContain("worktree change", range);

        var worktree = await Diff("""{"uncommitted":true}""");
        Assert.Contains("worktree change", worktree);
        Assert.DoesNotContain("line 0 of a.txt", worktree);
    }

    [Fact]
    public async Task Scope_arguments_are_validated_before_git_reads_anything()
    {
        async Task<string> Error(string json)
        {
            var result = await tools.Diff.InvokeAsync(
                new ToolCall("c", GitTools.DiffName, json),
                new ToolContext(Session, repo),
                CancellationToken.None);
            Assert.True(result.IsError, result.Content);
            return result.Content;
        }

        Assert.Equal(
            ToolArgumentError.Refusal("git_diff", "'base' takes one revision, not a range; pass base and to separately."),
            await Error("""{"base":"main..HEAD"}"""));
        Assert.Equal(
            ToolArgumentError.Refusal("git_diff", "to needs base (to read one commit, use commit)."),
            await Error("""{"to":"HEAD"}"""));
        Assert.Equal(
            ToolArgumentError.Refusal("git_diff", "commit cannot be combined with base or to."),
            await Error("""{"commit":"HEAD","base":"main"}"""));
        Assert.Equal(
            ToolArgumentError.Refusal("git_diff", "uncommitted cannot be combined with base, to or commit."),
            await Error("""{"uncommitted":true,"commit":"HEAD"}"""));
        Assert.Equal("Commit 'no-such-commit' does not exist in this repository.", await Error("""{"commit":"no-such-commit"}"""));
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
    public async Task The_loop_budget_bounds_a_diff_answer()
    {
        Commit("a.txt", 25);
        Commit("b.txt", 25);

        var result = await tools.Diff.InvokeAsync(
            new ToolCall("c", GitTools.DiffName, "{}"),
            new ToolContext(Session, repo) { Budget = OutputBudget.Create(2_000, 100) },
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        Assert.True(result.SelfBounded);
        Assert.True(OutputText.ByteCount(result.Content) <= 2_000, $"bytes {OutputText.ByteCount(result.Content)}");
        Assert.True(OutputText.LineCount(result.Content) <= 100, $"lines {OutputText.LineCount(result.Content)}");
        Assert.Contains("1 of 2 files shown", result.Content, StringComparison.Ordinal);
        Assert.Contains("capped at about 2000 bytes", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bounded_diff_is_self_bounded_and_an_oversized_single_file_is_left_for_the_loop()
    {
        Commit("a.txt", 5);
        Commit("b.txt", 5);
        var small = await tools.Diff.InvokeAsync(
            new ToolCall("c", GitTools.DiffName, "{}"), new ToolContext(Session, repo), CancellationToken.None);
        Assert.True(small.SelfBounded);

        Commit("big.txt", 2_000);
        var single = await new GitTools(new GitCli(), new GitToolSettings { InlineBytes = static () => 4_000 }).Diff.InvokeAsync(
            new ToolCall("c", GitTools.DiffName, """{"paths":["big.txt"]}"""),
            new ToolContext(Session, repo),
            CancellationToken.None);
        Assert.False(single.IsError, single.Content);
        Assert.True(OutputText.ByteCount(single.Content) > 4_000);
        Assert.False(single.SelfBounded);
    }

    [Fact]
    public async Task An_oversized_diff_names_the_files_it_left_out_and_a_paths_read_shows_them()
    {
        Commit("a.txt", 500);
        Commit("b.txt", 500);
        Commit("c.txt", 500);

        var text = await Diff();

        Assert.True(OutputText.ByteCount(text) <= MaxBytes, $"bytes {OutputText.ByteCount(text)}");
        Assert.True(OutputText.LineCount(text) <= OutputBudget.DefaultMaxLines);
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
            Assert.Contains($"line 499 of {file}", narrowed);
            Assert.DoesNotContain("files shown", narrowed);
        }
    }

    [Fact]
    public async Task Cjk_diff_text_is_capped_by_utf8_bytes_and_keeps_complete_files()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), string.Join('\n', Enumerable.Repeat(new string('中', 30), 10)) + "\n");
        File.WriteAllText(Path.Combine(repo, "b.txt"), string.Join('\n', Enumerable.Repeat(new string('文', 30), 10)) + "\n");
        File.WriteAllText(Path.Combine(repo, "c.txt"), string.Join('\n', Enumerable.Repeat(new string('文', 30), 10)) + "\n");
        Run("add", "-A");
        Run("commit", "-q", "-m", "cjk");
        // Two ~1,036-byte blocks fit the 2,200-byte budget alone, but not once the ~150-byte left-out footer is counted:
        // the answer drops to the first complete file and says one of three is shown.
        var cjk = new GitTools(new GitCli(), new GitToolSettings { InlineBytes = static () => 2_200 });

        var result = await cjk.Diff.InvokeAsync(new ToolCall("c", GitTools.DiffName, "{}"), new ToolContext(Session, repo), CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        Assert.True(OutputText.ByteCount(result.Content) <= 2_200, $"bytes {OutputText.ByteCount(result.Content)}");
        Assert.Contains(new string('中', 30), result.Content);
        Assert.DoesNotContain(new string('文', 30), result.Content);
        Assert.Contains("1 of 3 files shown", result.Content);
        Assert.Contains("capped at about 2200 bytes", result.Content);
        var footer = result.Content[result.Content.IndexOf("files shown", StringComparison.Ordinal)..];
        Assert.Contains("b.txt", footer);
        Assert.Contains("c.txt", footer);
    }

    [Fact]
    public async Task The_line_budget_counts_complete_files_and_the_left_out_footer()
    {
        Commit("a.txt", 50);
        Commit("b.txt", 50);
        Commit("c.txt", 50);
        // Two 56-line blocks fit 114 lines alone; the 3-line footer pushes the answer over, so only the first file stays.
        var limited = new GitTools(
            new GitCli(),
            new GitToolSettings { InlineBytes = static () => 1_000_000, MaxLines = static () => 114 });

        var result = await limited.Diff.InvokeAsync(
            new ToolCall("c", GitTools.DiffName, "{}"),
            new ToolContext(Session, repo),
            CancellationToken.None);

        Assert.False(result.IsError, result.Content);
        Assert.True(OutputText.LineCount(result.Content) <= 114, $"lines {OutputText.LineCount(result.Content)}");
        Assert.Contains("line 49 of a.txt", result.Content);
        Assert.DoesNotContain("line 49 of b.txt", result.Content);
        Assert.DoesNotContain("line 0 of c.txt", result.Content);
        Assert.Contains("1 of 3 files shown", result.Content);
        Assert.Contains("and 114 lines", result.Content);
        var footer = result.Content[result.Content.IndexOf("files shown", StringComparison.Ordinal)..];
        Assert.Contains("b.txt", footer);
        Assert.Contains("c.txt", footer);
    }

    [Fact]
    public async Task A_single_file_larger_than_the_cap_is_still_shown_whole()
    {
        Commit("big.txt", 2_000);

        var text = await Diff();

        Assert.True(OutputText.ByteCount(text) > MaxBytes);
        Assert.Contains("line 1999 of big.txt", text);
        // Longer than the spill threshold: the model may only get a preview, and the loop saves over-budget output to a file.
        Assert.Contains("it may arrive as a preview; full output is saved to a file when over budget", text);
        Assert.Contains($"longer than {MaxBytes} bytes", text);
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

        var stat = await Diff("""{"statOnly":true}""");
        Assert.Contains("  old.txt => new.txt | +0 -0", stat);
    }

    [Fact]
    public async Task Stat_only_counts_lines_even_when_the_diff_exceeds_the_capture_limit()
    {
        Commit("big.txt", 40);
        var capped = new GitTools(new GitCli { MaxCapturedCharacters = 200 }, new GitToolSettings());

        var stat = await capped.Diff.InvokeAsync(
            new ToolCall("c", GitTools.DiffName, """{"statOnly":true}"""),
            new ToolContext(Session, repo),
            CancellationToken.None);
        Assert.False(stat.IsError, stat.Content);
        Assert.Contains("  big.txt | +40 -0", stat.Content);
        Assert.Contains("  1 file(s), +40 -0", stat.Content);
        Assert.DoesNotContain("@@", stat.Content);

        var text = await capped.Diff.InvokeAsync(
            new ToolCall("c2", GitTools.DiffName, "{}"),
            new ToolContext(Session, repo),
            CancellationToken.None);
        Assert.True(text.IsError);
        Assert.Contains("larger than git's capture limit", text.Content);
    }

    [Fact]
    public async Task Stat_only_marks_binary_files_and_lists_untracked_ones()
    {
        File.WriteAllBytes(Path.Combine(repo, "bin.dat"), [0, 1, 2, 3, 0, 5]);
        Run("add", "bin.dat");
        Run("commit", "-q", "-m", "bin");
        File.WriteAllText(Path.Combine(repo, "new.txt"), "one\ntwo\nthree\n");

        var stat = await Diff("""{"statOnly":true}""");

        Assert.Contains("  bin.dat | binary", stat);
        Assert.Contains("  1 file(s), +0 -0", stat);
        Assert.Contains("  new.txt | +3 -0", stat);
        Assert.DoesNotContain("@@", stat);
    }

    [Fact]
    public async Task Stat_only_counts_an_unborn_repository_once_per_path()
    {
        var unborn = TempDirectories.Create("forge-diff-unborn-");
        try
        {
            RunIn(unborn, "init", "-q", "-b", "main");
            RunIn(unborn, "config", "user.email", "t@t");
            RunIn(unborn, "config", "user.name", "t");
            RunIn(unborn, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(unborn, "staged.txt"), "1\n2\n3\n");
            RunIn(unborn, "add", "staged.txt");
            File.AppendAllText(Path.Combine(unborn, "staged.txt"), "4\n");
            File.WriteAllText(Path.Combine(unborn, "loose.txt"), "a\nb\n");

            var result = await tools.Diff.InvokeAsync(
                new ToolCall("c", GitTools.DiffName, """{"statOnly":true}"""),
                new ToolContext(Session, unborn),
                CancellationToken.None);

            Assert.False(result.IsError, result.Content);
            Assert.Contains("# uncommitted\n", result.Content);
            Assert.Contains("  staged.txt | +4 -0", result.Content);
            Assert.Contains("  loose.txt | +2 -0", result.Content);
            Assert.Contains("  2 file(s), +6 -0", result.Content);
        }
        finally
        {
            TempDirectories.Delete(unborn);
        }
    }
}
