using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.IO;

namespace Forge.Verification;

/// <summary>
/// Harness-owned per-workspace contract state under the user data directory (never inside the agent-writable workspace):
/// the frozen baseline, the contract phase and the last verification receipt.
/// </summary>
public sealed class VerificationStateStore
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly string directory;
    private readonly Lock gate = new();

    public VerificationStateStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        directory = Path.Combine(Path.GetFullPath(dataDirectory), "verification", "workspaces");
    }

    public string StatePathFor(string workspaceRoot)
    {
        var normalized = WorkspacePath.Normalize(workspaceRoot);
        var hash = WorkspaceFiles.Sha256Hex(Encoding.UTF8.GetBytes(normalized));
        return Path.Combine(directory, hash + ".json");
    }

    public ContractState Load(string workspaceRoot)
    {
        var path = StatePathFor(workspaceRoot);
        lock (gate)
        {
            if (!File.Exists(path))
            {
                return ContractState.Unlocked;
            }

            try
            {
                var parsed = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                return parsed is null
                    ? UnreadableState(path, "the state root is not a JSON object")
                    : ReadState(parsed);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
            {
                return UnreadableState(path, exception.Message, exception);
            }
        }
    }

    /// <summary>Whether this workspace has any persisted contract-state marker, including an unlocked marker.</summary>
    public bool HasState(string workspaceRoot)
    {
        var path = StatePathFor(workspaceRoot);
        lock (gate)
        {
            return File.Exists(path);
        }
    }

    /// <summary>
    /// Persists an unlocked marker for a workspace that has a verification surface, so removing the surface files cannot
    /// silently turn off the guard or the completion gate. Existing state is never overwritten.
    /// </summary>
    public void EnsureMarker(string workspaceRoot)
    {
        var normalized = WorkspacePath.Normalize(workspaceRoot);
        var path = StatePathFor(normalized);
        lock (gate)
        {
            if (File.Exists(path))
            {
                return;
            }

            WriteStateFile(path, normalized, ContractState.Unlocked);
        }
    }

    private static ContractState UnreadableState(string path, string detail, Exception? exception = null)
    {
        var reason = $"contract state file '{path}' could not be read ({detail}); the workspace stays tampered until request_contract_change is approved.";
        ForgeLog.Error("verification", reason, exception);
        return ContractState.Unlocked with { Phase = ContractPhase.Tampered, Reason = reason };
    }

    public void Save(string workspaceRoot, ContractState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var normalized = WorkspacePath.Normalize(workspaceRoot);
        var path = StatePathFor(normalized);
        lock (gate)
        {
            WriteStateFile(path, normalized, state);
        }
    }

    private static void WriteStateFile(string path, string workspace, ContractState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = WriteState(workspace, state).ToJsonString(WriteOptions) + "\n";
        AtomicFile.WriteAllBytes(path, Encoding.UTF8.GetBytes(json));
    }

    public void Lock(
        string workspaceRoot,
        string reason,
        IReadOnlyDictionary<string, string> contractFiles,
        IReadOnlyList<string> contractDirectories,
        IReadOnlyDictionary<string, string> legacyTestFiles,
        IReadOnlyList<string> legacyTestDirectories,
        string? lockedFingerprint)
    {
        var state = new ContractState(
            ContractPhase.Locked,
            reason,
            new Dictionary<string, string>(contractFiles, StringComparer.Ordinal),
            [.. contractDirectories],
            new Dictionary<string, string>(legacyTestFiles, StringComparer.Ordinal),
            [.. legacyTestDirectories],
            Receipt: null,
            LockedFingerprint: lockedFingerprint);
        Save(workspaceRoot, state);
    }

    public void Unlock(string workspaceRoot, string? reason = null) =>
        Save(workspaceRoot, ContractState.Unlocked with { Reason = reason });

    public void Clear(string workspaceRoot)
    {
        var path = StatePathFor(workspaceRoot);
        lock (gate)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    public void MarkTampered(string workspaceRoot, string reason)
    {
        var state = Load(workspaceRoot);
        Save(workspaceRoot, state with { Phase = ContractPhase.Tampered, Reason = reason, Receipt = null });
    }

    public void SaveReceipt(string workspaceRoot, VerificationReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var state = Load(workspaceRoot);
        Save(workspaceRoot, state with { Receipt = receipt });
    }

    private static JsonObject WriteState(string workspace, ContractState state)
    {
        var root = new JsonObject
        {
            ["workspace"] = workspace,
            ["phase"] = state.Phase switch
            {
                ContractPhase.Locked => "locked",
                ContractPhase.Tampered => "tampered",
                _ => "unlocked",
            },
        };
        if (state.Reason is not null)
        {
            root["reason"] = state.Reason;
        }

        if (state.LockedFingerprint is { } lockedFingerprint)
        {
            root["lockedFingerprint"] = lockedFingerprint;
        }

        root["contractFiles"] = MapNode(state.ContractFiles);
        root["contractDirectories"] = ArrayNode(state.ContractDirectories);
        root["legacyTestFiles"] = MapNode(state.LegacyTestFiles);
        root["legacyTestDirectories"] = ArrayNode(state.LegacyTestDirectories);
        if (state.Receipt is { } receipt)
        {
            root["receipt"] = new JsonObject
            {
                ["fingerprint"] = receipt.Fingerprint,
                ["policy"] = new JsonObject
                {
                    ["mode"] = receipt.Policy.Mode == VerificationMode.FormalE2E ? "formal-e2e" : "hybrid",
                    ["freezeSpecsAndInvariants"] = receipt.Policy.FreezeSpecsAndInvariants,
                    ["requireFullTraceability"] = receipt.Policy.RequireFullTraceability,
                    ["rejectVacuousProofs"] = receipt.Policy.RejectVacuousProofs,
                    ["exemptLegacyUnitTests"] = receipt.Policy.ExemptLegacyUnitTests,
                },
                ["ruleIds"] = ArrayNode(receipt.RuleIds),
                ["completedAt"] = receipt.CompletedAt,
            };
        }

        return root;
    }

    private static ContractState ReadState(JsonObject root)
    {
        var phase = root["phase"]?.GetValue<string>() switch
        {
            "locked" => ContractPhase.Locked,
            "tampered" => ContractPhase.Tampered,
            _ => ContractPhase.Unlocked,
        };
        var reason = root["reason"]?.GetValue<string>();
        var lockedFingerprint = root["lockedFingerprint"]?.GetValue<string>();
        var contractFiles = ReadMap(root["contractFiles"]);
        var contractDirs = ReadArray(root["contractDirectories"]);
        var legacyFiles = ReadMap(root["legacyTestFiles"]);
        var legacyDirs = ReadArray(root["legacyTestDirectories"]);
        VerificationReceipt? receipt = null;
        if (root["receipt"] is JsonObject receiptNode
            && receiptNode["policy"] is JsonObject policyNode
            && receiptNode["fingerprint"]?.GetValue<string>() is { } fingerprint
            && receiptNode["completedAt"]?.GetValue<string>() is { } completedAt)
        {
            var mode = string.Equals(policyNode["mode"]?.GetValue<string>(), "formal-e2e", StringComparison.OrdinalIgnoreCase)
                ? VerificationMode.FormalE2E
                : VerificationMode.Hybrid;
            var policy = new VerificationPolicy(
                mode,
                policyNode["freezeSpecsAndInvariants"]?.GetValue<bool>() ?? true,
                policyNode["requireFullTraceability"]?.GetValue<bool>() ?? true,
                policyNode["rejectVacuousProofs"]?.GetValue<bool>() ?? true,
                policyNode["exemptLegacyUnitTests"]?.GetValue<bool>() ?? true);
            receipt = new VerificationReceipt(fingerprint, policy, ReadArray(receiptNode["ruleIds"]), completedAt);
        }

        return new ContractState(phase, reason, contractFiles, contractDirs, legacyFiles, legacyDirs, receipt, lockedFingerprint);
    }

    private static JsonObject MapNode(IReadOnlyDictionary<string, string> values)
    {
        var node = new JsonObject();
        foreach (var pair in values.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            node[pair.Key] = pair.Value;
        }

        return node;
    }

    private static JsonArray ArrayNode(IReadOnlyList<string> values)
    {
        var node = new JsonArray();
        foreach (var value in values)
        {
            node.Add((JsonNode?)value);
        }

        return node;
    }

    private static Dictionary<string, string> ReadMap(JsonNode? node)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach (var pair in obj)
            {
                if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text))
                {
                    map[pair.Key] = text;
                }
            }
        }

        return map;
    }

    private static List<string> ReadArray(JsonNode? node)
    {
        var values = new List<string>();
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is JsonValue value && value.TryGetValue<string>(out var text))
                {
                    values.Add(text);
                }
            }
        }

        return values;
    }
}
