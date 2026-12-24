using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>Pulls, pushes a branch or a tag, rebases and merges, and finishes or abandons the operation a conflict left behind.</summary>
internal sealed class GitSyncTool(GitCli git, GitToolSettings settings) : GitToolBase(
    git,
    GitTools.SyncName,
    "Sync branch or tag with remote. `pull` uses configured strategy (fast-forward only by default). " +
    "`push` checks remote tip via `ls-remote` immediately first (`forceWithLease` leases that fresh sha; no plain force; `setUpstream` defaults true when absent). " +
    "`push` with `tag` pushes that local tag (`refs/tags/<tag>`) instead of the branch — create it with `git tag` via shell, and the remote tag is leased the same way. " +
    "`rebase`/`merge` never fetch (`onto` defaults to the branch's upstream, else `origin/<default>` as last fetched when that ref resolves, else the local default branch). " +
    "On conflicts, inspect both sides via `git_log` (`patch: true`, `paths: [<file>]`), resolve combining both intents, stage (`git add` via `shell`), then `continue` (or `abort`).",
    """
    {"type":"object","properties":{"operation":{"type":"string","enum":["pull","push","rebase","merge","continue","abort"],"description":"Sync action."},"onto":{"type":"string","description":"Target ref for rebase/merge (default: the branch's upstream, else `origin/<default>` as last fetched, else the local default branch)."},"remote":{"type":"string","description":"Push remote (default: branch push remote or `origin`)."},"setUpstream":{"type":"boolean","description":"Push with `-u` (default true if no upstream; branch push only — refused with `tag`)."},"forceWithLease":{"type":"boolean","description":"Push with `--force-with-lease=<ref>:<live sha>` (default false)."},"tag":{"type":"string","description":"Push this local tag (refs/tags/<tag>) instead of the branch; create it with `git tag` first. Not with setUpstream."}},"required":["operation"],"additionalProperties":false}
    """,
    ToolSideEffect.Write)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {

        var operation = GitToolJson.RequiredString(arguments, "operation");
        var directory = context.WorkingDirectory;
        if (GitToolJson.String(arguments, "tag") is not null && operation != "push")
        {
            return new ToolResult(
                ToolArgumentError.Refusal(Definition.Name, "'tag' applies to the push operation only."), IsError: true);
        }

        switch (operation)
        {
            case "pull":
                return await PullAsync(directory, ct).ConfigureAwait(false);

            case "push":
                return await PushAsync(directory, arguments, ct).ConfigureAwait(false);

            case "rebase":
            case "merge":
                return await IntegrateAsync(directory, operation, arguments, ct).ConfigureAwait(false);

            case "continue":
                return Report(await Git.ContinueOperationAsync(directory, ct).ConfigureAwait(false));

            case "abort":
                return Report(await Git.AbortOperationAsync(directory, ct).ConfigureAwait(false));

            default:
                return new ToolResult(
                    ToolArgumentError.Refusal(
                        Definition.Name,
                        $"Unknown operation '{operation}'; use pull, push, rebase, merge, continue or abort."),
                    IsError: true);
        }
    }

    private async Task<ToolResult> PullAsync(string directory, CancellationToken ct)
    {
        var result = await Git.PullAsync(directory, settings.PullStrategy(), NetworkOptions(settings), ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return GitToolFailure.ToToolResult(result);
        }

        var status = await Git.GetBranchStatusAsync(directory, ct).ConfigureAwait(false);
        return new ToolResult(result.Message + "\n" + BranchLine(status));
    }

    private async Task<ToolResult> PushAsync(string directory, JsonElement arguments, CancellationToken ct)
    {
        var tag = GitToolJson.String(arguments, "tag");
        if (tag is not null)
        {
            return await PushTagAsync(directory, tag, arguments, ct).ConfigureAwait(false);
        }

        var status = await Git.GetBranchStatusAsync(directory, ct).ConfigureAwait(false);
        if (status.Branch is null)
        {
            return new ToolResult("HEAD is detached; check out a branch before pushing.", IsError: true);
        }

        var remote = await Git.ResolvePushRemoteAsync(
            directory,
            status.Branch,
            GitToolJson.String(arguments, "remote"),
            ct).ConfigureAwait(false);

        // Observed, never assumed: the lease is the tip read here, not a remote-tracking ref.
        var observed = await Git.LsRemoteAsync(directory, remote, status.Branch, NetworkOptions(settings), ct).ConfigureAwait(false);
        if (!observed.Result.Success)
        {
            return GitToolFailure.ToToolResult(observed.Result);
        }

        var lease = GitToolJson.Boolean(arguments, "forceWithLease", false);
        var result = await Git.PushAsync(
            directory,
            new GitPushOptions
            {
                Remote = remote,
                Branch = status.Branch,
                SetUpstream = GitToolJson.Boolean(arguments, "setUpstream", status.Upstream is null || status.UpstreamGone),
                ForceWithLease = lease,
                ExpectedRemoteCommit = lease ? observed.Commit ?? string.Empty : null,
            },
            NetworkOptions(settings),
            ct).ConfigureAwait(false);

        if (!result.Success)
        {
            return GitToolFailure.ToToolResult(result);
        }

        var after = await Git.GetBranchStatusAsync(directory, ct).ConfigureAwait(false);
        return new ToolResult(result.Message + "\n" + BranchLine(after));
    }

    /// <summary>
    /// Pushes one local tag. No branch is involved, so a detached HEAD is fine; the remote is the one the push of the
    /// current branch would use, else <c>origin</c>.
    /// </summary>
    private async Task<ToolResult> PushTagAsync(string directory, string tag, JsonElement arguments, CancellationToken ct)
    {
        var branch = await Git.GetCurrentBranchAsync(directory, ct).ConfigureAwait(false);
        var remote = await Git.ResolvePushRemoteAsync(
            directory,
            branch,
            GitToolJson.String(arguments, "remote"),
            ct).ConfigureAwait(false);

        // Observed, never assumed: the lease is the tip read here, not a remote-tracking ref.
        var observed = await Git.LsRemoteTagAsync(directory, remote, tag, NetworkOptions(settings), ct).ConfigureAwait(false);
        if (!observed.Result.Success)
        {
            return GitToolFailure.ToToolResult(observed.Result);
        }

        var lease = GitToolJson.Boolean(arguments, "forceWithLease", false);
        var result = await Git.PushAsync(
            directory,
            new GitPushOptions
            {
                Remote = remote,
                Tag = tag,
                SetUpstream = GitToolJson.Boolean(arguments, "setUpstream", false),
                ForceWithLease = lease,
                ExpectedRemoteCommit = lease ? observed.Commit ?? string.Empty : null,
            },
            NetworkOptions(settings),
            ct).ConfigureAwait(false);

        return result.Success
            ? new ToolResult(result.Message)
            : GitToolFailure.ToToolResult(
                result,
                result.Failure == GitRemoteFailureKind.NonFastForward
                    ? "The remote tag exists at another commit (or moved while this push ran). Read it with ls-remote and " +
                        "retry with forceWithLease to lease that tip, or publish a new tag."
                    : null);
    }

    private async Task<ToolResult> IntegrateAsync(
        string directory,
        string operation,
        JsonElement arguments,
        CancellationToken ct)
    {
        var onto = GitToolJson.String(arguments, "onto");
        if (string.IsNullOrWhiteSpace(onto))
        {
            onto = await ResolveTargetAsync(directory, ct).ConfigureAwait(false);
            if (onto is null)
            {
                return new ToolResult(
                    "This branch has no upstream and no default branch could be resolved (no origin/HEAD, main, master or " +
                    "trunk); fetch first, or pass onto explicitly.",
                    IsError: true);
            }
        }

        var result = operation == "rebase"
            ? await Git.RebaseAsync(directory, onto, ct).ConfigureAwait(false)
            : await Git.MergeAsync(directory, onto, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return GitToolFailure.ToToolResult(result);
        }

        var status = await Git.GetBranchStatusAsync(directory, ct).ConfigureAwait(false);
        return new ToolResult(result.Message + "\n" + BranchLine(status));
    }

    /// <summary>
    /// The target a rebase or merge uses when the caller named none: the branch's upstream, else <c>origin/&lt;default
    /// branch&gt;</c> as it was last fetched. No fetch happens here, so an integration never uses a base the caller did not
    /// just look at.
    /// </summary>
    private async Task<string?> ResolveTargetAsync(string directory, CancellationToken ct)
    {
        var status = await Git.GetBranchStatusAsync(directory, ct).ConfigureAwait(false);
        if (status.Upstream is { Length: > 0 } upstream && !status.UpstreamGone)
        {
            return upstream;
        }

        var defaultBranch = await Git.GetDefaultBranchAsync(directory, ct).ConfigureAwait(false);
        if (defaultBranch is null || defaultBranch.StartsWith("origin/", StringComparison.Ordinal))
        {
            return defaultBranch;
        }

        var prefixed = "origin/" + defaultBranch;
        return await Git.RevParseAsync(directory, prefixed, ct).ConfigureAwait(false) is not null
            ? prefixed
            : defaultBranch;
    }
}
