using System.Diagnostics;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Storage;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The rules <c>src/Forge.Workspace/SPEC.md</c> states, held to: each case carries the <c>forge-workspace/R{n}</c> name of
/// the rule it protects, which is what the spec's own traceability case links a rule to its test by. They assert what a
/// caller can observe — the commit a push published, the text a refusal prints, the integer a column stores — not how the
/// class is written.<para>
/// They run alone (the collection is not parallelised) because one of them sets <c>GIT_DIR</c> in this process to prove a
/// child git does not inherit it; in parallel that variable would redirect another class's git, too.
/// </para>
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The xunit collection-definition convention names these classes after the collection they define; the suffix is the framework's vocabulary, not a type hierarchy.")]
public sealed class WorkspaceRuleCollection
{
    public const string Name = "workspace-rules";
}

/// <summary>R1–R3: how every git call is made, what a remote failure is, and what an over-long read is.</summary>
[Collection(WorkspaceRuleCollection.Name)]
public sealed class WorkspaceRuleGitTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-rule-git-");
    private readonly GitCli git = new();

    public void Dispose() => WorkspaceRuleGit.DeleteTree(root);

    /// <summary>
    /// forge-workspace R1 「Git 走系统 git 命令行」: arguments reach git as separate values (a path with a space, and a path
    /// that starts with <c>-</c>, are each one pathspec rather than two tokens or an option), a revision that git would read
    /// as an option is refused before git runs, and the repository-location variables of this process do not decide which
    /// repository a child git reads.
    /// </summary>
    // forge-workspace/R1
    [Fact]
    public async Task Git_arguments_are_separate_values_and_the_parent_repository_variables_are_dropped()
    {
        var ct = TestContext.Current.CancellationToken;
        var repo = await WorkspaceRuleGit.InitRepositoryAsync(git, Path.Combine(root, "r1"), ct);
        File.WriteAllText(Path.Combine(repo, "a b.txt"), "one");
        File.WriteAllText(Path.Combine(repo, "-dash.txt"), "one");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "add", "-A");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "commit", "-q", "-m", "files");
        File.WriteAllText(Path.Combine(repo, "a b.txt"), "two");
        File.WriteAllText(Path.Combine(repo, "-dash.txt"), "two");

        // A shell would split on the space and read a leading '-' as an option; as argument-list values both are one path.
        var spaced = await git.GetDiffAsync(repo, new GitDiffOptions { Paths = ["a b.txt"] }, ct);
        Assert.Equal(["a b.txt"], spaced.Select(static file => file.NewPath));
        var dash = await git.GetDiffAsync(repo, new GitDiffOptions { Paths = ["-dash.txt"] }, ct);
        Assert.Equal(["-dash.txt"], dash.Select(static file => file.NewPath));

        // A revision is refused by the typed interface itself: the message is the whole explanation of why.
        var revision = await Assert.ThrowsAsync<ArgumentException>(
            () => git.GetLogAsync(repo, new GitLogOptions { Revision = "--all" }, ct));
        Assert.Equal("Revision", revision.ParamName);
        Assert.Equal(
            "'--all' is not a valid revision or ref: a leading '-' would be parsed as a git option. (Parameter 'Revision')",
            revision.Message);
        var descendant = await Assert.ThrowsAsync<ArgumentException>(() => git.IsAncestorAsync(repo, "HEAD", "-f", ct));
        Assert.Equal("descendant", descendant.ParamName);

        // GIT_DIR is what a plain child git inherits; the same variable set here must not redirect the Forge child.
        var decoy = await WorkspaceRuleGit.InitRepositoryAsync(git, Path.Combine(root, "r1-decoy"), ct, branch: "decoy");
        Assert.Equal("main", await git.GetCurrentBranchAsync(repo, ct));
        Environment.SetEnvironmentVariable("GIT_DIR", Path.Combine(decoy, ".git"));
        try
        {
            Assert.Equal("decoy", await RawGitAsync(repo, ct, "rev-parse", "--abbrev-ref", "HEAD"));
            Assert.Equal("main", await git.GetCurrentBranchAsync(repo, ct));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_DIR", null);
        }
    }

    /// <summary>
    /// forge-workspace R2 「远程操作失败不抛、推送永不裸 <c>--force</c>」: a rewrite of the remote branch needs a lease read
    /// fresh from that remote, so a plain push of a non-fast-forward and a push holding a stale lease are both refused and
    /// leave the remote where it was; a missing remote is a result, not an exception; only cancellation throws.
    /// </summary>
    // forge-workspace/R2
    [Fact]
    public async Task Pushing_rewrites_the_remote_only_under_a_fresh_lease_and_remote_failures_are_results()
    {
        var ct = TestContext.Current.CancellationToken;
        var (repo, _) = await WorkspaceRuleGit.InitRepositoryWithOriginAsync(git, root, "r2", ct);
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "checkout", "-q", "-b", "feat");
        File.WriteAllText(Path.Combine(repo, "feat.txt"), "feat");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "add", "-A");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "commit", "-q", "-m", "feat");

        var first = await git.PushAsync(repo, new GitPushOptions { Remote = "origin", Branch = "feat", ForceWithLease = true, ExpectedRemoteCommit = string.Empty }, ct: ct);
        Assert.True(first.Success, first.Message);
        var published = await git.LsRemoteAsync(repo, "origin", "feat", ct: ct);
        var firstTip = Assert.IsType<string>(published.Commit);

        // Rewrite the branch: the remote now holds a commit the local branch does not descend from.
        File.WriteAllText(Path.Combine(repo, "feat.txt"), "rewritten");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "commit", "-q", "-a", "--amend", "-m", "rewritten");
        var rewritten = await WorkspaceRuleGit.OutputAsync(git, repo, ct, "rev-parse", "HEAD");

        // No lease: git itself rejects a non-fast-forward. A bare --force would have moved the remote here.
        var plain = await git.PushAsync(repo, new GitPushOptions { Remote = "origin", Branch = "feat" }, ct: ct);
        Assert.Equal(GitRemoteFailureKind.NonFastForward, plain.Failure);
        Assert.StartsWith("Could not push feat to origin.", plain.Message, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(plain.StandardError));
        Assert.Equal(firstTip, (await git.LsRemoteAsync(repo, "origin", "feat", ct: ct)).Commit);

        // A lease that is not the tip the remote reports now: refused, nothing moved.
        var stale = await git.PushAsync(
            repo,
            new GitPushOptions { Remote = "origin", Branch = "feat", ForceWithLease = true, ExpectedRemoteCommit = firstTip[..^1] + (firstTip[^1] == '0' ? '1' : '0') },
            ct: ct);
        Assert.Equal(GitRemoteFailureKind.NonFastForward, stale.Failure);
        Assert.Equal(firstTip, (await git.LsRemoteAsync(repo, "origin", "feat", ct: ct)).Commit);

        // The lease read fresh from the remote is what a rewrite is allowed to use.
        var leased = await git.PushAsync(
            repo,
            new GitPushOptions { Remote = "origin", Branch = "feat", ForceWithLease = true, ExpectedRemoteCommit = firstTip },
            ct: ct);
        Assert.True(leased.Success, leased.Message);
        Assert.Equal(rewritten, (await git.LsRemoteAsync(repo, "origin", "feat", ct: ct)).Commit);

        // Nothing to update: git exits 0 without looking at the lease, so the tool has to check it itself.
        var upToDate = await git.PushAsync(
            repo,
            new GitPushOptions { Remote = "origin", Branch = "feat", ForceWithLease = true, ExpectedRemoteCommit = firstTip },
            ct: ct);
        Assert.Equal(GitRemoteFailureKind.NonFastForward, upToDate.Failure);
        Assert.Equal("Nothing was pushed, but the lease on origin/feat no longer holds; read the remote tip with ls-remote and retry.", upToDate.Message);
        Assert.Equal(rewritten, (await git.LsRemoteAsync(repo, "origin", "feat", ct: ct)).Commit);

        // An expected failure is a GitRemoteResult, never an exception.
        var missing = await git.LsRemoteAsync(repo, "missing", "feat", ct: ct);
        Assert.Equal(GitRemoteFailureKind.RemoteNotFound, missing.Result.Failure);
        Assert.Null(missing.Commit);

        // ... and only cancellation throws.
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => git.FetchAsync(repo, "origin", ct: new CancellationToken(canceled: true)));
    }

    /// <summary>
    /// forge-workspace R3 「捕获字节级且诚实」: an output cut off at the capture limit is never handed back as the whole
    /// structured answer — the typed read throws <see cref="GitOutputTruncatedException"/>, while the raw call reports that
    /// its text is only a prefix.
    /// </summary>
    // forge-workspace/R3
    [Fact]
    public async Task A_structured_read_past_the_capture_limit_throws_instead_of_returning_the_cut_text()
    {
        var ct = TestContext.Current.CancellationToken;
        var repo = await WorkspaceRuleGit.InitRepositoryAsync(git, Path.Combine(root, "r3"), ct);
        for (var i = 0; i < 20; i++)
        {
            File.WriteAllText(Path.Combine(repo, "a.txt"), i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await WorkspaceRuleGit.RunAsync(git, repo, ct, "commit", "-q", "-a", "-m", "commit " + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var limited = new GitCli { MaxCapturedCharacters = 200 };
        var raw = await limited.RunAsync(repo, ["log", "--format=%H"], ct);
        Assert.True(raw.Success);
        Assert.True(raw.IsTruncated);
        Assert.NotEmpty(raw.StandardOutput);

        var truncated = await Assert.ThrowsAsync<GitOutputTruncatedException>(
            () => limited.GetLogAsync(repo, new GitLogOptions { Limit = 50 }, ct));
        Assert.Equal(0, truncated.ExitCode);
        Assert.Contains("log", truncated.Arguments);
        Assert.EndsWith(
            " produced more output than the capture limit, so the result is incomplete.",
            truncated.Message,
            StringComparison.Ordinal);
    }

    /// <summary>A git child that inherits this process's environment, the way any other program's would.</summary>
    private static async Task<string> RawGitAsync(string directory, CancellationToken ct, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        var error = await process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed with exit code {process.ExitCode}: {error}{output}");
        return output.Trim();
    }
}

/// <summary>R5: what a worktree removal refuses to throw away, and what a creation and its rollback may delete.</summary>
[Collection(WorkspaceRuleCollection.Name)]
public sealed class WorkspaceRuleWorktreeTests : IDisposable
{
    private const string NoBaseline = "no base branch could be determined, so unmerged work cannot be ruled out; pass baseBranch explicitly or force the removal";

    private readonly string root = TempDirectories.Create("forge-rule-worktree-");
    private readonly GitCli git = new();

    public void Dispose() => WorkspaceRuleGit.DeleteTree(root);

    private WorktreeManager Manager => new(git, new WorktreeOptions { RootDirectory = Path.Combine(root, "worktrees") });

    /// <summary>
    /// forge-workspace R5 「Worktree 安全」: without force the removal is refused, in the rule's own words, when the worktree
    /// holds an uncommitted change, a commit that is not merged, a detached commit no ref contains, or when there is no base
    /// to judge the merge by — and the worktree is still there afterwards.
    /// </summary>
    // forge-workspace/R5
    [Theory]
    [InlineData("uncommitted")]
    [InlineData("unmerged")]
    [InlineData("detached")]
    [InlineData("no-baseline")]
    public async Task A_worktree_that_holds_work_is_not_removed_without_force(string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        var repo = scenario == "no-baseline"
            ? await WorkspaceRuleGit.InitRepositoryAsync(git, Path.Combine(root, "r5-" + scenario), ct, branch: "work")
            : await WorkspaceRuleGit.InitRepositoryAsync(git, Path.Combine(root, "r5-" + scenario), ct);
        var manager = Manager;
        var session = await manager.CreateAsync(repo, "refuse", ct: ct);

        string[] expected;
        string? baseBranch = "main";
        switch (scenario)
        {
            case "uncommitted":
                File.WriteAllText(Path.Combine(session.Path, "a.txt"), "dirty");
                expected = ["1 uncommitted change"];
                break;
            case "unmerged":
                File.WriteAllText(Path.Combine(session.Path, "b.txt"), "unmerged");
                await WorkspaceRuleGit.RunAsync(git, session.Path, ct, "add", "-A");
                await WorkspaceRuleGit.RunAsync(git, session.Path, ct, "commit", "-q", "-m", "unmerged");
                expected = ["1 commit not merged into 'main'"];
                break;
            case "detached":
                await WorkspaceRuleGit.RunAsync(git, session.Path, ct, "checkout", "-q", "--detach");
                File.WriteAllText(Path.Combine(session.Path, "c.txt"), "detached");
                await WorkspaceRuleGit.RunAsync(git, session.Path, ct, "add", "-A");
                await WorkspaceRuleGit.RunAsync(git, session.Path, ct, "commit", "-q", "-m", "detached");
                expected =
                [
                    $"HEAD is detached at '{await WorkspaceRuleGit.OutputAsync(git, session.Path, ct, "rev-parse", "HEAD")}' and is not contained in any branch, remote branch or tag",
                    "1 commit not merged into 'main'",
                ];
                break;
            default:
                baseBranch = null;
                expected = [NoBaseline];
                break;
        }

        Assert.Equal(expected, await manager.CheckRemovableAsync(repo, session.Path, baseBranch, ct));
        var refused = await Assert.ThrowsAsync<WorktreeRemovalRefusedException>(
            () => manager.RemoveAsync(repo, session.Path, baseBranch: baseBranch, ct: ct));
        Assert.Equal($"Refusing to remove worktree '{session.Path}': {string.Join("; ", expected)}", refused.Message);
        Assert.Equal(expected, refused.Reasons);
        Assert.True(Directory.Exists(session.Path), "the refused worktree was removed anyway");
        Assert.NotNull(await git.RevParseAsync(repo, "refs/heads/" + session.Branch, ct));
    }

    /// <summary>
    /// forge-workspace R5 「Worktree 安全」: a name, a directory or a worktree that already exists is stepped over or
    /// reported, never deleted; and the rollback of a failed creation deletes only the branch that <c>worktree add -b</c>
    /// created, only while it still sits at the commit it was created at, and only with <c>branch -d</c>.
    /// </summary>
    // forge-workspace/R5
    [Fact]
    public async Task Creating_never_deletes_what_exists_and_the_rollback_only_uses_branch_d()
    {
        var ct = TestContext.Current.CancellationToken;
        var repo = await WorkspaceRuleGit.InitRepositoryAsync(git, Path.Combine(root, "r5-create"), ct);
        var manager = Manager;

        // An existing branch is reported, not reused under another name and not deleted.
        var taken = await manager.CreateAsync(repo, "taken", "forge/taken", ct: ct);
        var exists = await Assert.ThrowsAsync<GitException>(() => manager.CreateAsync(repo, "taken", "forge/taken", ct: ct));
        Assert.Equal("Branch 'forge/taken' already exists. Choose a different branch name; an existing branch is never reused.", exists.Message);
        Assert.True(Directory.Exists(taken.Path));

        // An existing directory is stepped over: the session lands next to it and nothing inside it is touched.
        var busy = manager.ResolveWorktreePath(repo, "busy");
        Directory.CreateDirectory(busy);
        File.WriteAllText(Path.Combine(busy, "keep.txt"), "keep");
        var stepped = await manager.CreateAsync(repo, "busy", ct: ct);
        Assert.Equal("busy-2", stepped.Slug);
        Assert.Equal(stepped.Path, manager.ResolveWorktreePath(repo, "busy-2"));
        Assert.Equal(["keep.txt"], Directory.GetFiles(busy).Select(Path.GetFileName));

        // The branch this call created, still at the commit it created it at and merged: `branch -d` is allowed to remove it.
        var plain = await manager.CreateAsync(repo, "plain", ct: ct);
        await manager.RemoveAsync(repo, plain.Path, ct: ct);
        Assert.True(await manager.TryDeleteCreatedBranchAsync(plain, ct));
        Assert.Null(await git.RevParseAsync(repo, "refs/heads/" + plain.Branch, ct));

        // A branch that moved since it was created is kept even though `branch -d` would now succeed: the merge makes it
        // merged, so only the "still at BaseCommit" check stands between it and deletion.
        var moved = await manager.CreateAsync(repo, "moved", ct: ct);
        File.WriteAllText(Path.Combine(moved.Path, "later.txt"), "later");
        await WorkspaceRuleGit.RunAsync(git, moved.Path, ct, "add", "-A");
        await WorkspaceRuleGit.RunAsync(git, moved.Path, ct, "commit", "-q", "-m", "later");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "merge", "-q", "--no-ff", "--no-edit", moved.Branch);
        await manager.RemoveAsync(repo, moved.Path, ct: ct);
        Assert.False(await manager.TryDeleteCreatedBranchAsync(moved, ct));
        Assert.NotNull(await git.RevParseAsync(repo, "refs/heads/" + moved.Branch, ct));

        // A branch holding work that is not merged into the repository's HEAD: `branch -d` refuses, and so does the rollback.
        // A `-D` would have deleted it here, which is the one thing the rule forbids.
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "checkout", "-q", "-b", "side");
        File.WriteAllText(Path.Combine(repo, "side.txt"), "side");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "add", "-A");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "commit", "-q", "-m", "side");
        var sideCommit = await WorkspaceRuleGit.OutputAsync(git, repo, ct, "rev-parse", "HEAD");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "checkout", "-q", "main");
        var unmerged = await manager.CreateAsync(repo, "side", "forge/side", "side", ct: ct);
        Assert.Equal(sideCommit, unmerged.BaseCommit);
        await manager.RemoveAsync(repo, unmerged.Path, baseBranch: "side", ct: ct);
        Assert.False(await manager.TryDeleteCreatedBranchAsync(unmerged, ct));
        Assert.Equal(sideCommit, await git.RevParseAsync(repo, "refs/heads/forge/side", ct));
    }
}

