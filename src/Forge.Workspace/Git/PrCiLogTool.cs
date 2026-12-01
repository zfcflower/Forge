using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>Reads the log of the failed steps of one check so the agent can see why it failed.</summary>
internal sealed class PrCiLogTool(IPrPlatform platform) : PrCheckToolBase(
    PrCheckTools.CiLogName,
    "Read the log of the failed steps of one CI check. log_ref comes from a failed check reported by pr_checks (a check " +
    "without one has no readable log). The log is returned whole; a very long log keeps its end, where the failure is, and " +
    "says so. Read pr_workflow with phase \"checks\" for how to act on it.",
    """
    {"type":"object","properties":{"log_ref":{"type":"string","minLength":1,"description":"log_ref of a failed check from pr_checks, copied as is."}},"required":["log_ref"],"additionalProperties":false}
    """,
    ToolSideEffect.ReadOnly)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        GitToolJson.EnsureObject(arguments, "log_ref");
        var logRef = GitToolJson.RequiredString(arguments, "log_ref").Trim();

        var result = await platform.GetCheckLogAsync(context.WorkingDirectory, logRef, ct).ConfigureAwait(false);
        if (!result.Success || result.Value is not { } log)
        {
            return PrCheckFailure.ToToolResult(result.Status, result.Reason);
        }

        var text = new StringBuilder(log.Text.Length + 128);
        text.Append("Failed-step log of ").Append(logRef).Append(":\n");
        if (log.Text.Trim().Length == 0)
        {
            text.Append(
                "(no failed-step output). The check may not have failed, may still be running, may have been cancelled, " +
                "or its logs may have expired; check its bucket with pr_checks.\n");
            return new ToolResult(text.ToString());
        }

        if (log.Truncated)
        {
            text.Append("(the log exceeds the capture limit: only its end is shown)\n");
        }

        text.Append(log.Text);
        return new ToolResult(text.ToString());
    }
}
