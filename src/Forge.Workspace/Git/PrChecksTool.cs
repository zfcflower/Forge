using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>Reports the checks and merge state of a pull request, once or after waiting for them to settle.</summary>
internal sealed class PrChecksTool(IPrPlatform platform, PrChecksPoller poller, Func<PrChecksPollerOptions> options) : PrCheckToolBase(
    PrCheckTools.ChecksName,
    "Report CI checks and merge readiness for a pull request (default: current branch; read `pr_workflow` phase 'checks'). " +
    "Default (`wait: false`): single snapshot of checks (with bucket, link, and `log_ref` for `pr_ci_log` on failures), draft flag, review decision, and merge readiness (empty list = not determined yet, not no CI). " +
    "`wait: true`: polls until settled (cancellable with turn; reports only, never syncs/fixes/merges).",
    """
    {"type":"object","properties":{"pr":{"type":"integer","minimum":1,"description":"Pull request number; default the pull request of the current branch."},"wait":{"type":"boolean","description":"Poll until the checks settle instead of reading once; default false."}},"additionalProperties":false}
    """,
    ToolSideEffect.ReadOnly)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        GitToolJson.EnsureObject(arguments, "pr", "wait");

        var requested = PrCheckJson.PositiveInt32(arguments, "pr");
        var wait = GitToolJson.Boolean(arguments, "wait", false);
        var directory = context.WorkingDirectory;

        int number;
        string? url = null;
        if (requested is { } given)
        {
            number = given;
        }
        else
        {
            var view = await platform.ViewPullRequestAsync(directory, null, ct).ConfigureAwait(false);
            if (!view.Success || view.Value is null)
            {
                return PrCheckFailure.ToToolResult(view.Status, view.Reason);
            }

            number = view.Value.Number;
            url = view.Value.Url;
        }

        if (wait)
        {
            var result = await poller.WaitAsync(directory, number, options(), null, ct).ConfigureAwait(false);
            return PrCheckText.WaitResult(number, url, result);
        }

        var read = await poller.ObserveAsync(directory, number, ct).ConfigureAwait(false);
        return read.Success && read.Value is { } observation
            ? new ToolResult(PrCheckText.Snapshot(number, url, observation))
            : PrCheckFailure.ToToolResult(read.Status, read.Reason);
    }
}
