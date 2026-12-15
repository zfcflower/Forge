using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>Updates the remote-tracking refs and reports the new divergence; it never touches the working tree.</summary>
internal sealed class GitFetchTool(GitCli git, GitToolSettings settings) : GitToolBase(
    git,
    GitTools.FetchName,
    "Fetch remote(s) (default: all), prune deleted remote branches, and report updated ahead/behind. Updates remote-tracking refs only.",
    """
    {"type":"object","properties":{"remote":{"type":"string","description":"Remote name (e.g. origin; default all)."}},"additionalProperties":false}
    """,
    ToolSideEffect.ReadOnly)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        GitToolJson.EnsureObject(arguments, "remote");

        var remote = GitToolJson.String(arguments, "remote");
        var result = await Git.FetchAsync(
            context.WorkingDirectory,
            string.IsNullOrWhiteSpace(remote) ? null : remote,
            NetworkOptions(settings),
            ct).ConfigureAwait(false);

        if (!result.Success)
        {
            return GitToolFailure.ToToolResult(result);
        }

        var status = await Git.GetBranchStatusAsync(context.WorkingDirectory, ct).ConfigureAwait(false);
        return new ToolResult(result.Message + "\n" + BranchLine(status));
    }
}
