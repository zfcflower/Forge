using System.Collections.Concurrent;
using Forge.Abstractions;
using Forge.Logging;
using Forge.IO;
using Forge.Workspace;

namespace Forge.Verification;

/// <summary>A cached, read-only view of whether a workspace has an active verification surface.</summary>
public sealed record WorkspaceActivityInfo(bool Active, IReadOnlySet<string> SpecPaths, WorkspaceScan Scan);

/// <summary>
/// The verification engine: Spec audit, static anti-cheat/traceability audit, layer test execution, harness-owned
/// contract locking and receipt validation. It holds no model-facing state and reads policy from its caller so both
/// modes use the exact same pipeline.
/// </summary>
public sealed class VerificationEngine
{
    private const string BuildSemanticPrefix = "build-semantic:";
    private static readonly string[] DangerousBuildTokens =
    [
        "<Target",
        "<Exec",
        "<Compile",
        "<DefaultItemExcludes",
        "<EnableDefaultCompileItems",
        "<IsTestProject",
        "<DefineConstants",
        "<InternalsVisibleTo",
        "<Import",
        "Moq",
        "NSubstitute",
        "FakeItEasy",
        "JustMock",
        "RhinoMocks",
        "TypeMock",
    ];

    private readonly VerificationStateStore states;
    private readonly IVerificationProcessRunner runner;
    private readonly TimeProvider timeProvider;
    private readonly ConcurrentDictionary<string, WorkspaceActivityInfo> activity = new(WorkspacePath.Comparer);

    public VerificationEngine(string dataDirectory, IVerificationProcessRunner? processRunner = null, TimeProvider? timeProvider = null)
    {
        states = new VerificationStateStore(dataDirectory);
        runner = processRunner ?? new DotNetTestRunner();
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public VerificationStateStore StateStore => states;

    /// <summary>Drops the cached workspace activity view after a write, contract transition or hand edit.</summary>
    public void Invalidate(string workspaceRoot)
    {
        activity.TryRemove(WorkspacePath.Normalize(workspaceRoot), out _);
    }

    /// <summary>Whether the workspace has an active Spec, verification layer project, policy file or contract state.</summary>
    public bool IsActive(string workspaceRoot) => Inspect(workspaceRoot).Active;

    public WorkspaceActivityInfo Inspect(string workspaceRoot)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        return activity.GetOrAdd(root, ComputeActivity);
    }