/// <summary>R9 and R10: what the agent's tool surface cannot do, and what <c>pr_create</c> enforces.</summary>
[Collection(WorkspaceRuleCollection.Name)]
public sealed class WorkspaceRulePrTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-rule-pr-");
    private readonly GitCli git = new();

    public void Dispose() => WorkspaceRuleGit.DeleteTree(root);

    /// <summary>
    /// forge-workspace R9 「没有工具会合并 PR 或把它标为可评审」: the agent's tools are exactly the ones the spec lists and
    /// none of them is a merge or a ready-for-review by another name; no tool implementation reaches the two operations,
    /// which live on the platform interface for the UI; and a platform that does not implement them answers so.
    /// </summary>
    // forge-workspace/R9
    [Fact]
    public async Task No_agent_tool_merges_a_pull_request_or_marks_it_ready()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(root, "todos"));
        var settings = new GitToolSettings();
        var platform = new FakePrPlatform();
        var ledger = new GitReviewLedger();
        ITool[] tools =
        [
            .. new GitTools(git, settings, ledger).All,
            .. new PrTools(git, platform, settings, ledger, todos).All,
            .. new PrCheckTools(platform, new PrChecksPoller(platform, TimeProvider.System), static () => new PrChecksPollerOptions()).All,
            .. new PrCommentTools(git, platform, settings, new PrReplyLedger(), new ReviewStore(Path.Combine(root, "reviews"))).All,
        ];

        Assert.Equal(
            [
                "pr_checks", "pr_ci_log", "pr_comment_reply", "pr_comment_resolve", "pr_comments",
                "pr_create", "pr_edit", "pr_sync", "pr_view", "pr_workflow",
                "review_comment_resolve", "review_comments",
            ],
            tools.Select(static tool => tool.Definition.Name)
                .Where(static name => name.StartsWith("pr_", StringComparison.Ordinal) || name.StartsWith("review_", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.DoesNotContain(
            tools,
            static tool => tool.Definition.Name.Contains("merge", StringComparison.OrdinalIgnoreCase)
                || tool.Definition.Name.Contains("ready", StringComparison.OrdinalIgnoreCase));

        // The two UI-only operations appear on the interface and in its adapter - nowhere else. A second adapter is a
        // spec change (forge-workspace 「PR 托管平台契约」 names the adapter files), so this list moves with that section.
        var gitDirectory = Path.Combine(WorkspaceRuleGit.RepositoryRoot, "src", "Forge.Workspace", "Git");
        string[] mayName = ["IPrPlatform.cs", "GitHubPlatform.cs"];
        var offenders = Directory.EnumerateFiles(gitDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(path => !mayName.Contains(Path.GetFileName(path), StringComparer.Ordinal))
            .Where(path =>
            {
                var text = File.ReadAllText(path);
                return text.Contains("MergePullRequestAsync", StringComparison.Ordinal)
                    || text.Contains("MarkPullRequestReadyAsync", StringComparison.Ordinal);
            })
            .Select(path => Path.GetRelativePath(WorkspaceRuleGit.RepositoryRoot, path).Replace('\\', '/'))
            .ToArray();
        Assert.Empty(offenders);

        // A platform without them answers "not supported" instead of pretending, which is the default the UI-only paths get.
        IPrPlatform plain = new FakePrPlatform();
        var merge = await plain.MergePullRequestAsync(root, 7, PrMergeMethod.Merge, ct: ct);
        Assert.Equal(PrFailureReason.NotSupported, merge.Reason);
        Assert.Equal("The hosting platform of this project cannot merge pull requests.", merge.Status.Message);
        var ready = await plain.MarkPullRequestReadyAsync(root, 7, ct);
        Assert.Equal(PrFailureReason.NotSupported, ready.Reason);
        Assert.Equal("The hosting platform of this project cannot mark a pull request ready for review.", ready.Status.Message);
    }

    /// <summary>
    /// forge-workspace R10 「<c>pr_create</c> 五道闸门由代码强制」: the tool has no parameter that could switch a gate off,
    /// gate 1 and gate 3 refuse in the tool's own words without publishing anything, a commit that lands after the checks is
    /// refused instead of published, and the push that does go out names the audited commit - the refspec carries that sha,
    /// so git's own <c>-u</c> writes no upstream and the tool has to.
    /// </summary>
    // forge-workspace/R10
    [Fact]
    public async Task Pr_create_has_fixed_gates_and_publishes_the_audited_commit()
    {
        const string TestingCall = """{"title":"T","body":"## Testing\n- dotnet test --filter-class '*WorkspaceRule*' -> 11 pass, 0 fail"}""";

        var ct = TestContext.Current.CancellationToken;
        var (repo, _) = await WorkspaceRuleGit.InitRepositoryWithOriginAsync(git, root, "r10", ct);
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "checkout", "-q", "-b", "feat");
        File.WriteAllText(Path.Combine(repo, "feat.txt"), "feat");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "add", "-A");
        await WorkspaceRuleGit.RunAsync(git, repo, ct, "commit", "-q", "-m", "work");
        var head = await WorkspaceRuleGit.OutputAsync(git, repo, ct, "rev-parse", "HEAD");

        // The platform read sits between the gates and the push, so a commit landed there is the gate-to-push race. It lands
        // once: the call after it publishes what was audited.
        string? landed = null;
        var platform = new FakePrPlatform
        {
            Availability = static () => new PrPlatformAvailability(PrPlatformState.Ready, "gh is logged in."),
            ViewAnswer = async () =>
            {
                if (landed is null)
                {
                    await WorkspaceRuleGit.RunAsync(git, repo, ct, "commit", "-q", "--allow-empty", "-m", "late");
                    landed = await WorkspaceRuleGit.OutputAsync(git, repo, ct, "rev-parse", "HEAD");
                }

                return PrResult.Fail<PullRequestInfo>(
                    GitRemoteFailureKind.Other,
                    "no pull request for feat",
                    reason: PrFailureReason.PullRequestNotFound);
            },
            CreateAnswer = static () => PrResult.Ok(new PrReference(12, "https://example.test/pull/12")),
        };
        await using var todos = new SqliteTodoStore(Path.Combine(root, "todos"));
        var settings = new GitToolSettings();
        var ledger = new GitReviewLedger();
        var create = new PrTools(git, platform, settings, ledger, todos).Create;

        // The tool's whole input: a title, a body, a base and a draft flag. Nothing to enable or disable a gate.
        using (var schema = JsonDocument.Parse(create.Definition.InputSchemaJson))
        {
            Assert.Equal(
                ["base", "body", "draft", "title"],
                schema.RootElement.GetProperty("properties").EnumerateObject().Select(static property => property.Name).Order(StringComparer.Ordinal));
            Assert.Equal(["title"], schema.RootElement.GetProperty("required").EnumerateArray().Select(static value => value.GetString()));
            Assert.False(schema.RootElement.GetProperty("additionalProperties").GetBoolean());
        }

        // Gate 1 fires with the tool's own words, and the platform was only asked whether it is ready: nothing was published.
        File.WriteAllText(Path.Combine(repo, "b.txt"), "untracked");
        var gate1 = await create.InvokeAsync(
            new ToolCall("c", PrTools.CreateName, """{"title":"T"}"""),
            new ToolContext("session", repo),
            ct);
        Assert.True(gate1.IsError);
        Assert.Equal(
            "pr_create refused (gate 1: clean working tree): 1 path(s) are not committed (untracked files count):\n" +
            "  b.txt (untracked)\n" +
            "Next: Commit what belongs to the change (finishing a todo step commits for you), remove or ignore what does not, " +
            "then call git_diff again if HEAD changed and retry.",
            gate1.Text);
        Assert.Equal(["GetAvailabilityAsync"], platform.Calls);

        // Gate 3: the branch diff was never read at this HEAD, so nothing is published and only readiness was asked.
        File.Delete(Path.Combine(repo, "b.txt"));
        var gate3 = await create.InvokeAsync(new ToolCall("c", PrTools.CreateName, TestingCall), new ToolContext("session", repo), ct);
        Assert.True(gate3.IsError);
        Assert.Equal(
            "pr_create refused (gate 3: self-review of the full diff): the full diff of this branch has not been read in this session. " +
            "Code can only enforce that the diff was re-read at this exact HEAD; whether the cleanup of debug output, scratch files and " +
            "unrelated edits is thorough is your own judgement and is not checked.\n" +
            "Next: Call git_diff with no paths and without stat_only (default base), clean up what it shows and commit that, call git_diff " +
            "again after the last commit, then call pr_create again.",
            gate3.Text);
        Assert.Equal(["GetAvailabilityAsync"], platform.Calls.Skip(1));

        // Gate 3 satisfied for the file the branch changes; the platform read lands a commit, which is refused not published.
        ledger.RecordFullRead("session", repo, head, ledger.BeginRead(), allFiles: ["feat.txt"], shownFiles: ["feat.txt"]);
        var raced = await create.InvokeAsync(new ToolCall("c", PrTools.CreateName, TestingCall), new ToolContext("session", repo), ct);
        Assert.True(raced.IsError);
        var late = Assert.IsType<string>(landed);
        Assert.Equal(
            $"pr_create refused (gate-to-push race): HEAD was {head[..7]} when the checks ran, but is {late[..7]} now; " +
            "the commit that would be published was never reviewed, so nothing was pushed.\n" +
            $"Next: Read git_diff again at {late[..7]} (no paths, not stat_only), commit or undo what arrived, then call pr_create again.",
            raced.Text);
        Assert.Equal(["GetAvailabilityAsync", "ViewPullRequestAsync"], platform.Calls.Skip(2));
        Assert.Null((await git.LsRemoteAsync(repo, "origin", "feat", ct: ct)).Commit);

        // The audited commit is what the next call publishes, and git's own trace says which source the refspec named.
        ledger.RecordFullRead("session", repo, late, ledger.BeginRead(), allFiles: ["feat.txt"], shownFiles: ["feat.txt"]);

        // Gate 4: a platitude under '## Testing' is refused, and still nothing is published.
        var gate4 = await create.InvokeAsync(
            new ToolCall("c", PrTools.CreateName, """{"title":"T","body":"## Testing\n- tests pass"}"""),
            new ToolContext("session", repo),
            ct);
        Assert.True(gate4.IsError);
        Assert.Equal(
            "pr_create refused (gate 4: testing evidence): the '## Testing' section only says that testing happened (for example " +
            "'tests pass', 'tested', 'n/a'); it does not say what was run or checked and what it showed (body taken from the body argument).\n" +
            "Next: Run the project's tests, then write under '## Testing' what you ran and what it showed (the command and its outcome, " +
            "or the manual check and its result) - in the plan summary, or pass body. Do not claim runs that did not happen.",
            gate4.Text);
        Assert.Equal(["GetAvailabilityAsync"], platform.Calls.Skip(4));

        var trace = Path.Combine(root, "push-trace.jsonl");
        Environment.SetEnvironmentVariable("GIT_TRACE2_EVENT", trace);
        ToolResult published;
        try
        {
            published = await create.InvokeAsync(new ToolCall("c", PrTools.CreateName, TestingCall), new ToolContext("session", repo), ct);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_TRACE2_EVENT", null);
        }

        Assert.Equal(
            "Created pull request #12: https://example.test/pull/12\n" +
            "feat -> main (ready for review)\n" +
            "Push: Pushed feat to origin (new branch, upstream set, lease: the branch must not exist).\n" +
            "Body: the body argument\n" +
            "Next: read pr_workflow phase 'checks' to watch CI and the merge readiness; pr_edit adjusts the description.",
            published.Text);
        Assert.Equal(["GetAvailabilityAsync", "ViewPullRequestAsync", "CreatePullRequestAsync"], platform.Calls.Skip(5));
        Assert.Equal(late, (await git.LsRemoteAsync(repo, "origin", "feat", ct: ct)).Commit);
        Assert.Equal([$"{late}:refs/heads/feat"], TracedRefspecs(trace));
        Assert.Equal("origin", await WorkspaceRuleGit.OutputAsync(git, repo, ct, "config", "--get", "branch.feat.remote"));
        Assert.Equal("refs/heads/feat", await WorkspaceRuleGit.OutputAsync(git, repo, ct, "config", "--get", "branch.feat.merge"));
    }

    /// <summary>Every push refspec the git processes of one traced call carried: <c>&lt;source&gt;:&lt;destination&gt;</c>.</summary>
    private static string[] TracedRefspecs(string trace)
    {
        Assert.True(File.Exists(trace), "git wrote no trace file, so GIT_TRACE2_EVENT never reached the child");
        var refspecs = new List<string>();
        foreach (var line in File.ReadLines(trace))
        {
            using var document = JsonDocument.Parse(line);
            var element = document.RootElement;
            if (!element.TryGetProperty("event", out var name)
                || name.GetString() != "start"
                || !element.TryGetProperty("argv", out var argv))
            {
                continue;
            }

            refspecs.AddRange(argv.EnumerateArray()
                .Select(static value => value.GetString()!)
                .Where(static argument => argument.EndsWith(":refs/heads/feat", StringComparison.Ordinal)));
        }

        return [.. refspecs];
    }
}

