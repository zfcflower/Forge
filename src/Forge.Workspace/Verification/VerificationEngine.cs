using Forge.Abstractions;
using Forge.IO;
using Forge.Logging;

namespace Forge.Workspace;

/// <summary>
/// The verification engine: Spec audit, static anti-cheat/traceability audit and layer test execution, run on demand.
/// It holds no model-facing state and reads policy from its caller so both modes use the exact same pipeline.
/// </summary>
public sealed class VerificationEngine
{
    private readonly IVerificationProcessRunner runner;

    public VerificationEngine(IVerificationProcessRunner? processRunner = null)
    {
        runner = processRunner ?? new DotNetTestRunner();
    }

    /// <summary>The Spec/static/traceability audit only, without executing any test layer.</summary>
    public static async Task<VerificationReport> AuditAsync(
        string workspaceRoot,
        VerificationPolicy policy,
        CancellationToken ct = default)
    {
        var outcome = await AuditCoreAsync(workspaceRoot, policy, ct).ConfigureAwait(false);
        return outcome.Report;
    }

    public async Task<VerificationReport> VerifyAsync(
        string workspaceRoot,
        VerificationPolicy policy,
        VerificationRequest? request = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        request ??= new VerificationRequest();
        var root = WorkspacePath.Normalize(workspaceRoot);
        var audit = await AuditCoreAsync(root, policy, ct).ConfigureAwait(false);
        if (!audit.Passed)
        {
            return audit.Report;
        }

        if (request.Rules is { Count: > 0 } requested)
        {
            var catalog = audit.Spec.Rules.Select(static rule => rule.RuleId).ToHashSet(StringComparer.Ordinal);
            var unknown = requested.Where(rule => !catalog.Contains(rule)).ToArray();
            if (unknown.Length > 0)
            {
                var unknownDiagnostics = new List<VerificationDiagnostic>
                {
                    new("unknown-rule-target", $"Requested rule(s) do not exist in the active Spec catalog: {string.Join(", ", unknown)}."),
                };
                return audit.Report with
                {
                    Passed = false,
                    Stage = VerificationStage.SpecAudit,
                    Diagnostics = unknownDiagnostics,
                    NextStep = "Use rule ids from verify_specs output or the active Specs.",
                };
            }
        }

        var neededLayers = NeededLayers(audit.Spec.Rules, policy, request.Rules);
        var scheduled = new List<(VerificationTestLayer Layer, VerificationProjectInfo Project)>();
        foreach (var layer in new[] { VerificationTestLayer.Formal, VerificationTestLayer.E2E, VerificationTestLayer.Unit })
        {
            if (policy.Mode == VerificationMode.FormalE2E && layer == VerificationTestLayer.Unit)
            {
                continue;
            }

            if (!neededLayers.Contains(layer))
            {
                continue;
            }

            IEnumerable<VerificationProjectInfo> projects = layer switch
            {
                VerificationTestLayer.Formal => audit.Scan.FormalProjects,
                VerificationTestLayer.E2E => audit.Scan.E2EProjects,
                _ => audit.Scan.UnitProjects,
            };
            foreach (var project in projects)
            {
                scheduled.Add((layer, project));
            }
        }

        var runs = new List<LayerRunResult>();
        var diagnostics = new List<VerificationDiagnostic>(audit.Report.Diagnostics);
        var failedStage = VerificationStage.Complete;
        foreach (var (layer, project) in scheduled)
        {
            ct.ThrowIfCancellationRequested();
            var result = await RunLayerAsync(root, layer, project, policy, request, ct).ConfigureAwait(false);
            if (policy.RejectVacuousProofs && result.Passed)
            {
                if (layer == VerificationTestLayer.Formal && (result.Engines.Count == 0 || result.Categories.Count == 0))
                {
                    result = result with { Passed = false };
                    diagnostics.Add(new VerificationDiagnostic(
                        "vacuous-formal-run",
                        $"Formal project '{project.RelativePath}' passed without recorded engine/category hits; vacuous proofs are rejected.",
                        Path: project.RelativePath));
                }
                else if (layer != VerificationTestLayer.Formal && result.TestsPassed <= 0)
                {
                    result = result with { Passed = false };
                    diagnostics.Add(new VerificationDiagnostic(
                        "vacuous-layer-run",
                        $"{LayerTitle(layer)} project '{project.RelativePath}' passed without executing any tests; vacuous layer runs are rejected.",
                        Path: project.RelativePath));
                }
            }

            if (!result.Passed)
            {
                if (failedStage == VerificationStage.Complete)
                {
                    failedStage = StageOf(layer);
                }

                if (!diagnostics.Exists(diagnostic =>
                        (string.Equals(diagnostic.Code, "vacuous-formal-run", StringComparison.Ordinal)
                         || string.Equals(diagnostic.Code, "vacuous-layer-run", StringComparison.Ordinal))
                        && string.Equals(diagnostic.Path, project.RelativePath, StringComparison.Ordinal)))
                {
                    diagnostics.Add(new VerificationDiagnostic(
                        "tests-failed",
                        $"{LayerTitle(layer)} project '{project.RelativePath}' failed.",
                        Path: project.RelativePath));
                }
            }

            runs.Add(result);
        }

        var passed = failedStage == VerificationStage.Complete;
        var nextStep = passed
            ? "Verification passed."
            : "Fix the product implementation or the bound test layer, then rerun verify_specs.";
        return audit.Report with
        {
            Passed = passed,
            Stage = failedStage,
            Diagnostics = diagnostics,
            Runs = runs,
            NextStep = nextStep,
        };
    }

