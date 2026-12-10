using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>
/// The one git write a session may make on its own behalf: commit the work its own turns produced. Offered only to a session
/// the user drives under a root (the host's user-session tools), never to the root itself (step commits and the git dock own
/// that) and never to a model-spawned child.
/// <para>The change set is the session's own: when the scope is <see cref="SessionCommitScopeKind.Own"/> only the paths its turns
/// changed are committed, with <see cref="GitCli.CommitPathsAsync"/>'s pathspec-limited semantics - anything else that happens
/// to be staged in the shared worktree stays staged and out of the commit. A file it shares with another session is committed
/// as it stands now, byte for byte: one worktree cannot split a file.</para>
/// <para>Failures a model can act on (a merge in progress, a detached HEAD, nothing of its own to commit) are results; a git
/// failure is a tool error naming git's own words.</para>
/// </summary>
internal sealed class GitCommitTool(GitCli git, ISessionCommitScopeSource scopes) : GitToolBase(
    git,
    GitTools.CommitName,
    "Commit the work your own turns changed on this session's branch, and nothing else of the shared worktree. " +
    "Writes the subject as the first line of the commit message and body, when given, after a blank line. Use it when your " +
    "own task is finished and checked; it never pushes, changes branches or opens a pull request. A session with a `todo` " +
    "checklist does not commit with it: marking a step `done` commits that step's delta under the step's own commit subject, " +
    "so a manual commit before the step is done takes the change out from under the step.",
    """{"type":"object","properties":{"subject":{"type":"string","description":"First line of the commit message, imperative, in the repository's own style."},"body":{"type":"string","description":"Optional text after a blank line: what changed and why."}},"required":["subject"],"additionalProperties":false}""",
    ToolSideEffect.Write)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        GitToolJson.EnsureObject(arguments, "subject", "body");
        var subject = GitToolJson.RequiredString(arguments, "subject").Trim();
        var body = GitToolJson.String(arguments, "body");

        SessionCommitScope scope;
        try
        {
            scope = await scopes.ResolveAsync(context.SessionId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new ToolResult($"{Definition.Name} could not look up the session's worktree: {exception.Message}", IsError: true);
        }

        if (!scope.IsCommittable)
        {
            return new ToolResult($"{Definition.Name} is not available here: {scope.Reason ?? "this session has no worktree of its own."}", IsError: true);
        }

        var directory = scope.WorktreePath;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return new ToolResult($"{Definition.Name} is not available here: this session has no worktree of its own.", IsError: true);
        }

        var owned = scope.Kind == SessionCommitScopeKind.Own;
        var own = scope.Paths ?? [];
        IReadOnlyList<GitStatusEntry> changes;
        if (owned)
        {
            changes = await Git.GetStatusAsync(directory, own, ct).ConfigureAwait(false);
        }
        else
        {
            changes = await Git.GetStatusAsync(directory, includeUntracked: true, ct).ConfigureAwait(false);
        }

        if (changes.Count == 0)
        {
            return new ToolResult(
                owned
                    ? "Nothing to commit: the files your own turns changed match HEAD, so no commit was made. Changes made by another session in this worktree are not yours to commit."
                    : "Nothing to commit: the working tree is clean, so no commit was made.");
        }

        var operation = await Git.GetConflictStateAsync(directory, ct).ConfigureAwait(false);
        if (operation.InProgress)
        {
            return new ToolResult(
                $"A {GitCli.OperationName(operation.Operation)} is in progress in the worktree; finish or abort it before committing.",
                IsError: true);
        }

        var branch = await Git.GetBranchStatusAsync(directory, ct).ConfigureAwait(false);
        if (branch.IsDetached)
        {
            return new ToolResult("HEAD is detached; check out a branch before committing.", IsError: true);
        }

        var (paths, alsoCommitted) = GitCli.CommitPathsOf(changes);
        var commit = paths.Count > 0
            ? await Git.CommitPathsAsync(directory, paths, Message(subject, body), alsoCommitted, ct).ConfigureAwait(false)
            : await Git.CommitAsync(directory, [], Message(subject, body), ct).ConfigureAwait(false);

        var text = "Committed " + Short(commit.Id) + " on " + (branch.Branch ?? "the current branch") + ": " +
                   (string.IsNullOrWhiteSpace(commit.Subject) ? subject : commit.Subject.Trim());
        return new ToolResult(
            owned
                ? text + "\nOnly the files your own turns changed are in it; other changes in this worktree are still uncommitted."
                : text);
    }

    /// <summary>The commit message: the subject line, then the body after a blank line when one was given.</summary>
    private static string Message(string subject, string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return subject;
        }

        return subject + "\n\n" + body.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    /// <summary>git's own short form.</summary>
    private static string Short(string id) => id.Length <= 7 ? id : id[..7];
}