/// <summary>R12: the database column the outcome enum is stored in.</summary>
[Collection(WorkspaceRuleCollection.Name)]
public sealed class WorkspaceRuleReviewTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-rule-review-");

    public void Dispose() => WorkspaceRuleGit.DeleteTree(root);

    /// <summary>
    /// forge-workspace R12 「<c>reviews.db</c> 的 <c>outcome</c> 整数只在末尾追加新值」: each outcome keeps the integer it was
    /// written with, and <c>review_conclusions.outcome</c> stores exactly that — so a new outcome added after these five
    /// takes the next number instead of shifting one of them.
    /// </summary>
    // forge-workspace/R12
    [Fact]
    public async Task The_outcome_column_only_gains_values_at_the_end()
    {
        var ct = TestContext.Current.CancellationToken;
        (ReviewConclusionOutcome Outcome, int Stored)[] known =
        [
            (ReviewConclusionOutcome.Unstructured, 0),
            (ReviewConclusionOutcome.Approve, 1),
            (ReviewConclusionOutcome.RequestChanges, 2),
            (ReviewConclusionOutcome.Stopped, 3),
            (ReviewConclusionOutcome.Failed, 4),
        ];
        foreach (var (outcome, stored) in known)
        {
            Assert.Equal(stored, (int)outcome);
        }

        var store = new ReviewStore(Path.Combine(root, "data"));
        foreach (var (outcome, _) in known)
        {
            await store.AddConclusionAsync(
                new NewReviewConclusion
                {
                    WorkspacePath = root,
                    SessionId = "session",
                    Outcome = outcome,
                    Text = outcome.ToString(),
                },
                ct);
        }

        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT outcome FROM review_conclusions ORDER BY id";
        var storedValues = new List<int>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                storedValues.Add(reader.GetInt32(0));
            }
        }

        Assert.Equal([0, 1, 2, 3, 4], storedValues);
        Assert.Equal(
            known.Select(static pair => pair.Outcome).Reverse(),
            (await store.GetConclusionsAsync("session", ct)).Select(static conclusion => conclusion.Outcome));
    }
}

