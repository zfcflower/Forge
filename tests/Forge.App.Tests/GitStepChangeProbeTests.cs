// forge-core-sessions/R3: an agent session's step gate judges only its own paths' status and fingerprint.
using System.Diagnostics;
using Forge.Abstractions;
using Forge.App.Git;
using Forge.Core.Tools;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

public sealed class GitStepChangeProbeTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-probe-");
    private readonly GitCli git = new();

    public GitStepChangeProbeTests()
    {
        Directory.CreateDirectory(repo);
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

    private Task<StepChangeProbe> Probe() =>
        Probe(SessionCommitScope.Root(repo));

    private Task<StepChangeProbe> Probe(SessionCommitScope scope) =>
        new GitStepChangeProbe(git, new FixedCommitScopes(scope))
            .ProbeAsync("s1", repo, CancellationToken.None);

    [Fact]
    public async Task Unchanged_worktree_is_clean_with_stable_tree()
    {
        var first = await Probe();
        var second = await Probe();
        Assert.Equal(StepChangeState.Clean, first.State);
        Assert.False(string.IsNullOrEmpty(first.Tree));
        Assert.Equal(first.Tree, second.Tree);
    }

    [Fact]
    public async Task Editing_a_file_makes_it_dirty_and_changes_the_tree()
    {
        var before = await Probe();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        var after = await Probe();
        Assert.Equal(StepChangeState.Dirty, after.State);
        Assert.NotEqual(before.Tree, after.Tree);
    }

    [Fact]
    public async Task Untracked_file_counts_as_dirty()
    {
        File.WriteAllText(Path.Combine(repo, "new.txt"), "x");
        Assert.Equal(StepChangeState.Dirty, (await Probe()).State);
    }

    [Fact]
    public async Task Committing_the_edit_keeps_the_same_tree_and_turns_clean()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        var dirty = await Probe();
        Run("add", "-A");
        Run("commit", "-q", "-m", "edit");
        var clean = await Probe();
        Assert.Equal(StepChangeState.Clean, clean.State);
        Assert.Equal(dirty.Tree, clean.Tree);
    }

    [Fact]
    public async Task Reverting_an_edit_restores_the_original_tree()
    {
        var before = await Probe();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        Assert.Equal(before.Tree, (await Probe()).Tree);
    }

    [Fact]
    public async Task Probe_does_not_stage_anything()
    {
        File.WriteAllText(Path.Combine(repo, "new.txt"), "x");
        await Probe();

        // The index stays empty: the new file is reported untracked ("??"), never staged ("A ").
        Assert.Equal("?? new.txt", Run("status", "--porcelain", "--untracked-files=all").Trim());
    }

    [Fact]
    public async Task An_edit_outside_the_session_paths_leaves_clean_with_the_same_tree()
    {
        var scope = SessionCommitScope.Own(repo, ["a.txt"]);
        var before = await Probe(scope);
        Assert.Equal(StepChangeState.Clean, before.State);

        File.WriteAllText(Path.Combine(repo, "b.txt"), "another session's work");
        var after = await Probe(scope);

        Assert.Equal(StepChangeState.Clean, after.State);
        Assert.Equal(before.Tree, after.Tree);
    }

    [Fact]
    public async Task An_edit_inside_the_session_paths_turns_dirty_and_moves_the_tree()
    {
        var scope = SessionCommitScope.Own(repo, ["a.txt"]);
        var before = await Probe(scope);

        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");
        var after = await Probe(scope);

        Assert.Equal(StepChangeState.Dirty, after.State);
        Assert.NotEqual(before.Tree, after.Tree);
    }

    [Fact]
    public async Task A_commit_elsewhere_does_not_move_an_owned_scope_tree()
    {
        var scope = SessionCommitScope.Own(repo, ["a.txt"]);
        var before = await Probe(scope);
        var headBefore = Run("rev-parse", "HEAD").Trim();

        File.WriteAllText(Path.Combine(repo, "b.txt"), "another session's work");
        Run("add", "-A");
        Run("commit", "-q", "-m", "someone else");

        var after = await Probe(scope);

        // The commit really landed elsewhere in the same worktree, yet the owned fingerprint did not move.
        Assert.NotEqual(headBefore, Run("rev-parse", "HEAD").Trim());
        Assert.Equal(StepChangeState.Clean, after.State);
        Assert.Equal(before.Tree, after.Tree);
    }
}
