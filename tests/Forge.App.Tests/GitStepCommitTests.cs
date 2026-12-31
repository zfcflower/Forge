using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The exact-path step commit behind the work-window reconciler: it stages and commits only the proven delta (literal
/// filenames, additions and deletions), snapshots the real index before touching it, and restores that snapshot whenever
/// the commit does not land, so the user's staged work is never mutated or swept into a step.
/// </summary>
public sealed class GitStepCommitTests
{
    [Fact]
    public async Task Exact_commit_commits_only_the_named_paths_and_keeps_the_users_staged_work()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "impl.ts"), "export {};\n", ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "mine.ts"), "export const mine = 1;\n", ct);
        await f.GitAsync(ct, "add", "--", "mine.ts");

        var commit = await f.Git.TryCommitPathsExactAsync(f.Repo, ["impl.ts"], "feat: step", ct);

        Assert.NotNull(commit);
        Assert.Equal(commit, await f.GitTextAsync(ct, "rev-parse", "HEAD"));
        Assert.Equal("impl.ts", await f.GitTextAsync(ct, "show", "--name-only", "--format=", commit!));
        Assert.Equal("mine.ts", await f.GitTextAsync(ct, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task A_failed_commit_restores_the_index_snapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "impl.ts"), "export {};\n", ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "mine.ts"), "export const mine = 1;\n", ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "intent.txt"), "later\n", ct);
        await f.GitAsync(ct, "add", "--", "mine.ts");
        await f.GitAsync(ct, "add", "-N", "--", "intent.txt");
        await f.GitAsync(ct, "config", "gpg.format", "openpgp");
        await f.GitAsync(ct, "config", "commit.gpgsign", "true");
        await f.GitAsync(ct, "config", "gpg.program", Path.Combine(f.Root, "no-such-gpg"));
        var head = await f.GitTextAsync(ct, "rev-parse", "HEAD");

        var commit = await f.Git.TryCommitPathsExactAsync(f.Repo, ["impl.ts"], "feat: step", ct);

        Assert.Null(commit);
        Assert.Equal(head, await f.GitTextAsync(ct, "rev-parse", "HEAD"));
        Assert.Equal("mine.ts", await f.GitTextAsync(ct, "diff", "--cached", "--name-only"));
        Assert.Equal("intent.txt", await f.GitTextAsync(ct, "ls-files", "--", "intent.txt"));
        Assert.Equal(
            [" A intent.txt", " M impl.ts", "A  mine.ts"],
            (await f.GitRawAsync(ct, "status", "--porcelain", "--untracked-files=no"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Order(StringComparer.Ordinal)
                .ToArray());
    }

    [Fact]
    public async Task Exact_commit_returns_null_for_a_clean_path_and_leaves_the_index_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "mine.ts"), "export const mine = 1;\n", ct);
        await f.GitAsync(ct, "add", "--", "mine.ts");
        var head = await f.GitTextAsync(ct, "rev-parse", "HEAD");

        var commit = await f.Git.TryCommitPathsExactAsync(f.Repo, ["README.md"], "feat: step", ct);

        Assert.Null(commit);
        Assert.Equal(head, await f.GitTextAsync(ct, "rev-parse", "HEAD"));
        Assert.Equal("mine.ts", await f.GitTextAsync(ct, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task Exact_commit_stages_and_commits_a_deletion_and_an_addition()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        File.Delete(Path.Combine(f.Repo, "README.md"));
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "added.ts"), "export {};\n", ct);

        var commit = await f.Git.TryCommitPathsExactAsync(f.Repo, ["README.md", "added.ts"], "feat: step", ct);

        Assert.NotNull(commit);
        Assert.Equal(
            ["A\tadded.ts", "D\tREADME.md"],
            (await f.GitTextAsync(ct, "show", "--name-status", "--format=", commit!))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Order(StringComparer.Ordinal)
                .ToArray());
        Assert.Equal(string.Empty, await f.GitTextAsync(ct, "status", "--porcelain"));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(string root)
        {
            Root = root;
            Repo = Path.Combine(root, "repo");
            Git = new GitCli();
        }

        public string Root { get; }

        public string Repo { get; }

        public GitCli Git { get; }

        public static async Task<Fixture> CreateAsync(CancellationToken ct)
        {
            var fixture = new Fixture(TempDirectories.Create("forge-git-step-"));
            Directory.CreateDirectory(fixture.Repo);
            await fixture.GitAsync(ct, "init", "-q", "-b", "main");
            await fixture.GitAsync(ct, "config", "user.email", "t@t");
            await fixture.GitAsync(ct, "config", "user.name", "t");
            await fixture.GitAsync(ct, "config", "commit.gpgsign", "false");
            await File.WriteAllTextAsync(Path.Combine(fixture.Repo, "README.md"), "seed\n", ct);
            await File.WriteAllTextAsync(Path.Combine(fixture.Repo, "impl.ts"), "export const seed = 1;\n", ct);
            await fixture.GitAsync(ct, "add", "-A");
            await fixture.GitAsync(ct, "commit", "-q", "-m", "init");
            return fixture;
        }

        public async Task GitAsync(CancellationToken ct, params string[] args)
        {
            var result = await Git.RunAsync(Repo, args, ct);
            Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
        }

        public async Task<string> GitTextAsync(CancellationToken ct, params string[] args)
        {
            var result = await Git.RunAsync(Repo, args, ct);
            Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
            return result.StandardOutput.Trim();
        }

        public async Task<string> GitRawAsync(CancellationToken ct, params string[] args)
        {
            var result = await Git.RunAsync(Repo, args, ct);
            Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
            return result.StandardOutput.Replace("\r\n", "\n").TrimEnd('\n');
        }

        public ValueTask DisposeAsync()
        {
            TempDirectories.Delete(Root);
            return ValueTask.CompletedTask;
        }
    }
}