/// <summary>Repositories, git runs and the removal of the sandbox, shared by the rule cases above.</summary>
internal static class WorkspaceRuleGit
{
    internal static string RepositoryRoot { get; } = FindRepositoryRoot();

    /// <summary>A repository with one commit on <paramref name="branch"/>.</summary>
    internal static async Task<string> InitRepositoryAsync(GitCli git, string path, CancellationToken ct, string branch = "main")
    {
        Directory.CreateDirectory(path);
        await RunAsync(git, path, ct, "init", "-q", "-b", branch);
        await RunAsync(git, path, ct, "config", "user.email", "t@t");
        await RunAsync(git, path, ct, "config", "user.name", "t");
        await RunAsync(git, path, ct, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(path, "a.txt"), "one");
        await RunAsync(git, path, ct, "add", "-A");
        await RunAsync(git, path, ct, "commit", "-q", "-m", "init");
        return path;
    }

    /// <summary>A repository with <c>origin</c> pointing at a bare repository next to it, <c>main</c> already pushed.</summary>
    internal static async Task<(string Repository, string Origin)> InitRepositoryWithOriginAsync(GitCli git, string root, string name, CancellationToken ct)
    {
        var repo = await InitRepositoryAsync(git, Path.Combine(root, name), ct);
        var origin = await AddOriginAsync(git, repo, root, name + "-origin", ct);
        await RunAsync(git, repo, ct, "push", "-q", "origin", "main");
        return (repo, origin);
    }

