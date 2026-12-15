using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>
/// Lists commits: their subjects, so the agent can judge the repository's commit style before writing one, and with
/// <c>patch</c> their changes, which is how both sides of a conflict are read before it is resolved.
/// </summary>
internal sealed class GitLogTool(GitCli git) : GitToolBase(
    git,
    GitTools.LogName,
    "List commits newest first (short sha + subject). Read the last 20 before writing a commit subject to match repo style " +
    "(Conventional Commits or prose). `patch: true` includes diffs (`paths` filters both); before resolving conflicts, inspect " +
    "both sides via `revision` \"<branch>..origin/<base>\" and \"origin/<base>..<branch>\" with `paths: [\"<file>\"]` and `patch: true`.",
    """
    {"type":"object","properties":{"revision":{"type":"string","description":"Revision or range (e.g. `HEAD`, `main..HEAD`; default `HEAD`)."},"paths":{"type":"array","items":{"type":"string"},"description":"Filter commits (and patches) to these paths."},"patch":{"type":"boolean","description":"Include each commit's diff (default false)."},"limit":{"type":"integer","description":"Max commits (default 20, max 200).","minimum":1}},"additionalProperties":false}
    """,
    ToolSideEffect.ReadOnly)
{
    private const int DefaultLimit = 20;
    private const int MaxLimit = 200;

    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        GitToolJson.EnsureObject(arguments, "revision", "paths", "patch", "limit");

        var revision = GitToolJson.String(arguments, "revision");
        // Above the ceiling the request is clamped and reported; below 1 it is a malformed call.
        var requested = GitToolJson.Integer(arguments, "limit", DefaultLimit);
        if (requested < 1)
        {
            return new ToolResult($"{GitTools.LogName}: 'limit' must be at least 1, got {requested}.", IsError: true);
        }

        var limit = ToolNumber.Capped("limit", (int)Math.Min(requested, int.MaxValue), MaxLimit);
        var options = new GitLogOptions
        {
            Revision = string.IsNullOrWhiteSpace(revision) ? null : revision,
            Paths = GitToolJson.Strings(arguments, "paths"),
            Limit = limit.Value,
        };

        if (GitToolJson.Boolean(arguments, "patch", false))
        {
            var patches = await Git.GetLogPatchAsync(context.WorkingDirectory, options, ct).ConfigureAwait(false);
            if (patches.Length == 0)
            {
                return new ToolResult("No commits matched.");
            }

            return new ToolResult(limit.Note is { } patchCap ? patches.TrimEnd('\n') + "\n" + patchCap : patches.TrimEnd('\n'));
        }

        var commits = await Git.GetLogAsync(context.WorkingDirectory, options, ct).ConfigureAwait(false);

        if (commits.Count == 0)
        {
            return new ToolResult("No commits matched.");
        }

        var text = new StringBuilder(commits.Count * 60);
        foreach (var commit in commits)
        {
            text.Append(commit.ShortId).Append(' ').Append(commit.Subject).Append('\n');
        }

        if (limit.Note is { } capNote)
        {
            text.Append(HarnessMarkers.Fact(capNote)).Append('\n');
        }

        return new ToolResult(text.ToString(0, text.Length - 1));
    }
}
