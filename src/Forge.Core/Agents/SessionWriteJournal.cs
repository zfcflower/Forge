namespace Forge.Core.Agents;

/// <summary>
/// Told the paths one session's own tool calls changed, batch by batch: the argument-named paths of the file tools that
/// ran (a <c>run_code</c> script's inner calls included) and the files a command changed on disk. Core declares the narrow
/// need — like <see cref="IWorkingTreeChanges"/> — and the app keeps the record, so a shared worktree's edits by another
/// session are not taken for this session's own (commit scope, step gate and review narrowing read the record back).
/// Null records nothing, which is what a host without an app behind it wants.
/// </summary>
public interface ISessionWriteJournal
{
    /// <summary>
    /// Notes <paramref name="paths"/> (relative to <paramref name="workingDirectory"/>, <c>/</c> separators) as changed by
    /// <paramref name="sessionId"/>'s own calls. Called from whichever thread the batch finished on.
    /// </summary>
    Task RecordAsync(string sessionId, string workingDirectory, IReadOnlyList<string> paths, CancellationToken ct);
}
