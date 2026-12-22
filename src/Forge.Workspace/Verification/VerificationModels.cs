using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>One blocking problem found by a verification step.</summary>
public sealed record VerificationDiagnostic(string Code, string Message, string? RuleId = null, string? Path = null);

/// <summary>The verification pipeline stage a report stopped at.</summary>
public enum VerificationStage
{
    Complete,
    SpecAudit,
    StaticAudit,
    Formal,
    E2E,
    Unit,
}

/// <summary>The layer a verification test project belongs to.</summary>
public enum VerificationTestLayer
{
    Formal,
    E2E,
    Unit,
}

/// <summary>One numbered Spec rule and its verification tag.</summary>
public sealed record SpecRuleInfo(
    string SpecId,
    string Path,
    int Line,
    string RuleId,
    SpecRuleTag Tag,
    string Text);

/// <summary>One manual rule entry collected for the human checklist.</summary>
public sealed record ManualCheckItem(string RuleId, string SpecPath, string Text);

/// <summary>One layer project execution, reduced to the facts the gate reports.</summary>
public sealed record LayerRunResult(
    VerificationTestLayer Layer,
    string Project,
    bool Passed,
    IReadOnlyList<string> Engines,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Counterexamples,
    IReadOnlyList<string> OutputTail,
    int TestsPassed);

/// <summary>The compact result of one verification or audit request.</summary>
public sealed record VerificationReport(
    VerificationMode Mode,
    bool Passed,
    VerificationStage Stage,
    int RulesTotal,
    int RulesCovered,
    IReadOnlyList<string> Gaps,
    IReadOnlyList<VerificationDiagnostic> Diagnostics,
    IReadOnlyList<ManualCheckItem> ManualChecks,
    IReadOnlyList<LayerRunResult> Runs,
    string NextStep)
{
    /// <summary>The compact JSON the <c>verify_specs</c> tool returns.</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("mode", Mode == VerificationMode.FormalE2E ? "FormalE2E" : "Hybrid");
            writer.WriteBoolean("passed", Passed);
            writer.WriteString("stage", StageName(Stage));
            writer.WriteNumber("rulesTotal", RulesTotal);
            writer.WriteNumber("rulesCovered", RulesCovered);
            writer.WriteStartArray("gaps");
            foreach (var gap in Gaps)
            {
                writer.WriteStringValue(gap);
            }

            writer.WriteEndArray();
            writer.WriteStartArray("diagnostics");
            foreach (var diagnostic in Diagnostics)
            {
                writer.WriteStartObject();
                writer.WriteString("code", diagnostic.Code);
                writer.WriteString("message", diagnostic.Message);
                if (diagnostic.RuleId is { Length: > 0 } rule)
                {
                    writer.WriteString("ruleId", rule);
                }

                if (diagnostic.Path is { Length: > 0 } path)
                {
                    writer.WriteString("path", path);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("manual");
            foreach (var manual in ManualChecks)
            {
                writer.WriteStartObject();
                writer.WriteString("ruleId", manual.RuleId);
                writer.WriteString("path", manual.SpecPath);
                writer.WriteString("text", manual.Text);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("runs");
            foreach (var run in Runs)
            {
                writer.WriteStartObject();
                writer.WriteString("layer", LayerName(run.Layer));
                writer.WriteString("project", run.Project);
                writer.WriteBoolean("passed", run.Passed);
                WriteStrings(writer, "engines", run.Engines);
                WriteStrings(writer, "categories", run.Categories);
                WriteStrings(writer, "counterexamples", run.Counterexamples);
                WriteStrings(writer, "outputTail", run.OutputTail);
                writer.WriteNumber("testsPassed", run.TestsPassed);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteString("nextStep", NextStep);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteStrings(Utf8JsonWriter writer, string name, IReadOnlyList<string> values)
    {
        writer.WriteStartArray(name);
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    public static string StageName(VerificationStage stage) => stage switch
    {
        VerificationStage.SpecAudit => "spec-audit",
        VerificationStage.StaticAudit => "static-audit",
        VerificationStage.Formal => "formal",
        VerificationStage.E2E => "e2e",
        VerificationStage.Unit => "unit",
        _ => "complete",
    };

    public static string LayerName(VerificationTestLayer layer) => layer switch
    {
        VerificationTestLayer.Formal => "formal",
        VerificationTestLayer.E2E => "e2e",
        _ => "unit",
    };
}

/// <summary>Arguments of one <see cref="VerificationEngine.VerifyAsync"/> call.</summary>
public sealed record VerificationRequest(
    IReadOnlyList<string>? Rules = null,
    string? Seed = null);

/// <summary>One discovered project in a workspace, classified by filename and test packages.</summary>
public enum VerificationProjectKind
{
    Product,
    Specs,
    FormalTests,
    E2ETests,
    UnitTests,
    LegacyTest,
}

/// <summary>One discovered MSBuild project and the declarations the static audit reads.</summary>
public sealed record VerificationProjectInfo(
    string Name,
    string RelativePath,
    string FullPath,
    string Directory,
    string AssemblyName,
    VerificationProjectKind Kind,
    IReadOnlyList<string> PackageReferences,
    IReadOnlyList<string> InternalsVisibleTo)
{
    public bool IsTestProject => Kind is VerificationProjectKind.FormalTests or VerificationProjectKind.E2ETests or VerificationProjectKind.UnitTests or VerificationProjectKind.LegacyTest;

    public bool IsLayerProject => Kind is VerificationProjectKind.Specs or VerificationProjectKind.FormalTests or VerificationProjectKind.E2ETests or VerificationProjectKind.UnitTests;

    public VerificationTestLayer? Layer => Kind switch
    {
        VerificationProjectKind.FormalTests => VerificationTestLayer.Formal,
        VerificationProjectKind.E2ETests => VerificationTestLayer.E2E,
        VerificationProjectKind.UnitTests => VerificationTestLayer.Unit,
        _ => null,
    };
}

/// <summary>The project scan of one workspace.</summary>
public sealed record WorkspaceScan(
    string Root,
    IReadOnlyList<VerificationProjectInfo> Projects,
    IReadOnlyList<string> Files)
{
    public IReadOnlyList<VerificationProjectInfo> FormalProjects => [.. Projects.Where(static p => p.Kind == VerificationProjectKind.FormalTests)];

    public IReadOnlyList<VerificationProjectInfo> E2EProjects => [.. Projects.Where(static p => p.Kind == VerificationProjectKind.E2ETests)];

    public IReadOnlyList<VerificationProjectInfo> UnitProjects => [.. Projects.Where(static p => p.Kind == VerificationProjectKind.UnitTests)];

    public IReadOnlyList<VerificationProjectInfo> LegacyTestProjects => [.. Projects.Where(static p => p.Kind == VerificationProjectKind.LegacyTest)];

    public IReadOnlyList<VerificationProjectInfo> SpecsProjects => [.. Projects.Where(static p => p.Kind == VerificationProjectKind.Specs)];
}