    private static async Task<AuditOutcome> AuditCoreAsync(string workspaceRoot, VerificationPolicy policy, CancellationToken ct)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        var spec = await SpecAuditor.AuditAsync(root, ct).ConfigureAwait(false);
        var scan = WorkspaceFiles.Discover(root);
        var specDiagnostics = new List<VerificationDiagnostic>(spec.Diagnostics);
        var hasSurface = spec.AllSpecPaths.Count > 0
            || scan.Projects.Any(static project => project.IsLayerProject)
            || File.Exists(Path.Combine(root, VerificationPaths.PolicyRelativePath));
        if (hasSurface && spec.ActiveSpecs == 0)
        {
            specDiagnostics.Add(new VerificationDiagnostic(
                "no-active-specs",
                "Verification layer projects or policy configuration exist, but no Spec is active. Mark a Spec status: active."));
        }

        var nonManual = spec.Rules.Where(static rule => rule.Tag != SpecRuleTag.Manual).ToArray();
        if (specDiagnostics.Count > 0)
        {
            var report = new VerificationReport(
                policy.Mode,
                Passed: false,
                VerificationStage.SpecAudit,
                nonManual.Length,
                0,
                [.. nonManual.Select(static rule => rule.RuleId)],
                specDiagnostics,
                spec.ManualChecks,
                [],
                "Fix the Spec diagnostics, then rerun verify_specs.");
            return new AuditOutcome(spec, new StaticAuditResult([], [], 0, 0, []), scan, report);
        }