    /// <summary>A bare repository under <paramref name="root"/> reached from <paramref name="repo"/> as <c>origin</c>.</summary>
    internal static async Task<string> AddOriginAsync(GitCli git, string repo, string root, string name, CancellationToken ct)
    {
        var origin = Path.Combine(root, name + ".git");
        Directory.CreateDirectory(origin);
        await RunAsync(git, origin, ct, "init", "-q", "--bare", "-b", "main");
        await RunAsync(git, repo, ct, "remote", "add", "origin", origin);
        return origin;
    }

    internal static async Task RunAsync(GitCli git, string directory, CancellationToken ct, params string[] arguments)
    {
        var result = await git.RunAsync(directory, arguments, ct);
        Assert.True(result.Success, $"git {string.Join(' ', arguments)} in {directory} failed: {result.StandardError}");
    }

    internal static async Task<string> OutputAsync(GitCli git, string directory, CancellationToken ct, params string[] arguments)
    {
        var result = await git.RunAsync(directory, arguments, ct);
        Assert.True(result.Success, $"git {string.Join(' ', arguments)} in {directory} failed: {result.StandardError}");
        return result.StandardOutput.Trim();
    }

    /// <summary>Every file under <paramref name="path"/> writable, then the directory gone.</summary>
    internal static void DeleteTree(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        TempDirectories.Delete(path);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Forge.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Forge.slnx above {AppContext.BaseDirectory}.");
    }
}
