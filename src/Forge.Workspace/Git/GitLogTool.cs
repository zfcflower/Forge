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
    "List commits newest first, one line each (short sha and subject). Read the last 20 subjects before writing a " +
    "commit subject, and follow the repository's own style: Conventional Commits if that is what it uses, prose " +
    "otherwise. With patch each commit is followed by its diff, and paths limits both to those files: before resolving " +
    "a conflict read what each side did to the file, e.g. revision \"HEAD..origin/main\" and \"origin/main..HEAD\" with " +
    "paths [\"<file>\"] and patch true.",
    """
    {"type":"object","properties":{"revision":{"type":"string","description":"Revision or range to log, e.g. HEAD or main..HEAD; default HEAD."},"paths":{"type":"array","items":{"type":"string"},"description":"Only commits that touch these paths; with patch, only their diffs."},"patch":{"type":"boolean","description":"Show each commit's diff after its line; default false."},"limit":{"type":"integer","description":"Commits to list; default 20, at most 200."}},"additionalProperties":false}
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
        var options = new GitLogOptions
        {
            Revision = string.IsNullOrWhiteSpace(revision) ? null : revision,
            Paths = GitToolJson.Strings(arguments, "paths"),
            Limit = Math.Clamp(GitToolJson.Integer(arguments, "limit", DefaultLimit), 1, MaxLimit),
        };

        if (GitToolJson.Boolean(arguments, "patch", false))
        {
            var patches = await Git.GetLogPatchAsync(context.WorkingDirectory, options, ct).ConfigureAwait(false);
            return new ToolResult(patches.Length == 0 ? "No commits matched." : patches.TrimEnd('\n'));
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

        return new ToolResult(text.ToString(0, text.Length - 1));
    }
}
