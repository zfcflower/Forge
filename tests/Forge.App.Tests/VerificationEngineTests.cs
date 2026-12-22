using Forge.Abstractions;
using Forge.Verification;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The verification engine: Spec tag/layer routing in both modes, anti-cheat checks and the on-demand layer execution
/// with vacuous-proof rejection.
/// </summary>
public sealed class VerificationEngineTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-verify-engine-");

    public void Dispose() => TempDirectories.Delete(root);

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

        var report = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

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

        var hybrid = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.True(hybrid.Passed, hybrid.ToJson());
        Assert.Equal((3, 3), (hybrid.RulesTotal, hybrid.RulesCovered));
        Assert.Equal("demo-4", Assert.Single(hybrid.ManualChecks).RuleId);

        var formal = await VerificationEngine.AuditAsync(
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
        var upgraded = await VerificationEngine.AuditAsync(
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

        var oneLayer = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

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
        var bothLayers = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.True(bothLayers.Passed, bothLayers.ToJson());
        Assert.Equal((4, 4), (bothLayers.RulesTotal, bothLayers.RulesCovered));
    }

    [Fact]
    public async Task Full_verify_runs_mode_layers_and_targeted_runs_narrow_to_the_requested_rule()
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
        var engine = new VerificationEngine(runner);
        var policy = VerificationPolicy.Default;

        var hybrid = await engine.VerifyAsync(workspace, policy, new VerificationRequest(), TestContext.Current.CancellationToken);

        Assert.True(hybrid.Passed, hybrid.ToJson());
        Assert.Equal(["Formal", "E2E", "Unit"], hybrid.Runs.Select(static run => run.Layer.ToString()));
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

        runner.Requests.Clear();
        var targeted = await engine.VerifyAsync(
            workspace,
            formalPolicy,
            new VerificationRequest(Rules: ["demo-1"], Seed: "seed-42"),
            TestContext.Current.CancellationToken);

        Assert.True(targeted.Passed, targeted.ToJson());
        var single = Assert.Single(runner.Requests);
        Assert.Contains(".FormalTests", VerificationTestSupport.ProjectArgument(single), StringComparison.Ordinal);
        Assert.Equal("seed-42", single.Environment[VerificationTestProbe.SeedVariable]);
        Assert.Equal("demo-1", single.Environment[VerificationTestProbe.RulesVariable]);
    }

    [Fact]
    public async Task Vacuous_formal_runs_and_failed_runs_report_diagnostics_and_counterexamples()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(root);
        var vacuousRunner = new ScriptedVerificationRunner(request =>
        {
            _ = VerificationTestSupport.ProjectArgument(request);
            return new VerificationProcessResult(0, "passed [+1/x0/?0]", string.Empty);
        });
        var engine = new VerificationEngine(vacuousRunner);

        var vacuous = await engine.VerifyAsync(workspace, VerificationPolicy.Default, new VerificationRequest(), TestContext.Current.CancellationToken);

        Assert.False(vacuous.Passed);
        Assert.Equal(VerificationStage.Formal, vacuous.Stage);
        Assert.Contains(vacuous.Diagnostics, static diagnostic => diagnostic.Code == "vacuous-formal-run");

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
        var failingEngine = new VerificationEngine(failingRunner);
        var failed = await failingEngine.VerifyAsync(workspace, relaxedPolicy, new VerificationRequest(), TestContext.Current.CancellationToken);

        Assert.False(failed.Passed);
        Assert.Equal(VerificationStage.Formal, failed.Stage);
        var run = Assert.Single(failed.Runs, static candidate => candidate.Layer == VerificationTestLayer.Formal);
        Assert.False(run.Passed);
        Assert.Contains("action sequence: lock, edit-contract", run.Counterexamples);
        Assert.Contains(run.OutputTail, static line => line.Contains("seed: 4242", StringComparison.Ordinal));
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
        var engine = new VerificationEngine(runner);

        var report = await engine.VerifyAsync(workspace, VerificationPolicy.Default, new VerificationRequest(), TestContext.Current.CancellationToken);

        Assert.False(report.Passed);
        Assert.Equal(VerificationStage.E2E, report.Stage);
        Assert.Contains(
            report.Diagnostics,
            static diagnostic => diagnostic.Code == "vacuous-layer-run" && diagnostic.Path == "tests/Demo.E2ETests/Demo.E2ETests.csproj");
        var e2eRun = Assert.Single(report.Runs, static run => run.Layer == VerificationTestLayer.E2E);
        Assert.Equal(0, e2eRun.TestsPassed);
    }

    [Fact]
    public async Task The_repository_spec_audit_passes_in_both_modes_with_all_local_rules_covered()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Forge.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var hybrid = await VerificationEngine.AuditAsync(directory.FullName, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        var formal = await VerificationEngine.AuditAsync(
            directory.FullName,
            VerificationPolicy.Default with { Mode = VerificationMode.FormalE2E },
            TestContext.Current.CancellationToken);

        Assert.True(hybrid.Passed, hybrid.ToJson());
        Assert.True(formal.Passed, formal.ToJson());
        Assert.Equal(5, hybrid.RulesTotal);
        Assert.Equal(5, hybrid.RulesCovered);
        Assert.Equal("verification-8", Assert.Single(hybrid.ManualChecks).RuleId);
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

        var report = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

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

        await File.WriteAllTextAsync(
            e2ePath,
            source.Replace("[Fact]", "[Fact(Skip = \"disabled\")]", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var skipped = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.False(skipped.Passed);
        Assert.Contains(skipped.Diagnostics, static diagnostic => diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-2");

        await File.WriteAllTextAsync(
            e2ePath,
            source.Replace("[Fact]", "[Theory]", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var dataLess = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.False(dataLess.Passed);
        Assert.Contains(dataLess.Diagnostics, static diagnostic => diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-2");

        await File.WriteAllTextAsync(
            e2ePath,
            source.Replace("[Fact]", "[Theory]\n                [Data]", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var fakeData = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.False(fakeData.Passed);
        Assert.Contains(fakeData.Diagnostics, static diagnostic => diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-2");

        await File.WriteAllTextAsync(
            e2ePath,
            source.Replace("[Fact]", "[Fact(SkipWhen = true)]", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var conditionallySkipped = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);
        Assert.False(conditionallySkipped.Passed);
        Assert.Contains(conditionallySkipped.Diagnostics, static diagnostic => diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-2");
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

        var report = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.False(report.Passed);
        var missing = Assert.Single(report.Diagnostics, static diagnostic => diagnostic.Code == "missing-rule-binding" && diagnostic.RuleId == "demo-2");
        Assert.Equal("missing-rule-binding", missing.Code);
        Assert.DoesNotContain(report.Diagnostics, static diagnostic => diagnostic.Code == "unknown-rule-binding");
    }

    [Fact]
    public async Task Nested_build_props_mock_reference_is_rejected()
    {
        var workspace = VerificationTestSupport.CreateWorkspace(Path.Combine(root, "mock-props"));
        VerificationTestSupport.Write(
            workspace,
            "tests/Directory.Build.props",
            "<Project><ItemGroup><PackageReference Include=\"Moq\" Version=\"4.20.0\" /></ItemGroup></Project>");

        var report = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.False(report.Passed);
        var mock = Assert.Single(report.Diagnostics, static diagnostic => diagnostic.Code == "mock-framework");
        Assert.Equal("tests/Directory.Build.props", mock.Path);
    }

    [Fact]
    public async Task A_spec_without_rules_fails_the_spec_audit()
    {
        var workspace = Path.Combine(root, "empty-contract");
        VerificationTestSupport.Write(
            workspace,
            "src/Demo/SPEC.md",
            "---\nid: demo\ntype: module-design\ntitle: Demo\nstatus: active\n---\n\n## Rules\n");

        var audit = await VerificationEngine.AuditAsync(workspace, VerificationPolicy.Default, TestContext.Current.CancellationToken);

        Assert.False(audit.Passed);
        Assert.Equal(VerificationStage.SpecAudit, audit.Stage);
        Assert.Contains(audit.Diagnostics, static diagnostic => diagnostic.Code == "no-rules");
    }
}
