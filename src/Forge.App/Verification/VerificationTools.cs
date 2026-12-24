using System.Text.Json;
using Forge.Abstractions;
using Forge.Workspace;

namespace Forge.App.Verification;

/// <summary>The on-demand verification tool (<c>verify_specs</c>): Spec and static audits plus the required layer runs.</summary>
internal sealed class VerifySpecsTool : ITool
{
    private readonly VerificationEngine engine;
    private readonly Func<string, VerificationPolicy> policyProvider;

    /// <summary>The arguments this tool declares, read once from its own schema: an argument outside it is refused, never ignored.</summary>
    private readonly ToolArguments declared;

    public VerifySpecsTool(
        VerificationEngine engine,
        Func<string, VerificationPolicy> policyProvider)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(policyProvider);
        this.engine = engine;
        this.policyProvider = policyProvider;
        declared = ToolArguments.FromSchema(Definition.InputSchemaJson);
    }

    public ToolDefinition Definition { get; } = new(
        VerificationToolNames.VerifySpecs,
        "Run the verification check on demand. `verify` (default) audits tagged Specs and static anti-cheat/traceability rules and "
        + "executes the test layers the active rules require (Formal/E2E, plus Unit in Hybrid mode); `audit` runs the Spec/static/traceability audit only. "
        + "`rules` (rule ids) and `seed` (reproduction seed for the layer runs) apply to `verify` only and are refused with `audit`. "
        + "Returns compact JSON: mode, passed, stage, rulesTotal, rulesCovered, gaps, diagnostics, manual, runs and nextStep.",
        """
        {"type":"object","properties":{"action":{"type":"string","enum":["verify","audit"],"description":"verify (default) or audit only."},"rules":{"type":"array","items":{"type":"string"},"description":"Rule ids for a targeted `verify` run (refused with `audit`)."},"seed":{"type":"string","description":"Reproduction seed for a targeted `verify` run (refused with `audit`)."}},"additionalProperties":false}
        """);

    public ToolSideEffect SideEffect => ToolSideEffect.Execute;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        }
        catch (JsonException exception)
        {
            return Error(ToolArgumentError.NotJson(Definition.Name, exception.Message));
        }

        using (document)
        {
            var arguments = document.RootElement;
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return Error(ToolArgumentError.NotAnObject(Definition.Name, ToolArgumentError.KindOf(arguments.ValueKind)));
            }

            if (declared.UnknownProperty(arguments, "verify_specs") is { } unknown)
            {
                return Error(unknown);
            }

            var action = StringValue(arguments, "action")?.Trim().ToLowerInvariant() ?? "verify";
            if (action is not ("verify" or "audit"))
            {
                return Error(ToolArgumentError.Refusal(Definition.Name, "'action' must be verify or audit."));
            }

            var rules = StringArray(arguments, "rules", out var rulesError);
            if (rulesError is not null)
            {
                return Error(ToolArgumentError.Refusal(Definition.Name, rulesError));
            }

            var seed = StringValue(arguments, "seed");
            if (action == "audit" && (rules is not null || seed is not null))
            {
                return Error(ToolArgumentError.Refusal(Definition.Name, "'rules' and 'seed' apply to `verify` only."));
            }

            try
            {
                var policy = policyProvider(context.WorkingDirectory);
                if (action == "audit")
                {
                    var audit = await VerificationEngine.AuditAsync(context.WorkingDirectory, policy, ct).ConfigureAwait(false);
                    return new ToolResult(audit.ToJson(), IsError: !audit.Passed);
                }

                var report = await engine.VerifyAsync(
                        context.WorkingDirectory,
                        policy,
                        new VerificationRequest(rules, seed),
                        ct)
                    .ConfigureAwait(false);
                return new ToolResult(report.ToJson(), IsError: !report.Passed);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                return Error("verify_specs failed: " + exception.Message);
            }
        }
    }

    private static string? StringValue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IReadOnlyList<string>? StringArray(JsonElement root, string name, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            error = $"'{name}' must be an array of strings.";
            return null;
        }

        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                error = $"'{name}' must contain non-empty strings.";
                return null;
            }

            list.Add(item.GetString()!.Trim());
        }

        return list.Count == 0 ? null : list;
    }

    private static ToolResult Error(string message) => new(message, IsError: true);
}
