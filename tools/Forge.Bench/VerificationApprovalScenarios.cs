using System.Text;
using Forge.Abstractions;
using Forge.Workspace;

namespace Forge.Bench;

/// <summary>
/// Benchmarks for the <c>Forge.Workspace</c> verification checks: workspace file enumeration and the static
/// anti-cheat/traceability audit.
/// </summary>
internal static class VerificationApprovalScenarios
{
    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return VerificationEnumerate(fixtures);
        yield return VerificationStaticAudit(fixtures);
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
                        var sig = (result.Bindings.Count * 1000L) + (result.RulesCovered * 100L) + result.Diagnostics.Count;
                        return Task.FromResult(new OpResult(
                            Items: result.Bindings.Count,
                            Signature: sig,
                            Observation: $"bindings={result.Bindings.Count} cov={result.RulesCovered}/{result.RulesTotal} diag={result.Diagnostics.Count}"));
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
