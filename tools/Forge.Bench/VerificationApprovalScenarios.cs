using System.Text;
using Forge.Abstractions;
using Forge.Approval;
using Forge.Verification;

namespace Forge.Bench;

/// <summary>
/// Benchmarks for <c>Forge.Verification</c> (workspace file enumeration, full-tree SHA-256 fingerprinting,
/// static anti-cheat/traceability audit + path classification) and <c>Forge.Approval</c>
/// (<see cref="ApprovalStore"/> evaluation/reload and <see cref="Hashing"/>).
/// </summary>
internal static class VerificationApprovalScenarios
{
    private static readonly string[] SamplePaths =
    [
        "src/Sample.App/Service.cs",
        "tests/Sample.FormalTests/CoreFormalTests.cs",
        "tests/Sample.E2ETests/WorkflowE2ETests.cs",
        "tests/Sample.UnitTests/HelperTests.cs",
        "tests/Sample.Specs/Contracts.cs",
        "Directory.Build.props",
        ".forge/verification.json",
        "src/Sample.App/SPEC.md",
    ];

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return VerificationEnumerate(fixtures);
        yield return VerificationFingerprint(fixtures);
        yield return VerificationStaticAudit(fixtures);
        yield return ApprovalEvaluate(fixtures);
        yield return ApprovalReload(fixtures);
        yield return ApprovalHashing();
    }

    private static BenchScenario VerificationEnumerate(Fixtures fixtures) =>
        new(
            "verification.enumerate",
            "verification",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var root = PrepareVerificationWorkspace(fixtures.Workspace.Root);
                return Task.FromResult(new BenchCase
                {
                    Iterations = 25,
                    Run = _ =>
                    {
                        var files = WorkspaceFiles.Enumerate(root);
                        return Task.FromResult(new OpResult(
                            Items: files.Count,
                            Signature: files.Count,
                            Observation: $"files={files.Count}"));
                    },
                });
            });

    private static BenchScenario VerificationFingerprint(Fixtures fixtures) =>
        new(
            "verification.fingerprint",
            "verification",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var root = PrepareVerificationWorkspace(fixtures.Workspace.Root);
                var fileCount = WorkspaceFiles.Enumerate(root).Count;
                return Task.FromResult(new BenchCase
                {
                    Iterations = 15,
                    Run = _ =>
                    {
                        var fp = WorkspaceFiles.Fingerprint(root);
                        return Task.FromResult(new OpResult(
                            Items: fileCount,
                            Signature: StringComparer.Ordinal.GetHashCode(fp),
                            Observation: $"files={fileCount} sha={fp[..12]}"));
                    },
                });
            });

    private static BenchScenario VerificationStaticAudit(Fixtures fixtures) =>
        new(
            "verification.static-audit",
            "verification",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var root = PrepareVerificationWorkspace(fixtures.Workspace.Root);
                var policy = VerificationPolicy.Default;
                var rules = new List<SpecRuleInfo>(20);
                for (var i = 1; i <= 20; i++)
                {
                    var tag = (i % 3) switch
                    {
                        0 => SpecRuleTag.Invariant,
                        1 => SpecRuleTag.FormalCsCheck,
                        _ => SpecRuleTag.E2E,
                    };
                    rules.Add(new SpecRuleInfo("spec-core", "src/Sample.App/SPEC.md", i + 4, $"R-{i:D2}", tag, $"Rule {i} text"));
                }

                var specAudit = new SpecAuditResult(rules, [], [], ["src/Sample.App/SPEC.md"], 1, 1);
                return Task.FromResult(new BenchCase
                {
                    Iterations = 15,
                    Run = _ =>
                    {
                        var result = StaticAudit.Audit(root, policy, specAudit);
                        var classified = 0;
                        for (var r = 0; r < 125; r++)
                        {
                            for (var p = 0; p < SamplePaths.Length; p++)
                            {
                                if (VerificationPaths.Classify(SamplePaths[p]) != VerificationPathKind.Product)
                                {
                                    classified++;
                                }
                            }
                        }

                        var sig = (result.Bindings.Count * 1000L) + (result.RulesCovered * 100L) + result.Diagnostics.Count + classified;
                        return Task.FromResult(new OpResult(
                            Items: result.Bindings.Count + classified,
                            Signature: sig,
                            Observation: $"bindings={result.Bindings.Count} cov={result.RulesCovered}/{result.RulesTotal} diag={result.Diagnostics.Count} cls={classified}"));
                    },
                });
            });

    private static BenchScenario ApprovalEvaluate(Fixtures fixtures) =>
        new(
            "approval.store.evaluate",
            "approval",
            Heavy: false,
            PrepareAsync: ct =>
            {
                var dir = Path.Combine(fixtures.Workspace.Root, "approval-eval-bench");
                Directory.CreateDirectory(dir);
                var store = new ApprovalStore(dir);
                var candidates = new PluginRecord[50];
                for (var i = 0; i < candidates.Length; i++)
                {
                    var id = $"forge.plugin.{i:D3}";
                    var ver = $"1.0.{i}";
                    var srcHash = Hashing.SourceHash($"public class Plugin{i} {{ public int Run() => {i}; }}\r\n");
                    var depHash = Hashing.DependencyHash([new Dependency("System.Text.Json", "11.0.0"), new Dependency("Forge.Plugin.Sdk", "1.0.0")]);
                    var stored = store.SetApproved(id, ver, srcHash, depHash, "1.0.0", ct)!;
                    candidates[i] = stored;
                }

                return Task.FromResult(new BenchCase
                {
                    Iterations = 30,
                    Cleanup = () =>
                    {
                        store.Dispose();
                        return ValueTask.CompletedTask;
                    },
                    Run = _ =>
                    {
                        var allowed = 0;
                        for (var round = 0; round < 10; round++)
                        {
                            for (var i = 0; i < candidates.Length; i++)
                            {
                                var decision = ApprovalEngine.Evaluate(candidates[i], store);
                                if (decision.IsAllowed)
                                {
                                    allowed++;
                                }
                            }
                        }

                        return Task.FromResult(new OpResult(
                            Items: allowed,
                            Signature: allowed,
                            Observation: $"allowed={allowed}"));
                    },
                });
            });

    private static BenchScenario ApprovalReload(Fixtures fixtures) =>
        new(
            "approval.store.reload",
            "approval",
            Heavy: false,
            PrepareAsync: ct =>
            {
                var dir = Path.Combine(fixtures.Workspace.Root, "approval-reload-bench");
                Directory.CreateDirectory(dir);
                var store = new ApprovalStore(dir);
                for (var i = 0; i < 200; i++)
                {
                    var id = $"forge.plugin.{i:D3}";
                    var ver = $"2.0.{i}";
                    var srcHash = Hashing.SourceHash($"// plugin {i}\npublic sealed class P{i} {{ }}\n");
                    var depHash = Hashing.DependencyHash([new Dependency("Forge.Plugin.Sdk", "1.0.0")]);
                    store.SetApproved(id, ver, srcHash, depHash, "1.0.0", ct);
                }

                return Task.FromResult(new BenchCase
                {
                    Iterations = 25,
                    Cleanup = () =>
                    {
                        store.Dispose();
                        return ValueTask.CompletedTask;
                    },
                    Run = _ =>
                    {
                        store.Reload();
                        var list = store.List();
                        return Task.FromResult(new OpResult(
                            Items: list.Count,
                            Signature: list.Count,
                            Observation: $"records={list.Count}"));
                    },
                });
            });

    private static BenchScenario ApprovalHashing() =>
        new(
            "approval.hashing",
            "approval",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var sb = new StringBuilder();
                for (var i = 0; i < 60; i++)
                {
                    sb.Append("public static int Compute").Append(i).Append("(int x) => x * ").Append(i + 1).Append(";\r\n");
                }

                var crlfSource = sb.ToString();
                var deps = new[]
                {
                    new Dependency("Newtonsoft.Json", "13.0.3"),
                    new Dependency("Forge.Plugin.Sdk", "1.2.0"),
                    new Dependency("System.Text.Json", "11.0.0"),
                    new Dependency("Forge.Plugin.Sdk", "1.2.0"),
                    new Dependency("Microsoft.Extensions.Logging.Abstractions", "11.0.0"),
                };

                return Task.FromResult(new BenchCase
                {
                    Iterations = 30,
                    Run = _ =>
                    {
                        var lastFp = string.Empty;
                        for (var i = 0; i < 500; i++)
                        {
                            var sh = Hashing.SourceHash(crlfSource);
                            var dh = Hashing.DependencyHash(deps);
                            lastFp = Hashing.ApprovalFingerprint(sh, dh, "1.2.0");
                        }

                        return Task.FromResult(new OpResult(
                            Items: 500,
                            Signature: StringComparer.Ordinal.GetHashCode(lastFp),
                            Observation: $"ops=500 fp={lastFp[..12]}"));
                    },
                });
            });

    private static string PrepareVerificationWorkspace(string scratchRoot)
    {
        var root = Path.Combine(scratchRoot, "verification-bench-ws");
        if (Directory.Exists(root))
        {
            return root;
        }

        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, ".gitignore"), "bin/\nobj/\n*.generated.tmp\n");
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<Project><PropertyGroup><LangVersion>15</LangVersion></PropertyGroup></Project>");
        Directory.CreateDirectory(Path.Combine(root, ".forge"));
        File.WriteAllText(Path.Combine(root, ".forge", "verification.json"), "{\"enabled\":true,\"mode\":\"Hybrid\"}");

        WriteProject(root, "src/Sample.Core", "Sample.Core", [], productFiles: 40);
        WriteProject(root, "src/Sample.App", "Sample.App", [], productFiles: 40);
        WriteProject(root, "tests/Sample.Specs", "Sample.Specs", [], productFiles: 8);
        WriteProject(root, "tests/Sample.FormalTests", "Sample.FormalTests", ["CsCheck"], formalFiles: 20);
        WriteProject(root, "tests/Sample.E2ETests", "Sample.E2ETests", ["xunit.v3"], e2eFiles: 20);
        WriteProject(root, "tests/Sample.UnitTests", "Sample.UnitTests", ["xunit.v3"], productFiles: 20);

        // Ignored build artifacts that should be pruned by SearchFilter.
        var objDir = Path.Combine(root, "src", "Sample.App", "obj", "Release");
        Directory.CreateDirectory(objDir);
        for (var i = 0; i < 120; i++)
        {
            File.WriteAllText(Path.Combine(objDir, $"Artifact{i:D3}.g.cs"), $"// generated {i}\n");
        }

        return root;
    }

    private static void WriteProject(
        string root,
        string relDir,
        string name,
        string[] packages,
        int productFiles = 0,
        int formalFiles = 0,
        int e2eFiles = 0)
    {
        var dir = Path.Combine(root, relDir.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(dir);
        var pkgXml = new StringBuilder();
        foreach (var pkg in packages)
        {
            pkgXml.Append($"<PackageReference Include=\"{pkg}\" Version=\"1.0.0\" />");
        }

        File.WriteAllText(
            Path.Combine(dir, $"{name}.csproj"),
            $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup>{pkgXml}</ItemGroup></Project>");

        for (var i = 0; i < productFiles; i++)
        {
            File.WriteAllText(
                Path.Combine(dir, $"Module{i:D2}.cs"),
                $$"""
                // Copyright notice for Module{{i}}
                namespace {{name}};
                public sealed class Module{{i}}
                {
                    /* Multi-line comment mentioning "quoted text" and // nested comment */
                    public string Describe(int id) => $"module-{{i}}-{id} {{name}}";
                    public int Compute(int a, int b) => a + b + {{i}};
                }
                """);
        }

        for (var i = 0; i < formalFiles; i++)
        {
            var ruleId = $"R-{(i % 20) + 1:D2}";
            File.WriteAllText(
                Path.Combine(dir, $"FormalSuite{i:D2}.cs"),
                $$"""
                // Formal property suite {{i}}
                using Xunit;
                namespace {{name}};
                public sealed class FormalSuite{{i}}
                {
                    [Fact]
                    [SpecRule("{{ruleId}}")]
                    public void Property_{{i}}()
                    {
                        /* Ensure CsCheck runs with interpolated string $"case {1 + 2}" */
                        var seed = Gen.Int.Sample(x => x == x);
                    }
                }
                """);
        }

        for (var i = 0; i < e2eFiles; i++)
        {
            var ruleId = $"R-{(i % 20) + 1:D2}";
            File.WriteAllText(
                Path.Combine(dir, $"E2ESuite{i:D2}.cs"),
                $$"""
                // End-to-end suite {{i}}
                using Xunit;
                namespace {{name}};
                public sealed class E2ESuite{{i}}
                {
                    [Fact]
                    [SpecRule("{{ruleId}}")]
                    public void Workflow_{{i}}()
                    {
                        var msg = $"executed workflow {{i}} for {ruleId}";
                        Assert.NotEmpty(msg);
                    }
                }
                """);
        }
    }
}
