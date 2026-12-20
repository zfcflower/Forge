using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Abstractions;
using Forge.App.Composition;
using Forge.App.Logging;
using Forge.App.Providers;
using Forge.IO;
using ZLogger;

namespace Forge.App.Verification;

/// <summary>One workspace's effective verification policy together with where it came from and any load problem.</summary>
internal sealed record VerificationWorkspaceState(VerificationPolicy Policy, bool HasOverride, string? Problem);

/// <summary>Raised after a global or workspace verification policy write or refresh changed what the policy source answers.</summary>
internal sealed class VerificationChangedEventArgs(string? workspaceDirectory) : EventArgs
{
    /// <summary>The normalized workspace whose policy changed, or null when the global section changed and may affect every workspace.</summary>
    public string? WorkspaceDirectory { get; } = workspaceDirectory;
}

/// <summary>
/// The one source of the verification policy: the global <c>verification</c> section of <c>settings.json</c> and an
/// optional <c>&lt;workspace&gt;/.forge/verification.json</c> whose fields override the global values individually.
/// <para>Both reads and writes are source-generation-free JSON-node work like the other settings stores, so the app stays
/// Native AOT compatible. Malformed fields fall back per field (global to the default, workspace to the global value) and
/// are reported through <see cref="GlobalProblem"/> / <see cref="WorkspaceState"/>. A file that is not valid JSON is never
/// overwritten by a save.</para>
/// <para>Writes update the in-memory snapshot and raise <see cref="Changed"/> immediately, so the settings page and the
/// title-row badge see a mode switch without restarting the host; <see cref="Refresh"/> picks up hand edits by inspecting
/// each file's timestamp and length.</para>
/// </summary>
internal sealed class VerificationPolicyService
{
    private const string GlobalSectionName = "verification";
    private const string WorkspaceFileName = "verification.json";
    private const string HybridToken = "hybrid";
    private const string FormalE2EToken = "formal-e2e";

    private readonly string settingsPath;
    private readonly Lock gate = new();
    private readonly Dictionary<string, WorkspaceEntry> workspaces = new(WorkspacePath.Comparer);
    private GlobalEntry global;

    public VerificationPolicyService(string settingsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        this.settingsPath = Path.GetFullPath(settingsPath);
        global = ReadGlobal();
    }

    /// <summary>The persistence path of the workspace override file for <paramref name="workspaceDirectory"/>.</summary>
    public static string WorkspaceFilePath(string workspaceDirectory)
    {
        var root = NormalizeWorkspace(workspaceDirectory);
        return Path.Combine(root, WorkspaceLayout.ForgeDirectory, WorkspaceFileName);
    }

    /// <summary>The global policy; default values for anything absent or invalid.</summary>
    public VerificationPolicy Global
    {
        get
        {
            lock (gate)
            {
                return global.Policy;
            }
        }
    }

    /// <summary>The global section's load problem, or null when it parsed cleanly.</summary>
    public string? GlobalProblem
    {
        get
        {
            lock (gate)
            {
                return global.Problem;
            }
        }
    }

    /// <summary>The policy in force for one workspace: its override fields where present, the global values elsewhere.</summary>
    public VerificationPolicy EffectiveFor(string workspaceDirectory)
    {
        var workspace = NormalizeWorkspace(workspaceDirectory);
        Refresh();
        lock (gate)
        {
            return EntryLocked(workspace).Effective;
        }
    }

    /// <summary>One workspace's effective policy, whether an override file parsed, and its load problem.</summary>
    public VerificationWorkspaceState WorkspaceState(string workspaceDirectory)
    {
        var workspace = NormalizeWorkspace(workspaceDirectory);
        Refresh();
        lock (gate)
        {
            var entry = EntryLocked(workspace);
            return new VerificationWorkspaceState(entry.Effective, entry.Override is not null, entry.Problem);
        }
    }

