namespace Forge.Core.Agents;

/// <summary>
/// Snapshots the worktree around a model-spawned sub-agent run that can modify files. Core declares the narrow need — like
/// <see cref="IWorkingTreeChanges"/> — and the app answers it over <c>TurnCheckpointService</c>, so Core never runs git.
/// Keeping the checkpoint on the child's own session id lets the owning root or user-driven session include background
/// <c>Worker</c> edits in its commit, review, and step-gate scope even when the parent ended its turn while the child ran.
/// </summary>
public interface ISubAgentCheckpoint
{
    /// <summary>
    /// Records the worktree tree hash before a model-spawned child run starts. Returns the recorded turn number (&gt; 0) to
    /// pass to <see cref="CompleteAsync"/>, or 0 when skipped (not a git repository or snapshot failed).
    /// </summary>
    Task<int> BeginAsync(string childSessionId, string owningSessionId, string workingDirectory, CancellationToken ct);

    /// <summary>Records the worktree tree hash after the child run ends (success, failure, or cancellation).</summary>
    Task CompleteAsync(string childSessionId, int turn, string workingDirectory, CancellationToken ct);
}
