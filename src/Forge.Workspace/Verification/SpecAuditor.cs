using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>The parsed active rule catalog and the structural Spec diagnostics.</summary>
public sealed record SpecAuditResult(
    IReadOnlyList<SpecRuleInfo> Rules,
    IReadOnlyList<VerificationDiagnostic> Diagnostics,
    IReadOnlyList<ManualCheckItem> ManualChecks,
    IReadOnlyList<string> AllSpecPaths,
    int SpecsScanned,
    int ActiveSpecs);

/// <summary>
/// Runs the Spec parser and linter over a workspace's Specs: rule, parent and link checks over the active specs, plus
/// every indexed Spec's status line.
/// </summary>
public static class SpecAuditor
{
    public static async Task<SpecAuditResult> AuditAsync(string workspaceRoot, CancellationToken ct = default)
    {
        var graph = new SpecGraph(workspaceRoot);
        var active = (await graph.ListAsync(ct).ConfigureAwait(false))
            .Where(static summary => SpecTypes.IsKnown(summary.Type))
            .ToArray();
        var all = (await graph.ListAllAsync(ct).ConfigureAwait(false))
            .Where(static summary => SpecTypes.IsKnown(summary.Type))
            .ToArray();
        var knownActive = active.Select(static summary => summary.Id).ToHashSet(StringComparer.Ordinal);
        var allPaths = all.Select(static summary => summary.Path).ToHashSet(StringComparer.Ordinal);
        var validation = await graph.ValidateAsync(ct).ConfigureAwait(false);
        var rules = new List<SpecRuleInfo>();
        var manuals = new List<ManualCheckItem>();
        var diagnostics = new List<VerificationDiagnostic>();

        foreach (var issue in validation.Issues)
        {
            if (issue.Code is SpecIssueCode.MissingStatus or SpecIssueCode.InvalidStatus)
            {
                if (issue.Path is null || !allPaths.Contains(issue.Path))
                {
                    continue;
                }
            }
            else if (issue.SpecId is { Length: > 0 } specId && !knownActive.Contains(specId))
            {
                continue;
            }

            diagnostics.Add(new VerificationDiagnostic(IssueCode(issue.Code), issue.Message, issue.SpecId, issue.Path));
        }

        foreach (var summary in active)
        {
            var view = await graph.GetAsync(summary.Id, ct).ConfigureAwait(false);
            if (view is null)
            {
                continue;
            }

            var scanned = SpecRules.Scan(view.Body);
            foreach (var rule in scanned)
            {
                if (rule.Tag is { } tag)
                {
                    rules.Add(new SpecRuleInfo(
                        summary.Id,
                        summary.Path,
                        rule.Line,
                        rule.Id,
                        tag,
                        rule.Text));
                    if (tag == SpecRuleTag.Manual)
                    {
                        manuals.Add(new ManualCheckItem(rule.Id, summary.Path, rule.Text));
                    }
                }
            }

            if (scanned.Count == 0)
            {
                diagnostics.Add(new VerificationDiagnostic(
                    "no-rules",
                    $"Spec '{summary.Id}' has no numbered rule lines.",
                    summary.Id,
                    summary.Path));
            }
        }

        rules.Sort(static (left, right) => string.CompareOrdinal(left.RuleId, right.RuleId));
        manuals.Sort(static (left, right) => string.CompareOrdinal(left.RuleId, right.RuleId));
        return new SpecAuditResult(
            rules,
            diagnostics,
            manuals,
            [.. all.Select(static summary => summary.Path).Distinct(StringComparer.Ordinal).OrderBy(static path => path, StringComparer.Ordinal)],
            all.Length,
            active.Length);
    }

    public static string IssueCode(SpecIssueCode code) => code switch
    {
        SpecIssueCode.DuplicateId => "duplicate-id",
        SpecIssueCode.DanglingParent => "dangling-parent",
        SpecIssueCode.DanglingLink => "dangling-link",
        SpecIssueCode.ParentCycle => "parent-cycle",
        SpecIssueCode.MalformedRuleId => "malformed-rule-id",
        SpecIssueCode.DuplicateRuleId => "duplicate-rule-id",
        SpecIssueCode.MissingRuleTag => "missing-rule-tag",
        SpecIssueCode.InvalidRuleTag => "invalid-rule-tag",
        SpecIssueCode.MissingStatus => "missing-status",
        SpecIssueCode.InvalidStatus => "invalid-status",
        _ => code.ToString().ToLowerInvariant(),
    };
}