    /// <summary>
    /// Re-reads every file whose timestamp or length moved since the last read. Changed global values raise one
    /// <see cref="Changed"/> with a null workspace; changed workspace files raise one per affected workspace.
    /// </summary>
    public void Refresh()
    {
        var globalChanged = false;
        var changedWorkspaces = new HashSet<string>(WorkspacePath.Comparer);

        lock (gate)
        {
            var globalStampKnown = TryStamp(settingsPath, out var currentGlobalStamp);
            if (!globalStampKnown || currentGlobalStamp != global.Stamp)
            {
                var nextGlobal = ReadGlobal();
                globalChanged = nextGlobal.Policy != global.Policy
                    || !string.Equals(nextGlobal.Problem, global.Problem, StringComparison.Ordinal);
                global = nextGlobal;

                foreach (var pair in workspaces.ToArray())
                {
                    var old = pair.Value;
                    var effective = Apply(global.Policy, old.Override);
                    if (effective != old.Effective)
                    {
                        workspaces[pair.Key] = old with { Effective = effective };
                        changedWorkspaces.Add(pair.Key);
                    }
                }
            }

            foreach (var pair in workspaces.ToArray())
            {
                var filePath = WorkspaceFilePath(pair.Key);
                if (TryStamp(filePath, out var workspaceStamp) && workspaceStamp == pair.Value.Stamp)
                {
                    continue;
                }

                var next = ReadWorkspace(pair.Key);
                var contentChanged = next.Effective != pair.Value.Effective
                    || !string.Equals(next.Problem, pair.Value.Problem, StringComparison.Ordinal)
                    || (next.Override is null) != (pair.Value.Override is null);
                workspaces[pair.Key] = next;
                if (contentChanged)
                {
                    changedWorkspaces.Add(pair.Key);
                }
            }
        }

        if (globalChanged)
        {
            Changed?.Invoke(this, new VerificationChangedEventArgs(null));
        }

        foreach (var workspace in changedWorkspaces)
        {
            Changed?.Invoke(this, new VerificationChangedEventArgs(workspace));
        }
    }

    /// <summary>
    /// Writes the global policy section, preserving every other section. Throws <see cref="InvalidOperationException"/> when
    /// <c>settings.json</c> is not a valid JSON object, so a damaged file is never overwritten.
    /// </summary>
    public void SaveGlobal(VerificationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        lock (gate)
        {
            using var lease = SettingsFileMutex.Acquire(settingsPath);
            var root = ProviderStore.ReadRootForEdit(settingsPath);
            root[GlobalSectionName] = ToJson(policy);

            var json = root.ToJsonString(SettingsJson.Indented);
            AtomicFile.WriteAllBytes(settingsPath, Encoding.UTF8.GetBytes(json));
            global = new GlobalEntry(policy, Problem: null, StampOf(settingsPath));

            foreach (var pair in workspaces.ToArray())
            {
                workspaces[pair.Key] = pair.Value with { Effective = Apply(policy, pair.Value.Override) };
            }
        }

        Changed?.Invoke(this, new VerificationChangedEventArgs(null));
    }

    /// <summary>
    /// Writes the workspace override file with all five explicit fields. A file that is not valid JSON is refused rather
    /// than overwritten; a valid file with unknown fields or invalid field values is replaced by the explicit policy.
    /// </summary>
    public void SaveWorkspace(string workspaceDirectory, VerificationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var workspace = NormalizeWorkspace(workspaceDirectory);
        if (!Directory.Exists(workspace))
        {
            throw new InvalidOperationException($"Workspace directory '{workspace}' does not exist; no workspace verification policy was saved.");
        }

        var filePath = WorkspaceFilePath(workspace);
        lock (gate)
        {
            using var lease = SettingsFileMutex.Acquire(filePath);
            EnsureWorkspaceFileReplaceable(filePath);

            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var json = ToJson(policy).ToJsonString(SettingsJson.Indented) + "\n";
            AtomicFile.WriteAllBytes(filePath, Encoding.UTF8.GetBytes(json));

            var savedOverride = WorkspaceOverride.From(policy);
            workspaces[workspace] = new WorkspaceEntry(
                savedOverride,
                Problem: null,
                StampOf(filePath),
                Apply(global.Policy, savedOverride));
        }

        Changed?.Invoke(this, new VerificationChangedEventArgs(workspace));
    }

    /// <summary>Deletes the workspace override file, restoring the global policy for that workspace.</summary>
    public void ClearWorkspace(string workspaceDirectory)
    {
        var workspace = NormalizeWorkspace(workspaceDirectory);
        var filePath = WorkspaceFilePath(workspace);
        lock (gate)
        {
            using var lease = SettingsFileMutex.Acquire(filePath);
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }

            workspaces.Remove(workspace);
        }

