using Forge.Abstractions;
using Forge.Verification;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The verification engine and static guard: Spec tag/layer routing in both modes, anti-cheat checks, trusted layer
/// execution/receipts, vacuous-proof rejection, contract lock/integrity and the complete tool-guard lifecycle.
/// </summary>
public sealed class VerificationEngineTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-verify-engine-");
    private readonly string data = Path.Combine(TempDirectories.Create("forge-verify-state-"), "data");

    public void Dispose()
    {
        TempDirectories.Delete(root);
        TempDirectories.Delete(Path.GetDirectoryName(data)!);
    }

    [Fact]
    public async Task Static_audit_reports_mock_internals_fake_formal_and_e2e_bypass()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        VerificationTestSupport.Write(
            workspace,
            "src/Demo/Demo.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><InternalsVisibleTo Include=\"Demo.FormalTests\" /></ItemGroup></Project>");
        VerificationTestSupport.Write(
            workspace,
            "tests/Demo.FormalTests/Demo.FormalTests.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Moq\" Version=\"4.20.0\" /></ItemGroup></Project>");
        VerificationTestSupport.Write(
            workspace,
            "tests/Demo.FormalTests/ExtraTests.cs",
            "public sealed class ExtraTests\n"
            + "{\n"
            + "    [Fact]\n"
            + "    public void Example_only_fake_formal_test() { }\n"
            + "    [Fact]\n"
            + "    public void Engine_names_in_strings_and_comments_are_still_fake()\n"
            + "    {\n"
            + "        var text = \"Z3 Solver CsCheck Gen.Sample\";\n"
            + "        var raw = \"\"\"\n"
            + "            Coyote Dafny Check\n"
            + "            \"\"\";\n"
            + "        // Z3 Solver Coyote\n"
            + "    }\n"
            + "}\n");
        var e2ePath = Path.Combine(workspace, "tests", "Demo.E2ETests", "ContractE2ETests.cs");
        await File.AppendAllTextAsync(
            e2ePath,
            "\npublic sealed class Bypass { public string Note = \"[SpecRule(\\\"ghost-string\\\")]\"; public void M() { var store = new SqliteSessionStore(\"x\"); } }\n",
            TestContext.Current.CancellationToken);
        var engine = new VerificationEngine(data);

        var report = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.False(report.Passed);
        Assert.Equal(VerificationStage.StaticAudit, report.Stage);
        Assert.Equal(
            ["e2e-bypass", "fake-formal-test", "fake-formal-test", "internal-visibility", "mock-framework"],
            report.Diagnostics.Select(static diagnostic => diagnostic.Code).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Unit_tag_requires_the_unit_layer_in_hybrid_and_upgrades_to_formal_or_e2e_in_formal_e2e()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root, unitBoundInFormal: false);
        var engine = new VerificationEngine(data);

        var hybrid = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.True(hybrid.Passed, hybrid.ToJson());
        Assert.Equal((3, 3), (hybrid.RulesTotal, hybrid.RulesCovered));
        Assert.Equal("demo-4", Assert.Single(hybrid.ManualChecks).RuleId);

        var formal = await engine.AuditContractAsync(
            workspace,
            VerificationPolicy.Default with { Mode = VerificationMode.FormalE2E },
            TestContext.Current.CancellationToken);
        Assert.False(formal.Passed);
        var issue = Assert.Single(formal.Diagnostics);
        Assert.Equal(("wrong-rule-layer", "demo-3"), (issue.Code, issue.RuleId));
        Assert.Equal(["demo-3"], formal.Gaps);

        var formalTests = Path.Combine(workspace, "tests", "Demo.FormalTests", "ContractFormalTests.cs");
        var source = await File.ReadAllTextAsync(formalTests, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            formalTests,
            source.Replace("public void Generated_property_holds()", "[SpecRule(\"demo-3\")] public void Generated_property_holds()", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var upgraded = await engine.AuditContractAsync(
            workspace,
            VerificationPolicy.Default with { Mode = VerificationMode.FormalE2E },
            TestContext.Current.CancellationToken);
        Assert.True(upgraded.Passed, upgraded.ToJson());
        Assert.Empty(upgraded.Gaps);
    }

    [Fact]
    public async Task Invariant_requires_both_layers_and_unknown_bindings_are_rejected()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var specPath = Path.Combine(workspace, "src", "Demo", "SPEC.md");
        await File.AppendAllTextAsync(
            specPath,
            "\n- `demo-5` [invariant] A shared invariant holds at every step.\n",
            TestContext.Current.CancellationToken);
        var formalPath = Path.Combine(workspace, "tests", "Demo.FormalTests", "ContractFormalTests.cs");
        var formal = await File.ReadAllTextAsync(formalPath, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            formalPath,
            formal.Replace("[SpecRule(\"demo-1\")]", "[SpecRule(\"demo-1\")] [SpecRule(\"demo-5\")] [SpecRule(\"ghost-1\")]", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var engine = new VerificationEngine(data);

        var oneLayer = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.False(oneLayer.Passed);
        Assert.Contains(oneLayer.Diagnostics, static diagnostic => diagnostic.Code == "wrong-rule-layer" && diagnostic.RuleId == "demo-5");
        Assert.Contains(oneLayer.Diagnostics, static diagnostic => diagnostic.Code == "unknown-rule-binding" && diagnostic.RuleId == "ghost-1");
        Assert.Equal(["demo-5"], oneLayer.Gaps);

        var e2ePath = Path.Combine(workspace, "tests", "Demo.E2ETests", "ContractE2ETests.cs");
        var e2e = await File.ReadAllTextAsync(e2ePath, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            e2ePath,
            e2e.Replace("[SpecRule(\"demo-2\")]", "[SpecRule(\"demo-2\")] [SpecRule(\"demo-5\")]", StringComparison.Ordinal)
                .Replace("[SpecRule(\"demo-1\")]", "[SpecRule(\"demo-1\")]", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var formalClean = await File.ReadAllTextAsync(formalPath, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            formalPath,
            formalClean.Replace(" [SpecRule(\"ghost-1\")]", string.Empty, StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var bothLayers = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.True(bothLayers.Passed, bothLayers.ToJson());
        Assert.Equal((4, 4), (bothLayers.RulesTotal, bothLayers.RulesCovered));
    }

    [Fact]
    public async Task Full_verify_runs_mode_layers_saves_a_receipt_and_targeted_runs_do_not()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var runner = new ScriptedVerificationRunner(request =>
        {
            var layer = VerificationTestSupport.LayerFromProject(VerificationTestSupport.ProjectArgument(request));
            VerificationTestSupport.WriteProbe(
                request,
                ("engine", layer == "formal" ? "cscheck" : layer),
                ("category", layer + "-property"));
            return new VerificationProcessResult(0, "passed [+1/x0/?0]", string.Empty);
        });
        var engine = new VerificationEngine(data, runner);
        var policy = VerificationPolicy.Default;

        var hybrid = await engine.VerifyAsync(workspace, policy, new VerificationRequest(), TestContext.Current.CancellationToken);

        Assert.True(hybrid.Passed, hybrid.ToJson());
        Assert.Equal(["Formal", "E2E", "Unit"], hybrid.Runs.Select(static run => run.Layer.ToString()));
        Assert.True(engine.HasValidReceipt(workspace, policy));
        Assert.All(runner.Requests, request =>
        {
            Assert.Equal("dotnet", request.FileName);
            Assert.Equal("1", request.Environment[VerificationTestProbe.StrictVariable]);
            Assert.True(request.Environment.ContainsKey(VerificationTestProbe.ReceiptVariable));
        });

        runner.Requests.Clear();
        var formalPolicy = policy with { Mode = VerificationMode.FormalE2E };
        var formalE2E = await engine.VerifyAsync(workspace, formalPolicy, new VerificationRequest(), TestContext.Current.CancellationToken);

        Assert.True(formalE2E.Passed, formalE2E.ToJson());
        Assert.Equal(["Formal", "E2E"], formalE2E.Runs.Select(static run => run.Layer.ToString()));
        Assert.All(runner.Requests, request => Assert.DoesNotContain(".UnitTests", VerificationTestSupport.ProjectArgument(request), StringComparison.Ordinal));
        Assert.True(engine.HasValidReceipt(workspace, formalPolicy));
        Assert.False(engine.HasValidReceipt(workspace, policy));

        var targetedEngine = new VerificationEngine(Path.Combine(Path.GetDirectoryName(data)!, "targeted"), runner);
        runner.Requests.Clear();
        var targeted = await targetedEngine.VerifyAsync(
            workspace,
            formalPolicy,
            new VerificationRequest(Rules: ["demo-1"], Seed: "seed-42"),
            TestContext.Current.CancellationToken);

        Assert.True(targeted.Passed, targeted.ToJson());
        var single = Assert.Single(runner.Requests);
        Assert.Contains(".FormalTests", VerificationTestSupport.ProjectArgument(single), StringComparison.Ordinal);
        Assert.Equal("seed-42", single.Environment[VerificationTestProbe.SeedVariable]);
        Assert.Equal("demo-1", single.Environment[VerificationTestProbe.RulesVariable]);
        Assert.False(targetedEngine.HasValidReceipt(workspace, formalPolicy));
    }

    [Fact]
    public async Task Vacuous_formal_runs_and_failed_runs_report_compact_diagnostics_and_counterexamples()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var vacuousRunner = new ScriptedVerificationRunner(request =>
        {
            _ = VerificationTestSupport.ProjectArgument(request);
            return new VerificationProcessResult(0, "passed [+1/x0/?0]", string.Empty);
        });
        var engine = new VerificationEngine(data, vacuousRunner);

        var vacuous = await engine.VerifyAsync(workspace, VerificationPolicy.Default, new VerificationRequest(), TestContext.Current.CancellationToken);

        Assert.False(vacuous.Passed);
        Assert.Equal(VerificationStage.Formal, vacuous.Stage);
        Assert.Contains(vacuous.Diagnostics, static diagnostic => diagnostic.Code == "vacuous-formal-run");
        Assert.False(engine.HasValidReceipt(workspace, VerificationPolicy.Default));

        var relaxedPolicy = VerificationPolicy.Default with { RejectVacuousProofs = false };
        var relaxed = await engine.VerifyAsync(workspace, relaxedPolicy, new VerificationRequest(), TestContext.Current.CancellationToken);
        Assert.True(relaxed.Passed, relaxed.ToJson());

        var failingRunner = new ScriptedVerificationRunner(request =>
        {
            var layer = VerificationTestSupport.LayerFromProject(VerificationTestSupport.ProjectArgument(request));
            if (layer == "formal")
            {
                VerificationTestSupport.WriteProbe(
                    request,
                    ("engine", "cscheck"),
                    ("category", "shrink"),
                    ("counterexample", "action sequence: lock, edit-contract"));
                return new VerificationProcessResult(1, "Failed! seed: 4242\nShrink detail", string.Empty);
            }

            VerificationTestSupport.WriteProbe(request, ("category", layer + "-property"));
            return new VerificationProcessResult(0, "passed [+1/x0/?0]", string.Empty);
        });
        var failingEngine = new VerificationEngine(Path.Combine(Path.GetDirectoryName(data)!, "failing"), failingRunner);
        var failed = await failingEngine.VerifyAsync(workspace, relaxedPolicy, new VerificationRequest(), TestContext.Current.CancellationToken);

        Assert.False(failed.Passed);
        Assert.Equal(VerificationStage.Formal, failed.Stage);
        var run = Assert.Single(failed.Runs, static candidate => candidate.Layer == VerificationTestLayer.Formal);
        Assert.False(run.Passed);
        Assert.Contains("action sequence: lock, edit-contract", run.Counterexamples);
        Assert.Contains(run.OutputTail, static line => line.Contains("seed: 4242", StringComparison.Ordinal));
        Assert.Contains("action sequence: lock, edit-contract", failed.ToFeedback(), StringComparison.Ordinal);
        Assert.Contains("seed: 4242", failed.ToFeedback(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Vacuous_e2e_or_unit_runs_with_zero_passed_tests_are_rejected()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var runner = new ScriptedVerificationRunner(request =>
        {
            var layer = VerificationTestSupport.LayerFromProject(VerificationTestSupport.ProjectArgument(request));
            if (layer == "formal")
            {
                VerificationTestSupport.WriteProbe(request, ("engine", "cscheck"), ("category", "formal-property"));
                return new VerificationProcessResult(0, "passed [+1/x0/?0]", string.Empty);
            }

            return new VerificationProcessResult(0, "passed [+0/x0/?5]", string.Empty);
        });
        var engine = new VerificationEngine(data, runner);

        var report = await engine.VerifyAsync(workspace, VerificationPolicy.Default, new VerificationRequest(), TestContext.Current.CancellationToken);

        Assert.False(report.Passed);
        Assert.Equal(VerificationStage.E2E, report.Stage);
        Assert.Contains(
            report.Diagnostics,
            static diagnostic => diagnostic.Code == "vacuous-layer-run" && diagnostic.Path == "tests/Demo.E2ETests/Demo.E2ETests.csproj");
        var e2eRun = Assert.Single(report.Runs, static run => run.Layer == VerificationTestLayer.E2E);
        Assert.Equal(0, e2eRun.TestsPassed);
        Assert.False(engine.HasValidReceipt(workspace, VerificationPolicy.Default));
    }

    [Fact]
    public async Task Lock_audits_without_running_tests_and_integrity_marks_tampered_on_frozen_drift()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var runner = new ScriptedVerificationRunner(_ => throw new InvalidOperationException("Lock must not execute tests."));
        var engine = new VerificationEngine(data, runner);

        var locked = await engine.LockContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.True(locked.Succeeded, locked.Report.ToJson());
        Assert.Empty(runner.Requests);
        var state = engine.StateFor(workspace);
        Assert.Equal(ContractPhase.Locked, state.Phase);
        Assert.Null(state.Receipt);
        Assert.Contains("src/Demo/SPEC.md", state.ContractFiles.Keys);
        Assert.Contains(state.ContractDirectories, static directory => directory == "tests/Demo.E2ETests");

        var specPath = Path.Combine(workspace, "src", "Demo", "SPEC.md");
        await File.AppendAllTextAsync(specPath, "\nchanged\n", TestContext.Current.CancellationToken);
        var integrity = engine.VerifyIntegrity(workspace, VerificationPolicy.Default);

        Assert.False(integrity.Intact);
        Assert.Equal(["src/Demo/SPEC.md"], integrity.DriftedPaths);
        Assert.Equal(ContractPhase.Tampered, engine.StateFor(workspace).Phase);

        var afterTamper = await engine.VerifyAsync(workspace, VerificationPolicy.Default, new VerificationRequest(), TestContext.Current.CancellationToken);
        Assert.False(afterTamper.Passed);
        Assert.Equal(VerificationStage.StaticAudit, afterTamper.Stage);
        Assert.Contains(afterTamper.Diagnostics, static diagnostic => diagnostic.Code == "contract-tampered");
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task The_repository_contract_audit_passes_in_both_modes_with_all_local_rules_covered()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Forge.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var engine = new VerificationEngine(Path.Combine(Path.GetDirectoryName(data)!, "self-audit"));
        var hybrid = await engine.AuditContractAsync(directory.FullName, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        var formal = await engine.AuditContractAsync(
            directory.FullName,
            VerificationPolicy.Default with { Mode = VerificationMode.FormalE2E },
            TestContext.Current.CancellationToken);

        Assert.True(hybrid.Passed, hybrid.ToJson());
        Assert.True(formal.Passed, formal.ToJson());
        Assert.Equal(7, hybrid.RulesTotal);
        Assert.Equal(7, hybrid.RulesCovered);
        Assert.Equal("verification-8", Assert.Single(hybrid.ManualChecks).RuleId);
    }

    [Fact]
    public async Task Creating_the_policy_file_after_lock_counts_as_contract_drift()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(Path.Combine(root, "policy-drift"));
        var engine = new VerificationEngine(data);
        var locked = await engine.LockContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());

        VerificationTestSupport.Write(workspace, ".forge/verification.json", "{}");
        var integrity = engine.VerifyIntegrity(workspace, VerificationPolicy.Default);

        Assert.False(integrity.Intact);
        Assert.Equal([".forge/verification.json"], integrity.DriftedPaths);
        Assert.Equal(ContractPhase.Tampered, engine.StateFor(workspace).Phase);
    }

    [Fact]
    public async Task Static_audit_reads_interpolation_expressions_but_ignores_literal_text()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(Path.Combine(root, "interpolation"));
        var formalPath = Path.Combine(workspace, "tests", "Demo.FormalTests", "ContractFormalTests.cs");
        var formal = await File.ReadAllTextAsync(formalPath, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            formalPath,
            formal.Replace("Gen.Int.Sample(value => value == value);", "var text = $\"Check Gen.Sample\";", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var e2ePath = Path.Combine(workspace, "tests", "Demo.E2ETests", "ContractE2ETests.cs");
        var e2e = await File.ReadAllTextAsync(e2ePath, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            e2ePath,
            e2e.Replace(
                "public void Boundary_appends_one_row() { }",
                "public void Boundary_appends_one_row() { var text = $\"{(new SqliteSessionStore(\"x\"))}\"; }",
                StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var engine = new VerificationEngine(data);

        var report = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.False(report.Passed);
        Assert.Contains(report.Diagnostics, static diagnostic => diagnostic.Code == "fake-formal-test");
        Assert.Contains(report.Diagnostics, static diagnostic => diagnostic.Code == "e2e-bypass");
    }

    [Fact]
    public async Task Skipped_or_data_less_test_bindings_do_not_cover_rules()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var e2ePath = Path.Combine(workspace, "tests", "Demo.E2ETests", "ContractE2ETests.cs");
        var source = await File.ReadAllTextAsync(e2ePath, TestContext.Current.CancellationToken);
        var engine = new VerificationEngine(data);

        await File.WriteAllTextAsync(
            e2ePath,
            source.Replace("[Fact]", "[Fact(Skip = \"disabled\")]", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var skipped = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.False(skipped.Passed);
        Assert.Contains(skipped.Diagnostics, static diagnostic => diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-2");

        await File.WriteAllTextAsync(
            e2ePath,
            source.Replace("[Fact]", "[Theory]", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var dataLess = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.False(dataLess.Passed);
        Assert.Contains(dataLess.Diagnostics, static diagnostic => diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-2");

        await File.WriteAllTextAsync(
            e2ePath,
            source.Replace("[Fact]", "[Theory]\n                [Data]", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var fakeData = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.False(fakeData.Passed);
        Assert.Contains(fakeData.Diagnostics, static diagnostic => diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-2");

        await File.WriteAllTextAsync(
            e2ePath,
            source.Replace("[Fact]", "[Fact(SkipWhen = true)]", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var conditionallySkipped = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.False(conditionallySkipped.Passed);
        Assert.Contains(conditionallySkipped.Diagnostics, static diagnostic => diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-2");
    }

    [Fact]
    public async Task Unrelated_frontmatter_document_does_not_activate_or_brick_a_workspace()
    {
        var workspace = Path.Combine(root, "unrelated-workspace");
        VerificationTestSupport.Write(
            workspace,
            "docs/content.md",
            "---\nid: post-1\ntype: post\ntitle: Post\nstatus: active\n---\n\n# Post\n");
        var engine = new VerificationEngine(data);
        var guard = new VerificationToolGuard(engine, _ => VerificationPolicy.Default);

        Assert.False(engine.IsActive(workspace));
        var write = await guard.BeforeCallAsync(
            new ToolGuardRequest("write", """{"path":"src/App.cs","content":"x"}""", ToolSideEffect.Write, workspace),
            TestContext.Current.CancellationToken);
        Assert.True(write.Allow, write.Reason);
        var audit = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.True(audit.Passed, audit.ToJson());
        Assert.False(engine.StateStore.HasState(workspace));
    }

    [Fact]
    public async Task Rule_bindings_on_non_test_members_do_not_cover_a_rule()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var e2ePath = Path.Combine(workspace, "tests", "Demo.E2ETests", "ContractE2ETests.cs");
        var source = await File.ReadAllTextAsync(e2ePath, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            e2ePath,
            source.Replace("[Fact]", string.Empty, StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var engine = new VerificationEngine(data);

        var report = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.False(report.Passed);
        var missing = Assert.Single(report.Diagnostics, static diagnostic => diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-2");
        Assert.Equal("missing-rule-binding", missing.Code);
        Assert.DoesNotContain(report.Diagnostics, static diagnostic => diagnostic.Code == "unknown-rule-binding");
    }

    [Fact]
    public async Task Audit_and_verify_reject_a_drifted_locked_contract_without_any_guard_hook()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var runner = new ScriptedVerificationRunner(_ => throw new InvalidOperationException("A drifted contract must fail before tests run."));
        var engine = new VerificationEngine(data, runner);
        var policy = VerificationPolicy.Default;
        var locked = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());

        var specPath = Path.Combine(workspace, "src", "Demo", "SPEC.md");
        await File.AppendAllTextAsync(specPath, "\nchanged outside the guard\n", TestContext.Current.CancellationToken);
        engine.Invalidate(workspace);
        var report = await engine.VerifyAsync(workspace, policy, new VerificationRequest(), TestContext.Current.CancellationToken);

        Assert.False(report.Passed);
        Assert.Equal(VerificationStage.StaticAudit, report.Stage);
        Assert.Contains(report.Diagnostics, static diagnostic => diagnostic.Code == "contract-tampered");
        Assert.Empty(runner.Requests);
        Assert.Equal(ContractPhase.Tampered, engine.StateFor(workspace).Phase);
        Assert.False(engine.HasValidReceipt(workspace, policy));
    }

    [Fact]
    public async Task Corrupt_state_file_fails_closed_as_tampered_in_guard_and_audit()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var engine = new VerificationEngine(data);
        var policy = VerificationPolicy.Default;
        var locked = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());
        await File.WriteAllTextAsync(engine.StateStore.StatePathFor(workspace), "{not json", TestContext.Current.CancellationToken);

        var state = engine.StateFor(workspace);
        Assert.Equal(ContractPhase.Tampered, state.Phase);
        Assert.Contains("could not be read", state.Reason, StringComparison.Ordinal);
        var guard = new VerificationToolGuard(engine, _ => policy);
        var denied = await guard.BeforeCallAsync(
            new ToolGuardRequest("write", """{"path":"src/Demo/App.cs","content":"x"}""", ToolSideEffect.Write, workspace),
            TestContext.Current.CancellationToken);
        Assert.False(denied.Allow);
        Assert.Contains("tampered", denied.Reason, StringComparison.OrdinalIgnoreCase);

        var report = await engine.AuditContractAsync(workspace, policy, TestContext.Current.CancellationToken);
        Assert.False(report.Passed);
        Assert.Contains(report.Diagnostics, static diagnostic => diagnostic.Code == "contract-tampered");
    }

    [Fact]
    public async Task A_new_spec_document_created_while_locked_is_contract_drift()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var engine = new VerificationEngine(data);
        var policy = VerificationPolicy.Default;
        var locked = await engine.LockContractAsync(workspace, policy, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());

        VerificationTestSupport.Write(
            workspace,
            "docs/new-contract.md",
            "---\nid: new-contract\ntype: module-design\ntitle: New Contract\nstatus: active\n---\n\n## Rules\n\n- `new-contract-1` [manual] Human check.\n");
        var integrity = engine.VerifyIntegrity(workspace, policy);

        Assert.False(integrity.Intact);
        Assert.Contains("docs/new-contract.md", integrity.DriftedPaths);
        Assert.Equal(ContractPhase.Tampered, engine.StateFor(workspace).Phase);
    }

    [Fact]
    public async Task Nested_build_props_mock_reference_is_rejected_while_benign_build_props_edits_do_not_tamper_lock()
    {
        var mockWorkspace = VerificationTestSupport.CreateWorkspace(Path.Combine(root, "mock-props"));
        VerificationTestSupport.Write(
            mockWorkspace,
            "tests/Directory.Build.props",
            "<Project><ItemGroup><PackageReference Include=\"Moq\" Version=\"4.20.0\" /></ItemGroup></Project>");
        var engine = new VerificationEngine(data);
        var report = await engine.AuditContractAsync(mockWorkspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.False(report.Passed);
        var mock = Assert.Single(report.Diagnostics, static diagnostic => diagnostic.Code == "mock-framework");
        Assert.Equal("tests/Directory.Build.props", mock.Path);

        var workspace = VerificationTestSupport.CreateWorkspace(Path.Combine(root, "nested-props"));
        var locked = await engine.LockContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.True(locked.Succeeded, locked.Report.ToJson());

        // Harmless build config edits (e.g. LangVersion) must not trip Tampered.
        VerificationTestSupport.Write(
            workspace,
            "tests/Directory.Build.props",
            "<Project><PropertyGroup><LangVersion>preview</LangVersion></PropertyGroup></Project>");
        var harmless = engine.VerifyIntegrity(workspace, VerificationPolicy.Default);
        Assert.True(harmless.Intact);
        Assert.Empty(harmless.DriftedPaths);

        // Injecting dangerous MSBuild directives (e.g. DefineConstants / Compile Remove / Exec) must trip Tampered.
        VerificationTestSupport.Write(
            workspace,
            "tests/Directory.Build.props",
            "<Project><PropertyGroup><DefineConstants>SKIP_CHECKS</DefineConstants></PropertyGroup></Project>");
        var tampered = engine.VerifyIntegrity(workspace, VerificationPolicy.Default);
        Assert.False(tampered.Intact);
        Assert.Contains("tests/Directory.Build.props", tampered.DriftedPaths);
    }

    [Fact]
    public async Task Missing_rule_ids_zero_rule_specs_and_contract_less_locks_are_rejected()
    {
        var workspace = Path.Combine(root, "empty-contract");
        VerificationTestSupport.Write(
            workspace,
            "src/Demo/SPEC.md",
            "---\nid: demo\ntype: module-design\ntitle: Demo\nstatus: active\n---\n\n## Rules\n");
        var engine = new VerificationEngine(data);

        var audit = await engine.AuditContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.False(audit.Passed);
        Assert.Equal(VerificationStage.SpecAudit, audit.Stage);
        Assert.Contains(audit.Diagnostics, static diagnostic => diagnostic.Code == "no-rules");

        var lockResult = await engine.LockContractAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.False(lockResult.Succeeded);
        Assert.Equal(ContractPhase.Unlocked, engine.StateFor(workspace).Phase);
    }
}
