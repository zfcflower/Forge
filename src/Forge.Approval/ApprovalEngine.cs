namespace Forge.Approval;

/// <summary>
/// The approval rules. Evaluation is pure and deterministic: it reads the store's in-memory records (no file
/// access) and compares them with the content hashes of the candidate version, so the same inputs always yield the
/// same decision.
/// </summary>
/// <remarks>
/// Status is owned by the persisted record: a version with no record, or one still in
/// <see cref="PluginStatus.Draft"/>, needs approval; <see cref="PluginStatus.Disabled"/> and
/// <see cref="PluginStatus.Uninstalled"/> can never run. A candidate flagged disabled or uninstalled blocks as well,
/// because a live copy in that state must not run even if the record is stale. Content always comes from the
/// candidate: an approval only holds while source hash, dependency hash and SDK version all match what was approved.
/// </remarks>
public static class ApprovalEngine
{
    /// <summary>Evaluates the candidate against the record the store holds for the same plugin id and version.</summary>
    public static ApprovalDecision Evaluate(PluginRecord candidate, ApprovalStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(candidate);
        if (string.IsNullOrWhiteSpace(candidate.PluginId) || string.IsNullOrWhiteSpace(candidate.Version))
        {
            return ApprovalDecision.Block("plugin id and version are required");
        }

        return Evaluate(candidate, store.Get(candidate.PluginId, candidate.Version));
    }

    /// <summary>Evaluates the candidate against a record already read from a store (or <c>null</c> when none exists).</summary>
    public static ApprovalDecision Evaluate(PluginRecord candidate, PluginRecord? record)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (string.IsNullOrWhiteSpace(candidate.PluginId) || string.IsNullOrWhiteSpace(candidate.Version))
        {
            return ApprovalDecision.Block("plugin id and version are required");
        }

        var pluginId = candidate.PluginId;
        var version = candidate.Version;
        if (candidate.Status == PluginStatus.Disabled)
        {
            return ApprovalDecision.Block($"plugin {pluginId} {version} is disabled");
        }

        if (candidate.Status == PluginStatus.Uninstalled)
        {
            return ApprovalDecision.Block($"plugin {pluginId} {version} is uninstalled");
        }

        if (record is null)
        {
            return ApprovalDecision.Require($"no approval record for {pluginId} {version}");
        }

        if (!string.Equals(record.PluginId, pluginId, StringComparison.Ordinal) ||
            !string.Equals(record.Version, version, StringComparison.Ordinal))
        {
            return ApprovalDecision.Block($"approval record does not belong to {pluginId} {version}");
        }

        switch (record.Status)
        {
            case PluginStatus.Approved:
                break;
            case PluginStatus.Draft:
                return ApprovalDecision.Require($"plugin {pluginId} {version} is not approved");
            case PluginStatus.Disabled:
                return ApprovalDecision.Block($"plugin {pluginId} {version} is disabled");
            case PluginStatus.Uninstalled:
                return ApprovalDecision.Block($"plugin {pluginId} {version} is uninstalled");
            default:
                return ApprovalDecision.Block($"plugin {pluginId} {version} is in an unknown state");
        }

        if (string.IsNullOrEmpty(record.ApprovedHash))
        {
            return ApprovalDecision.Require($"plugin {pluginId} {version} has no approved hash");
        }

        if (!Hashing.ApprovalFingerprintEquals(record.ApprovedHash, record.SourceHash, record.DependencyHash, record.SdkVersion))
        {
            return ApprovalDecision.Require($"approval for {pluginId} {version} was invalidated by a change to the recorded plugin");
        }

        if (string.IsNullOrEmpty(candidate.SourceHash))
        {
            return ApprovalDecision.Require($"source hash for {pluginId} {version} is missing");
        }

        if (!string.Equals(candidate.SourceHash, record.SourceHash, StringComparison.Ordinal))
        {
            return ApprovalDecision.Require($"source changed since approval of {pluginId} {version}");
        }

        if (!string.Equals(candidate.DependencyHash, record.DependencyHash, StringComparison.Ordinal))
        {
            return ApprovalDecision.Require($"dependencies changed since approval of {pluginId} {version}");
        }

        if (!string.Equals(candidate.SdkVersion, record.SdkVersion, StringComparison.Ordinal))
        {
            return ApprovalDecision.Require($"plugin SDK version changed since approval of {pluginId} {version}");
        }

        // All three inputs match the recorded plugin verbatim and record.ApprovedHash was already verified against
        // their fingerprint above, so recomputing ApprovalFingerprint(candidate.*) is redundant.
        return ApprovalDecision.Allow($"approved hashes match for {pluginId} {version}");
    }
}