        Changed?.Invoke(this, new VerificationChangedEventArgs(workspace));
    }

    /// <summary>Raised after a write or refresh changed the global section (<c>null</c>) or one workspace policy.</summary>
    public event EventHandler<VerificationChangedEventArgs>? Changed;

    private WorkspaceEntry EntryLocked(string normalizedWorkspace)
    {
        if (!workspaces.TryGetValue(normalizedWorkspace, out var entry))
        {
            entry = ReadWorkspace(normalizedWorkspace);
            workspaces[normalizedWorkspace] = entry;
        }

        return entry;
    }

    private GlobalEntry ReadGlobal()
    {
        var defaults = VerificationPolicy.Default;
        if (!File.Exists(settingsPath))
        {
            return new GlobalEntry(defaults, Problem: null, new FileStamp(false, default, 0));
        }

        try
        {
            var text = File.ReadAllText(settingsPath);
            var stamp = StampOf(settingsPath);
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                return GlobalFailure(
                    "settings.json is not valid JSON; the verification section uses defaults.",
                    defaults,
                    stamp);
            }

            if (parsed is not JsonObject root)
            {
                return GlobalFailure(
                    "settings.json must be a JSON object; the verification section uses defaults.",
                    defaults,
                    stamp);
            }

            if (!root.TryGetPropertyValue(GlobalSectionName, out var node) || node is null)
            {
                return new GlobalEntry(defaults, Problem: null, stamp);
            }

            if (node is not JsonObject section)
            {
                return GlobalFailure(
                    "settings.json verification must be a JSON object; defaults apply.",
                    defaults,
                    stamp);
            }

            var parsedPolicy = ParseGlobalPolicy(section);
            return new GlobalEntry(parsedPolicy.Policy, parsedPolicy.Problem, stamp);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            var problem = $"settings.json could not be read: {exception.Message}; the verification section uses defaults.";
            return GlobalFailure(problem, defaults, TryStamp(settingsPath, out var stamp) ? stamp : new FileStamp(true, default, -1));
        }
    }

    private static GlobalEntry GlobalFailure(string problem, VerificationPolicy policy, FileStamp stamp)
    {
        AppLogs.Settings.ZLogWarning($"{problem}");
        return new GlobalEntry(policy, problem, stamp);
    }

    private static (VerificationPolicy Policy, string? Problem) ParseGlobalPolicy(JsonObject section)
    {
        var problems = new List<string>();
        var defaults = VerificationPolicy.Default;
        var mode = defaults.Mode;
        if (section.TryGetPropertyValue("mode", out var modeNode) && modeNode is not null)
        {
            if (TryReadMode(modeNode, out var parsedMode))
            {
                mode = parsedMode;
            }
            else
            {
                problems.Add("verification.mode must be 'hybrid' or 'formal-e2e'; the default 'hybrid' applies.");
            }
        }

        var freeze = ReadGlobalBool(section, "freezeSpecsAndInvariants", defaults.FreezeSpecsAndInvariants, problems);
        var traceability = ReadGlobalBool(section, "requireFullTraceability", defaults.RequireFullTraceability, problems);
        var vacuous = ReadGlobalBool(section, "rejectVacuousProofs", defaults.RejectVacuousProofs, problems);
        var legacy = ReadGlobalBool(section, "exemptLegacyUnitTests", defaults.ExemptLegacyUnitTests, problems);
        var problem = JoinProblems(problems);
        if (problem is not null)
        {
            AppLogs.Settings.ZLogWarning($"{problem}");
        }

        return (new VerificationPolicy(mode, freeze, traceability, vacuous, legacy), problem);
    }

    private static bool ReadGlobalBool(JsonObject section, string name, bool fallback, List<string> problems)
    {
        if (!section.TryGetPropertyValue(name, out var node) || node is null)
        {
            return fallback;
        }

        if (node is JsonValue value && value.TryGetValue<bool>(out var result))
        {
            return result;
        }

        problems.Add($"verification.{name} must be true or false; its default applies.");
        return fallback;
    }

    private WorkspaceEntry ReadWorkspace(string normalizedWorkspace)
    {
        var filePath = WorkspaceFilePath(normalizedWorkspace);
        if (!File.Exists(filePath))
        {
            return new WorkspaceEntry(
                Override: null,
                Problem: null,
                new FileStamp(false, default, 0),
                global.Policy);
        }

        try
        {
            var text = File.ReadAllText(filePath);
            var stamp = StampOf(filePath);
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                return WorkspaceFailure(
                    ".forge/verification.json is not valid JSON; the global verification policy applies.",
                    stamp);
            }

            if (parsed is not JsonObject root)
            {
                return WorkspaceFailure(
                    ".forge/verification.json must be a JSON object; the global verification policy applies.",
                    stamp);
            }

            var overrideValue = ParseWorkspaceOverride(root);
            return new WorkspaceEntry(
                overrideValue.Override,
                overrideValue.Problem,
                stamp,
                Apply(global.Policy, overrideValue.Override));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            var problem = $".forge/verification.json could not be read: {exception.Message}; the global verification policy applies.";
            return WorkspaceFailure(problem, TryStamp(filePath, out var stamp) ? stamp : new FileStamp(true, default, -1));
        }
    }

    private WorkspaceEntry WorkspaceFailure(string problem, FileStamp stamp)
    {
        AppLogs.Settings.ZLogWarning($"{problem}");
        return new WorkspaceEntry(Override: null, problem, stamp, global.Policy);
    }

    private static (WorkspaceOverride? Override, string? Problem) ParseWorkspaceOverride(JsonObject root)
    {
        var problems = new List<string>();
        VerificationMode? mode = null;
        if (root.TryGetPropertyValue("mode", out var modeNode) && modeNode is not null)
        {
            if (TryReadMode(modeNode, out var parsedMode))
            {
                mode = parsedMode;
            }
            else
            {
                problems.Add(".forge/verification.json mode must be 'hybrid' or 'formal-e2e'; this field inherits the global policy.");
            }
        }

        var freeze = ReadWorkspaceBool(root, "freezeSpecsAndInvariants", problems);
        var traceability = ReadWorkspaceBool(root, "requireFullTraceability", problems);
        var vacuous = ReadWorkspaceBool(root, "rejectVacuousProofs", problems);
        var legacy = ReadWorkspaceBool(root, "exemptLegacyUnitTests", problems);
        var problem = JoinProblems(problems);
        if (problem is not null)
        {
            AppLogs.Settings.ZLogWarning($"{problem}");
        }

        return (new WorkspaceOverride(mode, freeze, traceability, vacuous, legacy), problem);
    }

    private static bool? ReadWorkspaceBool(JsonObject section, string name, List<string> problems)
    {
        if (!section.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<bool>(out var result))
        {
            return result;
        }

        problems.Add($".forge/verification.json {name} must be true or false; this field inherits the global policy.");
        return null;
    }

    private static bool TryReadMode(JsonNode node, out VerificationMode mode)
    {
        mode = VerificationMode.Hybrid;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
        {
            return false;
        }

        switch (text.Trim().ToLowerInvariant())
        {
            case HybridToken:
                mode = VerificationMode.Hybrid;
                return true;
            case FormalE2EToken:
                mode = VerificationMode.FormalE2E;
                return true;
            default:
                return false;
        }
    }

    private static string? JoinProblems(List<string> problems) =>
        problems.Count == 0 ? null : string.Join(" ", problems);

    private static VerificationPolicy Apply(VerificationPolicy global, WorkspaceOverride? overrides)
    {
        if (overrides is null)
        {
            return global;
        }

        return new VerificationPolicy(
            overrides.Mode ?? global.Mode,
            overrides.FreezeSpecsAndInvariants ?? global.FreezeSpecsAndInvariants,
            overrides.RequireFullTraceability ?? global.RequireFullTraceability,
            overrides.RejectVacuousProofs ?? global.RejectVacuousProofs,
            overrides.ExemptLegacyUnitTests ?? global.ExemptLegacyUnitTests);
    }

    private static JsonObject ToJson(VerificationPolicy policy) =>
        new()
        {
            ["mode"] = policy.Mode == VerificationMode.FormalE2E ? FormalE2EToken : HybridToken,
            ["freezeSpecsAndInvariants"] = policy.FreezeSpecsAndInvariants,
            ["requireFullTraceability"] = policy.RequireFullTraceability,
            ["rejectVacuousProofs"] = policy.RejectVacuousProofs,
            ["exemptLegacyUnitTests"] = policy.ExemptLegacyUnitTests,
        };

    private static void EnsureWorkspaceFileReplaceable(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(File.ReadAllText(filePath));
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                ".forge/verification.json is not valid JSON; fix or remove it before saving verification settings.");
        }

        if (parsed is not JsonObject)
        {
            throw new InvalidOperationException(
                ".forge/verification.json must be a JSON object; refusing to replace it.");
        }
    }

    private static string NormalizeWorkspace(string workspaceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceDirectory);
        return WorkspacePath.Normalize(workspaceDirectory);
    }

    private static FileStamp StampOf(string path)
    {
        var info = new FileInfo(path);
        return info.Exists
            ? new FileStamp(true, info.LastWriteTimeUtc, info.Length)
            : new FileStamp(false, default, 0);
    }

    private static bool TryStamp(string path, out FileStamp stamp)
    {
        try
        {
            stamp = StampOf(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            stamp = default;
            return false;
        }
    }

    private readonly record struct FileStamp(bool Exists, DateTime LastWriteUtc, long Length);

    private sealed record GlobalEntry(VerificationPolicy Policy, string? Problem, FileStamp Stamp);

    private sealed record WorkspaceOverride(
        VerificationMode? Mode,
        bool? FreezeSpecsAndInvariants,
        bool? RequireFullTraceability,
        bool? RejectVacuousProofs,
        bool? ExemptLegacyUnitTests)
    {
        public static WorkspaceOverride From(VerificationPolicy policy) => new(
            policy.Mode,
            policy.FreezeSpecsAndInvariants,
            policy.RequireFullTraceability,
            policy.RejectVacuousProofs,
            policy.ExemptLegacyUnitTests);
    }

    private sealed record WorkspaceEntry(
        WorkspaceOverride? Override,
        string? Problem,
        FileStamp Stamp,
        VerificationPolicy Effective);
}
