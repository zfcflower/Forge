using Forge.Abstractions;

namespace Forge.Verification;

/// <summary>
/// The short dynamic-context routing block for the active mode and contract phase. It lives in the per-request dynamic
/// tail, never in the static system prefix, so switching mode does not invalidate the cached prompt prefix.
/// </summary>
public static class VerificationPrompt
{
    public static string Routing(VerificationPolicy policy, ContractPhase phase)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var state = phase switch
        {
            ContractPhase.Locked => "locked",
            ContractPhase.Tampered => "tampered (request_contract_change and wait for user approval before editing)",
            _ => "unlocked (contract edits only; lock before product edits)",
        };

        var mode = policy.Mode == VerificationMode.FormalE2E
            ? "Formal+E2E mode: no new/modified unit tests or Mock frameworks; logic goes to FormalTests (CsCheck/Coyote/Z3) and boundaries to E2ETests; [unit] rules must bind Formal or E2E; legacy unit tests stay frozen."
            : "Hybrid mode: no Mock frameworks or internal visibility; [invariant] binds formal+E2E, [formal:*] binds FormalTests, [e2e] binds E2ETests, pure golden samples bind UnitTests; [manual] is a human checklist.";
        return string.Concat(
            "<verification-contract>\n",
            "Mode: ", mode, "\n",
            "Phase: ", state, ". Spec rule syntax: - `spec-id-n` [tag] assertion. ",
            "Run verify_specs action=contract to audit, then action=lock (user approval required) before changing product code. ",
            policy.FreezeSpecsAndInvariants
                ? "While locked, Spec/layer/invariant files are frozen: use request_contract_change and wait for approval to change the contract. "
                : "While locked, bound layer tests and verification config are frozen; this policy leaves Spec/invariant edits unfrozen. ",
            "A turn with file changes may finish only after a passing verify_specs receipt for the current workspace fingerprint.\n",
            "</verification-contract>");
    }
}
