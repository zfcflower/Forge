using System.Text.Json;
using Forge.Abstractions;
using Forge.IO;

namespace Forge.Verification;

/// <summary>
/// The single pre/post tool guard shared by direct agent calls, script inner calls, plugin calls and provider-owned calls.
/// It enforces the contract lifecycle: policy files stay user-controlled, contract files freeze while locked, product
/// writes wait for a lock, Formal+E2E refuses unit-test writes, and post-call drift invalidates the contract.
/// </summary>
public sealed class VerificationToolGuard(VerificationEngine engine, Func<string, VerificationPolicy> policyProvider) : IToolGuard
{
    private static readonly HashSet<string> PathWriteTools = new(StringComparer.Ordinal)
    {
        "write", "edit", "patch", "copy", "move", "delete",
    };

    private static readonly HashSet<string> HarnessTools = new(StringComparer.Ordinal)
    {
        VerificationToolNames.VerifySpecs,
        VerificationToolNames.ContractChange,
        "spawn_agent", "subagent",
        "todo_list", "todo_add", "todo_update", "todo_promote", "todo_remove", "todo_write", "todo_plan_summary",
        "ask_user", "skill", "message_session",
        "wait", "cancel", "models",
    };

    public async ValueTask<ToolGuardDecision> BeforeCallAsync(ToolGuardRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SideEffect == ToolSideEffect.ReadOnly)
        {
            return ToolGuardDecision.Allowed;
        }

        if (string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            return ToolGuardDecision.Allowed;
        }

        var root = WorkspacePath.Normalize(request.WorkingDirectory);
        var policy = policyProvider(root);
        var active = engine.IsActive(root);
        var state = engine.StateFor(root);
        var tool = request.ToolName;

        if (string.Equals(tool, VerificationToolNames.VerifySpecs, StringComparison.Ordinal)
            || string.Equals(tool, VerificationToolNames.ContractChange, StringComparison.Ordinal))
        {
            return ToolGuardDecision.Allowed;
        }

        var targets = AnalyzeWriteTargets(tool, request.ArgumentsJson, root);
        TargetAnalysis? explicitTargets = null;
        if (request.TargetPaths is { Count: > 0 })
        {
            explicitTargets = ClassifyExplicitPaths(request.TargetPaths, root);
            if (targets.Paths.Count == 0 && !targets.OutsideWorkspace && !targets.Wildcard)
            {
                targets = explicitTargets;
            }
        }

        if (targets.Paths.Any(static target => target.Kind == VerificationPathKind.PolicyFile)
            || (explicitTargets is not null && explicitTargets.Paths.Any(static target => target.Kind == VerificationPathKind.PolicyFile)))
        {
            return ToolGuardDecision.Deny(
                ".forge/verification.json is user/harness-controlled; change verification settings through the Settings page, not tool calls.");
        }

        if (!active)
        {
            return ToolGuardDecision.Allowed;
        }

        if (state.Phase == ContractPhase.Locked && !engine.VerifyIntegrity(root, policy).Intact)
        {
            state = engine.StateFor(root);
        }

        if (state.Phase == ContractPhase.Tampered)
        {
            return ToolGuardDecision.Deny(
                "The verification contract baseline drifted and is marked tampered. Call contract_change (user approval required) before making more changes."
                + (state.Reason is { Length: > 0 } reason ? " Reason: " + reason : string.Empty));
        }

        if (policy.Mode == VerificationMode.FormalE2E
            && targets.Paths.Any(static target => target.Kind is VerificationPathKind.UnitTests or VerificationPathKind.LegacyTests))
        {
            return ToolGuardDecision.Deny(
                "Formal+E2E mode forbids creating or modifying unit-test projects/files. Move pure logic to FormalTests (property test) or boundary behavior to E2ETests.");
        }

        if (string.Equals(tool, "spec_edit", StringComparison.Ordinal))
        {
            return state.Phase == ContractPhase.Locked
                ? ToolGuardDecision.Deny("Specs are frozen while the contract is locked. Call contract_change and obtain user approval first.")
                : ToolGuardDecision.Allowed;
        }

        if (request.ProviderOwned && targets.Paths.Count == 0 && !targets.OutsideWorkspace)
        {
            // External ACP tools use provider-specific schemas that PathWriteTools cannot map.
            // Delegate non-tampered calls to DefaultApprovalPolicy and validate baseline drift in AfterCallAsync.
            return ToolGuardDecision.Allowed;
        }

