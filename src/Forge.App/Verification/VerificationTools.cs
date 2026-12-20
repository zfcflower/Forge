using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Verification;

namespace Forge.App.Verification;

/// <summary>Asks the user (through the session's approval card) to approve a contract lock or unlock.</summary>
internal delegate ValueTask<bool> VerificationApprovalPath(string toolName, string argumentsJson, CancellationToken ct);

/// <summary>The single authoritative verification gate tool (<c>verify_specs</c>).</summary>
internal sealed class VerifySpecsTool : ITool
{
    private readonly VerificationEngine engine;
    private readonly Func<string, VerificationPolicy> policyProvider;
    private readonly VerificationApprovalPath approve;

    /// <summary>The arguments this tool declares, read once from its own schema: an argument outside it is refused, never ignored.</summary>
    private readonly ToolArguments declared;

    public VerifySpecsTool(
        VerificationEngine engine,
        Func<string, VerificationPolicy> policyProvider,
        VerificationApprovalPath approve)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(policyProvider);
        ArgumentNullException.ThrowIfNull(approve);
        this.engine = engine;
        this.policyProvider = policyProvider;
        this.approve = approve;
        declared = ToolArguments.FromSchema(Definition.InputSchemaJson);
    }

    public ToolDefinition Definition { get; } = new(
        VerificationToolNames.VerifySpecs,
        "Run the verification gate. `verify` (default) audits tagged Specs, static anti-cheat/traceability rules and executes the "
        + "allowed Formal/E2E (plus Hybrid Unit) test layers, issuing a receipt only for the full run. `contract` runs the Spec/static/traceability audit only. "
        + "`lock` runs the audit then asks the user to freeze contract files before product edits. Optional `rules`/`seed` trigger a targeted inner-loop run. "
        + "Returns compact JSON: mode, passed, stage, coverage, gaps, diagnostics, manual checklist, run summaries and nextStep.",
        """
        {"type":"object","properties":{"action":{"type":"string","enum":["verify","contract","lock"],"description":"verify (default), contract audit only, or lock contract (user approval required)."},"rules":{"type":"array","items":{"type":"string"},"description":"Optional rule ids for a targeted verification run."},"seed":{"type":"string","description":"Optional reproduction seed for targeted formal tests."}},"additionalProperties":false}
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
            return Error($"verify_specs arguments are not valid JSON: {exception.Message}");
        }

        using (document)
        {
            var arguments = document.RootElement;
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return Error("verify_specs arguments must be a JSON object.");
            }

            if (declared.UnknownProperty(arguments) is { } unknown)
            {
                return Error($"verify_specs: {unknown}");
            }

            var action = StringValue(arguments, "action")?.Trim().ToLowerInvariant() ?? "verify";
            if (action is not ("verify" or "contract" or "lock"))
            {
                return Error("verify_specs: 'action' must be verify, contract or lock.");
            }

            var rules = StringArray(arguments, "rules", out var rulesError);
            if (rulesError is not null)
            {
                return Error("verify_specs: " + rulesError);
            }

            var seed = StringValue(arguments, "seed");
            try
            {
                var policy = policyProvider(context.WorkingDirectory);
                if (action == "contract")
                {
                    var audit = await engine.AuditContractAsync(context.WorkingDirectory, policy, ct).ConfigureAwait(false);
                    return new ToolResult(audit.ToJson(), IsError: !audit.Passed);
                }

                if (action == "lock")
                {
                    var audit = await engine.AuditContractAsync(context.WorkingDirectory, policy, ct).ConfigureAwait(false);
                    if (!audit.Passed)
                    {
                        return new ToolResult(audit.ToJson(), IsError: true);
                    }

                    var summary = LockApprovalArguments(context.WorkingDirectory, policy, audit);
                    if (!await approve(VerificationToolNames.VerifySpecs, summary, ct).ConfigureAwait(false))
                    {
                        return Error("Contract lock was denied by the user; the contract remains unlocked.");
                    }

                    var locked = await engine.LockContractAsync(context.WorkingDirectory, policy, ct).ConfigureAwait(false);
                    return new ToolResult(locked.Report.ToJson(), IsError: !locked.Succeeded);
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

    private static string LockApprovalArguments(string workspace, VerificationPolicy policy, VerificationReport audit)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("action", "lock_contract");
            writer.WriteString("workspace", workspace);
            writer.WriteString("mode", policy.Mode == VerificationMode.FormalE2E ? "FormalE2E" : "Hybrid");
            writer.WriteNumber("rulesTotal", audit.RulesTotal);
            writer.WriteNumber("rulesCovered", audit.RulesCovered);
            writer.WriteNumber("manualChecks", audit.ManualChecks.Count);
            writer.WriteStartArray("gaps");
            foreach (var gap in audit.Gaps)
            {
                writer.WriteStringValue(gap);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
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

/// <summary>The user-approval channel that unlocks a frozen/tampered contract before Spec or test edits.</summary>
internal sealed class RequestContractChangeTool : ITool
{
    private readonly VerificationEngine engine;
    private readonly VerificationApprovalPath approve;

    /// <summary>The arguments this tool declares, read once from its own schema: an argument outside it is refused, never ignored.</summary>
    private readonly ToolArguments declared;

    public RequestContractChangeTool(VerificationEngine engine, VerificationApprovalPath approve)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(approve);
        this.engine = engine;
        this.approve = approve;
        declared = ToolArguments.FromSchema(Definition.InputSchemaJson);
    }

    public ToolDefinition Definition { get; } = new(
        VerificationToolNames.RequestContractChange,
        "Ask the user to unlock a locked or tampered verification contract so Specs, shared invariants or bound tests can be corrected. "
        + "Requires a non-empty `reason` and optionally the intended `rules`. Never self-approves: after user approval, edit contract files and re-lock with verify_specs action=lock.",
        """
        {"type":"object","properties":{"reason":{"type":"string","description":"Why the contract must change."},"rules":{"type":"array","items":{"type":"string"},"description":"Rule ids the change intends to edit."}},"required":["reason"],"additionalProperties":false}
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
            return new ToolResult($"request_contract_change arguments are not valid JSON: {exception.Message}", IsError: true);
        }

        using (document)
        {
            var root = document.RootElement;
            if (declared.UnknownProperty(root) is { } unknown)
            {
                return new ToolResult($"request_contract_change: {unknown}", IsError: true);
            }

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("reason", out var reasonElement)
                || reasonElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(reasonElement.GetString()))
            {
                return new ToolResult("request_contract_change requires a non-empty 'reason'.", IsError: true);
            }

            var reason = reasonElement.GetString()!.Trim();
            if (!engine.IsActive(context.WorkingDirectory))
            {
                return new ToolResult("No active verification contract exists for this workspace.", IsError: true);
            }

            var state = engine.StateFor(context.WorkingDirectory);
            var clearingMarker = state.Phase == ContractPhase.Unlocked;
            if (clearingMarker && engine.HasVerificationSurfaceFiles(context.WorkingDirectory))
            {
                return new ToolResult(
                    "The contract is already unlocked; edit contract files and re-lock with verify_specs action=lock.",
                    IsError: true);
            }

            var summary = BuildApprovalArguments(root, reason, clearingMarker ? "remove_contract_state" : "unlock_contract");
            if (!await approve(VerificationToolNames.RequestContractChange, summary, ct).ConfigureAwait(false))
            {
                return new ToolResult(
                    clearingMarker
                        ? "Contract state removal was denied by the user; the marker stays."
                        : "Contract change was denied by the user; the contract stays frozen.",
                    IsError: true);
            }

            if (clearingMarker)
            {
                engine.ClearContractState(context.WorkingDirectory);
                return new ToolResult(
                    "{\"removed\":true,\"nextStep\":\"No verification artifacts remain; product edits are allowed until a new Spec or verification layer project is added.\"}");
            }

            engine.UnlockContract(context.WorkingDirectory, reason);
            return new ToolResult(
                "{\"unlocked\":true,\"nextStep\":\"Edit contract files (Specs/layer tests/invariants), then call verify_specs action=lock and wait for user approval before product edits.\"}");
        }
    }

    private static string BuildApprovalArguments(JsonElement root, string reason, string action)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("action", action);
            writer.WriteString("reason", reason);
            writer.WriteStartArray("rules");
            if (root.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in rules.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } rule)
                    {
                        writer.WriteStringValue(rule.Trim());
                    }
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
