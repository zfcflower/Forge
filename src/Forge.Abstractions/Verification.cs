namespace Forge.Abstractions;

/// <summary>Which verification policy a workspace runs under.</summary>
public enum VerificationMode
{
    /// <summary>Formal verification plus real E2E, with zero-Mock pure-function golden samples allowed in the unit layer.</summary>
    Hybrid,

    /// <summary>Formal verification plus real E2E only; legacy unit tests are exempt from rule coverage.</summary>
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
    bool RequireFullTraceability,
    bool RejectVacuousProofs,
    bool ExemptLegacyUnitTests)
{
    /// <summary>The fresh-install policy: Hybrid with every guardrail enabled.</summary>
    public static VerificationPolicy Default { get; } = new(
        VerificationMode.Hybrid,
        RequireFullTraceability: true,
        RejectVacuousProofs: true,
        ExemptLegacyUnitTests: true);
}

/// <summary>The harness verification tool name shared by Core and App.</summary>
public static class VerificationToolNames
{
    public const string VerifySpecs = "verify_specs";
}

/// <summary>The verification mode in force and the layer each rule tag binds to under it.</summary>
public static class VerificationModeGuide
{
    /// <summary>The mode token tool payloads carry: <c>Hybrid</c> or <c>FormalE2E</c>.</summary>
    public static string Name(VerificationMode mode) => mode == VerificationMode.FormalE2E ? "FormalE2E" : "Hybrid";

    /// <summary>The guidance the model receives when it writes or updates a Spec.</summary>
    public static string Describe(VerificationMode mode) => mode == VerificationMode.FormalE2E
        ? "Verification mode Formal+E2E: [invariant] binds FormalTests and E2ETests; [formal:*] binds FormalTests; [e2e] binds E2ETests; [unit] must bind FormalTests or E2ETests (the unit layer is disabled); [manual] is a human checklist. No Mock frameworks and no InternalsVisibleTo into verification layers."
        : "Verification mode Hybrid: [invariant] binds FormalTests and E2ETests; [formal:*] binds FormalTests; [e2e] binds E2ETests; [unit] binds UnitTests (zero-Mock golden samples); [manual] is a human checklist. No Mock frameworks and no InternalsVisibleTo into verification layers.";
}
