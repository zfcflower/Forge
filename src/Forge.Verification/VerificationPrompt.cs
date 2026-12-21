using Forge.Abstractions;

namespace Forge.Verification;

/// <summary>
/// The short routing block for the active verification mode and contract phase. It lives in the stable prompt prefix of
/// agents that can act on it (through <c>AgentHostOptions.StableContext</c>) so the ordinary tool loop keeps one cached
/// prefix without a per-request message; the loop recomposes it only when the mode or phase actually changes. Mutating
/// agents get the lock/receipt workflow; Reviewer gets the read-only coverage-check block for the same mode and phase.
/// </summary>
public static class VerificationPrompt
{
    private static readonly string[] Cached = BuildCache(review: false);
    private static readonly string[] CachedReview = BuildCache(review: true);

    public static string Routing(VerificationPolicy policy, ContractPhase phase)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return Cached[Key((int)policy.Mode, policy.FreezeSpecsAndInvariants, (int)phase)];
    }

    /// <summary>The review-only block: what the active mode requires of the change's bound layer tests, without edit instructions.</summary>
    public static string ReviewRouting(VerificationPolicy policy, ContractPhase phase)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return CachedReview[Key((int)policy.Mode, policy.FreezeSpecsAndInvariants, (int)phase)];
    }

    private static int Key(int mode, bool freeze, int phase) => (mode << 3) | (freeze ? 4 : 0) | phase;

    private static string[] BuildCache(bool review)
    {
        var cache = new string[16];
        foreach (var mode in Enum.GetValues<VerificationMode>())
        {
            foreach (var freeze in new[] { false, true })
            {
                foreach (var phase in Enum.GetValues<ContractPhase>())
                {
                    cache[Key((int)mode, freeze, (int)phase)] = review
                        ? BuildReview(mode, freeze, phase)
                        : Build(mode, freeze, phase);
                }
            }
        }

        return cache;
    }

    private static string ModeText(VerificationMode modeValue) => modeValue == VerificationMode.FormalE2E
        ? "Formal+E2E mode: no new/modified unit tests or Mock frameworks; logic goes to FormalTests (CsCheck/Coyote/Z3) and boundaries to E2ETests; [unit] rules must bind Formal or E2E; legacy unit tests stay frozen."
        : "Hybrid mode: no Mock frameworks or internal visibility; [invariant] binds formal+E2E, [formal:*] binds FormalTests, [e2e] binds E2ETests, pure golden samples bind UnitTests; [manual] is a human checklist.";

    private static string Build(VerificationMode modeValue, bool freezeSpecsAndInvariants, ContractPhase phase)
    {
        var state = phase switch
        {
            ContractPhase.Locked => "locked",
            ContractPhase.Tampered => "tampered (contract_change and wait for user approval before editing)",
            _ => "unlocked (contract edits only; lock before product edits)",
        };

        return string.Concat(
            "<verification-contract>\n",
            "Mode: ", ModeText(modeValue), "\n",
            "Phase: ", state, ". Spec rule syntax: - `spec-id-n` [tag] assertion. ",
            "Run verify_specs action=contract to audit, then action=lock (user approval required) before changing product code. ",
            freezeSpecsAndInvariants
                ? "While locked, Spec/layer/invariant files are frozen: use contract_change and wait for approval to change the contract. "
                : "While locked, bound layer tests and verification config are frozen; this policy leaves Spec/invariant edits unfrozen. ",
            "A final turn (when all plan steps are done, or standalone edits outside a plan) may finish only after a passing verify_specs receipt for the current workspace fingerprint; mid-work turns still enforce frozen contract integrity.\n",
            "</verification-contract>");
    }

    private static string BuildReview(VerificationMode modeValue, bool freezeSpecsAndInvariants, ContractPhase phase)
    {
        var state = phase switch
        {
            ContractPhase.Locked => freezeSpecsAndInvariants
                ? "locked (Spec/invariant and bound layer files are frozen; an unapproved change to them is a finding)"
                : "locked (bound layer files and verification config are frozen; Spec/invariant edits are outside the freeze; an unapproved change to frozen files is a finding)",
            ContractPhase.Tampered => "tampered (frozen contract/layer files drifted; report the drift unless the user approved a contract change)",
            _ => "unlocked (contract edits are expected; product edits should follow a lock)",
        };
        return string.Concat(
            "<verification-contract role=\"reviewer\">\n",
            "Mode: ", ModeText(modeValue), "\n",
            "Phase: ", state, ".\n",
            "Review check: read the owning Spec rule tags and changed tests with `spec_get`/`spec_graph`; confirm each changed behavior has its required bound test carrying `[SpecRule]` in the matching layer project and still covers the behavior. Run the relevant `.FormalTests`/`.E2ETests`/`.UnitTests` project with `shell` when cheap instead of trusting the worker's claim. Report missing, weakened, unbound, mock-based, fake-formal or public-entry-bypassing coverage; never edit files or alter the contract state.\n",
            "</verification-contract>");
    }
}