        var staticAudit = StaticAudit.Audit(root, policy, spec, scan);
        var staticDiagnostics = new List<VerificationDiagnostic>(staticAudit.Diagnostics);
        var passed = staticDiagnostics.Count == 0;
        var stage = passed ? VerificationStage.Complete : VerificationStage.StaticAudit;
        var next = passed
            ? "Spec and static audits passed. Run verify_specs to execute the required test layers."
            : "Fix the static audit or traceability diagnostics, then rerun verify_specs.";
        return new AuditOutcome(
            spec,
            staticAudit with { Diagnostics = staticDiagnostics },
            scan,
            new VerificationReport(
                policy.Mode,
                passed,
                stage,
                staticAudit.RulesTotal,
                staticAudit.RulesCovered,
                staticAudit.Gaps,
                staticDiagnostics,
                spec.ManualChecks,
                [],
                next));
    }

    private async Task<LayerRunResult> RunLayerAsync(
        string root,
        VerificationTestLayer layer,
        VerificationProjectInfo project,
        VerificationPolicy policy,
        VerificationRequest request,
        CancellationToken ct)
    {
        var receiptPath = Path.Combine(Path.GetTempPath(), "forge-verify-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [VerificationTestProbe.ReceiptVariable] = receiptPath,
            ["DOTNET_CLI_UI_LANGUAGE"] = "en",
        };
        if (request.Seed is { Length: > 0 } seed)
        {
            environment[VerificationTestProbe.SeedVariable] = seed;
        }

        if (request.Rules is { Count: > 0 } rules)
        {
            environment[VerificationTestProbe.RulesVariable] = string.Join(",", rules);
        }

        if (policy.RejectVacuousProofs)
        {
            environment[VerificationTestProbe.StrictVariable] = "1";
        }

        VerificationProcessResult process;
        try
        {
            process = await runner.RunAsync(
                new VerificationProcessRequest(
                    "dotnet",
                    ["test", "--project", project.FullPath, "-v", "q"],
                    root,
                    environment),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            process = new VerificationProcessResult(-1, string.Empty, string.Empty, exception.Message);
        }

        var entries = ProbeReceiptReader.Read(receiptPath);
        try
        {
            if (File.Exists(receiptPath))
            {
                File.Delete(receiptPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("verification", $"temporary receipt '{receiptPath}' could not be removed: {exception.Message}");
        }

        var passed = process.ExitCode == 0 && process.StartError is null;
        return new LayerRunResult(
            layer,
            project.RelativePath,
            passed,
            entries.Engines,
            entries.Categories,
            entries.Counterexamples,
            OutputTail.Extract(process, passed),
            TestRunSummary.PassedCount(process));
    }

    private static HashSet<VerificationTestLayer> NeededLayers(
        IReadOnlyList<SpecRuleInfo> rules,
        VerificationPolicy policy,
        IReadOnlyList<string>? requested)
    {
        var layers = new HashSet<VerificationTestLayer>();
        if (requested is { Count: > 0 })
        {
            var byId = rules.ToDictionary(static rule => rule.RuleId, StringComparer.Ordinal);
            foreach (var ruleId in requested)
            {
                if (byId.TryGetValue(ruleId, out var rule))
                {
                    AddLayers(layers, rule.Tag, policy.Mode);
                }
            }
        }
        else
        {
            foreach (var rule in rules)
            {
                AddLayers(layers, rule.Tag, policy.Mode);
            }
        }

        return layers;
    }

    private static void AddLayers(HashSet<VerificationTestLayer> layers, SpecRuleTag tag, VerificationMode mode)
    {
        switch (tag)
        {
            case SpecRuleTag.Invariant:
                layers.Add(VerificationTestLayer.Formal);
                layers.Add(VerificationTestLayer.E2E);
                break;
            case SpecRuleTag.FormalCsCheck or SpecRuleTag.FormalCoyote or SpecRuleTag.FormalZ3 or SpecRuleTag.FormalDafny:
                layers.Add(VerificationTestLayer.Formal);
                break;
            case SpecRuleTag.E2E:
                layers.Add(VerificationTestLayer.E2E);
                break;
            case SpecRuleTag.Unit when mode == VerificationMode.Hybrid:
                layers.Add(VerificationTestLayer.Unit);
                break;
            case SpecRuleTag.Unit:
                layers.Add(VerificationTestLayer.Formal);
                layers.Add(VerificationTestLayer.E2E);
                break;
        }
    }

    private static VerificationStage StageOf(VerificationTestLayer layer) => layer switch
    {
        VerificationTestLayer.Formal => VerificationStage.Formal,
        VerificationTestLayer.E2E => VerificationStage.E2E,
        _ => VerificationStage.Unit,
    };

    private static string LayerTitle(VerificationTestLayer layer) => layer switch
    {
        VerificationTestLayer.Formal => "Formal",
        VerificationTestLayer.E2E => "E2E",
        _ => "Unit",
    };

    private sealed record AuditOutcome(
        SpecAuditResult Spec,
        StaticAuditResult Static,
        WorkspaceScan Scan,
        VerificationReport Report)
    {
        public bool Passed => Report.Passed;
    }
}
