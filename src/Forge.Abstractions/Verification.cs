namespace Forge.Abstractions;

/// <summary>Which verification policy a workspace runs under.</summary>
public enum VerificationMode
{
    /// <summary>Formal verification plus real E2E, with zero-Mock pure-function golden samples allowed in the unit layer.</summary>
    Hybrid,

    /// <summary>Formal verification plus real E2E only; legacy unit tests are frozen and exempt from the automated gate.</summary>
    FormalE2E,
}

/// <summary>The verification route declared on a numbered Spec rule line: <c>- `spec-1` [tag] assertion</c>.</summary>
public enum SpecRuleTag
{
    /// <summary>A global invariant checked by the shared invariant checker from both Formal and E2E layers.</summary>
    Invariant,

    FormalCsCheck,

    FormalCoyote,

    FormalZ3,

    FormalDafny,

    E2E,

    Unit,

    Manual,
}

/// <summary>Canonical token spellings and parsing for <see cref="SpecRuleTag"/>.</summary>
public static class SpecRuleTags
{
    public const string Invariant = "invariant";
    public const string FormalCsCheck = "formal:cscheck";
    public const string FormalCoyote = "formal:coyote";
    public const string FormalZ3 = "formal:z3";
    public const string FormalDafny = "formal:dafny";
    public const string E2E = "e2e";
    public const string Unit = "unit";
    public const string Manual = "manual";

    /// <summary>Every legal tag token, in the documented order.</summary>
    public static IReadOnlyList<string> All { get; } =
        [Invariant, FormalCsCheck, FormalCoyote, FormalZ3, FormalDafny, E2E, Unit, Manual];

    public static bool TryParse(string? token, out SpecRuleTag tag)
    {
        var span = token.AsSpan().Trim();
        if (span.Equals(Invariant, StringComparison.OrdinalIgnoreCase))
        {
            tag = SpecRuleTag.Invariant;
            return true;
        }

        if (span.Equals(FormalCsCheck, StringComparison.OrdinalIgnoreCase))
        {
            tag = SpecRuleTag.FormalCsCheck;
            return true;
        }

        if (span.Equals(FormalCoyote, StringComparison.OrdinalIgnoreCase))
        {
            tag = SpecRuleTag.FormalCoyote;
            return true;
        }

        if (span.Equals(FormalZ3, StringComparison.OrdinalIgnoreCase))
        {
            tag = SpecRuleTag.FormalZ3;
            return true;
        }

        if (span.Equals(FormalDafny, StringComparison.OrdinalIgnoreCase))
        {
            tag = SpecRuleTag.FormalDafny;
            return true;
        }

        if (span.Equals(E2E, StringComparison.OrdinalIgnoreCase))
        {
            tag = SpecRuleTag.E2E;
            return true;
        }

        if (span.Equals(Unit, StringComparison.OrdinalIgnoreCase))
        {
            tag = SpecRuleTag.Unit;
            return true;
        }

        if (span.Equals(Manual, StringComparison.OrdinalIgnoreCase))
        {
            tag = SpecRuleTag.Manual;
            return true;
        }

        tag = default;
        return false;
    }

    public static string Name(SpecRuleTag tag) => tag switch
    {
        SpecRuleTag.Invariant => Invariant,
        SpecRuleTag.FormalCsCheck => FormalCsCheck,
        SpecRuleTag.FormalCoyote => FormalCoyote,
        SpecRuleTag.FormalZ3 => FormalZ3,
        SpecRuleTag.FormalDafny => FormalDafny,
        SpecRuleTag.E2E => E2E,
        SpecRuleTag.Unit => Unit,
        SpecRuleTag.Manual => Manual,
        _ => throw new ArgumentOutOfRangeException(nameof(tag), tag, "Unknown Spec rule tag."),
    };
}

/// <summary>
/// The resolved verification policy of one workspace: the global default with a workspace's optional overrides applied.
/// The settings page writes it, the title-row badge reads it, and verification layers read the same snapshot rather than
/// keeping their own copy.
/// </summary>
public sealed record VerificationPolicy(
    VerificationMode Mode,
    bool FreezeSpecsAndInvariants,
    bool RequireFullTraceability,
    bool RejectVacuousProofs,
    bool ExemptLegacyUnitTests)
{
    /// <summary>The fresh-install policy: Hybrid with every guardrail enabled.</summary>
    public static VerificationPolicy Default { get; } = new(
        VerificationMode.Hybrid,
        FreezeSpecsAndInvariants: true,
        RequireFullTraceability: true,
        RejectVacuousProofs: true,
        ExemptLegacyUnitTests: true);
}

/// <summary>The harness verification tool names shared by Core, App and the static guard.</summary>
public static class VerificationToolNames
{
    public const string VerifySpecs = "verify_specs";
    public const string ContractChange = "contract_change";
}

/// <summary>One tool call as the verification guard sees it, before or after execution.</summary>
public sealed record ToolGuardRequest(
    string ToolName,
    string ArgumentsJson,
    ToolSideEffect SideEffect,
    string WorkingDirectory,
    string? SessionId = null,
    int AgentDepth = 0,
    bool ProviderOwned = false,
    IReadOnlyList<string>? TargetPaths = null);

/// <summary>The guard's verdict for one call; a denial carries the explanation the model reads.</summary>
public sealed record ToolGuardDecision(bool Allow, string? Reason = null)
{
    public static ToolGuardDecision Allowed { get; } = new(true);

    public static ToolGuardDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// The single pre/post tool policy shared by direct agent calls, script inner calls, plugin calls and provider-owned
/// calls. A denial is returned to the model as an error tool result; the tool never runs.
/// </summary>
public interface IToolGuard
{
    ValueTask<ToolGuardDecision> BeforeCallAsync(ToolGuardRequest request, CancellationToken ct = default);

    /// <summary>Runs after a side-effecting call; detects drift outside the guarded argument paths (shell, plugins, etc.).</summary>
    ValueTask<ToolGuardDecision> AfterCallAsync(ToolGuardRequest request, CancellationToken ct = default);
}

/// <summary>The context the turn completion gate sees once the model has produced a final answer.</summary>
public sealed record TurnCompletionContext(
    string SessionId,
    string AgentId,
    string WorkingDirectory,
    int Depth,
    bool HadSideEffects,
    int RepairAttempt);

/// <summary>The turn completion gate's verdict; a denial carries structured feedback fed back to the model.</summary>
public sealed record TurnCompletionDecision(bool Allow, string? Feedback = null)
{
    public static TurnCompletionDecision Allowed { get; } = new(true);

    public static TurnCompletionDecision Deny(string feedback) => new(false, feedback);
}

/// <summary>
/// Harness-owned completion gate consulted before a root turn is allowed to finish. A denial keeps the turn running
/// and feeds the compact verification report back as a synthetic user message.
/// </summary>
public interface ITurnCompletionGate
{
    /// <summary>Captures the turn-start workspace baseline before any model or tool work runs.</summary>
    void BeginTurn(string sessionId, string workingDirectory);

    ValueTask<TurnCompletionDecision> CheckAsync(TurnCompletionContext context, CancellationToken ct = default);
}