        if (targets.Wildcard)
        {
            return ToolGuardDecision.Deny(
                "Glob/wildcard file mutations are not allowed while the verification contract is active; name explicit paths (or use spec_edit for Specs).");
        }

        if (targets.ParseFailed)
        {
            return ToolGuardDecision.Deny("The tool arguments could not be mapped to explicit workspace paths while the verification contract is active.");
        }

        if (targets.OutsideWorkspace)
        {
            return ToolGuardDecision.Deny(
                "Paths outside the workspace cannot be modified while a verification contract is active.");
        }

        if (targets.Paths.Count > 0)
        {
            if (state.Phase == ContractPhase.Locked)
            {
                foreach (var target in targets.Paths)
                {
                    if (IsFrozen(target, root, policy, state))
                    {
                        return ToolGuardDecision.Deny(
                            $"'{target.Relative}' is part of the frozen verification contract and cannot be edited while locked. Call contract_change and obtain user approval first.");
                    }
                }

                return ToolGuardDecision.Allowed;
            }

            if (request.ProviderOwned)
            {
                // Non-policy, non-frozen ACP targets during unlocked phases delegate to DefaultApprovalPolicy
                // and rely on AfterCallAsync for baseline drift verification.
                return ToolGuardDecision.Allowed;
            }

            foreach (var target in targets.Paths)
            {
                if (!IsAllowedBeforeLock(target, root))
                {
                    return ToolGuardDecision.Deny(
                        $"Contract is not locked: '{target.Relative}' is product code. Finish the contract audit, lock it with {VerificationToolNames.VerifySpecs} action=lock (user approval required), then edit product code.");
                }

                if (target.Kind == VerificationPathKind.BuildConfig && ContainsDangerousBuildDirective(request.ArgumentsJson))
                {
                    return ToolGuardDecision.Deny(
                        $"Contract is not locked: '{target.Relative}' cannot add MSBuild <Target> or <Exec> directives before locking the contract.");
                }
            }

            return ToolGuardDecision.Allowed;
        }

        // Non-path side-effecting tools: contract phase allows harness/control tools, script orchestration whose inner
        // calls are guarded individually, and safe read-only/build-test shell commands for contract self-testing.
        if (HarnessTools.Contains(tool)
            || string.Equals(tool, "run_code", StringComparison.Ordinal)
            || (string.Equals(tool, "shell", StringComparison.Ordinal) && IsSafeUnlockedShellCommand(request.ArgumentsJson)))
        {
            return ToolGuardDecision.Allowed;
        }

        if (state.Phase == ContractPhase.Locked)
        {
            return ToolGuardDecision.Allowed;
        }

