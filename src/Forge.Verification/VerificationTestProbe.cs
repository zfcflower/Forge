using System.Text.Json;

namespace Forge.Verification;

/// <summary>
/// Binds one test class or method to a numbered Spec rule. The rule id must exist in an active Spec; the project the
/// attribute lives in determines the <see cref="VerificationTestLayer"/> that satisfies the rule's routing.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class SpecRuleAttribute(string ruleId) : Attribute
{
    public string RuleId { get; } = !string.IsNullOrWhiteSpace(ruleId)
        ? ruleId.Trim()
        : throw new ArgumentException("A Spec rule id must not be empty.", nameof(ruleId));
}

/// <summary>Marks a deterministic regression test reduced from a verification counterexample or seed.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class ReducedRegressionAttribute(string ruleId) : Attribute
{
    public string RuleId { get; } = !string.IsNullOrWhiteSpace(ruleId)
        ? ruleId.Trim()
        : throw new ArgumentException("A Spec rule id must not be empty.", nameof(ruleId));
}

/// <summary>
/// The tiny instrumentation layer test projects use to report engine use, classification hits and reduced
/// counterexamples to the trusted verifier. Outside a verification run (<c>FORGE_VERIFY_RECEIPT</c> unset) every call is
/// a no-op, so the same tests run normally under <c>dotnet test</c>.
/// </summary>
public static class VerificationTestProbe
{
    public const string ReceiptVariable = "FORGE_VERIFY_RECEIPT";
    public const string RulesVariable = "FORGE_VERIFY_RULES";
    public const string SeedVariable = "FORGE_VERIFY_SEED";
    public const string StrictVariable = "FORGE_VERIFY_STRICT";

    private static readonly Lock Gate = new();

    /// <summary>The reproduction seed injected by a targeted run, or null.</summary>
    public static string? Seed => Environment.GetEnvironmentVariable(SeedVariable);

    /// <summary>Whether vacuous-proof rejection asked the suite to run in strict mode.</summary>
    public static bool Strict => string.Equals(Environment.GetEnvironmentVariable(StrictVariable), "1", StringComparison.Ordinal);

    public static void RecordEngine(string engine) => Write("engine", engine);

    public static void RecordCategory(string category) => Write("category", category);

    public static void RecordCounterexample(string sequence) => Write("counterexample", sequence);

    private static void Write(string type, string value)
    {
        var path = Environment.GetEnvironmentVariable(ReceiptVariable);
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var encoded = JsonEncodedText.Encode(value.Trim()).ToString();
        var line = string.Concat("{\"type\":\"", type, "\",\"value\":\"", encoded, "\"}\n");
        lock (Gate)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.AppendAllText(path, line);
        }
    }
}
