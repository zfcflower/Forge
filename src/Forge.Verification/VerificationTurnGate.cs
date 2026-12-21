using Forge.Abstractions;
using Forge.IO;

namespace Forge.Verification;

/// <summary>
/// The application-level completion gate: on a root turn that changed the workspace it requires a passing full
/// verification report (or a cached receipt matching the current workspace fingerprint and policy) before the turn may end.
/// Failures feed the compact structured report back to the model; the Core loop owns the automatic repair round cap.
/// </summary>
public sealed class VerificationTurnGate(
    VerificationEngine engine,
    Func<string, VerificationPolicy> policyProvider,
    Func<string, string, CancellationToken, ValueTask<bool>>? isMidWorkTurn = null) : ITurnCompletionGate
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, TurnBaseline> baselines = new(StringComparer.Ordinal);

    public void BeginTurn(string sessionId, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(workingDirectory))
        {
            return;
        }

        var workspace = WorkspacePath.Normalize(workingDirectory);
        var fingerprint = engine.IsActive(workspace) ? WorkspaceFiles.Fingerprint(workspace) : null;
        lock (gate)
        {
            baselines[sessionId] = new TurnBaseline(workspace, fingerprint);
        }
    }

    public async ValueTask<TurnCompletionDecision> CheckAsync(TurnCompletionContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Depth != 0 || string.IsNullOrWhiteSpace(context.WorkingDirectory))
        {
            return TurnCompletionDecision.Allowed;
        }

        var workspace = WorkspacePath.Normalize(context.WorkingDirectory);
        var active = engine.IsActive(workspace);
        var startedActive = HasActiveBaseline(context.SessionId, workspace);
        var changedByWorkspace = TurnChangedSinceBaseline(context.SessionId, workspace, out var currentFingerprint);
        if (!active)
        {
            if (startedActive && (context.HadSideEffects || changedByWorkspace))
            {
                return TurnCompletionDecision.Deny(
                    "The verification workspace was removed or deactivated during this turn. Restore the verification surface and follow the verify_specs lock workflow before finishing.");
            }

            ClearBaseline(context.SessionId);
            return TurnCompletionDecision.Allowed;
        }

        var policy = policyProvider(workspace);
        var state = engine.StateFor(workspace);
        if (state.Phase == ContractPhase.Locked)
        {
            var integrity = engine.VerifyIntegrity(workspace, policy);
            if (!integrity.Intact)
            {
                var paths = string.Join(", ", integrity.DriftedPaths.Take(8));
                return TurnCompletionDecision.Deny(
                    $"The locked verification contract baseline drifted ({paths}). The contract is marked tampered; call contract_change and wait for user approval before finishing.");
            }

            state = engine.StateFor(workspace);
        }

        if (state.Phase == ContractPhase.Tampered)
        {
            return TurnCompletionDecision.Deny(
                "The locked verification contract drifted and is marked tampered. Call contract_change and wait for user approval before finishing.");
        }

        if (isMidWorkTurn is not null && await isMidWorkTurn(context.SessionId, workspace, ct).ConfigureAwait(false))
        {
            ClearBaseline(context.SessionId);
            return TurnCompletionDecision.Allowed;
        }

        var current = currentFingerprint ?? WorkspaceFiles.Fingerprint(workspace);
        var turnChanged = context.HadSideEffects || changedByWorkspace;
        var changedSinceLock = state.Phase == ContractPhase.Locked
            && state.LockedFingerprint is { } locked
            && !string.Equals(locked, current, StringComparison.Ordinal);
        if (!turnChanged && !changedSinceLock)
        {
            ClearBaseline(context.SessionId);
            return TurnCompletionDecision.Allowed;
        }

        if (ReceiptMatches(state, policy, current))
        {
            ClearBaseline(context.SessionId);
            return TurnCompletionDecision.Allowed;
        }

        var report = await engine.VerifyAsync(workspace, policy, new VerificationRequest(), ct).ConfigureAwait(false);
        if (report.Passed)
        {
            ClearBaseline(context.SessionId);
            return TurnCompletionDecision.Allowed;
        }

        return TurnCompletionDecision.Deny(report.ToFeedback());
    }

    private bool HasActiveBaseline(string sessionId, string workspace)
    {
        TurnBaseline? baseline;
        lock (gate)
        {
            baselines.TryGetValue(sessionId, out baseline);
        }

        return baseline is not null
            && string.Equals(baseline.Workspace, workspace, StringComparison.Ordinal)
            && baseline.Fingerprint is not null;
    }

    private bool TurnChangedSinceBaseline(string sessionId, string workspace, out string? currentFingerprint)
    {
        currentFingerprint = null;
        TurnBaseline? baseline;
        lock (gate)
        {
            baselines.TryGetValue(sessionId, out baseline);
        }

        if (baseline is null || !string.Equals(baseline.Workspace, workspace, StringComparison.Ordinal))
        {
            // The gate never saw the start of this turn (for example an external host called it directly): fail closed.
            return true;
        }

        // Becoming an active verification workspace during the turn is itself a contract change.
        if (baseline.Fingerprint is null)
        {
            return true;
        }

        currentFingerprint = WorkspaceFiles.Fingerprint(workspace);
        return !string.Equals(baseline.Fingerprint, currentFingerprint, StringComparison.Ordinal);
    }

    private void ClearBaseline(string sessionId)
    {
        lock (gate)
        {
            baselines.Remove(sessionId);
        }
    }

    private static bool ReceiptMatches(ContractState state, VerificationPolicy policy, string fingerprint) =>
        state.Phase != ContractPhase.Tampered
        && state.Receipt is { } receipt
        && receipt.Policy == policy
        && string.Equals(receipt.Fingerprint, fingerprint, StringComparison.Ordinal);

    private sealed record TurnBaseline(string Workspace, string? Fingerprint);
}