    public bool IsExistingSpecPath(string workspaceRoot, string relativePath)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        var normalized = WorkspacePath.NormalizeRelative(relativePath).TrimStart('/');
        return Inspect(root).SpecPaths.Contains(normalized);
    }

    /// <summary>Whether real verification artifacts remain, ignoring a persisted marker alone.</summary>
    public bool HasVerificationSurfaceFiles(string workspaceRoot)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        Invalidate(root);
        var info = Inspect(root);
        return info.SpecPaths.Count > 0
            || info.Scan.Projects.Any(static project => project.IsLayerProject)
            || File.Exists(Path.Combine(root, ".forge", "verification.json"));
    }

    /// <summary>Removes the persisted contract state and marker after user-approved cleanup of a marker-only workspace.</summary>
    public void ClearContractState(string workspaceRoot)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        states.Clear(root);
        Invalidate(root);
    }

    public ContractState StateFor(string workspaceRoot) => states.Load(workspaceRoot);

    public bool HasValidReceipt(string workspaceRoot, VerificationPolicy policy)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        var state = states.Load(root);
        if (state.Phase == ContractPhase.Locked && !VerifyIntegrity(root, policy).Intact)
        {
            return false;
        }

        return state.Phase != ContractPhase.Tampered
            && state.Receipt is { } receipt
            && receipt.Policy == policy
            && string.Equals(receipt.Fingerprint, WorkspaceFiles.Fingerprint(root), StringComparison.Ordinal);
    }

    public async Task<VerificationReport> AuditContractAsync(
        string workspaceRoot,
        VerificationPolicy policy,
        CancellationToken ct = default)
    {
        var outcome = await AuditAsync(workspaceRoot, policy, ct).ConfigureAwait(false);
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
        var audit = await AuditAsync(root, policy, ct).ConfigureAwait(false);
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
        var scheduled = new List<(VerificationTestLayer Layer, ProjectInfo Project)>();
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

            IEnumerable<ProjectInfo> projects = layer switch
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
        if (passed && states.Load(root).Phase == ContractPhase.Locked)
        {
            var integrity = VerifyIntegrity(root, policy);
            if (!integrity.Intact)
            {
                passed = false;
                failedStage = VerificationStage.StaticAudit;
                diagnostics.Add(new VerificationDiagnostic(
                    "contract-tampered",
                    "The locked contract baseline drifted while verification ran. Request a contract change and wait for user approval before continuing.",
                    Path: string.Join(", ", integrity.DriftedPaths.Take(8))));
            }
        }

        var nextStep = passed
            ? "Verification passed; the receipt is valid for the current workspace fingerprint."
            : "Fix the product implementation or allowed test layer, then rerun verify_specs; contract files stay frozen while locked.";
        var report = audit.Report with
        {
            Passed = passed,
            Stage = failedStage,
            Diagnostics = diagnostics,
            Runs = runs,
            NextStep = nextStep,
        };

        if (passed && (request.Rules is null || request.Rules.Count == 0))
        {
            var receipt = new VerificationReceipt(
                WorkspaceFiles.Fingerprint(root),
                policy,
                [.. audit.Spec.Rules.Where(static rule => rule.Tag != SpecRuleTag.Manual).Select(static rule => rule.RuleId)],
                timeProvider.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            states.SaveReceipt(root, receipt);
        }

        return report;
    }

    public async Task<ContractOperationResult> LockContractAsync(
        string workspaceRoot,
        VerificationPolicy policy,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var root = WorkspacePath.Normalize(workspaceRoot);
        var state = states.Load(root);
        if (state.Phase == ContractPhase.Locked)
        {
            var diagnostic = new VerificationDiagnostic(
                "already-locked",
                "The workspace contract is already locked. Use contract_change and obtain user approval before editing contract files.");
            var current = await AuditAsync(root, policy, ct).ConfigureAwait(false);
            return new ContractOperationResult(
                false,
                current.Report with
                {
                    Passed = false,
                    Stage = VerificationStage.StaticAudit,
                    Diagnostics = [diagnostic],
                    NextStep = "Call contract_change with a reason, then re-lock after editing the contract.",
                });
        }

        var audit = await AuditAsync(root, policy, ct).ConfigureAwait(false);
        if (!audit.Passed)
        {
            return new ContractOperationResult(false, audit.Report);
        }

        if (audit.Spec.ActiveSpecs == 0 && !audit.Scan.Projects.Any(static project => project.IsLayerProject))
        {
            var diagnostic = new VerificationDiagnostic(
                "no-verification-contract",
                "There is no active Spec rule or verification layer project to lock.");
            return new ContractOperationResult(
                false,
                audit.Report with
                {
                    Passed = false,
                    Stage = VerificationStage.SpecAudit,
                    Diagnostics = [diagnostic],
                    NextStep = "Write active Spec rules and layer tests before locking the contract.",
                });
        }

        var files = WorkspaceFiles.Enumerate(root).ToDictionary(static file => file.Relative, static file => file.FullPath, StringComparer.Ordinal);
        var contractFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var contractDirectories = new HashSet<string>(StringComparer.Ordinal);
        var legacyFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var legacyDirectories = new HashSet<string>(StringComparer.Ordinal);

        foreach (var specPath in audit.Spec.AllSpecPaths)
        {
            if (policy.FreezeSpecsAndInvariants)
            {
                AddHash(contractFiles, files, specPath);
            }
        }

        foreach (var (relative, fullPath) in files)
        {
            if (string.Equals(relative, VerificationPaths.PolicyRelativePath, StringComparison.OrdinalIgnoreCase))
            {
                contractFiles[relative] = WorkspaceFiles.Sha256Hex(File.ReadAllBytes(fullPath));
            }
            else if (VerificationPaths.Classify(relative) == VerificationPathKind.BuildConfig)
            {
                contractFiles[BuildSemanticPrefix + relative] = BuildConfigAntiCheatFingerprint(fullPath);
            }
        }

        foreach (var project in audit.Scan.Projects.Where(static project => project.IsLayerProject))
        {
            if (project.Kind == VerificationProjectKind.Specs && !policy.FreezeSpecsAndInvariants)
            {
                continue;
            }

            if (project.Directory.Length > 0)
            {
                contractDirectories.Add(project.Directory);
            }

            foreach (var (relative, fullPath) in WorkspaceFiles.ProjectFiles(audit.Scan, project))
            {
                contractFiles[relative] = WorkspaceFiles.Sha256Hex(File.ReadAllBytes(fullPath));
            }
        }

        foreach (var project in audit.Scan.Projects.Where(static project => project.Kind == VerificationProjectKind.LegacyTest))
        {
            if (project.Directory.Length > 0)
            {
                legacyDirectories.Add(project.Directory);
            }

            foreach (var (relative, fullPath) in WorkspaceFiles.ProjectFiles(audit.Scan, project))
            {
                legacyFiles[relative] = WorkspaceFiles.Sha256Hex(File.ReadAllBytes(fullPath));
            }
        }

        states.Lock(
            root,
            "contract audited and frozen",
            contractFiles,
            [.. contractDirectories.OrderBy(static value => value, StringComparer.Ordinal)],
            legacyFiles,
            [.. legacyDirectories.OrderBy(static value => value, StringComparer.Ordinal)],
            WorkspaceFiles.Fingerprint(root));
        Invalidate(root);
        return new ContractOperationResult(
            true,
            audit.Report with
            {
                Passed = true,
                Stage = VerificationStage.Complete,
                NextStep = "Contract locked. Product edits are allowed; completion requires a passing verify_specs receipt for the current workspace fingerprint.",
            });
    }

    public void UnlockContract(string workspaceRoot, string? reason = null)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        states.Unlock(root, reason);
        Invalidate(root);
    }

    /// <summary>
    /// Verifies the workspace against its locked baseline and marks the contract tampered on any drift. A tampered
    /// contract blocks writes and completion until contract_change is approved.
    /// </summary>
    public ContractIntegrityResult VerifyIntegrity(string workspaceRoot, VerificationPolicy policy)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        var state = states.Load(root);
        if (state.Phase != ContractPhase.Locked)
        {
            return new ContractIntegrityResult(true, []);
        }

        var drift = new List<string>();
        var current = WorkspaceFiles.Enumerate(root).ToDictionary(static file => file.Relative, static file => file.FullPath, StringComparer.Ordinal);
        CheckBaseline(state.ContractFiles, current, drift);
        CheckDirectories(state.ContractDirectories, current, state.ContractFiles, drift);
        foreach (var relative in current.Keys)
        {
            if (state.ContractFiles.ContainsKey(relative))
            {
                continue;
            }

            var kind = VerificationPaths.Classify(relative);
            if (kind == VerificationPathKind.BuildConfig
                && !state.ContractFiles.ContainsKey(BuildSemanticPrefix + relative)
                && BuildConfigAntiCheatFingerprint(current[relative]).Length > 0)
            {
                drift.Add(relative);
                continue;
            }

            var frozenNewPath = kind is VerificationPathKind.FormalTests or VerificationPathKind.E2ETests or VerificationPathKind.UnitTests
                || (policy.FreezeSpecsAndInvariants && kind is VerificationPathKind.SpecCandidate or VerificationPathKind.SpecsProject);
            if (frozenNewPath
                || (policy.FreezeSpecsAndInvariants
                    && relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    && IsSpecDocument(current[relative])))
            {
                drift.Add(relative);
            }
        }

        if (current.ContainsKey(VerificationPaths.PolicyRelativePath)
            && !state.ContractFiles.ContainsKey(VerificationPaths.PolicyRelativePath))
        {
            drift.Add(VerificationPaths.PolicyRelativePath);
        }

        if (policy.Mode == VerificationMode.FormalE2E)
        {
            CheckBaseline(state.LegacyTestFiles, current, drift);
            CheckDirectories(state.LegacyTestDirectories, current, state.LegacyTestFiles, drift);
        }

        if (drift.Count > 0)
        {
            var distinct = drift.Distinct(StringComparer.Ordinal).OrderBy(static path => path, StringComparer.Ordinal).ToArray();
            var summary = string.Join(", ", distinct.Take(8)) + (distinct.Length > 8 ? ", …" : string.Empty);
            states.MarkTampered(root, "Contract baseline drifted: " + summary);
            Invalidate(root);
            return new ContractIntegrityResult(false, distinct);
        }

        return new ContractIntegrityResult(true, []);
    }

    private async Task<AuditOutcome> AuditAsync(string workspaceRoot, VerificationPolicy policy, CancellationToken ct)
    {
        var root = WorkspacePath.Normalize(workspaceRoot);
        if (states.Load(root).Phase == ContractPhase.Locked)
        {
            _ = VerifyIntegrity(root, policy);
        }

        var spec = await SpecAuditor.AuditAsync(root, ct).ConfigureAwait(false);
        var scan = WorkspaceFiles.Discover(root);
        var specDiagnostics = new List<VerificationDiagnostic>(spec.Diagnostics);
        var state = states.Load(root);
        var hasSurface = spec.AllSpecPaths.Count > 0
            || scan.Projects.Any(static project => project.IsLayerProject)
            || File.Exists(Path.Combine(root, ".forge", "verification.json"))
            || states.HasState(root)
            || state.Phase != ContractPhase.Unlocked;
        if (hasSurface)
        {
            states.EnsureMarker(root);
            if (spec.ActiveSpecs == 0)
            {
                specDiagnostics.Add(new VerificationDiagnostic(
                    "no-active-specs",
                    "Verification layer projects or policy configuration exist, but no Spec is active. Mark a Spec status: active."));
            }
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
                "Fix the Spec diagnostics, then rerun verify_specs (or action=contract).");
            return new AuditOutcome(spec, new StaticAuditResult([], [], 0, 0, []), scan, report);
        }

        var staticAudit = StaticAudit.Audit(root, policy, spec, scan);
        var staticDiagnostics = new List<VerificationDiagnostic>(staticAudit.Diagnostics);
        if (state.Phase == ContractPhase.Tampered)
        {
            staticDiagnostics.Add(new VerificationDiagnostic(
                "contract-tampered",
                "The locked contract baseline drifted. Request a contract change and wait for user approval before continuing; "
                + (state.Reason ?? "restore the frozen files.")));
        }

        var passed = staticDiagnostics.Count == 0;
        var stage = passed ? VerificationStage.Complete : VerificationStage.StaticAudit;
        var next = passed
            ? "Contract audit passed. Use verify_specs action=lock (user approval required) before editing product code, or run a full verify."
            : "Fix the static audit or traceability diagnostics; edit contract files while unlocked, then rerun verify_specs.";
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
        ProjectInfo project,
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

    private WorkspaceActivityInfo ComputeActivity(string root)
    {
        var scan = WorkspaceFiles.Discover(root);
        var specPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relative, fullPath) in WorkspaceFiles.Enumerate(root))
        {
            if (!relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string text;
            try
            {
                text = File.ReadAllText(fullPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            if (!SpecFrontmatter.TryParse(text, out var frontmatter, out _)
                || string.IsNullOrWhiteSpace(frontmatter.Id)
                || !SpecTypes.IsKnown(frontmatter.Type))
            {
                continue;
            }

            specPaths.Add(relative);
        }

        var state = states.Load(root);
        var hasState = states.HasState(root);
        var hasSurface = specPaths.Count > 0
            || scan.Projects.Any(static project => project.IsLayerProject)
            || File.Exists(Path.Combine(root, ".forge", "verification.json"))
            || state.Phase != ContractPhase.Unlocked
            || hasState;
        if (hasSurface)
        {
            states.EnsureMarker(root);
        }

        return new WorkspaceActivityInfo(hasSurface, specPaths, scan);
    }

    private static bool IsSpecDocument(string fullPath)
    {
        try
        {
            var text = File.ReadAllText(fullPath);
            return SpecFrontmatter.TryParse(text, out var frontmatter, out _)
                && !string.IsNullOrWhiteSpace(frontmatter.Id)
                && SpecTypes.IsKnown(frontmatter.Type);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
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

    private static void AddHash(Dictionary<string, string> map, Dictionary<string, string> files, string relative)
    {
        if (files.TryGetValue(relative, out var fullPath) && WorkspaceFiles.HashFile(fullPath) is { } hash)
        {
            map[relative] = hash;
        }
    }

    private static void CheckBaseline(
        IReadOnlyDictionary<string, string> baseline,
        IReadOnlyDictionary<string, string> current,
        List<string> drift)
    {
        foreach (var pair in baseline)
        {
            if (pair.Key.StartsWith(BuildSemanticPrefix, StringComparison.Ordinal))
            {
                var relative = pair.Key[BuildSemanticPrefix.Length..];
                if (!current.TryGetValue(relative, out var buildPath))
                {
                    if (pair.Value.Length > 0)
                    {
                        drift.Add(relative);
                    }
                }
                else if (!string.Equals(BuildConfigAntiCheatFingerprint(buildPath), pair.Value, StringComparison.Ordinal))
                {
                    drift.Add(relative);
                }

                continue;
            }

            if (!current.TryGetValue(pair.Key, out var fullPath) || WorkspaceFiles.HashFile(fullPath) != pair.Value)
            {
                drift.Add(pair.Key);
            }
        }
    }

    /// <summary>
    /// Computes a semantic anti-cheat fingerprint over security-relevant MSBuild directives in a build configuration file.
    /// Harmless edits (adding packages, bumping LangVersion, updating solution entries) keep the fingerprint unchanged,
    /// while injecting targets, Exec tasks, DefineConstants, Compile removals, test disables, or mocks triggers drift.
    /// </summary>
    private static string BuildConfigAntiCheatFingerprint(string fullPath)
    {
        string text;
        try
        {
            text = File.ReadAllText(fullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "unreadable";
        }

        var relevant = new List<string>();
        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            for (var index = 0; index < DangerousBuildTokens.Length; index++)
            {
                if (line.Contains(DangerousBuildTokens[index], StringComparison.OrdinalIgnoreCase))
                {
                    relevant.Add(line);
                    break;
                }
            }
        }

        return relevant.Count == 0
            ? string.Empty
            : WorkspaceFiles.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", relevant)));
    }

    private static void CheckDirectories(
        IReadOnlyList<string> directories,
        IReadOnlyDictionary<string, string> current,
        IReadOnlyDictionary<string, string> baseline,
        List<string> drift)
    {
        foreach (var directory in directories)
        {
            foreach (var relative in current.Keys)
            {
                if (VerificationPaths.IsUnderDirectory(relative, directory) && !baseline.ContainsKey(relative))
                {
                    drift.Add(relative);
                }
            }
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
