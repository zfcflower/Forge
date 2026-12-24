using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>
/// Updates the remote-tracking refs and reports the new divergence; it never touches the working tree. Declared
/// <see cref="ToolSideEffect.Write"/> even though it writes no file: it reaches the network, creates objects and prunes
/// remote-tracking refs, so it must not ride a read-only parallel batch or be advertised as read-only.
/// </summary>
internal sealed class GitFetchTool(GitCli git, GitToolSettings settings) : GitToolBase(
    git,
    GitTools.FetchName,
    "Fetch remote(s) (default: all), prune deleted remote branches, and report updated ahead/behind. Updates remote-tracking refs only.",
    """
    {"type":"object","properties":{"remote":{"type":"string","description":"Remote name (e.g. origin; default all)."}},"additionalProperties":false}
    """,
    ToolSideEffect.Write)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {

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