        return ToolGuardDecision.Deny(
            $"Tool '{tool}' can change the workspace and is blocked until the verification contract is locked. Complete the contract audit, then call {VerificationToolNames.VerifySpecs} action=lock (user approval required).");
    }

    public ValueTask<ToolGuardDecision> AfterCallAsync(ToolGuardRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SideEffect == ToolSideEffect.ReadOnly || string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            return ValueTask.FromResult(ToolGuardDecision.Allowed);
        }

        var root = WorkspacePath.Normalize(request.WorkingDirectory);
        engine.Invalidate(root);
        var state = engine.StateFor(root);
        if (state.Phase == ContractPhase.Locked)
        {
            var policy = policyProvider(root);
            var integrity = engine.VerifyIntegrity(root, policy);
            if (!integrity.Intact)
            {
                var paths = string.Join(", ", integrity.DriftedPaths.Take(8));
                return ValueTask.FromResult(ToolGuardDecision.Deny(
                    $"Contract baseline drifted after the call ({paths}). The contract is marked tampered; call {VerificationToolNames.ContractChange} and obtain user approval before continuing."));
            }
        }

        return ValueTask.FromResult(ToolGuardDecision.Allowed);
    }

    private static bool IsFrozen(WriteTarget target, string root, VerificationPolicy policy, ContractState state)
    {
        if (target.Kind is VerificationPathKind.ExistingSpec or VerificationPathKind.SpecCandidate or VerificationPathKind.SpecsProject
            && !policy.FreezeSpecsAndInvariants)
        {
            return false;
        }

        if (VerificationPaths.IsContractPath(target.Kind))
        {
            return true;
        }

        // A directory target can contain a frozen Spec, invariant or layer project even though its own name looks like
        // product code (for example deleting src/Demo recursively while src/Demo/SPEC.md is frozen).
        if (!Directory.Exists(Path.Combine(root, target.Relative)))
        {
            return false;
        }

        foreach (var frozen in state.ContractFiles.Keys)
        {
            if (VerificationPaths.IsUnderDirectory(frozen, target.Relative))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsAllowedBeforeLock(WriteTarget target, string root) =>
        target.Kind is VerificationPathKind.WorkspaceScratch or VerificationPathKind.BuildConfig or VerificationPathKind.ExistingSpec
        || (target.Kind == VerificationPathKind.SpecCandidate && (engine.IsExistingSpecPath(root, target.Relative) || string.Equals(Path.GetFileName(target.Relative), "SPEC.md", StringComparison.OrdinalIgnoreCase)))
        || VerificationPaths.IsContractPath(target.Kind);

    private static bool IsSafeUnlockedShellCommand(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("command", out var commandProp)
                || commandProp.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var command = (commandProp.GetString() ?? string.Empty).Trim();
            if (command.Length == 0 || command.IndexOfAny(['>', '<', '|', ';', '&', '`', '\n', '\r']) >= 0 || command.Contains("$(", StringComparison.Ordinal))
            {
                return false;
            }

            if (StartsWithVerb(command, "dotnet build")
                || StartsWithVerb(command, "dotnet test")
                || StartsWithVerb(command, "dotnet restore"))
            {
                return true;
            }

            if (StartsWithVerb(command, "git status")
                || StartsWithVerb(command, "git diff")
                || StartsWithVerb(command, "git log")
                || StartsWithVerb(command, "git show")
                || StartsWithVerb(command, "git rev-parse"))
            {
                return !HasGitOutputOption(command);
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasGitOutputOption(string command)
    {
        foreach (var token in command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Equals("--output", StringComparison.OrdinalIgnoreCase)
                || token.Equals("-o", StringComparison.Ordinal)
                || token.StartsWith("--output=", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsDangerousBuildDirective(string argumentsJson) =>
        !string.IsNullOrWhiteSpace(argumentsJson)
        && (argumentsJson.Contains("<Exec", StringComparison.OrdinalIgnoreCase)
            || argumentsJson.Contains("<Target", StringComparison.OrdinalIgnoreCase));

    private static bool StartsWithVerb(string command, string prefix) =>
        command.Equals(prefix, StringComparison.OrdinalIgnoreCase)
        || (command.Length > prefix.Length
            && command.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && char.IsWhiteSpace(command[prefix.Length]));

    private TargetAnalysis AnalyzeWriteTargets(string tool, string argumentsJson, string root)
    {
        if (!PathWriteTools.Contains(tool))
        {
            return TargetAnalysis.Empty;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        }
        catch (JsonException)
        {
            return new TargetAnalysis([], Wildcard: false, ParseFailed: true, OutsideWorkspace: false);
        }

        using (document)
        {
            var rootElement = document.RootElement;
            if (rootElement.ValueKind != JsonValueKind.Object)
            {
                return new TargetAnalysis([], Wildcard: false, ParseFailed: true, OutsideWorkspace: false);
            }

            var rawPaths = new List<string>();
            var wildcard = false;
            if (string.Equals(tool, "write", StringComparison.Ordinal) || string.Equals(tool, "edit", StringComparison.Ordinal))
            {
                ReadStringOrArray(rootElement, "path", rawPaths, ref wildcard);
            }
            else if (string.Equals(tool, "delete", StringComparison.Ordinal))
            {
                ReadStringOrArray(rootElement, "path", rawPaths, ref wildcard);
            }
            else if (string.Equals(tool, "copy", StringComparison.Ordinal))
            {
                ReadString(rootElement, "to", rawPaths, ref wildcard);
            }
            else if (string.Equals(tool, "move", StringComparison.Ordinal))
            {
                ReadStringOrArray(rootElement, "from", rawPaths, ref wildcard);
                ReadString(rootElement, "to", rawPaths, ref wildcard);
            }
            else if (string.Equals(tool, "patch", StringComparison.Ordinal))
            {
                if (rootElement.TryGetProperty("patchText", out var patch) && patch.ValueKind == JsonValueKind.String)
                {
                    ExtractPatchPaths(patch.GetString() ?? string.Empty, rawPaths);
                }
                else
                {
                    return new TargetAnalysis([], Wildcard: false, ParseFailed: true, OutsideWorkspace: false);
                }
            }

            if (rawPaths.Count == 0)
            {
                return new TargetAnalysis([], Wildcard: false, ParseFailed: true, OutsideWorkspace: false);
            }

            var targets = new List<WriteTarget>();
            var outsideWorkspace = false;
            foreach (var raw in rawPaths)
            {
                if (TryRelative(root, raw, out var relative))
                {
                    var kind = engine.IsExistingSpecPath(root, relative)
                        ? VerificationPathKind.ExistingSpec
                        : VerificationPaths.Classify(relative);
                    targets.Add(new WriteTarget(relative, kind));
                }
                else
                {
                    outsideWorkspace = true;
                }
            }

            return new TargetAnalysis(targets, wildcard, ParseFailed: false, outsideWorkspace);
        }
    }

    private TargetAnalysis ClassifyExplicitPaths(IReadOnlyList<string> rawPaths, string root)
    {
        var targets = new List<WriteTarget>(rawPaths.Count);
        var outsideWorkspace = false;
        var wildcard = false;
        foreach (var raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (raw.IndexOfAny(['*', '?', '[']) >= 0)
            {
                wildcard = true;
            }

            if (TryRelative(root, raw, out var relative))
            {
                var kind = engine.IsExistingSpecPath(root, relative)
                    ? VerificationPathKind.ExistingSpec
                    : VerificationPaths.Classify(relative);
                targets.Add(new WriteTarget(relative, kind));
            }
            else
            {
                outsideWorkspace = true;
            }
        }

        return new TargetAnalysis(targets, wildcard, ParseFailed: false, outsideWorkspace);
    }

    private static void ReadString(JsonElement root, string name, List<string> values, ref bool wildcard)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (ContainsWildcard(text))
        {
            wildcard = true;
        }

        values.Add(text.Trim());
    }

    private static void ReadStringOrArray(JsonElement root, string name, List<string> values, ref bool wildcard)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            ReadString(root, name, values, ref wildcard);
            return;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = item.GetString();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (ContainsWildcard(text))
            {
                wildcard = true;
            }

            values.Add(text.Trim());
        }
    }

    private static void ExtractPatchPaths(string patchText, List<string> paths)
    {
        foreach (var line in patchText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("*** Add File:", StringComparison.Ordinal))
            {
                Add(trimmed["*** Add File:".Length..]);
            }
            else if (trimmed.StartsWith("*** Delete File:", StringComparison.Ordinal))
            {
                Add(trimmed["*** Delete File:".Length..]);
            }
            else if (trimmed.StartsWith("*** Update File:", StringComparison.Ordinal))
            {
                Add(trimmed["*** Update File:".Length..]);
            }
            else if (trimmed.StartsWith("*** Move to:", StringComparison.Ordinal))
            {
                Add(trimmed["*** Move to:".Length..]);
            }
        }

        void Add(string value)
        {
            var path = value.Trim();
            if (path.Length > 0)
            {
                paths.Add(path);
            }
        }
    }

    private static bool ContainsWildcard(string path) => path.IndexOfAny(['*', '?', '[', ']', '{', '}']) >= 0;

    private static bool TryRelative(string root, string rawPath, out string relative)
    {
        relative = string.Empty;
        var trimmed = rawPath.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('~'))
        {
            return false;
        }

        string full;
        try
        {
            full = WorkspacePath.Normalize(Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(root, trimmed));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!WorkspacePath.IsUnder(full, root))
        {
            return false;
        }

        relative = Path.GetRelativePath(root, full).Replace('\\', '/');
        return relative.Length > 0 && !relative.StartsWith("..", StringComparison.Ordinal);
    }

    private sealed record WriteTarget(string Relative, VerificationPathKind Kind);

    private sealed record TargetAnalysis(IReadOnlyList<WriteTarget> Paths, bool Wildcard, bool ParseFailed, bool OutsideWorkspace)
    {
        public static TargetAnalysis Empty { get; } = new([], Wildcard: false, ParseFailed: false, OutsideWorkspace: false);
    }
}
